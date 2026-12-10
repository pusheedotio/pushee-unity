using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Xunit;

namespace Pushee.Unity.Tests
{
    /// <summary>
    /// Replays contract-rules.json, the SDK contract fixture shared by every Pushee SDK (canonical copy:
    /// sdks/contract/fixtures in the monorepo, refreshed with `node sdks/contract/sync.mjs`; the server
    /// replays the same cases against the real API): the retry classification, the tag and custom event
    /// checks, the APNs and FCM payload parsing and the launch URL safety check.
    /// The same file as sdks/maui/tests/Pushee.Core.Tests/ContractRulesTests.cs, run on Runtime/Core.
    /// </summary>
    public class ContractRulesTests
    {
        // Contract/ holds the copies of sdks/contract/fixtures (node sdks/contract/sync.mjs), read from the source tree.
        private static string FixturePath(string name) => Path.Combine(SourceDirectory(), "Contract", name);

        private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

        private static readonly Lazy<IDictionary<string, object?>> Rules = new Lazy<IDictionary<string, object?>>(
            () => (IDictionary<string, object?>)PusheeJson.Parse(File.ReadAllText(FixturePath("contract-rules.json")))!);

        private static readonly Lazy<IDictionary<string, object?>> Examples = new Lazy<IDictionary<string, object?>>(
            () => (IDictionary<string, object?>)((IDictionary<string, object?>)PusheeJson.Parse(File.ReadAllText(FixturePath("contract-examples.json")))!)["examples"]!);

        private static IEnumerable<IDictionary<string, object?>> Cases(string section)
        {
            var list = (IList<object?>)((IDictionary<string, object?>)Rules.Value[section]!)["cases"]!;
            return list.Cast<IDictionary<string, object?>>();
        }

        private static object? Field(IDictionary<string, object?> map, string key)
        {
            return map.TryGetValue(key, out object? value) ? value : null;
        }

        [Fact]
        public void ClassifiesEveryStatusLikeTheRetryTable()
        {
            foreach (IDictionary<string, object?> c in Cases("retry"))
            {
                string name = (string)c["name"]!;
                object? status = Field(c, "status");
                if (status == null)
                {
                    // A network error or timeout: the client maps the exception to Retry(null, null)
                    // without classifying a status (PusheeClient.CallAsync).
                    Assert.Equal("retry", (string)c["outcome"]!);
                    continue;
                }

                object? body = Field(c, "body_example") is string example ? Examples.Value[example] : null;
                ApiOutcome outcome = ApiOutcome.Classify(Convert.ToInt32(status, CultureInfo.InvariantCulture), body, Field(c, "retry_after") as string);
                string kind;
                switch (outcome.Kind)
                {
                    case OutcomeKind.Ok:
                        kind = "success";
                        break;
                    case OutcomeKind.Retry:
                        kind = "retry";
                        break;
                    case OutcomeKind.Unauthenticated:
                        kind = "unauthenticated";
                        break;
                    case OutcomeKind.Limit:
                        kind = "plan_limit";
                        break;
                    default:
                        kind = "fail";
                        break;
                }

                Assert.True((string)c["outcome"]! == kind, name + ": expected " + c["outcome"] + ", got " + kind);
                if (outcome.Kind == OutcomeKind.Retry && c.ContainsKey("retry_after_seconds"))
                {
                    object? seconds = c["retry_after_seconds"];
                    Assert.Equal(seconds == null ? (long?)null : Convert.ToInt64(seconds, CultureInfo.InvariantCulture), outcome.RetryAfterSeconds);
                }

                if (outcome.Kind == OutcomeKind.Limit)
                {
                    Assert.Equal((string)c["code"]!, outcome.Code);
                }
            }
        }

        [Fact]
        public void ChecksTagsLikeTheServer()
        {
            foreach (IDictionary<string, object?> c in Cases("tags"))
            {
                var tags = (IDictionary<string, object?>)c["tags"]!;
                AssertValidity((string)c["name"]!, (bool)c["valid"]!, PusheeErrorCode.InvalidTags, () => Validation.ValidateTags(tags));
            }
        }

        [Fact]
        public void ChecksCustomEventsLikeTheServer()
        {
            foreach (IDictionary<string, object?> c in Cases("events"))
            {
                var evt = (IDictionary<string, object?>)c["event"]!;
                var properties = Field(evt, "properties") as IDictionary<string, object?>;
                object? value = Field(evt, "value");
                double? number = value == null ? (double?)null : Convert.ToDouble(value, CultureInfo.InvariantCulture);
                AssertValidity((string)c["name"]!, (bool)c["valid"]!, PusheeErrorCode.InvalidEvent, () => Validation.ValidateCustomEvent((string?)evt["name"], properties, number));
            }
        }

        [Fact]
        public void ParsesEveryPayloadIntoTheExpectedNotification()
        {
            foreach (IDictionary<string, object?> c in Cases("payloads"))
            {
                string name = (string)c["name"]!;
                var expect = (IDictionary<string, object?>)c["expect"]!;

                PusheeNotification ios = PayloadParser.ParseIos((IDictionary<string, object?>)c["ios"]!);
                AssertParsed(name + " (ios)", expect, ios);

                var message = (IDictionary<string, object?>)c["android"]!;
                var shown = Field(message, "notification") as IDictionary<string, object?>;
                PusheeNotification android = PayloadParser.ParseAndroid(
                    (IDictionary<string, object?>)message["data"]!,
                    shown == null ? null : Field(shown, "title") as string,
                    shown == null ? null : Field(shown, "body") as string);
                AssertParsed(name + " (android)", expect, android);
            }
        }

        [Fact]
        public void OpensOnlySafeLaunchUrls()
        {
            foreach (IDictionary<string, object?> c in Cases("launch_urls"))
            {
                string url = (string)c["url"]!;
                Assert.True((bool)c["safe"]! == (LaunchUrlFilter.Safe(url) != null), url);
            }
        }

        private static void AssertParsed(string name, IDictionary<string, object?> expect, PusheeNotification n)
        {
            Assert.True(Equals(Field(expect, "notification_id"), n.NotificationId), name + ": notification_id");
            Assert.True(Equals(Field(expect, "title"), n.Title), name + ": title");
            Assert.True(Equals(Field(expect, "body"), n.Body), name + ": body");
            Assert.True(Equals(Field(expect, "image"), n.ImageUrl), name + ": image");
            Assert.True(Equals(Field(expect, "launch_url"), n.LaunchUrl), name + ": launch_url");
            Assert.True((bool)expect["silent"]! == n.Silent, name + ": silent");

            var actions = ((IList<object?>)expect["actions"]!).Cast<IDictionary<string, object?>>()
                .Select(a => (string)a["id"]! + "|" + (string)a["title"]!).ToArray();
            Assert.Equal(actions, n.Actions.Select(a => a.Id + "|" + a.Title).ToArray());

            foreach (KeyValuePair<string, object?> pair in (IDictionary<string, object?>)expect["data"]!)
            {
                Assert.True(n.Data.TryGetValue(pair.Key, out string? actual) && actual == (string?)pair.Value, name + ": data." + pair.Key);
            }
        }

        private static void AssertValidity(string name, bool valid, PusheeErrorCode code, Action check)
        {
            PusheeException? error = null;
            try
            {
                check();
            }
            catch (PusheeException e)
            {
                error = e;
            }

            if (valid)
            {
                Assert.True(error == null, name + ": rejected (" + error?.Message + "), but the server accepts it");
            }
            else
            {
                Assert.True(error != null, name + ": accepted, but the server answers 422");
                Assert.Equal(code, error!.Code);
            }
        }
    }
}
