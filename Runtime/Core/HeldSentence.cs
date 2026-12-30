using System;
using System.Collections.Generic;

namespace Tsc.AIBridge.Core
{
    /// <summary>
    /// One sentence of the player, held until the backend knows its turn. As long as the player speaks, the sound waits
    /// in the encoder's own queue. That queue is emptied by every new recording, so a finished sentence keeps its sound
    /// here. It belongs to one turn and disappears with it.
    /// </summary>
    internal sealed class HeldSentence
    {
        /// <summary>False from the moment the backend knows the turn: what the player still says goes out at once.</summary>
        public bool IsHeld { get; private set; } = true;

        /// <summary>The whole sentence, or null while the player is still speaking.</summary>
        public IReadOnlyList<byte[]> Sound { get; private set; }

        public void Finish(IReadOnlyList<byte[]> sound) =>
            Sound = sound ?? throw new ArgumentNullException(nameof(sound));

        public void LetGo() => IsHeld = false;
    }
}
