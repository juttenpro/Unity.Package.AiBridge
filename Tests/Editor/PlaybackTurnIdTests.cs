using NUnit.Framework;
using Tsc.AIBridge.Audio.Playback;
using Tsc.AIBridge.Audio.Processing;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.Handlers;
using UnityEngine;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: sound that stops ends the turn it belonged to, and no other.
    ///
    /// WHY: the host used to ask "which turn is newest?" when sound stopped. A scripted clip that finished then
    /// ended the AI answer that was still being made, and an answer that finished after the next press ended the
    /// player's new turn. The lesson went on without the learner having heard the answer.
    ///
    /// NOT COVERED: a real scripted clip on a real NPC; here it is reduced to the events it raises.
    /// </summary>
    [TestFixture]
    public class PlaybackTurnIdTests
    {
        // Above the priming buffer, so playback really starts.
        private const int EnoughSamplesToStart = 24000;

        private GameObject _npcObject;
        private StreamingAudioPlayer _player;
        private TalkingNpc _npc;

        [SetUp]
        public void SetUp()
        {
            StreamingAudioPlayer.SetGlobalTestMode(true);
            NpcMessageRouter.Instance.Reset();

            _npcObject = new GameObject("Marc");
            _npcObject.AddComponent<AudioSource>();
            _player = _npcObject.AddComponent<StreamingAudioPlayer>();
            _npc = _npcObject.AddComponent<TalkingNpc>();
            _npc.Initialize();
        }

        [TearDown]
        public void TearDown()
        {
            _npc.Processor?.Dispose();
            NpcMessageRouter.Instance.Reset();
            Object.DestroyImmediate(_npcObject);
            StreamingAudioPlayer.SetGlobalTestMode(false);
        }

        [Test]
        public void SoundThatStopsAfterTheNextTurnWasAnnounced_StillBelongsToItsOwnTurn()
        {
            Speak("answer");
            _npc.Audio.OnNewRequest("players-next-turn");

            string whenItStopped = null;
            _player.OnPlaybackInterrupted.AddListener(() => whenItStopped = _npc.PlaybackTurnId);
            _player.StopPlayback();

            Assert.AreEqual("answer", whenItStopped,
                "The end of the answer is booked on the player's new turn: that turn ends before it is answered.");
        }

        [Test]
        public void AScriptedClip_BelongsToNoTurn()
        {
            Speak("answer");
            _player.StopPlayback();
            _npc.Audio.OnNewRequest("being-thought-about");

            _player.OnPlaybackStarted.Invoke();

            Assert.IsNull(_npc.PlaybackTurnId,
                "The clip is booked on an AI turn: when it finishes, the rules think that answer was given.");
        }

        private void Speak(string requestId)
        {
            _npc.Audio.OnNewRequest(requestId);
            _npc.Audio.ProcessBinaryMessage(new byte[] { 0x4F, 0x67, 0x67, 0x53, 0, 0, 0, 0 });
            _player.AddAudioData(new float[EnoughSamplesToStart]);
            Assert.AreEqual(requestId, _npc.PlaybackTurnId, "Precondition: the answer can be heard.");
        }

        private sealed class TalkingNpc : NpcClientBase
        {
            public AudioStreamProcessor Processor { get; private set; }
            public AudioMessageHandler Audio => _audioMessageHandler;
            public override string NpcName => "Marc";
            protected override AudioStreamProcessor DownstreamAudioProcessor =>
                Processor ??= new AudioStreamProcessor(AudioPlayer, isVerboseLogging: false);

            public void Initialize() => InitializeMessageHandlers();
            protected override void ValidateConfiguration() { }
        }
    }
}
