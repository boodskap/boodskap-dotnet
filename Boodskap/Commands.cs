// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Boodskap
{
    /// <summary>What the Space asks the Thing to do: a name, and sometimes a value (null when it is a plain press).</summary>
    public sealed class Command
    {
        internal Command(string id, string name, object? value)
        {
            Id = id;
            Name = name;
            Value = value;
        }

        public string Id { get; }
        public string Name { get; }
        /// <summary>true or false, a whole number (long), a number (double), text, or null for a plain press.</summary>
        public object? Value { get; }

        public override string ToString()
        {
            var value = Value switch
            {
                null => "null",
                bool flag => flag ? "true" : "false",
                string text => "\"" + text + "\"",
                IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
                _ => Value.ToString(),
            };
            return "Command(id=" + Id + ", name=" + Name + ", value=" + value + ")";
        }
    }

    /// <summary>What a client remembers while it listens, and the two things it asks of the API.</summary>
    internal sealed class Commands
    {
        private readonly HttpClient _http;
        private readonly string _url;
        private readonly string _ack;
        private readonly TimeSpan _timeout;
        private string? _last;
        private readonly Queue<string> _handledOrder = new Queue<string>();
        private readonly HashSet<string> _handled = new HashSet<string>();
        // Done here, but the Space may not know yet: it is told again until it does.
        private List<string> _unanswered = new List<string>();

        internal Commands(HttpClient http, string spaceUrl, string token, TimeSpan timeout)
        {
            _http = http;
            _url = spaceUrl + "/commands";
            _ack = spaceUrl + "/commands/{command}/ack";
            _timeout = timeout;
            Token = token;
            // Where a connection is held for commands: the Space's address, as a WebSocket.
            SocketUrl = "ws" + spaceUrl.Substring("http".Length) + "/socket";
        }

        internal string Token { get; }
        internal string SocketUrl { get; }

        /// <summary>The commands that wait, oldest first. ProblemException: this will never work (a wrong token,
        /// no such Space). IOException and its like: worth asking again later.</summary>
        internal async Task<List<JsonElement>> AskAsync()
        {
            var url = _url + (_last != null ? "?after=" + Uri.EscapeDataString(_last) : "");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var answer = await Core.SendAsync(_http, request, Token, _timeout).ConfigureAwait(false);
            if (answer.Status == 401 || answer.Status == 403 || answer.Status == 404) throw Core.ProblemOf(answer);
            if (!answer.Ok) throw new IOException("The API answered " + answer.Status.ToString(CultureInfo.InvariantCulture) + ".");
            var parsed = Json.Parse(answer.Body);
            if (parsed.ValueKind != JsonValueKind.Object || !parsed.TryGetProperty("data", out var data)) throw new IOException("The answer could not be read.");
            var rows = new List<JsonElement>();
            if (data.ValueKind != JsonValueKind.Array) return rows;
            foreach (var row in data.EnumerateArray())
            {
                if (Json.Text(row, "id") != null) rows.Add(row);
            }
            return rows;
        }

        /// <summary>The command to do now, or null when it was already done here (the API hands one out again
        /// when it did not hear the answer).</summary>
        internal Command? Take(JsonElement row)
        {
            var id = Json.Text(row, "id")!;
            _last = id;
            if (!_handled.Add(id)) return null;
            _handledOrder.Enqueue(id);
            if (_handledOrder.Count > 500) _handled.Remove(_handledOrder.Dequeue());
            return new Command(id, Json.Text(row, "name") ?? "", row.TryGetProperty("value", out var value) ? Json.Plain(value) : null);
        }

        internal void Done(Command command) => _unanswered.Add(command.Id);

        /// <summary>Tell the Space what was done. Gone or too late: nothing more to say. Anything else: say it again next round.</summary>
        internal async Task AnswerAsync()
        {
            var waiting = _unanswered;
            _unanswered = new List<string>();
            foreach (var done in waiting)
            {
                var status = 0;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, _ack.Replace("{command}", Uri.EscapeDataString(done)));
                    request.Content = new ByteArrayContent(Array.Empty<byte>());
                    status = (await Core.SendAsync(_http, request, Token, _timeout).ConfigureAwait(false)).Status;
                }
                catch (Exception away) when (Core.Away(away))
                {
                }
                if (!(status >= 200 && status < 300 || status == 404 || status == 409)) _unanswered.Add(done);
            }
        }
    }

    /// <summary>What <see cref="BoodskapClient.OnCommand(Func{Command, Task}, TimeSpan?, bool)"/> returns. Stop it to stop listening.</summary>
    public sealed class Listening : IAsyncDisposable, IDisposable
    {
        private static readonly AsyncLocal<Listening?> Inside = new AsyncLocal<Listening?>();

        private readonly BoodskapClient _client;
        private readonly Commands _commands;
        private readonly Func<Command, Task> _handler;
        private readonly TimeSpan _every;
        private volatile bool _stopped;
        // What the held connection hands over, and null to wake the listener (ask now, or stop).
        private readonly Channel<JsonElement?> _rows = Channel.CreateUnbounded<JsonElement?>();
        private readonly Held? _held;
        private readonly Task _task;

        internal Listening(BoodskapClient client, Commands commands, Func<Command, Task> handler, TimeSpan every, bool hold)
        {
            _client = client;
            _commands = commands;
            _handler = handler;
            _every = every < TimeSpan.FromSeconds(0.1) ? TimeSpan.FromSeconds(0.1) : every;
            if (hold)
            {
                _held = new Held(commands.SocketUrl, commands.Token, client.Timeout, client.Retry, client.MaxRetry, row => _rows.Writer.TryWrite(row), () => _rows.Writer.TryWrite(null));
            }
            _task = Task.Run(ListenAsync);
        }

        /// <summary>Stop listening, and return when it has: a question already on its way is answered, and every
        /// command that was taken is run, never taken and then forgotten. A command asked from now on waits
        /// for the next OnCommand.</summary>
        public async Task StopAsync()
        {
            _stopped = true;
            if (_held != null) await _held.StopAsync().ConfigureAwait(false);
            _rows.Writer.TryWrite(null);
            // Called by the handler itself: it cannot wait for its own end.
            if (Inside.Value == this) return;
            await Task.WhenAny(_task, Task.Delay(_client.Timeout + _client.Timeout + TimeSpan.FromSeconds(3))).ConfigureAwait(false);
        }

        /// <summary>The same, for a program that does not await.</summary>
        public void Stop() => Task.Run(StopAsync).GetAwaiter().GetResult();

        public ValueTask DisposeAsync() => new ValueTask(StopAsync());

        public void Dispose() => Stop();

        private async Task ListenAsync()
        {
            Inside.Value = this;
            var wait = _every;
            while (!_stopped)
            {
                try
                {
                    // While the connection is held, commands come by themselves; what was done is still told.
                    if (_held != null && _held.Ready) await _commands.AnswerAsync().ConfigureAwait(false);
                    else await RoundAsync().ConfigureAwait(false);
                    wait = _every;
                }
                catch (ProblemException never)
                {
                    // A wrong token, no such Space: this will never work, so stop asking.
                    _stopped = true;
                    _client.Tell(never);
                    break;
                }
                catch (Exception away) when (Core.Away(away) || away is JsonException)
                {
                    wait = Core.Longer(wait, _client.Retry, _client.MaxRetry);
                }
                await HandedAsync(wait).ConfigureAwait(false);
            }
            // Stopped: what the connection handed over before it said goodbye is still run.
            if (_held != null) await _held.StopAsync().ConfigureAwait(false);
            await HandedAsync(TimeSpan.Zero).ConfigureAwait(false);
            await _commands.AnswerAsync().ConfigureAwait(false);
        }

        /// <summary>Do what the held connection handed over; wait up to `wait` for the first.</summary>
        private async Task HandedAsync(TimeSpan wait)
        {
            JsonElement? row;
            if (wait > TimeSpan.Zero && !_stopped)
            {
                using var limit = new CancellationTokenSource(wait);
                try
                {
                    row = await _rows.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            else if (!_rows.Reader.TryRead(out row))
            {
                return;
            }
            while (true)
            {
                if (row is JsonElement handed)
                {
                    await DoAsync(handed).ConfigureAwait(false);
                    await _commands.AnswerAsync().ConfigureAwait(false);
                }
                if (!_rows.Reader.TryRead(out row)) return;
            }
        }

        private async Task DoAsync(JsonElement row)
        {
            var command = _commands.Take(row);
            if (command == null) return;
            try
            {
                await _handler(command).ConfigureAwait(false);
            }
            catch (Exception why)
            {
                _client.Tell(new BoodskapException("The command \"" + command.Name + "\" was not done: " + why.Message, 0, why));
                return;
            }
            _commands.Done(command);
        }

        private async Task RoundAsync()
        {
            await _commands.AnswerAsync().ConfigureAwait(false);
            // What was taken is run, also when Stop came while the question was on its way.
            foreach (var row in await _commands.AskAsync().ConfigureAwait(false)) await DoAsync(row).ConfigureAwait(false);
            await _commands.AnswerAsync().ConfigureAwait(false);
        }
    }
}
