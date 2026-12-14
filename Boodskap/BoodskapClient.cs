// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Boodskap
{
    /// <summary>What <see cref="BoodskapClient.Connect"/> may be told. Everything has a default.</summary>
    public sealed class BoodskapOptions
    {
        /// <summary>Send as this Thing. For API keys only: a Thing's own token already says which Thing.</summary>
        public string? Thing { get; set; }
        /// <summary>How many messages may wait while the network is away. The oldest is dropped first.</summary>
        public int QueueSize { get; set; } = 1000;
        /// <summary>The first wait before trying again. It doubles each time.</summary>
        public TimeSpan Retry { get; set; } = TimeSpan.FromSeconds(1);
        /// <summary>The longest wait between two tries.</summary>
        public TimeSpan MaxRetry { get; set; } = TimeSpan.FromSeconds(60);
        /// <summary>How long one try may take.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);
        /// <summary>Called for every message that was not delivered and every command that was not done.</summary>
        public Action<BoodskapException>? OnProblem { get; set; }
    }

    /// <summary>A Thing that sends values to its Space and does what the Space asks.
    /// Make one with <see cref="Connect"/>.</summary>
    public sealed class BoodskapClient : IAsyncDisposable, IDisposable
    {
        private readonly HttpClient _http;
        private readonly string _space;
        private readonly string _url;
        private readonly string _token;
        private readonly string? _asThing;
        private readonly int _queueSize;
        private readonly Action<BoodskapException>? _onProblem;
        private readonly object _gate = new object();
        private readonly Queue<Item> _queue = new Queue<Item>();
        private readonly CancellationTokenSource _closing = new CancellationTokenSource();
        private Item? _sending;
        private Task? _worker;
        private bool _closed;
        private TaskCompletionSource<bool>? _idle;
        private Commands? _commands;
        private Listening? _listening;

        private BoodskapClient(string spaceAddress, string thingToken, BoodskapOptions options)
        {
            _space = Core.SpaceUrl(spaceAddress);
            _token = Core.CheckToken(thingToken);
            _asThing = string.IsNullOrEmpty(options.Thing) ? null : options.Thing;
            _url = _space + "/messages" + (_asThing != null ? "?thing=" + Uri.EscapeDataString(_asThing) : "");
            _queueSize = Math.Max(1, options.QueueSize);
            Retry = options.Retry;
            MaxRetry = options.MaxRetry;
            Timeout = options.Timeout;
            _onProblem = options.OnProblem;
            // Each try has its own time limit; the client itself has none.
            _http = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            // A short program that ends right after Send still delivers what it queued.
            AppDomain.CurrentDomain.ProcessExit += AtExit;
        }

        internal TimeSpan Retry { get; }
        internal TimeSpan MaxRetry { get; }
        internal TimeSpan Timeout { get; }

        /// <summary>Make a client from the Space address and a Thing token. Both are on the Thing's page.</summary>
        public static BoodskapClient Connect(string spaceAddress, string thingToken, BoodskapOptions? options = null)
            => new BoodskapClient(spaceAddress, thingToken, options ?? new BoodskapOptions());

        /// <summary>Queue a message and return at once. Each name becomes a Signal. It is delivered in the
        /// background, in order; a message that could not be delivered is said to OnProblem
        /// (<see cref="LimitException"/> at a plan limit). Throws when the client is closed.</summary>
        public void Send(IDictionary<string, object?> values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            Queue(() => new Item(Json.Bytes(values), "application/json"), out var refused);
            if (refused != null) throw refused;
        }

        /// <summary>Queue a message written as text: <c>temperature=21.5</c>, a line of CSV, a bare number.</summary>
        public void Send(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            Queue(() => new Item(Core.Utf8(text), "text/plain"), out var refused);
            if (refused != null) throw refused;
        }

        /// <summary>Send a message and wait until the API has accepted it: the task ends with the API's answer,
        /// or with why the message was not taken. It goes through the same queue, so the order of what was
        /// sent stays. Cancelling stops the waiting, not the message.</summary>
        public Task<JsonElement> SendNowAsync(IDictionary<string, object?> values, CancellationToken cancel = default)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            return Waited(Queue(() => new Item(Json.Bytes(values), "application/json"), out _), cancel);
        }

        /// <summary>The same, for a message written as text.</summary>
        public Task<JsonElement> SendNowAsync(string text, CancellationToken cancel = default)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            return Waited(Queue(() => new Item(Core.Utf8(text), "text/plain"), out _), cancel);
        }

        private static Task<JsonElement> Waited(Task<JsonElement> queued, CancellationToken cancel)
            => cancel.CanBeCanceled && !queued.IsCompleted ? queued.WaitAsync(cancel) : queued;

        /// <summary>`refused`: why nothing was queued (closed, or nothing to send).</summary>
        private Task<JsonElement> Queue(Func<Item> make, out BoodskapException? refused)
        {
            Item item;
            Item? dropped = null;
            refused = null;
            lock (_gate)
            {
                try
                {
                    if (_closed) throw new BoodskapException("This client is closed.");
                    item = make();
                }
                catch (BoodskapException why)
                {
                    refused = why;
                    return Task.FromException<JsonElement>(why);
                }
                _queue.Enqueue(item);
                if (_queue.Count > _queueSize) dropped = _queue.Dequeue();
                if (_worker == null) _worker = Task.Run(WorkAsync);
            }
            if (dropped != null) Fail(dropped, new BoodskapException("Dropped: too many messages were waiting to be sent."));
            return item.Done.Task;
        }

        /// <summary>Do what the Space asks. The handler is called for each command, in order. When it ends, the
        /// Space is told it was done. If it throws, the Space is not told, and OnProblem hears why. A connection
        /// is held open, so a command arrives the moment it is sent; while it is away (or with hold: false) the
        /// Thing asks every `every` (2 seconds). Needs the Thing's own token.</summary>
        public Listening OnCommand(Func<Command, Task> handler, TimeSpan? every = null, bool hold = true)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (_asThing != null) throw new InvalidOperationException(Core.NotTheThingsToken);
            lock (_gate)
            {
                if (_closed) throw new BoodskapException("This client is closed.");
            }
            _listening?.Stop(); // one listener at a time: two would take each other's commands
            _commands ??= new Commands(_http, _space, _token, Timeout);
            _listening = new Listening(this, _commands, handler, every ?? TimeSpan.FromSeconds(2), hold);
            return _listening;
        }

        /// <summary>The same, with a handler that does not await.</summary>
        public Listening OnCommand(Action<Command> handler, TimeSpan? every = null, bool hold = true)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            return OnCommand(command =>
            {
                handler(command);
                return Task.CompletedTask;
            }, every, hold);
        }

        /// <summary>How many messages wait to be delivered.</summary>
        public int Pending
        {
            get
            {
                lock (_gate)
                {
                    return _queue.Count + (_sending != null ? 1 : 0);
                }
            }
        }

        /// <summary>Wait until everything queued is delivered or given up on. False when `timeout` was not enough.</summary>
        public async Task<bool> FlushAsync(TimeSpan? timeout = null)
        {
            Task waiting;
            lock (_gate)
            {
                if (_queue.Count == 0 && _sending == null) return true;
                _idle ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting = _idle.Task;
            }
            if (timeout == null)
            {
                await waiting.ConfigureAwait(false);
                return true;
            }
            return await Task.WhenAny(waiting, Task.Delay(timeout.Value)).ConfigureAwait(false) == waiting;
        }

        /// <summary>The same, for a program that does not await.</summary>
        public bool Flush(TimeSpan? timeout = null) => Task.Run(() => FlushAsync(timeout)).GetAwaiter().GetResult();

        /// <summary>Stop. Messages still waiting are refused; listening stops.</summary>
        public async Task CloseAsync()
        {
            List<Item> waiting;
            Task? worker;
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                waiting = new List<Item>(_queue);
                _queue.Clear();
                worker = _worker;
            }
            AppDomain.CurrentDomain.ProcessExit -= AtExit;
            _closing.Cancel();
            foreach (var item in waiting) Fail(item, new BoodskapException("This client was closed before the message was sent."));
            if (_listening != null) await _listening.StopAsync().ConfigureAwait(false);
            // The try that is on its way gets its answer, then nothing is left that needs the connection.
            if (worker != null) await Task.WhenAny(worker, Task.Delay(Timeout + TimeSpan.FromSeconds(1))).ConfigureAwait(false);
            _http.Dispose();
        }

        /// <summary>The same, for a program that does not await.</summary>
        public void Close() => Task.Run(CloseAsync).GetAwaiter().GetResult();

        /// <summary>Delivers what is queued, then closes: <c>await using</c> loses nothing.</summary>
        public async ValueTask DisposeAsync()
        {
            await FlushAsync().ConfigureAwait(false);
            await CloseAsync().ConfigureAwait(false);
        }

        /// <summary>Delivers what is queued, then closes.</summary>
        public void Dispose()
        {
            Flush();
            Close();
        }

        private void AtExit(object? sender, EventArgs e)
        {
            bool closed;
            lock (_gate)
            {
                closed = _closed;
            }
            if (!closed) Flush(TimeSpan.FromSeconds(10));
        }

        private void Fail(Item item, BoodskapException error)
        {
            item.Done.TrySetException(error);
            // Nobody may be looking at the task: a message not delivered is said through OnProblem.
            _ = item.Done.Task.Exception;
            Tell(error);
        }

        internal void Tell(BoodskapException error)
        {
            try
            {
                _onProblem?.Invoke(error);
            }
            catch (Exception)
            {
                // A broken callback must not stop the queue or the listening.
            }
        }

        private async Task<Outcome> TryAsync(Item item)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _url);
            request.Content = new ByteArrayContent(item.Body);
            request.Content.Headers.TryAddWithoutValidation("Content-Type", item.ContentType);
            request.Headers.TryAddWithoutValidation("Idempotency-Key", item.Key);
            return Core.OutcomeOf(await Core.SendAsync(_http, request, _token, Timeout).ConfigureAwait(false));
        }

        /// <summary>True when the client was closed within `wait`.</summary>
        private async Task<bool> ClosedWithinAsync(TimeSpan wait)
        {
            try
            {
                await Task.Delay(wait, _closing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return true;
            }
            return _closing.IsCancellationRequested;
        }

        private async Task WorkAsync()
        {
            var wait = Retry;
            while (true)
            {
                Item item;
                lock (_gate)
                {
                    if (_closed || _queue.Count == 0)
                    {
                        _sending = null;
                        _worker = null;
                        Idle();
                        return;
                    }
                    item = _sending = _queue.Dequeue();
                }
                Outcome result;
                while (true)
                {
                    try
                    {
                        result = await TryAsync(item).ConfigureAwait(false);
                    }
                    catch (Exception away) when (Core.Away(away))
                    {
                        result = new Outcome(Kind.Retry);
                    }
                    catch (Exception broken)
                    {
                        result = new Outcome(Kind.Fail, error: new BoodskapException(broken.Message, 0, broken));
                    }
                    if (result.Kind != Kind.Retry) break;
                    // Sleep, but wake at once when the client is closed.
                    if (await ClosedWithinAsync(Core.Pause(wait, result.After, MaxRetry)).ConfigureAwait(false)) break;
                    wait = TimeSpan.FromTicks(Math.Min(MaxRetry.Ticks, wait.Ticks * 2));
                }
                var behind = new List<Item>();
                if (result.Kind == Kind.Ok)
                {
                    item.Done.TrySetResult(result.Answer);
                    wait = Retry;
                }
                else if (result.Kind == Kind.Retry)
                {
                    // Closed while waiting.
                    Fail(item, new BoodskapException("This client was closed before the message was sent."));
                }
                else
                {
                    Fail(item, result.Error!);
                    if (result.Kind == Kind.Limit)
                    {
                        // At a plan limit the ones behind it would be refused too. They are not even tried.
                        lock (_gate)
                        {
                            behind.AddRange(_queue);
                            _queue.Clear();
                        }
                    }
                }
                foreach (var waiting in behind) Fail(waiting, result.Error!);
                lock (_gate)
                {
                    _sending = null;
                    if (_queue.Count == 0) Idle();
                }
            }
        }

        /// <summary>Nothing waits and nothing is on its way: whoever waits in Flush goes on. Called with the lock held.</summary>
        private void Idle()
        {
            var idle = _idle;
            _idle = null;
            idle?.TrySetResult(true);
        }
    }
}
