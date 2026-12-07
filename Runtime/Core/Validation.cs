#nullable enable

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Pushee
{
    /// <summary>
    /// Client-side checks of the contract's tag and custom event rules, so an obviously wrong call fails
    /// at once instead of as a 422 after a network round trip. The server stays the authority (the
    /// 100-tags-per-device total is counted there, after the merge).
    /// </summary>
    internal static class Validation
    {
        public const int MaxTagsPerRequest = 100;
        public const int TagValueMaxLength = 256;
        public const int MaxEventsPerRequest = 50;
        public const int MaxEventProperties = 20;
        public const int EventPropertyValueMaxLength = 256;
        public const double MaxEventValue = 1_000_000_000;
        public const int ExternalIdMaxLength = 255;

        private static readonly Regex KeyPattern = new Regex("^[A-Za-z0-9_.:-]{1,64}\\z", RegexOptions.CultureInvariant);
        private static readonly Regex HashPattern = new Regex("^[0-9a-fA-F]{64}\\z", RegexOptions.CultureInvariant);

        public static bool IsIdentityHash(string? value) => value != null && HashPattern.IsMatch(value);

        public static void ValidateTags(IDictionary<string, object?>? tags)
        {
            if (tags == null || tags.Count == 0)
            {
                throw new PusheeException(PusheeErrorCode.InvalidTags, "At least one tag is required.");
            }

            if (tags.Count > MaxTagsPerRequest)
            {
                throw new PusheeException(PusheeErrorCode.InvalidTags, "At most " + MaxTagsPerRequest + " tags per call.");
            }

            foreach (KeyValuePair<string, object?> pair in tags)
            {
                if (pair.Key == null || !KeyPattern.IsMatch(pair.Key))
                {
                    throw new PusheeException(PusheeErrorCode.InvalidTags, "Tag keys are 1 to 64 characters from A-Z, a-z, 0-9, _ . : -");
                }

                if (pair.Key.StartsWith("pushee_", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PusheeException(PusheeErrorCode.InvalidTags, "Tag keys starting with pushee_ are reserved.");
                }

                object? value = pair.Value;
                if (value == null || value is bool)
                {
                    continue;
                }

                if (PusheeJson.IsNumber(value))
                {
                    if (!IsFinite(value))
                    {
                        throw new PusheeException(PusheeErrorCode.InvalidTags, "Tag values must be finite numbers.");
                    }

                    continue;
                }

                if (!(value is string s))
                {
                    throw new PusheeException(PusheeErrorCode.InvalidTags, "Tag values are strings, numbers, booleans or null.");
                }

                if (s.Trim().Length > TagValueMaxLength)
                {
                    throw new PusheeException(PusheeErrorCode.InvalidTags, "Tag values are at most " + TagValueMaxLength + " characters.");
                }

                if (s.IndexOf('\0') >= 0)
                {
                    throw new PusheeException(PusheeErrorCode.InvalidTags, "Tag values may not contain NUL bytes.");
                }
            }
        }

        /// <summary>
        /// A 422 rejects the whole batch it is in, so an invalid event must never reach the queue: it
        /// would take up to 49 valid events down with it.
        /// </summary>
        public static void ValidateCustomEvent(string? name, IDictionary<string, object?>? properties, double? value)
        {
            if (name == null || !KeyPattern.IsMatch(name))
            {
                throw new PusheeException(PusheeErrorCode.InvalidEvent, "Event names are 1 to 64 characters from A-Z, a-z, 0-9, _ . : -");
            }

            if (name.StartsWith("pushee_", StringComparison.OrdinalIgnoreCase))
            {
                throw new PusheeException(PusheeErrorCode.InvalidEvent, "Event names starting with pushee_ are reserved.");
            }

            if (properties != null)
            {
                if (properties.Count > MaxEventProperties)
                {
                    throw new PusheeException(PusheeErrorCode.InvalidEvent, "At most " + MaxEventProperties + " properties per event.");
                }

                foreach (KeyValuePair<string, object?> pair in properties)
                {
                    if (pair.Key == null || !KeyPattern.IsMatch(pair.Key))
                    {
                        throw new PusheeException(PusheeErrorCode.InvalidEvent, "Property keys are 1 to 64 characters from A-Z, a-z, 0-9, _ . : -");
                    }

                    object? v = pair.Value;
                    if (v == null || v is bool)
                    {
                        continue;
                    }

                    if (PusheeJson.IsNumber(v))
                    {
                        if (!IsFinite(v))
                        {
                            throw new PusheeException(PusheeErrorCode.InvalidEvent, "Property values must be finite numbers.");
                        }

                        continue;
                    }

                    if (v is string s)
                    {
                        if (s.Length > EventPropertyValueMaxLength)
                        {
                            throw new PusheeException(PusheeErrorCode.InvalidEvent, "Property values are at most " + EventPropertyValueMaxLength + " characters.");
                        }

                        continue;
                    }

                    throw new PusheeException(PusheeErrorCode.InvalidEvent, "Property values are strings, numbers, booleans or null (no nested objects or arrays).");
                }
            }

            if (value.HasValue)
            {
                double v = value.Value;
                if (double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) > MaxEventValue)
                {
                    throw new PusheeException(PusheeErrorCode.InvalidEvent, "The event value must be a finite number between -1000000000 and 1000000000.");
                }
            }
        }

        /// <summary>The wire form of one event; empty or missing optional fields are omitted.</summary>
        public static Dictionary<string, object?> BuildCustomEvent(string name, IDictionary<string, object?>? properties, double? value, string? notification)
        {
            var evt = new Dictionary<string, object?> { ["name"] = name };
            if (properties != null && properties.Count > 0)
            {
                var copy = new Dictionary<string, object?>();
                foreach (KeyValuePair<string, object?> pair in properties)
                {
                    copy[pair.Key] = pair.Value;
                }

                evt["properties"] = copy;
            }

            if (value.HasValue)
            {
                evt["value"] = value.Value;
            }

            if (notification != null)
            {
                evt["notification"] = notification;
            }

            return evt;
        }

        private static bool IsFinite(object number)
        {
            if (number is double d)
            {
                return !double.IsNaN(d) && !double.IsInfinity(d);
            }

            if (number is float f)
            {
                return !float.IsNaN(f) && !float.IsInfinity(f);
            }

            return true;
        }
    }
}
