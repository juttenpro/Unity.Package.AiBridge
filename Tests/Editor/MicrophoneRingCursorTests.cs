using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Tsc.AIBridge.Audio.Capture;

namespace Tsc.AIBridge.Tests.Editor
{
    /// <summary>
    /// BUSINESS REQUIREMENT: everything the player says reaches the speech recognition once, in order.
    ///
    /// WHY: the microphone records into a clip that starts over every 10 seconds. At each start-over the end of the clip
    /// was skipped, and after a hitch of more than a second everything beyond the first second was: words went missing.
    /// HOW: a simulated microphone writes the numbers 0, 1, 2... into a ring and the test reads along.
    /// NOT COVERED: Unity's Microphone and AudioClip themselves; see MicrophoneCaptureStartTests for the real ones.
    /// </summary>
    [TestFixture]
    public class MicrophoneRingCursorTests
    {
        private const int Length = 160000; // 10 s at 16 kHz
        private const int MaxBlock = 16000;

        private MicrophoneRingCursor _cursor;
        private int[] _ring;
        private List<int> _heard;
        private int _written;

        [SetUp]
        public void SetUp()
        {
            _cursor = new MicrophoneRingCursor();
            _ring = new int[Length];
            _heard = new List<int>();
            _written = 0;
        }

        [Test]
        public void TalkingPastTheEndOfTheClip_LosesNothing()
        {
            while (_written < Length * 2.5)
                RecordThenRead(773); // a frame's worth that does not divide the clip length

            Assert.That(_heard, Is.EqualTo(Enumerable.Range(0, _written)),
                "Sound is missing or repeated where the recording starts over: the player's words are cut.");
        }

        [Test]
        public void AHitchOfFourSeconds_LosesNothing()
        {
            RecordThenRead(Length - 1000);
            _heard.Clear();
            var before = _written;

            RecordThenRead(64000);

            Assert.That(_heard, Is.EqualTo(Enumerable.Range(before, 64000)),
                "What the player said while the app stood still is missing.");
        }

        [Test]
        public void NoBlockIsLargerThanTheMaximum()
        {
            Record(64000);

            while (_cursor.TryTake(Position, Length, MaxBlock, out _, out var count))
                Assert.LessOrEqual(count, MaxBlock);
        }

        [Test]
        public void APositionThatStepsBack_DoesNotRepeatOldSound()
        {
            RecordThenRead(50000);

            Assert.IsFalse(_cursor.TryTake(Position - 100, Length, MaxBlock, out _, out _),
                "A small step back by the device replays the last ten seconds to the speech recognition.");

            _heard.Clear();
            RecordThenRead(500);
            Assert.That(_heard, Is.EqualTo(Enumerable.Range(49900, 600)), "Reading did not go on after the step back.");
        }

        private int Position => _written % Length;

        private void RecordThenRead(int samples)
        {
            Record(samples);
            while (_cursor.TryTake(Position, Length, MaxBlock, out var start, out var count))
                for (var i = 0; i < count; i++)
                    _heard.Add(_ring[(start + i) % Length]);
        }

        private void Record(int samples)
        {
            for (var i = 0; i < samples; i++, _written++)
                _ring[_written % Length] = _written;
        }
    }
}
