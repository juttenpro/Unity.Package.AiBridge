using System;
using System.Linq;
using NUnit.Framework;
using Tsc.AIBridge.Audio.Playback;
using Tsc.AIBridge.Audio.Processing;
using UnityEngine;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: an NPC whose sentence is stopped while it is still filling its priming buffer must speak
    /// the next sentence normally: audible, with lipsync, and without turn events for the sentence nobody heard.
    ///
    /// WHY: VR Agressietraining (2026-12, Monday card): a TriggeredReaction with play mode Replace stopped the NPC
    /// (NpcAudioPlayer.StopAllAudio → StreamingAudioPlayer.StopPlayback) while sentence 1 was in the 250 ms priming
    /// window. No playback had been reported, so the stop raised no OnPlaybackInterrupted (by design: no turn was
    /// opened), and NpcClientBase's teardown never closed the AudioStreamProcessor's stream. Every next sentence then
    /// hit "Audio stream already active", never reached StartStream, and the player kept its forced stop: no audio and
    /// no lipsync for the rest of the lesson.
    ///
    /// HOW: real OGG/Opus bytes (the builder of <see cref="AudioStreamProcessorLateChunkRaceTests"/>) through the
    /// processor; the stop is the player's own StopPlayback(), exactly what NpcAudioPlayer calls. Asserts on the
    /// player's public state, its output samples and its events.
    ///
    /// NOT COVERED: the real audio thread and its timing (FillAudioBuffer is called by hand), AudioMessageHandler's
    /// stream counting and the TP's NpcAudioPlayer/NpcClient wiring, Opus decoding on a Quest.
    /// </summary>
    [TestFixture]
    public class AudioStreamProcessorStopDuringPrimingTests
    {
        private const int SampleRate = 48000;

        // OpusHead page + OpusTags page + 5 audio pages of 20 ms: 100 ms of audio, below the 250 ms priming threshold.
        private const int PrimingPrefixPages = 2 + 5;

        private GameObject _playerGameObject;
        private StreamingAudioPlayer _player;
        private AudioStreamProcessor _processor;
        private int _started;
        private int _completed;
        private int _interrupted;
        private int _utterancesOpened;

        [SetUp]
        public void SetUp()
        {
            _playerGameObject = new GameObject("StopDuringPrimingTestPlayer");
            _playerGameObject.AddComponent<AudioSource>();
            _player = _playerGameObject.AddComponent<StreamingAudioPlayer>();
            _processor = new AudioStreamProcessor(_player, opusBitrate: 24000, bufferDuration: 0.5f, isVerboseLogging: false);

            _started = _completed = _interrupted = _utterancesOpened = 0;
            _player.OnPlaybackStarted.AddListener(() => _started++);
            _player.OnPlaybackComplete.AddListener(() => _completed++);
            _player.OnPlaybackInterrupted.AddListener(() => _interrupted++);
            _player.StreamStarted += _ => _utterancesOpened++;
        }

        [TearDown]
        public void TearDown()
        {
            _processor?.Dispose();
            if (_playerGameObject != null)
                UnityEngine.Object.DestroyImmediate(_playerGameObject);
        }

        [Test]
        public void ReplaceDuringPriming_TheNextSentence_IsAudible()
        {
            StartSentenceAndStopItInPriming();

            // The next sentence's first OGG header (AudioMessageHandler, after its reset for the new request).
            _processor.StartAudioStream(isOpus: true, sampleRate: SampleRate);

            Assert.IsTrue(_player.IsStreamActive,
                "NPC stays silent after a Replace during priming: the next sentence's StartAudioStream did not reach " +
                "the player, because the processor still held the stopped sentence's stream as open.");

            _processor.ProcessReceivedAudio(AudioStreamProcessorLateChunkRaceTests.BuildRealOpusOggStream(50, framesPerPage: 1));

            var output = new float[1024];
            _player.FillAudioBuffer(output, 1);

            Assert.Greater(output.Max(Math.Abs), 0.05f,
                "NPC stays silent after a Replace during priming: the next sentence was decoded and queued, but the " +
                "player still outputs silence (its forced stop from the Replace was never cleared).");
        }

        [Test]
        public void ReplaceDuringPriming_TheNextSentence_OpensANewUtteranceForLipsync()
        {
            StartSentenceAndStopItInPriming();
            var openedBefore = _utterancesOpened;

            _processor.StartAudioStream(isOpus: true, sampleRate: SampleRate);

            Assert.AreEqual(openedBefore + 1, _utterancesOpened,
                "No lipsync after a Replace during priming: the next sentence opened no utterance (StreamStarted), " +
                "so the lipsync feed never saw its audio.");
        }

        [Test]
        public void ReplaceDuringPriming_RaisesNoTurnEventsForTheSentenceThatNeverStarted()
        {
            StartSentenceAndStopItInPriming();
            _processor.StartAudioStream(isOpus: true, sampleRate: SampleRate);

            Assert.AreEqual(0, _started, "Precondition: the stopped sentence never reported playback.");
            Assert.AreEqual(0, _interrupted,
                "A sentence stopped before it was heard reported OnPlaybackInterrupted: the rule system would get a " +
                "ReactionFinished for a reaction that never reported ReactionStarted.");
            Assert.AreEqual(0, _completed, "A sentence stopped before it was heard reported OnPlaybackComplete.");
        }

        [Test]
        public void ReplaceDuringPriming_TheRestOfTheStoppedSentence_IsDroppedInsteadOfOpeningASilentTurn()
        {
            var sentence = AudioStreamProcessorLateChunkRaceTests.BuildRealOpusOggStream(50, framesPerPage: 1);
            var primingEnd = OffsetOfPage(sentence, PrimingPrefixPages);
            var rest = sentence.Skip(primingEnd).ToArray();

            _processor.StartAudioStream(isOpus: true, sampleRate: SampleRate);
            _processor.ProcessReceivedAudio(sentence.Take(primingEnd).ToArray());
            Assert.AreEqual(0, _started, "Precondition: 100 ms of audio stays inside the 250 ms priming window.");

            _player.StopPlayback();

            // Chunks of the stopped sentence still in flight (the backend is told to stop, but bytes on the wire arrive).
            _processor.ProcessReceivedAudio(rest);

            Assert.AreEqual(0, _started,
                "After a Replace during priming the rest of the stopped sentence opened a turn: the NPC is reported as " +
                "talking (IsTalking, ReactionStarted) while the player outputs only silence.");
            Assert.IsFalse(_player.HasBufferedAudio,
                "The rest of the stopped sentence was queued in a player that outputs silence; that buffer never drains.");
            Assert.AreEqual(rest.Length, _processor.DroppedBytesAfterStreamEnd,
                "The rest of the stopped sentence must be dropped loudly (counted), not lost without a trace.");
        }

        [Test]
        public void SafetyNetStop_WithTheDeferReArm_KeepsTheStreamOpenForLateChunks()
        {
            // Guards the path the fix must not touch: NpcClientBase's safety-net defer. The player stops itself
            // (natural end, no server end signal yet), NpcClientBase reads IsStreamingAudio inside OnPlaybackComplete,
            // and re-arms the player with ResumePlaybackForLateChunks so late chunks still play.
            var sentence = AudioStreamProcessorLateChunkRaceTests.BuildRealOpusOggStream(200, framesPerPage: 1);
            var half = OffsetOfPage(sentence, 2 + 100);

            var streamOpenWhenCompleteFired = false;
            _player.OnPlaybackComplete.AddListener(() =>
            {
                streamOpenWhenCompleteFired = _processor.IsStreamingAudio;
                _player.ResumePlaybackForLateChunks();
            });

            _processor.StartAudioStream(isOpus: true, sampleRate: SampleRate);
            _processor.ProcessReceivedAudio(sentence.Take(half).ToArray());
            Assert.AreEqual(1, _started, "Precondition: 2 s of audio starts playback.");

            _player.StopPlayback(wasInterrupted: false);

            Assert.IsTrue(streamOpenWhenCompleteFired,
                "Inside OnPlaybackComplete the processor reported its stream closed: NpcClientBase would skip the " +
                "safety-net defer and tear the stream down, cutting off the rest of a slow TTS answer.");

            var bufferedBefore = _player.BufferLevel;
            _processor.ProcessReceivedAudio(sentence.Skip(half).ToArray());

            Assert.AreEqual(0, _processor.DroppedBytesAfterStreamEnd,
                "Late chunks after a safety-net stop with the defer re-arm were dropped: the rest of the answer is lost.");
            Assert.Greater(_player.BufferLevel, bufferedBefore, "Late chunks after the defer re-arm must reach the player.");
        }

        /// <summary>Sentence 1 opens and gets 100 ms of audio (no playback reported yet), then is stopped the way
        /// NpcAudioPlayer.StopAllAudio stops it.</summary>
        private void StartSentenceAndStopItInPriming()
        {
            var sentence = AudioStreamProcessorLateChunkRaceTests.BuildRealOpusOggStream(50, framesPerPage: 1);

            _processor.StartAudioStream(isOpus: true, sampleRate: SampleRate);
            _processor.ProcessReceivedAudio(sentence.Take(OffsetOfPage(sentence, PrimingPrefixPages)).ToArray());

            Assert.IsTrue(_player.HasBufferedAudio, "Precondition: sentence 1 has audio buffered.");
            Assert.AreEqual(0, _started, "Precondition: 100 ms of audio stays inside the 250 ms priming window.");

            _player.StopPlayback();
        }

        /// <summary>Byte offset of the OGG page with the given index (0 = OpusHead), found by its "OggS" capture pattern.</summary>
        private static int OffsetOfPage(byte[] ogg, int pageIndex)
        {
            var seen = -1;
            for (var i = 0; i + 3 < ogg.Length; i++)
            {
                if (ogg[i] != 'O' || ogg[i + 1] != 'g' || ogg[i + 2] != 'g' || ogg[i + 3] != 'S')
                    continue;

                seen++;
                if (seen == pageIndex)
                    return i;
            }

            throw new ArgumentOutOfRangeException(nameof(pageIndex), $"The stream has only {seen + 1} pages.");
        }
    }
}
