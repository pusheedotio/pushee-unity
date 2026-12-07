#nullable enable

using System;

namespace Pushee
{
    /// <summary>
    /// Optional for an <see cref="IPusheePlatform"/>: hands a notification's launch URL to the operating
    /// system. The client calls it on a tap of the notification itself (not an action button), only for
    /// URLs <see cref="LaunchUrlFilter.Safe"/> accepted and only while <see cref="PusheeOptions.OpenLaunchUrl"/> is true.
    /// </summary>
    public interface ILaunchUrlOpener
    {
        void OpenLaunchUrl(Uri url);
    }

    /// <summary>Decides whether a launch URL may be handed to the operating system.</summary>
    public static class LaunchUrlFilter
    {
        /// <summary>Schemes that run code, read local files or embed content: never opened.</summary>
        private static readonly string[] BlockedSchemes =
        {
            "javascript", "vbscript", "data", "file", "about", "blob", "filesystem", "content",
        };

        /// <summary>
        /// The parsed URL when it is safe to open: absolute, no control characters, not a blocked scheme,
        /// and for http(s) a host and no credentials. Null for anything else (empty, unparsable, unsafe).
        /// </summary>
        public static Uri? Safe(string? url)
        {
            if (url == null)
            {
                return null;
            }

            string trimmed = url.Trim();
            if (trimmed.Length == 0)
            {
                return null;
            }

            foreach (char c in trimmed)
            {
                if (c < 0x20 || c == 0x7f || char.IsWhiteSpace(c))
                {
                    return null;
                }
            }

            // A scheme is required: "/path" or "example.com" is not a launch URL (on Unix .NET would
            // otherwise read a rooted path as file://).
            int colon = trimmed.IndexOf(':');
            if (colon <= 0 || !IsScheme(trimmed.Substring(0, colon)))
            {
                return null;
            }

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) || uri == null)
            {
                return null;
            }

            string scheme = uri.Scheme.ToLowerInvariant();
            if (Array.IndexOf(BlockedSchemes, scheme) >= 0)
            {
                return null;
            }

            if ((scheme == "http" || scheme == "https") && (uri.Host.Length == 0 || uri.UserInfo.Length > 0))
            {
                return null;
            }

            return uri;
        }

        /// <summary>RFC 3986: ALPHA *( ALPHA / DIGIT / "+" / "-" / "." ).</summary>
        private static bool IsScheme(string value)
        {
            if (value.Length == 0 || !IsAsciiLetter(value[0]))
            {
                return false;
            }

            foreach (char c in value)
            {
                if (!IsAsciiLetter(c) && !(c >= '0' && c <= '9') && c != '+' && c != '-' && c != '.')
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
    }

    /// <summary>Decisions for an Android notification the SDK builds itself (foreground pushes).</summary>
    public static class AndroidNotificationDisplay
    {
        /// <summary>True when <c>pushee_large_icon</c> is an https URL to download; otherwise it is a drawable name.</summary>
        public static bool IsRemoteLargeIcon(string? largeIcon)
        {
            return largeIcon != null
                && largeIcon.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(largeIcon, UriKind.Absolute, out Uri? uri)
                && uri != null
                && uri.Host.Length > 0;
        }

        /// <summary>
        /// The notification id of a group's summary: Java's <c>("pushee_group:" + group).hashCode()</c>,
        /// so it is stable per group and the same in every Pushee Android SDK.
        /// </summary>
        public static int GroupSummaryId(string group)
        {
            return JavaHashCode("pushee_group:" + group);
        }

        /// <summary>A summary is posted once the group has more than one notification (including the new one).</summary>
        public static bool NeedsGroupSummary(int activeInGroupIncludingNew)
        {
            return activeInGroupIncludingNew > 1;
        }

        internal static int JavaHashCode(string value)
        {
            int hash = 0;
            unchecked
            {
                foreach (char c in value)
                {
                    hash = (31 * hash) + c;
                }
            }

            return hash;
        }
    }
}
