#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Pushee
{
    /// <summary>Contract retry rules: exponential backoff with equal jitter, and `Retry-After`.</summary>
    internal static class Backoff
    {
        public const long BaseMs = 1_000;
        public const long CapMs = 5 * 60_000;

        /// <summary>Upper bound for a server's Retry-After, so a broken header cannot park the queue for days.</summary>
        public const long MaxRetryAfterSeconds = 24 * 60 * 60;

        /// <summary>
        /// Attempt 0 waits 0.5-1 s, attempt 1 1-2 s, 2 2-4 s ... capped at 5 minutes (contract, retry
        /// rules: "1 s, 2 s, 4 s ... capped at a few minutes").
        /// </summary>
        public static long Delay(int attempt, double random)
        {
            double exp = Math.Min(CapMs, BaseMs * Math.Pow(2, Math.Max(0, attempt)));
            double r = Math.Max(0, Math.Min(1, random));
            // Math.Floor(x + 0.5) rounds half up like JavaScript's Math.round.
            return (long)Math.Floor(exp / 2 + r * (exp / 2) + 0.5);
        }

        /// <summary>`Retry-After` is an integer number of seconds (contract). Anything else is ignored.</summary>
        public static long? ParseRetryAfter(string? header)
        {
            if (header == null)
            {
                return null;
            }

            string trimmed = header.Trim();
            if (!Regex.IsMatch(trimmed, "^[0-9]+\\z"))
            {
                return null;
            }

            if (!long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds))
            {
                return MaxRetryAfterSeconds;
            }

            return Math.Min(seconds, MaxRetryAfterSeconds);
        }
    }

    internal enum OutcomeKind
    {
        Ok,
        Retry,
        Unauthenticated,
        Limit,
        Fail,
    }

    /// <summary>What the SDK does with a response, following the contract's retry table.</summary>
    internal sealed class ApiOutcome
    {
        private ApiOutcome(OutcomeKind kind, int? status, object? body, long? retryAfterSeconds, string? code, IReadOnlyList<string> fields)
        {
            Kind = kind;
            Status = status;
            Body = body;
            RetryAfterSeconds = retryAfterSeconds;
            Code = code;
            Fields = fields;
        }

        public OutcomeKind Kind { get; }

        public int? Status { get; }

        public object? Body { get; }

        public long? RetryAfterSeconds { get; }

        public string? Code { get; }

        public IReadOnlyList<string> Fields { get; }

        public static ApiOutcome Ok(int status, object? body) => new ApiOutcome(OutcomeKind.Ok, status, body, null, null, Array.Empty<string>());

        public static ApiOutcome Retry(int? status, long? retryAfterSeconds) => new ApiOutcome(OutcomeKind.Retry, status, null, retryAfterSeconds, null, Array.Empty<string>());

        public static ApiOutcome Unauthenticated() => new ApiOutcome(OutcomeKind.Unauthenticated, 401, null, null, null, Array.Empty<string>());

        public static ApiOutcome Limit(string code) => new ApiOutcome(OutcomeKind.Limit, 402, null, null, code, Array.Empty<string>());

        public static ApiOutcome Fail(int status, IReadOnlyList<string> fields) => new ApiOutcome(OutcomeKind.Fail, status, null, null, null, fields);

        /// <summary>Maps a status code to the contract's retry table.</summary>
        public static ApiOutcome Classify(int status, object? body, string? retryAfter)
        {
            if (status >= 200 && status < 300)
            {
                return Ok(status, body);
            }

            if (status == 429)
            {
                return Retry(status, Backoff.ParseRetryAfter(retryAfter));
            }

            if (status >= 500)
            {
                return Retry(status, null);
            }

            if (status == 401)
            {
                return Unauthenticated();
            }

            var map = body as IDictionary<string, object?>;
            if (status == 402)
            {
                string code = map != null && map.TryGetValue("code", out object? c) && c is string s ? s : "payment_required";
                return Limit(code);
            }

            var fields = new List<string>();
            if (map != null && map.TryGetValue("errors", out object? errors) && errors is IDictionary<string, object?> errorMap)
            {
                fields.AddRange(errorMap.Keys);
            }

            return Fail(status, fields);
        }
    }

    internal sealed class ApiRequest
    {
        public ApiRequest(string method, string path, object? body, string? deviceSecret)
        {
            Method = method;
            Path = path;
            Body = body;
            DeviceSecret = deviceSecret;
        }

        public string Method { get; }

        public string Path { get; }

        /// <summary>Serialized as JSON; null sends no body.</summary>
        public object? Body { get; }

        /// <summary>Sent as `X-Pushee-Device-Secret` (identity, tags, events).</summary>
        public string? DeviceSecret { get; }

        public static Dictionary<string, string> Headers(string appKey, string? deviceSecret)
        {
            var headers = new Dictionary<string, string>
            {
                ["Accept"] = "application/json",
                ["Content-Type"] = "application/json",
                ["X-Pushee-App-Key"] = appKey,
            };
            if (deviceSecret != null)
            {
                headers["X-Pushee-Device-Secret"] = deviceSecret;
            }

            return headers;
        }
    }

    internal sealed class Logger
    {
        private readonly ILogSink _sink;

        public Logger(ILogSink sink, PusheeLogLevel level = PusheeLogLevel.Warn)
        {
            _sink = sink;
            Level = level;
        }

        public PusheeLogLevel Level { get; set; }

        public void Debug(string message) => Write(PusheeLogLevel.Debug, message);

        public void Info(string message) => Write(PusheeLogLevel.Info, message);

        public void Warn(string message) => Write(PusheeLogLevel.Warn, message);

        public void Error(string message) => Write(PusheeLogLevel.Error, message);

        private void Write(PusheeLogLevel level, string message)
        {
            if (Level == PusheeLogLevel.Silent || level < Level)
            {
                return;
            }

            try
            {
                _sink.Write(level, message);
            }
            catch (Exception)
            {
                // A broken log sink must not break the SDK.
            }
        }
    }
}
