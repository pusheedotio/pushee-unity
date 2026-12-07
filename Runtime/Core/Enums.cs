#nullable enable

namespace Pushee
{
    /// <summary>The platform a device registers as (`platform` in `POST /api/v1/sdk/devices`).</summary>
    public enum PusheePlatform
    {
        Ios,
        Android,
    }

    /// <summary>
    /// Notification permission as the platform reports it. iOS `authorized`, `provisional` and
    /// `ephemeral` count as enabled; Android reports <see cref="Granted"/> only when notifications
    /// can be shown (POST_NOTIFICATIONS on 13+ and the user's system setting).
    /// </summary>
    public enum PermissionStatus
    {
        Granted,
        Denied,
        NotDetermined,
        Provisional,
        Ephemeral,
    }

    /// <summary>What happened to a push on this device (`POST /api/v1/sdk/events`).</summary>
    public enum PusheeEventType
    {
        Received,
        Opened,
        Clicked,
    }

    /// <summary>Log levels, from most to least verbose. <see cref="Silent"/> turns logging off.</summary>
    public enum PusheeLogLevel
    {
        Debug = 0,
        Info = 1,
        Warn = 2,
        Error = 3,
        Silent = 4,
    }

    public enum PusheeErrorCode
    {
        NotInitialized,
        InvalidTags,
        InvalidEvent,
        InvalidArgument,
        Unauthenticated,
        SubscriberLimitReached,
        NotRegistered,
        RequestFailed,
        StorageFailed,
        /// <summary>Live Activities: they need the native Swift SDK.</summary>
        UnsupportedPlatform,
    }
}
