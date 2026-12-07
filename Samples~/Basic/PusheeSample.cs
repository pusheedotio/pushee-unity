#nullable enable
using System;
using System.Collections.Generic;
using Pushee;
using Pushee.Unity;
using UnityEngine;

/// <summary>
/// Pushee sample: put it on a GameObject in your first scene, enter your public app key (pk_...) and
/// build to an iOS or Android device (the Editor has no push token and never registers).
/// </summary>
public sealed class PusheeSample : MonoBehaviour
{
    [Tooltip("The project's public app key (pk_...). Public by design: it ships in every build.")]
    [SerializeField] private string appKey = "pk_your_app_key";

    private IDisposable? openedSubscription;

    private async void Awake()
    {
        // Early, so a tap that launched the app is reported.
        var options = new PusheeOptions { AppKey = appKey, LogLevel = PusheeLogLevel.Debug };
        try
        {
            await PusheeUnity.Initialize(options);
        }
        catch (Exception e)
        {
            Debug.LogError("[PusheeSample] Initialize failed: " + e.Message);
            return;
        }

        openedSubscription = PusheeUnity.AddNotificationOpenedListener(e =>
        {
            Debug.Log("[PusheeSample] Opened notification " + e.Notification.NotificationId + (e.ActionId != null ? " via button " + e.ActionId : string.Empty));
            if (e.Notification.Data.TryGetValue("deep_link", out var link))
            {
                Debug.Log("[PusheeSample] Deep link: " + link);
            }
        });
    }

    /// <summary>Wire this to a UI button: ask for permission at a moment that makes sense to the user.</summary>
    public async void RequestPermission()
    {
        var granted = await PusheeUnity.RequestPermission();
        Debug.Log("[PusheeSample] Notifications enabled: " + granted);
    }

    /// <summary>After your own login. The identity hash comes from YOUR backend, never from the app.</summary>
    public async void SignIn(string userId, string? identityHashFromYourBackend)
    {
        try
        {
            var result = await PusheeUnity.Login(userId, identityHashFromYourBackend);
            Debug.Log("[PusheeSample] Identified, verified: " + result.IdentityVerified);
            await PusheeUnity.SetTags(new Dictionary<string, object?> { { "plan", "pro" }, { "level", 7 } });
            await PusheeUnity.TrackEvent("signup.completed");
        }
        catch (PusheeException e)
        {
            Debug.LogWarning("[PusheeSample] " + e.Code + ": " + e.Message);
        }
    }

    public async void Purchase(string sku, double price)
    {
        await PusheeUnity.TrackEvent("purchase", new Dictionary<string, object?> { { "sku", sku } }, price);
    }

    public async void SignOut()
    {
        await PusheeUnity.Logout(new[] { "plan" });
    }

    private void OnDestroy()
    {
        openedSubscription?.Dispose();
    }
}
