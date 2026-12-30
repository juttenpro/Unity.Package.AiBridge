using System;
using System.Collections;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using Tsc.AIBridge.Core;
using UnityEngine;
using UnityEngine.TestTools;

namespace Tsc.AIBridge.Tests.Runtime
{
    /// <summary>
    /// BUSINESS REQUIREMENT: a player who opens the coach in the middle of a sentence is not heard. Nothing of that
    /// sentence is answered, and the player talks again after the pause. A sentence that was finished before the
    /// pause keeps its answer.
    ///
    /// WHY: the pause stopped the recording, but the turn stayed open. With the talk button of a headset the
    /// recording did not even stop, and the NPC waited for ever; on a phone the half sentence was sent and answered.
    ///
    /// The real orchestrator and the real speech input, wired by Unity itself, because the bug sat in the order in
    /// which those two do things. Only the microphone, the connection and the NPC are stand-ins.
    ///
    /// NOT COVERED: real sound, a real connection, and what the rules of a course do with the end.
    /// </summary>
    [TestFixture]
    public class PauseWhileSpeakingTests : PlayerSpeechTestBase
    {
        [UnityTest]
        public IEnumerator PausingWhileThePlayerTalks_DropsTheSentence([Values] TalkButton button)
        {
            yield return SpeakTo("a", button);

            Pause();
            yield return null;

            Assert.IsFalse(_speechInput.IsRecording, "The microphone kept recording while the coach was open.");
            Assert.AreEqual(1, _recordingsStopped, "The rules and the talk indicator wait for this.");
            CollectionAssert.IsEmpty(_socket.Finished, "The half sentence was handed in, so the NPC answers it.");
            CollectionAssert.AreEqual(new[] { "a" }, _socket.Cancelled, "The server keeps waiting for the rest.");
            AssertEnds("The NPC waits for ever for the rest of the sentence.", ("a", TurnEndReason.Cancelled));
            Assert.AreEqual(0, _noSpeechReports, "The rules would answer with 'I did not hear you'.");
        }

        [UnityTest]
        public IEnumerator LettingGoOfTheButtonDuringThePause_SendsNothing([Values] TalkButton button)
        {
            yield return SpeakTo("a", button);
            Pause();

            Release(button);
            yield return new WaitForSeconds(1f);

            CollectionAssert.IsEmpty(_socket.Finished, "Letting go of the button still handed the sentence in.");
            Assert.AreEqual(1, _recordingsStopped, "The rules would hear twice that the player stopped talking.");
            AssertEnds("One sentence, one end.", ("a", TurnEndReason.Cancelled));
        }

        [UnityTest]
        public IEnumerator TalkingAgain_StartsAFreshTurn([Values] TalkButton button, [Values] bool stillPaused)
        {
            yield return SpeakTo("a", button);
            Pause();
            Release(button);
            if (!stillPaused)
                _orchestrator.HandlePauseStateChange(false, "test");

            yield return SpeakTo("b", button);
            Assert.IsTrue(_speechInput.IsRecording, "The player talks and nobody records it.");
            Encoded(7);
            Release(button);
            yield return new WaitForSeconds(1f);

            CollectionAssert.AreEqual(new byte[] { 7 }, _socket.Audio, "The new sentence did not reach the server.");
            CollectionAssert.AreEqual(new[] { "speech b", "audio b" }, _socket.Finished);
            AssertEnds("The new turn waits for its answer.", ("a", TurnEndReason.Cancelled));
        }

        /// <summary>
        /// WHY: the recording runs on for up to half a second after the button, to catch the last word. A player who
        /// opens the coach in that moment had finished.
        /// </summary>
        [UnityTest]
        public IEnumerator PausingRightAfterTheButton_KeepsTheSentence()
        {
            yield return SpeakTo("a", TalkButton.Headset);
            Release(TalkButton.Headset);
            Assert.IsTrue(_speechInput.IsRecording, "precondition: still catching the last word");

            Pause();
            yield return null;

            Assert.IsFalse(_speechInput.IsRecording);
            CollectionAssert.AreEqual(new[] { "speech a", "audio a" }, _socket.Finished, "A finished sentence was not handed in.");
            CollectionAssert.IsEmpty(_socket.Cancelled);
            AssertEnds("Its answer is still to come.");
        }

        /// <summary>
        /// WHY: with a lost connection the end of the sentence waits up to three seconds for a new one. The player had
        /// finished all that time, but a second press and a pause in it threw the sentence away.
        /// </summary>
        [UnityTest]
        public IEnumerator PausingWhileAFinishedSentenceWaitsForTheConnection_KeepsIt()
        {
            yield return SpeakTo("a", TalkButton.Screen);
            _socket.Connected = false;
            Encoded(7);
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            CollectionAssert.IsEmpty(_socket.Finished, "precondition: the end still waits for the connection");

            Pause();
            yield return null;
            _socket.Connected = true;
            var giveUp = DateTime.UtcNow.AddSeconds(3); // the wait for the connection runs on real time
            yield return new WaitUntil(() => _socket.Finished.Count == 2 || DateTime.UtcNow > giveUp);

            CollectionAssert.IsEmpty(_socket.Cancelled, "A sentence the player had finished was thrown away.");
            CollectionAssert.AreEqual(new byte[] { 7 }, _socket.Audio);
            CollectionAssert.AreEqual(new[] { "speech a", "audio a" }, _socket.Finished);
            AssertEnds("Its answer is still to come.");
        }

        [UnityTest]
        public IEnumerator PressingAgainAtOnce_CountsAsTalkingOn()
        {
            yield return SpeakTo("a", TalkButton.Headset);
            Release(TalkButton.Headset);
            Press(TalkButton.Headset);

            Pause();
            yield return null;

            CollectionAssert.IsEmpty(_socket.Finished, "The player was talking on, and the half sentence was handed in.");
            AssertEnds("The NPC waits for ever for the rest of the sentence.", ("a", TurnEndReason.Cancelled));
        }

        [UnityTest]
        public IEnumerator AnEarlierPressOfTheHeadsetButton_SaysNothingAboutANewRecording()
        {
            yield return SpeakTo("a", TalkButton.Headset);
            Release(TalkButton.Headset);
            yield return new WaitForSeconds(1f);
            yield return SpeakTo("b", TalkButton.Screen);
            _socket.Finished.Clear();

            Pause();
            yield return null;

            CollectionAssert.IsEmpty(_socket.Finished, "The half sentence was handed in, so the NPC answers it.");
            CollectionAssert.AreEqual(new[] { "b" }, _socket.Cancelled);
        }

        [UnityTest]
        public IEnumerator PausingWhileTheNpcThinks_KeepsTheAnswer()
        {
            yield return SpeakTo("a", TalkButton.Headset);
            Release(TalkButton.Headset);
            yield return new WaitForSeconds(1f);

            Pause();
            yield return null;

            CollectionAssert.IsEmpty(_socket.Cancelled, "The player had finished; only the pause was too early for the answer.");
            AssertEnds("Its answer is still to come.");
        }

        /// <summary>
        /// WHY: a press while the NPC thinks or talks is no turn yet: the rules first wait whether the player means
        /// it. The microphone's turn is then still the previous one, which was finished.
        /// </summary>
        [UnityTest]
        public IEnumerator PausingDuringAPressThatIsNoTurnYet_LeavesThePreviousTurnAlone([Values] TalkButton button)
        {
            yield return SpeakTo("a", button);
            Release(button);
            yield return new WaitForSeconds(1f);
            Press(button);

            Pause();
            Release(button);
            yield return new WaitForSeconds(1f);

            Assert.IsFalse(_speechInput.IsRecording);
            CollectionAssert.IsEmpty(_socket.Cancelled, "The answer to the previous sentence was thrown away.");
            CollectionAssert.AreEqual(new[] { "speech a", "audio a" }, _socket.Finished, "Handed in twice.");
            AssertEnds("Its answer is still to come.");
        }

        /// <summary>
        /// WHY: a turn that is dropped before the server confirmed it gets no confirmation any more. The queue waited
        /// five seconds for it, so the question to the coach started late, and its first sound left before its turn.
        /// </summary>
        [UnityTest]
        public IEnumerator PausingBeforeTheServerIsReady_DoesNotHoldUpTheNextTurn()
        {
            yield return SpeakTo("a", TalkButton.Headset, serverIsReady: false);
            Pause();
            Release(TalkButton.Headset);

            Press(TalkButton.Headset);
            Ask("b");
            yield return new WaitForSeconds(0.5f);

            CollectionAssert.AreEqual(new[] { "a", "b" }, _socket.Started, "The question to the coach waits for a dropped turn.");
            Assert.IsTrue(_speechInput.AudioStreamProcessor.IsBuffering, "Its sound left before the server knew the turn.");
        }

        /// <summary>
        /// WHY: making the connection can take seconds. When that fails for a sentence that was already dropped, the
        /// player is speaking the next one, and it was that one that ended with "I did not hear you".
        /// </summary>
        [UnityTest]
        public IEnumerator ADroppedTurnThatCouldNotBeSent_LeavesTheNextOneAlone()
        {
            var sending = new TaskCompletionSource<bool>();
            _socket.Starting = sending.Task;
            yield return SpeakTo("a", TalkButton.Headset, serverIsReady: false);
            Pause();
            Release(TalkButton.Headset);
            Press(TalkButton.Headset);
            Ask("b");
            _socket.Starting = Task.CompletedTask;

            LogAssert.Expect(LogType.Error, new Regex("Failed to send SessionStart: no route"));
            sending.SetException(new InvalidOperationException("no route"));
            yield return new WaitForSeconds(0.5f);

            Assert.AreEqual(0, _noSpeechReports, "The rules say 'I did not hear you' while the player is speaking.");
            CollectionAssert.AreEqual(new[] { "a", "b" }, _socket.Started, "The new sentence never went out.");
            AssertEnds("Only the dropped sentence is over.", ("a", TurnEndReason.Cancelled));
        }

        /// <summary>The other side of the previous test: the player's own turn still fails at once, and once.</summary>
        [UnityTest]
        public IEnumerator ATurnThatCouldNotBeSent_IsReportedOnce()
        {
            LogAssert.Expect(LogType.Error, new Regex("Failed to send SessionStart: no route"));
            _socket.Starting = Task.FromException(new InvalidOperationException("no route"));
            yield return SpeakTo("a", TalkButton.Headset, serverIsReady: false);
            Release(TalkButton.Headset);
            yield return new WaitForSeconds(1f);

            Assert.AreEqual(1, _noSpeechReports, "The rules keep waiting for an answer.");
            CollectionAssert.IsEmpty(_socket.Finished, "The server does not know this turn.");
            AssertEnds("The NPC stays silent for ever.", ("a", TurnEndReason.Failed));
        }

        /// <summary>
        /// WHY: ending the recording handed the half sentence in just before the cancel went out. An app that stops
        /// listening by itself when it goes to the background takes this way.
        /// </summary>
        [UnityTest]
        public IEnumerator CancellingATurnInMidSentence_DoesNotHandItIn()
        {
            yield return SpeakTo("a", TalkButton.Screen);

            _orchestrator.CancelLiveTurnForNpc("npc-marc", "the app stopped listening");
            Pause();
            yield return null;

            Assert.IsFalse(_speechInput.IsRecording);
            CollectionAssert.IsEmpty(_socket.Finished, "The half sentence was handed in before it was cancelled.");
            CollectionAssert.AreEqual(new[] { "a" }, _socket.Cancelled);
            Assert.AreEqual(1, _ended.Count, "One sentence, one end.");
        }

        /// <summary>The other side of the previous test: content can ask for the answer to come anyway.</summary>
        [UnityTest]
        public IEnumerator LeavingATurnWhoseAnswerMayFinish_HandsItIn()
        {
            yield return SpeakTo("a", TalkButton.Screen);

            _orchestrator.CancelCurrentSession("turned to another NPC", cancelBackendAnswer: false);
            yield return null;

            CollectionAssert.AreEqual(new[] { "speech a", "audio a" }, _socket.Finished, "The answer never comes.");
            CollectionAssert.IsEmpty(_socket.Cancelled);
            AssertEnds("Its answer is still to come.");
        }

        private void Pause() => _orchestrator.HandlePauseStateChange(true, "test");
    }
}
