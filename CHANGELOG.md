# Changelog

## 1.2.0

- Tags: when the project declared a type for a tag key and a value does not fit it, the server leaves that tag out and applies the others. The SDK now logs the left-out keys (never the values) at warning level; setting tags still completes with the device's tag set and does not fail.

## 1.1.2

- Tests run on Microsoft.NET.Test.Sdk 18.13, xunit 2.9.3 and xunit.runner.visualstudio 4.0. No change to the package.

## 1.1.1

- Android: when the app has no launcher activity, the notification tap intent is limited to the app's own package instead of being an implicit intent.
- When fetching the push token fails at launch, the SDK asks for it again the next time the app comes to the foreground.

## 1.1.0

- Launch URL: a tap on the notification itself (not an action button) opens `pushee.url` / `pushee_url` with `Application.OpenURL`: http(s) in the browser or the app's universal / app link handler, other schemes as deep links. Unsafe URLs (`javascript:`, `data:`, `file:`, `vbscript:`, `content:`, malformed, http(s) with credentials) are refused and logged without the URL. The `clicked` event is reported as before.
- New option `PusheeOptions.OpenLaunchUrl` (default `true`) and new `PusheeNotification.LaunchUrl`. On Android `pushee_url` is no longer stripped from `Data`.
- Silent pushes: new `PusheeNotification.Silent`. Android data-only pushes and iOS background pushes (`didReceiveRemoteNotification`) reach the received listener; nothing is shown. The iOS build postprocessor adds the `remote-notification` background mode.
- Android foreground notifications: large icon (`pushee_large_icon`, drawable name or https URL), group (`pushee_group`) and a group summary (`pushee_group_summary`) once a group has more than one notification. New `PusheeNotification.LargeIcon`, `Group`, `GroupSummary`.
- Core synced with Pushee.Core 1.1.0 (`sdk_version` is `1.1.0`).

## 1.0.0

- First release: UPM package `com.pushee.sdk` for Unity 2021.3+ on iOS (APNs) and Android (FCM).
- Device registration on every launch and token change, device secret in the Keychain / Android Keystore, identity (login, logout, identity verification), tags, custom events (`TrackEvent`), `received` / `clicked` events, consent mode, offline queue with exponential backoff, 401 / 402 / 429 handling as the Pushee SDK contract describes.
- The SDK always talks to https://pushee.io.
- Live Activities are not supported (the calls fail with `UnsupportedPlatform`).
