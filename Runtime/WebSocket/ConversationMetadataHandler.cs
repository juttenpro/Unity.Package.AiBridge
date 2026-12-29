using System;
using System.Collections.Generic;
using UnityEngine;
using Newtonsoft.Json;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.Messages;

namespace Tsc.AIBridge.WebSocket
{
    /// <summary>
    /// Processes and routes incoming WebSocket messages from the conversation server.
    /// Handles deserialization of different message types and raises appropriate events.
    /// Key responsibilities:
    /// - Parse and validate incoming JSON messages
    /// - Deserialize messages to strongly-typed objects
    /// - Route messages to appropriate event handlers
    /// - Track latency metrics for transcription and AI responses
    /// - Handle both Unity and backend message format variations
    /// </summary>
    public class ConversationMetadataHandler
    {
        private readonly string _personaName;
        private readonly LatencyTracker _latencyTracker;
        private readonly bool _enableVerboseLogging;

        // Events for different message types
        /// <summary>(transcript, requestId) — the id names the turn this transcript belongs to.</summary>
        public event Action<string, string> OnTranscription;
        public event Action<Messages.LlmResponseData> OnAIResponse; // Typed LLM response with text, rawResponseText, and intents
        public event Action<string> OnError;
        // AudioStreamStart removed - audio starts automatically on first chunk
        public event Action<AudioStreamEndMessage> OnAudioStreamEnd;  // Now passes complete message with verification data
        public event Action OnConnectionEstablished;
        public event Action OnSessionStarted;  // Added for session confirmation
        public event Action<ConversationTurnResponse> OnMetadataReceived;
        public event Action<NoTranscriptMessage> OnNoTranscript;

        /// <summary>
        /// Fired when the backend reports that the LLM completed cleanly but
        /// produced no content (content-filter block, safety refusal, etc.).
        /// Receivers (typically <see cref="Core.NpcClientBase"/>) should insert a
        /// placeholder turn in ChatHistory to keep the conversation shape valid
        /// for the next turn — without this, two user messages in a row will
        /// hit Azure's filter again and the 2026-05-20 cascade repeats.
        /// Added in aibridge v1.18.0.
        /// </summary>
        public event Action<LlmEmptyResponseMessage> OnLlmEmptyResponse;

        /// <summary>The backend chose a listener reaction (DA3) for this NPC's turn.</summary>
        public event Action<ListenerReactionMessage> OnListenerReaction;

        public event Action<BufferHintMessage> OnBufferHint;
        public event Action<SentenceMetadataMessage> OnSentenceMetadata;
        /// <summary>
        /// (requestId, audioReceived) — the id names the turn that completed. Subscribers used to get
        /// only the bool and had to infer the turn from shared state, which is why the gate below exists.
        /// </summary>
        public event Action<string, bool> OnConversationComplete;

        /// <summary>
        /// Raised with every <see cref="OnConversationComplete"/>, same gate, carrying the backend's own
        /// account of the turn next to the client's. Use it for any decision about whether the turn
        /// produced a voice at all — the bool on <see cref="OnConversationComplete"/> only says whether
        /// playback had started yet. See <see cref="ConversationCompleteReport"/>.
        /// </summary>
        public event Action<ConversationCompleteReport> OnConversationCompleteReport;

        // Track last NPC response for interruption handling
        public string LastNpcResponse { get; private set; }
        
        // Interruption settings for current response
        public float? ResponsePersistenceTime { get; private set; }
        public bool? ResponseAllowInterruption { get; private set; }
        
        // Track last RequestId for automatic state cleanup
        public string LastRequestId { get; private set; }
        
        public ConversationMetadataHandler(string personaName, LatencyTracker latencyTracker, bool enableVerboseLogging = false)
        {
            _personaName = personaName;
            _latencyTracker = latencyTracker;
            _enableVerboseLogging = enableVerboseLogging;
        }
        
        /// <summary>
        /// Processes incoming text message from the server.
        /// Parses the message type and routes to appropriate handler.
        /// Supports both camelCase (backend) and PascalCase (Unity) field names.
        /// </summary>
        /// <param name="message">Raw JSON message string from WebSocket</param>
        public virtual void ProcessMessage(string message)
        {
            // Don't log here - StreamingApiClient handles logging to avoid duplication

            try
            {
                if (string.IsNullOrEmpty(message))
                {
                    Debug.LogWarning($"[{_personaName ?? "Unknown"}] Received null or empty message");
                    return;
                }

                // First parse as JObject to get the type field without deserializing
                // Try both "type" (backend format) and "Type" (Unity format) for compatibility
                var jsonObj = Newtonsoft.Json.Linq.JObject.Parse(message);
                var typeToken = jsonObj["type"] ?? jsonObj["Type"];

                if (typeToken != null)
                {
                    var messageType = typeToken.ToString();

                    if (!string.IsNullOrEmpty(messageType))
                    {
                        HandleTypedMessage(messageType, message);
                        return;
                    }
                }

                Debug.LogWarning($"[{_personaName ?? "Unknown"}] Message without Type field: {ConversationContentLogging.Content(message)}");
            }
            catch (Exception ex)
            {
                // Log full exception details for better debugging
                Debug.LogError($"[{_personaName ?? "Unknown"}] Error processing message: {ConversationContentLogging.Content(ex.Message)}\nStack trace: {ex.StackTrace}\nMessage: {ConversationContentLogging.Content(message)}");
            }
        }
        
        private void HandleTypedMessage(string messageType, string json)
        {
            // Don't log here - StreamingApiClient handles message logging
            

            switch (messageType)
            {
                case WebSocketMessageTypes.ConnectionEstablished:
                    var connMsg = JsonConvert.DeserializeObject<ConnectionEstablishedMessage>(json);
                    Debug.Log($"[{_personaName}] Connection established: {connMsg.ConnectionId}, Quality: {connMsg.NetworkQuality}");
                    OnConnectionEstablished?.Invoke();
                    break;
                    
                case WebSocketMessageTypes.SessionStarted:
                    // Parse the SessionStarted message to get RequestId
                    var sessionMsg = JsonConvert.DeserializeObject<SessionStartedMessage>(json);
                    if (_enableVerboseLogging)
                        Debug.Log($"[{_personaName}] Session started - confirmation received for RequestId: {sessionMsg?.RequestId}");
                    
                    // CRITICAL: Store RequestId immediately when session starts
                    // This ensures audio state resets BEFORE first audio chunk arrives
                    if (sessionMsg != null && !string.IsNullOrEmpty(sessionMsg.RequestId))
                    {
                        LastRequestId = sessionMsg.RequestId;
                        if (_enableVerboseLogging)
                            Debug.Log($"[{_personaName}] RequestId updated early from SessionStarted: {sessionMsg.RequestId}");
                    }
                    
                    OnSessionStarted?.Invoke();
                    break;
                    
                case WebSocketMessageTypes.Transcription:
                case "transcript": // Backend sends lowercase "transcript"
                    var transcMsg = JsonConvert.DeserializeObject<TranscriptionMessage>(json);

                    if (transcMsg != null && transcMsg.IsFinal)
                    {
                        // Log timing data if available
                        //if (transcMsg.Timing != null)
                        //{
                        //    Debug.Log($"[{_personaName}] STT Timing - Service: {transcMsg.Timing.ServiceCreationMs:F1}ms, " +
                        //             $"Config: {transcMsg.Timing.ConfigurationMs:F1}ms, " +
                        //             $"FirstResult: {transcMsg.Timing.FirstResultMs:F1}ms, " +
                        //             $"Total: {transcMsg.Timing.TotalProcessingMs:F1}ms, " +
                        //             $"Provider: {transcMsg.Timing.Provider}");
                        //}

                        // Only track latency if metrics are enabled
                        if (_latencyTracker != null)
                        {
                            _latencyTracker.MarkSttComplete(transcMsg.Text, transcMsg.Timing);
                        }
                        OnTranscription?.Invoke(transcMsg.Text, transcMsg.RequestId);
                        OnMetadataReceived?.Invoke(new ConversationTurnResponse { PlayerText = transcMsg.Text });
                    }
                    else
                    {
                        // Interim transcriptions - don't log to reduce spam
                        // Debug.Log($"[{_personaName}] Interim transcription: '{transcMsg.Text}'");
                    }
                    break;
                    
                case WebSocketMessageTypes.AiResponse:
                    var aiMsg = JsonConvert.DeserializeObject<AiResponseMessage>(json);
                    //Debug.Log($"[{_personaName}] Received AiResponse: \"{aiMsg.Text}\" (Timing: {(aiMsg.Timing != null ? $"{aiMsg.Timing.FirstResponseMs}ms" : "null")})");
                    
                    // CRITICAL: Log the COMPLETE response for debugging audio artifacts
                    if (_enableVerboseLogging)
                        Debug.Log($"[{_personaName}] COMPLETE AI RESPONSE (full text):\n{ConversationContentLogging.Content(aiMsg.Text)}");
                    //Debug.Log($"[{_personaName}] Response length: {aiMsg.Text?.Length ?? 0} characters, estimated sentences: {aiMsg.Text?.Split(new[] {'.', '!', '?'}, System.StringSplitOptions.RemoveEmptyEntries).Length ?? 0}")
                    
                    // Debug logging to investigate timing issue
                    if (aiMsg.Timing != null)
                    {
                        //Debug.Log($"[{_personaName}] LLM Timing Details - FirstResponseMs: {aiMsg.Timing.FirstResponseMs}, TotalResponseMs: {aiMsg.Timing.TotalResponseMs}, Model: {aiMsg.Timing.Model}, ChunkCount: {aiMsg.Timing.ChunkCount}");
                    }
                    else
                    {
                        Debug.LogWarning($"[{_personaName}] AiResponse received with NULL timing data!");
                    }
                    
                    // Store last NPC response for interruption handling
                    LastNpcResponse = aiMsg.Text;
                    
                    // Store RequestId for automatic state cleanup
                    if (!string.IsNullOrEmpty(aiMsg.RequestId))
                    {
                        LastRequestId = aiMsg.RequestId;
                    }
                    
                    if (RequestOrchestrator.HasInstance)
                        RequestOrchestrator.Instance.MarkAnswerReceived(aiMsg.RequestId);

                    // Extract interruption metadata from LLM response if present
                    ExtractInterruptionMetadata(aiMsg);
                    
                    // Only track latency if metrics are enabled
                    if (_latencyTracker != null)
                    {
                        _latencyTracker.MarkLlmComplete(aiMsg.Text, aiMsg.Timing);
                    }

                    // Create typed LlmResponseData object with all fields
                    var responseData = new Messages.LlmResponseData
                    {
                        Text = aiMsg.Text,
                        RawResponseText = aiMsg.RawResponseText,
                        Intents = aiMsg.Intents ?? Array.Empty<string>()
                    };

                    OnAIResponse?.Invoke(responseData);
                    OnMetadataReceived?.Invoke(new ConversationTurnResponse { NpcResponseText = aiMsg.Text });
                    break;
                    
                case WebSocketMessageTypes.AudioStreamStart:
                    // REMOVED: AudioStreamStart is no longer sent by backend
                    // Audio now starts automatically when first chunk (with OGG header) is received
                    Debug.LogWarning($"[{_personaName}] Received unexpected AudioStreamStart message - this message type has been deprecated");
                    break;
                    
                case WebSocketMessageTypes.AudioStreamEnd:
                    var audioEndMsg = JsonConvert.DeserializeObject<AudioStreamEndMessage>(json);
                    //Debug.Log($"[{_personaName}] Audio stream ended - Chunks sent: {audioEndMsg.TotalChunksSent}, " +
                    //          $"Bytes: {audioEndMsg.TotalBytesSent}, Sentences: {audioEndMsg.SentenceCount}, " +
                    //          $"Last: '{audioEndMsg.LastSentence}'");
                    
                    // Pass complete message for verification
                    OnAudioStreamEnd?.Invoke(audioEndMsg);
                    break;
                    
                case WebSocketMessageTypes.SpeakingStart:
                    //Debug.Log($"[{_personaName}] Server started TTS - expecting audio stream");
                    // Only track latency if metrics are enabled
                    if (_latencyTracker != null)
                    {
                        _latencyTracker.MarkTtsStart();
                    }
                    // Don't invoke OnAudioStreamStart here - AudioStreamStart message will handle it
                    // This prevents duplicate audio stream initialization
                    break;
                    
                case WebSocketMessageTypes.SpeakingEnd:
                   // Debug.Log($"[{_personaName}] Server finished TTS - audio stream complete");
                    // Don't invoke OnAudioStreamEnd here - AudioStreamEnd message will handle it
                    // This prevents premature stream termination
                    break;
                    
                case WebSocketMessageTypes.Error:
                    var errorMsg = JsonConvert.DeserializeObject<ErrorMessage>(json);
                    // Warning, not error: WebSocketClient's error branch already logged this error as
                    // "[BACKEND ERROR - …]", which the host reports as non-fatal. A second LogError here
                    // raised the host's "restart the app" popup — one guardrail-refused TTS sentence ended
                    // the session (2026-10-02, Agressietraining).
                    Debug.LogWarning(
                        $"[{_personaName}] Server error [{errorMsg.Code}]: {errorMsg.Message} - {errorMsg.Details}");
                    OnError?.Invoke($"[{errorMsg.Code}] {errorMsg.Message}");
                    break;
                    
                case WebSocketMessageTypes.ProcessingStart:
                case WebSocketMessageTypes.ProcessingEnd:
                case WebSocketMessageTypes.ListeningStarted:
                case WebSocketMessageTypes.ListeningStopped:
                case WebSocketMessageTypes.SpeechEnded:
                    Debug.Log($"[{_personaName}] {messageType}");
                    break;
                    
                case WebSocketMessageTypes.ConversationComplete:
                    // CRITICAL FIX: Extract RequestId from conversationComplete message to verify it matches current session
                    // Without this check, turn 1's conversationComplete can complete turn 2's session during overlapping turns!
                    var completeMsg = JsonConvert.DeserializeObject<ConversationCompleteMessage>(json);
                    var completeRequestId = completeMsg?.RequestId;

                    if (string.IsNullOrEmpty(completeRequestId))
                    {
                        // Cannot be matched to a turn. Warning, not error: an error ends the session in
                        // the host app. Without this the gate below compares null to null, which is TRUE
                        // whenever there is no current session either, so the completion was accepted on
                        // every NPC that happened to be listening.
                        Debug.LogWarning($"[{_personaName}] conversationComplete arrived without a requestId — " +
                                         "cannot tell which turn completed. Ignoring.");
                        break;
                    }

                    // Check if audio was received via RequestOrchestrator
                    // Use HasInstance to avoid FindFirstObjectByType when orchestrator is already destroyed
                    // (e.g., after leaving a lesson scene while WebSocket is still connected)
                    if (RequestOrchestrator.HasInstance)
                    {
                        var orchestrator = RequestOrchestrator.Instance;

                        // First, and for every turn: the chunk count decides whether sound still comes, and a
                        // turn the player turned away from is not live any more but still has to end.
                        orchestrator.NotifyBackendFinished(completeRequestId,
                            completeMsg.Metrics?.AudioChunksSent, completeMsg.WasInterrupted);

                        // Act on a completion for any turn that is still LIVE, and on nothing else.
                        //
                        // This used to compare against the microphone's session, because the cleanup hook
                        // cleared the session and _isRequestActive with no knowledge of which turn had
                        // completed: a late turn-N completion arriving while turn N+1 was recording wiped
                        // N+1's state, push-to-talk release then found "no active request", and the NPC
                        // stayed mute until an NPC switch (2026-06-12 audit, client critical C4). That
                        // comparison was the protection, and its cost was that a character-speaks-first
                        // turn's completion was dropped entirely, so that turn was never released.
                        //
                        // The protection now lives where it belongs: the completion names its own turn,
                        // the orchestrator only touches microphone state when that turn IS the
                        // microphone's, and a completion is only acted on while its turn is live. A
                        // completion for a turn nobody tracks any more is still ignored.
                        if (orchestrator.IsTurnLive(completeRequestId))
                        {
                            var audioReceived = orchestrator.GetStreamsReceived(completeRequestId) > 0;

                            // If no audio was received (e.g. NoTranscript case), we need to clean up the session
                            // With audio, AudioStreamEnd handles cleanup. Without audio, we do it here.
                            if (!audioReceived)
                            {
                                if(_enableVerboseLogging)
                                    Debug.Log($"[{_personaName}] No audio received for session {completeRequestId} - completing session now");
                                orchestrator.CompleteSession(completeRequestId);
                            }
                            else if(_enableVerboseLogging)
                            {
                                Debug.Log($"[{_personaName}] Audio was received ({orchestrator.GetStreamsReceived(completeRequestId)} streams) for session {completeRequestId} - AudioStreamEnd will handle cleanup");
                            }

                            // Notify listeners — only for the turn that is actually current.
                            OnConversationComplete?.Invoke(completeRequestId, audioReceived);
                            OnConversationCompleteReport?.Invoke(new ConversationCompleteReport(
                                completeRequestId, audioReceived, completeMsg.Metrics?.AudioChunksSent, completeMsg.WasInterrupted));
                        }
                        else if(_enableVerboseLogging)
                        {
                            Debug.Log($"[{_personaName}] conversationComplete for {completeRequestId}, which is no longer a live turn - ignoring (no cleanup, no event)");
                        }
                    }
                    else
                    {
                        // No orchestrator (left the lesson scene with the socket still open): keep the
                        // legacy unconditional notification so remaining listeners can settle.
                        OnConversationComplete?.Invoke(completeRequestId, false);
                        OnConversationCompleteReport?.Invoke(new ConversationCompleteReport(
                            completeRequestId, false, completeMsg.Metrics?.AudioChunksSent, completeMsg.WasInterrupted));
                    }
                    break;
                    
                case WebSocketMessageTypes.NoTranscript:
                    var noTranscriptMsg = JsonConvert.DeserializeObject<NoTranscriptMessage>(json);
                    Debug.LogWarning($"[{_personaName}] No transcript detected - Reason: {noTranscriptMsg.Reason}, " +
                                   $"Duration: {noTranscriptMsg.AudioDuration}ms, Provider: {noTranscriptMsg.SttProvider}");

                    // No need to mark anything on latency tracker - session completion is handled by StreamingApiClient

                    // Notify listeners so they can handle this (e.g., play "Pardon?" audio)
                    // Only fire OnNoTranscript — NOT OnTranscription, to avoid duplicate noSpeechDetected in RuleSystem.
                    // The OnSttFailed path in AIBridgeRulesHandler already handles sending the correct SystemInput.
                    OnNoTranscript?.Invoke(noTranscriptMsg);
                    break;

                case WebSocketMessageTypes.LlmEmptyResponse:
                    // Backend tells us the LLM call succeeded but produced no usable
                    // content (e.g. Azure content-filter block). We forward this so
                    // NpcClientBase can insert a placeholder turn in ChatHistory and
                    // prevent the "stacked user messages" feedback loop. Always
                    // logged at Warning so a single empty turn is immediately visible
                    // in the Unity console. Added v1.18.0.
                    var emptyResponseMsg = JsonConvert.DeserializeObject<LlmEmptyResponseMessage>(json);
                    if (emptyResponseMsg != null)
                    {
                        Debug.LogWarning($"[{_personaName}] LLM empty-response signal received — " +
                                         $"FinishReason: {emptyResponseMsg.FinishReason ?? "(unset)"}, " +
                                         $"Reason: {emptyResponseMsg.Reason}");
                        OnLlmEmptyResponse?.Invoke(emptyResponseMsg);
                    }
                    else
                    {
                        Debug.LogError($"[{_personaName}] Failed to deserialize LlmEmptyResponse message: {ConversationContentLogging.Content(json)}");
                    }
                    break;
                    
                case WebSocketMessageTypes.ListenerReaction:
                    var listenerReaction = JsonConvert.DeserializeObject<ListenerReactionMessage>(json);
                    if (listenerReaction != null)
                        OnListenerReaction?.Invoke(listenerReaction);
                    else
                        Debug.LogError($"[{_personaName}] Failed to deserialize ListenerReaction message: {ConversationContentLogging.Content(json)}");
                    break;

                case WebSocketMessageTypes.BufferHint:
                case "bufferHint": // Backend sends lowercase "bufferHint"
                    var bufferHintMsg = JsonConvert.DeserializeObject<BufferHintMessage>(json);
                    if (bufferHintMsg != null)
                    {
                        if(_enableVerboseLogging)
                            Debug.Log($"[{_personaName}] ✅ BufferHint received - TTS Latency: {bufferHintMsg.TtsLatencyMs}ms ({bufferHintMsg.LatencyLevel}), " +
                                     $"Buffer: {bufferHintMsg.RecommendedBufferSize}, Network: {bufferHintMsg.NetworkQuality}");

                        // Update TTS latency in tracker (required for metrics reporting)
                        if (_latencyTracker != null && bufferHintMsg.TtsLatencyMs > 0)
                        {
                            _latencyTracker.UpdateTtsLatency(bufferHintMsg.TtsLatencyMs, bufferHintMsg.LatencyLevel ?? "Unknown");
                            if(_enableVerboseLogging)
                                Debug.Log($"[{_personaName}] Updated LatencyTracker with TTS latency: {bufferHintMsg.TtsLatencyMs}ms");
                        }
                        else
                        {
                            Debug.LogWarning($"[{_personaName}] Cannot update TTS latency - LatencyTracker is null or TTS latency is 0");
                        }

                        // Notify adaptive audio buffering system
                        OnBufferHint?.Invoke(bufferHintMsg);
                    }
                    else
                    {
                        Debug.LogError($"[{_personaName}] Failed to deserialize BufferHint message: {ConversationContentLogging.Content(json)}");
                    }
                    break;
                
                case "sync":
                case "Sync":
                    // Sync message is used for keeping connection alive or synchronization
                    // No action needed, just acknowledge we received it
                    //Debug.Log($"[{_personaName}] Sync message received");
                    break;
                    
                case WebSocketMessageTypes.LatencyMetrics:
                case "latencyMetrics": // Backend sends lowercase "latencyMetrics"
                    var metricsMsg = JsonConvert.DeserializeObject<LatencyMetricsMessage>(json);
                    if (metricsMsg != null)
                    {
                        //Debug.Log($"[{_personaName}] Performance Metrics - STT wait: {metricsMsg.SttWaitMs:F0}ms, " +
                        //          $"LLM wait: {metricsMsg.LlmWaitMs:F0}ms, TTS wait: {metricsMsg.TtsWaitMs:F0}ms, " +
                        //          $"End-to-end: {metricsMsg.EndToEndMs:F0}ms");
                        
                        // Update LLM latency if we didn't have it yet
                        if (metricsMsg.LlmWaitMs.HasValue && metricsMsg.LlmWaitMs.Value > 0)
                        {
                            // Create a minimal LlmTiming object with the wait time
                            var llmTiming = new LlmTiming
                            {
                                LlmWaitMs = metricsMsg.LlmWaitMs.Value,
                                FirstResponseMs = 0, // Not available from latencyMetrics
                                TotalResponseMs = 0,
                                ChunkCount = 0
                            };
                            // Only track latency if metrics are enabled
                            if (_latencyTracker != null)
                            {
                                _latencyTracker.MarkLlmComplete("", llmTiming);
                            }
                        }
                        
                        // Update TTS latency in the tracker if available
                        if (metricsMsg.TtsWaitMs.HasValue && metricsMsg.TtsWaitMs.Value > 0)
                        {
                            // Only track latency if metrics are enabled
                            if (_latencyTracker != null)
                            {
                                _latencyTracker.UpdateTtsLatency(metricsMsg.TtsWaitMs.Value, "Metrics");
                            }
                        }
                        
                        // Log additional details if available
                        //if (metricsMsg.Details != null)
                        //{
                        //    Debug.Log($"[{_personaName}] Metrics details: {JsonConvert.SerializeObject(metricsMsg.Details)}");
                        //}
                    }
                    break;
                
                case WebSocketMessageTypes.SentenceMetadata:
                case "sentenceMetadata": // Backend sends lowercase "sentenceMetadata"
                    var sentenceMetadata = JsonConvert.DeserializeObject<SentenceMetadataMessage>(json);
                    if (sentenceMetadata != null)
                    {
                        //Debug.Log($"[{_personaName}] Animation Metadata - Sentence {sentenceMetadata.SentenceIndex}: " +
                        //         $"\"{sentenceMetadata.SentenceText}\" ({sentenceMetadata.Markers.Count} markers, {sentenceMetadata.EstimatedDurationMs}ms)");

                        // Fire event for animation handlers to process
                        OnSentenceMetadata?.Invoke(sentenceMetadata);
                    }
                    break;

                default:
                    Debug.LogWarning($"[{_personaName}] Unhandled message type: {messageType}");
                    break;
            }
        }
        
        /// <summary>
        /// Extracts interruption metadata from LLM response.
        /// Allows per-response override of interruption settings.
        /// Example LLM response metadata:
        /// {
        ///   "interruption": {
        ///     "allowInterruption": false,  // Disable interruption for this critical response
        ///     "persistenceTime": 0.5        // Or allow quick interruption for casual response
        ///   }
        /// }
        /// </summary>
        private void ExtractInterruptionMetadata(AiResponseMessage aiMsg)
        {
            // Reset per-response overrides
            ResponsePersistenceTime = null;
            ResponseAllowInterruption = null;
            
            if (aiMsg?.LlmResponse == null)
                return;
            
            try
            {
                // Check for interruption metadata in LLM response
                if (aiMsg.LlmResponse.TryGetValue("interruption", out var interruptionToken))
                {
                    var interruption = interruptionToken as Newtonsoft.Json.Linq.JObject;
                    if (interruption != null)
                    {
                        // Extract allowInterruption override
                        if (interruption.TryGetValue("allowInterruption", out var allowToken))
                        {
                            ResponseAllowInterruption = allowToken.ToObject<bool>();
                            Debug.Log($"[{_personaName}] Response override - allowInterruption: {ResponseAllowInterruption}");
                        }
                        
                        // Extract persistenceTime override (in seconds)
                        if (interruption.TryGetValue("persistenceTime", out var persistenceToken))
                        {
                            ResponsePersistenceTime = persistenceToken.ToObject<float>();
                            Debug.Log($"[{_personaName}] Response override - persistenceTime: {ResponsePersistenceTime}s");
                        }
                        
                        // Could also support nearEndThreshold override if needed
                        // if (interruption.TryGetValue("nearEndThreshold", out var nearEndToken))
                        // {
                        //     ResponseNearEndThreshold = nearEndToken.Value<float>();
                        // }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{_personaName}] Error extracting interruption metadata: {ex.Message}");
            }
        }
        
    }
}