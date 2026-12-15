using System;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Tsc.AIBridge.Auth;
using Tsc.AIBridge.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// SECURITY REQUIREMENT: the WebSocket JWT must travel in the Authorization header of the upgrade request,
    /// never in the URL.
    ///
    /// WHY: a token in the URL (?token=...) lands in the Cloud Run request logs, where anyone with log access can
    /// read and replay it. The backend accepts "Authorization: Bearer &lt;jwt&gt;" on the upgrade since c98c7dc.
    ///
    /// HOW: a loopback TCP listener plays the backend. It records the raw HTTP upgrade request that
    /// WebSocketClient sends through NativeWebSocket, answers 401 and closes. The test asserts on those bytes:
    /// what the server (and so its logs) really receives.
    ///
    /// NOT COVERED: WebGL. Browsers cannot set headers on a WebSocket upgrade, so a WebGL player keeps ?token=
    /// (see WebSocketAuthRequestTests). The Editor runs the native path, like Android/Quest, iOS and desktop.
    /// </summary>
    [TestFixture]
    public class WebSocketAuthHeaderTests
    {
        private const string FakeJwt = "test-header.test-payload.test-signature";
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

        private GameObject _clientObject;
        private TcpListener _listener;

        private sealed class FixedTokenAuthService : IAuthenticationService
        {
            public Task<string> GetAuthTokenAsync(string userId, string role, string apiKey) => Task.FromResult(FakeJwt);
        }

        [SetUp]
        public void SetUp()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
        }

        [TearDown]
        public void TearDown()
        {
            _listener?.Stop();
            if (_clientObject != null)
                Object.DestroyImmediate(_clientObject);
        }

        [Test]
        public async Task Connect_SendsJwtInAuthorizationHeader_NotInUrl()
        {
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var upgradeRequest = CaptureOneUpgradeRequest(_listener);

            _clientObject = new GameObject("WebSocketAuthHeaderTests");
            var client = _clientObject.AddComponent<WebSocketClient>();
            client.SetApiBaseUrl($"http://127.0.0.1:{port}");
            typeof(WebSocketClient).GetField("_authService", PrivateInstance)!.SetValue(client, new FixedTokenAuthService());
            typeof(WebSocketClient).GetField("_apiKeyProvider", PrivateInstance)!.SetValue(client, new SimpleApiKeyProvider("test-api-key"));

            // The fake backend refuses the upgrade, so the attempt ends as a recoverable connection failure.
            LogAssert.Expect(LogType.Error, new Regex(@"\[UserError:.*\] \[Recoverable\]"));

            var ensure = (Task<bool>)typeof(WebSocketClient)
                .GetMethod("EnsureConnectionAsync", PrivateInstance)!
                .Invoke(client, new object[] { CancellationToken.None });
            var connected = await ensure;

            Assert.IsTrue(upgradeRequest.Wait(TimeSpan.FromSeconds(10)), "The client never sent a WebSocket upgrade request.");
            Assert.IsFalse(connected, "The fake backend answered 401, the client must not report a connection.");

            var request = upgradeRequest.Result;
            var requestLine = request.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
            StringAssert.DoesNotContain(FakeJwt, requestLine,
                "The JWT is in the upgrade URL: it would land in the Cloud Run request logs. Request line: " + requestLine);
            StringAssert.DoesNotContain("token=", requestLine,
                "The upgrade URL still carries a token parameter. Request line: " + requestLine);
            StringAssert.Contains("\r\nAuthorization: Bearer " + FakeJwt + "\r\n", request,
                "The upgrade request has no 'Authorization: Bearer <jwt>' header: the backend cannot authenticate it.");
        }

        /// <summary>Accepts one connection, returns its HTTP request head, answers 401 and closes.</summary>
        private static Task<string> CaptureOneUpgradeRequest(TcpListener listener)
        {
            return Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync();
                var stream = socket.GetStream();
                var head = new StringBuilder();
                var buffer = new byte[4096];
                while (!head.ToString().Contains("\r\n\r\n"))
                {
                    var read = await stream.ReadAsync(buffer, 0, buffer.Length);
                    if (read == 0)
                        break;
                    head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var refusal = Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(refusal, 0, refusal.Length);
                return head.ToString();
            });
        }
    }
}
