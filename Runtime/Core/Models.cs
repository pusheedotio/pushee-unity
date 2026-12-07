#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Pushee
{
    /// <summary>What the platform layer knows about the device; sent with every registration.</summary>
    public sealed class DeviceInfo
    {
        public PusheePlatform Platform { get; set; }

        /// <summary>Bundle id / application id of the running app.</summary>
        public string AppIdentifier { get; set; } = string.Empty;

        /// <summary>IANA id (`Europe/Berlin`), null if unknown.</summary>
        public string? Timezone { get; set; }

        /// <summary>BCP-47 style tag (`de-DE`), null if unknown.</summary>
        public string? Language { get; set; }

        /// <summary>ISO 3166-1 alpha-2 (`DE`), null if unknown.</summary>
        public string? Country { get; set; }

        /// <summary>iOS only: `sandbox` or `production` (from the provisioning profile); null means production.</summary>
        public string? ApnsEnvironment { get; set; }

        /// <summary>The host app's version (`CFBundleShortVersionString`, `versionName`).</summary>
        public string? AppVersion { get; set; }

        /// <summary>The OS version (`17.4.1`, `14`).</summary>
        public string? OsVersion { get; set; }

        /// <summary>The hardware model identifier (`iPhone15,2`, `Pixel 8`).</summary>
        public string? DeviceModel { get; set; }
    }

    /// <summary>
    /// A push as the platform layer saw it. <see cref="Payload"/> is the iOS `userInfo` (nested
    /// dictionaries) or the Android FCM `data` map (all strings); title and body come from the alert /
    /// notification block.
    /// </summary>
    public sealed class NativeNotification
    {
        public IDictionary<string, object?> Payload { get; set; } = new Dictionary<string, object?>();

        public string? Title { get; set; }

        public string? Body { get; set; }

        /// <summary>Opened events only: the tapped action id, null for the notification itself.</summary>
        public string? ActionId { get; set; }
    }

    /// <summary>An event the platform layer saw before the client listened (cold start from a tap).</summary>
    public sealed class BufferedNotification
    {
        public bool Opened { get; set; }

        public NativeNotification Notification { get; set; } = new NativeNotification();
    }

    public sealed class PusheeAction
    {
        public PusheeAction(string id, string title)
        {
            Id = id;
            Title = title;
        }

        public string Id { get; }

        public string Title { get; }
    }

    /// <summary>A Pushee push, normalised from the iOS `userInfo` or the Android FCM `data` map.</summary>
    public sealed class PusheeNotification
    {
        public PusheeNotification(string? notificationId, string? title, string? body, string? imageUrl, IReadOnlyDictionary<string, string> data, IReadOnlyList<PusheeAction> actions)
            : this(notificationId, title, body, imageUrl, data, actions, null, false, null, null, null)
        {
        }

        public PusheeNotification(
            string? notificationId,
            string? title,
            string? body,
            string? imageUrl,
            IReadOnlyDictionary<string, string> data,
            IReadOnlyList<PusheeAction> actions,
            string? launchUrl,
            bool silent,
            string? largeIcon = null,
            string? group = null,
            string? groupSummary = null)
        {
            NotificationId = notificationId;
            Title = title;
            Body = body;
            ImageUrl = imageUrl;
            Data = data;
            Actions = actions;
            LaunchUrl = launchUrl;
            Silent = silent;
            LargeIcon = largeIcon;
            Group = group;
            GroupSummary = groupSummary;
        }

        /// <summary>The Pushee notification id (`pushee.id` / `pushee_id`); null for pushes not sent by Pushee.</summary>
        public string? NotificationId { get; }

        public string? Title { get; }

        public string? Body { get; }

        public string? ImageUrl { get; }

        /// <summary>The customer's `data` keys, as strings.</summary>
        public IReadOnlyDictionary<string, string> Data { get; }

        public IReadOnlyList<PusheeAction> Actions { get; }

        /// <summary>
        /// The launch URL (`pushee.url` / `pushee_url`) as sent, null when the push has none. On a tap of
        /// the notification itself the SDK opens it unless <see cref="PusheeOptions.OpenLaunchUrl"/> is false.
        /// </summary>
        public string? LaunchUrl { get; }

        /// <summary>
        /// True for a silent (background) push: iOS `aps` with only `content-available: 1`, Android
        /// `pushee_silent: "true"`. Nothing is shown; the data reaches the received listener.
        /// </summary>
        public bool Silent { get; }

        /// <summary>Android only: `pushee_large_icon`, a drawable resource name or an https URL.</summary>
        public string? LargeIcon { get; }

        /// <summary>Android only: `pushee_group`, the notification group key.</summary>
        public string? Group { get; }

        /// <summary>Android only: `pushee_group_summary`, the text of the group's summary notification.</summary>
        public string? GroupSummary { get; }
    }

    public sealed class PusheeNotificationOpenedEvent
    {
        public PusheeNotificationOpenedEvent(PusheeNotification notification, string? actionId)
        {
            Notification = notification;
            ActionId = actionId;
        }

        public PusheeNotification Notification { get; }

        /// <summary>The id of the tapped action button, or null when the notification itself was tapped.</summary>
        public string? ActionId { get; }
    }

    public sealed class IdentityResult
    {
        public IdentityResult(string id, string? externalId, bool identityVerified)
        {
            Id = id;
            ExternalId = externalId;
            IdentityVerified = identityVerified;
        }

        public string Id { get; }

        public string? ExternalId { get; }

        public bool IdentityVerified { get; }
    }

    public sealed class PusheeOptions
    {
        /// <summary>The project's public app key (`pk_...`). Public by design: it ships in every build.</summary>
        public string AppKey { get; set; } = string.Empty;

        /// <summary>Overrides the iOS bundle id / Android application id. Defaults to the running app's.</summary>
        public string? AppIdentifier { get; set; }

        /// <summary>
        /// Fetches a fresh identity hash for an external id from YOUR backend (never compute it in the
        /// app). Called when registration answers `identity.verified: false` for the signed-in user, and
        /// once after the server rejected a stored hash (identity secret rotated). Return null if unavailable.
        /// </summary>
        public Func<string, Task<string?>>? IdentityHashProvider { get; set; }

        /// <summary>Ask for notification permission during init. Default false: call RequestPermissionAsync yourself.</summary>
        public bool RequestPermissionOnInit { get; set; }

        /// <summary>Secrets, tokens and the app key are never logged at any level.</summary>
        public PusheeLogLevel LogLevel { get; set; } = PusheeLogLevel.Warn;

        /// <summary>
        /// Privacy consent mode (e.g. GDPR). When true, the SDK sends nothing (no registration, no events,
        /// no identity or tag calls) and creates no device secret until SetConsentGivenAsync(true) is
        /// called, now or on an earlier launch. Login, logout and tag calls made before are kept in
        /// memory and replayed. Default false.
        /// </summary>
        public bool ConsentRequired { get; set; }

        /// <summary>
        /// Open a notification's launch URL when the user taps the notification itself (not an action
        /// button): http(s) through the system (browser or the app's universal / app link handler), any
        /// other scheme as a deep link. Unsafe URLs (`javascript:`, `data:`, `file:` and the like) are
        /// never opened. Default true; set false to handle <see cref="PusheeNotification.LaunchUrl"/> yourself.
        /// </summary>
        public bool OpenLaunchUrl { get; set; } = true;
    }
}
