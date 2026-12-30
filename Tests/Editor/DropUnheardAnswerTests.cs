using System;
using System.Linq;
using NUnit.Framework;
using Tsc.AIBridge.Audio.Playback;
using Tsc.AIBridge.Audio.Processing;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.Handlers;
using UnityEngine;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: when the player says more before the answer sounds, nothing of that answer is heard any
    /// more, and the joined answer sounds normally.
    ///
    /// WHY: the answer can be in already while it is not heard yet: the player fills a buffer first, and behind a
    /// scripted clip the sound waits in a queue of its own. Refusing new messages leaves both, and then the beginning
    /// of the first answer sounds in front of the second.
    ///
    /// NOT COVERED: the real audio thread, and the application's own audio player.
    /// </summary>
    [TestFixture]
    public class DropUnheardAnswerTests
    {
        private const int PagesBeforePlaybackStarts = 2 + 5; // two headers, then 100 ms: below the 250 ms that start it

        private GameObject _npcObject;
        private Npc _npc;
        private StreamingAudioPlayer _player;
        private AudioStreamProcessor _processor;
        private bool _clipIsPlaying;
        private int _started;
        private int _stopped;
        private int _audioSourceStops;

        [SetUp]
        public void SetUp()
        {
            _npcObject = new GameObject("Marc");
            _npcObject.AddComponent<AudioSource>();
            _player = _npcObject.AddComponent<StreamingAudioPlayer>();
            _processor = new AudioStreamProcessor(_player, opusBitrate: 24000, bufferDuration: 0.5f, isVerboseLogging: false);
            _npc = _npcObject.AddComponent<Npc>();
            _npc.Connect(_processor);
            _npc.Sound.OnStreamingAudioStarting += () => !_clipIsPlaying;

            _clipIsPlaying = false;
            _started = _stopped = _audioSourceStops = 0;
            StreamingAudioPlayer.OnAudioCleanupStarted += CountAudioSourceStop;
            _player.OnPlaybackStarted.AddListener(() => _started++);
            _player.OnPlaybackComplete.AddListener(() => _stopped++);
            _player.OnPlaybackInterrupted.AddListener(() => _stopped++);
        }

        [TearDown]
        public void TearDown()
        {
            StreamingAudioPlayer.OnAudioCleanupStarted -= CountAudioSourceStop;
            _processor?.Dispose();
            if (_npcObject != null)
                UnityEngine.Object.DestroyImmediate(_npcObject);
        }

        [Test]
        public void AnAnswerThatIsAboutToSound_IsNotHeard_AndTheNextOneIs([Values] bool serverSentAllOfIt)
        {
            _npc.Sound.OnNewRequest("a");
            _npc.OnBinaryMessage(StartOfAnAnswer());
            if (serverSentAllOfIt)
                _player.EndStream();
            Assert.IsTrue(_player.HasBufferedAudio, "precondition: the first answer is in");
            Assert.AreEqual(0, _started, "precondition: the first answer is not heard yet");

            _npc.DropUnheardAnswer();

            Assert.IsFalse(_player.HasBufferedAudio, "The first answer sounds in front of the second.");
            Assert.AreEqual(0, _stopped, "The rules hear of the end of something that never started.");
            HearTheNextAnswer();
        }

        [Test]
        public void AnAnswerBehindAScriptedClip_IsNotHeard_AndTheNextOneIs()
        {
            _clipIsPlaying = true;
            _npc.Sound.OnNewRequest("a");
            _npc.OnBinaryMessage(WholeAnswer());
            Assert.IsTrue(_npc.Sound.IsBufferingForQueue, "precondition: the first answer waits for the clip");

            _npc.DropUnheardAnswer();

            Assert.AreEqual(0, _audioSourceStops, "The clip the NPC is saying was cut off. It is no answer.");
            _clipIsPlaying = false;
            _npc.Sound.ReleaseBufferedAudio(); // what happens when the clip is over
            Assert.IsFalse(_player.HasBufferedAudio, "The first answer sounds after all, when the clip is over.");
            HearTheNextAnswer();
        }

        [Test]
        public void WithoutAnAnswer_NothingIsStopped()
        {
            _npc.DropUnheardAnswer();

            Assert.AreEqual(0, _audioSourceStops, "A scripted clip on the same audio source is cut off.");
        }

        private void CountAudioSourceStop() => _audioSourceStops++;

        private void HearTheNextAnswer()
        {
            _npc.Sound.OnNewRequest("b");
            _npc.OnBinaryMessage(WholeAnswer());

            var output = new float[1024];
            _player.FillAudioBuffer(output, 1);
            Assert.Greater(output.Max(Math.Abs), 0.05f, "The NPC does not answer at all.");
            Assert.AreEqual(1, _started, "The rules hear of the joined answer exactly once.");
        }

        private static byte[] WholeAnswer() => AudioStreamProcessorLateChunkRaceTests.BuildRealOpusOggStream(50, framesPerPage: 1);

        private static byte[] StartOfAnAnswer()
        {
            var answer = WholeAnswer();
            var page = -1;
            for (var i = 0; i + 3 < answer.Length; i++)
                if (answer[i] == 'O' && answer[i + 1] == 'g' && answer[i + 2] == 'g' && answer[i + 3] == 'S' &&
                    ++page == PagesBeforePlaybackStarts)
                    return answer.Take(i).ToArray();

            throw new InvalidOperationException("The answer is too short for this test.");
        }

        /// <summary>The real base class with a real processor and player, wired as its InitializeMessageHandlers does.</summary>
        private sealed class Npc : NpcClientBase
        {
            private AudioStreamProcessor _processor;

            public AudioMessageHandler Sound => _audioMessageHandler;
            public override string NpcName => "Marc";
            protected override AudioStreamProcessor DownstreamAudioProcessor => _processor;
            protected override void ValidateConfiguration() { }

            public void Connect(AudioStreamProcessor processor)
            {
                _processor = processor;
                InitializeMessageHandlers();
            }
        }
    }
}
