using System;
using System.Reflection;
using NUnit.Framework;
using Tsc.AIBridge.Auth;
using Tsc.AIBridge.Services;
using Tsc.AIBridge.WebSocket;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// SECURITY REQUIREMENT: the request that makes a prompt cache says who is asking.
    ///
    /// WHY: a cache costs money, and the backend cannot refuse strangers as long as our own apps come without a token.
    /// NOT COVERED: fetching the token (WebSocketAuthHeaderTests uses the same call) and a real backend.
    /// </summary>
    [TestFixture]
    public class ContextCacheRequestTests
    {
        [Test]
        public void TheRequestCarriesTheToken()
        {
            using var request = ContextCacheService.CreateRequest("https://example.test/api/cache/ensure",
                new ContextCacheService.EnsureCacheRequest { cacheKey = "key", systemPrompt = "prompt", model = "model" },
                "test-token");

            Assert.AreEqual("Bearer test-token", request.GetRequestHeader("Authorization"),
                "The cache request goes out anonymously: the backend can then not be closed to strangers.");
            Assert.AreEqual("application/json", request.GetRequestHeader("Content-Type"));
        }

        private sealed class KeyThatIsNotReady : IApiKeyProvider
        {
            public string GetOrchestratorApiKey() => throw new InvalidOperationException("not ready");
        }

        /// <summary>Right after the start of the app. An exception here breaks off the coroutine that waits for the token.</summary>
        [Test]
        public void AKeyThatIsNotReady_IsAFailedToken()
        {
            var clientObject = new GameObject(nameof(ContextCacheRequestTests));
            try
            {
                var client = clientObject.AddComponent<WebSocketClient>();
                typeof(WebSocketClient).GetField("_apiKeyProvider", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(client, new KeyThatIsNotReady());

                var token = client.GetAuthTokenAsync();

                Assert.IsTrue(token.IsFaulted, "The rule that asked for the cache never hears that it failed, and waits for ever.");
            }
            finally
            {
                Object.DestroyImmediate(clientObject);
            }
        }
    }
}
