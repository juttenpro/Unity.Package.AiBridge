using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.Messages;
using Tsc.AIBridge.Observability;
using Tsc.AIBridge.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: the orchestrator reports the end of every turn once, at the moment the player
    /// stops hearing it, and an NPC is busy exactly until then.
    ///
    /// WHY: "is this NPC busy" used to mean "is the backend still working on it", which is over about 200 ms
    /// after the first sound. A line with play mode Queue then cut off the sentence it had to wait for, and
    /// Replace found nothing to replace. And turns that were given up on never ended at all, so the lesson
    /// waited for ever.
    ///
    /// These tests feed the real messages in the real order through the real metadata handler, and look only
    /// at what the orchestrator tells its listeners.
    ///
    /// NOT COVERED: real network timing, sound that really plays, and what the rules do with an end.
    /// </summary>
    [TestFixture]
    public class TurnEndSequenceTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        private const string Marc = "npc-marc";
        private const string Lucius = "npc-lucius";

        private GameObject _orchestratorObject;
        private RequestOrchestrator _orchestrator;
        private ConversationMetadataHandler _messages;
        private List<TurnEnded> _ended;
        private List<string> _freed;

        [SetUp]
        public void SetUp()
        {
            _orchestratorObject = new GameObject("TestOrchestrator");
            _orchestrator = _orchestratorObject.AddComponent<RequestOrchestrator>();

            // EditMode AddComponent runs no Awake, and the metadata handler looks the singleton up.
            typeof(RequestOrchestrator).GetField("_instance", PrivateStatic).SetValue(null, _orchestrator);
            typeof(RequestOrchestrator).GetField("_isQuitting", PrivateStatic).SetValue(null, false);

            _messages = new ConversationMetadataHandler("Marc", new LatencyTracker("Marc"));
            _messages.OnConversationComplete += (id, audioReceived) => Invoke("HandleConversationCompleted", id, audioReceived);
            _messages.OnTranscription += _orchestrator.RaiseTranscriptionReceived;

            _ended = new List<TurnEnded>();
            _freed = new List<string>();
            _orchestrator.TurnEnded += _ended.Add;
            _orchestrator.OnNpcFreed += _freed.Add;
        }

        [TearDown]
        public void TearDown()
        {
            typeof(RequestOrchestrator).GetField("_instance", PrivateStatic).SetValue(null, null);
            if (_orchestratorObject != null)
                Object.DestroyImmediate(_orchestratorObject);
        }

        [Test]
        public void ATalkingNpcIsBusy_UntilItsSoundStops()
        {
            StartNpcLine("a", Marc);
            _orchestrator.MarkAudioStreamReceived("a");
            Complete("a", 12);

            Assert.IsTrue(_orchestrator.HasLiveTurnForNpc(Marc),
                "The backend is done but Marc is still talking. Looking free here let a queued line cut him off.");
            Assert.IsEmpty(_freed, "A waiting line starts on this event.");

            Assert.IsTrue(_orchestrator.NotifyTurnAudioFinished("a"));

            AssertEnds(("a", TurnEndReason.Played));
            CollectionAssert.AreEqual(new[] { Marc }, _freed);
            Assert.IsFalse(_orchestrator.HasLiveTurnForNpc(Marc));
        }

        [Test]
        public void ASecondLineIsRefused_WhileTheFirstCanStillBeHeard()
        {
            StartNpcLine("a", Marc);
            _orchestrator.MarkAudioStreamReceived("a");
            Complete("a", 12);

            LogAssert.Expect(LogType.Warning, new Regex("Refusing turn"));
            Assert.IsFalse(Register("b", Marc));

            AssertEnds(("b", TurnEndReason.Failed));
            Assert.IsTrue(_orchestrator.HasLiveTurnForNpc(Marc), "The line that is talking keeps the NPC.");
        }

        [Test]
        public void ReplacingATalkingNpc_FindsTheLine_AndFreesTheNpcWhenItIsSilent()
        {
            StartNpcLine("a", Marc);
            _orchestrator.MarkAudioStreamReceived("a");
            Complete("a", 12);

            Assert.AreEqual("a", _orchestrator.CancelLiveTurnForNpc(Marc, "Replaced by a new line"),
                "Replace found nothing once the backend was done, so the old line talked on through the new one.");
            Assert.IsEmpty(_ended, "It can still be heard until the player stops it.");

            _orchestrator.NotifyTurnAudioFinished("a", wasInterrupted: true);
            AssertEnds(("a", TurnEndReason.Replaced));
            CollectionAssert.AreEqual(new[] { Marc }, _freed);
        }

        [Test]
        public void ReplacingANpcThatIsStillThinking_EndsItAtOnce()
        {
            StartNpcLine("a", Marc);

            Assert.AreEqual("a", _orchestrator.CancelLiveTurnForNpc(Marc, "Replaced by a new line"));

            AssertEnds(("a", TurnEndReason.Replaced));
            Assert.IsFalse(_orchestrator.HasLiveTurnForNpc(Marc), "The new line starts right after this call.");
        }

        /// <summary>
        /// WHY: a rule can silence an NPC in the moment between "the backend is done" and the first sound. The
        /// sound is thrown away, so neither of the two normal ends comes. The NPC stayed busy for 20 seconds.
        /// </summary>
        [Test]
        public void SilencingANpcWhoseVoiceWasStillOnItsWay_EndsTheLineAtOnce()
        {
            StartNpcLine("a", Marc);
            Complete("a", 12);
            Assert.IsEmpty(_ended, "precondition: the line waits for its sound");

            _orchestrator.SendInterruptionOccurredToBackend("a", "Rule terminated NPC reaction");

            AssertEnds(("a", TurnEndReason.Interrupted));
            CollectionAssert.AreEqual(new[] { Marc }, _freed);
        }

        [Test]
        public void SilencingANpcThatTalks_LeavesTheEndToItsSound()
        {
            StartNpcLine("a", Marc);
            _orchestrator.MarkAudioStreamReceived("a");
            Complete("a", 12);

            _orchestrator.SendInterruptionOccurredToBackend("a", "User interrupted NPC");
            Assert.IsEmpty(_ended, "He can still be heard.");

            _orchestrator.NotifyTurnAudioFinished("a", wasInterrupted: true);
            AssertEnds(("a", TurnEndReason.Interrupted));
        }

        [Test]
        public void ALineWithoutVoice_EndsWhenTheBackendIsDone()
        {
            StartNpcLine("a", Marc);
            Deliver("{\"type\":\"AiResponse\",\"requestId\":\"a\",\"content\":\"\"}");
            Assert.IsEmpty(_ended);

            Complete("a", 0);

            AssertEnds(("a", TurnEndReason.NoVoice));
            CollectionAssert.AreEqual(new[] { Marc }, _freed);
        }

        [Test]
        public void ATurnThatAsksForNoVoice_EndsWithoutAnybodyReportingSound()
        {
            // The Assistant Platform: speech in, JSON out, and no code that ever reports sound. Its NPC must
            // not stay busy after the first turn.
            StartPlayerTurn("a", Marc);
            Deliver("{\"type\":\"AiResponse\",\"requestId\":\"a\",\"content\":\"{}\"}");
            Complete("a", null);

            AssertEnds(("a", TurnEndReason.NoVoice));
            Assert.IsFalse(_orchestrator.HasLiveTurnForNpc(Marc));
        }

        [Test]
        public void PressingAgainWhileTheNpcThinks_EndsTheOldTurnQuietly()
        {
            StartPlayerTurn("old", Marc);
            StartPlayerTurn("new", Marc);

            AssertEnds(("old", TurnEndReason.Displaced));
            Assert.IsEmpty(_freed, "The new turn holds the NPC. A waiting line must not start under it.");
            Assert.IsTrue(_orchestrator.HasLiveTurnForNpc(Marc));
        }

        [Test]
        public void PressingWhileTheNpcTalks_EndsTheOldTurnWhenItsSoundStops_AndLeavesTheNewOneOpen()
        {
            StartPlayerTurn("old", Marc);
            _orchestrator.MarkAudioStreamReceived("old");
            Complete("old", 12);
            StartPlayerTurn("new", Marc);
            Assert.IsEmpty(_ended);

            _orchestrator.NotifyTurnAudioFinished("old", wasInterrupted: true);

            AssertEnds(("old", TurnEndReason.Interrupted));
            Assert.IsEmpty(_freed);
            Assert.IsTrue(_orchestrator.IsTurnLive("new"),
                "The end of the old sound used to be booked on the newest turn, which then lost its answer.");
        }

        [Test]
        public void AScriptedClipThatEnds_LeavesTheWaitingTurnOpen()
        {
            StartNpcLine("a", Marc);

            Assert.IsFalse(_orchestrator.NotifyTurnAudioFinished(null));

            Assert.IsEmpty(_ended, "The clip belongs to no turn; the answer is still coming.");
            Assert.IsTrue(_orchestrator.HasLiveTurnForNpc(Marc));
        }

        [Test]
        public void AnAnswerThePlayerWalkedAwayFrom_StillEndsWhenItWasHeard()
        {
            StartPlayerTurn("a", Marc);
            Deliver("{\"type\":\"transcript\",\"requestId\":\"a\",\"text\":\"hello\",\"isFinal\":true}");

            _orchestrator.CancelCurrentSession("Switched NPC", cancelBackendAnswer: false);
            Assert.IsEmpty(_ended, "The answer is on its way and the player will hear it.");
            Assert.IsTrue(_orchestrator.HasLiveTurnForNpc(Marc));

            _orchestrator.MarkAudioStreamReceived("a");
            Complete("a", 12);
            _orchestrator.NotifyTurnAudioFinished("a");

            AssertEnds(("a", TurnEndReason.Played));
            CollectionAssert.AreEqual(new[] { Marc }, _freed);
        }

        [Test]
        public void ATurnThePlayerLeftBeforeSpeaking_EndsAtOnce()
        {
            StartPlayerTurn("a", Marc);

            _orchestrator.CancelCurrentSession("Switched NPC", cancelBackendAnswer: false);

            AssertEnds(("a", TurnEndReason.Cancelled));
        }

        [Test]
        public void NoSpeech_EndsTheTurnBeforeTheRulesHearAboutIt()
        {
            StartPlayerTurn("a", Marc);
            var busyWhenReported = true;
            _orchestrator.OnSttFailed += _ => busyWhenReported = _orchestrator.HasLiveTurnForNpc(Marc);

            _orchestrator.RaiseSttFailed(new NoTranscriptMessage { RequestId = "a", Reason = "NoTranscript" });
            Complete("a", 0);

            Assert.IsFalse(busyWhenReported, "A rule answers 'no speech' with a line of the same NPC, at once.");
            AssertEnds(("a", TurnEndReason.NoSpeech));
        }

        [Test]
        public void LosingTheConnection_EndsEveryTurnThatStillNeedsIt_Once()
        {
            StartNpcLine("marc", Marc);
            StartNpcLine("lucius", Lucius);
            _orchestrator.MarkAudioStreamReceived("lucius");
            Complete("lucius", 12);

            LogAssert.Expect(LogType.Warning, new Regex("Turn marc failed"));
            Invoke("AbortAllLiveTurns", "WebSocket disconnected (Abnormal)");
            Invoke("AbortAllLiveTurns", "WebSocket disconnected (Abnormal)");

            AssertEnds(("marc", TurnEndReason.Failed));
            Assert.IsTrue(_orchestrator.HasLiveTurnForNpc(Lucius), "His sound is already here, so he finishes his sentence.");
        }

        [Test]
        public void LosingTheConnection_WhileThePlayersTurnIsOpen_EndsItOnce()
        {
            StartPlayerTurn("a", Marc);
            // Set by StartAudioRequest, together with the session.
            typeof(RequestOrchestrator).GetField("_isRequestActive", PrivateInstance).SetValue(_orchestrator, true);
            var reported = 0;
            _orchestrator.OnSttFailed += _ => reported++;

            LogAssert.Expect(LogType.Warning, new Regex("Active turn aborted"));
            Invoke("AbortAllLiveTurns", "WebSocket disconnected (Abnormal)");

            AssertEnds(("a", TurnEndReason.Failed));
            Assert.AreEqual(1, reported, "The rules hear about a player's failed turn through 'no speech', once.");
            CollectionAssert.AreEqual(new[] { Marc }, _freed);
        }

        [Test]
        public void ALineThatCannotStart_EndsAtOnce()
        {
            LogAssert.Expect(LogType.Error, new Regex("No NPC provider configured"));
            _orchestrator.StartTextRequest(new Config(Marc), string.Empty, "a", new ConversationRequest());

            AssertEnds(("a", TurnEndReason.Failed));
        }

        [Test]
        public void SoundThatWasPromisedAndNeverCame_EndsTheTurnAfterAWhile()
        {
            StartNpcLine("a", Marc);
            Complete("a", 12);

            LogAssert.Expect(LogType.Warning, new Regex("none was heard within"));
            var ticks = RunPromisedSoundWatchdog("a", Marc);

            Assert.That(ticks, Is.InRange(20, 22), "One tick is one second.");
            AssertEnds(("a", TurnEndReason.NoVoice));
            CollectionAssert.AreEqual(new[] { Marc }, _freed, "Without this the NPC stays busy for the rest of the scene.");
        }

        [Test]
        public void TheWatchOnPromisedSound_StopsWhenTheSoundStarts()
        {
            StartNpcLine("a", Marc);
            Complete("a", 12);
            _orchestrator.MarkAudioStreamReceived("a");

            RunPromisedSoundWatchdog("a", Marc);

            Assert.IsEmpty(_ended, "A long sentence must never be cut by the watch.");
        }

        [Test]
        public void PauseAndAnotherLineOfThisNpc_DoNotCountAsSilence()
        {
            Assert.AreEqual(RequestOrchestrator.TurnWatchdogVerdict.KeepWaitingPaused,
                RequestOrchestrator.EvaluatePromisedSound(true, true, isPaused: true, isNpcTalking: false, 1000f));
            Assert.AreEqual(RequestOrchestrator.TurnWatchdogVerdict.KeepWaitingPaused,
                RequestOrchestrator.EvaluatePromisedSound(true, true, isPaused: false, isNpcTalking: true, 1000f));
            Assert.AreEqual(RequestOrchestrator.TurnWatchdogVerdict.KeepWaiting,
                RequestOrchestrator.EvaluatePromisedSound(true, true, false, false, 19.9f));
            Assert.AreEqual(RequestOrchestrator.TurnWatchdogVerdict.FailTurn,
                RequestOrchestrator.EvaluatePromisedSound(true, true, false, false, 20f));
            Assert.AreEqual(RequestOrchestrator.TurnWatchdogVerdict.FailTurn,
                RequestOrchestrator.EvaluatePromisedSound(true, canPlay: false, true, true, 0f));
            Assert.AreEqual(RequestOrchestrator.TurnWatchdogVerdict.StopWatching,
                RequestOrchestrator.EvaluatePromisedSound(false, false, false, false, 1000f));
        }

        // --- driving --------------------------------------------------------------------------------

        private void StartNpcLine(string requestId, string npcId) =>
            Assert.IsTrue(Register(requestId, npcId), $"precondition: {requestId} is accepted");

        private bool Register(string requestId, string npcId) =>
            (bool)typeof(RequestOrchestrator).GetMethod("RegisterLiveSession", PrivateInstance)
                .Invoke(_orchestrator, new object[] { Session(requestId, npcId) });

        private void StartPlayerTurn(string requestId, string npcId) => Invoke("SetMicSession", Session(requestId, npcId));

        // Name and id differ on purpose, as they do in a lesson.
        private static ConversationSession Session(string requestId, string npcId) =>
            new ConversationSession("Name of " + npcId, requestId, npcId);

        private void Complete(string requestId, int? chunks) =>
            Deliver("{\"type\":\"conversationComplete\",\"requestId\":\"" + requestId + "\"" +
                    (chunks.HasValue ? ",\"metrics\":{\"audioChunksSent\":" + chunks + "}" : string.Empty) + "}");

        private void Deliver(string json) => _messages.ProcessMessage(json);

        private int RunPromisedSoundWatchdog(string requestId, string npcId)
        {
            var routine = (IEnumerator)typeof(RequestOrchestrator).GetMethod("PromisedSoundWatchdog", PrivateInstance)
                .Invoke(_orchestrator, new object[] { requestId, npcId });

            var ticks = 0;
            while (routine.MoveNext())
                Assert.Less(++ticks, 100, "The watch never gave up.");
            return ticks;
        }

        private void Invoke(string methodName, params object[] args)
        {
            var method = typeof(RequestOrchestrator).GetMethod(methodName, PrivateInstance);
            Assert.IsNotNull(method, $"{methodName} not found on RequestOrchestrator");
            method.Invoke(_orchestrator, args);
        }

        private void AssertEnds(params (string id, TurnEndReason reason)[] expected) =>
            CollectionAssert.AreEqual(expected, _ended.Select(t => (t.RequestId, t.Reason)).ToArray(),
                "Every turn ends once, with its own reason. A missed end leaves the lesson waiting; a double one skips a line.");

#pragma warning disable CS0067 // the interface asks for these events; nothing here raises them
        private sealed class Config : INpcConfiguration
        {
            public Config(string id) => Id = id;

            public string Id { get; }
            public string Name => "Name of " + Id;
            public string SystemPrompt => string.Empty;
            public List<ChatMessage> Messages => null;
            public string TtsStreamingMode => null;
            public string TtsModel => null;
            public string VoiceId => null;
            public string Language => null;
            public string SttProvider => null;
            public string TtsProvider => null;
            public string LlmProvider => null;
            public string LlmModel => null;
            public float Temperature => 0f;
            public int MaxTokens => 0;
            public bool AllowInterruption => false;
            public float InterruptionPersistenceTime => 0f;
            public bool IsActive => true;
            public bool IsTalking => false;
            public event System.Action OnStartListening;
            public event System.Action OnStopListening;
            public event System.Action OnStartSpeaking;
            public event System.Action OnStopSpeaking;
        }
#pragma warning restore CS0067
    }
}
