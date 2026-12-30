using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.Messages;
using UnityEngine;
using UnityEngine.TestTools;

namespace Tsc.AIBridge.Tests.Runtime
{
    /// <summary>
    /// BUSINESS REQUIREMENT: a player who says something more before hearing the answer gets one answer, to everything
    /// they said. The first sentence is never lost, and the first answer is never heard.
    ///
    /// WHY: "Are you in pain?" and right after that "At night too?" gave two answers, behind or through each other.
    /// The server can join the sentences, but only when it is told that the second turn continues the first. What it had
    /// already sent for the first answer still arrives, and must not reach the NPC.
    ///
    /// NOT COVERED: how the server joins the sentences, the conversation history (that is the application's), real sound
    /// and a real connection. Dropping sound that waits in the player is in DropUnheardAnswerTests.
    /// </summary>
    [TestFixture]
    public class OneAnswerForTwoSentencesTests : PlayerSpeechTestBase
    {
        private List<string> _answers;
        private List<string> _sentences;

        [SetUp]
        public void ListenToTheNpc()
        {
            _answers = new List<string>();
            _sentences = new List<string>();
            _npc.OnResponseReceived += answer => _answers.Add(answer.Text);
            _orchestrator.OnTranscriptionReceived += (text, requestId) => _sentences.Add($"{requestId}: {text}");
        }

        [UnityTest]
        public IEnumerator SayingMoreWhileTheNpcThinks_TellsTheServerWhatIsUnanswered([Values] bool firstWasUnderstood)
        {
            yield return SayTo("a", 7);
            if (firstWasUnderstood)
                Understood("a", "Are you in pain?");

            yield return SayTo("b", 8);

            Assert.AreEqual("a", _socket.LastStart.ContinuesRequestId, "The NPC gives two answers.");
            CollectionAssert.AreEqual(firstWasUnderstood ? new string[0] : new[] { "a" }, _socket.LastStart.SentencesNotInMessages,
                "The first sentence is missing in the answer, or it is in there twice.");
            CollectionAssert.IsEmpty(_socket.Cancelled, "Cancelling throws the first sentence away.");
            AssertEnds("The rules must not hear of an end: the answer is still to come.", ("a", TurnEndReason.Displaced));
        }

        [UnityTest]
        public IEnumerator TheFirstAnswer_IsRefused_AndTheJoinedOneArrives()
        {
            yield return SayTo("a", 7);
            yield return SayTo("b", 8);

            ServerSends(Answer("a", "Yes, here."));
            ServerSendsSound("a", 1);
            ServerSends(Message("LlmEmptyResponse", "a", ",\"reason\":\"filter\""));
            Assert.AreEqual("b", _npc.MetadataHandler.LastRequestId, "The next answer is booked on the wrong turn.");
            CollectionAssert.IsEmpty(_answers, "The first answer is in the conversation, and the player never hears it.");
            CollectionAssert.IsEmpty(_npc.Heard, "The first answer sounds through the second.");

            ServerSends(Answer("b", "Yes, at night too."));
            ServerSendsSound("b", 2);
            CollectionAssert.AreEqual(new[] { "Yes, at night too." }, _answers);
            CollectionAssert.AreEqual(new byte[] { 2 }, _npc.Heard, "The NPC stays silent.");
        }

        [UnityTest]
        public IEnumerator SoundThatIsAlreadyIn_IsThrownAway()
        {
            yield return SayTo("a", 7);
            Understood("a", "Are you in pain?");
            _npc.SoundArrivesBehindAClip("a");
            Assert.IsTrue(_npc.HasSoundWaiting, "precondition: the first answer waits to be heard");

            yield return SayTo("b", 8);

            Assert.IsFalse(_npc.HasSoundWaiting, "The beginning of the first answer sounds in front of the joined one.");
        }

        [UnityTest]
        public IEnumerator TheFirstSentence_StillArrives()
        {
            yield return SayTo("a", 7);
            yield return SayTo("b", 8);

            Understood("a", "Are you in pain?");
            Understood("b", "At night too?");

            CollectionAssert.AreEqual(new[] { "a: Are you in pain?", "b: At night too?" }, _sentences,
                "What the player said is missing in the conversation, so also in the score.");
        }

        [UnityTest]
        public IEnumerator NothingHeardInTheFirstPress_IsNotReported()
        {
            yield return SayTo("a", 7);
            yield return SayTo("b", 8);

            ServerSends(Message("NoTranscript", "a"));

            Assert.AreEqual(0, _noSpeechReports, "The NPC says 'I did not hear you' to a player who already went on.");
        }

        [UnityTest]
        public IEnumerator NothingHeardInTheSecondPress_IsOnlyReportedWithoutAnAnswer([Values] bool answerFollows)
        {
            yield return SayTo("a", 7);
            Understood("a", "Are you in pain?");
            yield return SayTo("b", 8);

            ServerSends(Message("NoTranscript", "b", $",\"answerFollows\":{(answerFollows ? "true" : "false")}"));

            Assert.AreEqual(answerFollows ? 0 : 1, _noSpeechReports, answerFollows
                ? "The NPC says 'I did not hear you' and then answers the first sentence."
                : "The rules keep waiting for an answer.");
            if (!answerFollows)
                yield break;

            AssertEnds("The answer is still to come.", ("a", TurnEndReason.Displaced));
            ServerSends(Answer("b", "Yes, here."));
            CollectionAssert.AreEqual(new[] { "Yes, here." }, _answers, "The first sentence gets no answer.");
            ServerSends(Message("conversationComplete", "b"));
            AssertEnds("The NPC had the turn, so this is not 'no speech'.",
                ("a", TurnEndReason.Displaced), ("b", TurnEndReason.NoVoice));
        }

        [UnityTest]
        public IEnumerator AfterAnEmptySecondPress_AThirdSentence_StillAnswersTheFirst()
        {
            yield return SayTo("a", 7);
            Understood("a", "Are you in pain?");
            yield return SayTo("b", 8);
            ServerSends(Message("NoTranscript", "b", ",\"answerFollows\":true"));
            yield return SayTo("c", 9);

            Assert.AreEqual("b", _socket.LastStart.ContinuesRequestId, "The first sentence gets no answer.");
            CollectionAssert.IsEmpty(_socket.LastStart.SentencesNotInMessages, "The server waits for a text that never comes.");
        }

        /// <summary>WHY: the server is still working on the first sentence then. Giving up would silence the NPC.</summary>
        [UnityTest]
        public IEnumerator AfterAnEmptySecondPress_TheAppWaitsAsLongAsForAnyAnswer()
        {
            yield return SayTo("a", 7);
            Understood("a", "Are you in pain?");
            yield return SayTo("b", 8);
            ServerSends(Message("NoTranscript", "b", ",\"answerFollows\":true"));

            Assert.IsTrue(_orchestrator.HasLiveTurnForNpc("npc-marc"), "The NPC is free, so another line can start through the answer.");
            Assert.AreEqual(RequestOrchestrator.TurnWatchdogVerdict.StopWatching, _orchestrator.EvaluateTurnWatchdogFor("b", 1000f),
                "The app gives up on an answer that is on its way.");
        }

        public enum FirstSentence { NotUnderstoodYet, UnderstoodInBetween, EmptyAfterAll }

        [UnityTest]
        public IEnumerator AThirdSentence_NamesEveryOneThatIsMissing([Values] FirstSentence first)
        {
            yield return SayTo("a", 7);
            yield return SayTo("b", 8);
            if (first == FirstSentence.UnderstoodInBetween)
                Understood("a", "Are you in pain?");
            if (first == FirstSentence.EmptyAfterAll)
                ServerSends(Message("NoTranscript", "a"));
            yield return SayTo("c", 9);

            Assert.AreEqual("b", _socket.LastStart.ContinuesRequestId);
            CollectionAssert.AreEquivalent(
                first == FirstSentence.NotUnderstoodYet ? new[] { "a", "b" } : new[] { "b" },
                _socket.LastStart.SentencesNotInMessages, "The answer leaves out one of the sentences, or has one twice.");
        }

        /// <summary>WHY: the messages are written when the turn starts, and it is sent a moment later.</summary>
        [UnityTest]
        public IEnumerator ATextThatComesInJustBeforeSending_IsStillNamed()
        {
            yield return SayTo("a", 7);
            Press(TalkButton.Screen);
            Ask("b");
            Understood("a", "Are you in pain?");
            yield return AFewFrames();

            Assert.AreEqual("b", _socket.LastStart.RequestId, "precondition: the second turn is sent");
            CollectionAssert.AreEqual(new[] { "a" }, _socket.LastStart.SentencesNotInMessages, "The first sentence is missing in the answer.");
        }

        public enum FirstUnderstood { BeforeThePause, DuringThePause, Never }

        /// <summary>
        /// WHY: opening the coach halfway the second sentence drops that sentence, and by then the first answer is already
        /// refused. Without this the player is never answered, and the first sentence is left out of the score.
        /// </summary>
        [UnityTest]
        public IEnumerator BreakingOffTheSecondSentence_LeavesTheFirstToTheNextOne([Values] FirstUnderstood first, [Values(1, 2)] int brokenOff)
        {
            yield return SayTo("a", 7);
            if (first == FirstUnderstood.BeforeThePause)
                Understood("a", "Are you in pain?");
            for (var n = 1; n <= brokenOff; n++)
            {
                yield return StartSayingTo($"b{n}", 8);
                yield return PauseWhileTalking($"b{n}");
            }
            if (first == FirstUnderstood.DuringThePause)
                Understood("a", "Are you in pain?");

            Assert.AreEqual("a", _orchestrator.UnansweredSentenceTo("npc-marc"), "The conversation keeps the two apart, so the first gets no score.");
            yield return SayTo("c", 9);

            Assert.AreEqual("a", _socket.LastStart.ContinuesRequestId, "The first sentence never gets an answer.");
            CollectionAssert.AreEqual(first == FirstUnderstood.Never ? new[] { "a" } : new string[0], _socket.LastStart.SentencesNotInMessages,
                "The first sentence is missing in the answer, or it is in there twice.");
            Assert.IsNull(_orchestrator.UnansweredSentenceTo("npc-esra"));
        }

        /// <summary>WHY: which press was empty can become known when the player is two sentences further.</summary>
        [UnityTest]
        public IEnumerator AnEarlierPressThatTurnsOutEmpty_IsNotWaitedFor([Values("a", "b")] string empty)
        {
            yield return SayTo("a", 7);
            if (empty == "b")
                Understood("a", "Are you in pain?");
            yield return SayTo("b", 8);
            yield return SayTo("c", 9);
            ServerSends(Message("NoTranscript", empty, empty == "b" ? ",\"answerFollows\":true" : ""));
            yield return SayTo("d", 10);

            CollectionAssert.AreEquivalent(empty == "a" ? new[] { "b", "c" } : new[] { "c" },
                _socket.LastStart.SentencesNotInMessages, "The server waits for a text that never comes.");
        }

        [UnityTest]
        public IEnumerator AnEmptySecondPress_AndAThirdThatIsBrokenOff_StillLeaveTheFirst()
        {
            yield return SayTo("a", 7);
            Understood("a", "Are you in pain?");
            yield return SayTo("b", 8);
            yield return StartSayingTo("c", 9);
            ServerSends(Message("NoTranscript", "b", ",\"answerFollows\":true"));
            yield return PauseWhileTalking("c");
            yield return SayTo("d", 10);

            Assert.AreEqual("b", _socket.LastStart.ContinuesRequestId, "The first sentence never gets an answer.");
            CollectionAssert.IsEmpty(_socket.LastStart.SentencesNotInMessages);
        }

        /// <summary>WHY: with nothing left to answer, the NPC would say something out of the blue after an empty press.</summary>
        [UnityTest]
        public IEnumerator BreakingOffTheSecondSentence_AfterAnEmptyFirstPress_LeavesNothing([Values] bool knownBeforeThePause)
        {
            yield return SayTo("a", 7);
            yield return StartSayingTo("b", 8);
            if (knownBeforeThePause)
                ServerSends(Message("NoTranscript", "a"));
            yield return PauseWhileTalking("b");
            if (!knownBeforeThePause)
                ServerSends(Message("NoTranscript", "a"));
            yield return SayTo("c", 9);

            Assert.IsNull(_socket.LastStart.ContinuesRequestId, "The NPC answers something nobody said.");
        }

        public enum AfterBreakingOff { TheNpcIsAboutToSaySomething, TheNpcSaidSomething, ItWasAnswered }

        [UnityTest]
        public IEnumerator ASentenceLeftBehind_IsForgottenOnceTheNpcHasTheFloor([Values] AfterBreakingOff after)
        {
            yield return SayTo("a", 7);
            yield return StartSayingTo("b", 8);
            yield return PauseWhileTalking("b");
            if (after == AfterBreakingOff.ItWasAnswered)
            {
                yield return SayTo("c", 9);
            }
            else
            {
                _orchestrator.StartConversationRequest(new ConversationRequest
                {
                    RequestId = "c", NpcId = "npc-marc", IsNpcInitiated = true,
                    Messages = new List<ChatMessage> { new ChatMessage { Role = "system", Content = "Test" } }
                });
                yield return AFewFrames();
            }
            if (after != AfterBreakingOff.TheNpcIsAboutToSaySomething)
            {
                _orchestrator.MarkAudioStreamReceived("c");
                _orchestrator.NotifyTurnAudioFinished("c");
            }

            Assert.IsNull(_orchestrator.UnansweredSentenceTo("npc-marc"), "A line of the NPC itself is thrown away, or an old sentence is answered later on.");
        }

        public enum Before { NpcIsHeard, NpcAnswered, NpcSpokeFirst, NothingWasHeard, OtherNpc, Cancelled }

        [UnityTest]
        public IEnumerator EverythingElse_StaysAsItWas([Values] Before before)
        {
            if (before == Before.NpcSpokeFirst)
            {
                yield return null;
                _orchestrator.StartConversationRequest(new ConversationRequest
                {
                    RequestId = "a", NpcId = "npc-marc", IsNpcInitiated = true,
                    Messages = new List<ChatMessage> { new ChatMessage { Role = "system", Content = "Test" } }
                });
                yield return AFewFrames();
            }
            else
            {
                yield return SayTo("a", 7);
            }

            if (before == Before.NpcIsHeard || before == Before.NpcAnswered)
            {
                Understood("a", "Are you in pain?");
                ServerSends(Answer("a", "Yes, here."));
                _orchestrator.MarkAudioStreamReceived("a");
            }
            if (before == Before.NpcAnswered)
                _orchestrator.NotifyTurnAudioFinished("a");
            if (before == Before.NothingWasHeard)
                ServerSends(Message("NoTranscript", "a"));
            if (before == Before.Cancelled)
                _orchestrator.CancelCurrentSession("test");

            yield return SayTo("b", 8, before == Before.OtherNpc ? "npc-esra" : "npc-marc");

            Assert.IsNull(_socket.LastStart.ContinuesRequestId, "The new sentence is taken for a part of the previous one.");
            Assert.IsNull(_socket.LastStart.SentencesNotInMessages);
        }

        /// <summary>WHY: two rules can start a turn on one press. That is one sentence, not two.</summary>
        [UnityTest]
        public IEnumerator ATurnThatIsStillBeingSpoken_IsNotContinued()
        {
            yield return null;
            Press(TalkButton.Screen);
            Ask("a");
            yield return AFewFrames();
            ServerSends(Message("SessionStarted", "a"));
            Ask("b");
            yield return AFewFrames();

            Assert.AreEqual("b", _socket.LastStart.RequestId, "precondition: the second turn is under way");
            Assert.IsNull(_socket.LastStart.ContinuesRequestId, "The server waits for the end of a sentence that never ends.");
        }

        /// <summary>WHY: the answer of an NPC the player turned away from may finish, also when they talk to someone else.</summary>
        [UnityTest]
        public IEnumerator SayingSomethingToAnotherNpc_LetsTheFirstOneAnswer()
        {
            yield return SayTo("a", 7);
            _orchestrator.CancelCurrentSession("turned to another NPC", cancelBackendAnswer: false);
            yield return SayTo("b", 8, "npc-esra");

            ServerSends(Answer("a", "Yes, here."));

            CollectionAssert.AreEqual(new[] { "Yes, here." }, _answers, "The NPC the player turned away from falls silent.");
        }

        /// <summary>WHY: the second press can be so quick that the server has not heard of the first turn at all.</summary>
        [UnityTest]
        public IEnumerator ASentenceThatWasNotSentYet_GoesFirst()
        {
            yield return null;
            Press(TalkButton.Screen);
            Ask("a");
            Say(7);
            Release(TalkButton.Screen);
            Press(TalkButton.Screen);
            Ask("b");
            Say(8);
            Release(TalkButton.Screen);
            yield return AFewFrames();
            ServerSends(Message("SessionStarted", "a"));
            yield return AFewFrames();
            ServerSends(Message("SessionStarted", "b"));
            yield return AFewFrames();

            CollectionAssert.AreEqual(new[]
            {
                "start a", "sound 7", "speech a", "audio a", "start b", "sound 8", "speech b", "audio b"
            }, _socket.Sent, "The first sentence was lost.");
            Assert.AreEqual("a", _socket.LastStart.ContinuesRequestId);
            ServerSends(Answer("a", "Yes, here."));
            CollectionAssert.IsEmpty(_answers, "The first answer is refused from the moment its turn starts.");
        }

        /// <summary>WHY: a turn without an end would keep its messages routed for the rest of the lesson.</summary>
        [UnityTest]
        public IEnumerator WhenTheServerIsDoneWithTheFirstTurn_NothingOfItIsKept([Values] bool doneBeforeTheSecondPress)
        {
            yield return SayTo("a", 7);
            Understood("a", "Are you in pain?");
            const string done = ",\"metrics\":{\"audioChunksSent\":3}"; // promised, and refused
            if (doneBeforeTheSecondPress)
                ServerSends(Message("conversationComplete", "a", done));
            yield return SayTo("b", 8);
            if (!doneBeforeTheSecondPress)
                ServerSends(Message("conversationComplete", "a", done));

            Assert.AreEqual("a", _socket.LastStart.ContinuesRequestId);
            LogAssert.Expect(LogType.Warning, new Regex("No NPC handler registered for RequestId: a "));
            ServerSendsSound("a", 1);
            CollectionAssert.IsEmpty(_npc.Heard);
        }

        [UnityTest]
        public IEnumerator LosingTheConnection_ReportsOneFailure()
        {
            yield return SayTo("a", 7);
            yield return SayTo("b", 8);

            _socket.Drop();
            yield return AFewFrames();

            Assert.AreEqual(1, _noSpeechReports, "The rules hear of a failure twice, or not at all.");
            AssertEnds("Both turns end, each once.", ("a", TurnEndReason.Displaced), ("b", TurnEndReason.Failed));
        }

        // --- driving --------------------------------------------------------------------------------

        /// <summary>Presses, says one piece of sound and lets go, with a server that is ready at once.</summary>
        private IEnumerator SayTo(string requestId, byte sound, string npcId = "npc-marc")
        {
            yield return StartSayingTo(requestId, sound, npcId);
            Release(TalkButton.Screen);
            yield return AFewFrames();
        }

        private IEnumerator StartSayingTo(string requestId, byte sound, string npcId = "npc-marc")
        {
            yield return null; // Unity's Start wires the two together
            Press(TalkButton.Screen);
            Ask(requestId, npcId);
            yield return AFewFrames();
            CollectionAssert.Contains(_socket.Started, requestId, "precondition: the turn is under way");
            ServerSends(Message("SessionStarted", requestId));
            yield return AFewFrames();
            Say(sound);
        }

        private IEnumerator PauseWhileTalking(string requestId)
        {
            _orchestrator.HandlePauseStateChange(true, "test");
            yield return AFewFrames();
            Release(TalkButton.Screen);
            _orchestrator.HandlePauseStateChange(false, "test");
            CollectionAssert.Contains(_socket.Cancelled, requestId, "precondition: the sentence is dropped");
        }

        private void Understood(string requestId, string text) =>
            ServerSends(Message("Transcription", requestId, $",\"text\":\"{text}\",\"isFinal\":true"));

        private static string Answer(string requestId, string text) =>
            Message("AiResponse", requestId, $",\"text\":\"{text}\",\"timing\":{{}}");

        private static string Message(string type, string requestId, string more = "") =>
            $"{{\"type\":\"{type}\",\"requestId\":\"{requestId}\"{more}}}";
    }
}
