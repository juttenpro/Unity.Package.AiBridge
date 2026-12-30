using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.Messages;
using Tsc.AIBridge.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;

namespace Tsc.AIBridge.Tests.Runtime
{
    /// <summary>
    /// BUSINESS REQUIREMENT: whatever the player says is heard, also when the server was slow to answer the first
    /// time. The server hears the sound of a sentence first and only then that the sentence is over.
    ///
    /// WHY: sound is held until the server confirms the turn, but "the player finished" did not wait along. Letting go
    /// before the confirmation told the server about a sentence without sound. It closed the turn as an empty press
    /// and threw the sound away, so the NPC did not react to what the player had said.
    ///
    /// Also when something new is said to the same NPC before that: both sentences are sent, each in its own turn, and
    /// the second turn continues the first (see OneAnswerForTwoSentencesTests).
    ///
    /// NOT COVERED: real sound, a real connection, and what the server does with the messages.
    /// </summary>
    [TestFixture]
    public class SpeechEndWaitsForSoundTests : PlayerSpeechTestBase
    {
        [UnityTest]
        public IEnumerator LettingGoBeforeTheServerIsReady_SendsTheSoundFirst([Values] TalkButton button)
        {
            yield return SpeakTo("a", button, serverIsReady: false);
            Say(7);
            Release(button);
            yield return new WaitForSeconds(1f);
            AssertServerHeard("The server heard that the sentence was over before it heard the sentence.", "start a");

            _npc.ServerIsReady();
            yield return AFewFrames();

            AssertServerHeard("The NPC does not react to what the player said.",
                "start a", "sound 7", "speech a", "audio a");
            AssertEnds("Its answer is still to come.");
        }

        [UnityTest]
        public IEnumerator LettingGoInTheSameFrameAsTheServerIsReady_EndsTheSentenceOnce([Values] bool readyFirst)
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            if (readyFirst)
                _npc.ServerIsReady();
            Release(TalkButton.Screen);
            if (!readyFirst)
                _npc.ServerIsReady();
            yield return AFewFrames();

            AssertServerHeard("The end must come once, behind the sound.", "start a", "sound 7", "speech a", "audio a");
        }

        [UnityTest]
        public IEnumerator WhenTheServerNeverConfirms_TheSentenceStillGoesOutInOrder()
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);

            yield return new WaitForSeconds(6f);

            AssertServerHeard("After five seconds of waiting the sentence was lost after all.",
                "start a", "sound 7", "speech a", "audio a");
        }

        [UnityTest]
        public IEnumerator PausingWhileTheEndWaits_KeepsTheSentence()
        {
            yield return SpeakTo("a", TalkButton.Headset, serverIsReady: false);
            Say(7);
            Release(TalkButton.Headset); // the recording still runs on for the last word

            _orchestrator.HandlePauseStateChange(true, "test");
            _npc.ServerIsReady();
            yield return AFewFrames();

            AssertServerHeard("The player had finished, and the sentence was lost.",
                "start a", "sound 7", "speech a", "audio a");
            CollectionAssert.IsEmpty(_socket.Cancelled);
        }

        /// <summary>WHY: a pause that drops a loose press also closed the way for the sentence before it.</summary>
        [UnityTest]
        public IEnumerator PausingDuringALoosePress_KeepsTheSentenceBeforeIt()
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            Say(9);

            _orchestrator.HandlePauseStateChange(true, "test");
            _npc.ServerIsReady();
            yield return AFewFrames();

            AssertServerHeard("The player had finished that sentence, and it was lost.",
                "start a", "sound 7", "speech a", "audio a");
        }

        /// <summary>The other side of the tests above: the wait must not cost anything when the server is ready.</summary>
        [UnityTest]
        public IEnumerator LettingGoAfterTheServerIsReady_EndsTheSentenceAtOnce()
        {
            yield return SpeakTo("a", TalkButton.Screen);
            Say(7);

            Release(TalkButton.Screen);

            AssertServerHeard("Every answer comes later than it could.", "start a", "sound 7", "speech a", "audio a");
        }

        [UnityTest]
        public IEnumerator CancellingWhileTheEndWaits_SendsNothingAnymore()
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);

            _orchestrator.CancelCurrentSession("turned to another NPC");
            _npc.ServerIsReady();
            yield return new WaitForSeconds(1f);

            AssertServerHeard("The server no longer knows this turn and answers with an error.", "start a");
            CollectionAssert.AreEqual(new[] { "a" }, _socket.Cancelled);
            AssertEnds("One sentence, one end.", ("a", TurnEndReason.Cancelled));
        }

        /// <summary>
        /// WHY: the confirmation of the first turn sent the beginning of the second sentence to it. Each turn gets its own
        /// sound; the second one continues the first, so there is one answer.
        /// </summary>
        [UnityTest]
        public IEnumerator TalkingAgainBeforeTheServerIsReady_KeepsTheTwoSentencesApart()
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            Ask("b");
            Say(8);

            _npc.ServerIsReady();
            yield return AFewFrames();
            AssertServerHeard("The first sentence was lost, or got the sound of the second.",
                "start a", "sound 7", "speech a", "audio a", "start b");

            _npc.ServerIsReady();
            yield return AFewFrames();
            Release(TalkButton.Screen);
            AssertServerHeard("The second sentence did not arrive in one piece.",
                "start a", "sound 7", "speech a", "audio a", "start b", "sound 8", "speech b", "audio b");
            Assert.AreEqual("a", _socket.LastStart.ContinuesRequestId, "The NPC gives two answers through each other.");
        }

        [UnityTest]
        public IEnumerator TwoFinishedSentencesBeforeTheServerIsReady_GetOneAnswer()
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            Ask("b");
            Say(8);
            Release(TalkButton.Screen);

            _npc.ServerIsReady();
            yield return AFewFrames();
            _npc.ServerIsReady();
            yield return AFewFrames();

            AssertServerHeard("The first sentence was lost, or the second went to the first turn.",
                "start a", "sound 7", "speech a", "audio a", "start b", "sound 8", "speech b", "audio b");
            Assert.AreEqual("a", _socket.LastStart.ContinuesRequestId, "The NPC gives two answers through each other.");
        }

        /// <summary>WHY: the rules can ask for a turn again without a new press. The sound then belongs to the newest one only.</summary>
        [UnityTest]
        public IEnumerator ATurnAskedForAgain_LeavesNoSoundInTheWrongTurn([Values] bool sentenceWasFinished)
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            if (sentenceWasFinished)
                Release(TalkButton.Screen);
            Ask("b");

            _npc.ServerIsReady();
            yield return AFewFrames();
            _npc.ServerIsReady();
            yield return AFewFrames();

            AssertServerHeard("The server heard the sentence twice, or in the wrong turn.", sentenceWasFinished
                ? new[] { "start a", "sound 7", "speech a", "audio a", "start b" }
                : new[] { "start a", "start b", "sound 7" });
        }

        /// <summary>WHY: the rules first wait whether the player means a press. The microphone still has the old turn then.</summary>
        [UnityTest]
        public IEnumerator APressThatIsNoTurnYet_KeepsItsSoundToItself()
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            Say(8);

            _npc.ServerIsReady();
            yield return AFewFrames();
            AssertServerHeard("The first sentence was lost, or got the sound of the new press.", "start a", "sound 7", "speech a", "audio a");

            Ask("b");
            yield return AFewFrames();
            _npc.ServerIsReady();
            yield return AFewFrames();
            AssertServerHeard("The start of the new sentence is missing.",
                "start a", "sound 7", "speech a", "audio a", "start b", "sound 8");
        }

        /// <summary>
        /// WHY: a tap or a cough that is over before the server is ready left its sound behind, and that was sent as if it
        /// were the first sentence, which was gone.
        /// </summary>
        [UnityTest]
        public IEnumerator ATapBeforeTheServerIsReady_LeavesTheSentenceWhole([Values] bool tapBecomesATurn)
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            Say(9);
            Release(TalkButton.Screen);
            if (tapBecomesATurn)
                Ask("b");

            _npc.ServerIsReady();
            yield return AFewFrames();
            if (!tapBecomesATurn)
            {
                AssertServerHeard("The NPC heard the tap instead of the sentence.", "start a", "sound 7", "speech a", "audio a");
                yield break;
            }

            _npc.ServerIsReady();
            yield return AFewFrames();
            AssertServerHeard("The sentence was lost, or the tap went to its turn.",
                "start a", "sound 7", "speech a", "audio a", "start b", "sound 9");
        }

        /// <summary>WHY: an open microphone starts a recording at every noise, so there the test above is a normal day.</summary>
        [UnityTest]
        public IEnumerator OpenMicrophone_ACoughBeforeTheServerIsReady_LeavesTheSentenceWhole()
        {
            _speechInput.SetVoiceActivationSilenceTimeout(0.3f);
            yield return null;
            Hear(voice: true);
            Ask("a");
            Say(7);
            yield return new WaitForSeconds(0.5f);
            Hear(voice: false);
            Assert.AreEqual(1, _recordingsStopped, "precondition: silence ended the sentence");
            Hear(voice: true);
            Say(9);
            yield return new WaitForSeconds(0.5f);
            Hear(voice: false);
            Assert.AreEqual(2, _recordingsStopped, "precondition: the cough was a recording of its own");

            _npc.ServerIsReady();
            yield return AFewFrames();

            AssertServerHeard("The patient hears no answer: the server got a cough instead of the sentence.",
                "start a", "sound 7", "speech a", "audio a");
        }

        /// <summary>WHY: the server gave up on the sentence while it was spoken. Letting go of it, and of every press after it, handed it in again.</summary>
        [UnityTest]
        public IEnumerator ATurnThatEndedWhileThePlayerSpoke_IsHandedInOnce()
        {
            yield return SpeakTo("a", TalkButton.Screen);
            _orchestrator.RaiseSttFailed(new NoTranscriptMessage { RequestId = "a" });
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            Release(TalkButton.Screen);
            yield return AFewFrames();

            CollectionAssert.AreEqual(new[] { "speech a", "audio a" }, _socket.Finished, "Handed in twice.");
        }

        /// <summary>
        /// WHY: the end is two messages with a wait in between. The queue goes on in that wait, so the next turn may
        /// start there, and the second message must still be about the first turn.
        /// </summary>
        [UnityTest]
        public IEnumerator TalkingAgainWhileTheEndIsBeingSent_EndsTheRightTurn()
        {
            var sending = new TaskCompletionSource<bool>();
            _socket.SendingEndOfSpeech = sending.Task;
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);
            _npc.ServerIsReady();
            yield return AFewFrames();

            Press(TalkButton.Screen);
            Ask("b");
            Say(8);
            yield return AFewFrames();
            sending.SetResult(true);
            yield return AFewFrames();

            AssertServerHeard("The end was sent for the sentence the player is still speaking.",
                "start a", "sound 7", "speech a", "start b", "audio a");
        }

        [UnityTest]
        public IEnumerator TurningAwayWhileTheEndWaits_EndsTheTurnThatWasLeft()
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);
            _orchestrator.CancelCurrentSession("turned to another NPC", cancelBackendAnswer: false);
            Press(TalkButton.Screen);
            Ask("b", npcId: "npc-esra");
            Say(8);
            AssertServerHeard("The end went out before the server knew the turn.", "start a");

            _npc.ServerIsReady();
            yield return AFewFrames();

            AssertServerHeard("The player asked for this answer to finish, and it is about a sentence nobody heard.",
                "start a", "sound 7", "speech a", "audio a", "start b");
        }

        /// <summary>
        /// WHY: turning away ends the recording, also in the half second it runs on for the last word. The sound so far
        /// was thrown away first, so only the tail of the sentence was handed in.
        /// </summary>
        [UnityTest]
        public IEnumerator TurningAwayDuringTheLastWord_HandsInTheWholeSentence()
        {
            yield return SpeakTo("a", TalkButton.Headset, serverIsReady: false);
            Say(7);
            Release(TalkButton.Headset);
            Assert.AreEqual(0, _recordingsStopped, "precondition: the recording runs on for the last word");
            _orchestrator.CancelCurrentSession("turned to another NPC", cancelBackendAnswer: false);

            _npc.ServerIsReady();
            yield return AFewFrames();

            AssertServerHeard("The NPC answers a sentence without its beginning.", "start a", "sound 7", "speech a", "audio a");
        }

        /// <summary>WHY: with the headset's button held the recording runs on, and what was said to the first NPC must not reach the second.</summary>
        [UnityTest]
        public IEnumerator TurningAwayWhileStillSpeaking_LeavesTheOldSoundBehind()
        {
            yield return SpeakTo("a", TalkButton.Headset, serverIsReady: false);
            Say(7);
            _orchestrator.CancelCurrentSession("turned to another NPC", cancelBackendAnswer: false);
            Ask("b", npcId: "npc-esra");
            Say(8);
            _npc.ServerIsReady();
            yield return AFewFrames();
            _npc.ServerIsReady();
            yield return AFewFrames();

            CollectionAssert.DoesNotContain(_socket.Sent, "sound 7", "The second NPC hears what was said to the first.");
            CollectionAssert.Contains(_socket.Sent, "sound 8");
        }

        /// <summary>WHY: a press while the NPC thinks is no turn yet, and letting go of it ended the previous sentence again.</summary>
        [UnityTest]
        public IEnumerator APressWhileTheNpcThinks_DoesNotEndThePreviousSentenceAgain()
        {
            yield return SpeakTo("a", TalkButton.Screen);
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            Release(TalkButton.Screen);
            yield return AFewFrames();

            CollectionAssert.AreEqual(new[] { "speech a", "audio a" }, _socket.Finished, "Handed in twice.");
        }

        /// <summary>
        /// WHY: the first press after a lost connection makes a new one. Letting go in that time was taken for a
        /// connection that is gone, and the sentence was thrown away while the connection was coming up.
        /// </summary>
        [UnityTest]
        public IEnumerator LettingGoWhileTheConnectionIsBeingMade_KeepsTheSentence()
        {
            var connecting = new TaskCompletionSource<bool>();
            _socket.Connected = false;
            _socket.Starting = connecting.Task;
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);
            yield return AFewFrames();

            _socket.Connected = true;
            connecting.SetResult(true);
            yield return AFewFrames();
            _npc.ServerIsReady();
            yield return AFewFrames();

            Assert.AreEqual(0, _noSpeechReports, "The rules say 'I did not hear you' to a player who was heard.");
            AssertServerHeard("The sentence was thrown away.", "start a", "sound 7", "speech a", "audio a");
        }

        [UnityTest]
        public IEnumerator WhenTheTurnCannotBeStarted_AWaitingEndIsDropped()
        {
            var connecting = new TaskCompletionSource<bool>();
            _socket.Starting = connecting.Task;
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);

            LogAssert.Expect(LogType.Error, new Regex("Failed to send SessionStart: no route"));
            connecting.SetException(new InvalidOperationException("no route"));
            yield return new WaitForSeconds(1f);

            AssertServerHeard("The server does not know this turn.", "start a");
            Assert.AreEqual(1, _noSpeechReports, "The rules keep waiting for an answer.");
            AssertEnds("The NPC stays silent for ever.", ("a", TurnEndReason.Failed));
        }

        /// <summary>
        /// WHY: the socket can close while the start is on its way, and then the sending is cancelled instead of failed.
        /// That was taken for a start that arrived.
        /// </summary>
        [UnityTest]
        public IEnumerator WhenTheStartIsCancelledOnTheWay_ItsSoundStaysOutOfTheNextSentence()
        {
            var connecting = new TaskCompletionSource<bool>();
            _socket.Starting = connecting.Task;
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);

            LogAssert.Expect(LogType.Error, new Regex("Failed to send SessionStart"));
            _socket.Connected = false;
            connecting.SetCanceled();
            yield return new WaitForSeconds(1f);
            AssertEnds("The NPC keeps waiting for a sentence that never arrived.", ("a", TurnEndReason.Failed));
            Assert.AreEqual(1, _noSpeechReports, "The rules keep waiting for an answer.");

            _socket.Connected = true;
            _socket.Starting = Task.CompletedTask;
            yield return SpeakTo("b", TalkButton.Screen);
            Say(8);
            AssertServerHeard("The lost sentence ended up in the next one.", "start a", "start b", "sound 8");
        }

        [UnityTest]
        public IEnumerator WhenTheConnectionDropsWhileAnEndWaits_TheNextSentenceStartsClean([Values] bool noticed)
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);

            if (noticed)
                _socket.Drop();
            else
            {
                LogAssert.Expect(LogType.Error, new Regex("Connection lost|Cannot send"));
                _socket.Connected = false;
            }
            yield return new WaitForSeconds(6f);
            AssertServerHeard("There is no connection.", "start a");
            Assert.AreEqual(1, _noSpeechReports, "The rules hear once that the sentence was lost.");
            AssertEnds("One sentence, one end.", ("a", TurnEndReason.Failed));

            _socket.Connected = true;
            yield return SpeakTo("b", TalkButton.Screen);
            Say(8);
            AssertServerHeard("The lost sentence ended up in the next one.", "start a", "start b", "sound 8");
        }

        /// <summary>
        /// WHY: the connection can drop while an end waits, and by then the player may be speaking the next sentence.
        /// That one must not end because of the first, and the player is not told about a sentence that was left behind.
        /// </summary>
        [UnityTest]
        public IEnumerator AnEndThatCannotBeSentAnymore_LeavesTheNextSentenceAlone()
        {
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            Say(7);
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            Ask("b");
            _socket.Connected = false;

            var errors = new List<string>();
            void Remember(string text, string stack, LogType type) { if (type == LogType.Error) errors.Add(text); }
            Application.logMessageReceived += Remember;
            _npc.ServerIsReady();
            yield return null;
            yield return null;
            Application.logMessageReceived -= Remember;

            CollectionAssert.IsEmpty(errors, "'Connection lost' about a sentence the player already left behind.");
            Assert.AreEqual(0, _noSpeechReports, "The rules say 'I did not hear you' while the player is speaking.");
            AssertEnds("The sentence the player is speaking was ended.", ("a", TurnEndReason.Displaced));
        }

        /// <summary>
        /// WHY: sound spoken into a dead connection is kept for when it comes back. The turn is given up on when the
        /// client notices, but its sound stayed and went out in front of the next sentence.
        /// </summary>
        [UnityTest]
        public IEnumerator SoundOfASentenceThatWasCutOff_StaysOutOfTheNextOne()
        {
            yield return SpeakTo("a", TalkButton.Screen);
            _socket.Connected = false;
            Say(7);
            _socket.Drop();
            Release(TalkButton.Screen);

            _socket.Connected = true;
            yield return SpeakTo("b", TalkButton.Screen);
            Say(8);

            AssertServerHeard("The NPC hears the end of the previous sentence first.", "start a", "start b", "sound 8");
        }

        /// <summary>WHY: a turn that is left before it was even started gets no end at all, so only the watch can end it.</summary>
        [UnityTest]
        public IEnumerator ATurnThatIsNeverStarted_IsStillWatched()
        {
            SetField("turnFirstSignalTimeoutSeconds", 1f);
            yield return null;
            Press(TalkButton.Screen);
            Ask("a");
            Release(TalkButton.Screen);
            _orchestrator.CancelCurrentSession("turned to another NPC", cancelBackendAnswer: false);
            LogAssert.Expect(LogType.Warning, new Regex("No backend response for turn a"));

            yield return new WaitForSeconds(4f);

            AssertServerHeard("The server does not know this turn.");
            AssertEnds("The NPC stays busy for the rest of the scene.", ("a", TurnEndReason.Failed));
        }

        /// <summary>WHY: the player waits from the moment they let go. Measured from later on, a slow start looks fast.</summary>
        [UnityTest]
        public IEnumerator TheWaitForTheServer_CountsAsWaitingForTheAnswer()
        {
            long? perceived = null;
            yield return SpeakTo("a", TalkButton.Screen, serverIsReady: false);
            var tracker = LatencyTrackerOf(_npc);
            tracker.OnLatencyStatsUpdated += stats => perceived = stats.LastEndToEndLatency;
            Release(TalkButton.Screen);
            var until = DateTime.UtcNow.AddMilliseconds(400); // the measurement runs on real time
            yield return new WaitUntil(() => DateTime.UtcNow > until);

            _npc.ServerIsReady();
            yield return AFewFrames();
            tracker.MarkPlaybackStart();
            tracker.MarkLlmComplete("");
            tracker.UpdateTtsLatency(100, "");
            tracker.MarkActualAudioOutput();

            Assert.IsNotNull(perceived, "Nothing was measured.");
            Assert.GreaterOrEqual(perceived.Value, 400, "The wait for the server is missing from the measured answer time.");
        }

        // --- helpers --------------------------------------------------------------------------------

        private void AssertServerHeard(string because, params string[] expected) =>
            CollectionAssert.AreEqual(expected, _socket.Sent.ToArray(), because + " It heard: " + string.Join(", ", _socket.Sent));

        private static LatencyTracker LatencyTrackerOf(StandInNpc npc)
        {
            var field = typeof(ConversationMetadataHandler).GetField("_latencyTracker", PrivateInstance);
            Assert.IsNotNull(field, "_latencyTracker not found on ConversationMetadataHandler");
            return (LatencyTracker)field.GetValue(npc.MetadataHandler);
        }
    }
}
