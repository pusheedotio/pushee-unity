using System;
using System.Collections.Generic;
using Pushee.Unity.Bridge;
using Xunit;

namespace Pushee.Unity.Tests
{
    public class BridgeParserTests
    {
        [Theory]
        [InlineData("granted", PermissionStatus.Granted)]
        [InlineData("provisional", PermissionStatus.Provisional)]
        [InlineData("ephemeral", PermissionStatus.Ephemeral)]
        [InlineData("notDetermined", PermissionStatus.NotDetermined)]
        [InlineData("denied", PermissionStatus.Denied)]
        [InlineData("something-new", PermissionStatus.Denied)]
        [InlineData("", PermissionStatus.Denied)]
        [InlineData(null, PermissionStatus.Denied)]
        public void ParsesPermissionStrings(string? value, PermissionStatus expected)
        {
            Assert.Equal(expected, BridgeParser.ParsePermission(value));
        }

        [Fact]
        public void ParsesIosDeviceInfo()
        {
            var json = "{\"appIdentifier\":\"com.acme.app\",\"timezone\":\"Europe/Berlin\",\"language\":\"de-DE\",\"country\":\"DE\","
                + "\"apnsEnvironment\":\"sandbox\",\"appVersion\":\"2.3.0\",\"osVersion\":\"17.4.1\",\"deviceModel\":\"iPhone15,2\"}";

            var info = BridgeParser.ParseDeviceInfo(json, PusheePlatform.Ios);

            Assert.Equal(PusheePlatform.Ios, info.Platform);
            Assert.Equal("com.acme.app", info.AppIdentifier);
            Assert.Equal("Europe/Berlin", info.Timezone);
            Assert.Equal("de-DE", info.Language);
            Assert.Equal("DE", info.Country);
            Assert.Equal("sandbox", info.ApnsEnvironment);
            Assert.Equal("2.3.0", info.AppVersion);
            Assert.Equal("17.4.1", info.OsVersion);
            Assert.Equal("iPhone15,2", info.DeviceModel);
        }

        [Fact]
        public void IgnoresApnsEnvironmentOnAndroidAndUnknownValues()
        {
            var android = BridgeParser.ParseDeviceInfo("{\"appIdentifier\":\"com.acme.app\",\"apnsEnvironment\":\"sandbox\"}", PusheePlatform.Android);
            var ios = BridgeParser.ParseDeviceInfo("{\"appIdentifier\":\"com.acme.app\",\"apnsEnvironment\":\"staging\"}", PusheePlatform.Ios);

            Assert.Null(android.ApnsEnvironment);
            Assert.Null(ios.ApnsEnvironment);
        }

        [Fact]
        public void TreatsEmptyAndMistypedFieldsAsUnknown()
        {
            var info = BridgeParser.ParseDeviceInfo("{\"appIdentifier\":\"com.acme.app\",\"timezone\":\"\",\"language\":42,\"country\":null}", PusheePlatform.Android);

            Assert.Null(info.Timezone);
            Assert.Null(info.Language);
            Assert.Null(info.Country);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not json")]
        [InlineData("[]")]
        [InlineData("{\"timezone\":\"Europe/Berlin\"}")]
        public void RejectsDeviceInfoWithoutAppIdentifier(string? json)
        {
            Assert.Throws<FormatException>(() => BridgeParser.ParseDeviceInfo(json, PusheePlatform.Ios));
        }

        [Fact]
        public void ParsesAnIosNotificationEvent()
        {
            var json = "{\"payload\":{\"aps\":{\"alert\":{\"title\":\"Order shipped\"}},\"order_id\":\"1042\","
                + "\"pushee\":{\"id\":\"01jc5x3k9m2v7n4q8r6t0y1zab\"}},\"title\":\"Order shipped\",\"body\":\"On its way.\",\"actionId\":\"track\"}";

            var notification = BridgeParser.ParseNotification(json);

            Assert.NotNull(notification);
            Assert.Equal("Order shipped", notification!.Title);
            Assert.Equal("On its way.", notification.Body);
            Assert.Equal("track", notification.ActionId);
            Assert.Equal("1042", notification.Payload["order_id"]);
            var pushee = Assert.IsAssignableFrom<IDictionary<string, object?>>(notification.Payload["pushee"]);
            Assert.Equal("01jc5x3k9m2v7n4q8r6t0y1zab", pushee["id"]);
        }

        [Fact]
        public void ParsesAnAndroidPayloadSentAsAJsonString()
        {
            var json = "{\"payload\":\"{\\\"pushee_id\\\":\\\"abc\\\",\\\"deep_link\\\":\\\"acme://orders/1042\\\"}\"}";

            var notification = BridgeParser.ParseNotification(json);

            Assert.NotNull(notification);
            Assert.Equal("abc", notification!.Payload["pushee_id"]);
            Assert.Equal("acme://orders/1042", notification.Payload["deep_link"]);
            Assert.Null(notification.Title);
            Assert.Null(notification.ActionId);
        }

        [Fact]
        public void GivesAnEmptyPayloadWhenItIsMissing()
        {
            var notification = BridgeParser.ParseNotification("{\"title\":\"Hi\"}");

            Assert.NotNull(notification);
            Assert.Empty(notification!.Payload);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("[1,2]")]
        [InlineData("{broken")]
        public void ReturnsNullForAMessageThatIsNotAnObject(string? json)
        {
            Assert.Null(BridgeParser.ParseNotification(json));
        }

        [Fact]
        public void ParsesBufferedEventsAndSkipsUnknownKinds()
        {
            var json = "[{\"kind\":\"opened\",\"payload\":{\"pushee_id\":\"a\"},\"actionId\":\"track\"},"
                + "{\"kind\":\"received\",\"payload\":{\"pushee_id\":\"b\"}},"
                + "{\"kind\":\"dismissed\",\"payload\":{}},"
                + "42]";

            var events = BridgeParser.ParseBufferedEvents(json);

            Assert.Equal(2, events.Count);
            Assert.True(events[0].Opened);
            Assert.Equal("a", events[0].Notification.Payload["pushee_id"]);
            Assert.Equal("track", events[0].Notification.ActionId);
            Assert.False(events[1].Opened);
            Assert.Equal("b", events[1].Notification.Payload["pushee_id"]);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("{}")]
        [InlineData("not json")]
        public void ReturnsNoBufferedEventsForEmptyOrBrokenInput(string? json)
        {
            Assert.Empty(BridgeParser.ParseBufferedEvents(json));
        }

        [Fact]
        public void ParsesBridgeResults()
        {
            var ok = BridgeParser.ParseResult("{\"id\":7,\"value\":\"granted\"}");
            var failed = BridgeParser.ParseResult("{\"id\":8,\"error\":\"firebase_not_configured\"}");

            Assert.NotNull(ok);
            Assert.Equal(7, ok!.Id);
            Assert.Equal("granted", ok.Value);
            Assert.Null(ok.Error);
            Assert.NotNull(failed);
            Assert.Equal(8, failed!.Id);
            Assert.Null(failed.Value);
            Assert.Equal("firebase_not_configured", failed.Error);
        }

        [Theory]
        [InlineData("{\"value\":\"granted\"}")]
        [InlineData("{\"id\":\"seven\"}")]
        [InlineData("{\"id\":null}")]
        [InlineData("garbage")]
        public void IgnoresBridgeResultsWithoutANumericId(string json)
        {
            Assert.Null(BridgeParser.ParseResult(json));
        }
    }
}
