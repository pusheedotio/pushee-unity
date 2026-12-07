using System;
using System.IO;
using System.Runtime.CompilerServices;
using Pushee.Unity.Bridge;
using Xunit;

namespace Pushee.Unity.Tests
{
    /// <summary>
    /// Push options in the payload (launch URL, silent push, Android large icon and group) as they cross
    /// the native bridge, plus source-level checks of the native plugins and the Unity layer, which
    /// cannot be compiled here (no Unity Editor, Firebase or Xcode project).
    /// </summary>
    public class PayloadOptionsTests
    {
        [Fact]
        public void AnAndroidTapKeepsTheLaunchUrlInTheDataAndExposesIt()
        {
            var native = BridgeParser.ParseNotification(
                "{\"payload\":{\"pushee_id\":\"n1\",\"pushee_url\":\"acme://orders/1042\",\"order_id\":\"1042\"}}")!;
            var n = PayloadParser.ParseAndroid(native.Payload);

            Assert.Equal("acme://orders/1042", n.LaunchUrl);
            Assert.Equal("acme://orders/1042", n.Data["pushee_url"]);
            Assert.NotNull(LaunchUrlFilter.Safe(n.LaunchUrl));
        }

        [Fact]
        public void AnIosSilentPushFromTheBridgeIsSilentWithItsData()
        {
            var native = BridgeParser.ParseNotification(
                "{\"payload\":{\"aps\":{\"content-available\":1},\"pushee\":{\"id\":\"n1\",\"url\":\"https://acme.example\"},\"sync\":\"inbox\"}}")!;
            var n = PayloadParser.ParseIos(native.Payload);

            Assert.True(n.Silent);
            Assert.Equal("inbox", n.Data["sync"]);
            Assert.Equal("https://acme.example", n.LaunchUrl);
        }

        [Fact]
        public void AnAndroidSilentPushAndDisplayDataFromTheBridge()
        {
            var native = BridgeParser.ParseNotification(
                "{\"payload\":{\"pushee_id\":\"n1\",\"pushee_silent\":\"true\",\"pushee_large_icon\":\"ic_avatar\",\"pushee_group\":\"orders\",\"pushee_group_summary\":\"2 orders\"}}")!;
            var n = PayloadParser.ParseAndroid(native.Payload);

            Assert.True(n.Silent);
            Assert.Equal("ic_avatar", n.LargeIcon);
            Assert.Equal("orders", n.Group);
            Assert.Equal("2 orders", n.GroupSummary);
            Assert.Empty(n.Data);
        }

        [Fact]
        public void TheUnityPlatformOpensLaunchUrlsWithApplicationOpenUrlOnTheMainThread()
        {
            var source = Read("Runtime", "Unity", "UnityPlatform.cs");

            Assert.Contains("IPusheePlatform, ILaunchUrlOpener", source);
            Assert.Contains("public void OpenLaunchUrl(Uri url)", source);
            Assert.Contains("receiver.Post(() => Application.OpenURL(target))", source);
        }

        [Fact]
        public void TheAndroidMessagingServiceShowsNothingForASilentPushButReportsIt()
        {
            var source = Read("Plugins", "Android", "Pushee", "PusheeMessagingService.java");

            Assert.Contains("boolean silent = \"true\".equals(data.get(\"pushee_silent\"));", source);
            Assert.Contains("if (!silent && (title != null || body != null))", source);
            var report = source.IndexOf("PusheeUnityBridge.onReceived(data, title, body);", StringComparison.Ordinal);
            Assert.True(report > source.IndexOf("if (!silent", StringComparison.Ordinal), "onReceived must run for every push, silent ones included");
        }

        [Fact]
        public void TheAndroidNotificationGetsTheLargeIconTheGroupAndASummary()
        {
            var source = Read("Plugins", "Android", "Pushee", "PusheeNotifications.java");

            Assert.Contains("largeIcon(context, data.get(\"pushee_large_icon\"))", source);
            Assert.Contains("builder.setLargeIcon(largeIcon)", source);
            Assert.Contains("getIdentifier(value, \"drawable\", context.getPackageName())", source);
            Assert.Contains("setConnectTimeout(LARGE_ICON_TIMEOUT_MS)", source);
            Assert.Contains("setReadTimeout(LARGE_ICON_TIMEOUT_MS)", source);
            Assert.Contains("builder.setGroup(group)", source);
            Assert.Contains("manager.getActiveNotifications()", source);
            Assert.Contains("Build.VERSION.SDK_INT < 23", source);
            Assert.Contains(".setGroupSummary(true)", source);
            Assert.Contains("style.setSummaryText(summary)", source);
            Assert.Contains("data.get(\"pushee_group_summary\")", source);
            // The same stable id as the C# core's AndroidNotificationDisplay.GroupSummaryId.
            Assert.Contains("(\"pushee_group:\" + group).hashCode()", source);
            Assert.Equal(192231205, AndroidNotificationDisplay.GroupSummaryId("orders"));
        }

        [Fact]
        public void TheIosPluginReportsOnlySilentRemoteNotificationsAsReceived()
        {
            var source = Read("Plugins", "iOS", "PusheeUnityBridge.mm");

            Assert.Contains("- (void)didReceiveRemoteNotification:(NSNotification *)notification", source);
            Assert.Contains("!PusheeIsSilent(userInfo)", source);
            Assert.Contains("dict[@\"alert\"] != nil || dict[@\"sound\"] != nil", source);
            Assert.Contains("dict[@\"content-available\"]", source);
            Assert.Contains("[self report:event method:@\"OnNotificationReceived\"]", source);
        }

        [Fact]
        public void TheIosBuildAddsTheRemoteNotificationBackgroundMode()
        {
            var source = Read("Editor", "PusheeIosBuildPostprocessor.cs");

            Assert.Contains("manager.AddBackgroundModes(BackgroundModesOptions.RemoteNotifications);", source);
        }

        private static string Read(params string[] parts)
        {
            var unityRoot = Path.GetFullPath(Path.Combine(SourceDirectory(), "..", ".."));
            var segments = new string[parts.Length + 1];
            segments[0] = unityRoot;
            Array.Copy(parts, 0, segments, 1, parts.Length);
            return File.ReadAllText(Path.Combine(segments));
        }

        private static string SourceDirectory([CallerFilePath] string path = "")
        {
            return Path.GetDirectoryName(path)!;
        }
    }
}
