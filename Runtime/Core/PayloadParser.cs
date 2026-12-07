#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;

namespace Pushee
{
    /// <summary>Turns the push payloads of docs/sdk-contract.md ("What the SDK receives") into <see cref="PusheeNotification"/>.</summary>
    public static class PayloadParser
    {
        /// <summary>
        /// iOS `userInfo`: `aps` holds the alert, `pushee` holds `id`, `image` and `actions`, and the
        /// customer's data keys are top-level strings next to them (contract, "iOS (APNs)").
        /// </summary>
        public static PusheeNotification ParseIos(IDictionary<string, object?> userInfo, string? title = null, string? body = null)
        {
            IDictionary<string, object?> pushee = Map(Get(userInfo, "pushee"));
            IDictionary<string, object?> aps = Map(Get(userInfo, "aps"));
            IDictionary<string, object?> alert = Map(Get(aps, "alert"));
            var data = new Dictionary<string, string>();
            foreach (KeyValuePair<string, object?> pair in userInfo)
            {
                if (pair.Key == "aps" || pair.Key.StartsWith("pushee", StringComparison.Ordinal))
                {
                    continue;
                }

                data[pair.Key] = Stringify(pair.Value);
            }

            return new PusheeNotification(
                Str(Get(pushee, "id")),
                title ?? Str(Get(alert, "title")),
                body ?? Str(Get(alert, "body")),
                Str(Get(pushee, "image")),
                data,
                ParseActions(Get(pushee, "actions")),
                Str(Get(pushee, "url")),
                IsSilentIos(aps));
        }

        /// <summary>
        /// A silent (background) push: `aps` holds `content-available: 1` (and maybe `badge`), no alert
        /// and no sound (contract, "Push options in the payload").
        /// </summary>
        public static bool IsSilentIos(IDictionary<string, object?> aps)
        {
            if (aps.ContainsKey("alert") || aps.ContainsKey("sound"))
            {
                return false;
            }

            object? flag = Get(aps, "content-available");
            switch (flag)
            {
                case bool b:
                    return b;
                case string s:
                    return s.Trim() == "1";
                case null:
                    return false;
                default:
                    try
                    {
                        return Convert.ToDouble(flag, System.Globalization.CultureInfo.InvariantCulture) == 1;
                    }
                    catch (Exception)
                    {
                        return false;
                    }
            }
        }

        /// <summary>
        /// Android FCM `data` map: all values are strings; `pushee_id`, `pushee_image` and
        /// `pushee_actions` (a JSON string) are Pushee's; every other key is the customer's (contract,
        /// "Android (FCM HTTP v1)"). `pushee_url` stays in the data as well (as on every Pushee Android
        /// SDK). Intent extras of a background tap may also carry FCM's own `google.*` / `gcm.*` keys;
        /// they are dropped.
        /// </summary>
        public static PusheeNotification ParseAndroid(IDictionary<string, object?> dataMap, string? title = null, string? body = null)
        {
            var data = new Dictionary<string, string>();
            foreach (KeyValuePair<string, object?> pair in dataMap)
            {
                string key = pair.Key;
                if ((key.StartsWith("pushee", StringComparison.Ordinal) && key != "pushee_url") || key.StartsWith("google.", StringComparison.Ordinal)
                    || key.StartsWith("gcm.", StringComparison.Ordinal) || key == "from" || key == "collapse_key")
                {
                    continue;
                }

                if (pair.Value == null)
                {
                    continue;
                }

                data[key] = Stringify(pair.Value);
            }

            return new PusheeNotification(
                Str(Get(dataMap, "pushee_id")),
                title,
                body,
                Str(Get(dataMap, "pushee_image")),
                data,
                ParseActions(Get(dataMap, "pushee_actions")),
                Str(Get(dataMap, "pushee_url")),
                string.Equals(Str(Get(dataMap, "pushee_silent")), "true", StringComparison.OrdinalIgnoreCase),
                Str(Get(dataMap, "pushee_large_icon")),
                Str(Get(dataMap, "pushee_group")),
                Str(Get(dataMap, "pushee_group_summary")));
        }

        public static PusheeNotification Parse(PusheePlatform platform, IDictionary<string, object?> payload, string? title, string? body)
        {
            return platform == PusheePlatform.Ios ? ParseIos(payload, title, body) : ParseAndroid(payload, title, body);
        }

        private static object? Get(IDictionary<string, object?> map, string key)
        {
            return map.TryGetValue(key, out object? value) ? value : null;
        }

        private static IDictionary<string, object?> Map(object? value)
        {
            return value as IDictionary<string, object?> ?? new Dictionary<string, object?>();
        }

        private static string? Str(object? value)
        {
            return value is string s && s.Length > 0 ? s : null;
        }

        private static string Stringify(object? value)
        {
            if (value is string s)
            {
                return s;
            }

            try
            {
                return PusheeJson.Serialize(value);
            }
            catch (ArgumentException)
            {
                return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }

        private static IReadOnlyList<PusheeAction> ParseActions(object? value)
        {
            object? list = value;
            if (value is string json)
            {
                if (!PusheeJson.TryParse(json, out list))
                {
                    return Array.Empty<PusheeAction>();
                }
            }

            if (list is string || !(list is IEnumerable items))
            {
                return Array.Empty<PusheeAction>();
            }

            var actions = new List<PusheeAction>();
            foreach (object? item in items)
            {
                if (!(item is IDictionary<string, object?> map))
                {
                    continue;
                }

                string? id = Str(Get(map, "id"));
                string? title = Str(Get(map, "title"));
                if (id != null && title != null)
                {
                    actions.Add(new PusheeAction(id, title));
                }
            }

            return actions;
        }
    }
}
