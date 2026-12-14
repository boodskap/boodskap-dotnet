// SPDX-License-Identifier: Apache-2.0
using System;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Boodskap
{
    /// <summary>The held connection: a WebSocket to the Space. It comes back by itself, and hands each command
    /// to `onCommand`. While it is ready a command arrives the moment it is sent. While it is away the client
    /// asks instead, so nothing depends on it. `onChange` is called when it becomes ready or goes away, so the
    /// client can ask at once.</summary>
    internal sealed class Held
    {
        private static readonly byte[] Bye = Core.Utf8("{\"type\":\"bye\"}");

        private readonly Uri _url;
        private readonly string _token;
        private readonly TimeSpan _timeout;
        private readonly TimeSpan _first;
        private readonly TimeSpan _longest;
        private readonly Action<JsonElement> _onCommand;
        private readonly Action _onChange;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Task _run;
        private volatile ClientWebSocket? _socket;
        private volatile bool _ready;
        private volatile bool _stopping;
        private volatile TaskCompletionSource<bool>? _bye;

        internal Held(string url, string token, TimeSpan timeout, TimeSpan first, TimeSpan longest, Action<JsonElement> onCommand, Action onChange)
        {
            _url = new Uri(url);
            _token = token;
            _timeout = timeout;
            _first = first;
            _longest = longest;
            _onCommand = onCommand;
            _onChange = onChange;
            _run = Task.Run(RunAsync);
        }

        internal bool Ready => _ready;

        private async Task RunAsync()
        {
            var wait = _first;
            while (!_stopping)
            {
                var never = false;
                var socket = new ClientWebSocket();
                try
                {
                    socket.Options.SetRequestHeader("Authorization", "Bearer " + _token);
                    socket.Options.SetRequestHeader("User-Agent", Core.Agent);
                    socket.Options.CollectHttpResponseDetails = true;
                    KeepAlive(socket.Options);
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                    {
                        limit.CancelAfter(_timeout);
                        await socket.ConnectAsync(_url, limit.Token).ConfigureAwait(false);
                    }
                    _socket = socket;
                    while (true)
                    {
                        var (text, closed) = await ReadAsync(socket).ConfigureAwait(false);
                        if (text == null)
                        {
                            // The server closes with 4000 + the HTTP status: these will never work, so do not come back.
                            never = closed == 4401 || closed == 4403 || closed == 4404;
                            break;
                        }
                        JsonElement said;
                        try
                        {
                            using var document = JsonDocument.Parse(text);
                            said = document.RootElement.Clone();
                        }
                        catch (JsonException)
                        {
                            continue;
                        }
                        var type = Json.Text(said, "type");
                        if (type == "ready")
                        {
                            _ready = true;
                            wait = _first;
                            _onChange();
                        }
                        else if (type == "command" && Json.Text(said, "id") != null)
                        {
                            _onCommand(said);
                        }
                        else if (type == "bye")
                        {
                            break;
                        }
                    }
                }
                catch (WebSocketException)
                {
                    var status = (int)socket.HttpStatusCode;
                    never = status == 401 || status == 403 || status == 404;
                }
                catch (Exception away) when (Core.Away(away) || away is ObjectDisposedException || away is InvalidOperationException)
                {
                }
                var wasReady = _ready;
                _ready = false;
                _socket = null;
                await LeaveAsync(socket).ConfigureAwait(false);
                _bye?.TrySetResult(true);
                if (_stopping || never) return;
                if (wasReady) _onChange();
                try
                {
                    await Task.Delay(Core.Pause(wait, null, _longest), _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                wait = TimeSpan.FromTicks(Math.Min(_longest.Ticks, wait.Ticks * 2));
            }
        }

        /// <summary>The server pings every 30 seconds and the runtime answers by itself. A connection that died
        /// without a word is found by pings of our own, where the runtime can wait for their answers (.NET 9
        /// and later); before that, by a write that fails.</summary>
        private static void KeepAlive(ClientWebSocketOptions options)
        {
            options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            try
            {
                typeof(ClientWebSocketOptions).GetProperty("KeepAliveTimeout")?.SetValue(options, TimeSpan.FromSeconds(30));
            }
            catch (Exception)
            {
                // An older runtime: it has no such setting.
            }
        }

        /// <summary>The next text, or null and the code it was closed with.</summary>
        private static async Task<(string? text, int closed)> ReadAsync(ClientWebSocket socket)
        {
            var buffer = new byte[4096];
            using var whole = new MemoryStream();
            while (true)
            {
                var got = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false);
                if (got.MessageType == WebSocketMessageType.Close) return (null, (int)(got.CloseStatus ?? (WebSocketCloseStatus)1005));
                whole.Write(buffer, 0, got.Count);
                if (whole.Length > 1 << 20) throw new IOException("A message too long to be a command.");
                if (!got.EndOfMessage) continue;
                if (got.MessageType != WebSocketMessageType.Text)
                {
                    whole.SetLength(0);
                    continue;
                }
                return (System.Text.Encoding.UTF8.GetString(whole.GetBuffer(), 0, (int)whole.Length), 0);
            }
        }

        private static async Task LeaveAsync(ClientWebSocket socket)
        {
            try
            {
                if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", limit.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // It is going anyway.
            }
            socket.Dispose();
        }

        /// <summary>Say goodbye and wait for the answer: the Space hands this connection nothing after that, and
        /// every command it did hand over has reached `onCommand` when this returns.</summary>
        internal async Task StopAsync()
        {
            _stopping = true;
            var socket = _socket;
            if (socket != null && _ready)
            {
                var bye = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _bye = bye;
                try
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await socket.SendAsync(new ArraySegment<byte>(Bye), WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false);
                    if (_socket == socket) await Task.WhenAny(bye.Task, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Away already: there is nobody to say goodbye to.
                }
            }
            try
            {
                _stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            try
            {
                _socket?.Abort();
            }
            catch (Exception)
            {
            }
            await Task.WhenAny(_run, Task.Delay(_timeout + TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        }
    }
}
