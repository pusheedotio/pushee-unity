#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Pushee.Unity.Bridge
{
    /// <summary>
    /// The answer to an asynchronous native call (permission, push token): the native side sends
    /// <c>{"id": n, "value": "...", "error": "..."}</c> to <c>PusheeBridgeReceiver.OnBridgeResult</c>.
    /// </summary>
    public sealed class BridgeResult
    {
        public BridgeResult(int id, string? value, string? error)
        {
            Id = id;
            Value = value;
            Error = error;
        }

        public int Id { get; }
        public string? Value { get; }
        /// <summary>A short error code from the native side (never a token or secret).</summary>
        public string? Error { get; }
    }

    /// <summary>
    /// Turns the JSON the iOS and Android plugins send into the core's types. Free of UnityEngine so
    /// it is unit-tested with the core (Tests~). Every method tolerates missing or mistyped fields:
    /// a broken message from the native layer must never throw into the Unity player loop, except
    /// <see cref="ParseDeviceInfo"/>, whose caller treats a failure as "the native layer is missing".
    /// </summary>
    public static class BridgeParser
    {
        /// <summary>
        /// Native permission strings: <c>granted</c>, <c>provisional</c>, <c>ephemeral</c>,
        /// <c>notDetermined</c>, <c>denied</c>. Anything else counts as denied (contract rule 13:
        /// the device then registers with <c>notifications_enabled: false</c>).
        /// </summary>
        public static PermissionStatus ParsePermission(string? value)
        {
            switch ((value ?? string.Empty).Trim())
            {
                case "granted": return PermissionStatus.Granted;
                case "provisional": return PermissionStatus.Provisional;
                case "ephemeral": return PermissionStatus.Ephemeral;
                case "notDetermined": return PermissionStatus.NotDetermined;
                default: return PermissionStatus.Denied;
            }
        }

        /// <summary>Device facts for registration. Throws <see cref="FormatException"/> without an app identifier.</summary>
        public static DeviceInfo ParseDeviceInfo(string? json, PusheePlatform platform)
        {
            var obj = ParseObject(json);
            var appIdentifier = obj == null ? null : Str(obj, "appIdentifier");
            if (obj == null || appIdentifier == null)
            {
                throw new FormatException("The native layer sent no device information.");
            }

            string? apnsEnvironment = null;
            if (platform == PusheePlatform.Ios)
            {
                var env = Str(obj, "apnsEnvironment");
                apnsEnvironment = env == "sandbox" || env == "production" ? env : null;
            }

            return new DeviceInfo
            {
                Platform = platform,
                AppIdentifier = appIdentifier,
                Timezone = Str(obj, "timezone"),
                Language = Str(obj, "language"),
                Country = Str(obj, "country"),
                ApnsEnvironment = apnsEnvironment,
                AppVersion = Str(obj, "appVersion"),
                OsVersion = Str(obj, "osVersion"),
                DeviceModel = Str(obj, "deviceModel"),
            };
        }

        /// <summary>
        /// One notification event: <c>{"payload": {...}, "title": ..., "body": ..., "actionId": ...}</c>.
        /// <c>payload</c> is the iOS <c>userInfo</c> or the Android FCM data map (strings); Android may
        /// send it as a JSON string. Returns null for a message that is not an object.
        /// </summary>
        public static NativeNotification? ParseNotification(string? json)
        {
            return ToNotification(ParseObject(json));
        }

        /// <summary>
        /// The events the native layer buffered before Unity listened (a tap that launched the app):
        /// a JSON list of notification events with <c>kind</c> <c>received</c> or <c>opened</c>.
        /// Unknown kinds and malformed entries are skipped.
        /// </summary>
        public static IReadOnlyList<BufferedNotification> ParseBufferedEvents(string? json)
        {
            var result = new List<BufferedNotification>();
            if (string.IsNullOrEmpty(json))
            {
                return result;
            }

            object? parsed;
            try
            {
                parsed = PusheeJson.Parse(json!);
            }
            catch (Exception)
            {
                return result;
            }

            if (!(parsed is IList<object?> list))
            {
                return result;
            }

            foreach (var item in list)
            {
                if (!(item is IDictionary<string, object?> obj))
                {
                    continue;
                }

                var kind = Str(obj, "kind");
                if (kind != "received" && kind != "opened")
                {
                    continue;
                }

                var notification = ToNotification(obj);
                if (notification == null)
                {
                    continue;
                }

                result.Add(new BufferedNotification { Opened = kind == "opened", Notification = notification });
            }

            return result;
        }

        /// <summary>Parses an <c>OnBridgeResult</c> message; null when it has no numeric id.</summary>
        public static BridgeResult? ParseResult(string? json)
        {
            var obj = ParseObject(json);
            if (obj == null || !obj.TryGetValue("id", out var rawId) || rawId == null)
            {
                return null;
            }

            int id;
            try
            {
                id = Convert.ToInt32(rawId, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return null;
            }

            return new BridgeResult(id, Str(obj, "value"), Str(obj, "error"));
        }

        private static NativeNotification? ToNotification(IDictionary<string, object?>? obj)
        {
            if (obj == null)
            {
                return null;
            }

            var payload = new Dictionary<string, object?>();
            obj.TryGetValue("payload", out var rawPayload);
            if (rawPayload is string payloadJson)
            {
                rawPayload = ParseObject(payloadJson);
            }

            if (rawPayload is IDictionary<string, object?> source)
            {
                foreach (var pair in source)
                {
                    payload[pair.Key] = pair.Value;
                }
            }

            return new NativeNotification
            {
                Payload = payload,
                Title = Str(obj, "title"),
                Body = Str(obj, "body"),
                ActionId = Str(obj, "actionId"),
            };
        }

        private static IDictionary<string, object?>? ParseObject(string? json)
        {
            if (string.IsNullOrEmpty(json))
            {
                return null;
            }

            try
            {
                return PusheeJson.Parse(json!) as IDictionary<string, object?>;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>A non-empty string field, or null.</summary>
        private static string? Str(IDictionary<string, object?> obj, string key)
        {
            return obj.TryGetValue(key, out var value) && value is string s && s.Length > 0 ? s : null;
        }
    }
}
