using System.Collections.Generic;

namespace Tsc.AIBridge.Core
{
    /// <summary>
    /// Complete conversation request containing all settings determined by RuleSystem.
    /// Created when player starts talking (PTT) or when NPC initiates conversation.
    /// </summary>
    public class ConversationRequest
    {
        // NPC identification
        public string NpcId { get; set; }

        /// <summary>
        /// What happens to this NPC's unfinished answer if the player turns to a different NPC. Content
        /// policy, configured per turn by the RuleSystem. Defaults to the behaviour the client always
        /// had, so an existing scenario that sets nothing keeps working exactly as before.
        /// </summary>
        public PlayerTurnsAwayPolicy OnPlayerTurnsAway { get; set; } = PlayerTurnsAwayPolicy.LetAnswerFinish;

        /// <summary>
        /// Id for this turn, supplied by the caller. It becomes the session RequestId and is echoed on
        /// every message and audio frame of the turn, so the caller can attribute a transcript, an
        /// answer or a finished playback to the turn that produced it. Null = the orchestrator mints
        /// one (previous behaviour), but then the caller cannot know the id up front: for a text /
        /// NPC-initiated turn it is only assigned once the queue is drained.
        /// </summary>
        public string RequestId { get; set; }

        // Conversation content (determined by RuleSystem)
        // Messages array includes system prompt as first message with role="system"
        public List<Messages.ChatMessage> Messages { get; set; }

        // Conversation type
        public bool IsNpcInitiated { get; set; } = false; // If true, skip STT and use TextInput flow

        // API Configuration (determined by RuleSystem per conversation)
        public string SttProvider { get; set; } = "google";
        public string LlmProvider { get; set; } = "openai";  // vertexai, openai, azure-openai
        public string LlmModel { get; set; } = "gpt-4o-mini";
        public string AzureResourceName { get; set; } // Azure OpenAI resource of the LLM; null = backend default resource
        public string TtsProvider { get; set; } = "elevenlabs";
        public string TtsModel { get; set; } = "eleven_turbo_v2_5";
        public string Language { get; set; } = "nl-NL";
        public int MaxTokens { get; set; } = 500;

        /// <summary>
        /// Optional reasoning-token budget for Gemini 2.5+ thinking-capable models.
        /// Null = unset (backend uses provider default). 0 = disable thinking
        /// (flash/-lite only). -1 = dynamic. Positive = explicit reservation.
        /// Carried into <see cref="Messages.ConversationContext.thinkingBudget"/> by
        /// RequestOrchestrator. Content creators control this per AI API Template.
        /// </summary>
        public int? ThinkingBudget { get; set; }

        /// <summary>
        /// Reasoning-depth selector for Gemini 3.x thinking models (<c>minimal | low | medium | high</c>).
        /// Null = unset. Carried into <see cref="Messages.ConversationContext.thinkingLevel"/> and
        /// <see cref="Messages.SessionStartMessage.ThinkingLevel"/> by RequestOrchestrator. MUTUALLY
        /// EXCLUSIVE with <see cref="ThinkingBudget"/> (backend 400s if both are sent). Content
        /// creators control this per AI API Template.
        /// </summary>
        public string ThinkingLevel { get; set; }

        /// <summary>
        /// Optional player vocal-DELIVERY (prosody) analysis provider for this conversation, from the
        /// AI API Template. Null/empty = off. When set ("prosody" = own analyzer, "devaice" = audEERING),
        /// the backend runs a parallel, fire-and-forget analysis of the player's audio and returns
        /// delivery descriptors as out-of-band metadata. Carried into
        /// <see cref="Messages.SessionStartMessage.ProsodyProvider"/> by RequestOrchestrator (audio path).
        /// </summary>
        public string ProsodyProvider { get; set; }

        public float Temperature { get; set; } = 0.7f;

        /// <summary>
        /// Nucleus sampling and penalties from the AI API Template, for spoken turns and opening lines. Null = not
        /// sent, so the backend keeps its provider default; a caller that sets nothing changes nothing.
        /// </summary>
        public float? TopP { get; set; }
        public float TopK { get; set; } = 0f;
        public float? FrequencyPenalty { get; set; }
        public float? PresencePenalty { get; set; }

        /// <summary>
        /// Optional reactive dialogue-LLM fallback target from the AI API Template. Null = no
        /// fallback (backend wraps nothing; a stalled primary degrades gracefully). When set, the
        /// backend switches to this provider/model — with its own sampling knobs — if the primary
        /// produces no first token in time. Carried verbatim into
        /// <see cref="Messages.SessionStartMessage.LlmFallback"/> by RequestOrchestrator.
        /// Populated per AI API Template by RuleSystem.
        /// </summary>
        public Messages.LlmFallbackConfig LlmFallback { get; set; }

        /// <summary>
        /// The persona's listener reactions (DA3): nods and short "uhu"s while the player holds the button and pauses.
        /// Null = none. Carried verbatim into <see cref="Messages.SessionStartMessage.ListenerReactions"/>.
        /// </summary>
        public Messages.ListenerReactionSet ListenerReactions { get; set; }

        public string VoiceId { get; set; }  // TTS voice identifier

        /// <summary>
        /// Whether this turn speaks its reply. True (default) = normal dialogue. False = the
        /// player's speech is transcribed and reasoned about but nothing is synthesised; pair it
        /// with <see cref="ResponseFormat"/> = "json_object" for a scoring turn. Forwarded to
        /// <see cref="Messages.SessionStartMessage.EnableTts"/> by RequestOrchestrator.
        /// </summary>
        public bool EnableTts { get; set; } = true;

        /// <summary>
        /// Optional LLM output format ("json_object"). Null = free text. Forwarded to
        /// <see cref="Messages.SessionStartMessage.ResponseFormat"/> by RequestOrchestrator.
        /// </summary>
        public string ResponseFormat { get; set; }

        public string TtsStreamingMode { get; set; } = "batch";
        public float TtsStability { get; set; } = 0.5f;
        public float TtsSimilarityBoost { get; set; } = 0.75f;
        public bool TtsSpeakerBoost { get; set; } = true;
        public float TtsStyle { get; set; } = 0f;
        public float TtsSpeed { get; set; } = 1.0f;

        /// <summary>
        /// Optional ISO 639-1 language code to force TTS pronunciation (e.g., "nl", "en", "de").
        /// When set, ElevenLabs uses this language instead of auto-detecting.
        /// Prevents accent drift (e.g., Flemish instead of Dutch).
        /// When null/empty, ElevenLabs auto-detects the language.
        /// </summary>
        public string TtsLanguageCode { get; set; }

        public bool AllowInterruption { get; set; } = true;
        public float InterruptionPersistenceTime { get; set; } = 1.5f;

        /// <summary>
        /// Optional per-character base emotion (grondtoon) for TTS voice modulation.
        /// Cartesia-only; silently ignored by ElevenLabs and Voxtral. The per-sentence
        /// [EMOTION:x] marker from the LLM overrides this value, except when the LLM
        /// emits "neutral" (treated as a non-signal so BaseEmotion keeps flowing).
        /// Null = no base emotion; Cartesia falls back to its own default.
        /// </summary>
        public string BaseEmotion { get; set; }

        /// <summary>
        /// Optional Cartesia pronunciation dictionary id for course-specific terms, from the
        /// persona's AI API Template entry. Null = none. Ignored by ElevenLabs and Voxtral.
        /// </summary>
        public string PronunciationDictId { get; set; }

        #region Context Caching (Gemini Cost Optimization)

        /// <summary>
        /// Full Gemini cached content resource name.
        /// Format: "projects/{project}/locations/{location}/cachedContents/{id}"
        /// Obtained from ContextCacheManager after calling EnsureCache().
        /// When provided, VertexAIService uses this cache for 75% cost reduction on cached tokens.
        /// Note: When using cache, system prompt should NOT be included in Messages (it's in the cache).
        /// </summary>
        public string ContextCacheName { get; set; }

        #endregion
    }
}