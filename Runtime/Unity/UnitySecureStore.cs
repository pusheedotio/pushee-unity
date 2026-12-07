#nullable enable
using System;
using System.Threading.Tasks;
using Pushee.Unity.Bridge;
using UnityEngine;

namespace Pushee.Unity
{
    /// <summary>
    /// The device secret, device id and SDK state in platform secure storage (contract, Storage):
    /// iOS Keychain (service <c>pushee</c>, <c>kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly</c>),
    /// Android SharedPreferences <c>pushee_secure</c> encrypted with an AES-GCM key in the Android
    /// Keystore. A read error throws: the core must never mistake it for "no secret yet" and
    /// regenerate the secret of a known token (contract rule 3).
    /// </summary>
    internal static class UnitySecureStore
    {
        internal static ISecureStore Create(PusheeBridgeReceiver receiver)
        {
#if UNITY_IOS && !UNITY_EDITOR
            return new IosKeychainStore();
#elif UNITY_ANDROID && !UNITY_EDITOR
            return new AndroidKeystoreStore(receiver);
#else
            return new MemorySecureStore();
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        private sealed class IosKeychainStore : ISecureStore
        {
            public Task<string?> GetAsync(string key)
            {
                var value = IosNative.PusheeIos_SecureGet(key, out var status);
                if (status == 0)
                {
                    return Task.FromResult<string?>(value);
                }

                if (status == 1)
                {
                    return Task.FromResult<string?>(null);
                }

                return Task.FromException<string?>(new InvalidOperationException("The Keychain could not be read."));
            }

            public Task SetAsync(string key, string value)
            {
                return IosNative.PusheeIos_SecureSet(key, value) == 1
                    ? Task.CompletedTask
                    : Task.FromException(new InvalidOperationException("The Keychain could not be written."));
            }

            public Task DeleteAsync(string key)
            {
                return IosNative.PusheeIos_SecureDelete(key) == 1
                    ? Task.CompletedTask
                    : Task.FromException(new InvalidOperationException("The Keychain item could not be deleted."));
            }
        }
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
        private sealed class AndroidKeystoreStore : ISecureStore
        {
            private const string StoreClass = "io.pushee.unity.PusheeSecureStore";
            private readonly PusheeBridgeReceiver receiver;
            private AndroidJavaClass? store;

            internal AndroidKeystoreStore(PusheeBridgeReceiver receiver)
            {
                this.receiver = receiver;
            }

            // JNI calls run on the main thread, which Unity has attached to the Java VM.
            // A Java exception (AndroidJavaException) fails the task; its message is not logged.

            public Task<string?> GetAsync(string key)
            {
                return receiver.RunOnMainThread<string?>(() => Store().CallStatic<string>("get", key));
            }

            public Task SetAsync(string key, string value)
            {
                return receiver.RunOnMainThread(() =>
                {
                    Store().CallStatic("set", key, value);
                    return true;
                });
            }

            public Task DeleteAsync(string key)
            {
                return receiver.RunOnMainThread(() =>
                {
                    Store().CallStatic("delete", key);
                    return true;
                });
            }

            private AndroidJavaClass Store()
            {
                return store ?? (store = new AndroidJavaClass(StoreClass));
            }
        }
#endif
    }
}
