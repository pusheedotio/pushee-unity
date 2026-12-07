#nullable enable

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Pushee
{
    /// <summary>Keys in secure storage. Shared with the other Pushee SDKs.</summary>
    public static class PusheeStorageKeys
    {
        public const string DeviceSecret = "pushee_device_secret";
        public const string DeviceId = "pushee_device_id";
        public const string SubscriberId = "pushee_subscriber_id";
        public const string ExternalId = "pushee_external_id";
        public const string IdentityHash = "pushee_identity_hash";

        /// <summary>'0' while a login/logout has not reached the server yet; it is sent again at the next launch.</summary>
        public const string IdentitySynced = "pushee_identity_synced";

        public const string BlockedUntil = "pushee_registration_blocked_until";

        /// <summary>JSON `{ "id", "at" }`: the last notification the user opened, for custom event attribution.</summary>
        public const string LastOpened = "pushee_last_opened_notification";

        /// <summary>Local only, never sent: the privacy consent decision, '1' / '0'.</summary>
        public const string ConsentGiven = "pushee_consent_given";
    }

    internal sealed class DeviceCredentials
    {
        public DeviceCredentials(string deviceSecret, string deviceId)
        {
            DeviceSecret = deviceSecret;
            DeviceId = deviceId;
        }

        public string DeviceSecret { get; }

        public string DeviceId { get; }
    }

    internal sealed class RegistrationIdentity
    {
        public RegistrationIdentity(bool required, bool verified)
        {
            Required = required;
            Verified = verified;
        }

        public bool Required { get; }

        public bool Verified { get; }
    }

    internal static class Registration
    {
        private static readonly Regex VersionPattern = new Regex("^[0-9A-Za-z.+_-]{1,32}\\z", RegexOptions.CultureInvariant);
        private static readonly Regex DeviceModelPattern = new Regex("^[0-9A-Za-z .,+_()-]{1,64}\\z", RegexOptions.CultureInvariant);

        /// <summary>
        /// Contract rule 13: iOS `authorized`, `provisional` and `ephemeral` count as enabled; Android
        /// reports Granted only when notifications can be shown.
        /// </summary>
        public static bool NotificationsEnabled(PermissionStatus status)
        {
            return status == PermissionStatus.Granted || status == PermissionStatus.Provisional || status == PermissionStatus.Ephemeral;
        }

        public static string PlatformName(PusheePlatform platform) => platform == PusheePlatform.Ios ? "ios" : "android";

        /// <summary>Body of `POST /api/v1/sdk/devices`. Unknown optional values are omitted, never sent as null.</summary>
        public static Dictionary<string, object?> BuildBody(DeviceCredentials credentials, DeviceInfo device, string appIdentifier, string token, bool notificationsEnabled)
        {
            bool ios = device.Platform == PusheePlatform.Ios;
            var body = new Dictionary<string, object?>
            {
                ["device_secret"] = credentials.DeviceSecret,
                ["platform"] = PlatformName(device.Platform),
                ["app_identifier"] = appIdentifier,
                ["token"] = ios ? token.Trim().ToLowerInvariant() : token.Trim(),
                ["device_id"] = credentials.DeviceId,
                ["sdk_version"] = PusheeClient.SdkVersion,
            };
            if (ios)
            {
                // Rule 9: a missing value means production on the server; the platform layer reads the
                // provisioning profile and reports null when there is none (App Store builds).
                body["apns_environment"] = device.ApnsEnvironment == "sandbox" ? "sandbox" : "production";
            }

            body["notifications_enabled"] = notificationsEnabled;
            if (!string.IsNullOrEmpty(device.Timezone))
            {
                body["timezone"] = device.Timezone;
            }

            if (!string.IsNullOrEmpty(device.Language))
            {
                body["language"] = device.Language;
            }

            if (!string.IsNullOrEmpty(device.Country))
            {
                body["country"] = device.Country;
            }

            // The server answers 422 to a value outside its format, which would fail the whole
            // registration: such a value is left out instead.
            string? appVersion = SanitizeVersion(device.AppVersion);
            if (appVersion != null)
            {
                body["app_version"] = appVersion;
            }

            string? osVersion = SanitizeVersion(device.OsVersion);
            if (osVersion != null)
            {
                body["os_version"] = osVersion;
            }

            string? deviceModel = SanitizeDeviceModel(device.DeviceModel);
            if (deviceModel != null)
            {
                body["device_model"] = deviceModel;
            }

            return body;
        }

        /// <summary>`app_version` / `os_version` as the server accepts them, or null (not sent).</summary>
        public static string? SanitizeVersion(string? value)
        {
            string v = value == null ? string.Empty : value.Trim();
            return VersionPattern.IsMatch(v) && v.IndexOf('\n') < 0 ? v : null;
        }

        /// <summary>`device_model` as the server accepts it, or null (not sent).</summary>
        public static string? SanitizeDeviceModel(string? value)
        {
            string v = value == null ? string.Empty : value.Trim();
            return DeviceModelPattern.IsMatch(v) && v.IndexOf('\n') < 0 ? v : null;
        }

        public static (string Id, RegistrationIdentity Identity)? ParseResponse(object? body)
        {
            if (!(body is IDictionary<string, object?> map))
            {
                return null;
            }

            if (!map.TryGetValue("id", out object? idValue) || !(idValue is string id) || id.Length == 0)
            {
                return null;
            }

            bool required = false;
            bool verified = false;
            if (map.TryGetValue("identity", out object? identityValue) && identityValue is IDictionary<string, object?> identity)
            {
                required = identity.TryGetValue("required", out object? r) && r is bool rb && rb;
                verified = identity.TryGetValue("verified", out object? v) && v is bool vb && vb;
            }

            return (id, new RegistrationIdentity(required, verified));
        }
    }

    internal static class Credentials
    {
        /// <summary>32 CSPRNG bytes as base64url: 43 characters from [A-Za-z0-9_-] (contract rule 1).</summary>
        public static string GenerateDeviceSecret(IRandomSource random)
        {
            while (true)
            {
                string secret = Base64Url(random.GetBytes(32));
                // The server rejects secrets with fewer than 8 different characters; 32 random bytes
                // practically never hit that, but never send something the server would refuse.
                if (new HashSet<char>(secret).Count >= 8)
                {
                    return secret;
                }
            }
        }

        public static string Base64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>
        /// Loads the device secret and device id, creating them on first launch. The new values are
        /// written and read back BEFORE the caller may register (contract rule 2): a secret that only
        /// exists in memory would be lost when the app is killed, and the server would hold a hash
        /// nobody can match. A storage READ error is never treated as "no secret": regenerating the
        /// secret for a token the server already knows locks the device out (rule 3).
        /// </summary>
        public static async Task<DeviceCredentials> LoadOrCreateAsync(ISecureStore store, IRandomSource random)
        {
            string? deviceSecret;
            string? deviceId;
            try
            {
                deviceSecret = await store.GetAsync(PusheeStorageKeys.DeviceSecret);
                deviceId = await store.GetAsync(PusheeStorageKeys.DeviceId);
            }
            catch (Exception)
            {
                throw new PusheeException(PusheeErrorCode.StorageFailed, "Secure storage could not be read; registration is skipped until the next launch.");
            }

            try
            {
                if (deviceSecret == null)
                {
                    string fresh = GenerateDeviceSecret(random);
                    await store.SetAsync(PusheeStorageKeys.DeviceSecret, fresh);
                    deviceSecret = await store.GetAsync(PusheeStorageKeys.DeviceSecret);
                    if (deviceSecret != fresh)
                    {
                        throw new InvalidOperationException("read-back mismatch");
                    }
                }

                if (deviceId == null)
                {
                    string freshId = random.NewUuid();
                    await store.SetAsync(PusheeStorageKeys.DeviceId, freshId);
                    deviceId = await store.GetAsync(PusheeStorageKeys.DeviceId);
                    if (deviceId != freshId)
                    {
                        throw new InvalidOperationException("read-back mismatch");
                    }
                }
            }
            catch (Exception)
            {
                throw new PusheeException(PusheeErrorCode.StorageFailed, "The device secret could not be stored; registration is skipped until the next launch.");
            }

            return new DeviceCredentials(deviceSecret!, deviceId!);
        }
    }
}
