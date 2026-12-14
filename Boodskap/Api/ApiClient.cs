// SPDX-License-Identifier: Apache-2.0
using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Boodskap.Api
{
    /// <summary>The whole public API, as a person or an API key calls it: one method for each operation,
    /// written from the API's own description (ApiClient.g.cs). A body is a dictionary, a list, a JsonNode or
    /// a JsonElement; an answer is a JsonElement (undefined when the API sent no JSON). A refusal is a
    /// <see cref="ProblemException"/>; at a plan limit a <see cref="LimitException"/>. Nothing is tried twice.</summary>
    public partial class ApiClient : IDisposable
    {
        private static readonly Regex Shape = new Regex("^(https?://[^/]+)(?:/v1/spaces/([^/]+))?$", RegexOptions.CultureInvariant);

        private readonly HttpClient _http;
        private readonly bool _ours;
        private readonly string _bearer;

        /// <param name="address">The API's address, or a Space address (<c>&lt;API&gt;/v1/spaces/&lt;key&gt;</c>).</param>
        /// <param name="bearer">An API key of the Space, or a signed-in person's token.</param>
        /// <param name="http">Your own HttpClient, when you have one to share.</param>
        public ApiClient(string address, string bearer, HttpClient? http = null)
        {
            var match = Shape.Match((address ?? "").Trim().TrimEnd('/'));
            if (!match.Success) throw new ArgumentException("\"" + address + "\" is not the API's address or a Space address (https://<api host>/v1/spaces/<space>).");
            if (string.IsNullOrEmpty(bearer)) throw new ArgumentException("A key is needed: an API key of the Space.");
            Address = match.Groups[1].Value;
            SpaceKey = match.Groups[2].Success ? Uri.UnescapeDataString(match.Groups[2].Value) : null;
            _bearer = bearer;
            _ours = http == null;
            _http = http ?? new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        }

        /// <summary>The API's address, without a path.</summary>
        public string Address { get; }

        /// <summary>The key of the Space, when the client was made from a Space address: what the methods take as <c>key</c>.</summary>
        public string? SpaceKey { get; }

        /// <summary>How long one call may take.</summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

        public void Dispose()
        {
            if (_ours) _http.Dispose();
            GC.SuppressFinalize(this);
        }

        /// <summary>One call. The generated methods all end here.</summary>
        protected async Task<JsonElement> CallAsync(string method, string path, (string, object?)[]? inPath, (string, object?)[]? query, object? body, string? idempotencyKey, string? ifMatch, CancellationToken cancel)
        {
            var url = new StringBuilder(Address);
            var filled = path;
            foreach (var (name, value) in inPath ?? Array.Empty<(string, object?)>())
            {
                var text = Said(value);
                if (string.IsNullOrEmpty(text)) throw new ArgumentException("\"" + name + "\" is needed.");
                filled = filled.Replace("{" + name + "}", Uri.EscapeDataString(text));
            }
            url.Append(filled);
            var first = true;
            foreach (var (name, value) in query ?? Array.Empty<(string, object?)>())
            {
                if (value == null) continue;
                url.Append(first ? '?' : '&').Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(Said(value)));
                first = false;
            }
            using var request = new HttpRequestMessage(new HttpMethod(method), url.ToString());
            if (body != null)
            {
                request.Content = new ByteArrayContent(Json.Bytes(body));
                request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            }
            if (idempotencyKey != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            if (ifMatch != null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            var answer = await Core.SendAsync(_http, request, _bearer, Timeout, cancel).ConfigureAwait(false);
            if (!answer.Ok) throw Core.ProblemOf(answer);
            return Json.Parse(answer.Body);
        }

        private static string Said(object? value)
        {
            switch (value)
            {
                case null: return "";
                case string text: return text;
                case bool flag: return flag ? "true" : "false";
                case IFormattable number: return number.ToString(null, CultureInfo.InvariantCulture);
                default: return value.ToString() ?? "";
            }
        }
    }
}
