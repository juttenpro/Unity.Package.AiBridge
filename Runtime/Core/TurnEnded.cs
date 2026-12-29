namespace Tsc.AIBridge.Core
{
    /// <summary>Why a conversation turn ended. A turn has exactly one.</summary>
    public enum TurnEndReason
    {
        /// <summary>The answer was heard to its end.</summary>
        Played,

        /// <summary>The answer was cut short: the player spoke, or a rule stopped the NPC.</summary>
        Interrupted,

        /// <summary>Another line of the same NPC took its place.</summary>
        Replaced,

        /// <summary>The player pressed to talk and nothing was understood, so the NPC never got the turn.</summary>
        NoSpeech,

        /// <summary>The NPC got the turn and has nothing to be heard: an empty answer, or no voice.</summary>
        NoVoice,

        /// <summary>The connection, the backend or the start of the turn failed.</summary>
        Failed,

        /// <summary>The player pressed again before the NPC said anything. The newer turn takes over.</summary>
        Displaced,

        /// <summary>The player turned away and the answer is not wanted any more.</summary>
        Cancelled
    }

    /// <summary>
    /// The end of one conversation turn: it is certain that the player hears nothing (more) of it.
    /// Raised once per turn, by <see cref="RequestOrchestrator.TurnEnded"/>. Carries no conversation text.
    /// </summary>
    public sealed class TurnEnded
    {
        public TurnEnded(string requestId, string npcId, string npcName, TurnEndReason reason,
            bool wasHeard, bool spokenByPlayer, float durationSeconds)
        {
            RequestId = requestId;
            NpcId = npcId;
            NpcName = npcName;
            Reason = reason;
            WasHeard = wasHeard;
            SpokenByPlayer = spokenByPlayer;
            DurationSeconds = durationSeconds;
        }

        public string RequestId { get; }

        /// <summary>The provider key of the NPC of this turn, null when the turn never had one.</summary>
        public string NpcId { get; }

        public string NpcName { get; }

        public TurnEndReason Reason { get; }

        /// <summary>Whether any sound of this turn was played.</summary>
        public bool WasHeard { get; }

        /// <summary>True for a push-to-talk turn, false when the NPC speaks first.</summary>
        public bool SpokenByPlayer { get; }

        /// <summary>From the start of the turn to its end.</summary>
        public float DurationSeconds { get; }
    }
}
