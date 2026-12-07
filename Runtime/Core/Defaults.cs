#nullable enable

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pushee
{
    /// <summary>The default transport: one shared <see cref="HttpClient"/>, 15 second timeout.</summary>
    public sealed class HttpClientTransport : IHttpTransport, IDisposable
    {
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

        private readonly HttpClient _client;
        private readonly bool _ownsClient;

        public HttpClientTransport()
            : this(new HttpClient { Timeout = DefaultTimeout }, true)
        {
        }

        public HttpClientTransport(HttpClient client)
            : this(client, false)
        {
        }

        private HttpClientTransport(HttpClient client, bool ownsClient)
        {
            _client = client;
            _ownsClient = ownsClient;
        }

        public async Task<HttpResult> SendAsync(HttpRequestData request, CancellationToken cancellationToken)
        {
            using (var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url))
            {
                foreach (KeyValuePair<string, string> header in request.Headers)
                {
                    // Content-Type belongs to the content, set below.
                    if (string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    message.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                if (request.Body != null)
                {
                    message.Content = new StringContent(request.Body, Encoding.UTF8, "application/json");
                }

                using (HttpResponseMessage response = await _client.SendAsync(message, cancellationToken).ConfigureAwait(false))
                {
                    string body = response.Content == null ? string.Empty : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    string? retryAfter = null;
                    if (response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values) && values != null)
                    {
                        retryAfter = string.Join(",", values);
                    }

                    return new HttpResult((int)response.StatusCode, body, retryAfter);
                }
            }
        }

        public void Dispose()
        {
            if (_ownsClient)
            {
                _client.Dispose();
            }
        }
    }

    /// <summary>Wall clock and <see cref="Timer"/>-based one-shot timers.</summary>
    public sealed class SystemScheduler : IScheduler
    {
        public DateTimeOffset Now => DateTimeOffset.UtcNow;

        public IDisposable Schedule(TimeSpan delay, Action action)
        {
            if (delay < TimeSpan.Zero)
            {
                delay = TimeSpan.Zero;
            }

            return new OneShot(delay, action);
        }

        private sealed class OneShot : IDisposable
        {
            private readonly Timer _timer;
            private int _state;

            public OneShot(TimeSpan delay, Action action)
            {
                _timer = new Timer(
                    _ =>
                    {
                        if (Interlocked.Exchange(ref _state, 1) == 0)
                        {
                            action();
                        }
                    },
                    null,
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
                _timer.Change(delay, Timeout.InfiniteTimeSpan);
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _state, 1);
                _timer.Dispose();
            }
        }
    }

    /// <summary><see cref="RandomNumberGenerator"/> for bytes, <see cref="Guid"/> for UUIDs.</summary>
    public sealed class SystemRandomSource : IRandomSource
    {
        private static readonly RandomNumberGenerator Rng = RandomNumberGenerator.Create();
        private readonly Random _jitter = new Random();
        private readonly object _gate = new object();

        public byte[] GetBytes(int count)
        {
            var bytes = new byte[count];
            lock (_gate)
            {
                Rng.GetBytes(bytes);
            }

            return bytes;
        }

        public string NewUuid()
        {
            return Guid.NewGuid().ToString("D");
        }

        public double NextDouble()
        {
            lock (_gate)
            {
                return _jitter.NextDouble();
            }
        }
    }

    /// <summary>Writes `[Pushee] message` to the console.</summary>
    public sealed class ConsoleLogSink : ILogSink
    {
        public void Write(PusheeLogLevel level, string message)
        {
            Console.WriteLine("[Pushee] " + level.ToString().ToLowerInvariant() + ": " + message);
        }
    }
}
