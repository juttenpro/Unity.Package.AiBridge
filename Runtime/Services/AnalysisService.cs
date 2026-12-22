using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Tsc.AIBridge.Messages;
using Tsc.AIBridge.Observability;
using Tsc.AIBridge.WebSocket;

namespace Tsc.AIBridge.Services
{
    /// <summary>
    /// Analysis service that uses WebSocket for simplicity.
    ///
    /// SIMPLICITY: Analysis over WebSocket is the simplest approach:
    /// - WebSocket connection already exists and is authenticated
    /// - No need for separate REST endpoints or JWT handling
    /// - Request/response pattern works perfectly over WebSocket
    /// - Backend handles it like any other WebSocket message
    ///
    /// This follows the principle: Use what's already there!
    ///
    /// NOTE: This service has NO external dependencies (RuleSystem, Training, etc.)
    /// and therefore belongs in the base AIBridge package for 3rd party use.
    ///
    /// ARCHITECTURE: Pure C# singleton using async/await - no MonoBehaviour overhead.
    /// Uses TaskCompletionSource for event-driven async patterns.
    /// Supports multiple concurrent analysis requests via ConcurrentDictionary.
    ///
    /// ERRORS: a failed request only fails its task; the caller reports it, with
    /// <see cref="UserErrorLogger.LogRecoverableError"/>. An error log here as well would report one
    /// failure twice, and without the [Recoverable] marker the host shows its restart popup.
    /// </summary>
    public class AnalysisService : INpcMessageHandler
    {
        private static AnalysisService _instance;

        /// <summary>
        /// Thread-safe dictionary to track multiple concurrent analysis requests.
        /// Key: RequestId, Value: TaskCompletionSource for that request.
        /// </summary>
        private readonly ConcurrentDictionary<string, TaskCompletionSource<AnalysisResponse>> _pendingRequests = new();

        // Dependency injection for testability - public for test assembly access
        public IWebSocketClientAdapter WebSocketAdapter { get; set; }

        /// <summary>How long a request waits for its answer. Settable so a test need not wait for it.</summary>
        internal TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Get singleton instance
        /// </summary>
        public static AnalysisService Instance
        {
            get
            {
                _instance ??= new AnalysisService();
                return _instance;
            }
        }

        private AnalysisService()
        {
            // Private constructor for singleton pattern
            // Default to production WebSocketClient adapter
            WebSocketAdapter = new WebSocketClientProductionAdapter();
        }

        /// <summary>
        /// Request analysis via WebSocket - simplest approach.
        /// Supports multiple concurrent requests.
        /// </summary>
        /// <param name="messages">Chat history messages (system message should be first message with role="system" if needed)</param>
        /// <param name="llmProvider">LLM provider to use (e.g., "openai", "vertexai")</param>
        /// <param name="llmModel">LLM model to use</param>
        /// <param name="temperature">Temperature for response generation</param>
        /// <param name="maxTokens">Maximum tokens for response</param>
        /// <param name="responseFormat">Response format - use "json_object" for clean JSON without markdown (OpenAI/Azure OpenAI only)</param>
        /// <param name="location">Google Cloud region for Vertex AI (e.g., "europe-west4") - optional, fallback to backend env var</param>
        /// <param name="thinkingBudget">
        /// Optional reasoning-token budget for Gemini 2.5+ thinking-capable models.
        /// Null = unset (backend provider default). 0 = disable thinking (flash/-lite only).
        /// -1 = dynamic. Positive = explicit token reservation. See
        /// <c>ConversationContext.thinkingBudget</c> for full semantics.
        /// </param>
        /// <param name="azureResourceName">Azure OpenAI resource of the LLM; null = the backend's default resource</param>
        /// <param name="llmFallback">LLM fallback the backend uses when the primary analysis call fails; null = none</param>
        /// <param name="decisionsScales">Decisions API only: score scale per integer variable name; null = none</param>
        /// <param name="frequencyPenalty">From the AI API Template; null = provider default</param>
        /// <param name="presencePenalty">From the AI API Template; null = provider default</param>
        /// <returns>Task that completes with AnalysisResponse when analysis is done</returns>
        /// <exception cref="InvalidOperationException">Thrown when WebSocket is not connected</exception>
        /// <exception cref="ArgumentException">Thrown when messages array is null or empty</exception>
        /// <exception cref="TimeoutException">Thrown when request times out after 30 seconds</exception>
        public async Task<AnalysisResponse> RequestAnalysisAsync(
            List<ChatMessage> messages,
            string llmProvider,
            string llmModel,
            float temperature,
            int maxTokens,
            string responseFormat,
            string location = null,
            int? thinkingBudget = null,
            string thinkingLevel = null,
            float? topP = null,
            string azureResourceName = null,
            LlmFallbackConfig llmFallback = null,
            Dictionary<string, DecisionsScale> decisionsScales = null,
            float? frequencyPenalty = null,
            float? presencePenalty = null)
        {
            // Check WebSocket connection
            if (!WebSocketAdapter.IsConnected)
            {
                throw new InvalidOperationException("WebSocket not connected - ensure connection is established first");
            }

            // Validate messages array has at least one message
            if (messages == null || messages.Count == 0)
            {
                throw new ArgumentException("At least one message is required for analysis");
            }

            // Create request with unique ID
            var requestId = Guid.NewGuid().ToString();

            var request = new AnalysisRequestMessage
            {
                RequestId = requestId,
                Context = new ConversationContext
                {
                    // Messages array contains everything, including system message if present
                    messages = messages,
                    llmProvider = llmProvider,
                    llmModel = llmModel,
                    azureResourceName = azureResourceName,
                    temperature = temperature,
                    maxTokens = maxTokens,
                    // Optional nucleus sampling (top-p) from the AI API Template; null -> backend 0.95 fallback.
                    topP = topP,
                    frequencyPenalty = frequencyPenalty,
                    presencePenalty = presencePenalty,
                    // Optional Gemini 2.5+ thinking-token budget. Carries the
                    // content-creator's choice from the AI API Template to the backend.
                    thinkingBudget = thinkingBudget,
                    // Gemini 3.x reasoning-depth selector (mutually exclusive with thinkingBudget).
                    thinkingLevel = thinkingLevel,
                    responseFormat = responseFormat,
                    location = location,
                    llmFallback = llmFallback,
                    decisionsScales = decisionsScales,
                    // Language and VoiceId are optional - backend provides defaults
                    language = null,
                    voiceId = null,
                    // TTS/STT fields not needed for analysis
                    systemPrompt = null,
                    ttsStreamingMode = null,
                    ttsModel = null,
                    sttProvider = null,
                    // Anonymous observability correlation IDs; null when host project
                    // hasn't registered a provider yet.
                    observability = AIBridgeObservability.TryGetContext()
                }
            };

            // Create TaskCompletionSource for this specific request
            var tcs = new TaskCompletionSource<AnalysisResponse>();

            // Add to pending requests dictionary
            if (!_pendingRequests.TryAdd(requestId, tcs))
            {
                // Should never happen with GUIDs, but handle gracefully
                throw new InvalidOperationException($"Duplicate RequestId generated: {requestId}");
            }

            // Register as handler for this RequestId
            WebSocketAdapter.RegisterNpc(requestId, this);

            try
            {
                // Send request via WebSocket
                await WebSocketAdapter.SendAnalysisRequestAsync(request);

                // Wait for the response, up to ResponseTimeout
                var timeoutTask = Task.Delay(ResponseTimeout);
                var completedTask = await Task.WhenAny(tcs.Task, timeoutTask);

                if (completedTask == timeoutTask)
                {
                    throw new TimeoutException(
                        $"Analysis request timed out after {ResponseTimeout.TotalSeconds:0} seconds (RequestId: {requestId})");
                }

                // Return the successful result
                return await tcs.Task;
            }
            finally
            {
                // Always cleanup: unregister handler and remove from pending
                WebSocketAdapter.UnregisterNpc(requestId);
                _pendingRequests.TryRemove(requestId, out _);
            }
        }

        /// <summary>
        /// NpcId is not used for routing in this service since we track multiple requests.
        /// The WebSocketClient routes by RequestId which we register per-request.
        /// </summary>
        public string NpcId => "AnalysisService";

        public void OnTextMessage(string json)
        {
            try
            {
                // Quick check if JSON contains "type" field (optimization before full parse)
                if (!json.Contains("\"type\"", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // An error for our own request: fail it now, with the backend's own words.
                //
                // Without this the request waited out its full 30-second timeout and then reported
                // "timed out" — the wrong reason, half a minute late, while the real one had already
                // been logged (session log 2026-09-08 10:36: refused at :10, reported at :40, and the
                // player waited 34.8 s). Passing the backend's message through verbatim is the point:
                // "requires at least one user message" tells a content creator exactly what to fix,
                // "timed out" tells nobody anything.
                if (TryFailPendingRequestFromError(json))
                    return;

                // Check the type before reading the rest: another message type may use the same field names
                // for something else, and that must not count as an unreadable answer.
                var type = (string)Newtonsoft.Json.Linq.JObject.Parse(json).GetValue("type", StringComparison.OrdinalIgnoreCase);
                if (!string.Equals(type, "analysisresponse", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var message = Newtonsoft.Json.JsonConvert.DeserializeObject<AnalysisResponseMessage>(json);

                // Find the TaskCompletionSource for this RequestId
                if (_pendingRequests.TryGetValue(message.RequestId, out var tcs))
                {
                    // Convert llmResponse object to JObject if needed
                    Newtonsoft.Json.Linq.JObject llmResponseJObject = null;
                    if (message.LlmResponse != null)
                    {
                        llmResponseJObject = message.LlmResponse as Newtonsoft.Json.Linq.JObject;
                        if (llmResponseJObject == null)
                        {
                            // If not already JObject, serialize and deserialize to convert
                            var jsonString = Newtonsoft.Json.JsonConvert.SerializeObject(message.LlmResponse);
                            llmResponseJObject = Newtonsoft.Json.Linq.JObject.Parse(jsonString);
                        }
                    }

                    var response = new AnalysisResponse
                    {
                        analysis = message.Analysis,
                        llmResponse = llmResponseJObject,
                        metadata = message.Metadata,
                        timing = message.Timing
                    };

                    // Complete the task with the result
                    tcs.TrySetResult(response);
                }
                else
                {
                    // This can happen if the request timed out and was cleaned up before the response arrived
                    Debug.LogWarning($"[AnalysisService] Received response for unknown RequestId: {message.RequestId} (request may have timed out)");
                }
            }
            catch (Exception ex)
            {
                FailUnreadableAnswer(json, ex);
            }
        }

        /// <summary>
        /// Ends the request an unreadable message belongs to, so its caller does not wait for the timeout.
        /// The failure text names only the exception type: a parser message can quote the conversation.
        /// </summary>
        private void FailUnreadableAnswer(string json, Exception ex)
        {
            var requestId = WebSocketClient.ExtractRequestId(json);
            if (string.IsNullOrEmpty(requestId) || !_pendingRequests.TryGetValue(requestId, out var tcs))
            {
                Debug.LogWarning($"[AnalysisService] Ignored an unreadable message that belongs to no pending analysis ({ex.GetType().Name})");
                return;
            }

            tcs.TrySetException(new InvalidOperationException(
                $"The analysis answer could not be read ({ex.GetType().Name}, RequestId: {requestId})", ex));
        }

        public void OnBinaryMessage(byte[] data)
        {
            // Analysis doesn't use binary messages
        }

        public void OnRequestComplete(string requestId)
        {
            // Request is complete - analysis response should have been received by now
        }

        /// <summary>
        /// Is this an error message for a request we are waiting on? If so, complete that request with
        /// the backend's reason and report true.
        ///
        /// Internal rather than private so a test can drive it with a real backend error payload.
        /// </summary>
        internal bool TryFailPendingRequestFromError(string json)
        {
            if (json == null ||
                (!json.Contains("\"type\":\"Error\"", StringComparison.OrdinalIgnoreCase) &&
                 !json.Contains("\"type\":\"ConfigurationError\"", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            string requestId = null;
            string reason = null;
            try
            {
                var error = Newtonsoft.Json.Linq.JObject.Parse(json);
                requestId = (string)error["requestId"];
                reason = (string)error["message"] ?? (string)error["error"];

                var details = (string)error["details"];
                if (!string.IsNullOrEmpty(details))
                    reason = $"{reason} ({details})";
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AnalysisService] Could not read a backend error message: {ex.Message}");
                return false;
            }

            if (string.IsNullOrEmpty(requestId) || !_pendingRequests.TryGetValue(requestId, out var tcs))
                return false;

            Debug.LogWarning($"[AnalysisService] The backend refused analysis {requestId}: " +
                             $"{reason ?? "no reason given"}. Failing it now instead of waiting for the " +
                             "30-second timeout.");

            tcs.TrySetException(new AnalysisRefusedException(reason ?? "The backend refused the analysis request."));
            return true;
        }

        /// <summary>
        /// Analysis response matching backend model
        /// </summary>
        [Serializable]
        public class AnalysisResponse
        {
            public string analysis;
            public Newtonsoft.Json.Linq.JObject llmResponse;
            public object metadata;
            public object timing;
        }
    }

    /// <summary>
    /// The backend refused an analysis request outright. Carries the backend's own words: the reason is
    /// usually about the prompt that was sent, which is a content question, and only the original text
    /// says which.
    /// </summary>
    public class AnalysisRefusedException : Exception
    {
        public AnalysisRefusedException(string message) : base(message) { }
    }

    /// <summary>
    /// Adapter interface for WebSocketClient to enable testing.
    /// Public for test assembly access.
    /// </summary>
    public interface IWebSocketClientAdapter
    {
        bool IsConnected { get; }
        void RegisterNpc(string requestId, INpcMessageHandler handler);
        void UnregisterNpc(string requestId);
        Task SendAnalysisRequestAsync(AnalysisRequestMessage message);
    }

    /// <summary>
    /// Production adapter that wraps WebSocketClient.Instance.
    /// Public for test assembly access to reset adapter in TearDown.
    /// </summary>
    public class WebSocketClientProductionAdapter : IWebSocketClientAdapter
    {
        public bool IsConnected => WebSocketClient.Instance != null && WebSocketClient.Instance.IsConnected;

        public void RegisterNpc(string requestId, INpcMessageHandler handler)
        {
            WebSocketClient.Instance?.RegisterNpc(requestId, handler);
        }

        public void UnregisterNpc(string requestId)
        {
            WebSocketClient.Instance?.UnregisterNpc(requestId);
        }

        public Task SendAnalysisRequestAsync(AnalysisRequestMessage message)
        {
            return WebSocketClient.Instance?.SendAnalysisRequestAsync(message) ?? Task.CompletedTask;
        }
    }
}
