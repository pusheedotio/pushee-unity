#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace Pushee.Unity
{
    /// <summary>
    /// Entry point of the Pushee Unity SDK. Call <see cref="Initialize"/> once, early, on the main
    /// thread (for example in the <c>Awake</c> of your first scene's bootstrap object), so a tap that
    /// launched the app is reported. All wire logic (registration, identity, tags, events, the offline
    /// queue and retries) is the platform-independent Pushee core; this class wires it to the native
    /// iOS (APNs) and Android (FCM) plugins.
    /// </summary>
    public static class PusheeUnity
    {
        private static PusheeClient? client;
        private static PusheeBridgeReceiver? receiver;
        private static Task? initTask;

        /// <summary>The core client, for everything the shortcuts below do not cover.</summary>
        public static PusheeClient Client
        {
            get
            {
                if (client == null)
                {
                    throw new InvalidOperationException("Call PusheeUnity.Initialize(options) first.");
                }

                return client;
            }
        }

        /// <summary>Whether <see cref="Initialize"/> was called.</summary>
        public static bool IsInitialized => client != null;

        /// <summary>
        /// Creates the client and the <c>PusheeBridgeReceiver</c> GameObject (kept across scenes) and
        /// starts the SDK. Calling it again returns the first call's task; the first options stay in effect.
        /// </summary>
        public static Task Initialize(PusheeOptions options)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (client != null && initTask != null)
            {
                Debug.LogWarning("[Pushee] Initialize() was called more than once; the first configuration stays in effect.");
                return initTask;
            }

            receiver = PusheeBridgeReceiver.Create();
            var platform = new UnityPlatform(receiver);
            var store = UnitySecureStore.Create(receiver);
            client = new PusheeClient(platform, store, null, null, null, new UnityLogSink());
            initTask = client.InitAsync(options);
            return initTask;
        }

        /// <summary>The subscriber id once the device is registered, else null. Safe to send to YOUR backend.</summary>
        public static string? SubscriberId => client?.SubscriberId;

        /// <summary>Records the user's privacy consent (only matters with <c>ConsentRequired</c>).</summary>
        public static Task SetConsentGiven(bool given) => Client.SetConsentGivenAsync(given);

        /// <summary>Asks for notification permission; true when notifications can be shown.</summary>
        public static Task<bool> RequestPermission() => Client.RequestPermissionAsync();

        /// <summary>
        /// Sets the external id (your user id). Pass the identity hash YOUR server computed when the
        /// project uses identity verification. Never compute it in the app.
        /// </summary>
        public static Task<IdentityResult> Login(string externalId, string? identityHash = null) => Client.LoginAsync(externalId, identityHash);

        /// <summary>Clears the external id and optionally removes user-specific tags. The device stays registered.</summary>
        public static Task Logout(IEnumerable<string>? removeTags = null) => Client.LogoutAsync(removeTags);

        /// <summary>Merges tags (a null value removes the key).</summary>
        public static Task SetTags(IDictionary<string, object?> tags) => Client.SetTagsAsync(tags);

        public static Task RemoveTags(IEnumerable<string> keys) => Client.RemoveTagsAsync(keys);

        /// <summary>Tracks a custom event (validated locally, queued, batched, retried).</summary>
        public static Task TrackEvent(string name, IDictionary<string, object?>? properties = null, double? value = null) =>
            Client.TrackEventAsync(name, properties, value);

        /// <summary>Fires on the main thread when a push arrives while the app is in the foreground.</summary>
        public static IDisposable AddNotificationReceivedListener(Action<PusheeNotification> listener)
        {
            var r = RequireReceiver();
            return Client.AddNotificationReceivedListener(n => r.Post(() => listener(n)));
        }

        /// <summary>Fires on the main thread when the user taps a push or one of its buttons, also for the tap that launched the app.</summary>
        public static IDisposable AddNotificationOpenedListener(Action<PusheeNotificationOpenedEvent> listener)
        {
            var r = RequireReceiver();
            return Client.AddNotificationOpenedListener(e => r.Post(() => listener(e)));
        }

        private static PusheeBridgeReceiver RequireReceiver()
        {
            if (receiver == null)
            {
                throw new InvalidOperationException("Call PusheeUnity.Initialize(options) first.");
            }

            return receiver;
        }
    }
}
