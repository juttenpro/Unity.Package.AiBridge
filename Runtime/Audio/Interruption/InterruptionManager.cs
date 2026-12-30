using System;
using System.Collections;
using UnityEngine;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.Input;
using Tsc.AIBridge.Audio.Playback;

namespace Tsc.AIBridge.Audio.Interruption
{
    /// <summary>
    /// Event-driven interruption detection system that works with INpcConfiguration.
    /// Lives on the PLAYER GameObject alongside SpeechInputHandler.
    /// Uses events + coroutines instead of Update() for better performance and testability.
    /// No PersonaSO dependencies - works with any INpcConfiguration implementation.
    /// </summary>
    public class InterruptionManager : MonoBehaviour
    {
        /// <summary>
        /// Fallback persistence time used when no active NPC configuration is available.
        /// Matches the PersonaSO.persistenceTime default of 0.4s. Before v1.6.16 the fallback
        /// was 1.5s which silently made interruption 3.75x harder in edge cases.
        /// </summary>
        public const float DefaultPersistenceTimeFallback = 0.4f;

        [Header("Required Components")]
        [SerializeField] private SpeechInputHandler speechInputHandler;

        [Header("Near-End Detection")]
        [SerializeField]
        [Range(0.5f, 3.0f)]
        [Tooltip("Buffer threshold for near-end detection. When stream is complete and buffer < this value, near-end is triggered.")]
        private float nearEndThresholdSeconds = 1.0f;

        [SerializeField]
        [Range(0.1f, 1.0f)]
        [Tooltip("Persistence multiplier applied to persistenceTime during near-end. " +
                 "0.25 means near-end interrupts at 25% of normal persistence, e.g. 100ms " +
                 "instead of 400ms. Rationale: if the NPC is almost finished, holding the " +
                 "user back adds friction without preventing real conflicts.")]
        private float nearEndPersistenceMultiplier = 0.25f;

        [Header("NPC Pause Tolerance")]
        [SerializeField]
        [Range(0.0f, 1.0f)]
        [Tooltip("How long an NPC can be silent within an active response before the overlap " +
                 "timer resets. Without this tolerance, natural NPC pauses (breaths, commas) " +
                 "reset the timer and make interruption extremely difficult.")]
        private float npcPauseTolerance = 0.3f;

        [Header("Debug")]
        [SerializeField]
        [Tooltip("Enable detailed console logging for troubleshooting VAD calibration and interruption detection.")]
        private bool enableVerboseLogging = false;

        [SerializeField]
        [Tooltip("Always log a one-line production diagnostic when an interruption fires or " +
                 "when overlap accumulates but never reaches persistence. Safe for production.")]
        private bool enableProductionDiagnostics = true;

        // Events for backwards compatibility with tests
        // Using object to avoid PersonaSO dependency in Core package
        public event Action<object, string> OnInterruptionDetectedEvent;

        /// <summary>
        /// Public event fired when interruption is detected.
        /// AIBridgeRulesHandler can subscribe to this to send PlayerInterruptedNPC to RuleSystem.
        /// </summary>
        public event Action OnInterruption;

        // Cached active NPC references (set via RequestOrchestrator event)
        private NpcClientBase _activeNpcClient;
        private INpcConfiguration _activeNpcConfig;
        private StreamingAudioPlayer _activeAudioPlayer; // Cached for performance (GetComponent is expensive)

        // The NPC the player is addressing, pushed by the client at the moment it resolves one.
        // See SetAddressedNpc for why this outranks the request NPC above.
        private NpcClientBase _addressedNpcClient;
        private InterruptionTarget _addressedPolicy = InterruptionTarget.None;
        private StreamingAudioPlayer _addressedAudioPlayer;

        /// <summary>
        /// The NPC every part of the interruption decision is about: whether it is speaking, whether it
        /// may be interrupted, how long the overlap must last, and whose audio is stopped.
        /// </summary>
        private NpcClientBase TurnOwnerClient => _addressedNpcClient ?? _activeNpcClient;

        private StreamingAudioPlayer TurnOwnerAudioPlayer => _addressedNpcClient != null
            ? _addressedAudioPlayer
            : _activeAudioPlayer;

        /// <summary>
        /// Tells the manager which NPC the player is addressing. Until this is called the manager falls
        /// back to the NPC that RequestOrchestrator most recently started a request for.
        ///
        /// WHY: that request NPC is only a usable proxy while a room holds a single NPC. Once NPCs take
        /// turns among themselves it is a bystander, and then the manager asked whether the wrong NPC was
        /// speaking, read AllowInterruption and InterruptionPersistenceTime off the wrong PersonaSO, and
        /// called StopAudio() on the wrong NPC - silencing a bystander while the NPC the player was
        /// talking over carried on.
        ///
        /// The policy is passed as values, not as an INpcConfiguration. 2.2.0 took a config and the one
        /// caller had nothing to give it: AIBridgeRulesHandler.GetNpcConfiguration returns null
        /// unconditionally ("configuration comes from ConversationConfig"), so the addressed policy was
        /// always absent and AllowInterruption still came off the request NPC - half the fix was dead and
        /// nothing said so. Two values also beat handing over a fifteen-member interface to read two
        /// fields. Pass InterruptionTarget.None when no NPC is addressed.
        /// </summary>
        public void SetAddressedNpc(NpcClientBase npcClient, InterruptionTarget policy)
        {
            _addressedNpcClient = npcClient;
            _addressedPolicy = policy;

            // Same reason as for the request NPC: GetComponent is too expensive for the Update loop.
            _addressedAudioPlayer = npcClient == null
                ? null
                : npcClient.GetComponent<StreamingAudioPlayer>() ?? npcClient.GetComponentInChildren<StreamingAudioPlayer>();

            if (enableVerboseLogging)
            {
                Debug.Log($"[InterruptionManager] Addressed NPC set to {(npcClient == null ? "none" : npcClient.NpcName)}, " +
                          $"AudioPlayer cached: {_addressedAudioPlayer != null}");
            }
        }

        /// <summary>
        /// Picks the NPC whose interruption settings apply: the addressed one, else the one a request was
        /// started for, else a permissive fallback. Pure so the precedence is testable - see
        /// InterruptionTargetTests.
        /// </summary>
        public static InterruptionTarget ResolveInterruptionTarget(
            InterruptionTarget addressed, InterruptionTarget activeFromRequest, float fallbackPersistenceTime)
        {
            if (addressed.IsPresent)
                return addressed;

            if (activeFromRequest.IsPresent)
                return activeFromRequest;

            // Permissive on purpose: a scene-load timing gap must not produce an NPC nobody can interrupt.
            return new InterruptionTarget(allowInterruption: true, fallbackPersistenceTime);
        }

        private static InterruptionTarget TargetFrom(INpcConfiguration config)
            => config == null
                ? InterruptionTarget.None
                : new InterruptionTarget(config.AllowInterruption, config.InterruptionPersistenceTime);

        // State tracking
        private bool _hasValidInterruption;
        private float _npcResponseStartTime;
        private bool _userInputStartedDuringNpcResponse;
        private float _npcStoppedSpeakingTime;

        // Coroutine tracking
        private Coroutine _overlapMonitorCoroutine;

        // One warning per disabled stretch, not one per press.
        private bool _reportedInactiveWhileMonitoringRequested;

        private void Awake()
        {
            if (speechInputHandler == null)
            {
                Debug.LogError("[InterruptionManager] SpeechInputHandler is required!");
            }
        }

        private void Start()
        {
            // Subscribe to RequestOrchestrator event to track active NPC
            // This replaces reflection-based lookups with direct event-driven updates
            // Use HasInstance to avoid FindFirstObjectByType during scene transitions
            if (RequestOrchestrator.HasInstance)
            {
                RequestOrchestrator.Instance.OnActiveNpcChanged += HandleActiveNpcChanged;
                if (enableVerboseLogging)
                {
                    Debug.Log("[InterruptionManager] Subscribed to RequestOrchestrator.OnActiveNpcChanged");
                }
            }
            else
            {
                Debug.LogWarning("[InterruptionManager] RequestOrchestrator not found - interruption detection may not work");
            }

            // Subscribe to SpeechInputHandler events for user input tracking
            if (speechInputHandler != null)
            {
                speechInputHandler.OnRecordingStarted += OnUserInputStarted;
                speechInputHandler.OnRecordingStopped += OnUserInputStopped;
                if (enableVerboseLogging)
                {
                    Debug.Log("[InterruptionManager] Subscribed to SpeechInputHandler events");
                }
            }
        }

        private void OnDestroy()
        {
            // Unsubscribe from RequestOrchestrator event
            // Use HasInstance to avoid errors during scene cleanup when RequestOrchestrator might already be destroyed
            if (RequestOrchestrator.HasInstance)
            {
                RequestOrchestrator.Instance.OnActiveNpcChanged -= HandleActiveNpcChanged;
            }

            // Unsubscribe from SpeechInputHandler events
            if (speechInputHandler != null)
            {
                speechInputHandler.OnRecordingStarted -= OnUserInputStarted;
                speechInputHandler.OnRecordingStopped -= OnUserInputStopped;
            }

            // Stop any running coroutines
            if (_overlapMonitorCoroutine != null)
            {
                StopCoroutine(_overlapMonitorCoroutine);
                _overlapMonitorCoroutine = null;
            }
        }

        /// <summary>
        /// Handle active NPC change from RequestOrchestrator.
        /// Replaces expensive reflection calls with simple event-driven updates.
        /// Caches StreamingAudioPlayer for performance (GetComponent is expensive in Update loop).
        /// </summary>
        private void HandleActiveNpcChanged(NpcClientBase npcClient, INpcConfiguration npcConfig)
        {
            _activeNpcClient = npcClient;
            _activeNpcConfig = npcConfig;

            // Cache StreamingAudioPlayer for near-end detection (used in Update loop)
            // GetComponent is expensive - cache it when NPC changes instead of every frame
            if (npcClient != null)
            {
                _activeAudioPlayer = npcClient.GetComponent<StreamingAudioPlayer>();
                if (_activeAudioPlayer == null)
                {
                    _activeAudioPlayer = npcClient.GetComponentInChildren<StreamingAudioPlayer>();
                }

                if (enableVerboseLogging)
                {
                    Debug.Log($"[InterruptionManager] Active NPC changed: {npcClient.NpcName}, AudioPlayer cached: {_activeAudioPlayer != null}");
                }
            }
            else
            {
                _activeAudioPlayer = null;
                if (enableVerboseLogging)
                {
                    Debug.Log("[InterruptionManager] Active NPC cleared");
                }
            }
        }

        /// <summary>
        /// Get whether the NPC is actually producing audible speech (not just in response phase).
        /// Uses StreamingAudioPlayer's VAD to detect pauses within the response.
        /// CRITICAL: This is different from IsTalking which tracks response start/end.
        /// </summary>
        /// <param name="npcClient">NPC client to check</param>
        /// <returns>True if NPC is currently producing audible speech, false during pauses</returns>
        private bool GetNpcActualSpeech(NpcClientBase npcClient)
        {
            if (npcClient == null)
                return false;

            // The cache SetAddressedNpc and HandleActiveNpcChanged fill, for the same reason they fill
            // it: this runs every frame of every press now, and GetComponent there is too expensive.
            // The lookup stays as the fallback for a turn owner neither of them resolved a player for.
            var audioPlayer = TurnOwnerAudioPlayer;
            if (audioPlayer == null)
            {
                audioPlayer = npcClient.GetComponent<StreamingAudioPlayer>()
                              ?? npcClient.GetComponentInChildren<StreamingAudioPlayer>();
            }

            if (audioPlayer != null)
            {
                // Use VAD-based speech detection for accurate pause detection
                return audioPlayer.IsNPCSpeaking;
            }

            // Fallback: if no StreamingAudioPlayer found, assume NPC is speaking if response is active
            // This maintains backwards compatibility with non-streaming audio systems
            return npcClient.IsTalking;
        }

        /// <summary>
        /// Event handler: User started recording/input (PTT or voice activation)
        /// </summary>
        private void OnUserInputStarted()
        {
            if (enableVerboseLogging)
            {
                Debug.Log("[InterruptionManager] User input started");
            }

            // Whether the NPC is audible RIGHT NOW decides one thing only: near-end. It does not decide
            // whether to watch. Watching is what the press asked for, and two things routinely become
            // true a frame or more later:
            //
            // - WHICH NPC is being talked over. AIBridgeRulesHandler pushes it in through
            //   SetAddressedNpc from its own handler for this same OnRecordingStarted event, and no
            //   execution order is pinned between the two. Until that push lands this still holds the
            //   NPC of the previous press - in a room with several speakers, a silent one.
            // - WHETHER it is audible. The press may land between the turn arriving and its first chunk
            //   playing. AIBridgeRulesHandler already treats that window as "the NPC has the floor" -
            //   its gate closes on IsReceivingResponse too - and withholds PlayerStartsTalking for it.
            //
            // Deciding once, here, made both of those unwinnable: the gate was shut and nothing was
            // watching, so the learner's turn only landed once the NPC had finished talking. The loop
            // re-reads both facts every frame instead.
            bool npcResponding = TurnOwnerClient?.IsTalking ?? false;

            if (npcResponding)
            {
                // User started input during NPC response - track for buffer inclusion
                _userInputStartedDuringNpcResponse = true;

                // Track NPC response start time if not already set
                if (_npcResponseStartTime <= 0)
                {
                    _npcResponseStartTime = Time.time;
                }
            }
            else
            {
                // Deliberately NOT set when nothing is audible at the press: this flag is what keeps
                // CheckNearEndCondition off a turn with no audio yet, which reads as "stream finished,
                // buffer empty" and collapsed the threshold to 100 ms in v5.8.0. Such a press earns the
                // full persistence time.
                _userInputStartedDuringNpcResponse = false;
            }

            if (enableVerboseLogging)
            {
                Debug.Log("[InterruptionManager] User input started - watching for overlap " +
                          $"(NPC audible at the press: {npcResponding})");
            }

            StartOverlapMonitoring();
        }

        /// <summary>
        /// Event handler: User stopped recording/input
        /// </summary>
        private void OnUserInputStopped()
        {
            if (enableVerboseLogging)
            {
                Debug.Log("[InterruptionManager] User input stopped - stopping overlap monitoring");
            }

            // Stop overlap monitoring
            StopOverlapMonitoring();

            // Reset state for next input session
            _userInputStartedDuringNpcResponse = false;
            _hasValidInterruption = false;
        }

        /// <summary>
        /// Start the overlap monitoring coroutine.
        /// </summary>
        /// <remarks>
        /// The disabled case is real, not defensive padding: this runs off a SpeechInputHandler event,
        /// and a C# subscription outlives the subscriber being disabled. Disable the player object
        /// mid-session and the presses keep arriving here, where StartCoroutine would log an error per
        /// press. Say it once instead - interruption is genuinely off until the object is back.
        /// </remarks>
        private void StartOverlapMonitoring()
        {
            // Stop any existing monitoring
            StopOverlapMonitoring();

            if (!isActiveAndEnabled)
            {
                if (!_reportedInactiveWhileMonitoringRequested)
                {
                    _reportedInactiveWhileMonitoringRequested = true;
                    Debug.LogWarning(
                        "[InterruptionManager] Talk input arrived while this component is inactive - " +
                        "the NPC cannot be interrupted until it is enabled again.");
                }
                return;
            }

            _reportedInactiveWhileMonitoringRequested = false;

            // Start new monitoring coroutine
            _overlapMonitorCoroutine = StartCoroutine(MonitorOverlapCoroutine());
        }

        /// <summary>
        /// Stop the overlap monitoring coroutine
        /// </summary>
        private void StopOverlapMonitoring()
        {
            if (_overlapMonitorCoroutine != null)
            {
                StopCoroutine(_overlapMonitorCoroutine);
                _overlapMonitorCoroutine = null;
            }
        }

        /// <summary>
        /// Pure helper: decide whether overlap is long enough to trigger interruption.
        /// Extracted in v1.6.16 so the decision logic is unit-testable without spinning up
        /// a coroutine, Unity scene, NPC client, or WebSocket connection. This is where the
        /// bug-2 fix lives: near-end now uses a reduced persistence time instead of copying
        /// the normal path.
        /// </summary>
        /// <param name="overlapTimer">Accumulated overlap duration in seconds.</param>
        /// <param name="persistenceTime">Normal persistence threshold from PersonaSO.</param>
        /// <param name="isNearEnd">True when NPC stream is complete and buffer is near-drained.</param>
        /// <param name="allowInterruption">Whether the active persona allows normal interruption.</param>
        /// <param name="nearEndPersistenceMultiplier">Fraction of persistenceTime to require when near-end.</param>
        /// <returns>True if an interruption should fire.</returns>
        public static bool ShouldInterrupt(
            float overlapTimer,
            float persistenceTime,
            bool isNearEnd,
            bool allowInterruption,
            float nearEndPersistenceMultiplier)
        {
            // No overlap, no interruption: with a persistence time of 0, "0 >= 0" held on the first frame of every
            // press, before the player said anything (Esra cut off when the coach opened, 2026-12-14).
            if (overlapTimer <= 0f)
                return false;

            if (isNearEnd)
            {
                // Near-end overrides allowInterruption: if the NPC is nearly done anyway,
                // blocking the user adds friction without preventing real conflicts.
                var reducedPersistence = persistenceTime * nearEndPersistenceMultiplier;
                return overlapTimer >= reducedPersistence;
            }

            if (!allowInterruption)
                return false;

            return overlapTimer >= persistenceTime;
        }

        /// <summary>
        /// Result of one <see cref="UpdateOverlapTimer"/> tick: the new overlap timer value
        /// and the new NPC pause accumulator.
        /// </summary>
        public readonly struct OverlapTickResult
        {
            public readonly float OverlapTimer;
            public readonly float NpcPauseAccumulator;

            public OverlapTickResult(float overlapTimer, float npcPauseAccumulator)
            {
                OverlapTimer = overlapTimer;
                NpcPauseAccumulator = npcPauseAccumulator;
            }
        }

        /// <summary>
        /// Pure helper: compute the next overlap-timer state given the current state and
        /// this frame's speaking states. Extracted in v1.6.16 to fix bug 3 (NPC micro-pauses
        /// resetting the timer) and to make the logic unit-testable.
        ///
        /// Rules:
        /// - If user AND NPC are both producing speech: accumulate overlap, reset pause accumulator.
        /// - If user is still speaking and the NPC response is still active but the NPC is
        ///   briefly silent (breathing, commas): keep accumulating overlap until the pause
        ///   accumulator exceeds <paramref name="npcPauseTolerance"/>. This allows users to
        ///   interrupt through natural NPC pauses.
        /// - If the pause exceeds tolerance, user stops speaking, or NPC response ends:
        ///   reset both overlap and pause accumulator.
        /// </summary>
        public static OverlapTickResult UpdateOverlapTimer(
            float currentOverlap,
            float currentNpcPauseAccumulator,
            bool userSpeaking,
            bool npcActuallySpeaking,
            bool npcResponding,
            float deltaTime,
            float npcPauseTolerance)
        {
            if (userSpeaking && npcActuallySpeaking)
            {
                return new OverlapTickResult(currentOverlap + deltaTime, 0f);
            }

            if (userSpeaking && npcResponding && !npcActuallySpeaking)
            {
                // User still talking, NPC in a momentary pause within an active response.
                var newPauseAccum = currentNpcPauseAccumulator + deltaTime;
                if (newPauseAccum < npcPauseTolerance)
                {
                    return new OverlapTickResult(currentOverlap + deltaTime, newPauseAccum);
                }
                // Pause exceeded tolerance — treat this as real silence and reset.
                return new OverlapTickResult(0f, 0f);
            }

            // User stopped speaking OR NPC response ended — reset both.
            return new OverlapTickResult(0f, 0f);
        }

        /// <summary>
        /// Coroutine: Monitor for interruption while user and NPC are both potentially talking
        /// This replaces the Update() loop with event-driven + coroutine approach
        /// </summary>
        private IEnumerator MonitorOverlapCoroutine()
        {
            float overlapTimer = 0f;
            float npcPauseAccumulator = 0f;
            float maxOverlapReached = 0f; // Tracked for production diagnostics on failure.

            // Resolved per frame, not once: SetAddressedNpc can land after the press, and it carries the
            // persona whose AllowInterruption and persistence time this decision is supposed to use.
            // Resolving once meant a late push had its policy ignored for the whole turn.
            //
            // Before v1.6.16 the fallback was 1.5f, which silently made interruption 3.75x
            // harder when config was unavailable. Now it matches the PersonaSO default and
            // logs a warning so the fallback is visible instead of silent.
            var allowInterruption = false;
            var persistenceTime = DefaultPersistenceTimeFallback;
            var reportedMissingConfiguration = false;
            var loggedStart = false;

            while (speechInputHandler != null && speechInputHandler.IsUserInputActive)
            {
                // Both re-read every frame. Which NPC is being talked over and whether it is audible are
                // the two facts this loop exists to watch; a press that arrives a frame before either of
                // them settles used to be judged on the answer it had at that instant and never again.
                var turnOwner = TurnOwnerClient;

                var target = ResolveInterruptionTarget(
                    _addressedPolicy, TargetFrom(_activeNpcConfig), DefaultPersistenceTimeFallback);
                allowInterruption = target.AllowInterruption;
                persistenceTime = target.PersistenceTime;

                // Only worth saying when there IS an NPC whose policy we failed to find. The loop now
                // runs on every press, and a press with nobody speaking has nothing to configure.
                if (turnOwner != null && !_addressedPolicy.IsPresent && _activeNpcConfig == null
                    && !reportedMissingConfiguration)
                {
                    reportedMissingConfiguration = true;
                    Debug.LogWarning(
                        $"[InterruptionManager] No NPC configuration for this turn — using fallback " +
                        $"persistence {DefaultPersistenceTimeFallback:F2}s. " +
                        $"This usually indicates a timing issue during scene load.");
                }

                if (enableVerboseLogging && !loggedStart && turnOwner != null)
                {
                    loggedStart = true;
                    Debug.Log($"[InterruptionManager] Overlap monitoring on {turnOwner.NpcName} - " +
                              $"allowInterruption: {allowInterruption}, persistence: {persistenceTime:F2}s, " +
                              $"nearEndMultiplier: {nearEndPersistenceMultiplier:F2}, " +
                              $"npcPauseTolerance: {npcPauseTolerance:F2}s");
                }

                // Get user speaking state from VAD
                bool userSpeaking = DetectUserSpeech();

                // Get NPC responding state
                bool npcResponding = turnOwner != null && turnOwner.IsTalking;

                // CRITICAL: Use VAD-based speech detection to distinguish actual speech from pauses
                bool npcActuallySpeaking = GetNpcActualSpeech(turnOwner);

                // The loop runs through the thinking phase but the thinking phase still CANNOT approve an
                // interruption: with no audio there is nothing to overlap, so UpdateOverlapTimer holds
                // the timer at zero, and _userInputStartedDuringNpcResponse keeps CheckNearEndCondition
                // out of it. Both matter. Two attempts on 2026-09-08 shipped broken for want of exactly
                // these: v5.7.0 gated it on how long the talk button was held, so a silent press
                // cancelled an answer; v5.8.0 used real speech but let CheckNearEndCondition see "stream
                // finished, buffer empty" — which is what a turn with no audio YET looks like — so the
                // persistence threshold collapsed to 25% and an ordinary press became an interruption
                // after 100 ms. Approving one is still open; see Concurrent-Turns-Plan step 15.
                //
                // What the loop being here DOES buy is the frame the audio starts on: from then on this
                // is an ordinary overlap that has to earn the full persistence time.

                // Track NPC response time
                if (npcResponding)
                {
                    if (_npcResponseStartTime <= 0)
                    {
                        _npcResponseStartTime = Time.time;
                    }
                    _npcStoppedSpeakingTime = 0;
                }
                else if (_npcResponseStartTime > 0)
                {
                    // NPC stopped responding
                    if (_npcStoppedSpeakingTime <= 0)
                    {
                        _npcStoppedSpeakingTime = Time.time;
                        if (enableVerboseLogging)
                        {
                            float duration = _npcStoppedSpeakingTime - _npcResponseStartTime;
                            Debug.Log($"[InterruptionManager] NPC stopped responding after {duration:F2}s");
                        }
                    }
                    _npcResponseStartTime = 0;
                }

                // Check for near-end condition
                bool isNearEnd = CheckNearEndCondition(npcResponding);

                // Update the overlap timer state via the pure helper (testable logic).
                var tickResult = UpdateOverlapTimer(
                    currentOverlap: overlapTimer,
                    currentNpcPauseAccumulator: npcPauseAccumulator,
                    userSpeaking: userSpeaking,
                    npcActuallySpeaking: npcActuallySpeaking,
                    npcResponding: npcResponding,
                    deltaTime: Time.deltaTime,
                    npcPauseTolerance: npcPauseTolerance);

                overlapTimer = tickResult.OverlapTimer;
                npcPauseAccumulator = tickResult.NpcPauseAccumulator;

                if (overlapTimer > maxOverlapReached)
                    maxOverlapReached = overlapTimer;

                if (enableVerboseLogging && overlapTimer > 0f)
                {
                    Debug.Log($"[InterruptionManager] Overlap: {overlapTimer:F2}s / {persistenceTime:F2}s " +
                              $"(pauseAccum: {npcPauseAccumulator:F2}s, near-end: {isNearEnd})");
                }

                if (ShouldInterrupt(overlapTimer, persistenceTime, isNearEnd, allowInterruption,
                        nearEndPersistenceMultiplier) && !_hasValidInterruption)
                {
                    _hasValidInterruption = true;
                    if (enableProductionDiagnostics)
                    {
                        var vadInfo = speechInputHandler?.VadManager?.GetDiagnosticInfo() ?? "n/a";
                        Debug.Log($"[InterruptionManager] INTERRUPT fired after {overlapTimer:F2}s overlap " +
                                  $"(persistence {persistenceTime:F2}s, near-end {isNearEnd}, VAD {vadInfo})");
                    }
                    OnInterruptionDetected();
                    yield break; // Stop monitoring after interruption detected
                }

                yield return null; // Check every frame
            }

            if (enableProductionDiagnostics && maxOverlapReached > 0f && !_hasValidInterruption)
            {
                var vadInfo = speechInputHandler?.VadManager?.GetDiagnosticInfo() ?? "n/a";
                Debug.Log($"[InterruptionManager] Overlap session ended WITHOUT interrupt. " +
                          $"Max overlap: {maxOverlapReached:F2}s / required {persistenceTime:F2}s. VAD {vadInfo}");
            }

            if (enableVerboseLogging)
            {
                Debug.Log("[InterruptionManager] Overlap monitoring ended");
            }
        }

        /// <summary>
        /// Check if near-end condition is met
        /// </summary>
        private bool CheckNearEndCondition(bool npcResponding)
        {
            if (!_userInputStartedDuringNpcResponse)
                return false;

            // Use cached StreamingAudioPlayer for performance
            var nearEndPlayer = TurnOwnerAudioPlayer;
            if (nearEndPlayer != null)
            {
                // Near-end = AudioStreamEnd received + BufferLevel < threshold
                bool streamCompleted = !nearEndPlayer.IsReceivingResponse;
                float bufferRemaining = nearEndPlayer.BufferLevel;

                bool isNearEnd = streamCompleted && bufferRemaining < nearEndThresholdSeconds;

                if (enableVerboseLogging && streamCompleted)
                {
                    Debug.Log($"[InterruptionManager] Stream completed, buffer: {bufferRemaining:F2}s, threshold: {nearEndThresholdSeconds:F2}s, near-end: {isNearEnd}");
                }

                if (isNearEnd)
                    return true;
            }

            // Also check if NPC recently stopped (within 500ms grace period)
            if (!npcResponding && _npcStoppedSpeakingTime > 0)
            {
                float timeSinceNpcStopped = Time.time - _npcStoppedSpeakingTime;
                if (timeSinceNpcStopped < 0.5f)
                {
                    if (enableVerboseLogging)
                    {
                        Debug.Log($"[InterruptionManager] Near-end: {timeSinceNpcStopped:F2}s after NPC stopped");
                    }
                    return true;
                }
            }

            return false;
        }

        private bool DetectUserSpeech()
        {
            // Use SpeechInputHandler's VAD result
            return speechInputHandler?.IsUserSpeaking ?? false;
        }

        /// <summary>
        /// Check if an interruption has been detected
        /// </summary>
        public bool HasDetectedInterruption()
        {
            return _hasValidInterruption;
        }

        /// <summary>
        /// Clear the interruption flag (should be called after processing)
        /// </summary>
        public void ClearInterruptionFlag()
        {
            _hasValidInterruption = false;
            if (enableVerboseLogging)
            {
                Debug.Log("[InterruptionManager] Interruption flag cleared");
            }
        }

        /// <summary>
        /// Whether the NPC whose turn this is may be interrupted at all, using the same precedence as the
        /// overlap monitor: the addressed NPC's policy, else the one a request was started for, else the
        /// permissive fallback.
        ///
        /// Exposed because the audible phase is not the only one in which a player interrupts. The
        /// overlap monitor can only judge a press that overlaps AUDIO, and between "the request went out"
        /// and "the first chunk plays" there is no audio to overlap with — several seconds of LLM and TTS
        /// latency in which the NPC is visibly thinking and the player may well cut in.
        /// </summary>
        public bool IsInterruptionAllowedForTurnOwner()
            => ResolveInterruptionTarget(_addressedPolicy, TargetFrom(_activeNpcConfig),
                DefaultPersistenceTimeFallback).AllowInterruption;

        /// <summary>
        /// Called when an interruption is detected. Made public for testing.
        /// </summary>
        public void OnInterruptionDetected()
        {
            if (enableVerboseLogging)
            {
                Debug.Log("[InterruptionManager] Interruption detected - notifying active NPC to stop playback");
            }

            // The NPC that was actually talked over - not whichever one a request was last started for,
            // which in a room with several speakers is a bystander whose audio must keep running.
            var interrupted = TurnOwnerClient;

            // Resolve the turn id BEFORE the event and BEFORE stopping the audio.
            // - The event makes the host start the player's next turn, which must not be the one named here.
            // - StopAudio raises playback-interrupted, which the client reports as "this turn's audio is
            //   finished" — and with the backend already done (conversationComplete lands ~200 ms into the
            //   speech) that releases the turn's routing. The router is what this lookup goes through, so
            //   asking afterwards asks a table we just cleared, one millisecond earlier: "could not resolve
            //   its turn id", every single time (session log 2026-09-08 09:39:45.117 release, 09:39:45.118
            //   failed lookup).
            var interruptedRequestId = ResolveInterruptedTurnId(interrupted);

            if (interrupted != null)
                interrupted.RecordWhatWasHeard();

            // Fire public event for AIBridgeRulesHandler to send PlayerInterruptedNPC to RuleSystem
            OnInterruption?.Invoke();

            // Fire event for tests (using null for persona object to avoid dependency)
            OnInterruptionDetectedEvent?.Invoke(null, "Interruption detected");

            if (interrupted == null)
            {
                Debug.LogWarning("[InterruptionManager] No NPC client to interrupt");
                return;
            }

            if (enableVerboseLogging)
            {
                Debug.Log($"[InterruptionManager] Interrupting {interrupted.NpcName}, IsTalking: {interrupted.IsTalking} - stopping its audio");
            }

            // Stop the NPC's audio playback (stops playback, clears buffer)
            interrupted.StopAudio();

            // Tell the backend to stop the TTS of the turn we just silenced locally.
            if (string.IsNullOrEmpty(interruptedRequestId))
            {
                // The local StopAudio has already happened, so the player hears the right thing; the
                // backend just keeps generating speech nobody will play. Sending the wrong id would be
                // worse: it stops a turn that was never interrupted.
                Debug.LogWarning($"[InterruptionManager] Interrupted {interrupted.NpcName} but could not resolve " +
                                 "its turn id — not notifying the backend. Its TTS will run to completion unheard.");
                return;
            }

            if (RequestOrchestrator.HasInstance)
            {
                // Notify backend: InterruptionOccurred (stop TTS, keep LLM for metadata)
                RequestOrchestrator.Instance.SendInterruptionOccurredToBackend(interruptedRequestId, "User interrupted NPC");
                if (enableVerboseLogging)
                {
                    Debug.Log($"[InterruptionManager] Sent InterruptionOccurred to backend for session {interruptedRequestId}");
                }
            }
        }

        /// <summary>
        /// The turn id of the NPC that was actually talked over.
        ///
        /// WHY not the orchestrator's current session: everything else in this method already decides on
        /// the addressed NPC — the comment above says the request NPC "in a room with several speakers is
        /// a bystander" — and only the backend notification still came from the microphone's session. That
        /// is about to mean strictly "the player's own turn", which would tell the backend to stop TTS on
        /// the player's turn while the client silenced a different NPC.
        ///
        /// The turn that is HEARD comes first. The router can hold several turns of one NPC: a turn the player
        /// abandoned by pressing again stays routed, and the next one can already be registered. Without
        /// backend audio (a scripted line plays) it is the newest turn. Returns null when it cannot be
        /// resolved; the caller then sends nothing rather than guessing.
        /// </summary>
        public static string ResolveInterruptedTurnId(NpcClientBase interrupted)
        {
            if (interrupted == null || !NpcMessageRouter.HasInstance)
                return null;

            var router = NpcMessageRouter.Instance;
            return router.IsRoutedTo(interrupted.AudibleTurnId, interrupted)
                ? interrupted.AudibleTurnId
                : router.GetActiveRequestForNpc(interrupted.NpcName);
        }
    }
}