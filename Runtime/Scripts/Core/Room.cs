using System;
using System.Collections.Generic;
using LiveKit.Internal;
using LiveKit.Proto;
using System.Runtime.InteropServices;
using LiveKit.Internal.FFI.Requests;
using UnityEngine;

using LiveKit.Internal.Threading;
using LiveKit.Internal.FFI;
namespace LiveKit
{
    public enum IceTransportType
    {
        TRANSPORT_RELAY = 0,
        TRANSPORT_NOHOST = 1,
        TRANSPORT_ALL = 2
    }

    public enum ContinualGatheringPolicy
    {
        GATHER_ONCE = 0,
        GATHER_CONTINUALLY = 1
    }


    public class IceServer
    {
        public string[] Urls;
        public string Username;
        public string Password;

        public Proto.IceServer ToProto()
        {
            var proto = new Proto.IceServer();
            proto.Username = Username;
            proto.Password = Password;
            proto.Urls.AddRange(Urls);

            return proto;
        }
    }

    public class RTCConfiguration
    {
        IceTransportType IceTransportType = IceTransportType.TRANSPORT_ALL;
        ContinualGatheringPolicy ContinualGatheringPolicy = ContinualGatheringPolicy.GATHER_ONCE;
        IceServer[] IceServers;

        public Proto.RtcConfig ToProto()
        {
            var proto = new Proto.RtcConfig();

            switch (ContinualGatheringPolicy)
            {
                case ContinualGatheringPolicy.GATHER_ONCE:
                    proto.ContinualGatheringPolicy = Proto.ContinualGatheringPolicy.GatherOnce;
                    break;
                case ContinualGatheringPolicy.GATHER_CONTINUALLY:
                    proto.ContinualGatheringPolicy = Proto.ContinualGatheringPolicy.GatherContinually;
                    break;
            }

            switch (IceTransportType)
            {
                case IceTransportType.TRANSPORT_ALL:
                    proto.IceTransportType = Proto.IceTransportType.TransportAll;
                    break;
                case IceTransportType.TRANSPORT_RELAY:
                    proto.IceTransportType = Proto.IceTransportType.TransportRelay;
                    break;
                case IceTransportType.TRANSPORT_NOHOST:
                    proto.IceTransportType = Proto.IceTransportType.TransportNohost;
                    break;
            }

            foreach (var item in IceServers)
            {
                proto.IceServers.Add(item.ToProto());
            }

            return proto;
        }
    }


    public class RoomOptions
    {
        public bool AutoSubscribe = true;
        public bool Dynacast = true;
        public bool AdaptiveStream = true;
        public uint JoinRetries = 3;
        public RTCConfiguration RtcConfig = null;
        public E2EEOptions E2EE = null;

        public Proto.RoomOptions ToProto()
        {
            var proto = new Proto.RoomOptions();

            proto.AutoSubscribe = AutoSubscribe;
            proto.Dynacast = Dynacast;
            proto.AdaptiveStream = AdaptiveStream;
            proto.JoinRetries = JoinRetries;
            proto.RtcConfig = RtcConfig?.ToProto();
#pragma warning disable CS0612 // Type or member is obsolete
            proto.E2Ee = E2EE?.ToProto();

            return proto;
        }
    }

    public class Room : IDisposable
    {
        internal FfiHandle RoomHandle = null;
        // Set at the start of Teardown, before the disconnect is reported, so a handler
        // that calls Disconnect() re-entrantly is a no-op; reset by OnConnect so a Room
        // can be connected again after a disconnect.
        private bool _disposed = false;
        // True from Connect() until its callback arrives. A Disconnect() in that window
        // has no handle to close yet, so it is remembered in _disconnectRequested and
        // carried out by OnConnect as soon as the handle exists.
        private bool _connecting = false;
        private bool _disconnectRequested = false;
        // True while Connect() tears down a reconnecting session to replace it. A
        // handler connecting in that window would start a second connect next to the
        // replacing one, and the later OnConnect would leak the first room.
        private bool _replacingConnection = false;
        private readonly Dictionary<string, RemoteParticipant> _participants = new();
        private StreamHandlerRegistry _streamHandlers = new();

        // How many rooms are connected right now, across all instances. SDK components
        // whose platform state follows "a call is in progress" — PlatformAudio's call
        // audio session — subscribe to ConnectedRoomCountChanged instead of asking the
        // app to signal its call boundaries. Maintained by SetConnectionState, the one
        // place every connection-state transition goes through, on the Unity main thread.
        internal static int ConnectedRoomCount { get; private set; }
        internal static event Action<int> ConnectedRoomCountChanged;

        public delegate void MetaDelegate(string metaData);
        public delegate void ParticipantDelegate(Participant participant);
        public delegate void RemoteParticipantDelegate(RemoteParticipant participant);
        public delegate void LocalPublishDelegate(TrackPublication publication, LocalParticipant participant);
        public delegate void PublishDelegate(RemoteTrackPublication publication, RemoteParticipant participant);
        public delegate void SubscribeDelegate(IRemoteTrack track, RemoteTrackPublication publication, RemoteParticipant participant);
        public delegate void MuteDelegate(TrackPublication publication, Participant participant);
        public delegate void SpeakersChangeDelegate(List<Participant> speakers);
        public delegate void ConnectionQualityChangeDelegate(ConnectionQuality quality, Participant participant);
        public delegate void DataDelegate(byte[] data, Participant participant, DataPacketKind kind, string topic);
        public delegate void SipDtmfDelegate(Participant participant, UInt32 code, string digit);
        public delegate void ConnectionStateChangeDelegate(ConnectionState connectionState);
        public delegate void ConnectionDelegate(Room room);
        public delegate void DisconnectDelegate(Room room, DisconnectReason reason);
        public delegate void ParticipantDisconnectDelegate(Participant participant, DisconnectReason reason);
        public delegate void E2EeStateChangedDelegate(Participant participant, EncryptionState state);
        public delegate void DataTrackPublishedDelegate(RemoteDataTrack track);
        public delegate void DataTrackUnpublishedDelegate(string sid);

        public string Sid { private set; get; }
        public string Name { private set; get; }
        public string Metadata { private set; get; }
        public uint NumParticipants { private set; get; }
        public LocalParticipant LocalParticipant { private set; get; }
        public ConnectionState ConnectionState { private set; get; }
        public bool IsConnected => RoomHandle != null && ConnectionState != ConnectionState.ConnDisconnected;
        public DisconnectReason DisconnectReason { private set; get; }
        public E2EEManager E2EEManager { internal set; get; }
        public IReadOnlyDictionary<string, RemoteParticipant> RemoteParticipants => _participants;

        public event ParticipantDelegate ParticipantConnected;
        public event ParticipantDelegate ParticipantDisconnected;
        public event ParticipantDisconnectDelegate ParticipantDisconnectedWithReason;
        public event LocalPublishDelegate LocalTrackPublished;
        public event LocalPublishDelegate LocalTrackUnpublished;
        public event PublishDelegate TrackPublished;
        public event PublishDelegate TrackUnpublished;
        public event SubscribeDelegate TrackSubscribed;
        public event SubscribeDelegate TrackUnsubscribed;
        public event MuteDelegate TrackMuted;
        public event MuteDelegate TrackUnmuted;
        public event SpeakersChangeDelegate ActiveSpeakersChanged;
        public event ConnectionQualityChangeDelegate ConnectionQualityChanged;
        public event DataDelegate DataReceived;
        public event SipDtmfDelegate SipDtmfReceived;
        public event ConnectionStateChangeDelegate ConnectionStateChanged;
        public event ConnectionDelegate Connected;
        public event ConnectionDelegate Disconnected;
        public event DisconnectDelegate DisconnectedWithReason;
        public event ConnectionDelegate Reconnecting;
        public event ConnectionDelegate Reconnected;
        public event E2EeStateChangedDelegate E2EeStateChanged;
        public event MetaDelegate RoomMetadataChanged;
        public event ParticipantDelegate ParticipantMetadataChanged;
        public event ParticipantDelegate ParticipantNameChanged;
        public event ParticipantDelegate ParticipantAttributesChanged;
        public event DataTrackPublishedDelegate DataTrackPublished;
        public event DataTrackUnpublishedDelegate DataTrackUnpublished;

        /// <summary>
        /// Connects to a LiveKit room. On a room that is already connected this is a
        /// no-op: a warning is logged, url, token and options are ignored, and the
        /// returned instruction is already complete. While the room is reconnecting,
        /// the reconnection is replaced: the current session is disconnected (reported as
        /// <see cref="Disconnected"/> with <see cref="DisconnectReason.ClientInitiated"/>)
        /// and a fresh connect starts. A handler of the disconnect events may call this to
        /// reconnect right away. Throws <see cref="InvalidOperationException"/> while
        /// another connect is pending, or from a disconnect handler raised by such a
        /// replacement, which already starts the new connection.
        /// </summary>
        public ConnectInstruction Connect(string url, string token, RoomOptions options)
        {
            // A second connect on a live or connecting room would overwrite RoomHandle and
            // subscribe the handlers twice, leaking the first native room.
            if (_connecting)
                throw new InvalidOperationException(
                    "A Connect() is already pending on this room. Wait for its ConnectInstruction to complete before connecting again.");
            if (_replacingConnection)
                throw new InvalidOperationException(
                    "Connect() cannot be called from a disconnect handler while Connect() is replacing a reconnecting session; that Connect() already starts the new connection.");

            // Inside Teardown's disconnect handlers the old handle is still live, but the
            // room is already reported disconnected, so it connects as a disconnected room
            // does. The new handle only arrives with the connect callback, which is posted
            // to the main thread and so runs after Teardown has released the old one.
            bool tearingDown = _disposed && RoomHandle != null;
            if (RoomHandle != null && !tearingDown)
            {
                if (ConnectionState != ConnectionState.ConnReconnecting)
                {
                    Utils.Warning($"Connect() called on room '{Name}', which is already connected; ignoring it.");
                    return ConnectInstruction.AlreadyConnected();
                }
                Utils.Debug("Connect() while reconnecting: replacing the reconnection with a new connection");
                _replacingConnection = true;
                try
                {
                    Teardown(DisconnectReason.ClientInitiated, closeFfiRoom: true);
                }
                finally
                {
                    _replacingConnection = false;
                }
            }

            Utils.Debug("Connect....");
            using var request = FFIBridge.Instance.NewRequest<ConnectRequest>();
            var connect = request.request;
            connect.Url = url;
            connect.Token = token;
            connect.Options = options.ToProto();

            _connecting = true;
            _disconnectRequested = false;
            try
            {
                var instruction = new ConnectInstruction(request.RequestAsyncId, this, options);
                using var response = request.Send();
                Utils.Debug($"Connect response.... {response}");
                return instruction;
            }
            catch
            {
                _connecting = false;
                throw;
            }
        }

        /// <summary>
        /// Disconnects from the room. A local disconnect is reported the way a
        /// server-side one is — <see cref="ConnectionStateChanged"/>,
        /// <see cref="Disconnected"/> and <see cref="DisconnectedWithReason"/> with
        /// <see cref="DisconnectReason.ClientInitiated"/>, synchronously and with the
        /// room's handles still live — so one teardown path covers both.
        /// <see cref="Dispose"/> goes through here too. Calling this from a handler of
        /// those events, or on a room that already disconnected, is a no-op. A call
        /// while <see cref="Connect"/> is still pending is remembered: when the connect
        /// completes the room is torn down right away (reported as
        /// <see cref="Disconnected"/> with <see cref="DisconnectReason.ClientInitiated"/>),
        /// <see cref="Connected"/> is never raised, and the pending
        /// <see cref="ConnectInstruction"/> completes with <c>IsError</c> set.
        /// </summary>
        public void Disconnect()
        {
            if (_connecting)
            {
                _disconnectRequested = true;
                return;
            }
            if (_disposed || RoomHandle == null)
                return;
            Teardown(DisconnectReason.ClientInitiated, closeFfiRoom: true);
        }

        public void Dispose()
        {
            Disconnect();
            GC.SuppressFinalize(this);
        }

        // The single exit for every disconnect path — a local Disconnect(), the core's
        // Disconnected event, a panic. Reports the disconnect once, then releases the
        // room: handlers run first, with the handles still live, as they do on a
        // server-side disconnect, and the release runs in a finally so a throwing
        // handler cannot leave the Rust-side room alive. closeFfiRoom asks the Rust side
        // to close the room (local path); on the other paths the core already has.
        private void Teardown(DisconnectReason reason, bool closeFfiRoom)
        {
            if (_disposed)
                return;
            _disposed = true;

            // Unsubscribed first: nothing still queued for this room — including the
            // core's own Disconnected event for a local close — is processed from here on.
            FfiClient.Instance.RoomEventReceived -= OnEventReceived;
            FfiClient.Instance.RpcMethodInvocationReceived -= OnRpcMethodInvocationReceived;
            FfiClient.Instance.DisconnectReceived -= OnDisconnectReceived;
            FfiClient.Instance.PanicReceived -= OnPanicReceived;

            try
            {
                DisconnectReason = reason;
                SetConnectionState(ConnectionState.ConnDisconnected);
                Disconnected?.Invoke(this);
                DisconnectedWithReason?.Invoke(this, reason);
            }
            finally
            {
                try
                {
                    if (closeFfiRoom)
                        CloseFfiRoom();
                }
                finally
                {
                    ReleaseHandles();
                }
            }
        }

        // Sent after the handlers on purpose: the Rust-side close replaces the remote
        // track handles on its worker thread right away, so a handler touching tracks
        // would otherwise race it.
        private void CloseFfiRoom()
        {
            var (response, _) = FFIBridge.Instance.SendDisconnectRequest(this);
            using (response)
            {
                Utils.Debug($"Disconnect.... {RoomHandle}");
                Utils.Debug($"Disconnect response.... {response}");
            }
        }

        // Released synchronously. Without this the FfiRoom (peer connection, signaling
        // client, libwebrtc state) lingers in the FFI handle table until the SafeHandle
        // finalizer runs. Participant + track + publication FFI handles are independent
        // entries in the Rust handle table — dropping the room handle alone does not
        // cascade to them, so they would otherwise linger until C# GC finalizes each
        // SafeHandle.
        private void ReleaseHandles()
        {
            LocalParticipant?.DisposeHandles();
            foreach (var p in _participants.Values)
                p.DisposeHandles();
            _participants.Clear();

            RoomHandle?.Dispose();
            RoomHandle = null;
        }

        // Records a connection-state transition and raises ConnectionStateChanged for it.
        // A repeat of the current state is dropped: the core's own ConnectionStateChanged
        // (Connected) is queued behind the connect callback and drains one event pass
        // after OnConnect recorded the transition, so this check is what keeps every
        // connect to a single Connected report. The connected-room count is kept here
        // too: a room counts while it is anything but ConnDisconnected, so a reconnect
        // in progress still counts as a call, and the count moves before the public
        // event so SDK components have settled by the time app handlers run.
        private void SetConnectionState(ConnectionState state)
        {
            if (ConnectionState == state)
                return;
            var wasConnected = ConnectionState != ConnectionState.ConnDisconnected;
            ConnectionState = state;
            var isConnected = state != ConnectionState.ConnDisconnected;
            if (isConnected != wasConnected)
            {
                ConnectedRoomCount += isConnected ? 1 : -1;
                ConnectedRoomCountChanged?.Invoke(ConnectedRoomCount);
            }
            ConnectionStateChanged?.Invoke(state);
        }

        /// <summary>
        /// Registers a handler for incoming text streams matching the given topic.
        /// </summary>
        /// <param name="topic">Topic identifier that filters which streams will be handled.
        /// Only streams with a matching topic will trigger the handler.</param>
        /// <param name="handler">Handler that is invoked whenever a remote participant
        /// opens a new stream with the matching topic. The handler receives a
        /// <see cref="TextStreamReader" /> for consuming the stream data and the identity of
        ///  the remote participant who initiated the stream.</param>
        /// <throws>Throws a <see cref="StreamError" /> if the topic is already registered.</throws>
        public void RegisterTextStreamHandler(string topic, TextStreamHandler handler)
        {
            _streamHandlers.RegisterTextStreamHandler(topic, handler);
        }

        /// <summary>
        /// Registers a handler for incoming byte streams matching the given topic.
        /// </summary>
        /// <param name="topic">Topic identifier that filters which streams will be handled.
        /// Only streams with a matching topic will trigger the handler.</param>
        /// <param name="handler">Handler that is invoked whenever a remote participant
        /// opens a new stream with the matching topic. The handler receives a
        /// <see cref="ByteStreamReader" /> for consuming the stream data and the identity of
        ///  the remote participant who initiated the stream.</param>
        /// <throws>Throws a <see cref="StreamError" /> if the topic is already registered.</throws>
        public void RegisterByteStreamHandler(string topic, ByteStreamHandler handler)
        {
            _streamHandlers.RegisterByteStreamHandler(topic, handler);
        }

        /// <summary>
        /// Unregisters a handler for incoming text streams matching the given topic.
        /// </summary>
        /// <param name="topic">Topic identifier for which the handler should be unregistered.</param>
        public void UnregisterTextStreamHandler(string topic)
        {
            _streamHandlers.UnregisterTextStreamHandler(topic);
        }

        /// <summary>
        /// Unregisters a handler for incoming byte streams matching the given topic.
        /// </summary>
        /// <param name="topic">Topic identifier for which the handler should be unregistered.</param>
        public void UnregisterByteStreamHandler(string topic)
        {
            _streamHandlers.UnregisterByteStreamHandler(topic);
        }

        internal void UpdateFromInfo(RoomInfo info)
        {
            Sid = info.Sid;
            Name = info.Name;
            Metadata = info.Metadata;
            NumParticipants = info.NumParticipants;
        }

        internal void OnRpcMethodInvocationReceived(RpcMethodInvocationEvent e)
        {
            if (e.LocalParticipantHandle == (ulong)LocalParticipant.Handle.DangerousGetHandle())
            {
                // Async but no need to await the response
                LocalParticipant.HandleRpcMethodInvocation(
                    e.InvocationId,
                    e.Method,
                    e.RequestId,
                    e.CallerIdentity,
                    e.Payload,
                    e.ResponseTimeoutMs / 1000f);
            }
        }

        internal void OnEventReceived(RoomEvent e)
        {
            // After Teardown the handle is null but late events may still flow
            // through the FfiClient before the unsubscribe fully takes effect.
            if (RoomHandle == null)
                return;
            if (e.RoomHandle != (ulong)RoomHandle.DangerousGetHandle())
                return;

            switch (e.MessageCase)
            {
                case RoomEvent.MessageOneofCase.RoomMetadataChanged:
                    {
                        Metadata = e.RoomMetadataChanged.Metadata;
                        RoomMetadataChanged?.Invoke(e.RoomMetadataChanged.Metadata);
                    }
                    break;
                case RoomEvent.MessageOneofCase.ParticipantMetadataChanged:
                    {
                        var participant = GetParticipant(e.ParticipantMetadataChanged.ParticipantIdentity);
                        if (participant == null)
                        {
                            Utils.Debug($"Unable to find participant: {e.ParticipantMetadataChanged.ParticipantIdentity} in Meta data Change Event");
                            return;
                        }
                        participant._info.Metadata = e.ParticipantMetadataChanged.Metadata;
                        ParticipantMetadataChanged?.Invoke(participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.ParticipantNameChanged:
                    {
                        var participant = GetParticipant(e.ParticipantNameChanged.ParticipantIdentity);
                        if (participant == null)
                        {
                            Utils.Debug($"Unable to find participant: {e.ParticipantNameChanged.ParticipantIdentity} in Name Change Event");
                            return;
                        }
                        participant._info.Name = e.ParticipantNameChanged.Name;
                        ParticipantNameChanged?.Invoke(participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.ParticipantAttributesChanged:
                    {
                        var participant = GetParticipant(e.ParticipantAttributesChanged.ParticipantIdentity);
                        if (participant == null)
                        {
                            Utils.Debug($"Unable to find participant: {e.ParticipantAttributesChanged.ParticipantIdentity} in Attributes Change Event");
                            return;
                        }
                        participant._info.Attributes.Clear();
                        foreach (var entry in e.ParticipantAttributesChanged.Attributes)
                        {
                            participant._info.Attributes.Add(entry.Key, entry.Value);
                        }
                        ParticipantAttributesChanged?.Invoke(participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.ParticipantConnected:
                    {
                        var participant = CreateRemoteParticipant(e.ParticipantConnected.Info);
                        ParticipantConnected?.Invoke(participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.ParticipantDisconnected:
                    {
                        var sid = e.ParticipantDisconnected.ParticipantIdentity;
                        var participant = RemoteParticipants[sid];
                        _participants.Remove(sid);
                        ParticipantDisconnected?.Invoke(participant);
                        ParticipantDisconnectedWithReason?.Invoke(participant, e.ParticipantDisconnected.DisconnectReason);
                    }
                    break;
                case RoomEvent.MessageOneofCase.TrackPublished:
                    {
                        var participant = RemoteParticipants[e.TrackPublished.ParticipantIdentity];
                        var publication = new RemoteTrackPublication(e.TrackPublished.Publication.Info, FfiHandle.FromOwnedHandle(e.TrackPublished.Publication.Handle));
                        participant._tracks.Add(publication.Sid, publication);
                        participant.OnTrackPublished(publication);
                        TrackPublished?.Invoke(publication, participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.TrackUnpublished:
                    {
                        var participant = RemoteParticipants[e.TrackUnpublished.ParticipantIdentity];
                        var publication = participant.Tracks[e.TrackUnpublished.PublicationSid];
                        participant._tracks.Remove(publication.Sid);
                        participant.OnTrackUnpublished(publication);
                        TrackUnpublished?.Invoke(publication, participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.TrackSubscribed:
                    {
                        var track = e.TrackSubscribed.Track;
                        var info = track.Info;
                        var participant = RemoteParticipants[e.TrackSubscribed.ParticipantIdentity];
                        var publication = participant.Tracks[info.Sid];

                        if (publication == null)
                        {
                            participant._tracks.Add(publication.Sid, publication);
                        }

                        if (info.Kind == TrackKind.KindVideo)
                        {
                            var videoTrack = new RemoteVideoTrack(track, this, participant);
                            publication.UpdateTrack(videoTrack);
                            TrackSubscribed?.Invoke(videoTrack, publication, participant);
                        }
                        else if (info.Kind == TrackKind.KindAudio)
                        {
                            var audioTrack = new RemoteAudioTrack(track, this, participant);
                            publication.UpdateTrack(audioTrack);
                            TrackSubscribed?.Invoke(audioTrack, publication, participant);
                        }
                    }
                    break;
                case RoomEvent.MessageOneofCase.TrackUnsubscribed:
                    {
                        var participant = RemoteParticipants[e.TrackUnsubscribed.ParticipantIdentity];
                        var publication = participant.Tracks[e.TrackUnsubscribed.TrackSid];
                        var track = publication.Track;
                        publication.UpdateTrack(null);
                        TrackUnsubscribed?.Invoke(track, publication, participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.LocalTrackUnpublished:
                    {
                        if (LocalParticipant._tracks.ContainsKey(e.LocalTrackUnpublished.PublicationSid))
                        {
                            var publication = LocalParticipant._tracks[e.LocalTrackUnpublished.PublicationSid];
                            LocalTrackUnpublished?.Invoke(publication, LocalParticipant);
                        }
                        else
                        {
                            Utils.Debug("Unable to find local track after unpublish: " + e.LocalTrackUnpublished.PublicationSid);
                        }
                    }
                    break;
                case RoomEvent.MessageOneofCase.LocalTrackPublished:
                    {
                        if (LocalParticipant._tracks.ContainsKey(e.LocalTrackPublished.TrackSid))
                        {
                            var publication = LocalParticipant._tracks[e.LocalTrackPublished.TrackSid];
                            LocalTrackPublished?.Invoke(publication, LocalParticipant);
                        }
                        else
                        {
                            Utils.Debug("Unable to find local track after publish: " + e.LocalTrackPublished.TrackSid);
                        }
                    }
                    break;
                case RoomEvent.MessageOneofCase.TrackMuted:
                    {
                        var participant = GetParticipant(e.TrackMuted.ParticipantIdentity);
                        var publication = participant.Tracks[e.TrackMuted.TrackSid];
                        publication.UpdateMuted(true);
                        TrackMuted?.Invoke(publication, participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.TrackUnmuted:
                    {
                        var participant = GetParticipant(e.TrackUnmuted.ParticipantIdentity);
                        var publication = participant.Tracks[e.TrackUnmuted.TrackSid];
                        publication.UpdateMuted(false);
                        TrackUnmuted?.Invoke(publication, participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.ActiveSpeakersChanged:
                    {
                        var identities = e.ActiveSpeakersChanged.ParticipantIdentities;
                        var speakers = new List<Participant>(identities.Count);

                        foreach (var id in identities)
                            speakers.Add(GetParticipant(id));

                        ActiveSpeakersChanged?.Invoke(speakers);
                    }
                    break;
                case RoomEvent.MessageOneofCase.ConnectionQualityChanged:
                    {
                        var participant = GetParticipant(e.ConnectionQualityChanged.ParticipantIdentity);
                        var quality = e.ConnectionQualityChanged.Quality;
                        participant.ConnectionQuality = quality;
                        ConnectionQualityChanged?.Invoke(quality, participant);
                    }
                    break;
                case RoomEvent.MessageOneofCase.DataPacketReceived:
                    {
                        var valueType = e.DataPacketReceived.ValueCase;
                        switch (valueType)
                        {
                            case DataPacketReceived.ValueOneofCase.None:
                                //do nothing.
                                break;
                            case DataPacketReceived.ValueOneofCase.User:
                                {
                                    var dataInfo = e.DataPacketReceived.User;
                                    var data = new byte[dataInfo.Data.Data.DataLen];
                                    Marshal.Copy((IntPtr)dataInfo.Data.Data.DataPtr, data, 0, data.Length);
#pragma warning disable CS0612 // Type or member is obsolete
                                    var participant = GetParticipant(e.DataPacketReceived.ParticipantIdentity);
#pragma warning restore CS0612 // Type or member is obsolete
                                    DataReceived?.Invoke(data, participant, e.DataPacketReceived.Kind, dataInfo.Topic);
                                }
                                break;
                            case DataPacketReceived.ValueOneofCase.SipDtmf:
                                {
                                    var dtmfInfo = e.DataPacketReceived.SipDtmf;
#pragma warning disable CS0612 // Type or member is obsolete
                                    var participant = GetParticipant(e.DataPacketReceived.ParticipantIdentity);
#pragma warning restore CS0612 // Type or member is obsolete
                                    SipDtmfReceived?.Invoke(participant, dtmfInfo.Code, dtmfInfo.Digit);
                                }
                                break;
                        }
                    }
                    break;
                case RoomEvent.MessageOneofCase.ByteStreamOpened:
                    {
                        var byteReader = new ByteStreamReader(e.ByteStreamOpened.Reader);
                        if (!_streamHandlers.Dispatch(byteReader, e.ByteStreamOpened.ParticipantIdentity))
                        {
                            byteReader.Dispose();
                        }
                    }
                    break;
                case RoomEvent.MessageOneofCase.TextStreamOpened:
                    {
                        var textReader = new TextStreamReader(e.TextStreamOpened.Reader);
                        if (!_streamHandlers.Dispatch(textReader, e.TextStreamOpened.ParticipantIdentity))
                        {
                            textReader.Dispose();
                        }
                    }
                    break;
                case RoomEvent.MessageOneofCase.ConnectionStateChanged:
                    // The core reports a disconnect as ConnectionStateChanged(Disconnected)
                    // followed by Disconnected{reason}. The transition is recorded from
                    // the latter, once the reason is known, so handlers of either event
                    // see the same DisconnectReason on every path, and a handler that
                    // disconnects in between cannot replace the core's reason with
                    // ClientInitiated.
                    if (e.ConnectionStateChanged.State != ConnectionState.ConnDisconnected)
                        SetConnectionState(e.ConnectionStateChanged.State);
                    break;
                case RoomEvent.MessageOneofCase.Disconnected:
                    Teardown(e.Disconnected.Reason, closeFfiRoom: false);
                    break;
                case RoomEvent.MessageOneofCase.Reconnecting:
                    Reconnecting?.Invoke(this);
                    break;
                case RoomEvent.MessageOneofCase.Reconnected:
                    Reconnected?.Invoke(this);
                    break;
                case RoomEvent.MessageOneofCase.E2EeStateChanged:
                    {
                        var participant = GetParticipant(e.E2EeStateChanged.ParticipantIdentity);
                        E2EeStateChanged?.Invoke(participant, e.E2EeStateChanged.State);
                    }
                    break;
                case RoomEvent.MessageOneofCase.RoomUpdated:
                    {
                        UpdateFromInfo(e.RoomUpdated);
                    }
                    break;
                case RoomEvent.MessageOneofCase.Moved:
                    {
                        UpdateFromInfo(e.Moved);
                    }
                    break;
                case RoomEvent.MessageOneofCase.DataTrackPublished:
                    {
                        var track = new RemoteDataTrack(e.DataTrackPublished.Track);
                        DataTrackPublished?.Invoke(track);
                    }
                    break;
                case RoomEvent.MessageOneofCase.DataTrackUnpublished:
                    {
                        DataTrackUnpublished?.Invoke(e.DataTrackUnpublished.Sid);
                    }
                    break;
            }
        }

        // The connect failed or was cancelled: nothing to tear down, and a Disconnect()
        // requested meanwhile is satisfied.
        internal void OnConnectFailed()
        {
            _connecting = false;
            _disconnectRequested = false;
        }

        // Returns whether Connected was raised; false when the room was torn down
        // before that, so the ConnectInstruction does not report a success.
        internal bool OnConnect(ConnectCallback info, RoomOptions options)
        {
            _connecting = false;
            RoomHandle = FfiHandle.FromOwnedHandle(info.Result.Room.Handle);
            // A Room may be connected again after a disconnect: each connect starts a
            // fresh lifecycle.
            _disposed = false;

            // Needs the room handle, so it can only be built once that is set.
            E2EEManager = options.E2EE != null ? new E2EEManager(RoomHandle, options.E2EE) : null;

            UpdateFromInfo(info.Result.Room.Info);
            LocalParticipant = new LocalParticipant(info.Result.LocalParticipant, this);

            // Add already connected participant
            foreach (var p in info.Result.Participants)
                CreateRemoteParticipantWithTracks(p);

            FfiClient.Instance.RoomEventReceived += OnEventReceived;
            FfiClient.Instance.DisconnectReceived += OnDisconnectReceived;
            FfiClient.Instance.PanicReceived += OnPanicReceived;
            FfiClient.Instance.RpcMethodInvocationReceived += OnRpcMethodInvocationReceived;

            // Signal Rust that listeners are installed and it can start forwarding room events.
            // Without this the FFI side parks for 15s after ConnectCallback and then drops the room
            // with ConnectionTimeout. Must run after the FfiClient.RoomEventReceived subscription
            // above so no event can race ahead of OnEventReceived.
            using (var readyRequest = FFIBridge.Instance.NewRequest<ReadyForRoomEventRequest>())
            {
                readyRequest.request.RoomHandle = (ulong)RoomHandle.DangerousGetHandle();
                using var readyResponse = readyRequest.Send();
            }

            // Disconnect() was called while this connect was pending: close the room now
            // that it has a handle. Connected is never raised for it.
            if (_disconnectRequested)
            {
                _disconnectRequested = false;
                Teardown(DisconnectReason.ClientInitiated, closeFfiRoom: true);
                return false;
            }

            // The core recorded this transition during connect, before this room was
            // subscribed to its events (its own copy drains later and is dropped as a
            // repeat, see SetConnectionState); recording it here makes IsConnected true
            // from the moment Connected is raised.
            SetConnectionState(ConnectionState.ConnConnected);
            // A ConnectionStateChanged handler may already have disconnected the room;
            // Connected is not raised on a torn-down room.
            if (_disposed)
                return false;
            Connected?.Invoke(this);
            return true;
        }

        private void OnDisconnectReceived(DisconnectCallback e)
        {
            FfiClient.Instance.DisconnectReceived -= OnDisconnectReceived;
            Utils.Debug($"OnDisconnect.... {e}");
        }

        private void OnPanicReceived(Panic e)
        {
            // A panic means the FFI layer's background tasks may have died: this
            // room could silently stop receiving events (including Disconnected
            // itself), so the panic is surfaced through the disconnect path apps
            // already handle.
            Teardown(DisconnectReason.UnknownReason, closeFfiRoom: false);
        }

        // Test hook: asks the core to simulate a scenario such as a signal reconnect.
        internal SimulateScenarioInstruction SimulateScenario(SimulateScenarioKind scenario)
        {
            using var request = FFIBridge.Instance.NewRequest<SimulateScenarioRequest>();
            request.request.RoomHandle = (ulong)RoomHandle.DangerousGetHandle();
            request.request.Scenario = scenario;

            var instruction = new SimulateScenarioInstruction(request.RequestAsyncId);
            using var response = request.Send();
            return instruction;
        }

        internal RemoteParticipant CreateRemoteParticipantWithTracks(ConnectCallback.Types.ParticipantWithTracks item)
        {
            var participant = item.Participant;
            var publications = item.Publications;
            var newParticipant = new RemoteParticipant(participant, this);
            _participants.Add(participant.Info.Identity, newParticipant);
            foreach (var pub in publications)
            {
                var publication = new RemoteTrackPublication(pub.Info, FfiHandle.FromOwnedHandle(pub.Handle));
                newParticipant._tracks.Add(publication.Sid, publication);
                newParticipant.OnTrackPublished(publication);
            }
            return newParticipant;
        }

        internal RemoteParticipant CreateRemoteParticipant(OwnedParticipant participant)
        {
            var newParticipant = new RemoteParticipant(participant, this);
            _participants.Add(participant.Info.Identity, newParticipant);
            return newParticipant;
        }

        internal Participant GetParticipant(string identity)
        {
            if (identity == LocalParticipant.Identity)
                return LocalParticipant;

            RemoteParticipants.TryGetValue(identity, out var remoteParticipant);
            return remoteParticipant;
        }
    }

    internal sealed class SimulateScenarioInstruction : FfiInstruction<SimulateScenarioCallback>
    {
        internal SimulateScenarioInstruction(ulong asyncId)
            : base(asyncId, static e => e.SimulateScenario, static e => e.Error) { }
    }

    public sealed class ConnectInstruction : LiveKit.Internal.Threading.YieldInstruction
    {
        private ulong _asyncId;
        private Room _room;
        private RoomOptions _roomOptions;

        private ConnectInstruction()
        {
            IsDone = true;
        }

        // Returned by Connect() on a room that is already connected: nothing is sent,
        // and the caller sees a completed, successful connect.
        internal static ConnectInstruction AlreadyConnected() => new ConnectInstruction();

        internal ConnectInstruction(ulong asyncId, Room room, RoomOptions options)
        {
            _asyncId = asyncId;
            _room = room;
            _roomOptions = options;
            // Register before the request is sent so a fast native completion cannot race ahead
            // of Unity's listener setup. The callback later arrives with AsyncId equal to the
            // request's RequestAsyncId.
            FfiClient.Instance.RegisterPendingCallback(asyncId, static e => e.Connect, OnConnect, OnCanceled);
        }

        void OnConnect(ConnectCallback e)
        {
            if (_asyncId != e.AsyncId)
                return;

            bool success = string.IsNullOrEmpty(e.Error);
            try
            {
                if (success)
                {
                    success = _room.OnConnect(e, _roomOptions);
                }
                else
                {
                    _room.OnConnectFailed();
                }
            }
            finally
            {
                // Completed even when a ConnectionStateChanged or Connected handler throws
                // inside OnConnect, so the code awaiting the connect resumes instead of
                // hanging forever.
                IsError = !success;
                IsDone = true;
            }
        }

        void OnCanceled()
        {
            _room.OnConnectFailed();
            IsError = true;
            IsDone = true;
        }
    }
}
