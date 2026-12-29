using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.Messages;
using Tsc.AIBridge.WebSocket;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: when a line cuts an NPC off, every line that was asked for is either said or ended
    /// for a reason, also when a follow-up line stands behind the one that is cut off. Nobody falls silent.
    ///
    /// WHY: a line is sent one frame after a rule asks for it. In that frame the NPC looked free, so a second
    /// line was let in as well. The NPC can play only one, so the other was refused: "you talk too long" was
    /// never said, or the sound of one line was booked on the other and the NPC stayed busy for 20 seconds.
    ///
    /// These tests ask for lines the way AIBridgeRulesHandler does, let the real queue send them, and look at
    /// what was sent and how each line ended.
    ///
    /// NOT COVERED: real sound and network, and AIBridgeRulesHandler itself. That is in the hand test.
    /// </summary>
    [TestFixture]
    public class TurnTakeoverTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        private const string Marc = "npc-marc";
        private const string Lucius = "npc-lucius";

        private readonly List<GameObject> _objects = new List<GameObject>();
        private RequestOrchestrator _orchestrator;
        private RecordingSocket _socket;
        private List<TurnEnded> _ended;
        private Dictionary<string, Action> _followUps;
        private Queue<string> _waitingInRules;

        [SetUp]
        public void SetUp()
        {
            _orchestrator = New<RequestOrchestrator>("Orchestrator");
            _socket = New<RecordingSocket>("Socket");
            typeof(RequestOrchestrator).GetField("_instance", PrivateStatic).SetValue(null, _orchestrator);
            typeof(RequestOrchestrator).GetField("_isQuitting", PrivateStatic).SetValue(null, false);
            SetField("_webSocketClient", _socket);
            SetField("_npcProvider", new Provider(NewNpc(Marc), NewNpc(Lucius)));

            _ended = new List<TurnEnded>();
            _followUps = new Dictionary<string, Action>();
            _waitingInRules = new Queue<string>();
            _orchestrator.TurnEnded += turn =>
            {
                _ended.Add(turn);
                if (_followUps.TryGetValue(turn.RequestId, out var followUp))
                    followUp();
            };
            _orchestrator.OnNpcFreed += npcId =>
            {
                if (npcId == Marc && _waitingInRules.Count > 0)
                    Ask(_waitingInRules.Dequeue(), Marc);
            };
        }

        [TearDown]
        public void TearDown()
        {
            NpcMessageRouter.Instance.Reset();
            typeof(RequestOrchestrator).GetField("_instance", PrivateStatic).SetValue(null, null);
            foreach (var created in _objects)
                Object.DestroyImmediate(created);
            _objects.Clear();
        }

        [Test]
        public void ALineThatWaitsToBeSent_KeepsItsNpcBusy()
        {
            Ask("a", Marc);

            Assert.IsTrue(_orchestrator.HasLiveTurnForNpc(Marc),
                "Marc looked free for the one frame before his line was sent, so a second line went in on top of it.");
            Assert.IsFalse(_orchestrator.HasLiveTurnForNpc(Lucius));
        }

        [Test]
        public void CuttingOffATalkingNpc_WithAFollowUpLineBehindHim_LetsBothLinesBeSaid()
        {
            _followUps["a"] = () => Ask("a2", Marc);
            Ask("a", Marc);
            Send();
            Talk("a");

            CutOffWith("b", silence: () => _orchestrator.NotifyTurnAudioFinished("a", wasInterrupted: true));
            Send();
            Talk("a2");
            Silence("a2");
            Send();

            CollectionAssert.AreEqual(new[] { "a", "a2", "b" }, _socket.Lines,
                "The line that cuts Marc off was refused, because the follow-up line behind the old one was let in too.");
            AssertEnds(("a", TurnEndReason.Replaced), ("a2", TurnEndReason.Played));
        }

        [Test]
        public void CuttingOffAnNpcRightBeforeHisFirstSound_IsReportedAsReplaced_AndHisFollowUpGoesFirst()
        {
            _followUps["a"] = () => Ask("a2", Marc);
            Ask("a", Marc);
            Send();
            _orchestrator.NotifyBackendFinished("a", 12, wasInterrupted: false);

            CutOffWith("b", silence: () =>
            {
                _orchestrator.SendInterruptionOccurredToBackend("a", "Rule terminated NPC reaction");
                Assert.IsEmpty(_ended,
                    "The follow-up line starts at this end, while the rest of Marc's old sound is still being thrown away.");
            });

            AssertEnds(("a", TurnEndReason.Replaced));
            Send();
            CollectionAssert.AreEqual(new[] { "a", "a2" }, _socket.Lines,
                "Reported as an interruption, the follow-up came a frame later and cut the new line off.");
            Talk("a2");
            Silence("a2");
            Send();
            CollectionAssert.AreEqual(new[] { "a", "a2", "b" }, _socket.Lines);
        }

        [Test]
        public void TwoLinesFromOneRuleRound_TheOneThatCutsOffWins_AndTheOtherIsNeverSent()
        {
            Ask("a", Marc);
            CutOffWith("b", silence: () => { });
            Send();

            CollectionAssert.AreEqual(new[] { "b" }, _socket.Lines,
                "The second line of the same rule round was refused, whatever its play mode said.");
            AssertEnds(("a", TurnEndReason.Replaced));
            Assert.IsEmpty(_socket.Cancelled, "The backend has never heard of the first line.");
        }

        [Test]
        public void TwoWaitingLinesOfOneNpc_AreBothEndedByTheLineThatCutsThemOff()
        {
            Ask("a", Marc);
            Ask("a2", Marc);

            CutOffWith("b", silence: () => { });
            Send();

            CollectionAssert.AreEqual(new[] { "b" }, _socket.Lines);
            AssertEnds(("a", TurnEndReason.Replaced), ("a2", TurnEndReason.Replaced));
        }

        [Test]
        public void CuttingOffOneNpc_LeavesTheWaitingLineOfAnotherAlone()
        {
            Ask("marc", Marc);
            Ask("lucius", Lucius);

            CutOffWith("b", silence: () => { });
            Send();

            CollectionAssert.AreEqual(new[] { "lucius", "b" }, _socket.Lines);
            AssertEnds(("marc", TurnEndReason.Replaced));
            Assert.IsTrue(_orchestrator.HasLiveTurnForNpc(Lucius));
        }

        /// <summary>
        /// WHY: a follow-up line that itself has a follow-up must not keep the NPC to itself for ever, nor may
        /// it be thrown away: it was asked for after the cut.
        /// </summary>
        [Test]
        public void ACutLineThatWasStillWaiting_StartsItsFollowUp_WhichGoesFirst()
        {
            _followUps["a"] = () => Ask("a2", Marc);
            Ask("a", Marc);

            CutOffWith("b", silence: () => { });
            Send();
            Talk("a2");
            Silence("a2");
            Send();

            CollectionAssert.AreEqual(new[] { "a2", "b" }, _socket.Lines);
        }

        [Test]
        public void SoundThatStillComesAfterTheEnd_DoesNotEndTheLineAgain_NorTheNextOne()
        {
            Ask("a", Marc);
            Send();
            _orchestrator.NotifyBackendFinished("a", 0, wasInterrupted: false);
            Ask("b", Marc);
            Send();

            Talk("a");
            Silence("a");

            AssertEnds(("a", TurnEndReason.NoVoice));
            Assert.IsTrue(_orchestrator.IsTurnLive("b"));
        }

        // --- turning to another NPC and losing the connection ---------------------------------------

        /// <summary>
        /// WHY: the proof that the backend is alive was only written down for the turn at the microphone. After
        /// the player turned to somebody else, a healthy answer was cut off after 120 seconds.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void AnAnswerThePlayerWalkedAwayFrom_IsNotGivenUpOn_OnceItShowedItIsAlive(bool byTranscript)
        {
            SpeakTo("a", Marc);
            Invoke("HandleRecordingStopped");
            _orchestrator.CancelCurrentSession("Switching to different NPC", cancelBackendAnswer: false);
            Assert.AreEqual(RequestOrchestrator.TurnWatchdogVerdict.FailTurn,
                _orchestrator.EvaluateTurnWatchdogFor("a", 130f), "precondition: it is still being watched");

            if (byTranscript)
                _orchestrator.RaiseTranscriptionReceived("hello", "a");
            else
                _orchestrator.MarkAudioStreamReceived("a");

            Assert.AreEqual(RequestOrchestrator.TurnWatchdogVerdict.StopWatching,
                _orchestrator.EvaluateTurnWatchdogFor("a", 130f),
                "Marc stops in the middle of a long answer, because the player had turned to Lucius.");
        }

        [Test]
        public void ATurnThatNeverAnswers_AfterThePlayerWalkedAway_FailsAlone()
        {
            SpeakTo("a", Marc);
            Invoke("HandleRecordingStopped");
            _orchestrator.CancelCurrentSession("Switching to different NPC", cancelBackendAnswer: false);
            SpeakTo("b", Lucius);
            var noSpeechReports = 0;
            _orchestrator.OnSttFailed += _ => noSpeechReports++;

            UnityEngine.TestTools.LogAssert.Expect(LogType.Warning,
                new Regex("No backend response for turn a"));
            Invoke("FailUnresponsiveTurn", "a");

            AssertEnds(("a", TurnEndReason.Failed));
            Assert.AreEqual(0, noSpeechReports, "The player is speaking to Lucius: 'no speech' would cut that off.");
            Assert.AreEqual("b", _orchestrator.GetMicrophoneSessionId());
        }

        /// <summary>
        /// WHY: 'no speech' makes the rules answer at once, and that answer cut off the sentence the player was
        /// still listening to.
        /// </summary>
        [Test]
        public void LosingTheConnection_WhileTheAnswerSounds_LetsTheNpcFinish()
        {
            SpeakTo("a", Marc);
            _orchestrator.RaiseTranscriptionReceived("hello", "a");
            _orchestrator.MarkAudioStreamReceived("a");
            var noSpeechReports = 0;
            _orchestrator.OnSttFailed += _ => noSpeechReports++;

            UnityEngine.TestTools.LogAssert.Expect(LogType.Warning,
                new Regex("Active turn aborted"));
            Invoke("AbortAllLiveTurns", "WebSocket disconnected (Abnormal)");

            Assert.AreEqual(0, noSpeechReports, "The player was understood; Marc is answering.");
            Assert.IsEmpty(_ended);
            Silence("a");
            AssertEnds(("a", TurnEndReason.Failed));
            Assert.IsTrue(_ended[0].WasHeard, "The rules then hear that his reaction finished.");
        }

        // --- a line that cannot be sent ---------------------------------------------------------------

        /// <summary>
        /// WHY: sending only logged that there was no connection. The rule that asked for the line waited 120
        /// seconds for its end, and the lesson stood still that long.
        /// </summary>
        [Test]
        public void ALineThatCannotBeSentWithoutAConnection_EndsAtOnce()
        {
            _socket.Connected = false;
            Ask("a", Marc);
            Send();

            AssertEnds(("a", TurnEndReason.Failed));
            Assert.IsFalse(_orchestrator.HasLiveTurnForNpc(Marc));
        }

        [Test]
        public void ALineWhoseSendingBreaks_EndsAtOnce()
        {
            UnityEngine.TestTools.LogAssert.Expect(LogType.Error, new Regex("could not be sent: socket gone"));
            _socket.Sending = Task.FromException(new InvalidOperationException("socket gone"));
            Ask("a", Marc);
            Send();

            AssertEnds(("a", TurnEndReason.Failed));
        }

        /// <summary>WHY: the first line of a lesson is asked for while the connection is still being made.</summary>
        [Test]
        public void ALineThatWaitsForTheConnection_IsNotGivenUpOn()
        {
            var connecting = new TaskCompletionSource<bool>();
            _socket.Connected = false;
            _socket.Sending = connecting.Task;
            Ask("a", Marc);
            Send();
            Assert.IsEmpty(_ended, "The first line of the lesson is skipped, because connecting took longer than one frame.");

            _socket.Connected = true;
            connecting.SetResult(true);

            Assert.IsEmpty(_ended);
            Assert.IsTrue(_orchestrator.IsTurnLive("a"));
        }

        // --- driving --------------------------------------------------------------------------------

        private void Ask(string requestId, string npcId) =>
            _orchestrator.StartTextRequest(new Config(npcId), string.Empty, requestId, new ConversationRequest());

        /// <summary>What AIBridgeRulesHandler does with a line whose play mode is Replace.</summary>
        private void CutOffWith(string requestId, Action silence)
        {
            if (_orchestrator.HasLiveTurnForNpc(Marc))
                _orchestrator.CancelLiveTurnForNpc(Marc, "Replaced by a new line", silence);

            if (_orchestrator.HasLiveTurnForNpc(Marc))
                _waitingInRules.Enqueue(requestId);
            else
                Ask(requestId, Marc);
        }

        /// <summary>The queue runs in a coroutine, which does not tick in edit mode.</summary>
        private void Send()
        {
            var queue = GetField("_textRequestQueue");
            var count = queue.GetType().GetProperty("Count");
            var dequeue = queue.GetType().GetMethod("Dequeue");
            while ((int)count.GetValue(queue) > 0)
            {
                var sending = (IEnumerator)Method("ProcessTextRequest")
                    .Invoke(_orchestrator, new[] { dequeue.Invoke(queue, null) });
                while (sending.MoveNext()) { }
            }
        }

        private void SpeakTo(string requestId, string npcId)
        {
            Invoke("SetMicSession", new ConversationSession("Name of " + npcId, requestId, npcId));
            SetField("_isRequestActive", true);
        }

        private void Talk(string requestId)
        {
            _orchestrator.MarkAudioStreamReceived(requestId);
            _orchestrator.NotifyBackendFinished(requestId, 12, wasInterrupted: false);
        }

        private void Silence(string requestId) => _orchestrator.NotifyTurnAudioFinished(requestId);

        private void AssertEnds(params (string id, TurnEndReason reason)[] expected) =>
            CollectionAssert.AreEqual(expected, _ended.Select(t => (t.RequestId, t.Reason)).ToArray(),
                "Every line ends once, with its own reason.");

        private T New<T>(string name) where T : Component
        {
            var created = new GameObject(name);
            _objects.Add(created);
            return created.AddComponent<T>();
        }

        // Name and id differ on purpose, as they do in a lesson.
        private SimpleNpcClient NewNpc(string npcId)
        {
            var npc = New<SimpleNpcClient>(npcId);
            typeof(SimpleNpcClient).GetField("npcName", PrivateInstance).SetValue(npc, "Name of " + npcId);
            return npc;
        }

        private static MethodInfo Method(string name)
        {
            var method = typeof(RequestOrchestrator).GetMethod(name, PrivateInstance);
            Assert.IsNotNull(method, $"{name} not found on RequestOrchestrator");
            return method;
        }

        private void Invoke(string name, params object[] args) => Method(name).Invoke(_orchestrator, args);

        private static FieldInfo FieldOf(string name)
        {
            var field = typeof(RequestOrchestrator).GetField(name, PrivateInstance);
            Assert.IsNotNull(field, $"{name} not found on RequestOrchestrator");
            return field;
        }

        private object GetField(string name) => FieldOf(name).GetValue(_orchestrator);

        private void SetField(string name, object value) => FieldOf(name).SetValue(_orchestrator, value);

        private sealed class Provider : INpcProvider
        {
            private readonly NpcClientBase _marc;
            private readonly NpcClientBase _lucius;

            public Provider(NpcClientBase marc, NpcClientBase lucius)
            {
                _marc = marc;
                _lucius = lucius;
            }

            public NpcClientBase GetNpcClient(string npcId) => npcId == Marc ? _marc : npcId == Lucius ? _lucius : null;
            public INpcConfiguration GetNpcConfiguration(string npcId) => null;
        }

        private sealed class RecordingSocket : WebSocketClient
        {
            public List<string> Lines { get; } = new List<string>();
            public List<string> Cancelled { get; } = new List<string>();

            public bool Connected { get; set; } = true;
            public Task Sending { get; set; } = Task.CompletedTask;

            public override bool IsConnected => Connected;

            public override Task SendTextInputAsync(TextInputMessage message)
            {
                Lines.Add(message.RequestId);
                return Sending;
            }

            public override Task SendSessionCancelAsync(SessionCancelMessage message)
            {
                Cancelled.Add(message.RequestId);
                return Task.CompletedTask;
            }

            public override Task SendInterruptionOccurredAsync(InterruptionOccurredMessage message) => Task.CompletedTask;

            public override Task SendEndOfSpeechAsync(string requestId, System.Threading.CancellationToken cancellationToken = default) =>
                Task.CompletedTask;

            public override Task SendEndOfAudioAsync(string requestId, System.Threading.CancellationToken cancellationToken = default) =>
                Task.CompletedTask;
        }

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
            public event Action OnStartListening;
            public event Action OnStopListening;
            public event Action OnStartSpeaking;
            public event Action OnStopSpeaking;
        }
#pragma warning restore CS0067
    }
}
