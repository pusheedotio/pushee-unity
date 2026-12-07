// Pushee Unity SDK, iOS plugin. The C functions are called from C# (Runtime/Unity/IosNative.cs)
// through [DllImport("__Internal")]. Returned strings are malloc'd; the IL2CPP marshaller frees them.
// Events go to the GameObject "PusheeBridgeReceiver" through UnitySendMessage.

#pragma once

#ifdef __cplusplus
extern "C" {
#endif

/// JSON: appIdentifier, timezone, language, country, apnsEnvironment, appVersion, osVersion, deviceModel.
char *PusheeIos_GetDeviceInfo(void);

/// Answers OnBridgeResult {"id", "value"} with granted / provisional / ephemeral / denied / notDetermined.
void PusheeIos_GetPermissionStatus(int requestId);

/// Asks for alert, sound and badge permission, then answers like PusheeIos_GetPermissionStatus.
void PusheeIos_RequestPermission(int requestId);

/// The APNs device token as lowercase hex, or NULL while iOS has not delivered one yet.
/// Also calls registerForRemoteNotifications; a later token is sent as OnPushToken.
char *PusheeIos_GetPushToken(void);

/// The notification events buffered before Unity listened, as a JSON list; from now on events
/// are sent live (OnNotificationReceived / OnNotificationOpened).
char *PusheeIos_TakePendingEvents(void);

/// Keychain, service "pushee", kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly.
/// status: 0 found, 1 not found, 2 error.
char *PusheeIos_SecureGet(const char *key, int *status);
/// 1 on success.
int PusheeIos_SecureSet(const char *key, const char *value);
/// 1 on success (also when there was no item).
int PusheeIos_SecureDelete(const char *key);

#ifdef __cplusplus
}
#endif
