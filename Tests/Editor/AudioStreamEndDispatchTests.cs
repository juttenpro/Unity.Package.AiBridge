using NUnit.Framework;
using Tsc.AIBridge.Audio.Playback;
using Tsc.AIBridge.Audio.Processing;
using Tsc.AIBridge.Handlers;
using Tsc.AIBridge.Messages;
using UnityEngine;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: When the orchestrator sends an AudioStreamEnd JSON message, that
    /// signal must reach the StreamingAudioPlayer so playback completes deterministically
    /// instead of relying on a buffer-drain timeout.
    ///
    /// WHY: Three layers must cooperate (AudioMessageHandler → AudioStreamProcessor →
    /// StreamingAudioPlayer). A break anywhere reverts the player to its 3s safety-net
    /// timeout, masking the regression as "slow but works" — exactly the kind of bug that
    /// hides until production.
    ///
    /// WHAT: Push an AudioStreamEnd through the public surface of AudioMessageHandler and
    /// verify the underlying StreamingAudioPlayer was marked as server-stream-ended.
    ///
    /// SUCCESS CRITERIA:
    /// - AudioMessageHandler.OnAudioStreamEnd(message) propagates to StreamingAudioPlayer
    /// - The player's IsServerStreamEnd flag becomes true after the call
    /// - A late end of an earlier turn does not end the answer that plays
    ///
    /// NOT COVERED: real audio output, the WebSocket routing by RequestId, real network timing.
    ///
    /// BUSINESS IMPACT: If the plumbing breaks, the OpusHead-parse bug returns silently — no
    /// new errors, but the heuristic timeout becomes the primary trigger again, and the parser
    /// resets mid-stream under jitter as before.
    /// </summary>
    [TestFixture]
    public class AudioStreamEndDispatchTests
    {
        private GameObject _testGameObject;
        private StreamingAudioPlayer _player;
        private AudioStreamProcessor _processor;
        private AudioMessageHandler _handler;

        [SetUp]
        public void SetUp()
        {
            _testGameObject = new GameObject("TestAudioPlayer");
            _testGameObject.AddComponent<AudioSource>();
            _player = _testGameObject.AddComponent<StreamingAudioPlayer>();
            _processor = new AudioStreamProcessor(_player, isVerboseLogging: false);
            _handler = new AudioMessageHandler("TestPersona", _processor, enableVerboseLogging: false);
        }

        [TearDown]
        public void TearDown()
        {
            _processor?.Dispose();
            if (_testGameObject != null)
            {
                UnityEngine.Object.DestroyImmediate(_testGameObject);
            }
        }

        [Test]
        public void OnAudioStreamEnd_PropagatesServerStreamEndFlag_ToPlayer()
        {
            Assert.IsFalse(_player.IsServerStreamEnd, "Precondition: player should start with the flag cleared");

            var message = new AudioStreamEndMessage
            {
                RequestId = "test-request",
                SentenceCount = 2,
                TotalChunksSent = 12,
                TotalBytesSent = 4096,
                TotalStreamsSent = 2,
                LastSentence = "How are you doing today?",
                WasCancelled = false
            };

            _handler.OnAudioStreamEnd(message);

            Assert.IsTrue(
                _player.IsServerStreamEnd,
                "AudioMessageHandler.OnAudioStreamEnd must propagate through AudioStreamProcessor to the player");
        }

        [Test]
        public void OnAudioStreamEnd_WhenCancelled_StillSetsFlag()
        {
            // The bug we're guarding against would surface as "fine on success but stuck on
            // cancel". Both paths must drive the same flag — Unity treats interruption as
            // end-of-stream too.
            var cancelledMessage = new AudioStreamEndMessage
            {
                RequestId = "test-request",
                SentenceCount = 1,
                TotalChunksSent = 3,
                TotalBytesSent = 800,
                TotalStreamsSent = 1,
                LastSentence = "Cut off mid-",
                WasCancelled = true
            };

            _handler.OnAudioStreamEnd(cancelledMessage);

            Assert.IsTrue(
                _player.IsServerStreamEnd,
                "Cancelled streams end the stream too — the player flag must be set regardless of WasCancelled");
        }

        /// <summary>
        /// Two quick presses on one NPC: the server can finish the first turn while the answer of the
        /// second one already plays. That late message must not end the second answer.
        /// </summary>
        [Test]
        public void LateEndOfAnEarlierTurn_DoesNotEndTheAnswerThatPlays()
        {
            _handler.OnNewRequest("turn-a");
            _handler.OnNewRequest("turn-b");
            _handler.ProcessBinaryMessage(FirstAudioOfAnAnswer());

            _handler.OnAudioStreamEnd(EndOf("turn-a"));

            Assert.IsFalse(CompletesWhenTheBufferRunsEmpty(),
                "The end of an earlier turn closed the answer that is playing: at the first empty buffer the NPC stops mid-sentence.");

            _handler.OnAudioStreamEnd(EndOf("turn-b"));

            Assert.IsTrue(CompletesWhenTheBufferRunsEmpty(),
                "The answer's own end must still close it, otherwise the NPC keeps 'talking' until the 15 s safety net.");
        }

        /// <summary>
        /// The answer still plays while the next turn is already announced. Comparing with the newest turn
        /// only would drop this message and leave the NPC 'talking' until the safety net.
        /// </summary>
        [Test]
        public void EndOfThePlayingAnswer_AfterTheNextTurnIsAnnounced_StillEndsIt()
        {
            _handler.OnNewRequest("turn-a");
            _handler.ProcessBinaryMessage(FirstAudioOfAnAnswer());
            _handler.OnNewRequest("turn-b");

            _handler.OnAudioStreamEnd(EndOf("turn-a"));

            Assert.IsTrue(CompletesWhenTheBufferRunsEmpty(),
                "The playing answer lost its own end: the NPC keeps 'talking' until the 15 s safety net.");
        }

        /// <summary>
        /// Interrupting stops the turn that is HEARD. While an answer plays and the next turn is already
        /// announced, those are two different turns.
        /// </summary>
        [Test]
        public void TheHeardTurn_ChangesWithTheAudio_NotWithTheAnnouncement()
        {
            _handler.OnNewRequest("turn-a");
            Assert.IsNull(_handler.StreamRequestId, "nothing has been heard yet");

            _handler.ProcessBinaryMessage(FirstAudioOfAnAnswer());
            _handler.OnNewRequest("turn-b");
            Assert.AreEqual("turn-a", _handler.StreamRequestId,
                "An interruption now would stop the wrong turn: turn-b is announced, turn-a is heard.");

            _handler.ProcessBinaryMessage(FirstAudioOfAnAnswer());
            Assert.AreEqual("turn-b", _handler.StreamRequestId, "turn-b is heard now");
        }

        /// <summary>
        /// The newest turn can end without any audio (nothing was understood). Its end is then the last message
        /// that comes, so it still closes whatever is open.
        /// </summary>
        [Test]
        public void EndOfTheNewestTurnWithoutAudio_StillEndsWhatIsOpen()
        {
            _handler.OnNewRequest("turn-a");
            _handler.ProcessBinaryMessage(FirstAudioOfAnAnswer());
            _handler.OnNewRequest("turn-b");

            _handler.OnAudioStreamEnd(EndOf("turn-b"));

            Assert.IsTrue(CompletesWhenTheBufferRunsEmpty(),
                "The newest turn ended without audio and nothing else will come: the NPC keeps 'talking' until the 15 s safety net.");
        }

        /// <summary>
        /// An answer that waits in the queue behind scripted audio: its own end can arrive before it plays,
        /// and a late end of an earlier turn must not count as that end.
        /// </summary>
        [Test]
        public void AnswerWaitingInTheQueue_IsEndedByItsOwnTurnOnly()
        {
            _handler.OnStreamingAudioStarting += () => false;
            _handler.OnNewRequest("turn-a");
            _handler.OnNewRequest("turn-b");
            _handler.ProcessBinaryMessage(FirstAudioOfAnAnswer());

            _handler.OnAudioStreamEnd(EndOf("turn-a"));
            Assert.IsFalse(_player.IsServerStreamEnd, "The end of an earlier turn counted as the end of the waiting answer.");

            _handler.OnAudioStreamEnd(EndOf("turn-b"));
            Assert.IsTrue(_player.IsServerStreamEnd, "The waiting answer lost its own end.");
        }

        private static AudioStreamEndMessage EndOf(string requestId) => new() { RequestId = requestId };

        private static byte[] FirstAudioOfAnAnswer() => new byte[] { 0x4F, 0x67, 0x67, 0x53, 0, 0, 0, 0 };

        /// <summary>What the player decides when playback runs and the buffer is empty for a moment.</summary>
        private bool CompletesWhenTheBufferRunsEmpty() =>
            _player.EvaluateAutoComplete(isPlaybackStarted: true, bufferEmpty: true, timeSinceLastData: 0.01f);
    }
}
