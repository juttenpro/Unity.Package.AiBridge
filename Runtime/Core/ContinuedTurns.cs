using System;
using System.Collections.Generic;
using System.Linq;

namespace Tsc.AIBridge.Core
{
    /// <summary>
    /// Decides whether a new sentence continues the previous one: the player said more before hearing the answer. The
    /// new turn then answers everything they said, and the old one only delivers its text.
    /// </summary>
    internal sealed class ContinuedTurns
    {
        private readonly ConversationTurns _turns;

        // Per turn: what it continues.
        private readonly Dictionary<string, Continuation> _continuations = new Dictionary<string, Continuation>();

        // Per NPC: what a turn continued that was broken off itself. Its sentence is dropped, the ones before it are not.
        // Until the next turn of that NPC has ended. A scripted clip is no turn, so that does not count.
        private readonly Dictionary<string, Continuation> _leftBehind = new Dictionary<string, Continuation>();

        public ContinuedTurns(ConversationTurns turns)
        {
            _turns = turns ?? throw new ArgumentNullException(nameof(turns));
            _turns.Ended += OnTurnEnded;
        }

        /// <summary>
        /// The last finished sentence to <paramref name="npcId"/> that the player has heard no answer to, or null. An
        /// NPC that is about to say something else does not owe that answer any more.
        /// </summary>
        public string UnansweredSentenceTo(string npcId) =>
            _turns.UnansweredSentenceTo(npcId) ?? LeftBehindWith(npcId)?.RequestId;

        /// <summary>
        /// Ask this before the new turn takes over. From here on the answer to the previous turn is no longer wanted.
        /// </summary>
        /// <returns>Null when the new turn stands on its own.</returns>
        public Continuation Continue(string requestId, string npcId)
        {
            var previous = _turns.UnansweredSentenceTo(npcId);
            if (previous == null)
            {
                var leftBehind = LeftBehindWith(npcId);
                return leftBehind == null ? null : Continue(requestId, leftBehind.RequestId, leftBehind.WithoutText);
            }

            // The previous turn may itself continue another, whose text may still be missing too.
            var withoutText = _continuations.TryGetValue(previous, out var before)
                ? new List<string>(before.WithoutText)
                : new List<string>();
            if (!_turns.HasReachedNpc(previous))
                withoutText.Add(previous);

            _turns.WillBeAnsweredByNextTurn(previous);
            return Continue(requestId, previous, withoutText);
        }

        /// <summary>The text of this turn is known, or it has none.</summary>
        public void TextSettled(string requestId)
        {
            foreach (var continuation in _continuations.Values)
                continuation.WithoutText.Remove(requestId);
            foreach (var continuation in _leftBehind.Values)
                continuation.WithoutText.Remove(requestId);
        }

        /// <summary>Nothing was said in this turn, nor before it: there is nothing to answer.</summary>
        public void NothingToAnswer(string requestId)
        {
            TextSettled(requestId);
            RemoveWhatContinues(requestId, _continuations);
            RemoveWhatContinues(requestId, _leftBehind);
        }

        private static void RemoveWhatContinues(string requestId, Dictionary<string, Continuation> continuations)
        {
            foreach (var key in continuations.Where(entry => entry.Value.RequestId == requestId).Select(entry => entry.Key).ToList())
                continuations.Remove(key);
        }

        private Continuation Continue(string requestId, string previous, IEnumerable<string> withoutText) =>
            _continuations[requestId] = new Continuation(previous, withoutText);

        private Continuation LeftBehindWith(string npcId) =>
            !string.IsNullOrEmpty(npcId) && _leftBehind.TryGetValue(npcId, out var continuation) &&
            _turns.OpenTurnsOf(npcId).Count == 0 ? continuation : null;

        private void OnTurnEnded(TurnEnded turn)
        {
            if (string.IsNullOrEmpty(turn.NpcId))
                return; // it cannot be told whose turn this was, so nothing continues it either

            var isBrokenOff = turn.Reason == TurnEndReason.Cancelled;
            if (_continuations.Remove(turn.RequestId, out var continuation) && isBrokenOff)
                _leftBehind[turn.NpcId] = continuation;
            else if (!isBrokenOff)
                _leftBehind.Remove(turn.NpcId);
        }
    }

    /// <summary>What a turn continues.</summary>
    internal sealed class Continuation
    {
        public Continuation(string requestId, IEnumerable<string> withoutText)
        {
            RequestId = requestId;
            WithoutText = new List<string>(withoutText);
            SentencesNotInMessages = WithoutText.ToArray();
        }

        /// <summary>The turn that is continued.</summary>
        public string RequestId { get; }

        /// <summary>The unanswered turns whose text has not arrived. Shrinks when one comes in.</summary>
        public List<string> WithoutText { get; }

        /// <summary>
        /// The same, but as it was at the start of the turn: the server has to add these. So write the messages right
        /// when the turn starts. A text that arrives in between is in neither.
        /// </summary>
        public IReadOnlyList<string> SentencesNotInMessages { get; }
    }
}
