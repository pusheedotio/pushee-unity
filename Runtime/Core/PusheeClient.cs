#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Pushee
{
    /// <summary>
    /// The Pushee client: registration, identity, tags, custom and delivery events, the offline queue
    /// and privacy consent, as docs/sdk-contract.md describes them.
    ///
    /// Threading: every piece of state is touched only on an internal serial strand (an exclusive
    /// <see cref="TaskScheduler"/>), so public methods and platform callbacks may arrive on any thread.
    /// Between two awaits the client's code runs alone, like on a JavaScript event loop. Notification
    /// listeners and the identity hash provider are called on that strand (a background thread):
    /// marshal to your UI thread yourself.
    /// </summary>
    public sealed partial class PusheeClient : IDisposable
    {
        private const string ApiHost = "https://pushee.io";

        /// <summary>Contract retry rules: after a 402 wait at least one hour before registering this device again.</summary>
        internal const long LimitBackoffMs = 60 * 60_000;

        /// <summary>Contract rule 15: a `received` hours later is pointless; queued delivery events are dropped after this.</summary>
        internal const long EventTtlMs = 60 * 60_000;

        internal const int MaxQueuedEvents = 200;

        /// <summary>Custom events waiting longer than this are dropped.</summary>
        internal const long CustomEventTtlMs = 24 * 60 * 60_000;

        /// <summary>At most this many custom events wait in the queue; the oldest is dropped first.</summary>
        internal const int MaxQueuedCustomEvents = 1_000;

        /// <summary>Calls kept in memory while privacy consent is missing.</summary>
        internal const int MaxDeferredCalls = 200;

        /// <summary>Events tracked within this time after an open/click carry that notification id.</summary>
        internal const long AttributionWindowMs = 24 * 60 * 60_000;

        private const int MaxUndelivered = 20;
        private const string LiveActivitiesUnsupported = "Live Activities need the native Swift SDK (sdks/swift); this SDK does not support them.";

        private readonly IPusheePlatform _platform;
        private readonly ISecureStore _store;
        private readonly IHttpTransport _transport;
        private readonly IScheduler _scheduler;
        private readonly IRandomSource _random;
        private readonly Logger _log;
        private readonly TaskFactory _strand;
        private readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(15);

        private PusheeOptions _options = new PusheeOptions();
        private string _appKey = string.Empty;
        private Task? _initTask;
        private DeviceCredentials? _credentials;
        private DeviceInfo? _device;
        private string _appIdentifier = string.Empty;
        private string? _token;
        private bool _enabled;
        private volatile string? _subscriberId;
        private string? _externalId;
        private string? _identityHash;
        private long _blockedUntil;
        private LastOpened? _lastOpened;
        private bool _subscribed;

        private bool _registerRequested;
        private PusheeException? _registrationError;
        private bool _limitLogged;
        private bool _tokenRecoveryTried;
        private bool _identityRefreshDone;

        private volatile bool _consented;
        private bool _consentDecided;
        private bool _booted;
        private List<DeferredCall> _deferred = new List<DeferredCall>();

        private readonly List<Op> _queue = new List<Op>();
        private Op? _inFlight;
        private int _attempt;
        private IDisposable? _retryTimer;
        private long _retryNotBefore;
        private Task? _pumping;
        private bool _pumpAgain;

        private readonly object _listenerGate = new object();
        private readonly List<Action<PusheeNotification>> _receivedListeners = new List<Action<PusheeNotification>>();
        private readonly List<Action<PusheeNotificationOpenedEvent>> _openedListeners = new List<Action<PusheeNotificationOpenedEvent>>();
        private List<PusheeNotification> _undeliveredReceived = new List<PusheeNotification>();
        private List<PusheeNotificationOpenedEvent> _undeliveredOpened = new List<PusheeNotificationOpenedEvent>();

        public PusheeClient(
            IPusheePlatform platform,
            ISecureStore store,
            IHttpTransport? transport = null,
            IScheduler? scheduler = null,
            IRandomSource? random = null,
            ILogSink? logSink = null)
        {
            _platform = platform ?? throw new ArgumentNullException(nameof(platform));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _transport = transport ?? new HttpClientTransport();
            _scheduler = scheduler ?? new SystemScheduler();
            _random = random ?? new SystemRandomSource();
            _log = new Logger(logSink ?? new ConsoleLogSink());
            var pair = new ConcurrentExclusiveSchedulerPair();
            _strand = new TaskFactory(CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskContinuationOptions.None, pair.ExclusiveScheduler);
        }

        /// <summary>The subscriber id once the device is registered, else null. Safe to send to YOUR backend.</summary>
        public string? SubscriberId => _subscriberId;

        /// <summary>Whether privacy consent is given (always true without ConsentRequired).</summary>
        public bool IsConsentGiven => !_options.ConsentRequired || _consented;

        private long NowMs => _scheduler.Now.ToUnixTimeMilliseconds();

        // -----------------------------------------------------------------------------------------
        // Public API
        // -----------------------------------------------------------------------------------------

        /// <summary>Call once, as early as possible (a tap that launched the app is reported then).</summary>
        public Task InitAsync(PusheeOptions options)
        {
            return Run(() =>
            {
                if (_initTask != null)
                {
                    _log.Warn("InitAsync was called more than once; the first configuration stays in effect.");
                    return _initTask;
                }

                if (options == null || string.IsNullOrWhiteSpace(options.AppKey))
                {
                    return Task.FromException(new PusheeException(PusheeErrorCode.InvalidArgument, "InitAsync needs the project's public app key (AppKey)."));
                }

                _options = options;
                _appKey = options.AppKey.Trim();
                _log.Level = options.LogLevel;
                _initTask = SetUpAsync();
                return _initTask;
            });
        }

        /// <summary>Asks for notification permission. True when notifications can be shown.</summary>
        public Task<bool> RequestPermissionAsync()
        {
            return Run(async () =>
            {
                PermissionStatus status = await _platform.RequestPermissionAsync();
                bool enabled = Registration.NotificationsEnabled(status);
                UpdateEnabled(enabled);
                return enabled;
            });
        }

        /// <summary>
        /// Sets the external id (your user id). Pass <paramref name="identityHash"/> (HMAC-SHA256 of the
        /// external id with the project's identity secret, computed by YOUR server) when the project uses
        /// identity verification. Completes once the server accepted it; while offline the call waits.
        /// </summary>
        public Task<IdentityResult> LoginAsync(string externalId, string? identityHash = null)
        {
            return Run(async () =>
            {
                if (externalId == null || externalId.Trim().Length == 0)
                {
                    throw new PusheeException(PusheeErrorCode.InvalidArgument, "LoginAsync needs a non-empty external id; use LogoutAsync to clear it.");
                }

                if (externalId.Length > Validation.ExternalIdMaxLength)
                {
                    throw new PusheeException(PusheeErrorCode.InvalidArgument, "The external id is at most 255 characters.");
                }

                if (identityHash != null && !Validation.IsIdentityHash(identityHash))
                {
                    throw new PusheeException(PusheeErrorCode.InvalidArgument, "The identity hash must be 64 hexadecimal characters.");
                }

                await RequireInit();
                if (!Allowed())
                {
                    return await DeferUntilConsent(() => LoginAsync(externalId, identityHash));
                }

                await PersistIdentity(externalId, identityHash);
                return await EnqueueIdentity(externalId, identityHash);
            });
        }

        /// <summary>Clears the external id and optionally removes user-specific tags. The device stays registered.</summary>
        public Task LogoutAsync(IEnumerable<string>? removeTags = null)
        {
            List<string>? keys = removeTags?.ToList();
            return Run(async () =>
            {
                if (keys != null && keys.Count > 0)
                {
                    Validation.ValidateTags(NullTags(keys));
                }

                await RequireInit();
                if (!Allowed())
                {
                    await DeferUntilConsent(async () =>
                    {
                        await LogoutAsync(keys);
                        return true;
                    });
                    return;
                }

                await PersistIdentity(null, null);
                Task identity = EnqueueIdentity(null, null);
                Task removals = keys != null && keys.Count > 0 ? RemoveTagsAsync(keys) : Task.CompletedTask;
                await Task.WhenAll(identity, removals);
            });
        }

        /// <summary>Merges tags (null removes a key). Completes with the device's complete tag set.</summary>
        public Task<IReadOnlyDictionary<string, string>> SetTagsAsync(IDictionary<string, object?> tags)
        {
            Dictionary<string, object?>? copy = tags == null ? null : new Dictionary<string, object?>(tags);
            return Run(async () =>
            {
                Validation.ValidateTags(copy);
                await RequireInit();
                if (!Allowed())
                {
                    return await DeferUntilConsent(() => SetTagsAsync(copy!));
                }

                var op = new TagsOp(copy!);
                _queue.Add(op);
                Pump();
                return await op.Completion.Task;
            });
        }

        public Task<IReadOnlyDictionary<string, string>> RemoveTagsAsync(IEnumerable<string> keys)
        {
            return SetTagsAsync(NullTags(keys == null ? new List<string>() : keys.ToList()));
        }

        /// <summary>
        /// Tracks a custom event (`purchase`, `level_up`) for this device. Validated locally: an invalid
        /// event fails at once and is never queued. Events are batched (up to 50 per request), wait in
        /// memory until the device is registered and the network answers, and are dropped after 24
        /// hours. An event tracked within 24 hours after the user opened a Pushee notification carries
        /// that notification's id. Completes when the server accepted the event.
        /// </summary>
        public Task TrackEventAsync(string name, IDictionary<string, object?>? properties = null, double? value = null)
        {
            Dictionary<string, object?>? copy = properties == null ? null : new Dictionary<string, object?>(properties);
            return Run(async () =>
            {
                try
                {
                    Validation.ValidateCustomEvent(name, copy, value);
                }
                catch (PusheeException e)
                {
                    _log.Warn("TrackEvent: " + e.Message + " The event was not queued.");
                    throw;
                }

                await RequireInit();
                if (!Allowed())
                {
                    // Dropped like delivery events: nothing is kept for later without consent.
                    _log.Debug("No privacy consent; dropping a custom event.");
                    return;
                }

                Dictionary<string, object?> evt = Validation.BuildCustomEvent(name, copy, value, AttributedNotification());
                await EnqueueCustom(evt);
            });
        }

        /// <summary>
        /// Reports a delivery event for a Pushee notification id. The SDK already reports `received`
        /// (where the platform allows it) and `clicked` on taps; use this for custom flows only.
        /// </summary>
        public Task TrackNotificationEventAsync(string notificationId, PusheeEventType type, string? action = null)
        {
            return Run(async () =>
            {
                if (string.IsNullOrEmpty(notificationId) || notificationId.Length > 64)
                {
                    throw new PusheeException(PusheeErrorCode.InvalidArgument, "The notification id must be 1 to 64 characters.");
                }

                if (!Enum.IsDefined(typeof(PusheeEventType), type))
                {
                    throw new PusheeException(PusheeErrorCode.InvalidArgument, "The type must be received, opened or clicked.");
                }

                if (action != null && (action.Length == 0 || action.Length > 64))
                {
                    throw new PusheeException(PusheeErrorCode.InvalidArgument, "The action must be 1 to 64 characters.");
                }

                await RequireInit();
                if (!Allowed())
                {
                    // Dropped, not kept: events only matter close to the push.
                    _log.Debug("No privacy consent; dropping a " + TypeName(type) + " event.");
                    return;
                }

                if (type != PusheeEventType.Received)
                {
                    RememberOpen(notificationId);
                }

                await EnqueueDelivery(notificationId, type, action);
            });
        }

        /// <summary>Not supported: Live Activities need the native Swift SDK. Always fails with UnsupportedPlatform.</summary>
        public Task EnterLiveActivityAsync(string activityId, string activityType, string token) => LiveActivity();

        /// <summary>Not supported: Live Activities need the native Swift SDK. Always fails with UnsupportedPlatform.</summary>
        public Task ExitLiveActivityAsync(string activityId) => LiveActivity();

        /// <summary>Not supported: Live Activities need the native Swift SDK. Always fails with UnsupportedPlatform.</summary>
        public Task SetPushToStartTokenAsync(string activityType, string token) => LiveActivity();

        /// <summary>Not supported: Live Activities need the native Swift SDK. Always fails with UnsupportedPlatform.</summary>
        public Task RemovePushToStartTokenAsync(string activityType) => LiveActivity();

        /// <summary>
        /// Records the user's privacy consent (persisted in secure storage, never sent). Only has an
        /// effect with ConsentRequired. Giving it registers the device and replays the calls made
        /// meanwhile; revoking it stops every further request. Nothing is deleted on the server and the
        /// device secret is kept. May be called before InitAsync.
        /// </summary>
        public Task SetConsentGivenAsync(bool given)
        {
            return Run(async () =>
            {
                _consentDecided = true;
                try
                {
                    await _store.SetAsync(PusheeStorageKeys.ConsentGiven, given ? "1" : "0");
                }
                catch (Exception)
                {
                    _log.Warn("Could not persist the consent decision; it applies to this launch only.");
                }

                if (_initTask == null)
                {
                    _consented = given;
                    return;
                }

                try
                {
                    await _initTask;
                }
                catch (Exception)
                {
                    // init failed; the decision is still recorded
                }

                bool was = _consented;
                _consented = given;
                if (!_options.ConsentRequired || given == was)
                {
                    return;
                }

                if (!given)
                {
                    CancelRetryTimer();
                    _log.Info("Privacy consent revoked; Pushee sends nothing from now on.");
                    return;
                }

                _log.Info("Privacy consent given; registering.");
                if (!_booted)
                {
                    await BootAsync();
                }
                else
                {
                    RequestRegistration();
                    Pump();
                }

                // In order, each after the previous one settled (a login before a logout must stay first).
                List<DeferredCall> calls = _deferred;
                _deferred = new List<DeferredCall>();
                Observe(ReplayAsync(calls));
            });
        }

        public IDisposable AddNotificationReceivedListener(Action<PusheeNotification> listener)
        {
            if (listener == null)
            {
                throw new ArgumentNullException(nameof(listener));
            }

            List<PusheeNotification> backlog;
            lock (_listenerGate)
            {
                _receivedListeners.Add(listener);
                backlog = _undeliveredReceived;
                _undeliveredReceived = new List<PusheeNotification>();
            }

            foreach (PusheeNotification n in backlog)
            {
                SafeCall(listener, n);
            }

            return new Unsubscriber(() =>
            {
                lock (_listenerGate)
                {
                    _receivedListeners.Remove(listener);
                }
            });
        }

        /// <summary>Fires when the user taps a push or one of its action buttons; also for the tap that launched the app.</summary>
        public IDisposable AddNotificationOpenedListener(Action<PusheeNotificationOpenedEvent> listener)
        {
            if (listener == null)
            {
                throw new ArgumentNullException(nameof(listener));
            }

            List<PusheeNotificationOpenedEvent> backlog;
            lock (_listenerGate)
            {
                _openedListeners.Add(listener);
                backlog = _undeliveredOpened;
                _undeliveredOpened = new List<PusheeNotificationOpenedEvent>();
            }

            foreach (PusheeNotificationOpenedEvent e in backlog)
            {
                SafeCall(listener, e);
            }

            return new Unsubscriber(() =>
            {
                lock (_listenerGate)
                {
                    _openedListeners.Remove(listener);
                }
            });
        }

        /// <summary>Completes when the queue has nothing left to do right now (tests, and apps that want to wait).</summary>
        public async Task FlushAsync()
        {
            Task? init = await Run(() => Task.FromResult(_initTask));
            if (init != null)
            {
                try
                {
                    await init.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // reported by InitAsync
                }
            }

            while (true)
            {
                Task? pumping = await Run(() => Task.FromResult(_pumping));
                if (pumping == null)
                {
                    return;
                }

                try
                {
                    await pumping.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // the pump never faults; defensive
                }
            }
        }

        /// <summary>Detaches from the platform layer and stops timers.</summary>
        public void Dispose()
        {
            Post(() =>
            {
                if (_subscribed)
                {
                    _platform.PushTokenChanged -= OnPushTokenChanged;
                    _platform.NotificationReceived -= OnNotificationReceived;
                    _platform.NotificationOpened -= OnNotificationOpened;
                    _platform.Foregrounded -= OnForegrounded;
                    _subscribed = false;
                }

                CancelRetryTimer();
            });
        }

        // -----------------------------------------------------------------------------------------
        // Strand
        // -----------------------------------------------------------------------------------------

        private Task Run(Func<Task> work) => _strand.StartNew(work).Unwrap();

        private Task<T> Run<T>(Func<Task<T>> work) => _strand.StartNew(work).Unwrap();

        private void Post(Action work)
        {
            Observe(_strand.StartNew(work));
        }

        /// <summary>Marks a fire-and-forget task's exception as observed.</summary>
        private static void Observe(Task task)
        {
            task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private static Task LiveActivity()
        {
            return Task.FromException(new PusheeException(PusheeErrorCode.UnsupportedPlatform, LiveActivitiesUnsupported));
        }

        // -----------------------------------------------------------------------------------------
        // Launch
        // -----------------------------------------------------------------------------------------

        private async Task SetUpAsync()
        {
            // InitAsync must have stored this task before anything below runs (pending taps are
            // reported only once the client counts as initialised).
            await Task.Yield();

            _platform.PushTokenChanged += OnPushTokenChanged;
            _platform.NotificationReceived += OnNotificationReceived;
            _platform.NotificationOpened += OnNotificationOpened;
            _platform.Foregrounded += OnForegrounded;
            _subscribed = true;

            _device = await _platform.GetDeviceInfoAsync();
            _appIdentifier = string.IsNullOrEmpty(_options.AppIdentifier) ? _device.AppIdentifier : _options.AppIdentifier!;
            // A decision made this launch (SetConsentGivenAsync before or during init) wins over the
            // stored one: its write may have failed, and it must still apply to this launch.
            if (_options.ConsentRequired && !_consentDecided)
            {
                try
                {
                    _consented = await _store.GetAsync(PusheeStorageKeys.ConsentGiven) == "1";
                }
                catch (Exception)
                {
                    _consented = false;
                }
            }

            // Buffered before the client listened (cold start from a tap). The handlers were attached
            // first, so the platform layer either buffered an event or raised it, never both.
            try
            {
                foreach (BufferedNotification e in _platform.TakePendingEvents())
                {
                    if (e.Opened)
                    {
                        HandleOpened(e.Notification);
                    }
                    else
                    {
                        HandleReceived(e.Notification);
                    }
                }
            }
            catch (Exception)
            {
                _log.Warn("Could not read notification events buffered by the platform layer.");
            }

            if (!Allowed())
            {
                _log.Info("Waiting for privacy consent (SetConsentGivenAsync(true)); nothing is sent or stored until then.");
                return;
            }

            await BootAsync();
        }

        /// <summary>Everything SetUpAsync does once consent is not (or no longer) missing.</summary>
        private async Task BootAsync()
        {
            // _device is null when SetUpAsync failed (GetDeviceInfoAsync threw); SetConsentGivenAsync
            // may still get here, and registration without device facts would throw in the pump.
            if (_booted || _device == null)
            {
                return;
            }

            _booted = true;
            try
            {
                _credentials = await Credentials.LoadOrCreateAsync(_store, _random);
            }
            catch (Exception e)
            {
                _registrationError = e as PusheeException ?? new PusheeException(PusheeErrorCode.StorageFailed, "Secure storage failed.");
                _log.Error(_registrationError.Message);
                RejectAll(_registrationError);
                return;
            }

            await LoadState();

            try
            {
                PermissionStatus status = _options.RequestPermissionOnInit
                    ? await _platform.RequestPermissionAsync()
                    : await _platform.GetPermissionStatusAsync();
                _enabled = Registration.NotificationsEnabled(status);
            }
            catch (Exception)
            {
                _enabled = false;
            }

            try
            {
                string? token = await _platform.GetPushTokenAsync();
                if (!string.IsNullOrEmpty(token))
                {
                    _token = token;
                }
            }
            catch (Exception)
            {
                _log.Warn("The push token is not available yet; registration waits for it.");
            }

            if (_token == null)
            {
                _log.Info("No push token yet; registering when the platform delivers one.");
            }

            // Rule 7: register on every launch.
            RequestRegistration();
        }

        private async Task<string?> Read(string key)
        {
            try
            {
                return await _store.GetAsync(key);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task LoadState()
        {
            _subscriberId = await Read(PusheeStorageKeys.SubscriberId);
            _externalId = await Read(PusheeStorageKeys.ExternalId);
            _identityHash = await Read(PusheeStorageKeys.IdentityHash);
            string? blocked = await Read(PusheeStorageKeys.BlockedUntil);
            _blockedUntil = long.TryParse(blocked, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long until) ? until : 0;
            LastOpened? opened = LastOpened.Parse(await Read(PusheeStorageKeys.LastOpened));
            // A tap buffered by the platform layer may already have set a newer one during this launch.
            if (opened != null && (_lastOpened == null || opened.At > _lastOpened.At))
            {
                _lastOpened = opened;
            }

            if (await Read(PusheeStorageKeys.IdentitySynced) == "0")
            {
                // A login/logout that never reached the server before the app was killed.
                Observe(EnqueueIdentity(_externalId, _identityHash));
            }
        }

        private bool Allowed() => !_options.ConsentRequired || _consented;

        /// <summary>Keeps <paramref name="run"/> until consent is given; the returned task completes with its result.</summary>
        private Task<T> DeferUntilConsent<T>(Func<Task<T>> run)
        {
            _log.Debug("No privacy consent yet; keeping the call until consent is given.");
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _deferred.Add(new DeferredCall(
                async () =>
                {
                    try
                    {
                        completion.TrySetResult(await run());
                    }
                    catch (Exception e)
                    {
                        completion.TrySetException(e);
                    }
                },
                e => completion.TrySetException(e)));
            if (_deferred.Count > MaxDeferredCalls)
            {
                DeferredCall dropped = _deferred[0];
                _deferred.RemoveAt(0);
                dropped.Drop(new PusheeException(PusheeErrorCode.RequestFailed, "Call dropped: too many calls waiting for privacy consent."));
            }

            return completion.Task;
        }

        private static async Task ReplayAsync(List<DeferredCall> calls)
        {
            foreach (DeferredCall call in calls)
            {
                try
                {
                    await call.Run();
                }
                catch (Exception)
                {
                    // settled through the call's own task
                }
            }
        }

        private Task RequireInit()
        {
            if (_initTask == null)
            {
                return Task.FromException(new PusheeException(PusheeErrorCode.NotInitialized, "Call InitAsync(new PusheeOptions { AppKey = ... }) first."));
            }

            return _initTask;
        }

        // -----------------------------------------------------------------------------------------
        // Platform callbacks (any thread) -> strand
        // -----------------------------------------------------------------------------------------

        private void OnPushTokenChanged(string token) => Post(() => HandleToken(token));

        private void OnNotificationReceived(NativeNotification notification) => Post(() => HandleReceived(notification));

        private void OnNotificationOpened(NativeNotification notification) => Post(() => HandleOpened(notification));

        private void OnForegrounded() => Observe(Run(HandleForegroundAsync));

        private void HandleToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token == _token)
            {
                return;
            }

            _token = token;
            _log.Debug("The platform delivered a new push token; registering.");
            RequestRegistration();
        }

        private void UpdateEnabled(bool value)
        {
            if (value == _enabled)
            {
                return;
            }

            _enabled = value;
            if (_credentials != null)
            {
                RequestRegistration();
            }
        }

        private async Task HandleForegroundAsync()
        {
            try
            {
                // Rule 13: re-check on every foreground and register again when the value changed.
                UpdateEnabled(Registration.NotificationsEnabled(await _platform.GetPermissionStatusAsync()));
            }
            catch (Exception)
            {
                // ignore
            }

            // The platform failed to hand out a token at launch (Firebase gives up after a hard failure and
            // never calls onNewToken): ask again, otherwise the device stays unregistered until a cold start.
            if (_token == null && _booted && _credentials != null)
            {
                try
                {
                    string? token = await _platform.GetPushTokenAsync();
                    if (!string.IsNullOrEmpty(token))
                    {
                        HandleToken(token!);
                    }
                }
                catch (Exception)
                {
                    _log.Debug("The push token is still not available.");
                }
            }

            // Back in the foreground is a good moment to retry, except while a 429's Retry-After runs.
            if (_retryTimer != null && NowMs >= _retryNotBefore)
            {
                CancelRetryTimer();
                Pump();
            }
        }

        private PusheePlatform Platform => _device?.Platform ?? PusheePlatform.Ios;

        private void HandleReceived(NativeNotification e)
        {
            PusheeNotification notification = PayloadParser.Parse(Platform, e.Payload ?? new Dictionary<string, object?>(), e.Title, e.Body);
            if (notification.NotificationId != null && _initTask != null && Allowed())
            {
                Observe(EnqueueDelivery(notification.NotificationId, PusheeEventType.Received, null));
            }

            List<Action<PusheeNotification>> listeners;
            lock (_listenerGate)
            {
                if (_receivedListeners.Count == 0)
                {
                    _undeliveredReceived.Add(notification);
                    Trim(_undeliveredReceived);
                }

                listeners = _receivedListeners.ToList();
            }

            foreach (Action<PusheeNotification> listener in listeners)
            {
                SafeCall(listener, notification);
            }
        }

        private void HandleOpened(NativeNotification e)
        {
            PusheeNotification notification = PayloadParser.Parse(Platform, e.Payload ?? new Dictionary<string, object?>(), e.Title, e.Body);
            string? actionId = string.IsNullOrEmpty(e.ActionId) ? null : e.ActionId;
            if (notification.NotificationId != null)
            {
                RememberOpen(notification.NotificationId);
            }

            if (notification.NotificationId != null && _initTask != null && Allowed())
            {
                // Sequence step 4: `clicked` when the user taps the push, with `action` for a button.
                // `clicked` implies `opened` and `received` on the server.
                Observe(EnqueueDelivery(notification.NotificationId, PusheeEventType.Clicked, actionId));
            }

            var evt = new PusheeNotificationOpenedEvent(notification, actionId);
            List<Action<PusheeNotificationOpenedEvent>> listeners;
            lock (_listenerGate)
            {
                if (_openedListeners.Count == 0)
                {
                    _undeliveredOpened.Add(evt);
                    Trim(_undeliveredOpened);
                }

                listeners = _openedListeners.ToList();
            }

            foreach (Action<PusheeNotificationOpenedEvent> listener in listeners)
            {
                SafeCall(listener, evt);
            }

            if (actionId == null)
            {
                OpenLaunchUrl(notification.LaunchUrl);
            }
        }

        /// <summary>A tap on the notification itself: hand its launch URL to the platform, if safe and wanted.</summary>
        private void OpenLaunchUrl(string? launchUrl)
        {
            if (launchUrl == null || !_options.OpenLaunchUrl || !(_platform is ILaunchUrlOpener opener))
            {
                return;
            }

            Uri? url = LaunchUrlFilter.Safe(launchUrl);
            if (url == null)
            {
                // The URL itself is not logged: it may carry customer data.
                _log.Warn("A notification's launch URL was not opened: it is empty, malformed or uses an unsafe scheme.");
                return;
            }

            try
            {
                opener.OpenLaunchUrl(url);
            }
            catch (Exception)
            {
                _log.Warn("The platform could not open a notification's launch URL.");
            }
        }

        private static void Trim<T>(List<T> list)
        {
            if (list.Count > MaxUndelivered)
            {
                list.RemoveRange(0, list.Count - MaxUndelivered);
            }
        }

        /// <summary>Remembers an open/click for custom event attribution (also across launches).</summary>
        private void RememberOpen(string notificationId)
        {
            if (notificationId.Length == 0 || notificationId.Length > 64)
            {
                return;
            }

            var opened = new LastOpened(notificationId, NowMs);
            _lastOpened = opened;
            Observe(PersistLastOpened(opened));
        }

        private async Task PersistLastOpened(LastOpened opened)
        {
            try
            {
                await _store.SetAsync(PusheeStorageKeys.LastOpened, opened.ToJson());
            }
            catch (Exception)
            {
                _log.Debug("Could not persist the last opened notification; attribution lasts until the app is killed.");
            }
        }

        /// <summary>The notification to attribute a custom event to: the last one opened, within 24 hours.</summary>
        private string? AttributedNotification()
        {
            if (_lastOpened == null)
            {
                return null;
            }

            long age = NowMs - _lastOpened.At;
            return age >= 0 && age <= AttributionWindowMs ? _lastOpened.Id : null;
        }

        private void SafeCall<T>(Action<T> listener, T value)
        {
            try
            {
                listener(value);
            }
            catch (Exception)
            {
                _log.Error("A notification listener threw an exception.");
            }
        }

        // -----------------------------------------------------------------------------------------
        // Queue
        // -----------------------------------------------------------------------------------------

        private Task<IdentityResult> EnqueueIdentity(string? externalId, string? identityHash)
        {
            var op = new IdentityOp(externalId, identityHash);
            _queue.Add(op);
            Pump();
            return op.Completion.Task;
        }

        private Task EnqueueDelivery(string notification, PusheeEventType type, string? action)
        {
            List<DeliveryOp> events = _queue.OfType<DeliveryOp>().Where(o => o != _inFlight).ToList();
            if (events.Count >= MaxQueuedEvents)
            {
                DeliveryOp oldest = events[0];
                _queue.Remove(oldest);
                oldest.Reject(new PusheeException(PusheeErrorCode.RequestFailed, "Event dropped: too many queued events."));
            }

            var op = new DeliveryOp(notification, type, action, NowMs);
            _queue.Add(op);
            Pump();
            return op.Completion.Task;
        }

        private Task EnqueueCustom(Dictionary<string, object?> evt)
        {
            // Events of the batch in flight are not dropped: their request is already on the wire.
            List<CustomOp> custom = _queue.OfType<CustomOp>().Where(o => !o.Sending).ToList();
            if (custom.Count >= MaxQueuedCustomEvents)
            {
                CustomOp oldest = custom[0];
                _queue.Remove(oldest);
                _log.Warn("More than " + MaxQueuedCustomEvents + " custom events are waiting; the oldest was dropped.");
                oldest.Reject(new PusheeException(PusheeErrorCode.RequestFailed, "Event dropped: too many queued events."));
            }

            var op = new CustomOp(evt, NowMs);
            _queue.Add(op);
            Pump();
            return op.Completion.Task;
        }

        private async Task PersistIdentity(string? externalId, string? hash)
        {
            _externalId = externalId;
            _identityHash = hash;
            try
            {
                if (externalId == null)
                {
                    await _store.DeleteAsync(PusheeStorageKeys.ExternalId);
                }
                else
                {
                    await _store.SetAsync(PusheeStorageKeys.ExternalId, externalId);
                }

                if (hash == null)
                {
                    await _store.DeleteAsync(PusheeStorageKeys.IdentityHash);
                }
                else
                {
                    await _store.SetAsync(PusheeStorageKeys.IdentityHash, hash);
                }

                await _store.SetAsync(PusheeStorageKeys.IdentitySynced, "0");
            }
            catch (Exception)
            {
                _log.Warn("Could not persist the identity; it is sent now but not retried after a restart.");
            }
        }

        private void RequestRegistration()
        {
            if (_credentials == null || !Allowed())
            {
                return;
            }

            if (_blockedUntil > NowMs)
            {
                _log.Debug("Registration is paused after a subscriber_limit_reached answer.");
                FailRegistrationIfUnregistered(new PusheeException(PusheeErrorCode.SubscriberLimitReached, "The organization's plan admits no more devices.", 402));
                return;
            }

            _registerRequested = true;
            _registrationError = null;
            Pump();
        }

        /// <summary>Starts the drain loop unless it runs; a running loop goes round once more.</summary>
        private void Pump()
        {
            if (_pumping != null)
            {
                _pumpAgain = true;
                return;
            }

            _pumping = PumpLoop();
        }

        private async Task PumpLoop()
        {
            // Never run the loop inline: Pump() must have stored _pumping before the body runs, or a
            // Pump() from inside the first synchronous stretch would start a second loop.
            await Task.Yield();
            try
            {
                do
                {
                    _pumpAgain = false;
                    try
                    {
                        await DrainAsync();
                    }
                    catch (Exception)
                    {
                        _log.Error("Unexpected error in the request queue.");
                    }
                }
                while (_pumpAgain);
            }
            finally
            {
                _pumping = null;
            }
        }

        private async Task DrainAsync()
        {
            while (true)
            {
                if (!Allowed())
                {
                    return;
                }

                if (_credentials == null)
                {
                    if (_registrationError != null)
                    {
                        RejectAll(_registrationError);
                    }

                    return;
                }

                if (_retryTimer != null)
                {
                    return;
                }

                if (_registerRequested && _token != null)
                {
                    if (!await RegisterOnceAsync())
                    {
                        return;
                    }

                    continue;
                }

                if (_queue.Count == 0)
                {
                    return;
                }

                Op op = _queue[0];
                string? subscriberId = _subscriberId;
                if (subscriberId == null)
                {
                    if (_registrationError != null)
                    {
                        RejectAll(_registrationError);
                        continue;
                    }

                    return; // waiting for a token or a registration retry
                }

                if (op is DeliveryOp delivery && NowMs - delivery.CreatedAt > EventTtlMs)
                {
                    _queue.Remove(op);
                    op.Reject(new PusheeException(PusheeErrorCode.RequestFailed, "Event dropped: it waited longer than an hour."));
                    continue;
                }

                if (op is CustomOp)
                {
                    if (!await SendCustomBatchAsync(subscriberId, _credentials))
                    {
                        return;
                    }

                    continue;
                }

                _inFlight = op;
                ApiOutcome outcome;
                try
                {
                    outcome = await CallAsync(RequestFor(op, subscriberId, _credentials));
                }
                finally
                {
                    _inFlight = null;
                }

                if (outcome.Kind == OutcomeKind.Retry)
                {
                    ScheduleRetry(outcome.RetryAfterSeconds);
                    return;
                }

                _attempt = 0;
                await SettleAsync(op, outcome);
            }
        }

        /// <summary>
        /// Sends the custom events at the head of the queue as one batch (at most 50, in order).
        /// Returns false when a retry was scheduled (the loop must stop).
        /// </summary>
        private async Task<bool> SendCustomBatchAsync(string subscriberId, DeviceCredentials credentials)
        {
            var batch = new List<CustomOp>();
            for (int i = 0; i < _queue.Count && batch.Count < Validation.MaxEventsPerRequest;)
            {
                if (!(_queue[i] is CustomOp op))
                {
                    break;
                }

                if (NowMs - op.CreatedAt > CustomEventTtlMs)
                {
                    _queue.RemoveAt(i);
                    _log.Debug("A custom event waited longer than 24 hours and was dropped.");
                    op.Reject(new PusheeException(PusheeErrorCode.RequestFailed, "Event dropped: it waited longer than 24 hours."));
                    continue;
                }

                batch.Add(op);
                i++;
            }

            if (batch.Count == 0)
            {
                return true;
            }

            var body = new Dictionary<string, object?> { ["events"] = batch.Select(o => (object?)o.Event).ToList() };
            foreach (CustomOp op in batch)
            {
                op.Sending = true;
            }

            ApiOutcome outcome;
            try
            {
                outcome = await CallAsync(new ApiRequest("POST", "/api/v1/sdk/devices/" + Uri.EscapeDataString(subscriberId) + "/events", body, credentials.DeviceSecret));
            }
            finally
            {
                foreach (CustomOp op in batch)
                {
                    op.Sending = false;
                }
            }

            if (outcome.Kind == OutcomeKind.Retry)
            {
                ScheduleRetry(outcome.RetryAfterSeconds);
                return false;
            }

            _attempt = 0;

            if (outcome.Kind == OutcomeKind.Unauthenticated && _token != null && batch.Any(o => !o.Reauthed))
            {
                // Same as the other device routes: register again, then retry the batch once.
                foreach (CustomOp op in batch)
                {
                    op.Reauthed = true;
                }

                _log.Warn("The server answered 401 to a custom events call; registering again and retrying once.");
                _registerRequested = true;
                return true;
            }

            foreach (CustomOp op in batch)
            {
                _queue.Remove(op);
            }

            if (outcome.Kind == OutcomeKind.Ok)
            {
                foreach (CustomOp op in batch)
                {
                    op.Completion.TrySetResult(true);
                }

                return true;
            }

            PusheeException error;
            if (outcome.Kind == OutcomeKind.Unauthenticated)
            {
                _log.Error("The server answered 401 to a custom events call again; " + batch.Count + " event(s) dropped.");
                error = new PusheeException(PusheeErrorCode.Unauthenticated, "Unauthenticated.", 401);
            }
            else
            {
                // 422 rejects the whole batch and stores nothing; retrying the same batch cannot help.
                int status = outcome.Kind == OutcomeKind.Fail ? outcome.Status ?? 0 : 402;
                IReadOnlyList<string> fields = outcome.Kind == OutcomeKind.Fail ? outcome.Fields : Array.Empty<string>();
                string list = fields.Count > 0 ? " (fields: " + string.Join(", ", fields) + ")" : string.Empty;
                _log.Error("The server rejected a batch of " + batch.Count + " custom event(s) with " + status + list + "; it is dropped, not retried.");
                error = new PusheeException(PusheeErrorCode.RequestFailed, "Request failed with " + status + ".", status, fields);
            }

            foreach (CustomOp op in batch)
            {
                op.Reject(error);
            }

            return true;
        }

        private static ApiRequest RequestFor(Op op, string subscriberId, DeviceCredentials credentials)
        {
            string id = Uri.EscapeDataString(subscriberId);
            switch (op)
            {
                case IdentityOp identity:
                {
                    var body = new Dictionary<string, object?> { ["external_id"] = identity.ExternalId };
                    if (identity.IdentityHash != null)
                    {
                        body["identity_hash"] = identity.IdentityHash.ToLowerInvariant();
                    }

                    return new ApiRequest("PUT", "/api/v1/sdk/devices/" + id + "/identity", body, credentials.DeviceSecret);
                }

                case TagsOp tags:
                    return new ApiRequest("PUT", "/api/v1/sdk/devices/" + id + "/tags", new Dictionary<string, object?> { ["tags"] = tags.Tags }, credentials.DeviceSecret);

                case DeliveryOp delivery:
                {
                    var body = new Dictionary<string, object?>
                    {
                        ["subscriber"] = subscriberId,
                        ["notification"] = delivery.Notification,
                        ["type"] = TypeName(delivery.Type),
                    };
                    if (delivery.Action != null)
                    {
                        body["action"] = delivery.Action;
                    }

                    return new ApiRequest("POST", "/api/v1/sdk/events", body, credentials.DeviceSecret);
                }

                default:
                    throw new InvalidOperationException("Unknown queued operation.");
            }
        }

        private async Task SettleAsync(Op op, ApiOutcome outcome)
        {
            if (outcome.Kind == OutcomeKind.Unauthenticated)
            {
                if (!op.Reauthed && _token != null)
                {
                    // Deactivated device or a secret mismatch: register again (same token, same secret),
                    // then retry this call once. A second 401 is final.
                    op.Reauthed = true;
                    _log.Warn("The server answered 401 to a " + op.Kind + " call; registering again and retrying once.");
                    _registerRequested = true;
                    return;
                }

                _queue.Remove(op);
                _log.Error("The server answered 401 to a " + op.Kind + " call again; giving up on it.");
                op.Reject(new PusheeException(PusheeErrorCode.Unauthenticated, "Unauthenticated.", 401));
                return;
            }

            if (outcome.Kind == OutcomeKind.Ok)
            {
                _queue.Remove(op);
                var map = outcome.Body as IDictionary<string, object?>;
                switch (op)
                {
                    case IdentityOp identity:
                    {
                        await MarkIdentitySynced(identity);
                        string resultId = map != null && map.TryGetValue("id", out object? idValue) && idValue is string s ? s : _subscriberId ?? string.Empty;
                        string? externalId = map != null && map.TryGetValue("external_id", out object? e) && e is string ext ? ext : null;
                        bool verified = map != null && map.TryGetValue("identity_verified", out object? v) && v is bool b && b;
                        identity.Completion.TrySetResult(new IdentityResult(resultId, externalId, verified));
                        break;
                    }

                    case TagsOp tags:
                    {
                        var result = new Dictionary<string, string>();
                        if (map != null && map.TryGetValue("tags", out object? t) && t is IDictionary<string, object?> tagMap)
                        {
                            foreach (KeyValuePair<string, object?> pair in tagMap)
                            {
                                result[pair.Key] = PusheeJson.ToScalarString(pair.Value);
                            }
                        }

                        // Contract: values that do not fit a declared attribute type are left out, not a 422.
                        if (map != null && map.TryGetValue("rejected_tags", out object? rejectedValue) && rejectedValue is IList<object?> rejectedList)
                        {
                            var rejected = new List<string>();
                            foreach (object? rejectedItem in rejectedList)
                            {
                                if (rejectedItem is string rejectedKey && rejectedKey.Length > 0)
                                {
                                    rejected.Add(rejectedKey);
                                }
                            }

                            if (rejected.Count > 0)
                            {
                                rejected.Sort(StringComparer.Ordinal);
                                _log.Warn("Tags left out because their value does not fit the type declared for them in the project: " + string.Join(", ", rejected) + ".");
                            }
                        }

                        tags.Completion.TrySetResult(result);
                        break;
                    }

                    case DeliveryOp delivery:
                        delivery.Completion.TrySetResult(true);
                        break;
                }

                return;
            }

            if (outcome.Kind == OutcomeKind.Fail && op is IdentityOp failed && outcome.Status == 422 && outcome.Fields.Contains("identity_hash"))
            {
                // Contract: a 422 on identity_hash means "ask your server for a fresh hash" (secret
                // rotated), not "retry the same request".
                if (!failed.HashRefreshed && _options.IdentityHashProvider != null && failed.ExternalId != null)
                {
                    failed.HashRefreshed = true;
                    string? fresh = await FetchHash(failed.ExternalId);
                    if (fresh != null && fresh != failed.IdentityHash)
                    {
                        failed.IdentityHash = fresh;
                        if (_externalId == failed.ExternalId)
                        {
                            await PersistIdentity(failed.ExternalId, fresh);
                        }

                        return; // retried by the loop
                    }
                }

                _log.Error("The server rejected the identity hash (422). Your backend must hand out a hash of the CURRENT identity secret.");
            }
            else if (outcome.Kind == OutcomeKind.Fail)
            {
                string fields = outcome.Fields.Count > 0 ? " (fields: " + string.Join(", ", outcome.Fields) + ")" : string.Empty;
                _log.Error("The server rejected a " + op.Kind + " call with " + outcome.Status + fields + "; it is not retried.");
            }

            _queue.Remove(op);
            if (op is IdentityOp synced)
            {
                await MarkIdentitySynced(synced);
            }

            int status = outcome.Kind == OutcomeKind.Fail ? outcome.Status ?? 0 : 402;
            IReadOnlyList<string> failedFields = outcome.Kind == OutcomeKind.Fail ? outcome.Fields : Array.Empty<string>();
            op.Reject(new PusheeException(PusheeErrorCode.RequestFailed, "Request failed with " + status + ".", status, failedFields));
        }

        private async Task MarkIdentitySynced(IdentityOp op)
        {
            // Only when no newer login/logout is waiting behind it.
            if (_queue.Any(o => o is IdentityOp))
            {
                return;
            }

            if (op.ExternalId != _externalId)
            {
                return;
            }

            try
            {
                await _store.SetAsync(PusheeStorageKeys.IdentitySynced, "1");
            }
            catch (Exception)
            {
                // the next launch sends it again, which is harmless
            }
        }

        private async Task<string?> FetchHash(string externalId)
        {
            Func<string, Task<string?>>? provider = _options.IdentityHashProvider;
            if (provider == null)
            {
                return null;
            }

            try
            {
                string? hash = await provider(externalId);
                return Validation.IsIdentityHash(hash) ? hash : null;
            }
            catch (Exception)
            {
                _log.Warn("The identity hash provider threw; continuing without a fresh hash.");
                return null;
            }
        }

        private async Task<ApiOutcome> CallAsync(ApiRequest request)
        {
            string? json = request.Body == null ? null : PusheeJson.Serialize(request.Body);
            var data = new HttpRequestData(request.Method, ApiHost + request.Path, ApiRequest.Headers(_appKey, request.DeviceSecret), json);
            HttpResult result;
            try
            {
                using (var timeout = new CancellationTokenSource(_requestTimeout))
                {
                    result = await _transport.SendAsync(data, timeout.Token);
                }
            }
            catch (Exception)
            {
                // Network error, timeout, TLS failure: retried with backoff. The exception itself is
                // not logged: platform messages can contain the URL and headers.
                return ApiOutcome.Retry(null, null);
            }

            object? body = null;
            if (!string.IsNullOrEmpty(result.Body))
            {
                PusheeJson.TryParse(result.Body, out body);
            }

            return ApiOutcome.Classify(result.Status, body, result.RetryAfter);
        }

        private void ScheduleRetry(long? retryAfterSeconds)
        {
            long wait = (retryAfterSeconds ?? 0) * 1000;
            long delay = wait + Backoff.Delay(_attempt, _random.NextDouble());
            _attempt++;
            _retryNotBefore = NowMs + wait;
            _log.Debug("Request failed temporarily; retrying in " + (long)Math.Round(delay / 1000.0) + " s.");
            IDisposable? handle = null;
            handle = _scheduler.Schedule(TimeSpan.FromMilliseconds(delay), () => Post(() =>
            {
                if (_retryTimer == null || !ReferenceEquals(_retryTimer, handle))
                {
                    return;
                }

                _retryTimer = null;
                Pump();
            }));
            _retryTimer = handle;
        }

        private void CancelRetryTimer()
        {
            IDisposable? timer = _retryTimer;
            _retryTimer = null;
            timer?.Dispose();
        }

        private void RejectAll(PusheeException error)
        {
            List<Op> ops = _queue.ToList();
            _queue.Clear();
            foreach (Op op in ops)
            {
                op.Reject(error);
            }
        }

        private void FailRegistrationIfUnregistered(PusheeException error)
        {
            _registerRequested = false;
            if (_subscriberId == null)
            {
                _registrationError = error;
                Pump();
            }
        }

        // -----------------------------------------------------------------------------------------
        // Registration
        // -----------------------------------------------------------------------------------------

        /// <summary>One registration attempt. Returns false when a retry was scheduled (the loop must stop).</summary>
        private async Task<bool> RegisterOnceAsync()
        {
            DeviceCredentials credentials = _credentials!;
            DeviceInfo device = _device!;
            string token = _token!;
            _registerRequested = false;
            Dictionary<string, object?> body = Registration.BuildBody(credentials, device, _appIdentifier, token, _enabled);
            ApiOutcome outcome = await CallAsync(new ApiRequest("POST", "/api/v1/sdk/devices", body, null));

            switch (outcome.Kind)
            {
                case OutcomeKind.Retry:
                    _registerRequested = true;
                    ScheduleRetry(outcome.RetryAfterSeconds);
                    return false;

                case OutcomeKind.Ok:
                {
                    _attempt = 0;
                    var parsed = Registration.ParseResponse(outcome.Body);
                    if (parsed == null)
                    {
                        _log.Error("Registration answered without a subscriber id.");
                        FailRegistrationIfUnregistered(new PusheeException(PusheeErrorCode.RequestFailed, "Unexpected registration response.", outcome.Status));
                        return true;
                    }

                    string id = parsed.Value.Id;
                    if (id != _subscriberId)
                    {
                        _subscriberId = id;
                        try
                        {
                            await _store.SetAsync(PusheeStorageKeys.SubscriberId, id);
                        }
                        catch (Exception)
                        {
                            _log.Warn("Could not persist the subscriber id; it is re-learned at the next launch.");
                        }
                    }

                    if (_blockedUntil != 0)
                    {
                        _blockedUntil = 0;
                        try
                        {
                            await _store.DeleteAsync(PusheeStorageKeys.BlockedUntil);
                        }
                        catch (Exception)
                        {
                            // harmless: the value is in the past
                        }
                    }

                    await RefreshIdentityIfNeeded(parsed.Value.Identity);
                    return true;
                }

                case OutcomeKind.Limit:
                {
                    _blockedUntil = NowMs + LimitBackoffMs;
                    try
                    {
                        await _store.SetAsync(PusheeStorageKeys.BlockedUntil, _blockedUntil.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    catch (Exception)
                    {
                        // the block then lasts for this launch only
                    }

                    if (!_limitLogged)
                    {
                        _limitLogged = true;
                        _log.Error("Registration refused with 402, code " + outcome.Code + ": the organization's plan admits no more devices. Not retried for an hour. (Developer message; do not show it to users.)");
                    }

                    FailRegistrationIfUnregistered(new PusheeException(PusheeErrorCode.SubscriberLimitReached, "The organization's plan admits no more devices.", 402));
                    return true;
                }

                case OutcomeKind.Unauthenticated:
                {
                    if (device.Platform == PusheePlatform.Android && !_tokenRecoveryTried)
                    {
                        // The server knows this token with another secret. A new secret never helps; a
                        // new token does (contract, Recovering from 401). Once per launch.
                        _tokenRecoveryTried = true;
                        _log.Warn("Registration answered 401: the server knows this FCM token with another device secret. Requesting a new FCM token.");
                        try
                        {
                            await _platform.DeletePushTokenAsync();
                            string? fresh = await _platform.GetPushTokenAsync();
                            if (!string.IsNullOrEmpty(fresh) && fresh != token)
                            {
                                _token = fresh;
                                _registerRequested = true;
                                return true;
                            }
                        }
                        catch (Exception)
                        {
                            // fall through
                        }
                    }

                    _log.Error(device.Platform == PusheePlatform.Ios
                        ? "Registration answered 401: the server knows this APNs token with another device secret (the stored secret was lost or the token was registered elsewhere first). iOS cannot force a new APNs token; this device stays unregistered until the OS rotates its token. Deleting the subscriber in the dashboard frees the token."
                        : "Registration answered 401 and a new FCM token did not help. Check the app key; deleting the subscriber in the dashboard frees the token.");
                    FailRegistrationIfUnregistered(new PusheeException(PusheeErrorCode.Unauthenticated, "Unauthenticated.", 401));
                    return true;
                }

                default:
                {
                    int status = outcome.Status ?? 0;
                    string fields = outcome.Fields.Count > 0 ? " (fields: " + string.Join(", ", outcome.Fields) + ")" : string.Empty;
                    string hint = status == 404 ? " No app with this platform and identifier exists in the project." : string.Empty;
                    _log.Error("Registration failed with " + status + fields + "; it is not retried." + hint);
                    FailRegistrationIfUnregistered(new PusheeException(PusheeErrorCode.RequestFailed, "Registration failed with " + status + ".", status, outcome.Fields));
                    return true;
                }
            }
        }

        /// <summary>Registration answered `identity.verified: false`: identify again, once per launch.</summary>
        private async Task RefreshIdentityIfNeeded(RegistrationIdentity identity)
        {
            if (identity.Verified || _identityRefreshDone || _externalId == null)
            {
                return;
            }

            if (_queue.Any(o => o is IdentityOp))
            {
                return; // a login/logout is already on its way
            }

            _identityRefreshDone = true;
            bool usesVerification = _options.IdentityHashProvider != null || _identityHash != null;
            if (!identity.Required && !usesVerification)
            {
                return;
            }

            string externalId = _externalId;
            string? hash = await FetchHash(externalId) ?? _identityHash;
            if (hash == null)
            {
                _log.Warn("The project requires identity verification but no identity hash is available. Set IdentityHashProvider or pass an identity hash to LoginAsync.");
                return;
            }

            if (hash != _identityHash)
            {
                await PersistIdentity(externalId, hash);
            }

            // The hash was just fetched: a 422 is final for this launch ("once per launch, not in a loop").
            var op = new IdentityOp(externalId, hash) { HashRefreshed = true };
            Observe(op.Completion.Task);
            _queue.Insert(0, op);
        }

        private static string TypeName(PusheeEventType type)
        {
            switch (type)
            {
                case PusheeEventType.Received:
                    return "received";
                case PusheeEventType.Opened:
                    return "opened";
                default:
                    return "clicked";
            }
        }

        private static Dictionary<string, object?> NullTags(IEnumerable<string> keys)
        {
            var tags = new Dictionary<string, object?>();
            foreach (string key in keys)
            {
                tags[key ?? string.Empty] = null;
            }

            return tags;
        }

        // -----------------------------------------------------------------------------------------
        // Queue entries
        // -----------------------------------------------------------------------------------------

        private abstract class Op
        {
            /// <summary>Re-registered once after a 401 (contract, Recovering from 401).</summary>
            public bool Reauthed { get; set; }

            public abstract string Kind { get; }

            public abstract void Reject(PusheeException error);
        }

        private sealed class IdentityOp : Op
        {
            public IdentityOp(string? externalId, string? identityHash)
            {
                ExternalId = externalId;
                IdentityHash = identityHash;
            }

            public string? ExternalId { get; }

            public string? IdentityHash { get; set; }

            public bool HashRefreshed { get; set; }

            public TaskCompletionSource<IdentityResult> Completion { get; } = new TaskCompletionSource<IdentityResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            public override string Kind => "identity";

            public override void Reject(PusheeException error) => Completion.TrySetException(error);
        }

        private sealed class TagsOp : Op
        {
            public TagsOp(Dictionary<string, object?> tags)
            {
                Tags = tags;
            }

            public Dictionary<string, object?> Tags { get; }

            public TaskCompletionSource<IReadOnlyDictionary<string, string>> Completion { get; } = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);

            public override string Kind => "tags";

            public override void Reject(PusheeException error) => Completion.TrySetException(error);
        }

        private sealed class DeliveryOp : Op
        {
            public DeliveryOp(string notification, PusheeEventType type, string? action, long createdAt)
            {
                Notification = notification;
                Type = type;
                Action = action;
                CreatedAt = createdAt;
            }

            public string Notification { get; }

            public PusheeEventType Type { get; }

            public string? Action { get; }

            public long CreatedAt { get; }

            public TaskCompletionSource<bool> Completion { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public override string Kind => "event";

            public override void Reject(PusheeException error) => Completion.TrySetException(error);
        }

        private sealed class CustomOp : Op
        {
            public CustomOp(Dictionary<string, object?> evt, long createdAt)
            {
                Event = evt;
                CreatedAt = createdAt;
            }

            public Dictionary<string, object?> Event { get; }

            public long CreatedAt { get; }

            /// <summary>Part of the batch whose request is on the wire.</summary>
            public bool Sending { get; set; }

            public TaskCompletionSource<bool> Completion { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public override string Kind => "custom event";

            public override void Reject(PusheeException error) => Completion.TrySetException(error);
        }

        private sealed class DeferredCall
        {
            public DeferredCall(Func<Task> run, Action<PusheeException> drop)
            {
                Run = run;
                Drop = drop;
            }

            public Func<Task> Run { get; }

            public Action<PusheeException> Drop { get; }
        }

        private sealed class Unsubscriber : IDisposable
        {
            private Action? _dispose;

            public Unsubscriber(Action dispose)
            {
                _dispose = dispose;
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _dispose, null)?.Invoke();
            }
        }

        private sealed class LastOpened
        {
            public LastOpened(string id, long at)
            {
                Id = id;
                At = at;
            }

            public string Id { get; }

            public long At { get; }

            public string ToJson()
            {
                return PusheeJson.Serialize(new Dictionary<string, object?> { ["id"] = Id, ["at"] = At });
            }

            public static LastOpened? Parse(string? raw)
            {
                if (raw == null || !PusheeJson.TryParse(raw, out object? value) || !(value is IDictionary<string, object?> map))
                {
                    return null;
                }

                if (!map.TryGetValue("id", out object? id) || !(id is string s) || s.Length == 0)
                {
                    return null;
                }

                if (!map.TryGetValue("at", out object? at) || !PusheeJson.IsNumber(at))
                {
                    return null;
                }

                double d = PusheeJson.ToDouble(at!);
                if (double.IsNaN(d) || double.IsInfinity(d))
                {
                    return null;
                }

                return new LastOpened(s, (long)d);
            }
        }
    }
}
