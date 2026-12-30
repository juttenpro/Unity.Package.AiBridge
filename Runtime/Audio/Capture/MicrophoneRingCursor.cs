namespace Tsc.AIBridge.Audio.Capture
{
    /// <summary>
    /// Keeps track of what has been read from the microphone's clip, which records in a circle.
    /// Positions and counts are in samples per channel, like Unity's Microphone.GetPosition.
    /// </summary>
    public sealed class MicrophoneRingCursor
    {
        private int _readPosition;

        public void Reset() => _readPosition = 0;

        /// <summary>Gives the next block to read, up to <paramref name="position"/>. Call it until it returns false.</summary>
        /// <param name="position">Where the microphone is writing now.</param>
        /// <param name="length">Length of the clip.</param>
        /// <param name="maxCount">Largest block.</param>
        /// <param name="start">First sample. The block may run past the end of the clip and go on at its start.</param>
        /// <param name="count">Number of samples.</param>
        public bool TryTake(int position, int length, int maxCount, out int start, out int count)
        {
            start = _readPosition;
            count = 0;

            var unread = (position - _readPosition + length) % length;

            // A device may report a position just before the previous one, which looks like almost a full circle.
            // Reading that would repeat old sound, so go on from here.
            if (unread > length / 2)
            {
                _readPosition = position;
                return false;
            }

            if (unread == 0)
                return false;

            count = unread < maxCount ? unread : maxCount;
            _readPosition = (_readPosition + count) % length;
            return true;
        }
    }
}
