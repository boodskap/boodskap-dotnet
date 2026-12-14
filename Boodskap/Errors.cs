// SPDX-License-Identifier: Apache-2.0
using System;
using System.Text.Json;

namespace Boodskap
{
    /// <summary>The message was not delivered and will not be, or a command was not done.</summary>
    public class BoodskapException : Exception
    {
        public BoodskapException(string message, int status = 0, Exception? inner = null) : base(message, inner)
        {
            Status = status;
        }

        /// <summary>The HTTP status of the API's answer. 0 when there was none.</summary>
        public int Status { get; }
    }

    /// <summary>The API refused, and said why (RFC 9457 problem details).</summary>
    public class ProblemException : BoodskapException
    {
        public ProblemException(string message, int status, JsonElement problem) : base(message, status)
        {
            Problem = problem;
            Type = Json.Text(problem, "type") ?? "about:blank";
            Title = Json.Text(problem, "title") ?? "";
            Detail = Json.Text(problem, "detail");
            Meter = Json.Text(problem, "meter");
            RequestId = Json.Text(problem, "requestId");
            Used = Json.NumberOf(problem, "used");
            Limit = Json.NumberOf(problem, "limit");
        }

        public string Type { get; }
        public string Title { get; }
        public string? Detail { get; }
        /// <summary>On 429: which limit was reached, for example messagesPerMonth.</summary>
        public string? Meter { get; }
        public double? Used { get; }
        public double? Limit { get; }
        public string? RequestId { get; }
        /// <summary>The whole answer. Undefined when the API's answer was not a problem document.</summary>
        public JsonElement Problem { get; }
    }

    /// <summary>A limit of the plan is reached. Sending again does not help until it is raised or the period ends.</summary>
    public class LimitException : ProblemException
    {
        public LimitException(int status, JsonElement problem)
            : base(Json.Text(problem, "detail") ?? "The limit " + Json.Text(problem, "meter") + " is reached.", status, problem)
        {
        }

        /// <summary>Which limit, for example messagesPerMonth.</summary>
        public new string Meter => base.Meter ?? "";
    }
}
