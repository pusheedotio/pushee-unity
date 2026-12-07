#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Pushee.Unity.Bridge
{
    /// <summary>A native call answered with an error code (for example <c>firebase_not_configured</c>).</summary>
    public sealed class BridgeException : Exception
    {
        public BridgeException(string code)
            : base("The native Pushee plugin answered: " + code)
        {
            Code = code;
        }

        public string Code { get; }
    }

    /// <summary>
    /// Asynchronous native calls: each gets an id, the native side answers through
    /// <c>OnBridgeResult</c> with the same id, and the waiting task completes. Thread-safe.
    /// </summary>
    public sealed class BridgeRequests
    {
        private readonly object gate = new object();
        private readonly Dictionary<int, TaskCompletionSource<string?>> pending = new Dictionary<int, TaskCompletionSource<string?>>();
        private int next;

        public int PendingCount
        {
            get
            {
                lock (gate)
                {
                    return pending.Count;
                }
            }
        }

        /// <summary>Registers a new call; pass the id to the native function and await the task.</summary>
        public int Create(out Task<string?> task)
        {
            // Continuations run asynchronously so a completing native callback never runs SDK code inline.
            var source = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int id;
            lock (gate)
            {
                next = next == int.MaxValue ? 1 : next + 1;
                id = next;
                pending[id] = source;
            }

            task = source.Task;
            return id;
        }

        /// <summary>Completes the call with the result's value or error. False for an unknown id.</summary>
        public bool Complete(BridgeResult result)
        {
            TaskCompletionSource<string?>? source;
            lock (gate)
            {
                if (!pending.TryGetValue(result.Id, out source))
                {
                    return false;
                }

                pending.Remove(result.Id);
            }

            if (result.Error != null)
            {
                source.TrySetException(new BridgeException(result.Error));
            }
            else
            {
                source.TrySetResult(result.Value);
            }

            return true;
        }

        /// <summary>Gives up on one call (a timeout); a late answer is then ignored.</summary>
        public void Abandon(int id, string code)
        {
            Complete(new BridgeResult(id, null, code));
        }
    }
}
