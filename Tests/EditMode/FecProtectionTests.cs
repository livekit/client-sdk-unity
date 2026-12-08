using System;
using LiveKit.Internal.FFI;
using LiveKit.Proto;
using NUnit.Framework;

namespace LiveKit.EditModeTests
{
    public class FecProtectionTests
    {
        static RemoteTrackPublication Publication(TrackKind kind)
        {
            // IntPtr.Zero makes the handle invalid, so disposing it never calls into FFI.
            var info = new TrackPublicationInfo { Sid = "TR_TEST", Kind = kind };
            return new RemoteTrackPublication(info, new FfiHandle(IntPtr.Zero));
        }

        [Test]
        public void SetFecProtection_Throws_ForAudioPublication()
        {
            var publication = Publication(TrackKind.KindAudio);
            var protection = new FecProtection { Mode = FecProtectionMode.FecModeAdaptive };

            Assert.Throws<InvalidOperationException>(() => publication.SetFecProtection(protection));
        }

        [Test]
        public void SetFecProtection_Throws_ForNullProtection()
        {
            var publication = Publication(TrackKind.KindVideo);

            Assert.Throws<ArgumentNullException>(() => publication.SetFecProtection(null));
        }
    }
}
