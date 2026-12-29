using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Tsc.AIBridge.Tests.Runtime
{
    /// <summary>
    /// BUSINESS REQUIREMENT: "the player finished speaking" is delivered for the turn that was spoken into, and
    /// from then on that turn is watched until it answers or fails.
    ///
    /// WHY: telling the backend takes two messages with a wait in between. Turning to another NPC in that moment
    /// sent the second message for the new turn, which cut off what the player was about to say there, and left
    /// the first NPC busy for the rest of the scene because nobody watched his turn.
    ///
    /// Play mode, because the watch is a coroutine. NOT COVERED: a real connection that drops.
    /// </summary>
    [TestFixture]
    public class SpeechEndDeliveryTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

        private RequestOrchestrator _orchestrator;
        private HeldSocket _socket;
        private List<TurnEnded> _ended;

        [SetUp]
        public void SetUp()
        {
            _orchestrator = new GameObject("Orchestrator").AddComponent<RequestOrchestrator>();
            // Off before its first frame: Start would look for a microphone. Its coroutines still run.
            _orchestrator.enabled = false;
            _socket = new GameObject("Socket").AddComponent<HeldSocket>();
            SetField("_webSocketClient", _socket);
            SetField("turnFirstSignalTimeoutSeconds", 1f);

            _ended = new List<TurnEnded>();
            _orchestrator.TurnEnded += _ended.Add;
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_orchestrator.gameObject);
            Object.DestroyImmediate(_socket.gameObject);
        }

        [UnityTest]
        public IEnumerator TurningToAnotherNpc_WhileTheEndOfSpeechIsBeingSent_DeliversItForTheRightTurn()
        {
            SpeakTo("a", "npc-marc");
            Release();
            _orchestrator.CancelCurrentSession("Switching to different NPC", cancelBackendAnswer: false);
            SpeakTo("b", "npc-lucius");

            _socket.LetGo();
            yield return null;

            CollectionAssert.AreEqual(new[] { "speech a", "audio a" }, _socket.Sent,
                "The end was sent for Lucius' turn: what the player says to him now is cut off, and Marc never answers.");
        }

        [UnityTest]
        public IEnumerator ATurnThatWasLeftWhileItsEndWasBeingSent_IsStillWatched()
        {
            SpeakTo("a", "npc-marc");
            Release();
            _orchestrator.CancelCurrentSession("Switching to different NPC", cancelBackendAnswer: false);
            LogAssert.Expect(LogType.Warning, new Regex("No backend response for turn a"));

            _socket.LetGo();
            yield return WaitForAnEnd();

            AssertFailed("a", "Nobody watched Marc's turn, so he stays busy for the rest of the scene.");
        }

        [UnityTest]
        public IEnumerator WhenTheEndOfSpeechCannotBeSent_TheTurnIsStillWatched()
        {
            SpeakTo("a", "npc-marc");
            Release();
            LogAssert.Expect(LogType.Error, new Regex("Failed to send end messages"));
            LogAssert.Expect(LogType.Warning, new Regex("No backend response for turn a"));

            _socket.Break();
            yield return WaitForAnEnd();

            AssertFailed("a", "The message was lost and nobody watched the turn, so Marc stays busy.");
        }

        [UnityTest]
        public IEnumerator ACancelledTurn_GetsNoFurtherMessages()
        {
            SpeakTo("a", "npc-marc");
            Release();
            _orchestrator.CancelCurrentSession("Switching to different NPC", cancelBackendAnswer: true);

            _socket.LetGo();
            yield return null;

            CollectionAssert.AreEqual(new[] { "speech a" }, _socket.Sent,
                "The backend already forgot this turn and answers with an error.");
        }

        // --- driving --------------------------------------------------------------------------------

        private void SpeakTo(string requestId, string npcId)
        {
            Method("SetMicSession").Invoke(_orchestrator,
                new object[] { new ConversationSession("Name of " + npcId, requestId, npcId) });
            SetField("_isRequestActive", true);
        }

        private void Release() => Method("HandleRecordingStopped").Invoke(_orchestrator, null);

        /// <summary>The time-out is one second; the watch looks once a second.</summary>
        private IEnumerator WaitForAnEnd()
        {
            var until = Time.realtimeSinceStartup + 4f;
            while (_ended.Count == 0 && Time.realtimeSinceStartup < until)
                yield return null;
        }

        private void AssertFailed(string requestId, string because) =>
            CollectionAssert.AreEqual(new[] { (requestId, TurnEndReason.Failed) },
                _ended.Select(t => (t.RequestId, t.Reason)).ToArray(), because);

        private static MethodInfo Method(string name)
        {
            var method = typeof(RequestOrchestrator).GetMethod(name, PrivateInstance);
            Assert.IsNotNull(method, $"{name} not found on RequestOrchestrator");
            return method;
        }

        private void SetField(string name, object value)
        {
            var field = typeof(RequestOrchestrator).GetField(name, PrivateInstance);
            Assert.IsNotNull(field, $"{name} not found on RequestOrchestrator");
            field.SetValue(_orchestrator, value);
        }

        /// <summary>Holds the first message until the test lets it go, as a slow connection does.</summary>
        private sealed class HeldSocket : WebSocketClient
        {
            private readonly TaskCompletionSource<bool> _held = new TaskCompletionSource<bool>();

            public List<string> Sent { get; } = new List<string>();

            // Hides the real start-up, which opens a connection.
            private void Awake() { }
            private void Start() { }

            public void LetGo() => _held.SetResult(true);
            public void Break() => _held.SetException(new InvalidOperationException("socket gone"));

            public override bool IsConnected => true;

            public override Task SendEndOfSpeechAsync(string requestId, CancellationToken cancellationToken = default)
            {
                Sent.Add("speech " + requestId);
                return _held.Task;
            }

            public override Task SendEndOfAudioAsync(string requestId, CancellationToken cancellationToken = default)
            {
                Sent.Add("audio " + requestId);
                return Task.CompletedTask;
            }

            public override Task SendSessionCancelAsync(Messages.SessionCancelMessage message) => Task.CompletedTask;
        }
    }
}
