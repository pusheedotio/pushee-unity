#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Pushee.Unity.Bridge;
using UnityEngine;

namespace Pushee.Unity
{
    /// <summary>
    /// <see cref="IPusheePlatform"/> on top of the native plugins: Plugins/iOS (APNs) and
    /// Plugins/Android (FCM). In the Editor and on other platforms there is no push token, so the
    /// core never registers; a warning says so once.
    /// </summary>
    internal sealed class UnityPlatform : IPusheePlatform, ILaunchUrlOpener
    {
        /// <summary>The permission dialog can stay open; after this the current status is used.</summary>
        private static readonly TimeSpan PermissionTimeout = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan TokenTimeout = TimeSpan.FromSeconds(60);

        private readonly PusheeBridgeReceiver receiver;
        private readonly BridgeRequests requests = new BridgeRequests();

#if UNITY_ANDROID && !UNITY_EDITOR
        private const string AndroidBridgeClass = "io.pushee.unity.PusheeUnityBridge";
        private AndroidJavaClass? androidBridge;
#endif

        internal UnityPlatform(PusheeBridgeReceiver receiver)
        {
            this.receiver = receiver;
            receiver.BridgeResult += OnBridgeResult;
            receiver.PushToken += OnPushToken;
            receiver.NotificationReceived += json => Forward(json, NotificationReceived);
            receiver.NotificationOpened += json => Forward(json, NotificationOpened);
            receiver.Foregrounded += OnForegrounded;
        }

        public event Action<string>? PushTokenChanged;
        public event Action<NativeNotification>? NotificationReceived;
        public event Action<NativeNotification>? NotificationOpened;
        public event Action? Foregrounded;

        /// <summary>True on an iOS or Android device build, where push works.</summary>
        internal static bool IsNative
        {
            get
            {
#if (UNITY_IOS || UNITY_ANDROID) && !UNITY_EDITOR
                return true;
#else
                return false;
#endif
            }
        }

        internal static PusheePlatform CurrentPlatform
        {
            get
            {
#if UNITY_ANDROID
                return PusheePlatform.Android;
#else
                return PusheePlatform.Ios;
#endif
            }
        }

        /// <summary>
        /// A tap opened a notification with a safe launch URL (checked by the core): Application.OpenURL
        /// on the main thread hands it to the OS (browser, universal / app link or deep link).
        /// </summary>
        public void OpenLaunchUrl(Uri url)
        {
            var target = url.OriginalString;
            receiver.Post(() => Application.OpenURL(target));
        }

        public Task<DeviceInfo> GetDeviceInfoAsync()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return Task.FromResult(BridgeParser.ParseDeviceInfo(IosNative.PusheeIos_GetDeviceInfo(), PusheePlatform.Ios));
#elif UNITY_ANDROID && !UNITY_EDITOR
            return receiver.RunOnMainThread(() => BridgeParser.ParseDeviceInfo(Android().CallStatic<string>("getDeviceInfoJson"), PusheePlatform.Android));
#else
            Debug.LogWarning("[Pushee] Push notifications need an iOS or Android device build; in the Editor the SDK runs without a push token and never registers.");
            return Task.FromResult(new DeviceInfo
            {
                Platform = CurrentPlatform,
                AppIdentifier = string.IsNullOrEmpty(Application.identifier) ? "com.example.editor" : Application.identifier,
                Timezone = null,
                Language = null,
                Country = null,
                ApnsEnvironment = null,
                AppVersion = Application.version,
                OsVersion = null,
                DeviceModel = null,
            });
#endif
        }

        public async Task<PermissionStatus> GetPermissionStatusAsync()
        {
#if UNITY_IOS && !UNITY_EDITOR
            var id = requests.Create(out var task);
            IosNative.PusheeIos_GetPermissionStatus(id);
            return BridgeParser.ParsePermission(await WithTimeout(id, task, TokenTimeout).ConfigureAwait(false));
#elif UNITY_ANDROID && !UNITY_EDITOR
            return BridgeParser.ParsePermission(await receiver.RunOnMainThread(() => Android().CallStatic<string>("getPermissionStatus")).ConfigureAwait(false));
#else
            await Task.CompletedTask.ConfigureAwait(false);
            return PermissionStatus.NotDetermined;
#endif
        }

        public async Task<PermissionStatus> RequestPermissionAsync()
        {
#if UNITY_IOS && !UNITY_EDITOR
            var id = requests.Create(out var task);
            IosNative.PusheeIos_RequestPermission(id);
            var value = await WithTimeout(id, task, PermissionTimeout).ConfigureAwait(false);
            return value == null ? await GetPermissionStatusAsync().ConfigureAwait(false) : BridgeParser.ParsePermission(value);
#elif UNITY_ANDROID && !UNITY_EDITOR
            var id = requests.Create(out var task);
            await receiver.RunOnMainThread(() =>
            {
                Android().CallStatic("requestPermission", id);
                return true;
            }).ConfigureAwait(false);
            var value = await WithTimeout(id, task, PermissionTimeout).ConfigureAwait(false);
            return value == null ? await GetPermissionStatusAsync().ConfigureAwait(false) : BridgeParser.ParsePermission(value);
#else
            await Task.CompletedTask.ConfigureAwait(false);
            return PermissionStatus.NotDetermined;
#endif
        }

        public async Task<string?> GetPushTokenAsync()
        {
#if UNITY_IOS && !UNITY_EDITOR
            // The APNs token arrives through didRegisterForRemoteNotifications; until then this is
            // null and the token is reported later as PushTokenChanged.
            await Task.CompletedTask.ConfigureAwait(false);
            return IosNative.PusheeIos_GetPushToken();
#elif UNITY_ANDROID && !UNITY_EDITOR
            var id = requests.Create(out var task);
            await receiver.RunOnMainThread(() =>
            {
                Android().CallStatic("getPushToken", id);
                return true;
            }).ConfigureAwait(false);
            try
            {
                return await WithTimeout(id, task, TokenTimeout).ConfigureAwait(false);
            }
            catch (BridgeException e)
            {
                if (e.Code == "firebase_not_configured")
                {
                    Debug.LogError("[Pushee] Firebase is not configured: add google-services.json and the Firebase App package (see the Pushee Unity README). No FCM token, so the device cannot register.");
                }

                return null;
            }
#else
            await Task.CompletedTask.ConfigureAwait(false);
            return null;
#endif
        }

        public async Task DeletePushTokenAsync()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            var id = requests.Create(out var task);
            await receiver.RunOnMainThread(() =>
            {
                Android().CallStatic("deletePushToken", id);
                return true;
            }).ConfigureAwait(false);
            try
            {
                await WithTimeout(id, task, TokenTimeout).ConfigureAwait(false);
            }
            catch (BridgeException)
            {
                // The caller asks for a new token next and handles a missing one.
            }
#else
            // iOS cannot force a new APNs token (contract, Recovering from 401).
            await Task.CompletedTask.ConfigureAwait(false);
#endif
        }

        public IReadOnlyList<BufferedNotification> TakePendingEvents()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return BridgeParser.ParseBufferedEvents(IosNative.PusheeIos_TakePendingEvents());
#elif UNITY_ANDROID && !UNITY_EDITOR
            var task = receiver.RunOnMainThread(() => Android().CallStatic<string>("takePendingEventsJson"));
            // Synchronous by interface. Off the main thread this waits for the next frame.
            if (!task.Wait(TimeSpan.FromSeconds(5)))
            {
                Debug.LogWarning("[Pushee] Timed out reading buffered notification events.");
                return Array.Empty<BufferedNotification>();
            }

            return BridgeParser.ParseBufferedEvents(task.Result);
#else
            return Array.Empty<BufferedNotification>();
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaClass Android()
        {
            return androidBridge ?? (androidBridge = new AndroidJavaClass(AndroidBridgeClass));
        }
#endif

        private async Task<string?> WithTimeout(int id, Task<string?> task, TimeSpan timeout)
        {
            var winner = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
            if (winner != task)
            {
                requests.Abandon(id, "timeout");
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (BridgeException)
                {
                    // the abandoned call
                }

                return null;
            }

            return await task.ConfigureAwait(false);
        }

        private void OnBridgeResult(string json)
        {
            var result = BridgeParser.ParseResult(json);
            if (result != null)
            {
                requests.Complete(result);
            }
        }

        private void OnPushToken(string token)
        {
            if (!string.IsNullOrEmpty(token))
            {
                PushTokenChanged?.Invoke(token);
            }
        }

        private void OnForegrounded()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            // A tap on a notification while the app was in the background arrives as the activity's
            // new intent; the plugin turns it into an OnNotificationOpened message.
            try
            {
                Android().CallStatic("consumeLaunchIntent");
            }
            catch (Exception)
            {
                Debug.LogWarning("[Pushee] Could not read the launch intent.");
            }
#endif
            Foregrounded?.Invoke();
        }

        private static void Forward(string json, Action<NativeNotification>? handler)
        {
            var notification = BridgeParser.ParseNotification(json);
            if (notification != null)
            {
                handler?.Invoke(notification);
            }
        }
    }
}
