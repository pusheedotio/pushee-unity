#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Pushee.Unity.Bridge
{
    /// <summary>
    /// In-memory store for the Unity Editor and standalone players, where there is no push token and
    /// nothing is registered. Deliberately not PlayerPrefs: the device secret must never land in
    /// unencrypted storage (contract, Storage). Everything is forgotten when play mode ends.
    /// </summary>
    public sealed class MemorySecureStore : ISecureStore
    {
        private readonly object gate = new object();
        private readonly Dictionary<string, string> items = new Dictionary<string, string>();

        public Task<string?> GetAsync(string key)
        {
            lock (gate)
            {
                return Task.FromResult<string?>(items.TryGetValue(key, out var value) ? value : null);
            }
        }

        public Task SetAsync(string key, string value)
        {
            lock (gate)
            {
                items[key] = value;
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key)
        {
            lock (gate)
            {
                items.Remove(key);
            }

            return Task.CompletedTask;
        }
    }
}
