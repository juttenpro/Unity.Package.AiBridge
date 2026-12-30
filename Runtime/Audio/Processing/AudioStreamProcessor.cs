using System;
using System.Collections.Generic;
using Tsc.AIBridge.Audio.Capture;
using Tsc.AIBridge.Audio.Codecs;
using Tsc.AIBridge.Audio.Playback;
using UnityEngine;
using Tsc.AIBridge.Core;

namespace Tsc.AIBridge.Audio.Processing
{
    /// <summary>
    /// AUDIO STREAM PROCESSOR - Central audio pipeline for encoding and decoding.
    /// 
    /// PRIMARY RESPONSIBILITY:
    /// Manages all audio format conversions and codec operations.
    /// Bridge between Unity's AudioClip format and network-ready Opus format.
    /// 
    /// WHAT THIS CLASS DOES:
    /// - Encodes microphone PCM to Opus (64kbps) for upload
    /// - Decodes received Opus/OGG streams to PCM for playback
    /// - Manages audio buffering for RuleSystem validation
    /// - Handles session-based audio state
    /// 
    /// WHAT THIS CLASS DOES NOT DO:
    /// - Microphone access (delegated to Unity's Microphone API)
    /// - Network transmission (handled by NetworkMessageController)
    /// - Playback to speakers (handled by StreamingAudioPlayer)
    /// - Interruption detection (handled by InterruptionController)
    /// 
    /// AUDIO FORMATS:
    /// - Input: 48kHz mono PCM from microphone
    /// - Upload: Raw Opus frames (64kbps)
    /// - Download: Opus/OGG stream from server
    /// - Output: 48kHz mono PCM to StreamingAudioPlayer
    /// 
    /// KEY COMPONENTS:
    /// - OpusAudioEncoder: PCM to Opus encoding (for upload)
    /// - OpusStreamDecoder: Queue-based Opus to PCM decoding (for playback)
    ///
    /// QUEUE BUFFERING:
    /// Supports buffering raw Opus chunks for NpcAudioPlayer's queue system:
    /// - StartBufferingForQueue(): Begin buffering incoming chunks (don't decode yet)
    /// - ReleaseBufferedAudio(): Flush buffer, start decoding and playback
    /// - ClearBufferedAudio(): Discard buffer without playing
    /// - IsBufferingForQueue: Check if currently buffering
    /// This allows AI streaming audio to wait behind scripted audio in Queue mode.
    ///
    /// DEPENDENCIES:
    /// - StreamingAudioPlayer: For audio playback
    /// - OpusSharp: Opus codec library
    /// - ConversationSession: Session tracking
    /// </summary>
    public class AudioStreamProcessor : IDisposable
    {
        public bool IsEncoding => _opusEncoder != null && _opusEncoder.IsRecording;
        public bool IsStreamingAudio => _isStreamingAudio;

        // Events
        public event Action<byte[]> OnOpusAudioEncoded;
        public event Action OnPlaybackStarted;
        public event Action OnPlaybackComplete;

        private OpusAudioEncoder _opusEncoder;
        private OpusStreamDecoder _opusStreamDecoder; // Decoder - no stream boundaries!
        private StreamingAudioPlayer _audioPlayer;
        private AudioRingBuffer _audioBuffer;

        // State
        private bool _isStreamingAudio;
        private bool _isOpusStream;
        private readonly object _streamLock = new();

        // Current audio session
        private ConversationSession _currentSession;
        private readonly bool _isVerboseLogging;
        private bool _isDisposed;

        // Audio buffering for RuleSystem validation flow
        private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _audioQueue = new();
        private bool _isBuffering;
        private readonly object _bufferLock = new();

        // Decoding pause for training scenarios (PauseManager integration)
        // Queues Opus data during pause instead of decoding to PCM
        // 24x more memory efficient than buffering decoded PCM samples
        private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _pausedOpusQueue = new();
        private bool _isDecodingPaused;
        private readonly object _pauseLock = new();

        // Queue buffering for NpcAudioPlayer queue system
        // Buffers raw Opus data when waiting in queue (e.g., scripted audio playing first)
        private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _queueBufferedOpusQueue = new();
        private bool _isBufferingForQueue;
        private readonly object _queueBufferLock = new();

        // Constants for periodic logging and size estimation
        private const int BUFFER_LOG_INTERVAL = 50; // Log every Nth buffer operation (~1 second at 50 chunks/sec)
        private const int AVERAGE_OPUS_CHUNK_SIZE = 350; // Bytes - average size for 64kbps @ 20ms frames

        /// <summary>
        /// Window within which late-arriving audio chunks (received after EndAudioStream)
        /// trigger an auto-resume of the stream instead of being silently dropped.
        ///
        /// Production rationale: TTS providers like Voxtral/Cartesia occasionally pause
        /// chunk delivery for 1-3s mid-stream. The StreamingAudioPlayer safety-net timeout
        /// (1.87s with no data, no server signal) then fires StopPlayback → OnPlaybackComplete
        /// → ResetAudioStateForNextTurn → this.EndAudioStream(). If chunks resume seconds
        /// later (because the server WAS still streaming), they would hit !_isStreamingAudio
        /// and be discarded without log or counter. Five seconds covers typical Voxtral dips
        /// without permanently keeping the stream open if the user has moved on.
        /// </summary>
        private const double ResumeWindowSeconds = 5.0;

        /// <summary>
        /// Timestamp of the most recent EndAudioStream call. Used to decide whether an
        /// incoming chunk falls inside the auto-resume window.
        /// </summary>
        private DateTime _lastEndAudioStreamTime = DateTime.MinValue;

        /// <summary>
        /// Cumulative count of audio bytes received via ProcessReceivedAudio after
        /// EndAudioStream AND outside the auto-resume window — bytes that could not be
        /// recovered and were silently lost from the audio output.
        ///
        /// Production observability: should be 0 on a healthy turn. A non-zero value
        /// indicates either a late-chunk arrival outside the resume window or a chunk
        /// while the player pipeline was shutting down. The value is reset on each new
        /// StartAudioStream so it reflects per-turn loss.
        /// </summary>
        public long DroppedBytesAfterStreamEnd { get; private set; }

        /// <summary>
        /// Test seam — forces <see cref="_lastEndAudioStreamTime"/> to a specific value so
        /// tests can verify the "outside resume window" drop path without sleeping for seconds.
        /// Visible only to the package's own test assembly via [InternalsVisibleTo]; never call
        /// from production code.
        /// </summary>
        internal void ForceLastEndTimeForTest(DateTime when) => _lastEndAudioStreamTime = when;

        /// <summary>
        /// Initializes the audio processor with required components and settings.
        /// </summary>
        public AudioStreamProcessor(StreamingAudioPlayer audioPlayer, int opusBitrate = 24000, float bufferDuration = 0.5f, bool isVerboseLogging = false)
        {
            _isVerboseLogging = isVerboseLogging;
            _audioPlayer = audioPlayer; // Can be null for encoding-only mode (e.g., SpeechInputHandler)
            
            if(_isVerboseLogging)
                Debug.Log($"[AudioStreamProcessor] Audio mode: Opus, Playback: {(audioPlayer != null ? "Enabled" : "Disabled (encoding-only)")}");
            
            try
            {
                // Initialize Opus encoder (normal class now)
                _opusEncoder = new OpusAudioEncoder(MicrophoneCapture.Frequency, 1, opusBitrate, isVerboseLogging);
                _opusEncoder.OnAudioEncoded += HandleEncodedAudio;

                if(_isVerboseLogging)
                    Debug.Log("[AudioStreamProcessor] OpusAudioEncoder initialized successfully");

                // Only initialize decoder and playback events if audioPlayer is provided
                if (_audioPlayer != null)
                {
                    // Initialize SIMPLIFIED OGG/Opus stream decoder (normal class now)
                    _opusStreamDecoder = new OpusStreamDecoder(isVerboseLogging);
                    _opusStreamDecoder.OnAudioDecoded += HandleDecodedAudio;

                    if(_isVerboseLogging)
                        Debug.Log($"[AudioStreamProcessor] OpusStreamDecoder initialized - using continuous stream mode");
                    
                    // Subscribe to playback events
                    StreamingAudioPlayer.OnPlaybackStartedStatic += HandlePlaybackStarted;
                    _audioPlayer.OnPlaybackComplete.AddListener(HandlePlaybackComplete);
                }
                else if(_isVerboseLogging)
                {
                    Debug.Log("[AudioStreamProcessor] Running in encoding-only mode (no decoder/playback)");
                }
                
                if(_isVerboseLogging)
                    Debug.Log("[AudioStreamProcessor] Initialization complete");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[AudioStreamProcessor] Initialization failed: {ex.Message}\n{ex.StackTrace}");
                throw;
            }
        }
        
        /// <summary>
        /// Start encoding audio with a new session.
        /// ALWAYS starts in buffering mode to handle:
        /// - RuleSystem approval delay (frames)
        /// - WebSocket reconnect scenarios
        /// - Session startup confirmation wait
        /// - Interruption detection period
        /// - Network latency compensation
        /// </summary>
        public ConversationSession StartEncoding()
        {
            if(_isVerboseLogging)
                Debug.Log("[AudioStreamProcessor] StartEncoding called");

            // NOTE: Session is now created externally by ConversationSessionManager
            // We should NOT create our own session here anymore
            // The session will be set via SetCurrentSession()

            // ALWAYS start in buffering mode
            // This is the default behavior - audio is buffered until FlushBuffer() is called
            lock (_bufferLock)
            {
                _isBuffering = true;
                _audioQueue.Clear(); // Clear any leftover data from previous session
                if (_isVerboseLogging)
                    Debug.Log("[AudioStreamProcessor] Started in BUFFERING mode (default) - audio will be queued until FlushBuffer()");
            }

            // Start Opus encoder
            if (_opusEncoder != null)
            {
                if(_isVerboseLogging)
                    Debug.Log($"[AudioStreamProcessor] Calling _opusEncoder.StartRecording()...");

                _opusEncoder.StartRecording();
                if(_isVerboseLogging)
                    Debug.Log($"[AudioStreamProcessor] Opus encoder started - IsRecording: {_opusEncoder.IsRecording}");
            }
            else
            {
                Debug.LogError("[AudioStreamProcessor] OpusEncoder is null - cannot start recording!");
            }
            // DON'T start OGG wrapper - we send raw Opus frames to backend

            return _currentSession; // Return the externally set session
        }
        
        /// <summary>
        /// Set the current audio session for this processor
        /// Called by SimpleSessionManager when a new session is created
        /// </summary>
        public void SetCurrentSession(ConversationSession session)
        {
            if (_currentSession != null && _currentSession != session)
            {
                // Session replacement is normal when quickly pressing PTT - not a warning condition
                if (_isVerboseLogging)
                    Debug.Log($"[AudioStreamProcessor] Replacing session {_currentSession.RequestId} with {session?.RequestId}");
            }

            _currentSession = session;
            if (_isVerboseLogging && session != null)
                Debug.Log($"[AudioStreamProcessor] 📌 SESSION SET: {session.RequestId} for NPC: {session.NpcName}");
        }
        
        /// <summary>
        /// Stop encoding audio
        /// </summary>
        public void StopEncoding()
        {
            _opusEncoder?.StopRecording();
            // DON'T end OGG stream - we're not using it
        }

        /// <summary>
        /// Enable audio buffering mode (for RuleSystem validation flow).
        /// Audio will be queued instead of fired via OnOpusAudioEncoded event.
        /// NOTE: Since StartEncoding() now buffers by default, this method is idempotent
        /// and safe to call multiple times. It does NOT clear the queue.
        /// </summary>
        public void StartBuffering()
        {
            lock (_bufferLock)
            {
                if (!_isBuffering)
                {
                    _isBuffering = true;
                    if (_isVerboseLogging)
                        Debug.Log("[AudioStreamProcessor] Buffering mode enabled - audio will be queued");
                }
                else
                {
                    if (_isVerboseLogging)
                        Debug.Log($"[AudioStreamProcessor] Already buffering ({_audioQueue.Count} chunks) - ignoring duplicate call");
                }
            }
        }

        /// <summary>
        /// Approve buffered audio and flush to WebSocket.
        /// Disables buffering mode and fires OnOpusAudioEncoded for all queued chunks.
        /// </summary>
        public void FlushBuffer()
        {
            lock (_bufferLock)
            {
                if (!_isBuffering)
                {
                    Debug.LogWarning("[AudioStreamProcessor] FlushBuffer called but not in buffering mode!");
                    return;
                }

                var chunkCount = _audioQueue.Count;
                if (_isVerboseLogging)
                    Debug.Log($"[AudioStreamProcessor] Flushing {chunkCount} buffered audio chunks");

                // Fire event for all buffered chunks
                while (_audioQueue.TryDequeue(out var audioData))
                {
                    OnOpusAudioEncoded?.Invoke(audioData);
                }

                _isBuffering = false;

                if (_isVerboseLogging)
                    Debug.Log($"[AudioStreamProcessor] Buffer flushed - {chunkCount} chunks sent");
            }
        }

        /// <summary>
        /// Hands the buffered audio to the caller instead of sending it. Buffering goes on, like after
        /// <see cref="DiscardBuffer"/>. For a finished recording: the next one empties this buffer.
        /// </summary>
        public IReadOnlyList<byte[]> TakeBuffer()
        {
            lock (_bufferLock)
            {
                var taken = _audioQueue.ToArray();
                _audioQueue.Clear();
                return taken;
            }
        }

        /// <summary>
        /// Discard buffered audio without sending.
        /// Clears the queue but PRESERVES buffering mode (for retry/next attempt).
        /// </summary>
        public void DiscardBuffer()
        {
            lock (_bufferLock)
            {
                if (!_isBuffering)
                {
                    Debug.LogWarning("[AudioStreamProcessor] DiscardBuffer called but not in buffering mode!");
                    return;
                }

                var discardedCount = _audioQueue.Count;
                _audioQueue.Clear();
                // NOTE: Keep _isBuffering = true so system can buffer again
                // Use case: RuleSystem rejection, failed interruption - need to retry

                if (_isVerboseLogging)
                    Debug.Log($"[AudioStreamProcessor] Buffer discarded - {discardedCount} chunks dropped, buffering mode preserved");
            }
        }

        /// <summary>
        /// Check if currently in buffering mode
        /// </summary>
        public bool IsBuffering => _isBuffering;
        
        /// <summary>
        /// Process audio data from recorder
        /// HOT PATH: Called ~50x/second - NO Debug.Log allowed!
        /// </summary>
        public void ProcessRecordingData(float[] samples)
        {
            // Fast path: Check encoding state
            if (_opusEncoder == null)
            {
                if (_isVerboseLogging)
                    Debug.LogWarning("[AudioStreamProcessor] OpusEncoder is null - audio will be ignored");
                return;
            }

            if (!_opusEncoder.IsRecording)
            {
                // This is normal after interruption - don't spam logs
                // Samples keep coming in briefly after encoder stops
                return;
            }

            // Always use Opus encoding - redundant check removed for performance
            _opusEncoder.ProcessAudioData(samples);
        }
        
        // REMOVED: TryGetEncodedAudio - no longer needed after removing queue-based architecture
        // Audio is now sent directly via OnOpusAudioEncoded event
        
        /// <summary>
        /// Handle encoded audio from Opus encoder
        /// HOT PATH: Called ~50x/second - NO Debug.Log allowed!
        /// </summary>
        private void HandleEncodedAudio(byte[] encodedData)
        {
            if (encodedData == null || encodedData.Length == 0)
            {
                if (_isVerboseLogging)
                    Debug.LogWarning("[AudioStreamProcessor] HandleEncodedAudio received null or empty data!");
                return;
            }

            lock (_bufferLock)
            {
                if (_isBuffering)
                {
                    // Buffer mode: Queue audio for later validation
                    _audioQueue.Enqueue(encodedData);

                    // Periodic logging only (every 50 chunks = ~1 second)
                    if (_isVerboseLogging && _audioQueue.Count % BUFFER_LOG_INTERVAL == 0)
                    {
                        Debug.Log($"[AudioStreamProcessor] Buffered {_audioQueue.Count} audio chunks");
                    }
                    return;
                }
            }

            // Direct mode: Fire event immediately (validation already approved or not needed)
            if (OnOpusAudioEncoded != null)
            {
                OnOpusAudioEncoded.Invoke(encodedData);
            }
            else if (_isVerboseLogging)
            {
                Debug.LogError($"[AudioStreamProcessor] ❌ NO LISTENERS for OnOpusAudioEncoded - {encodedData.Length} bytes LOST!");
            }
        }
        
        
        /// <summary>
        /// True when this processor still has a stream open that its player has already stopped.
        /// </summary>
        /// <remarks>
        /// Callers stop the player directly (NpcAudioPlayer's Replace mode and StopAllAudio, a terminated
        /// reaction, RequestShutdown). A stop after OnPlaybackStarted raises OnPlaybackInterrupted, and
        /// NpcClientBase's teardown then closes this stream. A stop inside the 250 ms priming window raises
        /// nothing, on purpose (no turn was opened, so none may be closed), so nothing told this processor.
        /// The stream stayed open here: the next StartAudioStream returned "already active", the player kept
        /// its forced stop and the NPC was silent for the rest of the lesson (VR Agressietraining, 2026-12).
        /// Not folded into <see cref="IsStreamingAudio"/>: NpcClientBase reads that inside the player's own
        /// stop (safety-net defer), where the player is closed for a moment while the stream must stay open.
        /// </remarks>
        private bool IsOpenStreamStoppedByPlayer =>
            _isStreamingAudio && _audioPlayer != null && !_audioPlayer.IsStreamActive;

        /// <summary>
        /// Closes a stream the player has already stopped, without flushing (its audio was cut off) and without
        /// stopping the player again (no second stop, no events). Caller holds <see cref="_streamLock"/>.
        /// </summary>
        private void CloseStreamStoppedByPlayer()
        {
            _isStreamingAudio = false;
            _opusStreamDecoder?.Reset();
            Debug.LogWarning("[AudioStreamProcessor] The player was stopped before its playback started (an interrupt " +
                             "in the priming window): the audio stream is closed here, so the next one starts clean.");
        }

        /// <summary>
        /// Start streaming received audio
        /// </summary>
        public void StartAudioStream(bool isOpus, int sampleRate = 48000)
        {
            // Block new streams if the audio player is shut down
            if (_audioPlayer != null && _audioPlayer.PipelineState == AudioPipelineState.ShuttingDown)
            {
                if (_isVerboseLogging)
                    Debug.Log("[AudioStreamProcessor] StartAudioStream blocked - player pipeline is shut down");
                return;
            }

            lock (_streamLock)
            {
                if (IsOpenStreamStoppedByPlayer)
                    CloseStreamStoppedByPlayer();

                if (_isStreamingAudio)
                {
                    if (_isVerboseLogging)
                        Debug.Log("[AudioStreamProcessor] Audio stream already active");
                    return;
                }
                
                _isStreamingAudio = true;
                _isOpusStream = isOpus;

                // A new stream during a pause: what was queued belongs to the stream before it.
                DropAudioQueuedDuringPause("a new stream started");

                // Reset per-turn observability counter. Late-chunk drops from a previous turn
                // should not bleed into the current turn's reporting.
                DroppedBytesAfterStreamEnd = 0;
                _lastEndAudioStreamTime = DateTime.MinValue;

                // Reset decoder for clean state - each TTS response is a new OGG stream
                // Without this, the parser tries to decode OpusHead/OpusTags of the new stream
                // as audio packets, causing Opus decode error -4
                _opusStreamDecoder?.Reset();

                if (_audioPlayer != null)
                {
                    // Start streaming with appropriate sample rate
                    _audioPlayer.StartStream(sampleRate);

                    if (_isVerboseLogging)
                        Debug.Log($"[AudioStreamProcessor] Started audio stream - Opus: {isOpus}, Sample rate: {sampleRate}Hz, decoder reset");
                }
            }
        }
        
        /// <summary>
        /// Process received audio data
        /// HOT PATH: Called for every incoming audio chunk - NO Debug.Log allowed!
        /// </summary>
        public void ProcessReceivedAudio(byte[] audioData)
        {
            if (audioData == null || audioData.Length == 0)
            {
                if (_isVerboseLogging)
                    Debug.LogWarning("[AudioStreamProcessor] ProcessReceivedAudio called with null/empty data");
                return;
            }

            // Discard audio data if player pipeline is shut down
            if (_audioPlayer != null && _audioPlayer.PipelineState == AudioPipelineState.ShuttingDown)
                return;

            // Check if buffering for queue (waiting for other audio to finish)
            // Queue Opus data until NpcAudioPlayer releases the stream
            if (_isBufferingForQueue)
            {
                // Clone the data to prevent buffer reuse issues
                var clonedData = new byte[audioData.Length];
                System.Buffer.BlockCopy(audioData, 0, clonedData, 0, audioData.Length);
                _queueBufferedOpusQueue.Enqueue(clonedData);

                // Periodic logging to track queue size
                if (_isVerboseLogging && _queueBufferedOpusQueue.Count % BUFFER_LOG_INTERVAL == 0)
                {
                    var queueSizeKB = _queueBufferedOpusQueue.Count * AVERAGE_OPUS_CHUNK_SIZE / 1024;
                    Debug.Log($"[AudioStreamProcessor] Queued Opus for playback queue: {_queueBufferedOpusQueue.Count} chunks (~{queueSizeKB}KB)");
                }
                return;
            }

            // Check if decoding is paused (PauseManager integration)
            // Queue Opus data instead of decoding - 24x more memory efficient than PCM buffering
            if (_isDecodingPaused)
            {
                // Clone the data to prevent buffer reuse issues
                var clonedData = new byte[audioData.Length];
                System.Buffer.BlockCopy(audioData, 0, clonedData, 0, audioData.Length);
                _pausedOpusQueue.Enqueue(clonedData);

                // Periodic logging to track queue size during long pauses
                if (_isVerboseLogging && _pausedOpusQueue.Count % BUFFER_LOG_INTERVAL == 0)
                {
                    var queueSizeKB = _pausedOpusQueue.Count * audioData.Length / 1024;
                    Debug.Log($"[AudioStreamProcessor] Queued Opus during pause: {_pausedOpusQueue.Count} chunks (~{queueSizeKB}KB)");
                }
                return;
            }

            lock (_streamLock)
            {
                // The rest of a stream the player stopped in its priming window: dropped (and counted) below,
                // instead of filling a player that outputs silence and opening a turn nobody hears.
                if (IsOpenStreamStoppedByPlayer)
                    CloseStreamStoppedByPlayer();

                if (!_isStreamingAudio)
                {
                    // Robust late-chunk handling. In production, the safety-net timeout in
                    // StreamingAudioPlayer (1.87s of no data → StopPlayback → OnPlaybackComplete →
                    // NpcClientBase.ResetAudioStateForNextTurn → this.EndAudioStream()) often
                    // fires while the TTS server is still streaming. The previous code dropped
                    // the late chunks silently, losing ~50% of the audio in observed sessions
                    // (Voxtral incident 2026-05-13 17:42: 30748 bytes sent, ~14000 played back).
                    //
                    // We now auto-resume the stream within a bounded window. Outside the window
                    // (the user has moved on, or the pipeline is shutting down) we still drop,
                    // but loudly — bytes counted in DroppedBytesAfterStreamEnd so production
                    // can observe silent loss instead of guessing.
                    var secondsSinceEnd = (DateTime.UtcNow - _lastEndAudioStreamTime).TotalSeconds;
                    var playerCanResume = _audioPlayer != null
                                          && _audioPlayer.PipelineState != Playback.AudioPipelineState.ShuttingDown
                                          && _audioPlayer.PipelineState != Playback.AudioPipelineState.Destroyed;

                    if (_isOpusStream && secondsSinceEnd < ResumeWindowSeconds && playerCanResume)
                    {
                        Debug.LogWarning($"[AudioStreamProcessor] Late chunk ({audioData.Length} bytes) arrived " +
                                         $"{secondsSinceEnd:F2}s after EndAudioStream — resuming playback so " +
                                         "audio is not silently lost (production-safe recovery for TTS-provider " +
                                         "chunk-rate dips that triggered the client safety-net early).");

                        _isStreamingAudio = true;
                        _audioPlayer.ResumePlaybackForLateChunks();
                        // Fall through to normal processing below.
                    }
                    else
                    {
                        DroppedBytesAfterStreamEnd += audioData.Length;
                        var reason = !_isOpusStream ? "non-opus stream"
                                     : !playerCanResume ? "player pipeline shut down"
                                     : _lastEndAudioStreamTime == DateTime.MinValue ? "stream was stopped (interrupted), not ended"
                                     : "outside resume window";
                        Debug.LogWarning($"[AudioStreamProcessor] Dropped {audioData.Length} bytes after stream end " +
                                         $"(total dropped this turn: {DroppedBytesAfterStreamEnd}). Reason: {reason}.");
                        return;
                    }
                }

                if (_isOpusStream)
                {
                    if (_opusStreamDecoder == null)
                    {
                        Debug.LogError("[AudioStreamProcessor] OpusStreamDecoder is null!");
                        return;
                    }

                    // Process through Opus decoder
                    _opusStreamDecoder.ProcessData(audioData);
                }
                else
                {
                    Debug.LogError("[AudioStreamProcessor] Non-Opus audio not supported");
                }
            }
        }
        
        /// <summary>
        /// Handle decoded audio from Opus decoder
        /// </summary>
        private void HandleDecodedAudio(float[] decodedSamples)
        {
            if (decodedSamples != null && decodedSamples.Length > 0)
            {
                if (_audioPlayer != null)
                {
                    _audioPlayer.AddAudioData(decodedSamples);
                    
                }
                else
                {
                    Debug.LogWarning($"[AudioStreamProcessor] No player available - dropped {decodedSamples.Length} samples");
                }
            }
        }
        
        /// <summary>
        /// End the audio stream
        /// CRITICAL FIX: ALWAYS call AudioPlayer.EndStream() to reset playback state!
        /// This fixes turn 2+ metrics not being displayed due to _isPlaybackStarted staying true.
        /// </summary>
        public void EndAudioStream()
        {
            DropAudioQueuedDuringPause("the stream ended");

            lock (_streamLock)
            {
                if (!_isStreamingAudio)
                {
                    // CRITICAL FIX: Still call EndStream() on AudioPlayer to reset playback state!
                    // Without this, _isPlaybackStarted stays true from previous turn, breaking turn 2+ metrics
                    if (_audioPlayer != null)
                    {
                        _audioPlayer.EndStream();
                        Debug.Log("[AudioStreamProcessor] EndAudioStream called without active stream - still calling EndStream() to reset playback state");
                    }
                    else
                    {
                        Debug.LogWarning("[AudioStreamProcessor] EndAudioStream called without active stream and no AudioPlayer");
                    }
                    return;
                }
                
                if (_isVerboseLogging)
                    Debug.Log("[AudioStreamProcessor] Ending audio stream - flushing decoder buffers");

                try
                {
                    // Flush the Opus decoder to ensure last audio is processed
                    if (_isOpusStream && _opusStreamDecoder != null)
                    {
                        var remainingAudio = _opusStreamDecoder.FlushRemainingAudio();
                        if (remainingAudio != null && remainingAudio.Length > 0)
                        {
                            _audioPlayer?.AddAudioData(remainingAudio);

                            if (_isVerboseLogging)
                                Debug.Log($"[AudioStreamProcessor] Flushed {remainingAudio.Length} remaining samples to player");
                        }
                        else if (_isVerboseLogging)
                        {
                            Debug.Log("[AudioStreamProcessor] No remaining audio to flush");
                        }
                    }
                }
                catch (Exception ex)
                {
                    // FlushRemainingAudio can throw on corrupt Opus packets (e.g., iOS decode error -4)
                    // Must not prevent stream state cleanup — otherwise next turn hangs
                    Debug.LogWarning($"[AudioStreamProcessor] FlushRemainingAudio failed (non-fatal): {ex.Message}");
                }
                finally
                {
                    // CRITICAL: Always reset stream state regardless of flush success
                    // Without this, _isStreamingAudio stays true → StartAudioStream returns early
                    // → next turn's _isStreamActive never set → FillAudioBuffer outputs silence → NPC hangs
                    _isStreamingAudio = false;

                    // Mark the moment so ProcessReceivedAudio can detect late chunks
                    // arriving within ResumeWindowSeconds and resume the stream instead of
                    // silently dropping (production audio-truncation recovery — see field doc).
                    _lastEndAudioStreamTime = DateTime.UtcNow;

                    // Signal the real-time player that the stream is complete
                    if (_audioPlayer != null)
                    {
                        _audioPlayer.EndStream();

                        if (_isVerboseLogging)
                            Debug.Log("[AudioStreamProcessor] Audio stream ended - decoder processing complete");
                    }
                }
            }
        }
        
        /// <summary>
        /// Stop all audio processing and playback immediately without flushing
        /// Used for interruptions where we want to stop audio INSTANTLY
        /// </summary>
        public void StopAllAudio()
        {
            if (_isVerboseLogging)
                Debug.Log($"[AudioStreamProcessor] StopAllAudio called - Session: {_currentSession}, Streaming: {_isStreamingAudio}");
            
            StopEncoding();
            DropAudioQueuedDuringPause("all audio was stopped");
            
            // CRITICAL: Don't call EndAudioStream() as it flushes remaining audio
            // Instead, directly stop the stream without flushing
            lock (_streamLock)
            {
                if (_isStreamingAudio)
                {
                    _isStreamingAudio = false;
                    
                    // Clear decoder buffers WITHOUT flushing to player
                    if(_isVerboseLogging)
                        Debug.Log("[AudioStreamProcessor] Calling Reset() on decoder from StopAllAudio");

                    _opusStreamDecoder?.Reset();
                    
                    if (_isVerboseLogging)
                        Debug.Log("[AudioStreamProcessor] Forcefully stopped audio stream without flushing");
                }
            }
            
            // Stop playback immediately
            if (_audioPlayer != null)
            {
                _audioPlayer.StopPlayback();
            }
            
            _currentSession = null;
            
            if (_isVerboseLogging)
                Debug.Log("[AudioStreamProcessor] Stopped all audio processing immediately");
        }
        
        
        /// <summary>
        /// Reset only the decoder without stopping audio playback
        /// Used after interruption to ensure clean state for next audio stream
        /// </summary>
        public void ResetDecoder()
        {
            lock (_streamLock)
            {
                _opusStreamDecoder?.Reset();
                if (_isVerboseLogging)
                    Debug.Log("[AudioStreamProcessor] Decoder reset - ready for new audio stream");
            }
        }

        /// <summary>
        /// Forwards the orchestrator's AudioStreamEnd signal to the audio player so playback
        /// completes deterministically once the buffer drains, instead of relying on a
        /// buffer-drain timeout heuristic.
        /// </summary>
        public void MarkServerStreamEnd()
        {
            _audioPlayer?.MarkServerStreamEnd();
        }

        /// <summary>
        /// Get decoder packet count for verification
        /// </summary>
        /// <returns>Number of packets decoded</returns>
        /// <exception cref="InvalidOperationException">Thrown when decoder is not initialized</exception>
        public int GetDecoderPacketCount()
        {
            if (_opusStreamDecoder == null)
                throw new InvalidOperationException("[AudioStreamProcessor] Cannot get packet count - decoder not initialized. Call StartAudioStream() first.");

            return _opusStreamDecoder.GetPacketCount();
        }
        
        private void HandlePlaybackStarted()
        {
            OnPlaybackStarted?.Invoke();
        }
        
        private void HandlePlaybackComplete()
        {
            OnPlaybackComplete?.Invoke();
        }

        /// <summary>
        /// The Opus queued during a pause belongs to the stream that was open then. Once that stream is ended or
        /// stopped (a ReactionTerminator or a scene switch while the coach is open), or a new stream starts, the
        /// resume must not play it: within ResumeWindowSeconds it would re-open the stopped turn as late chunks, and
        /// in a new stream it would be decoded as that stream's audio. No lock: ConcurrentQueue.
        /// </summary>
        private void DropAudioQueuedDuringPause(string why)
        {
            var dropped = 0;
            while (_pausedOpusQueue.TryDequeue(out var opusData))
            {
                DroppedBytesAfterStreamEnd += opusData.Length;
                dropped++;
            }

            if (dropped > 0)
                Debug.Log($"[AudioStreamProcessor] Dropped {dropped} Opus chunks queued during the pause: {why}.");
        }

        /// <summary>
        /// Pause Opus decoding for training scenarios (PauseManager integration).
        /// Incoming Opus data will be queued instead of decoded to PCM.
        /// This is 24x more memory efficient than buffering decoded PCM samples.
        /// PCM buffer remains stable - no growth during pause.
        /// </summary>
        public void PauseDecoding()
        {
            lock (_pauseLock)
            {
                if (_isDecodingPaused)
                {
                    if (_isVerboseLogging)
                        Debug.LogWarning("[AudioStreamProcessor] Decoding already paused - ignoring duplicate call");
                    return;
                }

                _isDecodingPaused = true;
                if (_isVerboseLogging)
                    Debug.Log("[AudioStreamProcessor] Decoding paused - Opus data will be queued (PCM buffer stable)");
            }
        }

        /// <summary>
        /// Resume Opus decoding and process queued Opus data.
        /// Flushes all queued Opus chunks through the decoder in order.
        /// PCM buffer will grow as queued Opus is decoded.
        /// </summary>
        public void ResumeDecoding()
        {
            lock (_pauseLock)
            {
                if (!_isDecodingPaused)
                {
                    if (_isVerboseLogging)
                        Debug.LogWarning("[AudioStreamProcessor] Decoding not paused - ignoring resume call");
                    return;
                }

                var queuedCount = _pausedOpusQueue.Count;
                if (_isVerboseLogging && queuedCount > 0)
                {
                    var estimatedKB = queuedCount * AVERAGE_OPUS_CHUNK_SIZE / 1024;
                    Debug.Log($"[AudioStreamProcessor] Resuming decoding - processing {queuedCount} queued Opus chunks (~{estimatedKB}KB)");
                }

                _isDecodingPaused = false;

                // Process all queued Opus data through the decoder
                while (_pausedOpusQueue.TryDequeue(out var opusData))
                {
                    ProcessReceivedAudio(opusData); // Recursive call with _isDecodingPaused=false
                }

                if (_isVerboseLogging && queuedCount > 0)
                {
                    Debug.Log($"[AudioStreamProcessor] Decoding resumed - processed {queuedCount} queued chunks");
                }
            }
        }

        /// <summary>
        /// Start buffering incoming audio for queue system.
        /// Called when NpcAudioPlayer determines this stream should wait for other audio to finish.
        /// </summary>
        public void StartBufferingForQueue()
        {
            lock (_queueBufferLock)
            {
                if (_isBufferingForQueue)
                {
                    if (_isVerboseLogging)
                        Debug.LogWarning("[AudioStreamProcessor] Already buffering for queue");
                    return;
                }

                _isBufferingForQueue = true;

                // Clear any stale data from previous buffering session
                while (_queueBufferedOpusQueue.TryDequeue(out _)) { }

                if (_isVerboseLogging)
                    Debug.Log("[AudioStreamProcessor] Started buffering for queue - audio will be held until released");
            }
        }

        /// <summary>
        /// Release buffered audio and start playback.
        /// Called when NpcAudioPlayer's queue allows this stream to play.
        /// </summary>
        public void ReleaseBufferedAudio()
        {
            lock (_queueBufferLock)
            {
                if (!_isBufferingForQueue)
                {
                    if (_isVerboseLogging)
                        Debug.LogWarning("[AudioStreamProcessor] Not buffering for queue - nothing to release");
                    return;
                }

                var queuedCount = _queueBufferedOpusQueue.Count;
                if (_isVerboseLogging)
                {
                    var estimatedKB = queuedCount * AVERAGE_OPUS_CHUNK_SIZE / 1024;
                    Debug.Log($"[AudioStreamProcessor] Releasing buffered audio - {queuedCount} chunks (~{estimatedKB}KB)");
                }

                // Start the audio stream first (was deferred during buffering)
                StartAudioStream(isOpus: true, sampleRate: 48000);

                _isBufferingForQueue = false;

                // Process all buffered Opus data through the decoder
                while (_queueBufferedOpusQueue.TryDequeue(out var opusData))
                {
                    ProcessReceivedAudio(opusData);
                }

                if (_isVerboseLogging && queuedCount > 0)
                {
                    Debug.Log($"[AudioStreamProcessor] Buffered audio released - processed {queuedCount} chunks");
                }
            }
        }

        /// <summary>
        /// Check if currently buffering audio for queue
        /// </summary>
        public bool IsBufferingForQueue => _isBufferingForQueue;

        /// <summary>
        /// Clear any buffered audio without playing it.
        /// Called when the streaming request is cancelled/replaced.
        /// </summary>
        public void ClearBufferedAudio()
        {
            lock (_queueBufferLock)
            {
                var count = _queueBufferedOpusQueue.Count;
                while (_queueBufferedOpusQueue.TryDequeue(out _)) { }
                _isBufferingForQueue = false;

                if (_isVerboseLogging && count > 0)
                {
                    Debug.Log($"[AudioStreamProcessor] Cleared {count} buffered audio chunks (stream cancelled/replaced)");
                }
            }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            
            // Unsubscribe from events
            if (_opusEncoder != null)
            {
                _opusEncoder.OnAudioEncoded -= HandleEncodedAudio;
                _opusEncoder.Dispose();
            }

            if (_opusStreamDecoder != null)
            {
                _opusStreamDecoder.OnAudioDecoded -= HandleDecodedAudio;
                _opusStreamDecoder.Dispose();
            }
            
            if (_audioPlayer != null)
            {
                StreamingAudioPlayer.OnPlaybackStartedStatic -= HandlePlaybackStarted;
                _audioPlayer.OnPlaybackComplete.RemoveListener(HandlePlaybackComplete);
            }
            
            _isDisposed = true;
            
            if (_isVerboseLogging)
                Debug.Log("[AudioStreamProcessor] Disposed");
        }
    }
}