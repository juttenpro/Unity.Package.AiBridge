using System;
using System.Collections.Generic;

namespace Tsc.AIBridge.Core
{
    /// <summary>
    /// Decides when a conversation turn is over: when it is certain that the player hears nothing (more) of
    /// it. Every turn ends exactly once, with one reason.
    ///
    /// Three things end a turn: its sound finished or stopped; the backend is done and no sound is coming; or
    /// somebody broke it off. A turn that is broken off while it can still be heard ends when the sound stops,
    /// with the reason it was broken off for.
    ///
    /// "The turn is over" and "its messages are no longer needed" are two different things. The backend
    /// reports done about 200 ms after the FIRST audio chunk, so messages must keep reaching the NPC until
    /// both the backend and the sound are finished: see <see cref="IsRoutingSettled"/>.
    ///
    /// Plain C#, so every order of events can be tested without a scene.
    /// </summary>
    public sealed class ConversationTurns
    {
        private sealed class Turn
        {
            public ConversationSession Session;
            public bool SpokenByPlayer;
            public float OpenedAt;

            public bool Begun;          // sent, or taking the microphone's speech: it holds the NPC
            public bool SpeechEnded;    // the player finished speaking, so an answer can come
            public bool ReachedNpc;     // the NPC was given something to react to
            public bool BackendAlive;   // a transcript or sound came, so somebody is working on it
            public bool BackendDone;
            public bool SoundStarted;
            public bool SoundOver;      // no more sound of this turn is expected
            public TurnEndReason? BrokenOffFor;
            public bool Ended;
            public bool RoutingStopped;
            public bool AnsweredByNextTurn;

            public bool IsAudible => SoundStarted && !SoundOver;
        }

        private readonly Dictionary<string, Turn> _turns = new Dictionary<string, Turn>();
        private readonly Func<float> _clock;

        /// <param name="clock">Seconds, only used to report how long a turn took.</param>
        public ConversationTurns(Func<float> clock)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        }

        /// <summary>Raised once per turn, after the turn is no longer open.</summary>
        public event Action<TurnEnded> Ended;

        /// <summary>
        /// Registers a turn that waits to be sent. Known from here on, so a turn that never gets sent also ends.
        /// </summary>
        public void Queue(ConversationSession session, bool spokenByPlayer)
        {
            if (session == null)
                throw new ArgumentNullException(nameof(session));

            if (_turns.ContainsKey(session.RequestId))
                return;

            _turns[session.RequestId] = new Turn
            {
                Session = session,
                SpokenByPlayer = spokenByPlayer,
                OpenedAt = _clock()
            };
        }

        /// <summary>The turn is under way and holds its NPC until it ends.</summary>
        public void Begin(ConversationSession session, bool spokenByPlayer)
        {
            Queue(session, spokenByPlayer);
            _turns[session.RequestId].Begun = true;
        }

        public bool IsOpen(string requestId) => TryGetOpen(requestId, out _);

        /// <summary>Asked for, but the backend has not heard of it yet.</summary>
        public bool IsWaitingToBeSent(string requestId) => TryGetOpen(requestId, out var turn) && !turn.Begun;

        /// <summary>Over, and no message for it is delivered any more.</summary>
        public bool IsForgotten(string requestId) => !TryGet(requestId, out _);

        /// <summary>The bookkeeping of an open turn, or null.</summary>
        public ConversationSession OpenSession(string requestId) =>
            TryGetOpen(requestId, out var turn) ? turn.Session : null;

        /// <summary>
        /// A turn that is under way and holds <paramref name="npcId"/>, or null: it has one decoder and one
        /// player. Only for the check right before a turn is sent, which waiting turns must not fail. Whether an
        /// NPC is busy is <see cref="OpenTurnsOf"/>. A null id means "cannot tell" and never matches.
        /// </summary>
        public string TurnHolding(string npcId, string exceptRequestId = null)
        {
            if (string.IsNullOrEmpty(npcId))
                return null;

            foreach (var entry in _turns)
            {
                var turn = entry.Value;
                if (turn.Begun && !turn.Ended && turn.Session.NpcId == npcId && entry.Key != exceptRequestId)
                    return entry.Key;
            }

            return null;
        }

        /// <summary>Every open turn of <paramref name="npcId"/>, waiting ones included. The NPC is busy when there is one.</summary>
        public List<string> OpenTurnsOf(string npcId, string exceptRequestId = null)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(npcId))
                return result;

            foreach (var entry in _turns)
                if (!entry.Value.Ended && entry.Value.Session.NpcId == npcId && entry.Key != exceptRequestId)
                    result.Add(entry.Key);

            return result;
        }

        /// <summary>Every turn that still needs the backend, so that dies with the connection.</summary>
        public List<string> TurnsNeedingBackend()
        {
            var result = new List<string>();
            foreach (var entry in _turns)
                if (!entry.Value.Ended && !entry.Value.BackendDone)
                    result.Add(entry.Key);

            return result;
        }

        /// <summary>
        /// The player finished speaking into this turn, also when the backend still has to hear it or already gave up on
        /// the turn.
        /// </summary>
        public void SpeechEnded(string requestId)
        {
            if (TryGet(requestId, out var turn))
                turn.SpeechEnded = true;
        }

        /// <summary>
        /// The player finished speaking into this turn, which may be over by now. A displaced turn still has to be
        /// finished for the backend.
        /// </summary>
        public bool HasSpeechEnded(string requestId) => TryGet(requestId, out var turn) && turn.SpeechEnded;

        /// <summary>The player has not finished speaking into this turn.</summary>
        public bool IsBeingSpokenInto(string requestId) =>
            TryGetOpen(requestId, out var turn) && turn.SpokenByPlayer && !turn.SpeechEnded;

        /// <summary>
        /// The turn in which the player finished a sentence to <paramref name="npcId"/> and has heard no answer yet, or
        /// null.
        /// </summary>
        public string UnansweredSentenceTo(string npcId)
        {
            foreach (var requestId in OpenTurnsOf(npcId))
            {
                var turn = _turns[requestId];
                if (turn.SpokenByPlayer && turn.SpeechEnded && !turn.SoundStarted)
                    return requestId;
            }

            return null;
        }

        /// <summary>
        /// The next turn answers this one too, so its own answer is refused: no sound of it will be heard. The turn
        /// still has to be displaced.
        /// </summary>
        public void WillBeAnsweredByNextTurn(string requestId)
        {
            if (!TryGetOpen(requestId, out var turn))
                return;

            turn.AnsweredByNextTurn = true;
            turn.SoundOver = true;
        }

        /// <summary>Also after the turn has ended, for as long as its messages arrive.</summary>
        public bool IsAnsweredByNextTurn(string requestId) =>
            TryGet(requestId, out var turn) && turn.AnsweredByNextTurn;

        /// <summary>Whether an answer can still come when nobody touches this turn any more.</summary>
        public bool CanFinishByItself(string requestId) =>
            TryGetOpen(requestId, out var turn) &&
            (!turn.SpokenByPlayer || turn.SpeechEnded || turn.ReachedNpc || turn.SoundStarted);

        /// <summary>The NPC has something to react to: the player was understood, or an answer (even empty) came.</summary>
        public void ReachedNpc(string requestId)
        {
            if (TryGetOpen(requestId, out var turn))
                turn.ReachedNpc = true;
        }

        public bool HasReachedNpc(string requestId) => TryGetOpen(requestId, out var turn) && turn.ReachedNpc;

        /// <summary>
        /// The backend gave a sign of life for this turn: a transcript, even an empty one, or sound. From then on
        /// nobody has to give up on it, so a long answer is never cut off.
        /// </summary>
        public void BackendAnswered(string requestId)
        {
            if (TryGetOpen(requestId, out var turn))
                turn.BackendAlive = true;
        }

        public bool IsBackendAlive(string requestId) => TryGetOpen(requestId, out var turn) && turn.BackendAlive;

        /// <summary>The player can hear this turn right now.</summary>
        public bool IsAudible(string requestId) => TryGetOpen(requestId, out var turn) && turn.IsAudible;

        public void SoundStarted(string requestId)
        {
            if (!TryGet(requestId, out var turn))
                return;

            turn.BackendAlive = true;
            turn.SoundStarted = true;
            turn.SoundOver = false;
        }

        /// <summary>The sound of this turn finished, or was cut short.</summary>
        /// <returns>True when this ended the turn; false when it was unknown or already over.</returns>
        public bool SoundEnded(string requestId, bool wasInterrupted)
        {
            if (!TryGet(requestId, out var turn))
                return false;

            turn.SoundStarted = true;
            turn.SoundOver = true;
            return End(turn, turn.BrokenOffFor ?? (wasInterrupted ? TurnEndReason.Interrupted : TurnEndReason.Played));
        }

        /// <summary>
        /// The backend is done with this turn. Ends it when no sound is coming; otherwise the sound does.
        /// Only the first report counts: it is the one that carries the chunk count.
        /// </summary>
        /// <param name="audioChunksSent">Null when the backend did not say; that reads as no sound.</param>
        /// <param name="wasInterrupted">The turn was stopped. Sound that is not playing yet was thrown away.</param>
        /// <param name="npcCanPlay">False when this NPC's audio is shut down, so what arrives is thrown away.</param>
        /// <returns>True when the turn now waits for sound that was sent and is not heard yet.</returns>
        public bool BackendDone(string requestId, int? audioChunksSent, bool wasInterrupted, bool npcCanPlay)
        {
            if (!TryGet(requestId, out var turn) || turn.BackendDone)
                return false;

            turn.BackendDone = true;

            if (turn.SoundStarted)
                return false;

            if (turn.Ended)
            {
                // Ended early, by a new press for example. Without sound this was the last message for it.
                if (audioChunksSent == 0)
                    turn.SoundOver = true;
                return false;
            }

            if (audioChunksSent > 0 && npcCanPlay && !wasInterrupted)
                return true;

            // Over for the player, but only a reported zero proves that no audio message is on its way.
            turn.SoundOver = audioChunksSent == 0;
            End(turn, turn.BrokenOffFor ?? ReasonWithoutSound(turn, wasInterrupted));
            return false;
        }

        /// <summary>The backend is done and promised sound, and nothing has been heard yet.</summary>
        public bool IsWaitingForSound(string requestId) =>
            TryGetOpen(requestId, out var turn) && turn.BackendDone && !turn.SoundStarted;

        /// <summary>
        /// A new line takes the place of this turn. However it ends from here on, it ends as Replaced; ending it
        /// is still up to the caller, who first has to silence the NPC.
        /// </summary>
        public void WillBeReplaced(string requestId)
        {
            if (TryGetOpen(requestId, out var turn))
                turn.BrokenOffFor ??= TurnEndReason.Replaced;
        }

        public bool IsBeingReplaced(string requestId) =>
            TryGetOpen(requestId, out var turn) && turn.BrokenOffFor == TurnEndReason.Replaced;

        /// <summary>
        /// Somebody no longer wants this turn, or it cannot go on. Ends it now when it is silent; a turn that
        /// can be heard ends when its sound stops. The first reason stays.
        /// </summary>
        public void BreakOff(string requestId, TurnEndReason reason)
        {
            if (!TryGetOpen(requestId, out var turn))
                return;

            turn.BrokenOffFor ??= reason;
            if (turn.IsAudible)
                return;

            // A displaced or replaced turn may still be sending: only its messages end that, not this.
            if (reason == TurnEndReason.Displaced || reason == TurnEndReason.Cancelled || reason == TurnEndReason.Replaced)
                End(turn, turn.BrokenOffFor.Value);
            else
                EndUnheard(turn, turn.BrokenOffFor.Value);
        }

        /// <summary>
        /// Whether no message for this turn is needed any more: the backend is done AND the sound is over.
        /// Releasing on either one alone dropped the rest of a running stream (2026-09-08).
        /// </summary>
        public bool IsRoutingSettled(string requestId) =>
            TryGet(requestId, out var turn) && turn.BackendDone && turn.SoundOver;

        /// <summary>
        /// No message for this turn is delivered any more, so nothing has to be remembered beyond its end. An
        /// open turn stays: it still has to end.
        /// </summary>
        public void RoutingStopped(string requestId)
        {
            if (!TryGet(requestId, out var turn))
                return;

            turn.RoutingStopped = true;
            if (turn.Ended)
                _turns.Remove(requestId);
        }

        private static TurnEndReason ReasonWithoutSound(Turn turn, bool wasInterrupted)
        {
            if (wasInterrupted)
                return TurnEndReason.Interrupted;

            // An NPC that speaks first always has the turn. A player turn only reached the NPC when something
            // was understood; otherwise the rules already heard about it as "no speech".
            return turn.ReachedNpc || !turn.SpokenByPlayer ? TurnEndReason.NoVoice : TurnEndReason.NoSpeech;
        }

        private void EndUnheard(Turn turn, TurnEndReason reason)
        {
            turn.SoundOver = true;
            End(turn, reason);
        }

        private bool End(Turn turn, TurnEndReason reason)
        {
            if (turn.Ended)
                return false;

            // Before the event: a handler runs rules, and a rule may start this NPC's next turn at once.
            turn.Ended = true;

            // Never sent, or cut off from its messages: nothing for it can come any more.
            if (!turn.Begun || turn.RoutingStopped)
                _turns.Remove(turn.Session.RequestId);

            Ended?.Invoke(new TurnEnded(turn.Session.RequestId, turn.Session.NpcId, turn.Session.NpcName, reason,
                turn.SoundStarted, turn.SpokenByPlayer, _clock() - turn.OpenedAt));
            return true;
        }

        private bool TryGet(string requestId, out Turn turn)
        {
            turn = null;
            return !string.IsNullOrEmpty(requestId) && _turns.TryGetValue(requestId, out turn);
        }

        private bool TryGetOpen(string requestId, out Turn turn) => TryGet(requestId, out turn) && !turn.Ended;
    }
}
