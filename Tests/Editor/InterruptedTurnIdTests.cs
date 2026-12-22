using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using Tsc.AIBridge.Audio.Interruption;
using Tsc.AIBridge.Core;
using UnityEngine;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: when the player talks over an NPC, the backend must be told to stop the TTS
    /// of THAT NPC's turn.
    ///
    /// WHY: the notification was the last thing in the interruption path still taken from the
    /// orchestrator's current session. Everything else already decides on the NPC that was actually
    /// talked over — its own comment calls the request NPC "a bystander in a room with several speakers".
    /// The current session is about to mean strictly "the player's own microphone turn", which would have
    /// the client silence NPC A locally while telling the backend to stop generating speech for the
    /// player's turn: A keeps being synthesised at cost, and an unrelated turn gets cut.
    ///
    /// Resolution goes through the router, which knows which turn belongs to which NPC. One live turn per
    /// NPC is the enforced invariant, so the lookup is unambiguous. When it cannot be resolved, nothing is
    /// sent — the local stop has already happened, and a wrong id would cut a turn nobody interrupted.
    /// </summary>
    [TestFixture]
    public class InterruptedTurnIdTests
    {
        private readonly List<GameObject> _npcObjects = new List<GameObject>();

        [SetUp]
        public void SetUp()
        {
            NpcMessageRouter.Instance.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            NpcMessageRouter.Instance.Reset();

            foreach (var go in _npcObjects)
                if (go != null)
                    Object.DestroyImmediate(go);
            _npcObjects.Clear();
        }

        [Test]
        public void TheInterruptedNpcsOwnTurnIsResolved()
        {
            var marc = NewNpc("Marc");
            var esra = NewNpc("Esra");
            NpcMessageRouter.Instance.RegisterNpc(marc);
            NpcMessageRouter.Instance.RegisterNpc(esra);
            NpcMessageRouter.Instance.SetActiveRequest("marc-turn", "Marc");
            NpcMessageRouter.Instance.SetActiveRequest("esra-turn", "Esra");

            Assert.AreEqual("marc-turn", InterruptionManager.ResolveInterruptedTurnId(marc),
                "Talking over Marc must stop Marc's turn.");
            Assert.AreEqual("esra-turn", InterruptionManager.ResolveInterruptedTurnId(esra),
                "And talking over Esra must stop Esra's — not whichever turn started last.");
        }

        [Test]
        public void AnNpcWithNoLiveTurnResolvesToNothing()
        {
            // Nothing to stop. The caller must send nothing rather than fall back to another turn.
            var marc = NewNpc("Marc");
            NpcMessageRouter.Instance.RegisterNpc(marc);

            Assert.IsNull(InterruptionManager.ResolveInterruptedTurnId(marc));
        }

        [Test]
        public void AnotherNpcsLiveTurnIsNeverBorrowed()
        {
            // The precise failure this replaces: one NPC has a turn, the one being interrupted does not.
            var marc = NewNpc("Marc");
            var esra = NewNpc("Esra");
            NpcMessageRouter.Instance.RegisterNpc(marc);
            NpcMessageRouter.Instance.RegisterNpc(esra);
            NpcMessageRouter.Instance.SetActiveRequest("esra-turn", "Esra");

            Assert.IsNull(InterruptionManager.ResolveInterruptedTurnId(marc),
                "Marc has no turn, so nothing may be stopped — certainly not Esra's.");
        }

        /// <summary>
        /// WHY: a re-press on the same NPC abandons the previous turn, and that turn stays routed because its
        /// audio may still arrive. The lookup returned the oldest one, so the backend was told to stop a dead
        /// turn (~50 times on 2026-12-01) and finished the interrupted answer unheard.
        /// </summary>
        [Test]
        public void ATurnThePlayerAbandonedIsNotReportedAsInterrupted()
        {
            var marc = NewNpc("Marc");
            NpcMessageRouter.Instance.RegisterNpc(marc);
            NpcMessageRouter.Instance.SetActiveRequest("abandoned", "Marc");
            NpcMessageRouter.Instance.SetActiveRequest("speaking", "Marc");

            Assert.AreEqual("speaking", InterruptionManager.ResolveInterruptedTurnId(marc),
                "The backend stops a turn the player abandoned earlier; the interrupted answer is synthesised unheard.");
        }

        /// <summary>WHY: "newest" must hold after turns ended too; a dictionary reuses the place of a removed entry.</summary>
        [Test]
        public void TheNewestTurnIsFoundAfterAnOlderOneEnded()
        {
            var marc = NewNpc("Marc");
            NpcMessageRouter.Instance.RegisterNpc(marc);
            NpcMessageRouter.Instance.SetActiveRequest("first", "Marc");
            NpcMessageRouter.Instance.SetActiveRequest("abandoned", "Marc");
            NpcMessageRouter.Instance.ClearRequest("first");
            NpcMessageRouter.Instance.SetActiveRequest("newest", "Marc");

            Assert.AreEqual("newest", NpcMessageRouter.Instance.GetActiveRequestForNpc("Marc"));

            NpcMessageRouter.Instance.ClearRequest("newest");

            Assert.AreEqual("abandoned", NpcMessageRouter.Instance.GetActiveRequestForNpc("Marc"),
                "The remaining turn must still be found: its messages still route.");
        }

        /// <summary>
        /// WHY: newest is not enough. The player's next turn can be registered while the answer still plays;
        /// reporting that one would silence the reply to what the player says right now.
        /// </summary>
        [Test]
        public void TheTurnThatIsHeardWinsFromANewerOne()
        {
            var marc = NewNpc<AudibleNpcClient>("Marc");
            marc.Audible = "speaking";
            NpcMessageRouter.Instance.RegisterNpc(marc);
            NpcMessageRouter.Instance.SetActiveRequest("abandoned", "Marc");
            NpcMessageRouter.Instance.SetActiveRequest("speaking", "Marc");
            NpcMessageRouter.Instance.SetActiveRequest("players-next-turn", "Marc");

            Assert.AreEqual("speaking", InterruptionManager.ResolveInterruptedTurnId(marc),
                "The player's own next turn is stopped: the NPC would not answer what the player says now.");
        }

        /// <summary>WHY: the last heard turn is remembered after it ended, while a scripted line may be playing.</summary>
        [Test]
        public void AHeardTurnThatHasEndedIsNotReported()
        {
            var marc = NewNpc<AudibleNpcClient>("Marc");
            marc.Audible = "ended";
            NpcMessageRouter.Instance.RegisterNpc(marc);
            NpcMessageRouter.Instance.SetActiveRequest("ended", "Marc");
            NpcMessageRouter.Instance.ClearRequest("ended");

            Assert.IsNull(InterruptionManager.ResolveInterruptedTurnId(marc));
        }

        /// <summary>
        /// WHY: OnInterruption makes the host start the player's next turn. Resolving afterwards can name that
        /// new turn when the NPC was interrupted during a scripted line.
        /// </summary>
        [Test]
        public void TheTurnIsResolvedBeforeTheHostStartsTheNextOne()
        {
            var marc = NewNpc("Marc");
            NpcMessageRouter.Instance.RegisterNpc(marc);
            var managerObject = new GameObject("Manager");
            _npcObjects.Add(managerObject);
            var manager = managerObject.AddComponent<InterruptionManager>();
            manager.SetAddressedNpc(marc, new InterruptionTarget(true, 0.4f));
            manager.OnInterruption += () => NpcMessageRouter.Instance.SetActiveRequest("players-next-turn", "Marc");

            var unresolved = false;
            Application.LogCallback handler = (condition, _, type) =>
                unresolved |= type == LogType.Warning && condition.Contains("could not resolve");
            Application.logMessageReceived += handler;
            try
            {
                manager.OnInterruptionDetected();
            }
            finally
            {
                Application.logMessageReceived -= handler;
            }

            Assert.IsTrue(unresolved,
                "No turn was running, yet one was named: the backend stops the turn the player has just started.");
        }

        [Test]
        public void NoNpcResolvesToNothing()
        {
            Assert.IsNull(InterruptionManager.ResolveInterruptedTurnId(null));
        }

        private SimpleNpcClient NewNpc(string name) => NewNpc<SimpleNpcClient>(name);

        private T NewNpc<T>(string name) where T : SimpleNpcClient
        {
            var go = new GameObject(name);
            _npcObjects.Add(go);
            var client = go.AddComponent<T>();
            var nameField = typeof(SimpleNpcClient).GetField("npcName",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
            Assert.IsNotNull(nameField, "SimpleNpcClient.npcName not found — the stub cannot be named");
            nameField.SetValue(client, name);
            return client;
        }
    }

    /// <summary>An NPC whose heard turn the test decides; AudioStreamEndDispatchTests covers how it is tracked.</summary>
    internal sealed class AudibleNpcClient : SimpleNpcClient
    {
        public string Audible;

        public override string AudibleTurnId => Audible;
    }
}
