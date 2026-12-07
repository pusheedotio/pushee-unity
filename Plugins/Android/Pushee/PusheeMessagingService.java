package io.pushee.unity;

import com.google.firebase.messaging.FirebaseMessagingService;
import com.google.firebase.messaging.RemoteMessage;

import java.util.Map;

/**
 * Receives FCM messages and token refreshes. Declared in PusheeAndroid.androidlib/AndroidManifest.xml.
 * Only one FirebaseMessagingService receives MESSAGING_EVENT: do not combine with the Firebase Unity
 * SDK's Messaging package (see the README).
 *
 * In the background FCM shows a notification message itself and this service is not called; the
 * tap reaches the app as intent extras (PusheeUnityBridge.consumeLaunchIntent). In the foreground
 * FCM shows nothing, so the SDK builds the notification and reports `received`. Data-only (silent)
 * pushes always arrive here, in the foreground and the background.
 */
public class PusheeMessagingService extends FirebaseMessagingService {
    @Override
    public void onCreate() {
        super.onCreate();
        PusheeUnityBridge.remember(this);
    }

    @Override
    public void onNewToken(String token) {
        PusheeUnityBridge.remember(this);
        PusheeUnityBridge.onNewToken(token);
    }

    @Override
    public void onMessageReceived(RemoteMessage message) {
        PusheeUnityBridge.remember(this);
        Map<String, String> data = message.getData();
        RemoteMessage.Notification notification = message.getNotification();
        String title = notification != null ? notification.getTitle() : null;
        String body = notification != null ? notification.getBody() : null;
        // A silent push is data-only (no notification block, pushee_silent "true"): nothing is shown,
        // but it still reaches the received listener (silent = true in the C# notification).
        boolean silent = "true".equals(data.get("pushee_silent"));
        if (!silent && (title != null || body != null)) {
            PusheeNotifications.show(this, data, title, body);
        }
        PusheeUnityBridge.onReceived(data, title, body);
    }
}
