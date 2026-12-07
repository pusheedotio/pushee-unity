# Pushee (Unity)

[![CI](https://github.com/pusheedotio/pushee-unity/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/pusheedotio/pushee-unity/actions/workflows/ci.yml)

Push notifications for Unity games and apps through [Pushee](https://pushee.io): device registration, user identity (with identity verification), tags, custom events, delivery and tap events, privacy consent mode and an offline queue, on iOS (APNs) and Android (FCM).

- **C# core** (`Runtime/Core`, shared with the .NET MAUI SDK): all HTTP to the Pushee API, the device secret, the offline queue and the retry rules of the Pushee device API. Plain C#, no UnityEngine, unit-tested with xUnit.
- **iOS plugin** (`Plugins/iOS`, Objective-C): APNs token through Unity's `AppDelegateListener`, notification permission, the `UNUserNotificationCenter` delegate (chained, so another plugin's delegate keeps working), device facts, Keychain.
- **Android plugin** (`Plugins/Android`, Java): `FirebaseMessagingService`, the notification for pushes that arrive in the foreground (title, body, action buttons), taps, Keystore-encrypted storage.

Requirements: Unity 2021.3 LTS or newer, iOS 12+, Android 7.0+ (API 24, set **Minimum API Level** accordingly), a Pushee project, and for Android a Firebase project. **Firebase Messaging is a dependency that the package declares but does not bundle** (see step 3).

Not supported: Live Activities (the `...LiveActivity...` calls fail with `PusheeErrorCode.UnsupportedPlatform`; use the Swift SDK in a native iOS app for them), rich images in pushes (the Android notification built in the foreground shows title, body, buttons, the large icon and the group; iOS needs a Notification Service Extension, which this package does not ship), `received` events for pushes that arrive while the app is in the background.

## Quickstart: first push in 10 minutes

### 1. Pushee dashboard (2 minutes)

1. Create a project. Copy its **public app key** (`pk_...`). It ships in the game; it is not a secret.
2. Add an **iOS app** with your bundle id and an **APNs auth key** (`.p8`, Key ID, Team ID).
3. Add an **Android app** with your package name and the **FCM service account JSON** (Firebase console, Project settings, Service accounts, Generate new private key).
4. Create a **REST key** (`sk_...`) for your server. Never put it in the game.

### 2. Install (1 minute)

From [OpenUPM](https://openupm.com/packages/com.pushee.sdk/):

```bash
openupm add com.pushee.sdk
```

or Window, Package Manager, **+**, *Add package from git URL*:

```
https://github.com/pusheedotio/pushee-unity.git#v1.1.0
```

or add it to `Packages/manifest.json`:

```json
{
  "dependencies": {
    "com.pushee.sdk": "https://github.com/pusheedotio/pushee-unity.git#v1.1.0"
  }
}
```

### 3. Android: Firebase (3 minutes)

Pushee needs `com.google.firebase:firebase-messaging` and an initialised `FirebaseApp`, but no Firebase C# code.

1. Install the [External Dependency Manager for Unity](https://github.com/googlesamples/unity-jar-resolver) (EDM4U) if you do not have it (every Firebase Unity package brings it). The package's `Editor/PusheeDependencies.xml` declares `firebase-messaging`; run *Assets, External Dependency Manager, Android Resolver, Resolve* (with *Patch mainTemplate.gradle* enabled in its settings).
2. Firebase console, your project, add an Android app with the **same package name**, download **`google-services.json`** and put it anywhere under `Assets/`.
3. Install **Firebase App (Core)** from the [Firebase Unity SDK](https://firebase.google.com/docs/unity/setup) (`FirebaseApp.unitypackage` or the `com.google.firebase.app` tarball). It turns `google-services.json` into the Android resources `FirebaseApp` reads at start. Without them the SDK logs "Firebase is not configured" and cannot get a token.
4. **Do not install Firebase Messaging** (`FirebaseMessaging.unitypackage`). Only one `FirebaseMessagingService` receives pushes; with both, either Pushee or Firebase Messaging misses them. Other Firebase products (Analytics, Crashlytics, ...) are fine.
5. Keep the device secret out of backups (it must not be restored onto another phone). Use a custom main manifest (*Project Settings, Player, Android, Publishing Settings, Custom Main Manifest*) and add to `<application>`:
   ```xml
   android:dataExtractionRules="@xml/pushee_data_extraction_rules"
   android:fullBackupContent="@xml/pushee_backup_rules"
   ```
   with `Assets/Plugins/Android/res.androidlib/res/xml/pushee_data_extraction_rules.xml`:
   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <data-extraction-rules>
       <cloud-backup>
           <exclude domain="sharedpref" path="pushee_secure.xml" />
       </cloud-backup>
       <device-transfer>
           <exclude domain="sharedpref" path="pushee_secure.xml" />
       </device-transfer>
   </data-extraction-rules>
   ```
   and `pushee_backup_rules.xml`:
   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <full-backup-content>
       <exclude domain="sharedpref" path="pushee_secure.xml" />
   </full-backup-content>
   ```
   (plus an `AndroidManifest.xml` with `package="com.yourcompany.res"` and a `project.properties` with `android.library=true` in that `res.androidlib` folder). If you already have backup rules, add the `exclude` lines to yours. Even without this, a restored copy cannot be decrypted on another phone because the Keystore key is not backed up; the SDK then wipes it and registers as a new device.
6. Optional: notifications FCM shows in the background use the channel `pushee_default` ("Notifications"), which the SDK creates. For a custom small icon declare `com.google.firebase.messaging.default_notification_icon` as `<meta-data>` in your main manifest; the SDK uses it in the foreground too.

### 4. iOS: APNs (1 minute)

Nothing to code. The package's build postprocessor adds the **Push Notifications** capability (`aps-environment`: `development` for Development Builds, `production` otherwise), the `remote-notification` background mode (silent pushes) and links `UserNotifications` and `Security`. Sign with a provisioning profile that has push enabled. The SDK reads `aps-environment` from the embedded profile and reports `sandbox` or `production` to Pushee by itself (App Store builds have no profile: `production`). If you manage entitlements yourself, add the scripting define `PUSHEE_NO_IOS_POSTPROCESS`.

### 5. C# (2 minutes)

Initialize once, early, on the main thread, so a tap that launched the app is reported:

```csharp
using Pushee;
using Pushee.Unity;
using UnityEngine;

public class Bootstrap : MonoBehaviour
{
    private async void Awake()
    {
        await PusheeUnity.Initialize(new PusheeOptions { AppKey = "pk_your_app_key" });

        PusheeUnity.AddNotificationOpenedListener(e =>
        {
            // Main thread. e.ActionId is the tapped button, null for the notification itself.
            if (e.Notification.Data.TryGetValue("deep_link", out var link)) OpenLink(link);
        });
    }

    public async void OnNotificationsButton() => await PusheeUnity.RequestPermission();

    private void OpenLink(string link) { /* your navigation */ }
}
```

The SDK registers the device on every launch, also without permission (with `notifications_enabled: false`), so tags and identity work before the user decides. Ask for permission at a moment that makes sense to the player.

### 6. Send the first push (1 minute)

Build to a device (the Editor has no push token and never registers; the SDK logs a warning there). Copy the subscriber id from the device log (`PusheeUnity.SubscriberId`) or open the project's Subscribers page, then send from your server:

```bash
curl -X POST https://pushee.io/api/v1/notifications \
  -H 'Authorization: Bearer sk_your_rest_key' \
  -H 'Content-Type: application/json' \
  -H 'Accept: application/json' \
  -d '{"title":"Hello from Pushee","body":"It works.","subscriber_ids":["<PusheeUnity.SubscriberId>"]}'
```

`"all": true` instead of `subscriber_ids` sends to every device of the project.

## API

`PusheeUnity` wraps the core client; `PusheeUnity.Client` is the full core API (the same as the [.NET MAUI SDK](https://pushee.io/docs/quickstart-maui)).

| Call | What it does |
| --- | --- |
| `PusheeUnity.Initialize(options)` | Starts the SDK. Options: `AppKey` (required), `AppIdentifier`, `IdentityHashProvider`, `RequestPermissionOnInit`, `LogLevel` (default `Warn`), `ConsentRequired`, `OpenLaunchUrl` (default `true`) |
| `RequestPermission()` | iOS alert/sound/badge, Android 13+ `POST_NOTIFICATIONS`. `true` when notifications can be shown |
| `Login(externalId, identityHash)` | Sets your user id on the device; pass the hash your server computed when the project uses identity verification |
| `Logout(removeTags)` | Clears the user id and removes the given tags. The device stays registered |
| `SetTags(tags)`, `RemoveTags(keys)` | Merges tags (`null` removes one). Values: string, number, bool |
| `TrackEvent(name, properties, value)` | Custom event (`purchase`, `level_up`), validated locally, batched, retried, attributed to a push opened in the last 24 hours |
| `AddNotificationReceivedListener`, `AddNotificationOpenedListener` | Callbacks on the main thread; dispose the returned `IDisposable` to stop |
| `SubscriberId` | The subscriber id once registered. Safe to send to YOUR backend |
| `SetConsentGiven(bool)` | Privacy consent, see below |

Errors are `PusheeException` with a `Code` (`InvalidTags`, `InvalidEvent`, `Unauthenticated`, `SubscriberLimitReached`, ...). Nothing the SDK logs contains the device secret, the push token, the app key or an identity hash.

### Privacy consent

With `ConsentRequired = true` the SDK sends nothing (no registration, no events) and stores nothing it would send until `SetConsentGiven(true)`, now or on an earlier launch. `Login`, `Logout` and tag calls made before are kept in memory and replayed; events are dropped. `SetConsentGiven(false)` stops all further requests; it deletes nothing on the server. Erase a user's data from your server with `DELETE /api/v1/users/{external_id}`.

### Identity verification

Your server computes `identity_hash = hex(HMAC-SHA256(identity secret, external_id))` for the signed-in user and hands it to the game; pass it to `Login`, or set `IdentityHashProvider` so the SDK can ask your backend for a fresh hash when registration says the device is no longer verified (after a secret rotation). Never put the identity secret in the game. See [Identity verification](https://pushee.io/docs/sdk-node#identity-hash).

## How it behaves

- **Registration:** on every launch and every token change (`POST /api/v1/sdk/devices`), with timezone, language, country, app and OS version and the device model. The device secret (32 random bytes, base64url) and the device id are written to the Keychain (`kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`, service `pushee`) / the Keystore-encrypted `pushee_secure` preferences **before** the first registration, and never regenerated for a known token.
- **Offline queue:** identity, tags and events wait until the device is registered and the network answers; network errors, 5xx and 429 are retried with exponential backoff and jitter (1 s, 2 s, 4 s, ... capped at 5 minutes, `Retry-After` honoured). A 402 `subscriber_limit_reached` pauses registration for an hour and is logged once for you, never shown to players.
- **Events:** a tap reports `clicked` (with the button id); a push that arrives in the foreground reports `received`. Background arrivals cannot be reported (iOS without a Notification Service Extension, Android FCM shows the notification itself).
- **Launch URL:** a tap on the notification itself (not an action button) opens its launch URL with `Application.OpenURL`: http(s) in the browser or the app's universal / app link handler, any other scheme as a deep link. Unsafe URLs (`javascript:`, `data:`, `file:`, malformed) are never opened. The URL is also on `Notification.LaunchUrl` (on Android it stays in `Data["pushee_url"]` too); set `OpenLaunchUrl = false` to handle it yourself.
- **Silent pushes:** nothing is shown; the received listener gets the notification with `Silent == true` and its data (iOS: through `didReceiveRemoteNotification`, Android: the messaging service).
- **Android display:** the notification built in the foreground uses `pushee_large_icon` (a drawable name or an https URL, 5 second timeout) and `pushee_group`; once a group has more than one notification a summary with `pushee_group_summary` as its text is posted.
- **401:** identity, tags and events re-register once and retry. On Android a 401 on registration (the token is known with another secret) deletes the FCM token and registers with a new one. On iOS that state cannot be fixed by the SDK (iOS cannot force a new APNs token); deleting the subscriber in the dashboard frees the token.
- **Threads:** call the SDK from the main thread. Callbacks arrive on the main thread. On Android, native calls run on the main thread (which Unity attached to the Java VM).

## Development

- `.meta` files are committed: packages installed from git are immutable and Unity ignores assets without them. After adding a file run `node Tools~/generate-meta.mjs` (GUIDs are derived from the path, so they never change).
- `Runtime/Core` is a copy of `Pushee.Core` from the [.NET SDK](https://github.com/pusheedotio/pushee-dotnet), the single source of the C# core; the maintainers change it there and copy it here (`Tools~/sync-core.sh`).
- Tests (no Unity needed): `dotnet test "Tests~/Pushee.Unity.Tests"` compiles `Runtime/Core` and `Runtime/Bridge` with C# 8 (what Unity 2021.3 accepts) and runs the bridge parsing tests. The UnityEngine glue (`Runtime/Unity`), the Objective-C plugin and the Java plugin need a Unity build to run.
