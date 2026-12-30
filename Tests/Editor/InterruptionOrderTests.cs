using System.Collections.Generic;
using NUnit.Framework;
using Tsc.AIBridge.Audio.Interruption;
using Tsc.AIBridge.Core;
using UnityEngine;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: the NPC answers an interruption knowing what the player heard.
    ///
    /// WHY: the host writes the next request the moment it hears of the interruption. The record of the conversation was
    /// only shortened when the sound stopped, just after that, so the model thought its whole answer had been heard.
    /// </summary>
    [TestFixture]
    public class InterruptionOrderTests
    {
        [Test]
        public void WhatWasHeardIsRecorded_BeforeTheHostWritesTheNextRequest()
        {
            var steps = new List<string>();
            var go = new GameObject(nameof(InterruptionOrderTests));
            try
            {
                var npc = go.AddComponent<RecordingNpcClient>();
                npc.Steps = steps;
                var manager = go.AddComponent<InterruptionManager>();
                manager.SetAddressedNpc(npc, InterruptionTarget.None);
                manager.OnInterruption += () => steps.Add("host");

                manager.OnInterruptionDetected();

                Assert.That(steps, Is.EqualTo(new[] { "record", "host", "sound stops" }),
                    "The next request goes out with an answer the player never heard to the end.");
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        private class RecordingNpcClient : SimpleNpcClient
        {
            public List<string> Steps { get; set; }
            public override void RecordWhatWasHeard() => Steps.Add("record");
            public override void StopAudio() => Steps.Add("sound stops");
        }
    }
}
