#nullable enable
#if UNITY_IOS && !UNITY_EDITOR
using System.Runtime.InteropServices;

namespace Pushee.Unity
{
    /// <summary>
    /// The C functions of Plugins/iOS/PusheeUnityBridge.mm. Returned strings are malloc'd by the plugin
    /// and freed by the marshaller. Asynchronous calls answer through <c>PusheeBridgeReceiver.OnBridgeResult</c>.
    /// </summary>
    internal static class IosNative
    {
        [DllImport("__Internal")]
        internal static extern string? PusheeIos_GetDeviceInfo();

        [DllImport("__Internal")]
        internal static extern void PusheeIos_GetPermissionStatus(int requestId);

        [DllImport("__Internal")]
        internal static extern void PusheeIos_RequestPermission(int requestId);

        /// <summary>The cached APNs token (lowercase hex) or null; also asks iOS to register for remote notifications.</summary>
        [DllImport("__Internal")]
        internal static extern string? PusheeIos_GetPushToken();

        /// <summary>Drains the buffered notification events and switches to live delivery.</summary>
        [DllImport("__Internal")]
        internal static extern string? PusheeIos_TakePendingEvents();

        /// <summary>status: 0 found, 1 not found, 2 Keychain error (for example locked before first unlock).</summary>
        [DllImport("__Internal")]
        internal static extern string? PusheeIos_SecureGet(string key, out int status);

        /// <summary>1 on success.</summary>
        [DllImport("__Internal")]
        internal static extern int PusheeIos_SecureSet(string key, string value);

        /// <summary>1 on success (also when the item did not exist).</summary>
        [DllImport("__Internal")]
        internal static extern int PusheeIos_SecureDelete(string key);
    }
}
#endif
