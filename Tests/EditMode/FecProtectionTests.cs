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

        static LocalTrackPublication LocalPublication(TrackKind kind)
        {
            var info = new TrackPublicationInfo { Sid = "TR_TEST", Kind = kind };
            return new LocalTrackPublication(info, new FfiHandle(IntPtr.Zero));
        }

        [Test]
        public void RoomOptions_FlexFec_DefaultsToTrue()
        {
            var options = new RoomOptions();

            Assert.IsTrue(options.FlexFec);
            Assert.IsTrue(options.ToProto().FlexFec);
        }

        [Test]
        public void RoomOptions_FlexFec_CanBeDisabled()
        {
            var options = new RoomOptions { FlexFec = false };

            var proto = options.ToProto();

            Assert.IsTrue(proto.HasFlexFec);
            Assert.IsFalse(proto.FlexFec);
        }

        [Test]
        public void LocalSetFecProtection_Throws_ForAudioPublication()
        {
            var publication = LocalPublication(TrackKind.KindAudio);
            var protection = new FecProtection { Mode = FecProtectionMode.FecModeAdaptive };

            Assert.Throws<InvalidOperationException>(() => publication.SetFecProtection(protection));
        }

        [Test]
        public void LocalSetFecProtection_Throws_ForNullProtection()
        {
            var publication = LocalPublication(TrackKind.KindVideo);

            Assert.Throws<ArgumentNullException>(() => publication.SetFecProtection(null));
        }

        [Test]
        public void LocalSetFecProtection_Throws_ForInvalidHandle()
        {
            var publication = LocalPublication(TrackKind.KindVideo);
            var protection = new FecProtection { Mode = FecProtectionMode.FecModeAdaptive };

            Assert.Throws<InvalidOperationException>(() => publication.SetFecProtection(protection));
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
