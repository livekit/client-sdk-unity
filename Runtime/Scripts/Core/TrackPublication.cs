using System;
using LiveKit.Internal;
using LiveKit.Internal.FFI.Requests;
using LiveKit.Proto;

using LiveKit.Internal.FFI;
namespace LiveKit
{
    public class TrackPublication
    {
        private TrackPublicationInfo _info;
        public string Sid => _info.Sid;
        public string Name => _info.Name;
        public TrackKind Kind => _info.Kind;
        public TrackSource Source => _info.Source;
        public bool Simulcasted => _info.Simulcasted;
        public uint Width => _info.Width;
        public uint Height => _info.Height;
        public string MimeType => _info.MimeType;
        public bool Muted => _info.Muted;
        public Proto.EncryptionType EncryptionType => _info.EncryptionType;

        public Track Track { private set; get; }

        protected TrackPublication(TrackPublicationInfo info)
        {
            UpdateInfo(info);
        }

        internal void UpdateInfo(TrackPublicationInfo info)
        {
            _info = info;
        }

        internal void UpdateTrack(Track track)
        {
            Track = track;
        }

        internal void UpdateMuted(bool muted)
        {
            _info.Muted = muted;
            Track?.UpdateMuted(muted);
        }

        internal virtual void DisposeHandles()
        {
            Track?.DisposeHandles();
        }
    }

    public sealed class RemoteTrackPublication : TrackPublication
    {
        public new IRemoteTrack Track => base.Track as IRemoteTrack;
        public bool Subscribed = false;

        private FfiHandle Handle;

        internal RemoteTrackPublication(TrackPublicationInfo info, FfiHandle handle) : base(info)
        {
            Handle = handle;
        }

        internal override void DisposeHandles()
        {
            base.DisposeHandles();
            Handle?.Dispose();
        }

        public void SetSubscribed(bool subscribed)
        {
            Subscribed = subscribed;
            using var request = FFIBridge.Instance.NewRequest<SetSubscribedRequest>();
            var setSubscribed = request.request;
            setSubscribed.Subscribe = subscribed;
            setSubscribed.PublicationHandle = (ulong)Handle.DangerousGetHandle();
            using var response = request.Send();
        }

        /// <summary>
        /// For video tracks that support simulcasting, adjust subscribed quality.
        ///
        /// This indicates the highest quality the client can accept. If network
        /// bandwidth does not allow, the server will automatically reduce quality to
        /// optimize for uninterrupted video.
        /// </summary>
        public void SetVideoQuality(VideoQuality quality)
        {
            using var request = FFIBridge.Instance.NewRequest<SetRemoteTrackPublicationQualityRequest>();
            var setRemoteTrackPublicationQuality = request.request;
            setRemoteTrackPublicationQuality.TrackPublicationHandle = (ulong)Handle.DangerousGetHandle();
            setRemoteTrackPublicationQuality.Quality = quality;
            using var response = request.Send();
        }

        /// <summary>
        /// Request FlexFEC repair packets from the server for this video track.
        ///
        /// Use <see cref="FecProtectionMode.FecModeFixed"/> or <see cref="FecProtectionMode.FecModeMinimum"/>
        /// with a level (<see cref="FecProtectionLevel.FecLevelLow"/>, <see cref="FecProtectionLevel.FecLevelMedium"/>
        /// or <see cref="FecProtectionLevel.FecLevelHigh"/>, about 15/25/35% overhead),
        /// <see cref="FecProtectionMode.FecModeAdaptive"/> to follow packet loss, or
        /// <see cref="FecProtectionMode.FecModeDisabled"/> to stop. The setting changes without
        /// renegotiation and is kept across resubscriptions, so it can be called before the track
        /// is subscribed. It only takes effect when downstream FlexFEC is enabled on the server and
        /// the room has FlexFEC enabled (<see cref="RoomOptions.FlexFec"/>). Subscribed video tracks
        /// request adaptive protection by default until this is called.
        /// </summary>
        /// <example>
        /// <code>
        /// publication.SetFecProtection(new FecProtection
        /// {
        ///     Mode = FecProtectionMode.FecModeFixed,
        ///     Level = FecProtectionLevel.FecLevelMedium,
        /// });
        /// </code>
        /// </example>
        /// <param name="protection">The protection to request.</param>
        /// <exception cref="ArgumentNullException"><paramref name="protection"/> is null.</exception>
        /// <exception cref="InvalidOperationException">The publication is not a video track.</exception>
        public void SetFecProtection(FecProtection protection)
        {
            if (protection == null)
                throw new ArgumentNullException(nameof(protection));
            if (Kind != TrackKind.KindVideo)
                throw new InvalidOperationException(
                    $"SetFecProtection is only supported on video publications (sid={Sid})");

            using var request = FFIBridge.Instance.NewRequest<SetRemoteTrackPublicationFecProtectionRequest>();
            var setFecProtection = request.request;
            setFecProtection.TrackPublicationHandle = (ulong)Handle.DangerousGetHandle();
            setFecProtection.Protection = protection;
            using var response = request.Send();
        }
    }

    public sealed class LocalTrackPublication : TrackPublication
    {
        public new ILocalTrack Track => base.Track as ILocalTrack;

        private FfiHandle Handle;

        internal LocalTrackPublication(TrackPublicationInfo info, FfiHandle handle) : base(info)
        {
            Handle = handle;
        }

        /// <summary>
        /// Change the FlexFEC protection this published video track sends, without renegotiation.
        ///
        /// Use <see cref="FecProtectionMode.FecModeFixed"/> or <see cref="FecProtectionMode.FecModeMinimum"/>
        /// with a level (<see cref="FecProtectionLevel.FecLevelLow"/>, <see cref="FecProtectionLevel.FecLevelMedium"/>
        /// or <see cref="FecProtectionLevel.FecLevelHigh"/>, about 15/25/35% overhead),
        /// <see cref="FecProtectionMode.FecModeAdaptive"/> to follow packet loss, or
        /// <see cref="FecProtectionMode.FecModeDisabled"/> to stop. The protection is kept when the
        /// track is republished after a full reconnect. It has no effect on simulcast tracks, or when
        /// the room disables FlexFEC (<see cref="RoomOptions.FlexFec"/>).
        /// </summary>
        /// <example>
        /// <code>
        /// publication.SetFecProtection(new FecProtection
        /// {
        ///     Mode = FecProtectionMode.FecModeFixed,
        ///     Level = FecProtectionLevel.FecLevelMedium,
        /// });
        /// </code>
        /// </example>
        /// <param name="protection">The protection to send.</param>
        /// <exception cref="ArgumentNullException"><paramref name="protection"/> is null.</exception>
        /// <exception cref="InvalidOperationException">The publication is not a video track, the
        /// publication was released (for example because the room disconnected), or the sender
        /// rejected the change (for example because the track is no longer published).</exception>
        public void SetFecProtection(FecProtection protection)
        {
            if (protection == null)
                throw new ArgumentNullException(nameof(protection));
            if (Kind != TrackKind.KindVideo)
                throw new InvalidOperationException(
                    $"SetFecProtection is only supported on video publications (sid={Sid})");

            if (Handle.IsClosed || Handle.IsInvalid)
                throw new InvalidOperationException(
                    $"SetFecProtection failed (sid={Sid}): the publication has been released");

            using var request = FFIBridge.Instance.NewRequest<SetLocalTrackPublicationFecProtectionRequest>();
            var setFecProtection = request.request;
            setFecProtection.TrackPublicationHandle = (ulong)Handle.DangerousGetHandle();
            setFecProtection.Protection = protection;
            using var response = request.Send();
            FfiResponse res = response;
            // The FFI returns an empty response when it cannot handle the request.
            var result = res.SetLocalTrackPublicationFecProtection;
            if (result == null)
                throw new InvalidOperationException($"SetFecProtection failed (sid={Sid}): no response from the FFI");
            var error = result.Error;
            if (!string.IsNullOrEmpty(error))
                throw new InvalidOperationException($"SetFecProtection failed (sid={Sid}): {error}");
        }

        internal override void DisposeHandles()
        {
            base.DisposeHandles();
            Handle?.Dispose();
        }
    }
}