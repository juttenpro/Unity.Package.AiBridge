using System;
using Newtonsoft.Json.Linq;
using Tsc.AIBridge.Messages;

namespace Tsc.AIBridge.WebSocket
{
    /// <summary>
    /// Stands between the server and an NPC for a turn whose answer is no longer wanted, because the next turn answers
    /// it as well. Lets through what the player said and how the turn goes, and refuses the answer: text, sound,
    /// gestures. Refused here, on arrival, because the NPC remembers which turn spoke last.
    /// </summary>
    internal sealed class SentenceOnlyHandler : INpcMessageHandler
    {
        private readonly INpcMessageHandler _npc;

        public SentenceOnlyHandler(INpcMessageHandler npc) =>
            _npc = npc ?? throw new ArgumentNullException(nameof(npc));

        public void OnTextMessage(string json)
        {
            if (IsAboutTheSentence(JObject.Parse(json)["type"]?.ToString()))
                _npc.OnTextMessage(json);
        }

        public void OnBinaryMessage(byte[] data) { }

        public void OnRequestComplete(string requestId) => _npc.OnRequestComplete(requestId);

        private static bool IsAboutTheSentence(string messageType) =>
            messageType == WebSocketMessageTypes.SessionStarted ||
            messageType == WebSocketMessageTypes.Transcription ||
            messageType == "transcript" || // as ConversationMetadataHandler accepts it
            messageType == WebSocketMessageTypes.NoTranscript ||
            messageType == WebSocketMessageTypes.ConversationComplete;
    }
}
