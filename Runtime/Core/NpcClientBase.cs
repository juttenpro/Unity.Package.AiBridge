using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using Tsc.AIBridge.Messages;
using Tsc.AIBridge.Observability;
using Tsc.AIBridge.WebSocket;
using Tsc.AIBridge.Audio.Playback;

namespace Tsc.AIBridge.Core
{
    /// <summary>
    /// Base class for NPC clients with common functionality.
    /// Extended by SimpleNpcClient (core) and ExtendedNpcClient (with PersonaSO).
    /// Implements IConversationHistory with virtual methods for flexible overriding.
    /// </summary>
    public abstract class NpcClientBase : MonoBehaviour, IConversationHistory, INpcMessageHandler
    {
        #region Debug Settings

        [Header("Debug Settings")]
        [SerializeField]
        [Tooltip("Enable verbose logging for debugging")]
        protected bool enableVerboseLogging;

        #endregion

        #region Properties

        /// <summary>
        /// Whether this NPC is currently active
        /// </summary>
        public bool IsActive { get; set; }

        /// <summary>
        /// Whether this NPC is currently talking
        /// </summary>
        public bool IsTalking { get; set; }

        /// <summary>
        /// NPC display name
        /// </summary>
        public abstract string NpcName { get; }

        /// <summary>
        /// Last response text from this NPC
        /// </summary>
        public string LastResponseText { get; protected set; }

        /// <summary>
        /// Metadata handler for processing WebSocket messages (internal for router access)
        /// </summary>
        internal ConversationMetadataHandler _metadataHandler;

        /// <summary>
        /// Public access to metadata handler for testing and router access.
        /// This property provides controlled access to the internal handler.
        /// </summary>
        public ConversationMetadataHandler MetadataHandler => _metadataHandler;

        /// <summary>
        /// Latency tracker for performance monitoring
        /// </summary>
        protected LatencyTracker LatencyTracker;

        /// <summary>
        /// Audio message handler for processing binary audio data.
        /// Handles OGG detection, stream counting, and interruption logic.
        /// Used by base class OnBinaryMessage() - derived classes can override to use their own handler.
        /// </summary>
        protected Handlers.AudioMessageHandler _audioMessageHandler;

        /// <summary>
        /// Override this in derived classes to provide access to the downstream AudioStreamProcessor
        /// (the one used for TTS audio playback, not microphone encoding).
        /// This is needed for proper state management between conversation turns.
        /// Returns null by default for NPCs without audio playback.
        /// </summary>
        protected virtual Audio.Processing.AudioStreamProcessor DownstreamAudioProcessor => null;

        #endregion

        #region Public API

        /// <summary>
        /// Check if the NPC is currently speaking
        /// </summary>
        public bool IsSpeaking => IsTalking;

        /// <summary>
        /// The turn whose answer the player hears, or heard last. Null when this NPC has played no backend audio.
        /// </summary>
        public virtual string AudibleTurnId => _audioMessageHandler?.StreamRequestId;

        /// <summary>
        /// The turn the last started playback belongs to, or null when that was a scripted clip, which belongs to
        /// no turn. Fixed when the sound STARTS and still valid in the handlers of its end: by then the next
        /// turn may have been announced, and both <see cref="AudibleTurnId"/> and the newest id have moved on.
        /// </summary>
        public string PlaybackTurnId { get; private set; }

        /// <summary>This NPC's audio was shut down, so whatever still arrives for it is thrown away.</summary>
        public bool IsAudioShutDown =>
            AudioPlayer != null && AudioPlayer.PipelineState == Audio.Playback.AudioPipelineState.ShuttingDown;

        /// <summary>
        /// Check if the NPC is currently listening
        /// </summary>
        public bool IsListening { get; protected set; }

        /// <summary>
        /// Get the NPC's unique identifier
        /// </summary>
        public virtual string NpcId => gameObject.GetEntityId().ToString();

        /// <summary>
        /// The player cuts this NPC off. Called before the host hears of it, because the host then writes the next
        /// request, and before the sound stops. A client that keeps a conversation record overrides this.
        /// </summary>
        public virtual void RecordWhatWasHeard() { }

        /// <summary>
        /// Stop any ongoing audio playback
        /// </summary>
        public virtual void StopAudio()
        {
            // Override in derived classes to control audio playback
            IsTalking = false;
            OnAudioStopped?.Invoke();
        }

        /// <summary>
        /// Full audio pipeline stop: stops decoder, clears buffer, resets talking state.
        /// Unlike StopAudio() which only stops playback, this also stops the AudioStreamProcessor
        /// so new audio data from WebSocket doesn't restart playback.
        /// Does NOT unregister from router — the NPC remains addressable for future conversations.
        /// Use for temporary stops (e.g., closing coach orb). For permanent deactivation, use
        /// SetActive(false) which triggers OnDisable and also unregisters from router.
        /// Callable via BroadcastMessage from systems without AIBridge assembly reference.
        /// </summary>
        public void ShutdownAudioPipeline()
        {
            // Set ShuttingDown state on the audio player — blocks all new audio
            AudioPlayer?.RequestShutdown();

            // Stop the AudioStreamProcessor (decoder, encoder, WebSocket audio processing)
            var audioProcessor = DownstreamAudioProcessor;
            audioProcessor?.StopAllAudio();

            IsTalking = false;

            // NOTE: NpcAudioPlayer also has ShutdownAudioPipeline() which handles
            // queue coroutine, scripted audio, and AudioSource muting.
            // Both are called via BroadcastMessage.
        }

        /// <summary>
        /// Throws away the sound of an answer the player has not heard yet. A scripted clip plays on: it is no answer.
        /// </summary>
        public void DropUnheardAnswer()
        {
            _audioMessageHandler?.ClearBufferedAudio(); // waited behind a scripted clip

            if (AudioPlayer != null && (AudioPlayer.IsStreamActive || AudioPlayer.HasBufferedAudio))
                DownstreamAudioProcessor?.StopAllAudio();
        }

        /// <summary>
        /// Pause audio playback
        /// </summary>
        public virtual void PauseAudio()
        {
            // Override in derived classes to control audio playback
        }

        /// <summary>
        /// Resume audio playback
        /// </summary>
        public virtual void ResumeAudio()
        {
            // Override in derived classes to control audio playback
        }

        #endregion

        #region Unity Lifecycle


        protected virtual void Start()
        {
            ValidateConfiguration();
            InitializeMessageHandlers();
        }

        /// <summary>
        /// Cleanup when NPC is deactivated (SetActive(false)).
        /// Stops all audio processing and unregisters from message router to prevent
        /// orphaned audio buffers from accumulating while the AudioFilterRelay is disabled.
        ///
        /// Without this, audio data keeps arriving via WebSocket and buffering in
        /// StreamingAudioPlayer, but OnAudioFilterRead no longer fires to consume it.
        /// This causes unbounded buffer growth (60s+) which blocks PTT triggers
        /// for ALL NPCs via IsAnyNpcTalkingWithSignificantBuffer().
        /// </summary>
        protected virtual void OnDisable()
        {
            bool hadActiveAudio = IsTalking || (AudioPlayer != null && AudioPlayer.HasBufferedAudio);

            if (hadActiveAudio)
            {
                // Use RequestShutdown for full pipeline shutdown
                AudioPlayer?.RequestShutdown();
                DownstreamAudioProcessor?.StopAllAudio();
            }

            IsTalking = false;

            // Unregister from message router so incoming WebSocket messages are ignored
            if (NpcMessageRouter.HasInstance)
            {
                NpcMessageRouter.Instance.UnregisterNpc(this);
            }

            if (enableVerboseLogging)
                Debug.Log($"[{NpcName}] OnDisable - shutdown: {hadActiveAudio}, unregistered from router");
        }

        /// <summary>
        /// Re-register when NPC is reactivated (SetActive(true)).
        /// </summary>
        protected virtual void OnEnable()
        {
            // Only re-register if already initialized (Start has been called)
            if (_metadataHandler == null)
                return;

            // Reset pipeline so audio can play again after re-activation
            AudioPlayer?.ResetPipeline();

            if (NpcMessageRouter.HasInstance)
            {
                NpcMessageRouter.Instance.RegisterNpc(this);
            }

            if (enableVerboseLogging)
                Debug.Log($"[{NpcName}] OnEnable - re-registered with router");
        }

        /// <summary>
        /// Initialize message handlers for WebSocket communication
        /// </summary>
        protected virtual void InitializeMessageHandlers()
        {
            // Initialize latency tracker if metrics are enabled
            // This can be overridden in derived classes to check specific settings
            LatencyTracker = new LatencyTracker(NpcName);

            // Initialize metadata handler for processing WebSocket messages
            _metadataHandler = new ConversationMetadataHandler(NpcName, LatencyTracker, enableVerboseLogging: enableVerboseLogging);

            // Subscribe to transcription events to forward to RequestOrchestrator
            _metadataHandler.OnTranscription += HandleTranscription;

            // Subscribe to STT failure events to forward to RequestOrchestrator
            _metadataHandler.OnNoTranscript += HandleSttFailed;

            // Subscribe to LLM empty-response signal. Forwarded verbatim to the
            // public event so the Training-Platform NpcClient can decide what to
            // do (insert ChatHistory placeholder, optionally surface UI hint).
            // The package itself is intentionally policy-free here — adding the
            // placeholder belongs in the client where ChatHistory lives.
            _metadataHandler.OnLlmEmptyResponse += HandleLlmEmptyResponse;

            // Listener reactions (DA3): forwarded as-is; playing them (and refusing after release) is the client's job.
            _metadataHandler.OnListenerReaction += HandleListenerReaction;

            // Subscribe to SessionStarted event and forward to public OnSessionStarted event
            _metadataHandler.OnSessionStarted += () =>
            {
                // Reset AudioMessageHandler state for new session
                if (_audioMessageHandler != null && !string.IsNullOrEmpty(_metadataHandler?.LastRequestId))
                {
                    _audioMessageHandler.OnNewRequest(_metadataHandler.LastRequestId);
                    if (enableVerboseLogging)
                        Debug.Log($"[{NpcName}] SessionStarted - AudioMessageHandler reset for new request");
                }

                OnSessionStarted?.Invoke();
            };

            // Subscribe to AI response event and call OnAiResponseReceived method with typed response data
            _metadataHandler.OnAIResponse += (responseData) =>
            {
                OnAiResponseReceived(responseData);
            };

            // CRITICAL: Find and set AudioPlayer FIRST before initializing AudioMessageHandler
            // This ensures derived classes can initialize their AudioStreamProcessor in time
            AudioPlayer = GetComponentInChildren<StreamingAudioPlayer>();

            // Initialize AudioMessageHandler if DownstreamAudioProcessor is available
            var audioProcessor = DownstreamAudioProcessor;
            if (audioProcessor != null)
            {
                _audioMessageHandler = new Handlers.AudioMessageHandler(NpcName, audioProcessor, enableVerboseLogging: enableVerboseLogging);
                if (enableVerboseLogging)
                    Debug.Log($"[{NpcName}] AudioMessageHandler initialized for audio processing");
            }

            // Forward the orchestrator's AudioStreamEnd control message to the audio handler so
            // playback completes deterministically once the buffer drains. This replaces the
            // previous approach of guessing end-of-stream via a 0.15s buffer-drain timeout —
            // that timeout fired during normal multi-sentence streaming under network jitter
            // and corrupted the OGG parser state for the next chunk.
            // Wired here (not at construction time of _audioMessageHandler) so every NPC client
            // subclass automatically gets the bridge.
            _metadataHandler.OnAudioStreamEnd += audioStreamEndMessage =>
            {
                _audioMessageHandler?.OnAudioStreamEnd(audioStreamEndMessage);
            };

            // Subscribe to StreamingAudioPlayer events for IsTalking state management (interruption support)
            if (AudioPlayer != null)
            {
                AudioPlayer.OnPlaybackStarted.AddListener(() =>
                {
                    PlaybackTurnId = AudioPlayer.IsPlayingStream ? AudibleTurnId : null;
                    IsTalking = true;
                    OnAudioStarted?.Invoke();
                    if (enableVerboseLogging)
                        Debug.Log($"[{NpcName}] IsTalking = true (playback started)");
                });

                AudioPlayer.OnPlaybackComplete.AddListener(() =>
                {
                    IsTalking = false;
                    OnAudioStopped?.Invoke();

                    // Reset ALL audio state for next turn
                    ResetAudioStateForNextTurn(wasInterrupted: false);
                });

                AudioPlayer.OnPlaybackInterrupted.AddListener(() =>
                {
                    IsTalking = false;
                    OnAudioStopped?.Invoke();

                    // Reset ALL audio state for next turn
                    ResetAudioStateForNextTurn(wasInterrupted: true);
                });

                if (enableVerboseLogging)
                    Debug.Log($"[{NpcName}] Subscribed to StreamingAudioPlayer events for IsTalking management");
            }
            else
            {
                if (enableVerboseLogging)
                    Debug.LogWarning($"[{NpcName}] StreamingAudioPlayer not found - IsTalking will not be automatically managed (interruption may not work)");
            }

            // Register with the message router to receive WebSocket messages
            NpcMessageRouter.Instance.RegisterNpc(this);
        }

        /// <summary>
        /// Handle transcription received from WebSocket
        /// </summary>
        protected virtual void HandleTranscription(string transcript, string requestId)
        {
            if (enableVerboseLogging)
            {
                // DEBUG: Track how many times this is called
                Debug.Log($"[{NpcName}] HandleTranscription called with: {ConversationContentLogging.Content(transcript)}");
                Debug.Log($"[{NpcName}] Stack trace: {Environment.StackTrace}");
            }

            // Forward to RequestOrchestrator if it exists
            if (RequestOrchestrator.HasInstance)
            {
                RequestOrchestrator.Instance.RaiseTranscriptionReceived(transcript, requestId);
            }

            // Fire static event for test UI (LatencyLogUI)
            OnTranscriptionReceivedStatic?.Invoke(NpcName, transcript);

            if (enableVerboseLogging)
                Debug.Log($"[{NpcName}] Transcription: {ConversationContentLogging.Content(transcript)}");
        }

        /// <summary>
        /// Handle STT failure (timeout, error, etc.) from WebSocket
        /// </summary>
        protected virtual void HandleSttFailed(AIBridge.Messages.NoTranscriptMessage message)
        {
            if (enableVerboseLogging)
                Debug.Log($"[{NpcName}] HandleSttFailed - Reason: {message.Reason}, Duration: {message.AudioDuration}ms, Provider: {message.SttProvider}");

            // Forward to RequestOrchestrator if it exists
            if (RequestOrchestrator.HasInstance)
            {
                RequestOrchestrator.Instance.RaiseSttFailed(message);
            }
        }

        /// <summary>
        /// Handle the LLM empty-response signal from the backend. Default
        /// implementation forwards the message to <see cref="OnLlmEmptyResponse"/>
        /// for the consuming client to act on. Derived classes may override to
        /// add subclass-specific behaviour (e.g. analytics) but should call the
        /// base to preserve the public event.
        /// </summary>
        protected virtual void HandleLlmEmptyResponse(Messages.LlmEmptyResponseMessage message)
        {
            if (message == null)
            {
                Debug.LogWarning($"[{NpcName}] HandleLlmEmptyResponse received null message — ignored");
                return;
            }

            Debug.LogWarning(
                $"[{NpcName}] LLM empty response — finishReason={message.FinishReason ?? "(unset)"}, " +
                $"reason=\"{message.Reason}\". " +
                "Consumer should insert a ChatHistory placeholder to keep conversation shape valid.");

            OnLlmEmptyResponse?.Invoke(message);
        }

        private void HandleListenerReaction(Messages.ListenerReactionMessage message) => OnListenerReaction?.Invoke(message);

        protected abstract void ValidateConfiguration();

        protected virtual void OnDestroy()
        {
            // Cleanup message handlers
            if (_metadataHandler != null)
            {
                _metadataHandler.OnTranscription -= HandleTranscription;
                _metadataHandler.OnNoTranscript -= HandleSttFailed;
                _metadataHandler.OnLlmEmptyResponse -= HandleLlmEmptyResponse;
                _metadataHandler.OnListenerReaction -= HandleListenerReaction;
                // Note: OnSessionStarted and OnAIResponse use lambdas, automatically cleaned up when _metadataHandler is disposed
                // Note: AudioStreamEnd handler removed - stream end now detected via AudioPlayer events
            }

            // Unregister from message router (only if it exists, don't create new one during cleanup)
            if (NpcMessageRouter.HasInstance)
            {
                NpcMessageRouter.Instance.UnregisterNpc(this);
            }

            StopAudio();
        }

        #endregion

        #region Events

        /// <summary>
        /// Event fired when backend confirms session started.
        /// Used by RequestOrchestrator to know when STT stream is ready.
        /// </summary>
        public event Action OnSessionStarted;

        /// <summary>
        /// Event fired when response is received with typed LlmResponseData containing Text, RawResponseText, and Intents
        /// </summary>
        public event Action<Messages.LlmResponseData> OnResponseReceived;

        /// <summary>
        /// Event fired when audio starts playing
        /// </summary>
        public event Action OnAudioStarted;

        /// <summary>
        /// Event fired when audio stops playing
        /// </summary>
        public event Action OnAudioStopped;

        /// <summary>
        /// Fired when the backend reports that the LLM completed cleanly but
        /// produced no usable content for this turn (Azure OpenAI content-filter
        /// block, Vertex Safety / Recitation refusal, length-cap before any
        /// content was emitted, …).
        /// </summary>
        /// <remarks>
        /// Subscribers (typically a Training-Platform-side NpcClient) SHOULD
        /// insert a placeholder turn in their ChatHistory so the next turn's
        /// prompt has a valid <c>user→assistant→user</c> shape. Without the
        /// placeholder the next call to the LLM contains two user messages in a
        /// row, which (a) re-triggers Azure's content filter and (b) confuses
        /// chat-tuned models — the exact 2026-05-20 cascade where three
        /// successive MaxJonkers turns produced no audio.
        ///
        /// Distinct from <see cref="Action"/>-style error events: the LLM call
        /// itself succeeded; only its output was empty. Branch UI behaviour on
        /// <see cref="Messages.LlmEmptyResponseMessage.FinishReason"/> instead of
        /// the human-readable <c>Reason</c> field. Added v1.18.0.
        /// </remarks>
        public event Action<Messages.LlmEmptyResponseMessage> OnLlmEmptyResponse;

        /// <summary>
        /// The backend chose a listener reaction (DA3) while the player held the talk button and paused. One that arrives
        /// after the release must not be played: it would land on the NPC's answer.
        /// </summary>
        public event Action<Messages.ListenerReactionMessage> OnListenerReaction;

        /// <summary>
        /// Event fired when conversation starts
        /// </summary>
        public event Action OnConversationStarted;

        /// <summary>
        /// Event fired when conversation ends
        /// </summary>
        public event Action OnConversationEnded;

        /// <summary>
        /// Static event for transcription received - for test UI (LatencyLogUI)
        /// </summary>
        public static event Action<string, string> OnTranscriptionReceivedStatic; // (personaName, transcript)

        /// <summary>
        /// Static event for AI response received - for test UI (LatencyLogUI)
        /// </summary>
        public static event Action<string, string> OnAIResponseReceivedStatic; // (personaName, response)

        /// <summary>
        /// Unity event fired when NPC responds with text
        /// </summary>
        [Header("Events")]
        public UnityEvent<string> OnNpcResponse = new();

        public StreamingAudioPlayer AudioPlayer { get; private set; }

        #endregion

        #region Public Methods

        /// <summary>
        /// Start a conversation with text input (equivalent to audio streaming but without STT)
        /// </summary>
        /// <param name="userInput">The user's text input</param>
        /// <param name="context">Conversation context with all parameters</param>
        public virtual void StartTextConversation(string userInput, ConversationContext context)
        {
            if (enableVerboseLogging)
                Debug.Log($"[{GetType().Name}] Starting text conversation: {ConversationContentLogging.Content(userInput)}");

            // Create text input message with context
            var textMessage = CreateTextInputMessage(userInput, false, context);

            // Send to backend
            SendTextInputMessage(textMessage);
        }

        /// <summary>
        /// Send scripted text directly to TTS without LLM processing.
        /// Useful for pre-defined NPC responses, system messages, or scripted dialogue.
        /// </summary>
        /// <param name="text">The text to convert to speech</param>
        /// <param name="voice">Optional voice override (null = use default)</param>
        /// <param name="model">Optional TTS model override (null = use default)</param>
        public virtual async void SendDirectTTS(string text, string voice = null, string model = null)
        {
            if (enableVerboseLogging)
                Debug.Log($"[{GetType().Name}] Sending DirectTTS: {ConversationContentLogging.Content(text)} (voice: {voice ?? "default"})");

            // Create DirectTTS message
            var directTtsMessage = new DirectTTSMessage
            {
                RequestId = Guid.NewGuid().ToString(),
                Text = text,
                Voice = voice,
                Model = model,
                // Anonymous observability correlation IDs; null when host project
                // hasn't registered a provider yet.
                Observability = AIBridgeObservability.TryGetContext()
            };

            // Get the WebSocket client
            var webSocketClient = WebSocketClient.Instance;
            if (webSocketClient == null)
            {
                Debug.LogError($"[{GetType().Name}] WebSocketClient not found!");
                return;
            }

            // Register this NPC to receive responses for this request
            webSocketClient.RegisterNpc(directTtsMessage.RequestId, this);

            // Send DirectTTS message
            await webSocketClient.SendDirectTTSAsync(directTtsMessage);

            if (enableVerboseLogging)
                Debug.Log($"[{GetType().Name}] DirectTTS message sent with RequestId: {directTtsMessage.RequestId}");
        }

        /// <summary>
        /// Create a TextInputMessage with the given parameters
        /// </summary>
        protected virtual TextInputMessage CreateTextInputMessage(string text, bool isNpcInitiated, ConversationContext context)
        {
            // This client owns exactly one persona, so its name is the authoritative answer to
            // "who is speaking on this turn" — the context is assembled elsewhere and had no way
            // to know. Fills persona_id on the backend's telemetry, which was empty on every
            // turn and left coach turns indistinguishable from NPC turns.
            if (context != null)
            {
                context.personaId = NpcName;
            }

            return new TextInputMessage
            {
                RequestId = Guid.NewGuid().ToString(),
                Text = text,
                IsNpcInitiated = isNpcInitiated,
                Context = context
            };
        }

        /// <summary>
        /// Send a TextInputMessage to the backend
        /// </summary>
        protected virtual async void SendTextInputMessage(TextInputMessage message)
        {
            if (enableVerboseLogging)
                Debug.Log($"[{GetType().Name}] Sending text input message. NPC-initiated: {message.IsNpcInitiated}");

            // Get the WebSocket client
            var webSocketClient = WebSocketClient.Instance;
            if (webSocketClient == null)
            {
                Debug.LogError($"[{GetType().Name}] WebSocketClient not found in scene");
                return;
            }

            // Register this NPC for the request
            NpcMessageRouter.Instance.SetActiveRequest(message.RequestId, NpcName);

            // Send the text input message
            try
            {
                await webSocketClient.SendTextInputAsync(message);
                if (enableVerboseLogging)
                    Debug.Log($"[{GetType().Name}] Sent text input message. RequestId: {message.RequestId}, NPC-initiated: {message.IsNpcInitiated}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{GetType().Name}] Failed to send text input: {ex.Message}");
            }

            // Fire event
            OnConversationStarted?.Invoke();
        }


        /// <summary>
        /// Handle AI response received from the backend.
        /// Stores the response and triggers relevant events.
        /// </summary>
        /// <param name="responseData">Typed LLM response data with Text, RawResponseText, and Intents</param>
        public virtual void OnAiResponseReceived(Messages.LlmResponseData responseData)
        {
            if (responseData == null)
            {
                Debug.LogWarning($"[{GetType().Name}] Received null response data");
                return;
            }

            if (enableVerboseLogging)
                Debug.Log($"[{GetType().Name}] AI response: {ConversationContentLogging.Content(responseData.Text)}");

            // Store last response (cleaned text)
            LastResponseText = responseData.Text;

            // Fire static event for test UI (LatencyLogUI)
            OnAIResponseReceivedStatic?.Invoke(NpcName, responseData.Text);

            // Fire events with typed data
            OnResponseReceived?.Invoke(responseData);
            OnNpcResponse?.Invoke(responseData.Text);
        }

        /// <summary>
        /// Handle audio playback started
        /// </summary>
        public virtual void OnAudioPlaybackStarted()
        {
            IsTalking = true;
            OnAudioStarted?.Invoke();
        }

        /// <summary>
        /// Handle audio playback stopped
        /// </summary>
        public virtual void OnAudioPlaybackStopped()
        {
            IsTalking = false;
            OnAudioStopped?.Invoke();
        }

        /// <summary>
        /// End current conversation
        /// </summary>
        public virtual void EndConversation()
        {
            IsTalking = false;
            OnConversationEnded?.Invoke();
        }


        #endregion

        #region Protected Helpers

        /// <summary>
        /// Log debug message with NPC context
        /// </summary>
        protected void LogDebug(string message)
        {
            Debug.Log($"[{GetType().Name}:{NpcName}] {message}");
        }

        /// <summary>
        /// Log warning with NPC context
        /// </summary>
        protected void LogWarning(string message)
        {
            Debug.LogWarning($"[{GetType().Name}:{NpcName}] {message}");
        }

        /// <summary>
        /// Log error with NPC context
        /// </summary>
        protected void LogError(string message)
        {
            Debug.LogError($"[{GetType().Name}:{NpcName}] {message}");
        }

        /// <summary>
        /// Resets all audio processing state between conversation turns.
        /// Ensures EndAudioStream and AudioMessageHandler.Reset always complete,
        /// even if one of them throws (e.g., Opus decode error on iOS).
        /// Without this, state corruption causes the NPC to hang on subsequent turns.
        /// </summary>
        // Tracks an in-flight deferred-teardown coroutine so we can cancel/replace it when
        // a new defer cycle begins or the NPC is destroyed. Null when no defer is pending.
        private Coroutine _deferredTeardownCoroutine;

        private void ResetAudioStateForNextTurn(bool wasInterrupted)
        {
            // Don't reset state if pipeline is shutting down — prevents event cascade from
            // undoing the shutdown (StopPlayback → OnPlaybackInterrupted → ResetAudioState → EndAudioStream)
            if (AudioPlayer != null && AudioPlayer.PipelineState == Audio.Playback.AudioPipelineState.ShuttingDown)
            {
                if (enableVerboseLogging)
                    Debug.Log($"[{NpcName}] Skipping ResetAudioStateForNextTurn - pipeline is shut down");
                return;
            }

            // Defer teardown when the safety-net timeout fired but the server hasn't yet
            // signalled AudioStreamEnd. Late chunks from the still-streaming TTS provider
            // (Voxtral chunk-rate dip is the common cause) would otherwise see
            // _receivedStreamCount==0 after AudioMessageHandler.Reset(), get treated as a
            // fresh OGG stream, and re-trigger StartAudioStream → buffer wipe + decoder
            // reset → ~6 seconds of remaining audio lost. See production incident
            // 2026-05-18 11:48 and StreamEndDecision for the full rationale.
            //
            // CRITICAL (v1.17.4 fix for 2026-05-18 13:58 incident): defer alone is not
            // enough. The defer MUST eventually end, otherwise:
            //   1. _receivedStreamCount stays >0 → next turn's first OGG header is missed
            //      → no fresh StartAudioStream → next turn silent.
            //   2. Player has _forceStop=true from the StopPlayback that ran before the
            //      defer decision → late chunks are decoded but produce silence.
            // Therefore the defer-path:
            //   - re-arms the player via ResumePlaybackForLateChunks so late chunks can play
            //   - schedules a coroutine that polls for server signal OR hard timeout, then
            //     runs the deferred teardown.
            //
            // A locally played scripted reaction raises the same OnPlaybackComplete but never
            // opens a backend stream, so both inputs above look like "premature safety-net" and
            // the defer would burn its full hard timeout waiting for a signal that cannot come —
            // blocking any Queue-mode scripted reaction behind it. IsStreamingAudio is the
            // discriminator: no open stream, nothing to wait for, tear down now.
            var serverStreamEnd = AudioPlayer?.IsServerStreamEnd ?? true;
            var streamIsOpen = DownstreamAudioProcessor?.IsStreamingAudio ?? false;
            if (!StreamEndDecision.ShouldTearDownAudioStream(wasInterrupted, serverStreamEnd, streamIsOpen))
            {
                Debug.LogWarning($"[{NpcName}] Playback complete fired before server signalled AudioStreamEnd — " +
                                 "deferring EndAudioStream/Reset so late chunks can continue into the open stream. " +
                                 $"Defer will end on server signal or after {DeferExpiry.DefaultMaxDeferSeconds}s hard timeout.");

                // Re-arm the player so late chunks within the defer window actually play.
                // StopPlayback (which fired right before this method) set _forceStop=true;
                // without this call FillAudioBuffer would emit silence forever even though
                // chunks fill the buffer. This is what caused the 2026-05-18 13:58 "next
                // turn silent" bug.
                AudioPlayer?.ResumePlaybackForLateChunks();

                // Cancel any previous defer-cycle and start a fresh one.
                if (_deferredTeardownCoroutine != null)
                {
                    StopCoroutine(_deferredTeardownCoroutine);
                }
                _deferredTeardownCoroutine = StartCoroutine(WaitForDeferToExpireThenTearDown());
                return;
            }

            // Not in defer territory — cancel any pending defer coroutine so it doesn't
            // double-fire teardown after the immediate teardown we're about to run.
            if (_deferredTeardownCoroutine != null)
            {
                StopCoroutine(_deferredTeardownCoroutine);
                _deferredTeardownCoroutine = null;
            }

            PerformAudioTeardown(wasInterrupted);
        }

        /// <summary>
        /// Coroutine companion to <see cref="ResetAudioStateForNextTurn"/>'s defer path.
        /// Polls each frame for <see cref="Audio.Playback.StreamingAudioPlayer.IsServerStreamEnd"/>
        /// or hard timeout (<see cref="DeferExpiry.DefaultMaxDeferSeconds"/>), then runs the
        /// teardown that was originally deferred.
        /// </summary>
        private System.Collections.IEnumerator WaitForDeferToExpireThenTearDown()
        {
            var elapsed = 0f;
            while (true)
            {
                var serverSignalled = AudioPlayer != null && AudioPlayer.IsServerStreamEnd;
                if (DeferExpiry.ShouldEndDefer(elapsed, serverSignalled))
                {
                    var reason = serverSignalled ? "server signalled AudioStreamEnd" : "hard timeout";
                    if (enableVerboseLogging)
                        Debug.Log($"[{NpcName}] Defer ending — reason: {reason} (elapsed: {elapsed:F2}s)");

                    _deferredTeardownCoroutine = null;
                    PerformAudioTeardown(wasInterrupted: false);
                    yield break;
                }

                // If the NPC was deactivated/destroyed mid-defer, drop the coroutine quietly.
                if (this == null || gameObject == null || !gameObject.activeInHierarchy)
                {
                    _deferredTeardownCoroutine = null;
                    yield break;
                }

                yield return null;
                elapsed += Time.deltaTime;
            }
        }

        /// <summary>
        /// Runs the actual EndAudioStream + AudioMessageHandler.Reset sequence. Extracted
        /// from <see cref="ResetAudioStateForNextTurn"/> so both the immediate-teardown
        /// path and the deferred-teardown coroutine share one implementation.
        /// </summary>
        private void PerformAudioTeardown(bool wasInterrupted)
        {
            var label = wasInterrupted ? "interrupted" : "complete";

            try
            {
                var audioProcessor = DownstreamAudioProcessor;
                if (audioProcessor != null)
                {
                    audioProcessor.EndAudioStream();
                    if (enableVerboseLogging)
                        Debug.Log($"[{NpcName}] Playback {label} - called EndAudioStream() to reset stream state");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{NpcName}] EndAudioStream failed during playback {label} (non-fatal): {ex.Message}");
            }

            try
            {
                if (_audioMessageHandler != null)
                {
                    _audioMessageHandler.Reset();
                    if (enableVerboseLogging)
                        Debug.Log($"[{NpcName}] Playback {label} - AudioMessageHandler reset");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[{NpcName}] AudioMessageHandler.Reset failed during playback {label} (non-fatal): {ex.Message}");
            }
        }

        #endregion

        #region IConversationHistory Implementation (Virtual)

        /// <summary>
        /// Get the conversation history as chat messages for API.
        /// Default implementation returns empty list. Override in derived classes to provide actual history.
        /// </summary>
        public virtual List<ChatMessage> GetApiHistoryAsChatMessages()
        {
            // Default: return empty list
            // Derived classes can override to provide actual history
            return new List<ChatMessage>();
        }

        /// <summary>
        /// Clear the conversation history.
        /// Default implementation does nothing. Override in derived classes that manage history.
        /// </summary>
        public virtual void ClearHistory()
        {
            // Default: no-op
            // Derived classes can override if they manage history
            // RuleSystem-based implementations typically don't clear history here
        }

        /// <summary>
        /// Add a player message to the conversation history.
        /// Default implementation does nothing. Override in derived classes that track history.
        /// </summary>
        /// <param name="message">The player's message to add</param>
        public virtual void AddPlayerMessage(string message)
        {
            // Default: no-op
            // Derived classes can override if they track history
        }

        #endregion

        #region INpcMessageHandler Implementation

        /// <summary>
        /// Handle incoming text messages from WebSocket
        /// </summary>
        public virtual void OnTextMessage(string json)
        {
            if (enableVerboseLogging)
            {
                // Handle text messages - typically JSON messages like AiResponse, AudioStreamStart, etc.
                Debug.Log($"[{GetType().Name}] Received text message: {ConversationContentLogging.Content(json)}");
            }

            // Forward to metadata handler for processing
            _metadataHandler?.ProcessMessage(json);
        }

        /// <summary>
        /// Handle incoming binary messages from WebSocket (audio data).
        /// SIMPLICITY FIRST: Auto-starts stream on first OGG chunk - no AudioStreamStart message needed!
        /// Uses AudioMessageHandler for OGG detection and stream management.
        /// </summary>
        public virtual void OnBinaryMessage(byte[] data)
        {
            if (data == null || data.Length == 0)
                return;

            // Use AudioMessageHandler if available (standard path)
            if (_audioMessageHandler != null)
            {
                _audioMessageHandler.ProcessBinaryMessage(data);
                return;
            }

            // Fallback for NPCs without audio processor (rare case)
            if (enableVerboseLogging)
                Debug.LogWarning($"[{NpcName}] Received audio but AudioMessageHandler not initialized - cannot process");
        }

        /// <summary>
        /// Called when a request is completed
        /// </summary>
        public virtual void OnRequestComplete(string requestId)
        {
            if (enableVerboseLogging)
                Debug.Log($"[{GetType().Name}] Request completed: {requestId}");
            // Clean up any request-specific resources if needed
        }

        #endregion

        #region Private Helpers

        // Note: OGG header detection is now handled by AudioMessageHandler

        #endregion
    }
}