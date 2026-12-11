using NUnit.Framework;
using Tsc.AIBridge.Audio.Playback;
using UnityEngine;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// A reply shorter than the playback start threshold must still play once the server ends its stream.
    /// </summary>
    /// <remarks>
    /// Placebo LowBackPain, 2026-12-03: the first answer "Hey!" came from the TTS as 0.16 s of audio. The first stream
    /// waits for 0.25 s (the priming buffer) before it starts, and the server end (AudioStreamEnd) started nothing, so it was never
    /// played: no audio, no mouth movement, no ReactionStarted. The backend log shows the audio was sent.
    ///
    /// Not covered: the AudioFilterRelay and real audio output; the Opus decode before AddAudioData.
    /// </remarks>
    [TestFixture]
    public class StreamingAudioPlayerShortReplyTests
    {
        private const int SampleRate = 24000;
        private const int ShortReplySamples = 3840;              // 0.16 s, the "Hey!" of 2026-12-03
        private const int SamplesAbovePrimingThreshold = 8000;   // more than 0.25 s

        private GameObject _gameObject;
        private StreamingAudioPlayer _player;
        private int _started;

        [SetUp]
        public void SetUp()
        {
            StreamingAudioPlayer.SetGlobalTestMode(true);
            _gameObject = new GameObject("TestAudioPlayer");
            _gameObject.AddComponent<AudioSource>();
            _player = _gameObject.AddComponent<StreamingAudioPlayer>();
            _started = 0;
            _player.OnPlaybackStarted.AddListener(() => _started++);
        }

        [TearDown]
        public void TearDown()
        {
            if (_gameObject != null)
                Object.DestroyImmediate(_gameObject);
            StreamingAudioPlayer.SetGlobalTestMode(false);
        }

        [Test]
        public void ReplyShorterThanThePrimingBuffer_StartsWhenTheServerEndsTheStream()
        {
            _player.StartStream(SampleRate);
            _player.AddAudioData(new float[ShortReplySamples]);
            Assert.AreEqual(0, _started, "Precondition: 0.16 s is below the 0.25 s start threshold.");

            _player.MarkServerStreamEnd();

            Assert.AreEqual(1, _started,
                "A short reply was never played after the server ended its stream: the NPC stays silent and its mouth does not move.");
        }

        [Test]
        public void ServerEndWithoutAudio_StartsNothing()
        {
            _player.StartStream(SampleRate);

            _player.MarkServerStreamEnd();

            Assert.AreEqual(0, _started, "No audio arrived, so there is no reply to start.");
        }

        [Test]
        public void ServerEndAfterPlaybackStarted_ReportsNoSecondStart()
        {
            _player.StartStream(SampleRate);
            _player.AddAudioData(new float[SamplesAbovePrimingThreshold]);
            Assert.AreEqual(1, _started, "Precondition: a normal reply started on its own.");

            _player.MarkServerStreamEnd();

            Assert.AreEqual(1, _started, "The server end must not report a second start for a reply that already plays.");
        }

        [Test]
        public void ServerEndAfterAStopInThePrimingWindow_StartsNothing()
        {
            _player.StartStream(SampleRate);
            _player.AddAudioData(new float[ShortReplySamples]);
            _player.StopPlayback(wasInterrupted: true);

            _player.MarkServerStreamEnd();

            Assert.AreEqual(0, _started, "A reply that was stopped (an interruption) must not start after all when the server ends it.");
        }
    }
}
