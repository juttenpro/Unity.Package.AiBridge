using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Tsc.AIBridge.Core;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: every conversation turn ends exactly once, with the reason that really ended it.
    ///
    /// WHY: a rule that asked an NPC to speak waits for that end. Until 5.31.0 four separate places each
    /// decided for themselves that a turn was over, so some ends were missed (the lesson stood still) and some
    /// came twice (a line was skipped). The order of events is the risk, not the single event: the backend
    /// reports done long before the sound is over, and a new turn often starts in between.
    ///
    /// NOT COVERED: whether the orchestrator feeds these events in at the right moment (TurnEndSequenceTests),
    /// and real timing.
    /// </summary>
    [TestFixture]
    public class ConversationTurnsTests
    {
        private const string Marc = "npc-marc";
        private const string Lucius = "npc-lucius";

        private float _now;
        private ConversationTurns _turns;
        private List<TurnEnded> _ended;

        [SetUp]
        public void SetUp()
        {
            _now = 100f;
            _turns = new ConversationTurns(() => _now);
            _ended = new List<TurnEnded>();
            _turns.Ended += _ended.Add;
        }

        [Test]
        public void AnAnswerThatIsHeard_EndsWhenTheSoundStops_NotWhenTheBackendIsDone()
        {
            BeginNpcLine("a", Marc);
            _turns.SoundStarted("a");
            _turns.BackendDone("a", 12, false, true);

            Assert.IsEmpty(_ended, "The backend is done about 200 ms after the first sound; the NPC is still talking.");
            Assert.AreEqual("a", _turns.TurnHolding(Marc), "An NPC that is talking is busy.");

            _now += 7f;
            Assert.IsTrue(_turns.SoundEnded("a", false));

            AssertEndedOnce("a", TurnEndReason.Played);
            Assert.IsTrue(_ended[0].WasHeard);
            Assert.AreEqual(7f, _ended[0].DurationSeconds, 0.001f);
            Assert.IsNull(_turns.TurnHolding(Marc));
        }

        [Test]
        public void SoundThatStartsAfterTheBackendIsDone_StillDecidesTheEnd()
        {
            BeginNpcLine("a", Marc);

            Assert.IsTrue(_turns.BackendDone("a", 12, false, true), "Sound was sent and nothing was heard yet: keep watch.");
            Assert.IsTrue(_turns.IsWaitingForSound("a"));

            _turns.SoundStarted("a");
            Assert.IsFalse(_turns.IsWaitingForSound("a"));

            _turns.SoundEnded("a", false);
            AssertEndedOnce("a", TurnEndReason.Played);
        }

        [Test]
        public void SoundThatIsCutShort_EndsAsInterrupted()
        {
            BeginNpcLine("a", Marc);
            _turns.SoundStarted("a");
            _turns.SoundEnded("a", true);

            AssertEndedOnce("a", TurnEndReason.Interrupted);
        }

        // The backend's chunk count is optional: null must never look like "sound is coming", or the NPC hangs.
        [TestCase(0)]
        [TestCase(null)]
        public void AnNpcLineWithoutSound_EndsAsNoVoice(int? chunks)
        {
            BeginNpcLine("a", Marc);

            Assert.IsFalse(_turns.BackendDone("a", chunks, false, true));

            AssertEndedOnce("a", TurnEndReason.NoVoice);
            Assert.IsFalse(_ended[0].WasHeard);
        }

        [Test]
        public void SoundForAnNpcWhoseAudioIsShutDown_IsNotWaitedFor()
        {
            BeginNpcLine("a", Marc);
            _turns.BackendDone("a", 12, false, npcCanPlay: false);

            AssertEndedOnce("a", TurnEndReason.NoVoice);
        }

        [Test]
        public void APlayerTurnTheNpcReactedTo_EndsAsNoVoice_AndOneWithoutSpeechAsNoSpeech()
        {
            BeginPlayerTurn("understood", Marc);
            _turns.ReachedNpc("understood");
            _turns.BackendDone("understood", 0, false, true);

            BeginPlayerTurn("silence", Lucius);
            _turns.BackendDone("silence", 0, false, true);

            Assert.AreEqual(TurnEndReason.NoVoice, ReasonOf("understood"),
                "The player was understood, so the rules wait for the NPC's reaction to end.");
            Assert.AreEqual(TurnEndReason.NoSpeech, ReasonOf("silence"),
                "Nothing was understood: the rules already get 'no speech' and must not also hear a reaction end.");
        }

        [Test]
        public void ATurnStoppedBeforeItsSoundWasHeard_EndsAsInterrupted_ThoughSoundWasSent()
        {
            BeginNpcLine("a", Marc);
            _turns.BackendDone("a", 12, wasInterrupted: true, true);

            AssertEndedOnce("a", TurnEndReason.Interrupted);
        }

        [Test]
        public void ReplacingALineThatCanBeHeard_EndsItWhenItsSoundStops_WithTheReasonItWasBrokenOffFor()
        {
            BeginNpcLine("a", Marc);
            _turns.SoundStarted("a");

            _turns.BreakOff("a", TurnEndReason.Replaced);
            Assert.IsEmpty(_ended, "It can still be heard for a moment, so it is not over.");

            _turns.SoundEnded("a", true);
            AssertEndedOnce("a", TurnEndReason.Replaced);
            Assert.IsTrue(_ended[0].WasHeard);
        }

        [TestCase(TurnEndReason.Replaced)]
        [TestCase(TurnEndReason.Displaced)]
        [TestCase(TurnEndReason.Cancelled)]
        [TestCase(TurnEndReason.Failed)]
        [TestCase(TurnEndReason.NoSpeech)]
        public void BreakingOffASilentTurn_EndsItAtOnce(TurnEndReason reason)
        {
            BeginNpcLine("a", Marc);
            _turns.BreakOff("a", reason);

            AssertEndedOnce("a", reason);
            Assert.IsNull(_turns.TurnHolding(Marc));
        }

        [Test]
        public void TheFirstReasonStays()
        {
            BeginNpcLine("a", Marc);
            _turns.SoundStarted("a");
            _turns.BreakOff("a", TurnEndReason.Interrupted);
            _turns.BreakOff("a", TurnEndReason.Failed);
            _turns.SoundEnded("a", false);

            AssertEndedOnce("a", TurnEndReason.Interrupted);
        }

        /// <summary>
        /// Every order in which the four things that end a turn can be reported. Whatever comes first, and
        /// however many follow, the rule that waits must be released once: never zero times, never twice.
        /// </summary>
        [Test]
        public void EveryOrderOfEnds_EndsTheTurnExactlyOnce()
        {
            var steps = new System.Action<string>[]
            {
                id => _turns.SoundStarted(id),
                id => _turns.SoundEnded(id, false),
                id => _turns.BackendDone(id, 3, false, true),
                id => _turns.BreakOff(id, TurnEndReason.Failed),
                id => _turns.BreakOff(id, TurnEndReason.Replaced)
            };

            var number = 0;
            foreach (var order in Permutations(Enumerable.Range(0, steps.Length).ToList()))
            {
                var id = "turn-" + number++;
                _ended.Clear();
                BeginNpcLine(id, "npc-" + id);

                foreach (var step in order)
                    steps[step](id);
                // The sound may have started last; it always stops at some point.
                _turns.SoundEnded(id, false);

                Assert.AreEqual(1, _ended.Count,
                    $"Order {string.Join(",", order)}: the turn ended {_ended.Count} times. Zero leaves the lesson " +
                    "waiting for ever, two makes it skip a line.");
            }

            Assert.AreEqual(120, number, "precondition: every order was tried");
        }

        [Test]
        public void TheEndOfOneTurnLeavesTheOthersOpen()
        {
            BeginNpcLine("marc", Marc);
            BeginNpcLine("lucius", Lucius);
            _turns.SoundStarted("marc");
            _turns.SoundEnded("marc", false);

            Assert.IsNull(_turns.TurnHolding(Marc));
            Assert.AreEqual("lucius", _turns.TurnHolding(Lucius));
        }

        [Test]
        public void AnUnknownOrMissingTurn_EndsNothing()
        {
            BeginNpcLine("a", Marc);

            Assert.IsFalse(_turns.SoundEnded(null, false), "A scripted clip belongs to no turn.");
            Assert.IsFalse(_turns.SoundEnded("other", false));
            _turns.BreakOff(null, TurnEndReason.Failed);
            _turns.BackendDone(string.Empty, 0, false, true);

            Assert.IsEmpty(_ended);
            Assert.AreEqual("a", _turns.TurnHolding(Marc));
        }

        [Test]
        public void ATurnThatWaitsToBeSent_KeepsItsNpcBusy_ButDoesNotStopAnotherFromBeingSent()
        {
            _turns.Queue(Session("waiting", Marc), spokenByPlayer: false);

            CollectionAssert.AreEqual(new[] { "waiting" }, _turns.OpenTurnsOf(Marc),
                "Marc is about to speak. A line that looks free here is refused a frame later.");
            Assert.IsNull(_turns.TurnHolding(Marc), "Two waiting lines would otherwise refuse each other.");
            CollectionAssert.AreEqual(new[] { "waiting" }, _turns.TurnsNeedingBackend());

            _turns.BreakOff("waiting", TurnEndReason.Failed);
            AssertEndedOnce("waiting", TurnEndReason.Failed);
        }

        [Test]
        public void WhenTheEndIsReported_TheNpcIsAlreadyFree_SoTheNextLineCanStartFromIt()
        {
            BeginNpcLine("a", Marc);
            string holdingDuringEvent = "not called";
            _turns.Ended += turn =>
            {
                holdingDuringEvent = _turns.TurnHolding(Marc);
                if (turn.RequestId == "a")
                    BeginNpcLine("b", Marc);
            };

            _turns.SoundEnded("a", false);

            Assert.IsNull(holdingDuringEvent, "A chained line starts inside this event and was refused while the old one still counted.");
            Assert.AreEqual("b", _turns.TurnHolding(Marc));
        }

        [Test]
        public void ATurnStillBeingSpokenInto_CannotFinishByItself()
        {
            BeginPlayerTurn("speaking", Marc);
            Assert.IsFalse(_turns.CanFinishByItself("speaking"),
                "The microphone left this turn, so no answer can ever come: it must be ended, not left open.");

            _turns.SpeechEnded("speaking");
            Assert.IsTrue(_turns.CanFinishByItself("speaking"));

            BeginNpcLine("npc", Lucius);
            Assert.IsTrue(_turns.CanFinishByItself("npc"));
        }

        [Test]
        public void MessagesAreNeeded_UntilBackendAndSoundAreBothOver()
        {
            BeginNpcLine("a", Marc);
            _turns.SoundStarted("a");
            _turns.BackendDone("a", 5, false, true);
            Assert.IsFalse(_turns.IsRoutingSettled("a"), "The rest of the sound still has to arrive.");

            _turns.SoundEnded("a", false);
            Assert.IsTrue(_turns.IsRoutingSettled("a"));

            BeginNpcLine("b", Lucius);
            _turns.SoundStarted("b");
            _turns.SoundEnded("b", false);
            Assert.IsFalse(_turns.IsRoutingSettled("b"), "The backend may still be sending.");
        }

        /// <summary>
        /// WHY: ten quick presses are ten turns, and nine of them end with "no sound". Each stayed behind with its
        /// message routing for the rest of the lesson.
        /// </summary>
        [Test]
        public void ADisplacedTurnWithoutSound_NeedsNoMoreMessages_OnceTheBackendIsDone()
        {
            BeginPlayerTurn("a", Marc);
            _turns.BreakOff("a", TurnEndReason.Displaced);
            Assert.IsFalse(_turns.IsRoutingSettled("a"), "precondition: its messages still come");

            _turns.BackendDone("a", 0, false, true);

            Assert.IsTrue(_turns.IsRoutingSettled("a"));
        }

        [Test]
        public void ADisplacedTurn_KeepsNeedingItsMessages()
        {
            BeginPlayerTurn("old", Marc);
            _turns.BreakOff("old", TurnEndReason.Displaced);
            _turns.BackendDone("old", 5, false, true);

            Assert.IsFalse(_turns.IsRoutingSettled("old"),
                "The backend was not told to stop. Its sound still arrives and needs somewhere to go.");
        }

        private void AssertEndedOnce(string requestId, TurnEndReason reason)
        {
            Assert.AreEqual(1, _ended.Count(t => t.RequestId == requestId), $"{requestId} must end exactly once.");
            Assert.AreEqual(reason, ReasonOf(requestId));
            Assert.IsFalse(_turns.IsOpen(requestId));
        }

        private TurnEndReason ReasonOf(string requestId) => _ended.Single(t => t.RequestId == requestId).Reason;

        private void BeginNpcLine(string requestId, string npcId) => _turns.Begin(Session(requestId, npcId), false);

        private void BeginPlayerTurn(string requestId, string npcId) => _turns.Begin(Session(requestId, npcId), true);

        // Name and id differ on purpose: in a lesson they do, and mixing them up made every NPC look idle.
        private static ConversationSession Session(string requestId, string npcId) =>
            new ConversationSession("Name of " + npcId, requestId, npcId);

        private static IEnumerable<List<int>> Permutations(List<int> items)
        {
            if (items.Count <= 1)
            {
                yield return new List<int>(items);
                yield break;
            }

            for (var i = 0; i < items.Count; i++)
            {
                var rest = new List<int>(items);
                rest.RemoveAt(i);
                foreach (var tail in Permutations(rest))
                {
                    tail.Insert(0, items[i]);
                    yield return tail;
                }
            }
        }
    }
}
