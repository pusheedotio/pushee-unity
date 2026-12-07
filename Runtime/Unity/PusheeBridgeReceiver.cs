#nullable enable
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Pushee.Unity
{
    /// <summary>
    /// The GameObject the native plugins talk to with <c>UnitySendMessage("PusheeBridgeReceiver", method, json)</c>,
    /// and the SDK's main-thread dispatcher. Created by <see cref="PusheeUnity.Initialize"/>; survives scene loads.
    /// </summary>
    [AddComponentMenu("")]
    public sealed class PusheeBridgeReceiver : MonoBehaviour
    {
        /// <summary>The GameObject name the native plugins address. Do not rename.</summary>
        public const string GameObjectName = "PusheeBridgeReceiver";

        private readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();
        private int mainThreadId;

        internal event Action<string>? BridgeResult;
        internal event Action<string>? PushToken;
        internal event Action<string>? NotificationReceived;
        internal event Action<string>? NotificationOpened;
        internal event Action? Foregrounded;

        internal static PusheeBridgeReceiver Create()
        {
            var existing = GameObject.Find(GameObjectName);
            if (existing != null)
            {
                var component = existing.GetComponent<PusheeBridgeReceiver>();
                if (component != null)
                {
                    return component;
                }
            }

            // Not hidden: UnitySendMessage looks the object up by name.
            var go = new GameObject(GameObjectName);
            DontDestroyOnLoad(go);
            var receiver = go.AddComponent<PusheeBridgeReceiver>();
            receiver.mainThreadId = Thread.CurrentThread.ManagedThreadId;
            return receiver;
        }

        internal bool IsMainThread => Thread.CurrentThread.ManagedThreadId == mainThreadId;

        /// <summary>Runs <paramref name="action"/> on the main thread: inline when already there, else next frame.</summary>
        internal void Post(Action action)
        {
            if (IsMainThread)
            {
                SafeInvoke(action);
            }
            else
            {
                mainThreadQueue.Enqueue(action);
            }
        }

        /// <summary>Runs <paramref name="func"/> on the main thread (JNI calls need an attached thread).</summary>
        internal Task<T> RunOnMainThread<T>(Func<T> func)
        {
            if (IsMainThread)
            {
                try
                {
                    return Task.FromResult(func());
                }
                catch (Exception e)
                {
                    return Task.FromException<T>(e);
                }
            }

            var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            mainThreadQueue.Enqueue(() =>
            {
                try
                {
                    source.TrySetResult(func());
                }
                catch (Exception e)
                {
                    source.TrySetException(e);
                }
            });
            return source.Task;
        }

        private void Awake()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
        }

        private void Update()
        {
            // Bounded per frame so a burst never stalls a frame for long.
            var budget = 64;
            Action? action;
            while (budget-- > 0 && mainThreadQueue.TryDequeue(out action))
            {
                SafeInvoke(action);
            }
        }

        private void OnApplicationPause(bool paused)
        {
            if (!paused)
            {
                Raise(Foregrounded);
            }
        }

        private static void SafeInvoke(Action action)
        {
            try
            {
                action();
            }
            catch (Exception)
            {
                Debug.LogError("[Pushee] A callback threw an exception.");
            }
        }

        private static void Raise(Action? handler)
        {
            if (handler != null)
            {
                SafeInvoke(handler);
            }
        }

        private static void Raise(Action<string>? handler, string message)
        {
            if (handler != null)
            {
                SafeInvoke(() => handler(message));
            }
        }

        // Called by the native plugins through UnitySendMessage (always on the main thread).
        // The messages are never logged: they can contain the push token.

        public void OnBridgeResult(string message) => Raise(BridgeResult, message);

        public void OnPushToken(string token) => Raise(PushToken, token);

        public void OnNotificationReceived(string json) => Raise(NotificationReceived, json);

        public void OnNotificationOpened(string json) => Raise(NotificationOpened, json);
    }
}
