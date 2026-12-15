using System;
using NUnit.Framework;
using Tsc.AIBridge.WebSocket;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// Pins both branches of WebSocketAuthRequest. The native branch is also proven on the wire by
    /// WebSocketAuthHeaderTests; the WebGL branch (token in the URL, browsers cannot set upgrade headers) can only
    /// run in a WebGL player, so this is its only test.
    /// </summary>
    [TestFixture]
    public class WebSocketAuthRequestTests
    {
        private const string WsUrl = "wss://backend.test/api/websocket";
        private const string Jwt = "a.b+c/d=";

        [Test]
        public void Native_PutsJwtInAuthorizationHeader_AndNotInUrl()
        {
            var request = WebSocketAuthRequest.Create(WsUrl, Jwt, tokenInQuery: false);

            Assert.AreEqual(WsUrl, request.Url, "A native player must not put anything in the URL: it lands in the Cloud Run logs.");
            Assert.AreEqual("Bearer " + Jwt, request.Headers["Authorization"]);
            Assert.AreEqual(1, request.Headers.Count);
        }

        [Test]
        public void WebGl_PutsEscapedJwtInUrl_AndSendsNoHeaders()
        {
            var request = WebSocketAuthRequest.Create(WsUrl, Jwt, tokenInQuery: true);

            Assert.AreEqual(WsUrl + "?token=" + Uri.EscapeDataString(Jwt), request.Url);
            Assert.AreEqual(0, request.Headers.Count, "A WebGL player drops headers; the token must be in the URL there.");
        }

        [Test]
        public void ForCurrentPlatform_InTheEditor_UsesTheHeader()
        {
            var request = WebSocketAuthRequest.ForCurrentPlatform(WsUrl, Jwt);

            Assert.AreEqual(WsUrl, request.Url);
            Assert.AreEqual("Bearer " + Jwt, request.Headers["Authorization"]);
        }

        [TestCase(null)]
        [TestCase("")]
        public void MissingJwt_Throws(string jwt)
        {
            Assert.Throws<ArgumentException>(() => WebSocketAuthRequest.Create(WsUrl, jwt, tokenInQuery: false),
                "A connection without a JWT must fail here, not as an unexplained 401 from the backend.");
        }
    }
}
