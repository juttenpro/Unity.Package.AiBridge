using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace Tsc.AIBridge.Messages
{

    /// <summary>
    /// Simplified conversation parameters for internal use
    /// </summary>
    [Serializable]
    public class ConversationParameters
    {
        public string language;
        public string llmProvider;  // Added: vertexai, openai, azure-openai
        public string llmModel;
        public string ttsModel;
        public string sttProvider;
        public string voiceId;
        public int maxTokens;
        public float temperature;

        // PersonaSO settings that affect backend behavior
        public string ttsStreamingMode;  // "batch" or "sentence" - from PersonaSO.ttsStreamingMode
    }

    /// <summary>
    /// Types of animation markers that can be embedded in sentences
    /// </summary>
    public enum AnimationMarkerType
    {
        Emotion,           // Facial expressions (happy, sad, angry, etc.)
        Gesture,           // Physical animations (wave, nod, shrug, etc.)
        SpeechModulation   // Voice characteristics (soft, loud, fast, etc.)
    }
    /// <summary>
    /// Base class for all WebSocket messages exchanged between Unity client and backend API.
    /// Provides common fields for message type identification, request tracking, and timestamping.
    /// Using PascalCase for property names with JsonProperty attributes for camelCase serialization.
    /// </summary>
    [Serializable]
    public abstract class WebSocketMessageBase
    {
        [JsonProperty("type")]
        public string Type;

        [JsonProperty("requestId")]
        public string RequestId;

        [JsonProperty("timestamp")]
        public long? Timestamp;
    }

    /// <summary>
    /// Client -> Server Messages
    /// </summary>

    /// <summary>
    /// Message sent from client to server to initiate a new conversation session.
    /// Contains configuration for STT, TTS, and the complete chat history.
    /// </summary>
    [Serializable]
    public class SessionStartMessage : WebSocketMessageBase
    {
        /// <summary>
        /// Language code for STT and TTS (e.g., "nl-NL", "en-US")
        /// </summary>
        [JsonProperty("languageCode")]
        public string LanguageCode;

        /// <summary>
        /// ElevenLabs voice ID for TTS generation
        /// </summary>
        [JsonProperty("voiceId")]
        public string VoiceId;

        /// <summary>
        /// Complete chat history including system prompt and previous turns
        /// </summary>
        [JsonProperty("messages")]
        public List<ChatMessage> Messages;

        /// <summary>
        /// The turn this one continues: the player said more before hearing that answer. The server gives one answer to
        /// both. Null (omitted) for a normal turn.
        /// </summary>
        [JsonProperty("continuesRequestId", NullValueHandling = NullValueHandling.Ignore)]
        public string ContinuesRequestId { get; set; }

        /// <summary>
        /// With <see cref="ContinuesRequestId"/>: the unanswered turns whose sentence is not in <see cref="Messages"/>,
        /// because its text had not arrived. Every other sentence counts as present.
        /// </summary>
        [JsonProperty("sentencesNotInMessages", NullValueHandling = NullValueHandling.Ignore)]
        public IReadOnlyList<string> SentencesNotInMessages { get; set; }

        /// <summary>
        /// Speech-to-text provider ("google" or "azure")
        /// </summary>
        [JsonProperty("sttProvider")]
        public string SttProvider { get; set; }

        /// <summary>
        /// Which NPC or coach this turn belongs to — the persona's name, the same kind of
        /// identifier as courseId and lessonId. Not personal data: a persona is a content
        /// asset ("dokter Hansen"). The GDPR gate on this wire is UserId, which
        /// <see cref="ObservabilityContext"/> deliberately lacks.
        ///
        /// Fills persona_id on the backend's turn_completed telemetry. That column and its
        /// dashboard view existed since the observability rollout but were empty on every
        /// turn, because nothing here ever sent a value — so a coach turn could not be told
        /// from an NPC turn.
        /// </summary>
        [JsonProperty("personaId")]
        public string PersonaId { get; set; }

        /// <summary>
        /// TTS provider ("elevenlabs", "voxtral", "cartesia")
        /// </summary>
        [JsonProperty("ttsProvider")]
        public string TtsProvider { get; set; } = "elevenlabs";

        // REMOVED: Interruptable field - managed locally via PersonaSO

        /// <summary>
        /// Audio format for input audio ("opus" or "pcm")
        /// </summary>
        [JsonProperty("audioFormat")]
        public string AudioFormat { get; set; } = "opus";

        /// <summary>
        /// Sample rate for audio in Hz - UPSTREAM (microphone capture for STT)
        /// </summary>
        [JsonProperty("sampleRate")]
        public int SampleRate { get; set; } = 16000;

        /// <summary>
        /// Opus bitrate in bits per second - UPSTREAM (microphone → backend)
        /// 64kbps provides good quality for voice recognition
        /// </summary>
        [JsonProperty("opusBitrate")]
        public int OpusBitrate { get; set; } = 64000;

        /// <summary>
        /// TTS streaming mode ("batch" or "sentence")
        /// </summary>
        [JsonProperty("ttsStreamingMode")]
        public string TtsStreamingMode { get; set; } = "batch";

        /// <summary>
        /// Whether this turn speaks its reply. True (the default) is the normal NPC dialogue turn.
        ///
        /// False runs the turn as STT -> LLM only: the backend starts no TTS pipeline, sends no
        /// SentenceMetadata and no audio, bills no TTS provider, and does not require a
        /// <see cref="VoiceId"/>. Used by a PromptComposer graph that scores what the player just
        /// said (PlayerAudio entry + JsonAnalysis exit) — usually together with
        /// <see cref="ResponseFormat"/> = "json_object". The reply then arrives only as
        /// AiResponse; read it from RawResponseText.
        /// </summary>
        [JsonProperty("enableTts")]
        public bool EnableTts { get; set; } = true;

        /// <summary>
        /// Optional LLM output format for this turn: "json_object" for clean JSON. Null (the
        /// default) = free text, and the key is omitted from the payload so a dialogue turn is
        /// byte-identical to before this field existed. Honoured by Vertex AI, OpenAI,
        /// Azure OpenAI and Mistral.
        /// </summary>
        [JsonProperty("responseFormat", NullValueHandling = NullValueHandling.Ignore)]
        public string ResponseFormat { get; set; }

        /// <summary>
        /// LLM provider to use ("vertexai", "openai", "azure-openai")
        /// </summary>
        [JsonProperty("llmProvider")]
        public string LlmProvider { get; set; } = "vertexai";

        /// <summary>
        /// LLM model to use (e.g., "gemini-2.5-flash", "gpt-4o-mini")
        /// </summary>
        [JsonProperty("llmModel")]
        public string LlmModel { get; set; } = "gemini-2.5-flash";

        /// <summary>
        /// Azure OpenAI resource of the LLM (e.g. "ConversationReactions-WestEurope"). Omitted when
        /// null, so the backend keeps its default resource; an unknown name fails the call.
        /// </summary>
        [JsonProperty("azureResourceName", NullValueHandling = NullValueHandling.Ignore)]
        public string AzureResourceName { get; set; }

        /// <summary>
        /// TTS model to use (e.g., "eleven_flash_v2_5", "eleven_turbo_v2_5")
        /// </summary>
        [JsonProperty("ttsModel")]
        public string TtsModel { get; set; } = "eleven_flash_v2_5";

        /// <summary>
        /// Maximum tokens for LLM response
        /// </summary>
        [JsonProperty("maxTokens")]
        public int MaxTokens { get; set; } = 500;

        /// <summary>
        /// Nucleus sampling (0.0-1.0) from the AI API Template. Omitted when null: the backend keeps its
        /// provider default. Same for the two penalties below, which only OpenAI, Azure and Mistral use.
        /// </summary>
        [JsonProperty("topP", NullValueHandling = NullValueHandling.Ignore)]
        public float? TopP { get; set; }

        [JsonProperty("frequencyPenalty", NullValueHandling = NullValueHandling.Ignore)]
        public float? FrequencyPenalty { get; set; }

        [JsonProperty("presencePenalty", NullValueHandling = NullValueHandling.Ignore)]
        public float? PresencePenalty { get; set; }

        /// <summary>
        /// Reasoning-token budget for Gemini 2.5+ thinking-capable models. Forwarded
        /// to the backend's <c>generationConfig.thinkingConfig.thinkingBudget</c> for
        /// every LLM turn within this real-time dialogue session — sessions inherit
        /// the budget once at SessionStart, not per turn.
        ///
        /// Semantics (per Google Vertex AI docs):
        ///   null = unset (backend uses provider default — pre-thinking behaviour)
        ///   -1   = dynamic, model decides budget per query
        ///   0    = disable thinking (gemini-2.5-flash and -flash-lite only;
        ///          gemini-2.5-pro rejects 0)
        ///   N>0  = explicit token reservation (consumed from MaxTokens, so ensure
        ///          MaxTokens >= ThinkingBudget + expected visible response)
        ///
        /// Nullable so non-Gemini providers and unmodified callers omit the field
        /// from the JSON payload. Content creators control this per AI API Template —
        /// see Tsc.RuleSystem LocaleConfig.llmThinkingBudget, which flows through
        /// ConversationRequest.ThinkingBudget into this field via RequestOrchestrator.
        /// Mirrors <see cref="ConversationContext.thinkingBudget"/> used by the
        /// analysis + text-input flows.
        /// </summary>
        [JsonProperty("thinkingBudget", NullValueHandling = NullValueHandling.Ignore)]
        public int? ThinkingBudget { get; set; }

        /// <summary>
        /// Reasoning-depth selector for Gemini 3.x thinking models (e.g. gemini-3.1-flash-lite):
        /// <c>minimal | low | medium | high</c>. Forwarded to the backend's
        /// <c>generationConfig.thinkingConfig.thinkingLevel</c>. MUTUALLY EXCLUSIVE with
        /// <see cref="ThinkingBudget"/> — the backend rejects (HTTP 400) any request carrying both,
        /// so the AI API Template emits exactly one. Nullable + NullValueHandling.Ignore so the field
        /// is omitted when unset. Flows from Tsc.RuleSystem LocaleConfig (LlmThinkingMode level members)
        /// through ConversationRequest.ThinkingLevel into this field via RequestOrchestrator.
        /// </summary>
        [JsonProperty("thinkingLevel", NullValueHandling = NullValueHandling.Ignore)]
        public string ThinkingLevel { get; set; }

        /// <summary>
        /// Player vocal-DELIVERY (prosody) analysis provider. Null/empty = off (field omitted). When set
        /// ("prosody" own analyzer, "devaice" audEERING), the backend runs a parallel analysis of the
        /// player's audio and returns delivery descriptors out-of-band. Content creators set this per
        /// AI API Template; flows from ConversationRequest.ProsodyProvider via RequestOrchestrator.
        /// </summary>
        [JsonProperty("prosodyProvider", NullValueHandling = NullValueHandling.Ignore)]
        public string ProsodyProvider { get; set; }

        /// <summary>
        /// Derived gate for prosody analysis (true iff <see cref="ProsodyProvider"/> is set). The
        /// backend enables its parallel, out-of-band prosody pipeline on this flag.
        /// </summary>
        [JsonProperty("enableProsodyAnalysis")]
        public bool EnableProsodyAnalysis { get; set; }

        /// <summary>
        /// Player-owned vocal-delivery baseline (measurement v2), carried verbatim. The server is
        /// stateless: it seeds a per-turn working copy from this, folds this turn's confident samples,
        /// and returns the updated copy on <c>prosodyresult</c>. Omitted when unset (first turn / prosody
        /// off) so older backends are unaffected.
        /// </summary>
        [JsonProperty("prosodyBaseline", NullValueHandling = NullValueHandling.Ignore)]
        public ProsodyBaselineState ProsodyBaseline { get; set; }

        /// <summary>
        /// Optional response-latency anchor (ms): offset from NPC-TTS-end to recording start, for the
        /// A01 "response latency" feature. Omitted when not measured.
        /// </summary>
        [JsonProperty("prosodyRefOffsetMs", NullValueHandling = NullValueHandling.Ignore)]
        public int? ProsodyRefOffsetMs { get; set; }

        /// <summary>
        /// Optional reactive dialogue-LLM fallback target from the AI API Template. Omitted from
        /// the payload entirely when no fallback is configured (NullValueHandling.Ignore), so older
        /// backends/clients and fallback-less templates are unaffected. When present, the backend
        /// switches to this provider/model — with its own sampling knobs — if the primary produces
        /// no first token within the switch deadline. Set per AI API Template via
        /// ConversationRequest.LlmFallback → RequestOrchestrator.
        /// </summary>
        [JsonProperty("llmFallback", NullValueHandling = NullValueHandling.Ignore)]
        public LlmFallbackConfig LlmFallback { get; set; }

        /// <summary>
        /// The persona's listener reactions (DA3). Omitted when null, so personas without a set and older backends see
        /// no change. Set via ConversationRequest.ListenerReactions → RequestOrchestrator.
        /// </summary>
        [JsonProperty("listenerReactions", NullValueHandling = NullValueHandling.Ignore)]
        public ListenerReactionSet ListenerReactions { get; set; }

        /// <summary>
        /// Temperature for LLM response generation (0.0 - 1.0)
        /// </summary>
        [JsonProperty("temperature")]
        public float Temperature { get; set; } = 0.7f;

        /// <summary>
        /// TTS output format ("opus" or "pcm")
        /// </summary>
        [JsonProperty("ttsOutputFormat")]
        public string TtsOutputFormat { get; set; } = "opus";

        /// <summary>
        /// Enable performance metrics tracking
        /// </summary>
        [JsonProperty("enableMetrics")]
        public bool EnableMetrics { get; set; }

        /// <summary>
        /// Custom vocabulary for STT (medical terms, uncommon words)
        /// </summary>
        [JsonProperty("customVocabulary")]
        public List<string> CustomVocabulary { get; set; }

        /// <summary>
        /// Boost value for custom vocabulary (0-20, higher = more likely to be recognized)
        /// </summary>
        [JsonProperty("customVocabularyBoost")]
        public float CustomVocabularyBoost { get; set; } = 10.0f;

        /// <summary>
        /// ElevenLabs voice stability (0.0 to 1.0) - controls consistency
        /// Lower values allow more expressive/variable speech
        /// </summary>
        [JsonProperty("voiceStability")]
        public float VoiceStability { get; set; } = 0.5f;

        /// <summary>
        /// ElevenLabs voice similarity boost (0.0 to 1.0) - controls voice matching
        /// Higher values make the voice more similar to the original
        /// </summary>
        [JsonProperty("voiceSimilarityBoost")]
        public float VoiceSimilarityBoost { get; set; } = 0.75f;

        /// <summary>
        /// ElevenLabs voice style exaggeration (0.0 to 1.0) - for newer models
        /// Controls the expressiveness and style of the speech
        /// </summary>
        [JsonProperty("voiceStyle")]
        public float VoiceStyle { get; set; } = 0.0f;

        /// <summary>
        /// ElevenLabs speaker boost - enhances clarity and presence
        /// </summary>
        [JsonProperty("voiceUseSpeakerBoost")]
        public bool VoiceUseSpeakerBoost { get; set; } = true;

        /// <summary>
        /// ElevenLabs voice speed (0.7 to 1.2) - controls speech rate
        /// Default 1.0 is normal speed, lower is slower, higher is faster
        /// </summary>
        [JsonProperty("voiceSpeed")]
        public float VoiceSpeed { get; set; } = 1.0f;

        /// <summary>
        /// Optional ISO 639-1 language code to force TTS pronunciation (e.g., "nl", "en", "de").
        /// When set, ElevenLabs uses this language instead of auto-detecting.
        /// Prevents accent drift (e.g., Flemish instead of Dutch).
        /// When null/empty, ElevenLabs auto-detects the language (default behavior).
        /// </summary>
        [JsonProperty("ttsLanguageCode")]
        public string TtsLanguageCode { get; set; }

        #region Context Caching (Gemini Cost Optimization)

        /// <summary>
        /// Full Gemini cached content resource name.
        /// Format: "projects/{project}/locations/{location}/cachedContents/{id}"
        /// Obtained from POST /api/cache/ensure endpoint via ContextCacheManager.
        /// When provided, VertexAIService uses this cache for 75% cost reduction on cached tokens.
        /// Note: When using cache, system prompt should NOT be included in Messages (it's in the cache).
        /// </summary>
        [JsonProperty("contextCacheName")]
        public string ContextCacheName { get; set; }

        #endregion

        /// <summary>
        /// Optional per-character base emotion (grondtoon) for TTS voice modulation.
        /// Cartesia-only; silently ignored by ElevenLabs and Voxtral. The per-sentence
        /// [EMOTION:x] marker from the LLM overrides this value, except when the LLM
        /// emits "neutral" (treated as a non-signal so BaseEmotion keeps flowing).
        /// Null = no base emotion; Cartesia falls back to its own default.
        /// </summary>
        [JsonProperty("baseEmotion")]
        public string BaseEmotion { get; set; }

        /// <summary>
        /// Cartesia pronunciation dictionary of this persona (course-specific terms fixed in the
        /// Cartesia playground). Null = none. Cartesia-only; ignored by ElevenLabs and Voxtral.
        /// </summary>
        [JsonProperty("pronunciationDictId")]
        public string PronunciationDictId { get; set; }

        /// <summary>
        /// Anonymous observability correlation IDs (AppLogId, LessonId, CourseId,
        /// OrganizationId, AppMode). Null when the client has no context to supply.
        /// Never contains UserId — see <see cref="ObservabilityContext"/> for the privacy gate.
        /// </summary>
        [JsonProperty("observability")]
        public ObservabilityContext Observability;

        public SessionStartMessage()
        {
            Type = WebSocketMessageTypes.SessionStart;
        }
    }

    /// <summary>
    /// Message sent to indicate the user has stopped speaking.
    /// Triggers the backend to finalize STT processing and begin LLM response generation.
    /// </summary>
    [Serializable]
    public class EndOfSpeechMessage : WebSocketMessageBase
    {
        public EndOfSpeechMessage()
        {
            Type = WebSocketMessageTypes.EndOfSpeech;
        }
    }

    /// <summary>
    /// Message sent to indicate all audio data has been transmitted.
    /// Marks the end of the audio stream for the current conversation turn.
    /// </summary>
    [Serializable]
    public class EndOfAudioMessage : WebSocketMessageBase
    {
        public EndOfAudioMessage()
        {
            Type = WebSocketMessageTypes.EndOfAudio;
        }
    }

    /// <summary>How one listen ended. The names are the wire values the backend accepts (case-sensitive).</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum ClientTurnOutcome
    {
        Answered,
        NoSpeech,
        Error,
        Stopped,
    }

    /// <summary>
    /// Client → server (DA3): the player paused while holding the talk button; the backend may answer with a
    /// <see cref="ListenerReactionMessage"/>, or stay silent. Only the turn id: the backend reads what was said itself.
    /// </summary>
    [Serializable]
    public class ListenerReactionRequestMessage : WebSocketMessageBase
    {
        public ListenerReactionRequestMessage()
        {
            Type = WebSocketMessageTypes.ListenerReactionRequest;
        }
    }

    /// <summary>
    /// Server → client (DA3): play this listener reaction now. The backend drops it once the button is released, but one
    /// in flight can still arrive just after: the client checks that the player still holds the button.
    /// </summary>
    [Serializable]
    public class ListenerReactionMessage : WebSocketMessageBase
    {
        /// <summary>The <see cref="ListenerReactionOption.Id"/> to play.</summary>
        [JsonProperty("reactionId")]
        public string ReactionId;

        /// <summary>The model's probability for this choice (0..1), already above the set's threshold.</summary>
        [JsonProperty("confidence")]
        public double Confidence;
    }

    /// <summary>
    /// Telemetry about one listen: what the client measured (microphone level, VAD threshold and noise floor, timing,
    /// the answer time the user felt). The backend writes it to Cloud Logging and never answers it. Opt-in: AIBridge never
    /// sends it by itself, the app does (<see cref="WebSocket.WebSocketClient.SendClientTurnMetricsAsync"/>).
    /// Only numbers, ids, the outcome and the device: never a user id or conversation text.
    /// </summary>
    [Serializable]
    public class ClientTurnMetricsMessage : WebSocketMessageBase
    {
        [JsonProperty("outcome")]
        public ClientTurnOutcome Outcome { get; set; }

        [JsonProperty("listenMs")]
        public double ListenMs { get; set; }

        [JsonProperty("vadStarted")]
        public bool VadStarted { get; set; }

        [JsonProperty("speechMs")]
        public double SpeechMs { get; set; }

        [JsonProperty("bytesSent")]
        public long BytesSent { get; set; }

        /// <summary>The loudest frame RMS during the listen (0..1).</summary>
        [JsonProperty("peakRms")]
        public double PeakRms { get; set; }

        [JsonProperty("thresholdStart")]
        public double ThresholdStart { get; set; }

        [JsonProperty("thresholdEnd")]
        public double ThresholdEnd { get; set; }

        /// <summary>Null when the VAD measures no noise floor (only the noise-floor VAD does).</summary>
        [JsonProperty("noiseFloorStart")]
        public double? NoiseFloorStart { get; set; }

        [JsonProperty("noiseFloorEnd")]
        public double? NoiseFloorEnd { get; set; }

        /// <summary>Null when no answer came.</summary>
        [JsonProperty("endOfSpeechToAnswerMs")]
        public double? EndOfSpeechToAnswerMs { get; set; }

        /// <summary>The highest smoothed level the VAD compared during the listen (mean of 5 frames, 0..1); null without VAD frames.</summary>
        [JsonProperty("maxSmoothedRms")]
        public double? MaxSmoothedRms { get; set; }

        /// <summary>
        /// How long the smoothed level stayed just under the threshold without a voice start, in ms (0..listenMs): a voice
        /// the VAD nearly heard. Null without VAD frames.
        /// </summary>
        [JsonProperty("nearThresholdMs")]
        public double? NearThresholdMs { get; set; }

        /// <summary>
        /// When the VAD first started, in ms from the listen start (0..listenMs; any echo guard of the app is inside it).
        /// Null without a voice start. A start just after the guard with no words heard is the speaker's tail.
        /// </summary>
        [JsonProperty("vadStartMs")]
        public double? VadStartMs { get; set; }

        [JsonProperty("deviceModel")]
        public string DeviceModel { get; set; }

        [JsonProperty("os")]
        public string Os { get; set; }

        [JsonProperty("appVersion")]
        public string AppVersion { get; set; }

        public ClientTurnMetricsMessage()
        {
            Type = WebSocketMessageTypes.ClientTurnMetrics;
        }
    }

    /// <summary>
    /// Message to notify the server of Unity's pause state.
    /// Used to suspend/resume audio processing when the application is paused.
    /// </summary>
    [Serializable]
    public class PauseStateMessage : WebSocketMessageBase
    {
        [JsonProperty("isPaused")]
        public bool IsPaused;

        public PauseStateMessage()
        {
            Type = WebSocketMessageTypes.PauseState;
        }
    }

    /// <summary>
    /// EMERGENCY cancel - stops ALL processing (STT, LLM, TTS).
    /// Use for app crash, scene switch, force quit.
    /// Server should clean up any partial processing, chat history updates, or metadata.
    /// </summary>
    [Serializable]
    public class SessionCancelMessage : WebSocketMessageBase
    {
        [JsonProperty("reason")]
        public string Reason;

        public SessionCancelMessage()
        {
            Type = WebSocketMessageTypes.SessionCancel;
        }
    }

    /// <summary>
    /// User interrupted NPC speech - stop TTS but let LLM finish for metadata/intent.
    /// NORMAL interruption during conversation.
    /// Backend stops TTS generation (save bandwidth) but keeps LLM running for complete response.
    /// Backend sends conversationComplete with wasInterrupted=true.
    /// Unity uses this to determine partial response for chat history.
    /// </summary>
    [Serializable]
    public class InterruptionOccurredMessage : WebSocketMessageBase
    {
        [JsonProperty("reason")]
        public string Reason;

        public InterruptionOccurredMessage()
        {
            Type = WebSocketMessageTypes.InterruptionOccurred;
        }
    }

    /// <summary>
    /// Message for text-only input without audio.
    /// Used for NPC-initiated conversations or testing without microphone.
    /// Skips STT pipeline and goes directly to LLM.
    /// </summary>
    [Serializable]
    public class TextInputMessage : WebSocketMessageBase
    {
        /// <summary>
        /// The text input to process (instead of audio)
        /// </summary>
        [JsonProperty("text")]
        public string Text;

        /// <summary>
        /// Whether this is an NPC-initiated conversation (NPC speaks first)
        /// </summary>
        [JsonProperty("isNpcInitiated")]
        public bool IsNpcInitiated;

        /// <summary>
        /// Unified conversation context containing all parameters, chat history, and settings
        /// </summary>
        [JsonProperty("context")]
        public ConversationContext Context;

        public TextInputMessage()
        {
            Type = "textinput";  // Lowercase per protocol
        }
    }

    /// <summary>
    /// Direct TTS request - sends text directly to TTS service without LLM processing.
    /// Useful for pre-scripted NPC dialogue, system messages, or when LLM is not needed.
    /// </summary>
    [Serializable]
    public class DirectTTSMessage : WebSocketMessageBase
    {
        /// <summary>
        /// The text to be converted to speech
        /// </summary>
        [JsonProperty("text")]
        public string Text;

        /// <summary>
        /// Optional voice override for this specific TTS request.
        /// If not specified, uses the voice from connection parameters.
        /// </summary>
        [JsonProperty("voice")]
        public string Voice;

        /// <summary>
        /// Optional TTS model override (e.g., "eleven_turbo_v2_5", "eleven_turbo_v2")
        /// If not specified, uses the model from connection parameters.
        /// </summary>
        [JsonProperty("model")]
        public string Model;

        /// <summary>
        /// Anonymous observability correlation IDs. See <see cref="ObservabilityContext"/>.
        /// </summary>
        [JsonProperty("observability")]
        public ObservabilityContext Observability;

        public DirectTTSMessage()
        {
            Type = "directtts";  // Lowercase per protocol
        }
    }

    /// <summary>
    /// Message for conversation analysis.
    /// Uses existing WebSocket connection for simplicity.
    /// Server responds with analysis result.
    /// </summary>
    [Serializable]
    public class AnalysisRequestMessage : WebSocketMessageBase
    {
        /// <summary>
        /// All parameters in one context object
        /// </summary>
        [JsonProperty("context")]
        public ConversationContext Context;

        public AnalysisRequestMessage()
        {
            Type = "analysisrequest";  // Lowercase per protocol
        }
    }

    /// <summary>
    /// Message sent when user interrupts NPC speech.
    /// Contains the partial text that the user actually heard before interrupting.
    /// Used to update chat history with accurate representation of what was said.
    /// </summary>
    // REMOVED: InterruptionOccurredMessage - backend doesn't need interruption details
    // Use SessionCancelMessage instead for simplicity
    // Partial text tracking is now handled locally in Unity

    /// <summary>
    /// Response message for analysis request.
    /// Contains analysis result and timing metrics.
    /// </summary>
    [Serializable]
    public class AnalysisResponseMessage : WebSocketMessageBase
    {
        /// <summary>
        /// The analysis result text
        /// </summary>
        [JsonProperty("analysis")]
        public string Analysis;

        /// <summary>
        /// Complete LLM response object
        /// </summary>
        [JsonProperty("llmResponse")]
        public object LlmResponse;

        /// <summary>
        /// Metadata including token usage
        /// </summary>
        [JsonProperty("metadata")]
        public object Metadata;

        /// <summary>
        /// Timing information
        /// </summary>
        [JsonProperty("timing")]
        public object Timing;

        public AnalysisResponseMessage()
        {
            Type = "analysisresponse";  // Lowercase per protocol
        }
    }

    /// <summary>
    /// Server -> Client Messages
    /// </summary>

    /// <summary>
    /// Server confirmation that WebSocket connection is established.
    /// Contains connection ID and initial network quality assessment.
    /// </summary>
    [Serializable]
    public class ConnectionEstablishedMessage : WebSocketMessageBase
    {
        [JsonProperty("connectionId")]
        public string ConnectionId;

        [JsonProperty("networkQuality")]
        public string NetworkQuality;
    }

    /// <summary>
    /// Server confirmation that a conversation session has started.
    /// Indicates the backend is ready to receive audio data.
    /// </summary>
    [Serializable]
    public class SessionStartedMessage : WebSocketMessageBase
    {
    }

    /// <summary>
    /// Speech-to-text transcription result from the backend.
    /// Can be either interim (partial) or final transcription of user's speech.
    /// </summary>
    [Serializable]
    public class TranscriptionMessage : WebSocketMessageBase
    {
        [JsonProperty("text")]
        public string Text;

        [JsonProperty("isFinal")]
        public bool IsFinal;

        [JsonProperty("timing")]
        public SttTiming Timing;
    }

    /// <summary>
    /// Timing metrics for speech-to-text processing.
    /// Used for latency tracking and performance monitoring.
    /// </summary>
    [Serializable]
    public class SttTiming
    {
        [JsonProperty("serviceCreationMs")]
        public double ServiceCreationMs;

        [JsonProperty("configurationMs")]
        public double ConfigurationMs;

        [JsonProperty("firstResultMs")]
        public double FirstResultMs;

        [JsonProperty("totalProcessingMs")]
        public double TotalProcessingMs;

        [JsonProperty("pttToAudioMs")]
        public double PttToAudioMs; // Unity-side PTT timing

        [JsonProperty("provider")]
        public string Provider;

        [JsonProperty("audioChunks")]
        public int AudioChunks;

        [JsonProperty("audioBytes")]
        public long AudioBytes;
    }

    /// <summary>
    /// Timing metrics for Large Language Model processing.
    /// Tracks response generation latency and token throughput.
    /// </summary>
    [Serializable]
    public class LlmTiming
    {
        [JsonProperty("firstResponseMs")]
        public double FirstResponseMs;

        [JsonProperty("totalResponseMs")]
        public double TotalResponseMs;

        [JsonProperty("llmWaitMs")]
        public double? LlmWaitMs;  // Time from LLM start to first TTS request (user-perceived wait)

        [JsonProperty("model")]
        public string Model;

        [JsonProperty("chunkCount")]
        public int ChunkCount;

        [JsonProperty("totalTokens")]
        public int TotalTokens;
    }

    // TTS timing removed - not useful

    /// <summary>
    /// AI assistant's text response generated by the LLM.
    /// Contains the response text, complete LLM response object, intents array, and timing metrics.
    /// </summary>
    [Serializable]
    public class AiResponseMessage : WebSocketMessageBase
    {
        [JsonProperty("text")]
        public string Text;

        [JsonProperty("timing")]
        public LlmTiming Timing;

        [JsonProperty("llmResponse")]
        public Newtonsoft.Json.Linq.JObject LlmResponse;

        /// <summary>
        /// Intent classifications extracted from the LLM response.
        /// Response-level labels describing the purpose of the complete AI response.
        /// Examples: "goodbye", "ask_question", "express_feelings", "provide_information", "request_action", "acknowledge"
        /// </summary>
        [JsonProperty("intents")]
        public string[] Intents;

        /// <summary>
        /// Raw LLM response text BEFORE marker extraction.
        /// Contains all INTENT, GESTURE, EMOTION markers for LogViewer debugging.
        /// Used for debugging and logging the complete LLM output with all metadata markers intact.
        /// </summary>
        [JsonProperty("rawResponseText")]
        public string RawResponseText;
    }

    /// <summary>
    /// Typed data class for LLM response from backend.
    /// Replaces fragile JObject indexer access with strongly-typed properties.
    /// Shared between AIBridge and RuleSystem for consistent LLM response handling.
    /// </summary>
    [Serializable]
    public class LlmResponseData
    {
        /// <summary>
        /// Cleaned text without metadata markers (for display and TTS)
        /// </summary>
        public string Text { get; set; }

        /// <summary>
        /// Raw response text with all [INTENT:], [GESTURE:], [EMOTION:] markers intact.
        /// Used for LogViewer debugging to see complete LLM output.
        /// </summary>
        public string RawResponseText { get; set; }

        /// <summary>
        /// List of extracted intent values from response.
        /// Used by RuleSystem for workflow decisions (e.g., goodbye→close case).
        /// Empty array if no intents detected.
        /// </summary>
        public string[] Intents { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// Indicates the start of TTS audio streaming from the backend.
    /// Contains metadata about the audio format and encoding.
    /// </summary>
    [Serializable]
    public class AudioStreamStartMessage : WebSocketMessageBase
    {
        [JsonProperty("format")]
        public string Format; // "opus" or "pcm"

        [JsonProperty("sampleRate")]
        public int SampleRate;

        [JsonProperty("bitrate")]
        public int? Bitrate; // For opus

        [JsonProperty("timing")]
        public TtsTiming Timing; // TTS timing info

        // REMOVED: Interruptable field - managed locally via PersonaSO

        /// <summary>
        /// Time from EndOfSpeech to first TTS request (ms)
        /// Helps identify latency bottlenecks
        /// </summary>
        [JsonProperty("firstTtsRequestMs")]
        public double? FirstTtsRequestMs;
    }

    [Serializable]
    public class TtsTiming
    {
        [JsonProperty("firstAudioMs")]
        public double? FirstAudioMs;

        [JsonProperty("totalProcessingMs")]
        public double? TotalProcessingMs;

        [JsonProperty("latencyMs")]
        public double? LatencyMs;

        [JsonProperty("latencyLevel")]
        public string LatencyLevel;
    }

    /// <summary>
    /// Indicates the end of TTS audio streaming.
    /// Marks completion of the audio response for the current turn.
    /// Includes verification data to ensure all audio was received.
    /// </summary>
    [Serializable]
    public class AudioStreamEndMessage : WebSocketMessageBase
    {
        /// <summary>
        /// Total number of audio chunks that were sent
        /// </summary>
        [JsonProperty("totalChunksSent")]
        public int TotalChunksSent;

        /// <summary>
        /// Total bytes of audio data sent
        /// </summary>
        [JsonProperty("totalBytesSent")]
        public long TotalBytesSent;

        /// <summary>
        /// Number of sentences that were processed
        /// </summary>
        [JsonProperty("sentenceCount")]
        public int SentenceCount;

        /// <summary>
        /// The last sentence text for verification (helps debugging)
        /// </summary>
        [JsonProperty("lastSentence")]
        public string LastSentence;

        /// <summary>
        /// Total number of OGG/Opus streams sent (for verification)
        /// Unity can compare this with received streams to detect loss
        /// </summary>
        [JsonProperty("totalStreamsSent")]
        public int TotalStreamsSent;

        /// <summary>
        /// True when the audio stream ended due to cancellation or interruption rather than
        /// natural completion. Unity uses this to distinguish "all expected audio arrived" from
        /// "stream cut short" — both end the stream, only the metrics interpretation differs.
        /// </summary>
        [JsonProperty("wasCancelled")]
        public bool WasCancelled;
    }

    /// <summary>
    /// Error message from the backend indicating a processing failure.
    /// Contains error details and optional error code for debugging.
    /// </summary>
    [Serializable]
    public class ErrorMessage : WebSocketMessageBase
    {
        [JsonProperty("code")]
        public string Code;

        [JsonProperty("message")]
        public string Message;

        [JsonProperty("details")]
        public string Details;
    }

    [Serializable]
    public class SimpleNotificationMessage : WebSocketMessageBase
    {
        [JsonProperty("data")]
        public string Data;
    }

    /// <summary>
    /// Server → Client. The LLM streaming call completed but produced no usable
    /// content. Typical causes: Azure OpenAI content-filter block, Vertex AI
    /// Safety / Recitation / ProhibitedContent refusal, length-cap before any
    /// usable text was emitted. Distinct from <see cref="ErrorMessage"/> because
    /// the underlying HTTP call succeeded — only the model produced nothing.
    ///
    /// Receivers (typically <c>NpcClientBase</c>) should:
    /// <list type="bullet">
    /// <item><description>Insert a placeholder turn in the local ChatHistory so the
    /// next turn's prompt has a valid <c>user→assistant→user</c> shape. Without a
    /// placeholder the next call will contain two user messages in a row, which
    /// re-triggers Azure's content filter and confuses chat-tuned models — the
    /// exact cascade observed on 2026-05-20 (3 silent NPC turns in a row).</description></item>
    /// <item><description>Branch UI/log behaviour on <see cref="FinishReason"/>
    /// (e.g. <c>"ContentFiltered"</c>, <c>"Safety"</c>, <c>"Length"</c>) rather
    /// than parsing <see cref="Reason"/>.</description></item>
    /// </list>
    /// Added in aibridge v1.18.0.
    /// </summary>
    [Serializable]
    public class LlmEmptyResponseMessage : WebSocketMessageBase
    {
        /// <summary>
        /// Provider-reported finish reason on the streaming response. Forwarded
        /// verbatim from the backend's <c>session.LlmFinishReason</c>. Common
        /// values: <c>"ContentFiltered"</c> (Azure), <c>"Safety"</c>,
        /// <c>"Recitation"</c>, <c>"ProhibitedContent"</c> (Vertex),
        /// <c>"Length"</c> / <c>"MAX_TOKENS"</c> (any provider). Null when the
        /// provider didn't report one.
        /// </summary>
        [JsonProperty("finishReason")]
        public string FinishReason;

        /// <summary>
        /// Human-readable explanation, suitable for debug logging. Do NOT parse
        /// this — branch on <see cref="FinishReason"/> instead.
        /// </summary>
        [JsonProperty("reason")]
        public string Reason = "";
    }

    /// <summary>
    /// Message sent when STT fails to produce a transcript
    /// Allows Unity to handle the situation gracefully (e.g., say "Pardon?")
    /// </summary>
    [Serializable]
    public class NoTranscriptMessage : WebSocketMessageBase
    {
        [JsonProperty("reason")]
        public string Reason = "No speech detected";

        [JsonProperty("audioDuration")]
        public int AudioDuration; // milliseconds

        [JsonProperty("sttProvider")]
        public string SttProvider = "";

        [JsonProperty("confidence")]
        public float? Confidence;

        /// <summary>Nothing was heard, but an answer comes: this turn continues another one, whose sentence is answered.</summary>
        [JsonProperty("answerFollows")]
        public bool AnswerFollows;
    }

    /// <summary>
    /// Performance metrics message sent by backend when EnableMetrics=true
    /// Contains actual wait times for STT, LLM, and TTS stages
    /// </summary>
    [Serializable]
    public class LatencyMetricsMessage : WebSocketMessageBase
    {
        [JsonProperty("sttWaitMs")]
        public double? SttWaitMs; // Time from PTT release to transcription complete

        [JsonProperty("llmWaitMs")]
        public double? LlmWaitMs; // Time from LLM start to first TTS request

        [JsonProperty("ttsWaitMs")]
        public double? TtsWaitMs; // Time from TTS request to first audio chunk

        [JsonProperty("endToEndMs")]
        public double? EndToEndMs; // Total session time

        [JsonProperty("details")]
        public object Details; // Optional additional information (can be object or string)
    }

    /// <summary>
    /// Metadata message sent before audio chunks to enable real-time character animations.
    /// Contains inline markers for emotions, gestures, and speech modulation with timing information.
    /// Enables Unity to pre-load animations before TTS audio arrives for synchronized playback.
    /// </summary>
    [Serializable]
    public class SentenceMetadataMessage : WebSocketMessageBase
    {
        /// <summary>
        /// Index of this sentence in the complete response (0-based)
        /// </summary>
        [JsonProperty("sentenceIndex")]
        public int SentenceIndex;

        /// <summary>
        /// The complete sentence text including metadata markers
        /// </summary>
        [JsonProperty("sentenceText")]
        public string SentenceText;

        /// <summary>
        /// Estimated duration for this sentence in milliseconds
        /// Used for relative timing calculations
        /// </summary>
        [JsonProperty("estimatedDurationMs")]
        public int EstimatedDurationMs;

        /// <summary>
        /// List of metadata markers found in this sentence
        /// </summary>
        [JsonProperty("markers")]
        public List<MetadataMarker> Markers = new List<MetadataMarker>();
    }

    /// <summary>
    /// Individual metadata marker for character animations.
    /// Supports three types: EMOTION (facial expressions), GESTURE (physical animations),
    /// and SPEECH (voice modulation for ElevenLabs v3).
    /// </summary>
    [Serializable]
    public class MetadataMarker
    {
        /// <summary>
        /// Type of metadata marker
        /// </summary>
        [JsonProperty("type")]
        [JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
        public AnimationMarkerType Type;

        /// <summary>
        /// Value of the marker (e.g., "happy", "point", "soft,warm")
        /// </summary>
        [JsonProperty("value")]
        public string Value;

        /// <summary>
        /// Character position in the sentence where marker appears
        /// </summary>
        [JsonProperty("position")]
        public int Position;

        /// <summary>
        /// Relative position in sentence (0.0 to 1.0)
        /// Used for language-agnostic timing calculation
        /// </summary>
        [JsonProperty("relativePosition")]
        public double RelativePosition;

        /// <summary>
        /// Estimated timing in milliseconds when this marker should trigger
        /// Calculated as: (relativePosition * estimatedDuration)
        /// </summary>
        [JsonProperty("estimatedTimingMs")]
        public int EstimatedTimingMs;
    }

    /// <summary>
    /// Message sent when a full conversation turn is complete.
    /// Used to signal end of processing and trigger cleanup if needed.
    /// </summary>
    [Serializable]
    public class ConversationCompleteMessage : WebSocketMessageBase
    {
        /// <summary>
        /// Optional performance metrics for this conversation turn
        /// </summary>
        [JsonProperty("metrics")]
        public ConversationCompleteMetrics Metrics;

        /// <summary>
        /// True when the backend cut this turn short, so any reaction text it produced was never meant
        /// to be heard in full.
        /// </summary>
        [JsonProperty("wasInterrupted")]
        public bool WasInterrupted;

        public ConversationCompleteMessage()
        {
            Type = "conversationComplete";
        }
    }

    /// <summary>
    /// The part of a conversationComplete's metrics the client acts on. The backend sends more
    /// (latencies, transcript, raw response); those are only logged and are not read here.
    /// </summary>
    [Serializable]
    public class ConversationCompleteMetrics
    {
        /// <summary>
        /// TTS audio chunks the backend sent for this turn. Null when the message carries no count.
        /// </summary>
        [JsonProperty("audioChunksSent")]
        public int? AudioChunksSent;
    }

    /// <summary>
    /// A completed turn as the backend reports it, next to what the client itself saw of it.
    ///
    /// WHY both views: <see cref="AudioReceived"/> is the client's own record and is true only once
    /// playback of the turn has STARTED. That is the right question for turn cleanup, but it cannot
    /// tell "the backend produced no voice" from "the voice is still waiting to play" (queued behind
    /// other audio, or credited to another turn whose stream it continued). The backend knows which:
    /// <see cref="AudioChunksSent"/> counts the audio it actually sent for this turn.
    /// </summary>
    public sealed class ConversationCompleteReport
    {
        public ConversationCompleteReport(string requestId, bool audioReceived, int? audioChunksSent, bool wasInterrupted)
        {
            RequestId = requestId;
            AudioReceived = audioReceived;
            AudioChunksSent = audioChunksSent;
            WasInterrupted = wasInterrupted;
        }

        /// <summary>The turn that completed.</summary>
        public string RequestId { get; }

        /// <summary>Client view: playback of this turn had started when the completion arrived.</summary>
        public bool AudioReceived { get; }

        /// <summary>Backend view: TTS audio chunks sent for this turn; null when the backend did not report it.</summary>
        public int? AudioChunksSent { get; }

        /// <summary>Backend view: the turn was cut short.</summary>
        public bool WasInterrupted { get; }
    }
}