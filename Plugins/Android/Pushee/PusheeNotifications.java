package io.pushee.unity;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.drawable.Icon;
import android.os.Build;
import android.os.Bundle;
import android.service.notification.StatusBarNotification;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.util.Map;

/**
 * Builds the notification for a push that arrives while the app is in the foreground (FCM shows
 * nothing then, contract "Android (FCM HTTP v1)"), and turns a tap intent back into an event.
 * The image (pushee_image) is not downloaded; title, body, action buttons, the large icon
 * (pushee_large_icon) and the group (pushee_group, with a summary once it has more than one) are shown.
 */
final class PusheeNotifications {
    static final String CHANNEL_ID = "pushee_default";
    private static final String DEFAULT_ICON_META = "com.google.firebase.messaging.default_notification_icon";
    /** A remote large icon that takes longer is left out (this runs on FCM's worker thread). */
    private static final int LARGE_ICON_TIMEOUT_MS = 5000;

    private PusheeNotifications() {
    }

    /** Creates the default channel that the manifest declares for FCM (Android 8+). */
    static void ensureChannel(Context context) {
        if (Build.VERSION.SDK_INT < 26) return;
        NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
        if (manager == null || manager.getNotificationChannel(CHANNEL_ID) != null) return;
        manager.createNotificationChannel(new NotificationChannel(CHANNEL_ID, "Notifications", NotificationManager.IMPORTANCE_DEFAULT));
    }

    static void show(Context context, Map<String, String> data, String title, String body) {
        NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
        if (manager == null) return;
        ensureChannel(context);

        String notificationId = data.get("pushee_id");
        int id = notificationId != null ? notificationId.hashCode() : (int) System.currentTimeMillis();
        int icon = smallIcon(context);

        Notification.Builder builder = Build.VERSION.SDK_INT >= 26
                ? new Notification.Builder(context, CHANNEL_ID)
                : new Notification.Builder(context);
        builder.setSmallIcon(icon)
                .setAutoCancel(true)
                .setContentIntent(tapIntent(context, data, title, body, null, id));
        if (title != null) builder.setContentTitle(title);
        if (body != null) builder.setContentText(body);
        Bitmap largeIcon = largeIcon(context, data.get("pushee_large_icon"));
        if (largeIcon != null) builder.setLargeIcon(largeIcon);
        String group = emptyToNull(data.get("pushee_group"));
        if (group != null) builder.setGroup(group);

        JSONArray actions = parseActions(data.get("pushee_actions"));
        for (int i = 0; i < actions.length() && i < 3; i++) {
            JSONObject action = actions.optJSONObject(i);
            if (action == null) continue;
            String actionId = action.optString("id", "");
            String actionTitle = action.optString("title", "");
            if (actionId.isEmpty() || actionTitle.isEmpty()) continue;
            PendingIntent intent = tapIntent(context, data, title, body, actionId, id + i + 1);
            if (Build.VERSION.SDK_INT >= 23) {
                builder.addAction(new Notification.Action.Builder(Icon.createWithResource(context, icon), actionTitle, intent).build());
            } else {
                builder.addAction(icon, actionTitle, intent);
            }
        }
        manager.notify(id, builder.build());
        if (group != null) postGroupSummary(context, manager, group, emptyToNull(data.get("pushee_group_summary")), title, icon, id);
    }

    /**
     * pushee_large_icon: a drawable resource name, or an https URL downloaded with a short timeout.
     * Any failure means no large icon.
     */
    static Bitmap largeIcon(Context context, String value) {
        if (value == null || value.isEmpty()) return null;
        try {
            if (value.regionMatches(true, 0, "https://", 0, 8)) {
                HttpURLConnection connection = (HttpURLConnection) new URL(value).openConnection();
                connection.setConnectTimeout(LARGE_ICON_TIMEOUT_MS);
                connection.setReadTimeout(LARGE_ICON_TIMEOUT_MS);
                try {
                    if (connection.getResponseCode() != 200) return null;
                    InputStream in = connection.getInputStream();
                    try {
                        return BitmapFactory.decodeStream(in);
                    } finally {
                        in.close();
                    }
                } finally {
                    connection.disconnect();
                }
            }
            int resource = context.getResources().getIdentifier(value, "drawable", context.getPackageName());
            return resource == 0 ? null : BitmapFactory.decodeResource(context.getResources(), resource);
        } catch (Exception e) {
            return null;
        }
    }

    /** The summary's notification id: stable per group, the same value as the C# core's GroupSummaryId. */
    static int groupSummaryId(String group) {
        return ("pushee_group:" + group).hashCode();
    }

    /**
     * Once the group has more than one notification, posts its summary with pushee_group_summary as
     * the summary text. Needs getActiveNotifications (API 23+).
     */
    private static void postGroupSummary(Context context, NotificationManager manager, String group, String summary, String title, int icon, int postedId) {
        if (Build.VERSION.SDK_INT < 23) return;
        int inGroup = 1; // the one just posted, which may not be listed yet
        try {
            for (StatusBarNotification active : manager.getActiveNotifications()) {
                Notification n = active.getNotification();
                if (n == null || active.getId() == postedId) continue;
                if (group.equals(n.getGroup()) && (n.flags & Notification.FLAG_GROUP_SUMMARY) == 0) inGroup++;
            }
        } catch (RuntimeException e) {
            return;
        }
        if (inGroup <= 1) return;

        Notification.Builder builder = Build.VERSION.SDK_INT >= 26
                ? new Notification.Builder(context, CHANNEL_ID)
                : new Notification.Builder(context);
        Notification.InboxStyle style = new Notification.InboxStyle();
        if (summary != null) style.setSummaryText(summary);
        builder.setSmallIcon(icon)
                .setStyle(style)
                .setGroup(group)
                .setGroupSummary(true)
                .setAutoCancel(true);
        if (title != null) builder.setContentTitle(title);
        String text = summary != null ? summary : title;
        if (text != null) builder.setContentText(text);
        manager.notify(groupSummaryId(group), builder.build());
    }

    private static String emptyToNull(String value) {
        return value == null || value.isEmpty() ? null : value;
    }

    /** Opens the app's launcher activity with the push data, the title, the body and the action id. */
    private static PendingIntent tapIntent(Context context, Map<String, String> data, String title, String body, String actionId, int requestCode) {
        Intent intent = context.getPackageManager().getLaunchIntentForPackage(context.getPackageName());
        // No launcher activity: stay explicit (our own package), never an implicit intent another app could receive.
        if (intent == null) intent = new Intent().setPackage(context.getPackageName());
        intent.setFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        intent.putExtra(PusheeUnityBridge.EXTRA_TAP, true);
        intent.putExtra(PusheeUnityBridge.EXTRA_PAYLOAD, new JSONObject(data).toString());
        if (title != null) intent.putExtra(PusheeUnityBridge.EXTRA_TITLE, title);
        if (body != null) intent.putExtra(PusheeUnityBridge.EXTRA_BODY, body);
        if (actionId != null) intent.putExtra(PusheeUnityBridge.EXTRA_ACTION, actionId);
        int flags = PendingIntent.FLAG_UPDATE_CURRENT | (Build.VERSION.SDK_INT >= 23 ? PendingIntent.FLAG_IMMUTABLE : 0);
        return PendingIntent.getActivity(context, requestCode, intent, flags);
    }

    /**
     * A tap event from an activity intent, or null. Two shapes: our own PendingIntent (pushee_tap),
     * or the intent FCM builds for a notification it showed in the background, whose extras are the
     * data map (recognised by pushee_id). Intents already reported carry pushee_consumed.
     */
    static JSONObject tapFromIntent(Intent intent) {
        Bundle extras = intent.getExtras();
        if (extras == null || extras.getBoolean(PusheeUnityBridge.EXTRA_CONSUMED, false)) return null;
        JSONObject event = new JSONObject();
        try {
            if (extras.getBoolean(PusheeUnityBridge.EXTRA_TAP, false)) {
                String payload = extras.getString(PusheeUnityBridge.EXTRA_PAYLOAD);
                event.put("payload", payload != null ? new JSONObject(payload) : new JSONObject());
                putIfPresent(event, "title", extras.getString(PusheeUnityBridge.EXTRA_TITLE));
                putIfPresent(event, "body", extras.getString(PusheeUnityBridge.EXTRA_BODY));
                putIfPresent(event, "actionId", extras.getString(PusheeUnityBridge.EXTRA_ACTION));
                return event;
            }
            if (extras.getString("pushee_id") == null) return null;
            JSONObject payload = new JSONObject();
            for (String key : extras.keySet()) {
                Object value = extras.get(key);
                // The core drops google.* / gcm.* / from / collapse_key; only strings are data keys.
                if (value instanceof String) payload.put(key, value);
            }
            event.put("payload", payload);
            return event;
        } catch (JSONException e) {
            return null;
        }
    }

    private static void putIfPresent(JSONObject object, String key, String value) throws JSONException {
        if (value != null && !value.isEmpty()) object.put(key, value);
    }

    private static JSONArray parseActions(String json) {
        if (json == null || json.isEmpty()) return new JSONArray();
        try {
            return new JSONArray(json);
        } catch (JSONException e) {
            return new JSONArray();
        }
    }

    /** The FCM default notification icon from the manifest, else the app icon. */
    private static int smallIcon(Context context) {
        try {
            ApplicationInfo info = context.getPackageManager().getApplicationInfo(context.getPackageName(), PackageManager.GET_META_DATA);
            if (info.metaData != null) {
                int icon = info.metaData.getInt(DEFAULT_ICON_META, 0);
                if (icon != 0) return icon;
            }
            return info.icon != 0 ? info.icon : android.R.drawable.ic_dialog_info;
        } catch (PackageManager.NameNotFoundException e) {
            return android.R.drawable.ic_dialog_info;
        }
    }
}
