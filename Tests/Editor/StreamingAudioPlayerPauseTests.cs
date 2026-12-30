using System;
using System.Linq;
using NUnit.Framework;
using Tsc.AIBridge.Audio.Playback;
using Tsc.AIBridge.Audio.Processing;
using UnityEngine;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// A training pause (the coach open) must not end the NPC's turn: the rest of the reply plays after the resume.
    /// </summary>
    /// <remarks>
    /// Bedrijfsartsen, 2026-12-11 (card 3425131693): the coach opened while Esra was talking and after it closed she
    /// did not finish her sentence. The client no longer asks the backend to pause its stream, so the rest of the reply
    /// arrives during the pause and waits; these tests pin that the player keeps it and does not close the turn or start
    /// a reply while paused.
    ///
    /// Not covered: NpcAudioPlayer's own wiring (its pause/resume order is copied by hand in the terminate test), real
    /// audio output through the AudioFilterRelay, and Update, which does not run in EditMode: auto-complete is checked
    /// through EvaluateAutoComplete.
    /// </remarks>
    [TestFixture]
    public class StreamingAudioPlayerPauseTests
    {
        private const int SampleRate = 24000;
        private const int SamplesAbovePrimingThreshold = 8000; // more than the 0.25 s priming buffer
        private const int ShortReplySamples = 3840;            // 0.16 s, below it
        private const float BeforePauseValue = 0.5f;
        private const float DuringPauseValue = 0.25f;

        private GameObject _gameObject;
        private StreamingAudioPlayer _player;
        private int _started;
        private int _interrupted;

        [SetUp]
        public void SetUp()
        {
            StreamingAudioPlayer.SetGlobalTestMode(true);
            _gameObject = new GameObject("TestAudioPlayer");
            _gameObject.AddComponent<AudioSource>();
            _player = _gameObject.AddComponent<StreamingAudioPlayer>();
            _started = _interrupted = 0;
            _player.OnPlaybackStarted.AddListener(() => _started++);
            _player.OnPlaybackInterrupted.AddListener(() => _interrupted++);
        }

        [TearDown]
        public void TearDown()
        {
            if (_gameObject != null)
                UnityEngine.Object.DestroyImmediate(_gameObject);
            StreamingAudioPlayer.SetGlobalTestMode(false);
        }

        [Test]
        public void ServerEndDuringPause_DoesNotCompleteTheTurn()
        {
            StartTalking();
            _player.PausePlayback();

            _player.MarkServerStreamEnd();

            Assert.IsFalse(_player.EvaluateAutoComplete(true, bufferEmpty: true, timeSinceLastData: 0f),
                "The turn was closed while the coach was open: the rest of the reply is dropped and the NPC does not " +
                "finish its sentence after the coach closes.");
        }

        [Test]
        public void SafetyNetDuringPause_DoesNotCompleteTheTurn()
        {
            StartTalking();
            _player.PausePlayback();

            Assert.IsFalse(_player.EvaluateAutoComplete(true, bufferEmpty: true, timeSinceLastData: 600f),
                "A long coach pause closed the turn on the safety net: the NPC does not finish its sentence after the " +
                "coach closes.");
        }

        [Test]
        public void ServerEndAfterResume_CompletesTheTurn()
        {
            StartTalking();
            _player.PausePlayback();
            _player.MarkServerStreamEnd();

            _player.ResumePlayback();

            Assert.IsTrue(_player.EvaluateAutoComplete(true, bufferEmpty: true, timeSinceLastData: 0f),
                "After the resume a drained reply with a server end must complete, or the NPC keeps talking forever.");
        }

        [Test]
        public void ShortReplyEndedDuringPause_StartsOnlyAfterResume()
        {
            _player.StartStream(SampleRate);
            _player.AddAudioData(new float[ShortReplySamples]);
            _player.PausePlayback();

            _player.MarkServerStreamEnd();
            Assert.AreEqual(0, _started,
                "A short reply started while the coach was open: ReactionStarted and lipsync run during the pause.");

            _player.ResumePlayback();
            Assert.AreEqual(1, _started, "A short reply the server ended during the pause was never played after it.");
        }

        /// <summary>
        /// NpcAudioPlayer queues a training pause's audio in the decoder and flushes it after the resume, so the whole
        /// reply can reach the player after the server end. A short reply then never reached the start threshold.
        /// </summary>
        [Test]
        public void ShortReplyFlushedAfterResume_Plays()
        {
            _player.StartStream(SampleRate);
            _player.PausePlayback();
            _player.MarkServerStreamEnd();
            _player.ResumePlayback();

            _player.AddAudioData(new float[ShortReplySamples]);

            Assert.AreEqual(1, _started,
                "A short reply that arrived during the coach pause was never played: the NPC stays silent after the coach closes.");
        }

        [Test]
        public void ChunkReceivedDuringPause_IsKeptAndPlaysAfterResume()
        {
            StartTalking();
            _player.PausePlayback();
            _player.AddAudioData(Filled(SampleRate / 10, DuringPauseValue));
            var buffered = _player.BufferLevel;

            var duringPause = new float[1024];
            _player.FillAudioBuffer(duringPause, 1);
            Assert.That(duringPause, Is.All.EqualTo(0f), "Audio was heard while the coach was open.");
            Assert.AreEqual(buffered, _player.BufferLevel, "The pause consumed buffered audio: part of the reply is lost.");

            _player.MarkServerStreamEnd();
            _player.ResumePlayback();

            var heard = new float[SamplesAbovePrimingThreshold + SampleRate / 10];
            _player.FillAudioBuffer(heard, 1);
            Assert.AreEqual(BeforePauseValue, heard[SamplesAbovePrimingThreshold - 200], 1e-6f,
                "The audio from before the pause did not play first after the resume.");
            Assert.AreEqual(DuringPauseValue, heard[SamplesAbovePrimingThreshold + 200], 1e-6f,
                "The chunk that arrived during the pause did not play after the resume: the NPC stops mid-sentence.");
        }

        /// <summary>
        /// A ReactionTerminator or a scene switch while the coach is open stops the NPC during the pause. That stop must
        /// close the turn at once and stay final: the rest of the reply, queued in the decoder during the pause, must not
        /// play after the resume. Same order as production: NpcAudioPlayer.StopAllAudio stops the player, NpcClientBase's
        /// teardown ends the processor's stream, then NpcAudioPlayer.ResumePlayback resumes the player and the decoder.
        /// </summary>
        [Test]
        public void TerminateDuringPause_ClosesTheTurn_AndNothingPlaysAfterResume()
        {
            const int OpusSampleRate = 48000;
            var sentence = AudioStreamProcessorLateChunkRaceTests.BuildRealOpusOggStream(200, framesPerPage: 1);
            var half = OffsetOfOggPage(sentence, 2 + 100);
            using var processor = new AudioStreamProcessor(_player, opusBitrate: 24000, bufferDuration: 0.5f, isVerboseLogging: false);

            processor.StartAudioStream(isOpus: true, sampleRate: OpusSampleRate);
            processor.ProcessReceivedAudio(sentence.Take(half).ToArray());
            Assert.AreEqual(1, _started, "Precondition: 2 s of audio starts playback before the pause.");

            processor.PauseDecoding();
            _player.PausePlayback();
            processor.ProcessReceivedAudio(sentence.Skip(half).ToArray());

            _player.StopPlayback();
            processor.EndAudioStream();
            Assert.AreEqual(1, _interrupted,
                "A stop during the coach pause did not close the turn: the rule system waits for a ReactionFinished.");

            _player.ResumePlayback();
            processor.ResumeDecoding();

            var output = new float[4096];
            _player.FillAudioBuffer(output, 1);
            Assert.IsFalse(_player.IsStreamActive,
                "The reply stopped during the coach pause was re-opened after the resume: the NPC talks on after a " +
                "ReactionTerminator or scene switch.");
            Assert.That(output, Is.All.EqualTo(0f),
                "The reply stopped during the coach pause was heard after the resume.");
            Assert.AreEqual(1, _started, "The stopped reply reported a second start after the resume.");
        }

        /// <summary>
        /// An answer was under way when the coach opened. Its stream threw the pause away, so the NPC talked through
        /// the open coach as soon as the headset lost and regained focus.
        /// </summary>
        [Test]
        public void AnAnswerThatStartsDuringThePause_WaitsForTheResume()
        {
            var player = HostedPlayer();
            var started = 0;
            player.OnPlaybackStarted.AddListener(() => started++);
            player.PausePlayback();

            player.StartStream(SampleRate);

            Assert.IsTrue(player.IsPausedForReason(PauseReason.External), "A new answer ended the pause: the NPC talks through the open coach.");
            Assert.AreEqual(AudioPipelineState.Paused, player.PipelineState);

            player.PausePlayback(PauseReason.OsFocusLoss);
            player.ResumePlayback(PauseReason.OsFocusLoss);
            Assert.AreEqual(AudioPipelineState.Paused, player.PipelineState, "Regaining focus ended the pause of the coach.");

            player.PauseIsOn = false;
            player.ResumePlayback();
            player.AddAudioData(Filled(SamplesAbovePrimingThreshold, DuringPauseValue));

            Assert.AreEqual(AudioPipelineState.Streaming, player.PipelineState);
            Assert.AreEqual(1, started, "The answer that waited for the coach was never played.");
        }

        /// <summary>A headset that was off can leave a pause behind that nobody ends. That must not mute the next answer.</summary>
        [Test]
        public void APauseNobodyEnds_DoesNotMuteTheNextAnswer()
        {
            var player = HostedPlayer();
            player.PausePlayback();
            player.PausePlayback(PauseReason.OsApplicationPause);
            player.PauseIsOn = false;

            player.StartStream(SampleRate);

            Assert.AreEqual(AudioPipelineState.Streaming, player.PipelineState, "A pause that was over kept the NPC silent.");
        }

        private HostedPauseAudioPlayer HostedPlayer() => _gameObject.AddComponent<HostedPauseAudioPlayer>();

        /// <summary>As in the Training Platform: the host knows whether its own pause is still on.</summary>
        private class HostedPauseAudioPlayer : StreamingAudioPlayer
        {
            public bool PauseIsOn { get; set; } = true;

            protected override bool IsPauseStillOn(PauseReason reason) => reason == PauseReason.External && PauseIsOn;
        }

        [Test]
        public void StopDuringPause_ClosesTheTurnAtOnce()
        {
            StartTalking();
            _player.PausePlayback();
            _player.MarkServerStreamEnd();

            _player.StopPlayback();

            Assert.AreEqual(1, _interrupted,
                "A stop during the coach pause waited for the resume: the reaction is not finished while the coach is open.");
            _player.ResumePlayback();
            Assert.AreEqual(1, _started, "The stopped reply started again after the resume.");
            Assert.AreEqual(AudioPipelineState.Idle, _player.PipelineState,
                "A reply stopped during the coach pause was set back to Streaming by the resume: the player reports a " +
                "turn that no longer exists.");
        }

        /// <summary>
        /// The coach stops the NPC during the pause and a new turn starts before the resume. Production order: the
        /// decoder is paused, so the new turn's bytes are queued behind the old reply's rest. After the resume only the
        /// new answer may be heard, whole: the old Opus must not be decoded into the new stream.
        /// </summary>
        [Test]
        public void StopAndNewStreamDuringPause_NoOldAudioPlays()
        {
            const int OpusSampleRate = 48000;
            var sentence = AudioStreamProcessorLateChunkRaceTests.BuildRealOpusOggStream(200, framesPerPage: 1);
            var half = OffsetOfOggPage(sentence, 2 + 100);
            using var processor = new AudioStreamProcessor(_player, opusBitrate: 24000, bufferDuration: 0.5f, isVerboseLogging: false);

            processor.StartAudioStream(isOpus: true, sampleRate: OpusSampleRate);
            processor.ProcessReceivedAudio(sentence.Take(half).ToArray());
            Assert.AreEqual(1, _started, "Precondition: 2 s of audio starts playback before the pause.");

            processor.PauseDecoding();
            _player.PausePlayback();
            processor.ProcessReceivedAudio(sentence.Skip(half).ToArray());

            _player.StopPlayback();
            processor.StartAudioStream(isOpus: true, sampleRate: OpusSampleRate);
            processor.ProcessReceivedAudio(AudioStreamProcessorLateChunkRaceTests.BuildRealOpusOggStream(50, framesPerPage: 1));

            _player.ResumePlayback();
            processor.ResumeDecoding();

            Assert.That(_player.BufferLevel, Is.InRange(0.95f, 1.05f),
                "After a stop and a new turn during the coach pause the player did not get exactly the new 1 s answer: " +
                "the old reply's Opus was decoded into the new stream (the NPC says the rest of the stopped sentence, or " +
                "the new answer is garbled).");
        }

        private static int OffsetOfOggPage(byte[] ogg, int pageIndex)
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

            throw new ArgumentException($"The stream has no OGG page {pageIndex}.");
        }

        private void StartTalking()
        {
            _player.StartStream(SampleRate);
            _player.AddAudioData(Filled(SamplesAbovePrimingThreshold, BeforePauseValue));
            Assert.AreEqual(1, _started, "Precondition: the reply plays before the pause.");
        }

        private static float[] Filled(int count, float value)
        {
            var samples = new float[count];
            for (var i = 0; i < count; i++)
                samples[i] = value;
            return samples;
        }
    }
}
