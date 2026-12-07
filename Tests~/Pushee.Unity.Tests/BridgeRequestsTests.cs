using System.Threading.Tasks;
using Pushee.Unity.Bridge;
using Xunit;

namespace Pushee.Unity.Tests
{
    public class BridgeRequestsTests
    {
        [Fact]
        public async Task CompletesTheCallWithTheSameId()
        {
            var requests = new BridgeRequests();
            var first = requests.Create(out var firstTask);
            var second = requests.Create(out var secondTask);

            Assert.NotEqual(first, second);
            Assert.True(requests.Complete(new BridgeResult(second, "token-b", null)));
            Assert.True(requests.Complete(new BridgeResult(first, "token-a", null)));

            Assert.Equal("token-a", await firstTask);
            Assert.Equal("token-b", await secondTask);
            Assert.Equal(0, requests.PendingCount);
        }

        [Fact]
        public async Task FailsTheCallWithTheNativeErrorCode()
        {
            var requests = new BridgeRequests();
            var id = requests.Create(out var task);

            requests.Complete(new BridgeResult(id, null, "firebase_not_configured"));

            var error = await Assert.ThrowsAsync<BridgeException>(() => task);
            Assert.Equal("firebase_not_configured", error.Code);
        }

        [Fact]
        public void IgnoresUnknownAndRepeatedAnswers()
        {
            var requests = new BridgeRequests();
            var id = requests.Create(out _);

            Assert.False(requests.Complete(new BridgeResult(id + 100, "x", null)));
            Assert.True(requests.Complete(new BridgeResult(id, "x", null)));
            Assert.False(requests.Complete(new BridgeResult(id, "late", null)));
        }

        [Fact]
        public async Task AbandonedCallsFailAndALateAnswerIsIgnored()
        {
            var requests = new BridgeRequests();
            var id = requests.Create(out var task);

            requests.Abandon(id, "timeout");

            var error = await Assert.ThrowsAsync<BridgeException>(() => task);
            Assert.Equal("timeout", error.Code);
            Assert.False(requests.Complete(new BridgeResult(id, "granted", null)));
        }
    }

    public class MemorySecureStoreTests
    {
        [Fact]
        public async Task StoresReadsAndDeletes()
        {
            var store = new MemorySecureStore();

            Assert.Null(await store.GetAsync("pushee_device_secret"));
            await store.SetAsync("pushee_device_secret", "s3cr3t");
            Assert.Equal("s3cr3t", await store.GetAsync("pushee_device_secret"));
            await store.DeleteAsync("pushee_device_secret");
            Assert.Null(await store.GetAsync("pushee_device_secret"));
        }
    }
}
