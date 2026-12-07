#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Pushee
{
    /// <summary>
    /// The platform layer (MAUI, Unity, tests): push token, permission, device facts and what happened
    /// to pushes. Events may be raised on any thread; the client serializes them.
    /// </summary>
    public interface IPusheePlatform
    {
        Task<DeviceInfo> GetDeviceInfoAsync();

        Task<PermissionStatus> GetPermissionStatusAsync();

        /// <summary>iOS: alert, sound, badge. Android 13+: POST_NOTIFICATIONS. Returns the resulting status.</summary>
        Task<PermissionStatus> RequestPermissionAsync();

        /// <summary>iOS: the APNs device token as lowercase hex. Android: the FCM registration token. Null if unavailable yet.</summary>
        Task<string?> GetPushTokenAsync();

        /// <summary>Android: `FirebaseMessaging.deleteToken()` (401 recovery). iOS: no-op.</summary>
        Task DeletePushTokenAsync();

        /// <summary>Events seen before the client listened (cold start from a tap); the buffer is emptied.</summary>
        IReadOnlyList<BufferedNotification> TakePendingEvents();

        event Action<string> PushTokenChanged;

        event Action<NativeNotification> NotificationReceived;

        event Action<NativeNotification> NotificationOpened;

        /// <summary>The app came to the foreground (permission is re-checked, failed calls are retried).</summary>
        event Action Foregrounded;
    }

    /// <summary>
    /// Keychain (iOS, AfterFirstUnlockThisDeviceOnly) / Keystore-backed storage (Android, excluded from
    /// backup). A read that fails must throw, never return null: a "missing" secret is regenerated, and
    /// a new secret for a token the server knows locks the device out (contract, rule 3).
    /// </summary>
    public interface ISecureStore
    {
        Task<string?> GetAsync(string key);

        Task SetAsync(string key, string value);

        Task DeleteAsync(string key);
    }

    public sealed class HttpRequestData
    {
        public HttpRequestData(string method, string url, IReadOnlyDictionary<string, string> headers, string? body)
        {
            Method = method;
            Url = url;
            Headers = headers;
            Body = body;
        }

        public string Method { get; }

        public string Url { get; }

        public IReadOnlyDictionary<string, string> Headers { get; }

        /// <summary>JSON, or null for a request without a body.</summary>
        public string? Body { get; }
    }

    public sealed class HttpResult
    {
        public HttpResult(int status, string body, string? retryAfter = null)
        {
            Status = status;
            Body = body ?? string.Empty;
            RetryAfter = retryAfter;
        }

        public int Status { get; }

        public string Body { get; }

        /// <summary>The raw `Retry-After` header, if any.</summary>
        public string? RetryAfter { get; }
    }

    /// <summary>Sends one request. Throws on network failure, timeout or TLS errors (those are retried).</summary>
    public interface IHttpTransport
    {
        Task<HttpResult> SendAsync(HttpRequestData request, CancellationToken cancellationToken);
    }

    public interface IScheduler
    {
        DateTimeOffset Now { get; }

        /// <summary>Runs <paramref name="action"/> once after <paramref name="delay"/>; disposing the handle cancels it.</summary>
        IDisposable Schedule(TimeSpan delay, Action action);
    }

    public interface IRandomSource
    {
        /// <summary>Cryptographically secure random bytes (the device secret is made from them).</summary>
        byte[] GetBytes(int count);

        /// <summary>A random UUID (the `device_id`).</summary>
        string NewUuid();

        /// <summary>A value in [0, 1] for backoff jitter (not security relevant).</summary>
        double NextDouble();
    }

    /// <summary>
    /// Receives log lines. The SDK only ever passes messages it composed itself: status codes, error
    /// codes, field names; never the device secret, a push token, the app key, an identity hash or a body.
    /// </summary>
    public interface ILogSink
    {
        void Write(PusheeLogLevel level, string message);
    }
}
