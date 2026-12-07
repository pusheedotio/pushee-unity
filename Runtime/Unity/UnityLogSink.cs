#nullable enable
using UnityEngine;

namespace Pushee.Unity
{
    /// <summary>
    /// SDK log lines in the Unity console and the device log, prefixed with <c>[Pushee]</c>. The core
    /// only passes messages it composed itself (status codes, error codes, field names), never the
    /// device secret, a push token, the app key or an identity hash.
    /// </summary>
    internal sealed class UnityLogSink : ILogSink
    {
        public void Write(PusheeLogLevel level, string message)
        {
            switch (level)
            {
                case PusheeLogLevel.Error:
                    Debug.LogError("[Pushee] " + message);
                    break;
                case PusheeLogLevel.Warn:
                    Debug.LogWarning("[Pushee] " + message);
                    break;
                case PusheeLogLevel.Silent:
                    break;
                default:
                    Debug.Log("[Pushee] " + message);
                    break;
            }
        }
    }
}
