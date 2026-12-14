// SPDX-License-Identifier: Apache-2.0
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Boodskap
{
    internal enum Kind { Ok, Retry, Limit, Fail }

    /// <summary>What one try came to.</summary>
    internal readonly struct Outcome
    {
        internal Outcome(Kind kind, JsonElement answer = default, TimeSpan? after = null, BoodskapException? error = null)
        {
            Kind = kind;
            Answer = answer;
            After = after;
            Error = error;
        }

        internal Kind Kind { get; }
        internal JsonElement Answer { get; }
        /// <summary>How long the server asked us to wait, when it did.</summary>
        internal TimeSpan? After { get; }
        internal BoodskapException? Error { get; }
    }

    /// <summary>One answer of the API, read whole.</summary>
    internal readonly struct Answer
    {
        internal Answer(int status, string contentType, string? retryAfter, byte[] body)
        {
            Status = status;
            ContentType = contentType;
            RetryAfter = retryAfter;
            Body = body;
        }

        internal int Status { get; }
        internal string ContentType { get; }
        internal string? RetryAfter { get; }
        internal byte[] Body { get; }
        internal bool Ok => Status >= 200 && Status < 300;
    }

    /// <summary>One message waiting to be sent. The key stays the same over every try, so it is never counted twice.</summary>
    internal sealed class Item
    {
        internal Item(byte[] body, string contentType)
        {
            if (body.All(b => b == ' ' || b == '\t' || b == '\r' || b == '\n')) throw new BoodskapException("There is nothing to send.");
            Body = body;
            ContentType = contentType;
        }

        internal byte[] Body { get; }
        internal string ContentType { get; }
        /// <summary>Random, never a counter: a program that starts again must not repeat an old key.</summary>
        internal string Key { get; } = Guid.NewGuid().ToString();
        internal TaskCompletionSource<JsonElement> Done { get; } = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>What sending and listening share: one HTTP try, and what its answer means.</summary>
    internal static class Core
    {
        // The one 429 that means "slow down and try again" and not "a limit of your plan is reached".
        internal const string SlowDown = "apiRequestsPerMinute";
        internal const string Agent = "boodskap-dotnet/0.1.0";
        internal const string NotTheThingsToken = "OnCommand needs the Thing's own token, not an API key with a Thing's name.";

        private static readonly Regex Space = new Regex("^https?://[^/]+/v1/spaces/[^/]+$", RegexOptions.CultureInvariant);

        internal static string SpaceUrl(string address)
        {
            var url = (address ?? "").Trim().TrimEnd('/');
            if (!Space.IsMatch(url)) throw new ArgumentException("\"" + address + "\" is not a Space address. It looks like https://<api host>/v1/spaces/<space>; copy it from your Space.");
            return url;
        }

        internal static string CheckToken(string token)
        {
            if (string.IsNullOrEmpty(token)) throw new ArgumentException("A token is needed: the Thing's token, from its page.");
            return token;
        }

        /// <summary>The network is away, or the answer did not come in time: worth another try.</summary>
        internal static bool Away(Exception error)
            => error is HttpRequestException || error is IOException || error is SocketException || error is WebSocketException || error is OperationCanceledException || error is TimeoutException;

        internal static async Task<Answer> SendAsync(HttpClient http, HttpRequestMessage request, string token, TimeSpan timeout, CancellationToken cancel = default)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            request.Headers.TryAddWithoutValidation("User-Agent", Agent);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(timeout);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
            var kind = response.Content.Headers.TryGetValues("Content-Type", out var kinds) ? string.Join(",", kinds) : "";
            var after = response.Headers.TryGetValues("Retry-After", out var afters) ? afters.FirstOrDefault() : null;
            return new Answer((int)response.StatusCode, kind, after, body);
        }

        /// <summary>The error an answer that is not a success stands for: a plan limit, or a problem.</summary>
        internal static ProblemException ProblemOf(Answer answer)
        {
            var problem = answer.ContentType.Contains("application/problem+json", StringComparison.OrdinalIgnoreCase) ? Json.Parse(answer.Body) : default;
            if (problem.ValueKind != JsonValueKind.Object) problem = default;
            var meter = Json.Text(problem, "meter");
            if (answer.Status == 429 && !string.IsNullOrEmpty(meter) && meter != SlowDown) return new LimitException(answer.Status, problem);
            var message = Json.Text(problem, "detail") ?? Json.Text(problem, "title");
            if (string.IsNullOrEmpty(message)) message = "The API answered " + answer.Status.ToString(CultureInfo.InvariantCulture) + ".";
            return new ProblemException(message, answer.Status, problem);
        }

        internal static Outcome OutcomeOf(Answer answer)
        {
            if (answer.Ok) return new Outcome(Kind.Ok, Json.Parse(answer.Body));
            var problem = ProblemOf(answer);
            if (problem is LimitException) return new Outcome(Kind.Limit, error: problem);
            if (answer.Status == 408 || answer.Status == 429 || answer.Status >= 500)
            {
                TimeSpan? after = null;
                if (double.TryParse(answer.RetryAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 && seconds < 86400) after = TimeSpan.FromSeconds(seconds);
                return new Outcome(Kind.Retry, after: after);
            }
            return new Outcome(Kind.Fail, error: problem);
        }

        /// <summary>How long to wait before the next try: what the server asked, else `wait`, a little different each time.</summary>
        internal static TimeSpan Pause(TimeSpan wait, TimeSpan? after, TimeSpan longest)
        {
            var next = after ?? TimeSpan.FromTicks((long)(wait.Ticks * (0.75 + Random.Shared.NextDouble() * 0.5)));
            return next < longest ? next : longest;
        }

        /// <summary>The network is away: ask again, less often, until it is back.</summary>
        internal static TimeSpan Longer(TimeSpan wait, TimeSpan first, TimeSpan longest)
        {
            var next = TimeSpan.FromTicks((wait > first ? wait : first).Ticks * 2);
            return next < longest ? next : longest;
        }

        internal static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
    }
}
