package io.pushee.unity;

import android.Manifest;
import android.app.Activity;
import android.app.Application;
import android.app.NotificationManager;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;

import com.google.firebase.messaging.FirebaseMessaging;
import com.unity3d.player.UnityPlayer;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.TimeZone;

/**
 * Pushee Unity SDK, Android side. Static methods called from C# (Runtime/Unity/UnityPlatform.cs)
 * with AndroidJavaClass on the Unity main thread; events go to the GameObject "PusheeBridgeReceiver"
 * through UnityPlayer.UnitySendMessage. All HTTP, the queue and the retry rules live in the C# core.
 *
 * Never log the token, the device secret or a payload here (contract, Storage rule 6).
 */
public final class PusheeUnityBridge {
    static final String RECEIVER = "PusheeBridgeReceiver";
    static final String EXTRA_TAP = "pushee_tap";
    static final String EXTRA_PAYLOAD = "pushee_payload";
    static final String EXTRA_TITLE = "pushee_title";
    static final String EXTRA_BODY = "pushee_body";
    static final String EXTRA_ACTION = "pushee_action";
    static final String EXTRA_CONSUMED = "pushee_consumed";

    private static final int MAX_PENDING = 20;
    private static final int PERMISSION_REQUEST_CODE = 0x5055;
    private static final String STATE_PREFS = "pushee_state";
    private static final String KEY_PERMISSION_ASKED = "permission_asked";

    private static final Object LOCK = new Object();
    private static final List<JSONObject> pending = new ArrayList<>();
    private static boolean listening = false;
    private static Context appContext;

    private PusheeUnityBridge() {
    }

    // ---------------------------------------------------------------------------------------------
    // Called from C#
    // ---------------------------------------------------------------------------------------------

    /** appIdentifier, timezone, language, country, appVersion, osVersion, deviceModel. */
    public static String getDeviceInfoJson() {
        Context context = context();
        PusheeNotifications.ensureChannel(context);
        JSONObject info = new JSONObject();
        try {
            info.put("appIdentifier", context.getPackageName());
            String timezone = TimeZone.getDefault().getID();
            if (timezone != null && !timezone.isEmpty()) info.put("timezone", timezone);
            Locale locale = Locale.getDefault();
            String language = locale.toLanguageTag();
            if (language != null && !language.isEmpty() && !"und".equals(language)) info.put("language", language);
            String country = locale.getCountry();
            if (country != null && !country.isEmpty()) info.put("country", country);
            try {
                PackageInfo pkg = context.getPackageManager().getPackageInfo(context.getPackageName(), 0);
                if (pkg.versionName != null && !pkg.versionName.isEmpty()) info.put("appVersion", pkg.versionName);
            } catch (PackageManager.NameNotFoundException ignored) {
                // own package: cannot happen
            }
            info.put("osVersion", Build.VERSION.RELEASE);
            info.put("deviceModel", Build.MODEL);
        } catch (JSONException ignored) {
            // put() only throws for non-finite numbers
        }
        return info.toString();
    }

    /**
     * granted, denied or notDetermined (contract rule 13): Android 13+ needs POST_NOTIFICATIONS,
     * and areNotificationsEnabled() includes the user switching notifications off in system settings.
     */
    public static String getPermissionStatus() {
        Context context = context();
        if (Build.VERSION.SDK_INT >= 33
                && context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            boolean asked = context.getSharedPreferences(STATE_PREFS, Context.MODE_PRIVATE).getBoolean(KEY_PERMISSION_ASKED, false);
            return asked ? "denied" : "notDetermined";
        }
        if (Build.VERSION.SDK_INT >= 24) {
            NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
            if (manager != null && !manager.areNotificationsEnabled()) return "denied";
        }
        return "granted";
    }

    /**
     * Android 13+: shows the POST_NOTIFICATIONS dialog and answers OnBridgeResult with the status
     * once the activity is resumed again (Unity's activity does not forward onRequestPermissionsResult).
     * When no dialog appears (already decided), it answers after a short delay.
     */
    public static void requestPermission(final int requestId) {
        final Activity activity = UnityPlayer.currentActivity;
        if (Build.VERSION.SDK_INT < 33 || activity == null
                || activity.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) {
            sendResult(requestId, getPermissionStatus(), null);
            return;
        }
        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                SharedPreferences state = activity.getSharedPreferences(STATE_PREFS, Context.MODE_PRIVATE);
                state.edit().putBoolean(KEY_PERMISSION_ASKED, true).apply();
                PermissionWaiter waiter = new PermissionWaiter(activity, requestId);
                activity.getApplication().registerActivityLifecycleCallbacks(waiter);
                activity.requestPermissions(new String[] {Manifest.permission.POST_NOTIFICATIONS}, PERMISSION_REQUEST_CODE);
                waiter.startFallback();
            }
        });
    }

    /** Answers OnBridgeResult with the FCM registration token, or error firebase_not_configured / token_unavailable. */
    public static void getPushToken(final int requestId) {
        FirebaseMessaging messaging;
        try {
            messaging = FirebaseMessaging.getInstance();
        } catch (IllegalStateException e) {
            // FirebaseApp is not initialised: google-services resources are missing.
            sendResult(requestId, null, "firebase_not_configured");
            return;
        }
        messaging.getToken().addOnCompleteListener(task -> {
            if (task.isSuccessful() && task.getResult() != null && !task.getResult().isEmpty()) {
                sendResult(requestId, task.getResult(), null);
            } else {
                sendResult(requestId, null, "token_unavailable");
            }
        });
    }

    /** Deletes the FCM token (recovery from a 401 on registration, contract "Recovering from 401"). */
    public static void deletePushToken(final int requestId) {
        try {
            FirebaseMessaging.getInstance().deleteToken().addOnCompleteListener(task ->
                    sendResult(requestId, null, task.isSuccessful() ? null : "delete_failed"));
        } catch (IllegalStateException e) {
            sendResult(requestId, null, "firebase_not_configured");
        }
    }

    /**
     * The events buffered before Unity listened (including the tap that launched the app, read from
     * the activity's intent) as a JSON list; from now on events are sent live.
     */
    public static String takePendingEventsJson() {
        consumeLaunchIntent();
        JSONArray events = new JSONArray();
        synchronized (LOCK) {
            for (JSONObject event : pending) events.put(event);
            pending.clear();
            listening = true;
        }
        return events.toString();
    }

    /**
     * Reads a notification tap from the Unity activity's current intent (UnityPlayerActivity stores a
     * new intent with setIntent). Called at start and on every resume; an intent is reported once.
     */
    public static void consumeLaunchIntent() {
        Activity activity = UnityPlayer.currentActivity;
        if (activity == null) return;
        Intent intent = activity.getIntent();
        if (intent == null) return;
        JSONObject event = PusheeNotifications.tapFromIntent(intent);
        if (event == null) return;
        intent.putExtra(EXTRA_CONSUMED, true);
        dispatch("opened", event);
    }

    // ---------------------------------------------------------------------------------------------
    // From the messaging service
    // ---------------------------------------------------------------------------------------------

    static void remember(Context context) {
        if (context != null && appContext == null) appContext = context.getApplicationContext();
    }

    static void onNewToken(String token) {
        boolean live;
        synchronized (LOCK) {
            live = listening;
        }
        // Before Unity listens the token is fetched by getPushToken() at start anyway.
        if (live) UnityPlayer.UnitySendMessage(RECEIVER, "OnPushToken", token);
    }

    static void onReceived(Map<String, String> data, String title, String body) {
        JSONObject event = new JSONObject();
        try {
            event.put("payload", new JSONObject(data));
            if (title != null) event.put("title", title);
            if (body != null) event.put("body", body);
        } catch (JSONException ignored) {
            // strings only
        }
        dispatch("received", event);
    }

    // ---------------------------------------------------------------------------------------------

    private static void dispatch(String kind, JSONObject event) {
        boolean live;
        synchronized (LOCK) {
            live = listening;
            if (!live) {
                try {
                    JSONObject buffered = new JSONObject(event.toString());
                    buffered.put("kind", kind);
                    pending.add(buffered);
                } catch (JSONException ignored) {
                    return;
                }
                while (pending.size() > MAX_PENDING) pending.remove(0);
            }
        }
        if (live) {
            UnityPlayer.UnitySendMessage(RECEIVER, "received".equals(kind) ? "OnNotificationReceived" : "OnNotificationOpened", event.toString());
        }
    }

    static void sendResult(int requestId, String value, String error) {
        JSONObject result = new JSONObject();
        try {
            result.put("id", requestId);
            if (value != null) result.put("value", value);
            if (error != null) result.put("error", error);
        } catch (JSONException ignored) {
            // cannot happen
        }
        UnityPlayer.UnitySendMessage(RECEIVER, "OnBridgeResult", result.toString());
    }

    static Context context() {
        Activity activity = UnityPlayer.currentActivity;
        if (activity != null) return activity.getApplicationContext();
        if (appContext != null) return appContext;
        throw new IllegalStateException("No Android context yet.");
    }

    /** Waits for the activity to come back from the permission dialog, then reports the status. */
    private static final class PermissionWaiter implements Application.ActivityLifecycleCallbacks {
        private final Activity activity;
        private final int requestId;
        private final Handler handler = new Handler(Looper.getMainLooper());
        private boolean paused = false;
        private boolean done = false;

        PermissionWaiter(Activity activity, int requestId) {
            this.activity = activity;
            this.requestId = requestId;
        }

        void startFallback() {
            // No pause within a second: the system decided without a dialog.
            handler.postDelayed(new Runnable() {
                @Override
                public void run() {
                    if (!paused) finish();
                }
            }, 1000);
        }

        private void finish() {
            if (done) return;
            done = true;
            activity.getApplication().unregisterActivityLifecycleCallbacks(this);
            sendResult(requestId, getPermissionStatus(), null);
        }

        @Override
        public void onActivityPaused(Activity a) {
            if (a == activity) paused = true;
        }

        @Override
        public void onActivityResumed(Activity a) {
            if (a == activity && paused) finish();
        }

        @Override
        public void onActivityCreated(Activity a, Bundle savedInstanceState) {
        }

        @Override
        public void onActivityStarted(Activity a) {
        }

        @Override
        public void onActivityStopped(Activity a) {
        }

        @Override
        public void onActivitySaveInstanceState(Activity a, Bundle outState) {
        }

        @Override
        public void onActivityDestroyed(Activity a) {
            if (a == activity) finish();
        }
    }
}
