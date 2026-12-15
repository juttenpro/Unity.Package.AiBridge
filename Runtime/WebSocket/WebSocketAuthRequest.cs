using System;
using System.Collections.Generic;

namespace Tsc.AIBridge.WebSocket
{
    /// <summary>
    /// The URL and headers of one authenticated WebSocket upgrade.
    ///
    /// The JWT goes in an "Authorization: Bearer" header, never in the URL: a token in the URL lands in the
    /// Cloud Run request logs. WebGL is the exception, see <see cref="ForCurrentPlatform"/>.
    /// </summary>
    public sealed class WebSocketAuthRequest
    {
        private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

        public string Url { get; }
        public IReadOnlyDictionary<string, string> Headers { get; }

        private WebSocketAuthRequest(string url, IReadOnlyDictionary<string, string> headers)
        {
            Url = url;
            Headers = headers;
        }

        /// <summary>
        /// Builds the request for the platform this player runs on.
        /// </summary>
        public static WebSocketAuthRequest ForCurrentPlatform(string wsUrl, string jwt)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // Browsers cannot set headers on a WebSocket upgrade (NativeWebSocket's WebGL build drops them
            // silently), so a WebGL player keeps the token in the URL; the backend still accepts ?token=.
            // A future web build can send the token in Sec-WebSocket-Protocol instead; that needs backend support.
            const bool tokenInQuery = true;
#else
            const bool tokenInQuery = false;
#endif
            return Create(wsUrl, jwt, tokenInQuery);
        }

        internal static WebSocketAuthRequest Create(string wsUrl, string jwt, bool tokenInQuery)
        {
            if (string.IsNullOrEmpty(wsUrl))
                throw new ArgumentException("A WebSocket URL is required.", nameof(wsUrl));
            if (string.IsNullOrEmpty(jwt))
                throw new ArgumentException("A JWT is required.", nameof(jwt));

            if (tokenInQuery)
                return new WebSocketAuthRequest($"{wsUrl}?token={Uri.EscapeDataString(jwt)}", NoHeaders);

            return new WebSocketAuthRequest(wsUrl, new Dictionary<string, string> { ["Authorization"] = $"Bearer {jwt}" });
        }
    }
}
