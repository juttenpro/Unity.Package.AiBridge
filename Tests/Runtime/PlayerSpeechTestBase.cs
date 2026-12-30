using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Tsc.AIBridge.Audio.Capture;
using Tsc.AIBridge.Audio.Processing;
using Tsc.AIBridge.Core;
using Tsc.AIBridge.Handlers;
using Tsc.AIBridge.Input;
using Tsc.AIBridge.Messages;
using Tsc.AIBridge.Utilities;
using Tsc.AIBridge.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Tsc.AIBridge.Tests.Runtime
{
    /// <summary>
    /// A player who talks to an NPC: the real orchestrator and the real speech input, wired by Unity itself, because
    /// what goes wrong here is the order in which those two do things. Only the microphone, the connection and the
    /// NPC are stand-ins.
    /// </summary>
    public abstract class PlayerSpeechTestBase
    {
        protected const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

        /// <summary>The headset's button, which the recording follows; or a screen button, which starts and stops it itself.</summary>
        public enum TalkButton { Headset, Screen }

        protected readonly List<GameObject> _objects = new List<GameObject>();
        protected RequestOrchestrator _orchestrator;
        protected SpeechInputHandler _speechInput;
        protected RecordingSocket _socket;
        protected StandInNpc _npc;
        protected List<TurnEnded> _ended;
        protected int _recordingsStopped;
        protected int _noSpeechReports;

        [SetUp]
        public void SetUp()
        {
            _objects.Clear();
            Create<AudioListener>("Listener");
            Create<StandInMicrophone>("Speech input");
            _speechInput = _objects[_objects.Count - 1].AddComponent<SpeechInputHandler>();
            _socket = Create<RecordingSocket>("Socket");
            _npc = Create<StandInNpc>("Npc");
            _orchestrator = Create<RequestOrchestrator>("Orchestrator");

            _orchestrator.speechInputHandler = _speechInput;
            SetField("_webSocketClient", _socket);
            _orchestrator.SetNpcProvider(new Provider(_npc));

            _ended = new List<TurnEnded>();
            _recordingsStopped = 0;
            _noSpeechReports = 0;
            _orchestrator.TurnEnded += _ended.Add;
            _orchestrator.OnSttFailed += _ => _noSpeechReports++;
            _speechInput.OnRecordingStopped += () => _recordingsStopped++;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var created in _objects)
                if (created != null)
                    Object.DestroyImmediate(created);
        }

        // --- driving --------------------------------------------------------------------------------

        protected IEnumerator SpeakTo(string requestId, TalkButton button, bool serverIsReady = true)
        {
            yield return null; // Unity's Start wires the two together
            Press(button);
            Ask(requestId);
            yield return null;
            yield return null;
            CollectionAssert.Contains(_socket.Started, requestId, "precondition: the turn is under way");
            if (!serverIsReady)
                yield break;

            _npc.ServerIsReady();
            yield return null;
            yield return null;
        }

        protected void Press(TalkButton button)
        {
            if (button == TalkButton.Headset)
                CallInput("OnPttPressed");
            else
                _speechInput.StartRecording();
        }

        protected void Release(TalkButton button)
        {
            if (button == TalkButton.Headset)
                CallInput("OnPttReleased");
            else
                _speechInput.StopRecording();
        }

        protected void Ask(string requestId, string npcId = "npc-marc") => _orchestrator.StartConversationRequest(new ConversationRequest
        {
            RequestId = requestId,
            NpcId = npcId,
            Messages = new List<ChatMessage> { new ChatMessage { Role = "system", Content = "Test" } }
        });

        /// <summary>One encoded piece of sound, as the encoder delivers it: held until the server knows the turn.</summary>
        protected void Say(byte content)
        {
            var method = typeof(AudioStreamProcessor).GetMethod("HandleEncodedAudio", PrivateInstance);
            Assert.IsNotNull(method, "HandleEncodedAudio not found on AudioStreamProcessor");
            method.Invoke(_speechInput.AudioStreamProcessor, new object[] { new[] { content } });
        }

        /// <summary>One encoded piece of sound, past the point where it is held. The encoder itself is native code.</summary>
        protected void Encoded(byte content)
        {
            var field = typeof(AudioStreamProcessor).GetField("OnOpusAudioEncoded", PrivateInstance);
            Assert.IsNotNull(field, "OnOpusAudioEncoded not found on AudioStreamProcessor");
            ((Action<byte[]>)field.GetValue(_speechInput.AudioStreamProcessor)).Invoke(new[] { content });
        }

        /// <summary>The two handlers of the input action; null stands for its empty context.</summary>
        protected void CallInput(string name)
        {
            var method = typeof(SpeechInputHandler).GetMethod(name, PrivateInstance);
            Assert.IsNotNull(method, $"{name} not found on SpeechInputHandler");
            method.Invoke(_speechInput, new object[] { null });
        }

        /// <summary>Half a second in the room, as the voice detection judges it; with an open microphone that is the button.</summary>
        protected void Hear(bool voice)
        {
            var method = typeof(SpeechInputHandler).GetMethod("ProcessVoiceActivation", PrivateInstance);
            Assert.IsNotNull(method, "ProcessVoiceActivation not found on SpeechInputHandler");
            method.Invoke(_speechInput, new object[] { new float[MicrophoneCapture.Frequency / 2], voice });
        }

        /// <summary>A message from the server, on the way every message comes in.</summary>
        protected void ServerSends(string json) => CallSocket("HandleTextMessage", json);

        protected void ServerSendsSound(string requestId, byte content)
        {
            var id = System.Text.Encoding.UTF8.GetBytes(requestId);
            CallSocket("HandleBinaryMessage",
                new byte[] { 0xAD, (byte)id.Length }.Concat(id).Append(content).ToArray()); // as BinaryAudioWrapper reads it
        }

        private void CallSocket(string name, object message)
        {
            var method = typeof(WebSocketClient).GetMethod(name, PrivateInstance);
            Assert.IsNotNull(method, $"{name} not found on WebSocketClient");
            method.Invoke(_socket, new[] { message });
        }

        protected static IEnumerator AFewFrames()
        {
            for (var frame = 0; frame < 5; frame++)
                yield return null;
        }

        protected void AssertEnds(string because, params (string id, TurnEndReason reason)[] expected) =>
            CollectionAssert.AreEqual(expected, _ended.Select(t => (t.RequestId, t.Reason)).ToArray(), because);

        protected T Create<T>(string name) where T : Component
        {
            var created = new GameObject(name);
            _objects.Add(created);
            return created.AddComponent<T>();
        }

        protected void SetField(string name, object value)
        {
            var field = typeof(RequestOrchestrator).GetField(name, PrivateInstance);
            Assert.IsNotNull(field, $"{name} not found on RequestOrchestrator");
            field.SetValue(_orchestrator, value);
        }

        // --- stand-ins ------------------------------------------------------------------------------

        protected sealed class RecordingSocket : WebSocketClient
        {
            public List<string> Started { get; } = new List<string>();
            public SessionStartMessage LastStart { get; private set; }
            public List<string> Finished { get; } = new List<string>();
            public List<string> Cancelled { get; } = new List<string>();
            public List<byte> Audio { get; } = new List<byte>();

            /// <summary>Everything the server hears about the player's turns, in order.</summary>
            public List<string> Sent { get; } = new List<string>();

            // Hides the real start-up, which opens a connection.
            private void Awake() { }
            private void Start() { }

            public bool Connected { get; set; } = true;
            public Task Starting { get; set; } = Task.CompletedTask;
            public Task SendingEndOfSpeech { get; set; } = Task.CompletedTask;

            public override bool IsConnected => Connected;

            public override Task SendSessionStartAsync(SessionStartMessage message, CancellationToken cancellationToken = default)
            {
                Started.Add(message.RequestId);
                LastStart = message;
                Sent.Add("start " + message.RequestId);
                return Starting;
            }

            public override Task SendTextInputAsync(TextInputMessage message)
            {
                Started.Add(message.RequestId);
                return Task.CompletedTask;
            }

            public override Task SendEndOfSpeechAsync(string requestId, CancellationToken cancellationToken = default)
            {
                Finish("speech " + requestId);
                return SendingEndOfSpeech;
            }

            public override Task SendEndOfAudioAsync(string requestId, CancellationToken cancellationToken = default)
            {
                Finish("audio " + requestId);
                return Task.CompletedTask;
            }

            public override Task SendSessionCancelAsync(SessionCancelMessage message)
            {
                Cancelled.Add(message.RequestId);
                return Task.CompletedTask;
            }

            public override Task SendBinaryAsync(byte[] data)
            {
                Audio.AddRange(data);
                Sent.Add("sound " + string.Join(",", data));
                return Task.CompletedTask;
            }

            /// <summary>The connection is gone, and the client noticed.</summary>
            public void Drop()
            {
                Connected = false;
                RaiseDisconnected(NativeWebSocket.WebSocketCloseCode.Abnormal);
            }

            private void Finish(string what)
            {
                Finished.Add(what);
                Sent.Add(what);
            }
        }

        protected sealed class StandInNpc : NpcClientBase
        {
            public override string NpcName => "Marc";
            protected override void ValidateConfiguration() { }
            public List<byte> Heard { get; } = new List<byte>();
            public override void OnBinaryMessage(byte[] data) => Heard.AddRange(data);
            /// <summary>The first sound of an answer is in, and waits for a clip the NPC is saying.</summary>
            public void SoundArrivesBehindAClip(string requestId)
            {
                _audioMessageHandler = new AudioMessageHandler(NpcName, new AudioStreamProcessor(null));
                _audioMessageHandler.OnStreamingAudioStarting += () => false;
                _audioMessageHandler.OnNewRequest(requestId);
                _audioMessageHandler.ProcessBinaryMessage(System.Text.Encoding.ASCII.GetBytes("OggS"));
            }

            public bool HasSoundWaiting => _audioMessageHandler.IsBufferingForQueue;

            public void ServerIsReady() => MetadataHandler.ProcessMessage("{\"type\":\"SessionStarted\"}");
        }

#pragma warning disable CS0067 // the interfaces ask for these events; nothing here raises them
        protected sealed class StandInMicrophone : MonoBehaviour, IAudioCaptureProvider
        {
            public event Action OnCaptureStarted;
            public event Action OnCaptureStopped;
            public event Action<float[]> OnAudioDataAvailable;
            public event Action<string> OnError;
            public bool IsCapturing => true;
            public int SampleRate => 16000;
            public int Channels => 1;
            public float CurrentVolume => 0f;
            public string SelectedDevice => "Stand-in";
            public void StartCapture() { }
            public void StopCapture() { }
            public bool SelectDevice(string deviceName) => true;
            public string[] GetAvailableDevices() => new[] { "Stand-in" };
        }

        protected sealed class Provider : INpcProvider
        {
            private readonly NpcClientBase _npc;
            public Provider(NpcClientBase npc) => _npc = npc;
            public INpcConfiguration GetNpcConfiguration(string npcId) => null;
            public NpcClientBase GetNpcClient(string npcId) => _npc;
        }
#pragma warning restore CS0067
    }
}
