using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Tsc.AIBridge.Audio.Capture;
using UnityEngine.InputSystem;
using Tsc.AIBridge.Audio.VAD;
using Tsc.AIBridge.Messages;

namespace Tsc.AIBridge.Input
{
    /// <summary>
    /// Handles speech input through Push-To-Talk (PTT) or Voice Activation.
    /// Provides a clean interface for user speech events.
    /// Internal complexity (PTT/VAD/SmartOffset) is handled by RecordingController.
    /// </summary>
    public class SpeechInputHandler : MonoBehaviour
    {
        #region Events

        /// <summary>
        /// Fired when user starts speaking (regardless of PTT or VAD)
        /// </summary>
#pragma warning disable 0067 // Event is never used - Available for external scripts
        public event Action OnUserStartedSpeaking;
#pragma warning restore 0067

        /// <summary>
        /// Fired when user stops speaking (after all delays/offsets)
        /// </summary>
#pragma warning disable 0067 // Event is never used - Available for external scripts
        public event Action OnUserStoppedSpeaking;
#pragma warning restore 0067

        /// <summary>
        /// Fired when audio data is available
        /// </summary>
        public event Action<float[]> OnAudioDataReceived;

        /// <summary>
        /// Legacy event for PTT button press (for UI feedback)
        /// </summary>
        public static event Action OnPttButtonPressed;

        /// <summary>
        /// Legacy event for PTT button release (for UI feedback)
        /// </summary>
        public static event Action OnPttButtonReleased;

        /// <summary>
        /// Fired when STT has completed processing user speech.
        /// Perfect moment for VAD calibration before NPC responds.
        /// </summary>
        public static event Action OnSpeechProcessingCompleted;

        /// <summary>
        /// Event fired when recording starts (instance)
        /// </summary>
        public event Action OnRecordingStarted;

        /// <summary>
        /// Event fired when recording stops (instance)
        /// </summary>
        public event Action OnRecordingStopped;

        /// <summary>
        /// Static event fired when recording starts (for UI components that need global access)
        /// Compatible with RecorderBase.RecordingStarted pattern
        /// </summary>
        public static event Action RecordingStarted;

        /// <summary>
        /// Static event fired when recording stops (for UI components that need global access)
        /// Compatible with RecorderBase.RecordingStopped pattern
        /// </summary>
        public static event Action RecordingStopped;

        /// <summary>
        /// Static event fired when audio data is received (for UI components that need global access)
        /// Compatible with RecorderBase.RecordingDataReceived pattern
        /// </summary>
        public static event Action<float[]> RecordingDataReceived;

        /// <summary>
        /// Optional callback to determine if recording should be blocked.
        /// External systems (e.g., VR UI interaction) can register to prevent recording when user is interacting with UI.
        /// Returns true if recording should be blocked, false otherwise.
        /// </summary>
        public static Func<bool> ShouldBlockRecording;

        #endregion

        #region Prosody baseline (player-owned, carried on the wire)

        /// <summary>
        /// The player's client-owned vocal-delivery baseline (measurement layer v2). RequestOrchestrator
        /// sends it on each SessionStart; NpcClient stores the server's updated copy from
        /// <c>prosodyresult</c>; the "Freeze Vocal Baseline" rule node sets its Frozen flag. Never null
        /// (the backend simply gets an empty baseline on the first turn).
        ///
        /// The state itself lives in <see cref="ProsodyBaselineStore"/>, NOT in this component: this
        /// handler is destroyed on every scene load (each attempt), which restarted the baseline before it
        /// was ever statistically usable. Delegating also means it no longer matters WHICH
        /// SpeechInputHandler instance a caller resolves — they all see the same lesson-scoped state.
        /// </summary>
        public ProsodyBaselineState ProsodyBaseline
        {
            get => ProsodyBaselineStore.State;
            set => ProsodyBaselineStore.State = value;
        }

        /// <summary>Start a fresh baseline (logout / player change; a lesson change resets automatically).</summary>
        public void ResetProsodyBaseline() => ProsodyBaselineStore.Reset();

        #endregion

        #region Settings

        [Header("Input Configuration")]
        [SerializeField] private InputActionReference[] talkButtons;

        [Header("Recording Settings")]
        [SerializeField]
        [Tooltip("Delay before stopping recording after PTT release")]
        private float stopRecordingDelay = 0.25f;

        [SerializeField]
        [Tooltip("Use Voice Activity Detection for smart mic offset")]
        private bool useSmartMicOffset = true;

        [SerializeField]
        [Range(0.1f, 1.0f)]
        [Tooltip("Max time to keep mic open after PTT to check if user stopped")]
        private float smartOffsetMaxDuration = 0.5f;

        [SerializeField]
        [Range(0.05f, 0.3f)]
        [Tooltip("Silence duration to confirm user stopped speaking")]
        private float silenceThreshold = 0.1f;

        [Header("VAD Settings")]
        [SerializeField]
        [Tooltip("Enable adaptive VAD that learns noise levels during silence")]
        private bool useAdaptiveVAD = true;

        [SerializeField]
        [Range(0.003f, 0.05f)]
        [Tooltip("Fixed threshold for speech detection when adaptive is off. " +
                 "Defaults tuned for close-talk headsets; lower for quieter voices.")]
        private float fixedVadThreshold = 0.015f;

        [SerializeField]
        [Range(0.003f, 0.03f)]
        [Tooltip("How much above noise floor to set threshold (adaptive mode). " +
                 "Smaller = more sensitive to quiet voices.")]
        private float adaptiveMargin = 0.010f;

        [SerializeField]
        [Range(0.003f, 0.02f)]
        [Tooltip("Minimum threshold even in silent environments. " +
                 "Lower this to allow close-talk headsets in silent rooms to trigger detection.")]
        private float minimumThreshold = 0.006f;

        [SerializeField]
        [Tooltip("Noise-floor VAD instead of the adaptive or fixed one above: threshold = max(minimum, room noise x factor), " +
                 "room noise = the quietest 10% of the last 5 s. For open-mic phones, where a normal voice is quiet.")]
        private bool useNoiseFloorVAD;

        [SerializeField]
        [Range(0.002f, 0.03f)]
        [Tooltip("Noise-floor VAD: the threshold never goes below this, also in a silent room.")]
        private float noiseFloorVadMinimumThreshold = NoiseFloorVADProcessor.DefaultMinimumThreshold;

        [SerializeField]
        [Range(1.5f, 10f)]
        [Tooltip("Noise-floor VAD: how far above the room noise speech must be. Lower hears softer voices over a TV, " +
                 "higher starts fewer turns on the TV itself.")]
        private float noiseFloorVadFactor = NoiseFloorVADProcessor.DefaultNoiseFactor;

        [Header("Voice Activation")]
        [SerializeField]
        [Tooltip("Enable voice activation without PTT (open mic mode)")]
        private bool useVoiceActivation;

        [SerializeField]
        [Range(0.2f, 2.0f)]
        [Tooltip("Pre-buffer duration for voice activation")]
        private float voiceActivationPreBufferTime = 0.5f;

        [SerializeField]
        [Range(0.05f, 0.5f)]
        [Tooltip("Speech duration required to trigger recording")]
        private float voiceActivationOnsetTime = 0.15f;

        [SerializeField]
        [Range(0.3f, 2.0f)]
        [Tooltip("Silence duration to stop recording")]
        private float voiceActivationSilenceTimeout = 0.8f;

        [Header("Custom Vocabulary")]
        [Tooltip("Domain-specific words for better STT recognition. One word per line or separated by commas.")]
        [TextArea(3, 5)]
        [SerializeField] private string customVocabularyText = "";
        [Tooltip("How strongly the STT favours the custom vocabulary. 10 was the fixed value before 5.20.0.")]
        [SerializeField] private float customVocabularyBoost = 10f;

        [Header("Debug")]
        [SerializeField] private bool enableVerboseLogging;

        #endregion

        #region Private Fields

        private IAudioCaptureProvider _microphoneCapture;
        private VADManager _vadManager;
        private RecordingController _recordingController;
        private bool _isCapturing;

        // Voice activation pre-buffer
        private CircularAudioBuffer _preBuffer;

        // Audio encoding for upstream (player → backend)
        private Audio.Processing.AudioStreamProcessor _audioStreamProcessor;

        // Recording state
        private bool _isRecording;
        private bool _isPttPressed;
        private bool _isTalkButtonReleased; // since the last press; a recording without the button leaves it false
        private float _pttPressTime;
        private Coroutine _stopRecordingCoroutine;

        // Voice activation state
        private bool _isVoiceActivated;
        private float _voiceOnsetTimer;
        private float _lastVoiceTime;
        private float _silenceTimer;

        #endregion

        #region Properties

        /// <summary>
        /// Gets the currently active microphone device name
        /// </summary>
        public string ActiveMicrophoneName => _microphoneCapture?.SelectedDevice;

        /// <summary>
        /// Gets whether recording is currently active
        /// </summary>
        public bool IsRecording => _isRecording;

        /// <summary>
        /// Check if Push-To-Talk is currently active
        /// </summary>
        public bool IsPushToTalkActive() => _isPttPressed;

        /// <summary>
        /// Get the duration of the current PTT press in seconds
        /// </summary>
        public float GetPushToTalkDuration() => _isPttPressed ? Time.time - _pttPressTime : 0f;

        /// <summary>
        /// Gets the static stop recording delay for external access
        /// </summary>
        public static float StopRecordingDelayStatic { get; private set; } = 0.25f;

        /// <summary>
        /// Gets whether the user is currently speaking according to VAD
        /// </summary>
        public bool IsUserSpeaking => _vadManager?.IsUserSpeaking ?? false;

        /// <summary>
        /// Gets whether user is currently providing input (regardless of input mode).
        /// Abstracts PTT, voice activation, and future input methods.
        /// Other components should use this instead of checking PTT/recording state directly.
        /// </summary>
        public bool IsUserInputActive => _isPttPressed || _isRecording;

        /// <summary>
        /// Get the VAD manager for advanced operations
        /// </summary>
        public VADManager VadManager => _vadManager;

        /// <summary>
        /// Gets the parsed custom vocabulary list
        /// </summary>
        public List<string> ParsedCustomVocabulary => ParseCustomVocabulary();

        /// <summary>How strongly the STT favours <see cref="ParsedCustomVocabulary"/>; sent with every turn.</summary>
        public float CustomVocabularyBoost => customVocabularyBoost;

        /// <summary>Silence (seconds) that ends a voice-activated recording.</summary>
        public float VoiceActivationSilenceTimeout => voiceActivationSilenceTimeout;

        /// <summary>
        /// Sets the custom vocabulary from code, for apps that keep it in their own data instead of the Inspector.
        /// Call it while setting up, before the first turn: every turn sends the vocabulary as it is then.
        /// </summary>
        /// <exception cref="ArgumentException">A word contains a separator (comma, semicolon, line break) or is blank:
        /// it would silently be split or dropped.</exception>
        public void SetCustomVocabulary(IReadOnlyList<string> words, float boost)
        {
            if (words == null) throw new ArgumentNullException(nameof(words));
            if (float.IsNaN(boost) || boost <= 0f)
                throw new ArgumentOutOfRangeException(nameof(boost), boost, "Boost must be positive.");
            foreach (var word in words)
            {
                if (string.IsNullOrWhiteSpace(word) || word.IndexOfAny(new[] { ',', ';', '\n', '\r' }) >= 0)
                    throw new ArgumentException($"Vocabulary word '{word}' is blank or contains a separator.", nameof(words));
            }
            customVocabularyText = string.Join("\n", words);
            customVocabularyBoost = boost;
        }

        /// <summary>
        /// Sets the silence that ends a voice-activated recording, from code. Same range as the Inspector (0.3 to 2.0 s).
        /// Takes effect at the next silence check.
        /// </summary>
        public void SetVoiceActivationSilenceTimeout(float seconds)
        {
            if (float.IsNaN(seconds) || seconds < 0.3f || seconds > 2.0f)
                throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "Silence timeout must be within 0.3..2.0 s.");
            voiceActivationSilenceTimeout = seconds;
        }

        #endregion

        #region Unity Lifecycle

        private void Awake()
        {
            // Find or create the capture provider. Resolved through IAudioCaptureProvider so a
            // scene can supply an alternative source (and so the recovery below is testable).
            _microphoneCapture = GetComponent<IAudioCaptureProvider>();
            if (_microphoneCapture == null)
            {
                _microphoneCapture = gameObject.AddComponent<MicrophoneCapture>();
            }

            // CRITICAL FIX: Initialize VADManager (was missing!)
            // This was causing VAD to always return false
            _vadManager = CreateConfiguredVadManager();

            // Setup pre-buffer for voice activation
            if (useVoiceActivation)
            {
                var bufferSamples = Mathf.CeilToInt(voiceActivationPreBufferTime * MicrophoneCapture.Frequency);
                _preBuffer = new CircularAudioBuffer(bufferSamples);
            }

            // Initialize AudioStreamProcessor for encoding (NO audioPlayer = encoding-only mode)
            _audioStreamProcessor = new Audio.Processing.AudioStreamProcessor(
                audioPlayer: null, // encoding-only mode
                opusBitrate: MicrophoneCapture.UPSTREAM_OPUS_BITRATE,
                bufferDuration: 0f, // not used for encoding
                isVerboseLogging: enableVerboseLogging
            );

            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] AudioStreamProcessor initialized for upstream encoding");

            StopRecordingDelayStatic = stopRecordingDelay;
        }

        private void Start()
        {
            // VERBOSE: Log subscription
            if (enableVerboseLogging)
                Debug.Log($"[SpeechInputHandler] Start() - Subscribing to MicrophoneCapture events, _vadManager: {_vadManager != null}");

            // Subscribe to microphone events
            _microphoneCapture.OnAudioDataAvailable += HandleAudioData;
            _microphoneCapture.OnCaptureStarted += HandleCaptureStarted;
            _microphoneCapture.OnCaptureStopped += HandleCaptureStopped;

            // Setup input actions
            SetupInputActions();

            // VERBOSE: Verify subscription
            if (enableVerboseLogging)
            {
                Debug.Log("[SpeechInputHandler] Successfully subscribed to MicrophoneCapture.OnAudioDataAvailable");
            }
        }

        private void OnDestroy()
        {
            // Cleanup
            if (_microphoneCapture != null)
            {
                _microphoneCapture.OnAudioDataAvailable -= HandleAudioData;
                _microphoneCapture.OnCaptureStarted -= HandleCaptureStarted;
                _microphoneCapture.OnCaptureStopped -= HandleCaptureStopped;
            }

            CleanupInputActions();

            if (_stopRecordingCoroutine != null)
            {
                StopCoroutine(_stopRecordingCoroutine);
            }
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Start recording manually
        /// </summary>
        public void StartRecording()
        {
            if (_isRecording)
                return;

            _isRecording = true;
            _isTalkButtonReleased = false;

            // IMPORTANT: Microphone is normally already running (started in MicrophoneCapture.Start())
            // This prevents hardware switching delays (headset mode, ANC adjustment, etc.)
            // We only need to start encoding here.
            //
            // But "normally" is not "always", and a talk press that encodes nothing is invisible:
            // the indicator lights up, the RuleSystem logs PlayerStartsTalking, no audio reaches the
            // backend, and the empty transcript that comes back reads as "the player said nothing"
            // (Radboud, 2026-09-03 — two headsets went through a whole lesson like this). So verify,
            // and get the microphone back if it is not running.
            if (!_microphoneCapture.IsCapturing)
            {
                Debug.LogWarning("[SpeechInputHandler] Microphone was not capturing at talk start - restarting it. " +
                                 "The first moment of this turn may be missing.");
                _microphoneCapture.StartCapture();
            }

            // Start audio encoding - buffering is controlled by RequestOrchestrator
            if (_audioStreamProcessor == null)
            {
                Debug.LogError("[SpeechInputHandler] _audioStreamProcessor is NULL! Cannot start encoding!");
            }
            else
            {
                if (enableVerboseLogging)
                    Debug.Log("[SpeechInputHandler] Calling StartEncoding() on AudioStreamProcessor");

                _audioStreamProcessor.StartEncoding();
            }

            OnRecordingStarted?.Invoke();
            RecordingStarted?.Invoke(); // Fire static event for UI components

            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] Recording and encoding started");
        }

        /// <summary>
        /// Starts voice activation over: ends a recording it holds (not one held by push-to-talk), forgets the onset, and
        /// resets the VAD (its speaking state and smoothing; the noise-floor VAD keeps its room noise, DynamicRange resets
        /// fully). Call it when the user's turn may begin, so only a voice heard from now on starts a recording: neither a
        /// recording that began on the NPC's echo nor the VAD's 0.3 s pause tolerance after it. The pre-buffer is kept, so a
        /// user who already speaks still has the start of the answer sent.
        /// </summary>
        public void ResetVoiceActivation()
        {
            _isVoiceActivated = false;
            _voiceOnsetTimer = 0;
            _vadManager?.ResetForNewSession();
            if (!_isPttPressed)
                StopRecording();
        }

        /// <summary>
        /// Stop recording manually
        /// </summary>
        public void StopRecording()
        {
            // CRITICAL: Never stop recording while PTT is pressed
            // VAD should only control recording stop when:
            // 1. useVoiceActivation is true (open mic mode), OR
            // 2. PTT is NOT pressed AND useSmartMicOffset is true
            if (_isPttPressed)
            {
                if (enableVerboseLogging)
                    Debug.LogWarning("[SpeechInputHandler] Attempted to stop recording while PTT pressed - ignoring!");
                return;
            }

            EndRecording();
        }

        /// <summary>
        /// The talk button is up and the recording only runs on to catch the last word: the player has finished.
        /// </summary>
        public bool IsCatchingLastWord => _isRecording && _isTalkButtonReleased;

        /// <summary>
        /// Ends the recording now, also while the talk button is still held. For a sentence that no longer counts.
        /// Letting go of the button afterwards does nothing; the next press records again.
        /// </summary>
        public void AbandonRecording() => EndRecording();

        private void EndRecording()
        {
            if (!_isRecording)
                return;

            _isRecording = false;

            // IMPORTANT: Keep microphone running (don't call StopCapture())
            // This maintains headset mode and enables VAD calibration between turns
            // Microphone only stops when scene is destroyed (OnDestroy)

            // Stop audio encoding
            _audioStreamProcessor?.StopEncoding();

            OnRecordingStopped?.Invoke();
            RecordingStopped?.Invoke(); // Fire static event for UI components

            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] Recording and encoding stopped (microphone still running)");
        }

        /// <summary>
        /// Run post-PTT calibration for VAD
        /// </summary>
        public void RunPostPTTCalibration()
        {
            // Force VAD adaptation after PTT release
            _vadManager?.ForceAdaptation();

            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] Post-PTT calibration completed");
        }

        /// <summary>
        /// Inform VAD that NPC is speaking (prevents threshold adaptation)
        /// </summary>
        public void SetNpcSpeaking(bool isSpeaking)
        {
            if (_vadManager != null)
            {
                _vadManager.SetNpcSpeaking(isSpeaking);
            }
        }

        /// <summary>
        /// Called when STT processing is complete.
        /// This triggers VAD calibration at the optimal moment between user speech and NPC response.
        /// </summary>
        public void NotifySTTCompleted()
        {
            // Trigger calibration at the perfect moment
            _vadManager?.CalibrateBetweenSTTAndNPC();

            // Fire event for other systems
            OnSpeechProcessingCompleted?.Invoke();

            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] STT completed - VAD calibration triggered");
        }

        /// <summary>
        /// Called when interruption is approved
        /// </summary>
        public void OnInterruptionApproved()
        {
            // Stop any ongoing recording
            if (_stopRecordingCoroutine != null)
            {
                StopCoroutine(_stopRecordingCoroutine);
                _stopRecordingCoroutine = null;
            }

            StopRecording();

            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] Interruption approved - recording stopped");
        }

        /// <summary>
        /// Initialize for testing purposes (compatibility method)
        /// </summary>
        public void InitializeForTesting()
        {
            // Ensure components are initialized
            if (_microphoneCapture == null)
            {
                _microphoneCapture = GetComponent<IAudioCaptureProvider>();
                if (_microphoneCapture == null)
                {
                    _microphoneCapture = gameObject.AddComponent<MicrophoneCapture>();
                }
            }

            if (_vadManager == null)
            {
                _vadManager = CreateConfiguredVadManager();
            }

            // As Awake and Start do: the pre-buffer and the audio subscription, so a test can drive voice activation
            // through its capture provider.
            if (useVoiceActivation && _preBuffer == null)
                _preBuffer = new CircularAudioBuffer(Mathf.CeilToInt(voiceActivationPreBufferTime * MicrophoneCapture.Frequency));
            _microphoneCapture.OnAudioDataAvailable -= HandleAudioData;
            _microphoneCapture.OnAudioDataAvailable += HandleAudioData;

            // StartRecording needs this: without it the encoder call logs an error instead of
            // exercising the path under test.
            _audioStreamProcessor ??= new Audio.Processing.AudioStreamProcessor(
                audioPlayer: null,
                opusBitrate: MicrophoneCapture.UPSTREAM_OPUS_BITRATE,
                bufferDuration: 0f,
                isVerboseLogging: enableVerboseLogging);

            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] Initialized for testing");
        }

        /// <summary>
        /// Create a VADManager and apply the Inspector-configured adaptive or fixed settings.
        /// Extracted in v1.6.16 so that Awake() and InitializeForTesting() share one
        /// implementation — previously duplicated code meant fixes had to be applied twice.
        /// </summary>
        private VADManager CreateConfiguredVadManager()
        {
            if (useNoiseFloorVAD)
            {
                if (enableVerboseLogging)
                    Debug.Log($"[SpeechInputHandler] VADManager initialized with NOISE-FLOOR VAD - minimum: {noiseFloorVadMinimumThreshold:F4}, factor: {noiseFloorVadFactor:F1}");
                return new VADManager(
                    new NoiseFloorVADProcessor("Player", noiseFloorVadMinimumThreshold, noiseFloorVadFactor, enableVerboseLogging),
                    enableVerboseLogging);
            }

            var manager = new VADManager(enableVerboseLogging);

            if (useAdaptiveVAD)
            {
                manager.SetAdaptiveSettings(adaptiveMargin, minimumThreshold);
                if (enableVerboseLogging)
                    Debug.Log($"[SpeechInputHandler] VADManager initialized with ADAPTIVE settings - margin: {adaptiveMargin:F4}, min: {minimumThreshold:F4}");
            }
            else
            {
                manager.SetFixedThreshold(fixedVadThreshold);
                if (enableVerboseLogging)
                    Debug.Log($"[SpeechInputHandler] VADManager initialized with FIXED threshold: {fixedVadThreshold:F4}");
            }

            return manager;
        }

        /// <summary>
        /// Get the AudioStreamProcessor for upstream encoding (used by RequestOrchestrator)
        /// </summary>
        public Audio.Processing.AudioStreamProcessor AudioStreamProcessor => _audioStreamProcessor;

        #endregion

        #region Input Handling

        private void SetupInputActions()
        {
            if (talkButtons == null || talkButtons.Length == 0)
                return;

            foreach (var actionRef in talkButtons)
            {
                if (actionRef?.action != null)
                {
                    actionRef.action.Enable();
                    actionRef.action.started += OnPttPressed;
                    actionRef.action.canceled += OnPttReleased;
                }
            }
        }

        private void CleanupInputActions()
        {
            if (talkButtons == null)
                return;

            foreach (var actionRef in talkButtons)
            {
                if (actionRef?.action != null)
                {
                    actionRef.action.started -= OnPttPressed;
                    actionRef.action.canceled -= OnPttReleased;
                }
            }
        }

        private void OnPttPressed(InputAction.CallbackContext context)
        {
            // Check if recording should be blocked (e.g., user is interacting with UI)
            if (ShouldBlockRecording?.Invoke() == true)
            {
                if (enableVerboseLogging)
                    Debug.Log("[SpeechInputHandler] PTT blocked - user interacting with UI");
                return;
            }

            _isPttPressed = true;
            _pttPressTime = Time.time;
            _isTalkButtonReleased = false;

            OnPttButtonPressed?.Invoke();

            if (_stopRecordingCoroutine != null)
            {
                StopCoroutine(_stopRecordingCoroutine);
                _stopRecordingCoroutine = null;
            }

            StartRecording();

            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] PTT pressed");
        }

        private void OnPttReleased(InputAction.CallbackContext context)
        {
            _isPttPressed = false;
            _isTalkButtonReleased = true;

            OnPttButtonReleased?.Invoke();

            // CRITICAL FIX: Reset silence timer when PTT is released
            // This prevents immediate stop if user was silent during PTT
            _silenceTimer = 0;

            // Start delayed stop or smart offset
            if (useSmartMicOffset)
            {
                _stopRecordingCoroutine = StartCoroutine(SmartStopRecording());
            }
            else
            {
                _stopRecordingCoroutine = StartCoroutine(DelayedStopRecording());
            }

            if (enableVerboseLogging)
                Debug.Log($"[SpeechInputHandler] PTT released after {Time.time - _pttPressTime:F2}s");
        }

        #endregion

        #region Audio Processing

        private void HandleAudioData(float[] samples)
        {
            if (samples == null || samples.Length == 0)
            {
                Debug.LogWarning("[SpeechInputHandler] HandleAudioData received null or empty samples!");
                return;
            }

            // CRITICAL FIX: Only process VAD when needed to prevent false positives from NPC audio feedback
            // VAD should only run when:
            // 1. PTT is active (user is actively speaking), OR
            // 2. Voice activation is enabled (open mic mode), OR
            // 3. Smart mic offset is active (checking if user continues after PTT release)
            var shouldProcessVAD = _isPttPressed || useVoiceActivation || (useSmartMicOffset && _isRecording);

            bool isSpeaking = false;
            if (shouldProcessVAD)
            {
                // Update VAD only when relevant
                var pttDuration = _isPttPressed ? Time.time - _pttPressTime : 0f;
                isSpeaking = _vadManager?.ProcessAudioFrame(samples, pttDuration) ?? false;
            }
            // If VAD is not needed, isSpeaking remains false (prevents NPC audio feedback detection)

            // Handle voice activation
            if (useVoiceActivation && !_isPttPressed)
            {
                ProcessVoiceActivation(samples, isSpeaking);
            }

            // Forward audio if recording
            if (_isRecording)
            {
                // Send to AudioStreamProcessor for encoding
                // Buffering is controlled by RequestOrchestrator via AudioStreamProcessor.StartBuffering()
                _audioStreamProcessor?.ProcessRecordingData(samples);

                // Also fire event for other listeners (e.g., InterruptionManager)
                OnAudioDataReceived?.Invoke(samples);
                RecordingDataReceived?.Invoke(samples); // Fire static event for UI components
            }

            // Track silence for smart offset
            // CRITICAL FIX: Only track silence AFTER PTT is released, not during PTT
            // This prevents the timer from accumulating while user holds PTT silently
            if (useSmartMicOffset && !_isPttPressed && _isRecording)
            {
                if (!isSpeaking)
                {
                    _silenceTimer += samples.Length / (float)MicrophoneCapture.Frequency;
                }
                else
                {
                    _silenceTimer = 0;
                }
            }
        }

        private void ProcessVoiceActivation(float[] samples, bool isSpeaking)
        {
            // Add to pre-buffer
            _preBuffer?.AddSamples(samples);

            if (isSpeaking)
            {
                _lastVoiceTime = Time.time;

                if (!_isVoiceActivated)
                {
                    // The app blocks recording while its NPC speaks. Her voice through the speaker must not start a
                    // recording: it would stay open into the patient's turn and swallow the start of the answer
                    // (Assistant Platform, OnePlus 9, 2026-11-05). Before 5.23.0 only push-to-talk checked this.
                    if (ShouldBlockRecording?.Invoke() == true)
                    {
                        _voiceOnsetTimer = 0;
                        return;
                    }

                    _voiceOnsetTimer += samples.Length / (float)MicrophoneCapture.Frequency;

                    if (_voiceOnsetTimer >= voiceActivationOnsetTime)
                    {
                        // Activate recording
                        _isVoiceActivated = true;
                        StartRecording();

                        // CRITICAL FIX: Send pre-buffered audio to encoder to capture the start of speech
                        // The pre-buffer contains audio from BEFORE VAD detected speech,
                        // preventing the first word from being cut off
                        if (_preBuffer != null)
                        {
                            var preBufferedAudio = _preBuffer.GetAllSamples();
                            if (preBufferedAudio != null && preBufferedAudio.Length > 0)
                            {
                                // Send to encoder (will be buffered until FlushBuffer is called)
                                _audioStreamProcessor?.ProcessRecordingData(preBufferedAudio);

                                // Also fire event for other listeners (e.g., InterruptionManager)
                                OnAudioDataReceived?.Invoke(preBufferedAudio);
                                RecordingDataReceived?.Invoke(preBufferedAudio); // Fire static event for UI components

                                if (enableVerboseLogging)
                                    Debug.Log($"[SpeechInputHandler] Sent {preBufferedAudio.Length} pre-buffered samples to encoder");
                            }
                        }

                        if (enableVerboseLogging)
                            Debug.Log("[SpeechInputHandler] Voice activation triggered");
                    }
                }
            }
            else
            {
                _voiceOnsetTimer = 0;

                if (_isVoiceActivated && Time.time - _lastVoiceTime > voiceActivationSilenceTimeout)
                {
                    // Deactivate recording
                    _isVoiceActivated = false;
                    StopRecording();

                    // Clear pre-buffer to prevent reusing old audio in next activation
                    _preBuffer?.Clear();

                    if (enableVerboseLogging)
                        Debug.Log("[SpeechInputHandler] Voice activation ended");
                }
            }
        }

        private void HandleCaptureStarted()
        {
            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] Microphone capture started");
        }

        private void HandleCaptureStopped()
        {
            if (enableVerboseLogging)
                Debug.Log("[SpeechInputHandler] Microphone capture stopped");
        }

        #endregion

        #region Recording Control

        private IEnumerator DelayedStopRecording()
        {
            yield return new WaitForSeconds(stopRecordingDelay);
            StopRecording();
        }

        private IEnumerator SmartStopRecording()
        {
            _silenceTimer = 0;
            float elapsedTime = 0;

            while (elapsedTime < smartOffsetMaxDuration)
            {
                if (_silenceTimer >= silenceThreshold)
                {
                    // User stopped speaking
                    break;
                }

                if (_isPttPressed)
                {
                    // PTT pressed again, abort
                    yield break;
                }

                yield return null;
                elapsedTime += Time.deltaTime;
            }

            StopRecording();
        }

        #endregion

        #region Helper Methods

        /// <summary>
        /// Parses the custom vocabulary text into a list of words
        /// </summary>
        private List<string> ParseCustomVocabulary()
        {
            if (string.IsNullOrWhiteSpace(customVocabularyText))
                return null;

            // Split by common delimiters: comma, semicolon, newline
            var words = customVocabularyText
                .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Trim())
                .Where(w => !string.IsNullOrEmpty(w))
                .Distinct() // Remove duplicates
                .ToList();

            return words.Count > 0 ? words : null;
        }

        #endregion
    }


    /// <summary>
    /// Circular buffer for audio pre-buffering
    /// </summary>
    public class CircularAudioBuffer
    {
        private readonly float[] _buffer;
        private int _writePosition;
        private bool _isFull;

        public CircularAudioBuffer(int capacity)
        {
            _buffer = new float[capacity];
        }

        public void AddSamples(float[] samples)
        {
            if (samples == null)
                return;

            for (var i = 0; i < samples.Length; i++)
            {
                _buffer[_writePosition] = samples[i];
                _writePosition = (_writePosition + 1) % _buffer.Length;

                if (_writePosition == 0)
                    _isFull = true;
            }
        }

        public float[] GetAllSamples()
        {
            var sampleCount = _isFull ? _buffer.Length : _writePosition;
            var result = new float[sampleCount];

            if (_isFull)
            {
                // Buffer has wrapped, read from write position to end, then beginning to write position
                var firstPartSize = _buffer.Length - _writePosition;
                Array.Copy(_buffer, _writePosition, result, 0, firstPartSize);
                Array.Copy(_buffer, 0, result, firstPartSize, _writePosition);
            }
            else
            {
                // Buffer hasn't wrapped yet
                Array.Copy(_buffer, 0, result, 0, _writePosition);
            }

            return result;
        }

        public void Clear()
        {
            _writePosition = 0;
            _isFull = false;
            Array.Clear(_buffer, 0, _buffer.Length);
        }
    }
}