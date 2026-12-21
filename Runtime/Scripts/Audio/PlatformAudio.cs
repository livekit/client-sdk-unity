using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using LiveKit.Proto;
using LiveKit.Internal;
using LiveKit.Internal.FFI.Requests;

#if UNITY_IOS && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

#if PLATFORM_ANDROID
using UnityEngine.Android;
#endif

using LiveKit.Internal.FFI;
namespace LiveKit
{
#if UNITY_IOS && !UNITY_EDITOR
    internal static class IOSAudioSessionHelper
    {
        /// <summary>
        /// Configures the iOS audio session for VoIP/WebRTC.
        /// Must be called before creating PlatformAudio.
        /// </summary>
        [DllImport("__Internal")]
        internal static extern void LiveKit_ConfigureAudioSessionForVoIP();

        /// <summary>
        /// Restores the audio session Unity had before LiveKit configured it
        /// (or the ambient category as a fallback) and reactivates it so Unity
        /// audio output resumes. Called when the last PlatformAudio is disposed.
        /// </summary>
        [DllImport("__Internal")]
        internal static extern void LiveKit_RestoreDefaultAudioSession();

        /// <summary>
        /// Enables or disables WebRTC's VPIO audio unit while the app keeps
        /// ownership of the audio session. Enable when a call connects, disable
        /// when it ends. Disabling on hang-up stops call audio without
        /// deactivating the session, so other app audio keeps playing.
        /// </summary>
        [DllImport("__Internal")]
        internal static extern void LiveKit_SetAudioEnabled([MarshalAs(UnmanagedType.I1)] bool enabled);

        /// <summary>
        /// Sets the audio session state (0 idle, 1 playout-only, 2 recording) so the
        /// plugin can apply the matching category/mode/options (see the state table in
        /// LiveKitAudioSession.mm). Driven by PlatformAudio, which knows whether
        /// recording is active and whether call audio is wanted.
        /// </summary>
        [DllImport("__Internal")]
        internal static extern void LiveKit_SetSessionState(int state);

        /// <summary>
        /// Sets whether the loudspeaker is preferred over the earpiece for the built-in
        /// outputs while a call is connected (see the state table in LiveKitAudioSession.mm).
        /// </summary>
        [DllImport("__Internal")]
        internal static extern void LiveKit_SetSpeakerPreferred([MarshalAs(UnmanagedType.I1)] bool preferred);
    }
#endif

    /// <summary>
    /// Information about an audio device (microphone or speaker).
    /// </summary>
    public struct AudioDevice
    {
        /// <summary>Device index (0-based). Note: indices can change when devices are added/removed.</summary>
        public uint Index;
        /// <summary>Device name as reported by the operating system.</summary>
        public string Name;
        /// <summary>
        /// Platform-specific unique device identifier (GUID).
        /// This is stable across device additions/removals and should be preferred
        /// over index for device selection.
        /// </summary>
        public string Guid;
    }

    /// <summary>
    /// Platform audio device management using WebRTC's Audio Device Module (ADM).
    ///
    /// PlatformAudio provides access to the platform's audio devices (microphones and
    /// speakers) and enables automatic audio capture and playback through WebRTC's ADM.
    ///
    /// Key features:
    /// - Echo cancellation (AEC)
    /// - Automatic gain control (AGC)
    /// - Noise suppression (NS)
    /// - Automatic speaker playout for remote audio
    ///
    /// Usage:
    /// 1. Create a PlatformAudio instance (enables ADM)
    /// 2. Optionally enumerate and select devices
    /// 3. Create audio tracks using PlatformAudioSource
    /// 4. Remote audio automatically plays through speakers
    
    public sealed class PlatformAudio : IDisposable
    {
        internal readonly FfiHandle Handle;
        private readonly PlatformAudioInfo _info;
        private readonly SynchronizationContext _syncContext;
#if UNITY_ANDROID && !UNITY_EDITOR
        // Null below Android 12 (API 31): no routing backend there.
        private readonly AndroidCallSession _androidSession;
#endif
        private bool _preferSpeakerOutput = true;
        private bool _disposed = false;
        // Whether we last asked the ADM to record: set after a successful StartRecording,
        // cleared by StopRecording and Dispose. It mirrors our requests, not the ADM's own
        // state, and can diverge from it when the platform stops the capture on its own
        // (e.g. an iOS interruption). Not exposed and not used to gate StartRecording /
        // StopRecording: the native ADM is the authority on redundant calls.
        private bool _isRecording;
#if UNITY_IOS && !UNITY_EDITOR
        // Tracks live PlatformAudio instances so the iOS audio session is restored
        // only when the last one is disposed (aligned with the native ADM ref-count).
        private static int _instanceCount;

        // Inputs of the iOS session-state machine (see the state table in
        // LiveKitAudioSession.mm). PlatformAudio is the driver because it is the one
        // that knows both: whether recording is active (_isRecording) and whether call
        // audio is wanted (a Room is connected).
        private const int IosSessionStateIdle = 0;
        private const int IosSessionStatePlayoutOnly = 1;
        private const int IosSessionStateRecording = 2;
        private bool _iosSessionAudioEnabled;

        private void UpdateIosSessionState()
        {
            var state = !_iosSessionAudioEnabled ? IosSessionStateIdle
                : _isRecording ? IosSessionStateRecording
                : IosSessionStatePlayoutOnly;
            IOSAudioSessionHelper.LiveKit_SetSessionState(state);
        }
#endif

        /// <summary>
        /// Number of available recording (microphone) devices.
        /// </summary>
        public int RecordingDeviceCount
        {
            get
            {
                ThrowIfDisposed();
                return _info.RecordingDeviceCount;
            }
        }

        /// <summary>
        /// Number of available playout (speaker) devices.
        /// </summary>
        public int PlayoutDeviceCount
        {
            get
            {
                ThrowIfDisposed();
                return _info.PlayoutDeviceCount;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(PlatformAudio));
        }

        /// <summary>
        /// Creates a new PlatformAudio instance, enabling the platform ADM.
        ///
        /// This must be called before creating any PlatformAudioSource or connecting
        /// to a room if you want automatic speaker playout for remote audio.
        ///
        /// On iOS, this automatically configures the audio session for VoIP use and
        /// takes app ownership of it. The session's mode follows the call state: a
        /// voice/video-chat mode (enabling hardware echo cancellation) while recording
        /// is active, a music-friendly default mode while a call is connected without
        /// recording, and an idle state — WebRTC's voice-processing unit off — outside
        /// a call (see <see cref="StartRecording"/> / <see cref="StopRecording"/>).
        ///
        /// The platform's call audio session follows <see cref="Room"/> connections
        /// automatically: it is held while at least one Room is connected and released
        /// when the last one disconnects, so an instance created at app start — the
        /// usual pattern, to keep a single ADM alive across calls — holds no call
        /// session until a call actually starts. On Android 12+ that session is
        /// <c>MODE_IN_COMMUNICATION</c> plus the output route pin per
        /// <see cref="PreferSpeakerOutput"/>; on iOS it is WebRTC's voice-processing
        /// unit. Construction itself changes no audio mode and pins no route.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown if the platform ADM could not be initialized (e.g., no audio devices,
        /// missing permissions).
        /// </exception>
        public PlatformAudio()
        {
#if UNITY_IOS && !UNITY_EDITOR
            // Configure iOS audio session for VoIP before initializing WebRTC ADM.
            // This sets PlayAndRecord category with VideoChat mode for hardware AEC.
            IOSAudioSessionHelper.LiveKit_ConfigureAudioSessionForVoIP();
#endif

            using var request = FFIBridge.Instance.NewRequest<NewPlatformAudioRequest>();
            using var response = request.Send();
            FfiResponse res = response;

            if (res.NewPlatformAudio.MessageCase == NewPlatformAudioResponse.MessageOneofCase.Error)
                throw new InvalidOperationException($"Failed to create PlatformAudio: {res.NewPlatformAudio.Error}");

            var platformAudio = res.NewPlatformAudio.PlatformAudio;
            Handle = FfiHandle.FromOwnedHandle(platformAudio.Handle);
            _info = platformAudio.Info;

            try
            {
                _syncContext = SynchronizationContext.Current;
#if UNITY_IOS && !UNITY_EDITOR
                IOSAudioSessionHelper.LiveKit_SetSpeakerPreferred(_preferSpeakerOutput);
#elif UNITY_ANDROID && !UNITY_EDITOR
                _androidSession = AndroidCallSession.Create(_preferSpeakerOutput);
#endif

                // The call audio session follows Room connections from here on. Applied
                // unconditionally: an instance created while a room is already connected
                // takes the session right away (on Android the explicit take is what
                // acquires the lazily-held session), and one created outside a call
                // drops to the idle state — on iOS out of the plugin's post-configure
                // "audio enabled" default.
                Room.ConnectedRoomCountChanged += OnConnectedRoomCountChanged;
                ApplySessionAudio(Room.ConnectedRoomCount > 0);
            }
            catch
            {
                // Without this, a session setup failure would leak the FFI handle
                // until the SafeHandle finalizer eventually reclaims it.
                Room.ConnectedRoomCountChanged -= OnConnectedRoomCountChanged;
#if UNITY_ANDROID && !UNITY_EDITOR
                _androidSession?.Dispose();
#endif
                Handle.Dispose();
                throw;
            }

            Utils.Debug($"PlatformAudio created: {RecordingDeviceCount} recording devices, {PlayoutDeviceCount} playout devices");

#if UNITY_IOS && !UNITY_EDITOR
            // Count this instance only after successful construction so a failed
            // ctor never leaves the counter stuck above zero.
            System.Threading.Interlocked.Increment(ref _instanceCount);
#endif
        }

        /// <summary>
        /// Gets the lists of available recording and playout devices.
        ///
        /// Platform behavior:
        /// - Desktop (Windows/macOS/Linux): returns the full list of microphones and
        ///   speakers reported by the OS. Devices can be selected with
        ///   <see cref="SetRecordingDevice(string)"/> / <see cref="SetPlayoutDevice(string)"/>.
        /// - iOS and Android: returns a single placeholder entry at index 0 for each
        ///   list, representing the system's currently selected default input/output.
        ///   The OS owns audio routing on these platforms (AVAudioSession on iOS,
        ///   AudioManager on Android), so individual devices are not enumerated and
        ///   selecting one has no effect (see <see cref="SetRecordingDevice(string)"/> /
        ///   <see cref="SetPlayoutDevice(string)"/>); use <see cref="PreferSpeakerOutput"/>
        ///   to choose between the built-in outputs.
        /// </summary>
        /// <returns>
        /// A tuple containing:
        /// - Recording: List of available microphones (on iOS/Android, a single
        ///   placeholder for the OS default input)
        /// - Playout: List of available speakers/headphones (on iOS/Android, a single
        ///   placeholder for the OS default output)
        /// </returns>
        /// <exception cref="InvalidOperationException">
        /// Thrown if device enumeration failed.
        /// </exception>
        public (List<AudioDevice> Recording, List<AudioDevice> Playout) GetDevices()
        {
            ThrowIfDisposed();
            using var request = FFIBridge.Instance.NewRequest<GetAudioDevicesRequest>();
            request.request.PlatformAudioHandle = (ulong)Handle.DangerousGetHandle();

            using var response = request.Send();
            FfiResponse res = response;

            if (res.GetAudioDevices.HasError && !string.IsNullOrEmpty(res.GetAudioDevices.Error))
                throw new InvalidOperationException($"Failed to get audio devices: {res.GetAudioDevices.Error}");

            var recording = new List<AudioDevice>();
            foreach (var device in res.GetAudioDevices.RecordingDevices)
            {
                recording.Add(new AudioDevice {
                    Index = device.Index,
                    Name = device.Name,
                    Guid = device.HasGuid ? device.Guid : null
                });
            }

            var playout = new List<AudioDevice>();
            foreach (var device in res.GetAudioDevices.PlayoutDevices)
            {
                playout.Add(new AudioDevice {
                    Index = device.Index,
                    Name = device.Name,
                    Guid = device.HasGuid ? device.Guid : null
                });
            }

            return (recording, playout);
        }

        /// <summary>
        /// Whether call audio prefers the built-in loudspeaker over the earpiece.
        /// Default: true.
        ///
        /// External outputs (Bluetooth, wired and USB headsets, hearing aids) always take
        /// priority: this only decides where call audio plays when none is connected. A
        /// speakerphone toggle is flipping this value. Changes apply immediately, including
        /// mid-call. The route is duplex on mobile: the OS pairs the microphone with it.
        ///
        /// Platform notes:
        /// - iOS: applied while a <see cref="Room"/> is connected, through the audio
        ///   session mode while recording (video chat for the loudspeaker, voice chat for
        ///   the earpiece) and the default-to-speaker option otherwise. Outside a call the
        ///   session always defaults to the loudspeaker, so other app audio never plays
        ///   from the earpiece. When several external devices are connected, the OS
        ///   picks among them. A change while recording rebuilds the voice-processing
        ///   unit, which causes a brief audio gap.
        /// - Android 12 (API 31) and newer: applied while a <see cref="Room"/> is
        ///   connected, by pinning the communication device to the first available of
        ///   Bluetooth, wired headset, USB headset, hearing aid, then the preferred
        ///   built-in output. Outside a call the platform's own routing applies.
        /// - Older Android and desktop: no effect; the value is stored and round-trips.
        /// </summary>
        public bool PreferSpeakerOutput
        {
            get
            {
                ThrowIfDisposed();
                return _preferSpeakerOutput;
            }
            set
            {
                ThrowIfDisposed();
                _preferSpeakerOutput = value;
#if UNITY_IOS && !UNITY_EDITOR
                IOSAudioSessionHelper.LiveKit_SetSpeakerPreferred(value);
#elif UNITY_ANDROID && !UNITY_EDITOR
                _androidSession?.ApplySpeakerPreference(value);
#endif
            }
        }

        /// <summary>
        /// Sets the recording device (microphone) by index.
        ///
        /// Convenience wrapper around <see cref="SetRecordingDevice(string)"/> that looks
        /// up the GUID from <see cref="GetDevices"/>. Prefer the GUID overload for code
        /// that persists a selection — indices can shift when devices are added/removed.
        /// </summary>
        /// <param name="index">Device index from GetDevices().Recording</param>
        /// <exception cref="InvalidOperationException">
        /// Thrown if the device index is out of range or the operation failed.
        /// </exception>
        public void SetRecordingDevice(uint index)
        {
            ThrowIfDisposed();
            var (recording, _) = GetDevices();
            if (index >= recording.Count)
                throw new InvalidOperationException($"Recording device index {index} out of range (max: {recording.Count - 1})");

            SetRecordingDevice(recording[(int)index].Guid ?? "");
        }

        /// <summary>
        /// Sets the recording device (microphone) by device ID (GUID).
        ///
        /// Platform notes:
        /// - Desktop (Windows/macOS/Linux): selects the ADM recording device, independently
        ///   of the playout device.
        /// - Android and iOS: no effect (a warning is logged) — the OS pairs the microphone
        ///   with the active call route (see <see cref="PreferSpeakerOutput"/>).
        ///   <see cref="GetDevices"/> only exposes a single placeholder entry
        ///   (index 0) for the OS default input there, so there is nothing else to select;
        ///   this overload never throws on these platforms.
        /// </summary>
        /// <param name="deviceId">Device ID/GUID from GetDevices().Recording[i].Guid</param>
        /// <exception cref="InvalidOperationException">
        /// Thrown if the device is not found or the operation failed.
        /// </exception>
        public void SetRecordingDevice(string deviceId)
        {
            ThrowIfDisposed();
#if UNITY_IOS && !UNITY_EDITOR
            // The native ADM would acknowledge and ignore the request; warn instead so an
            // unsupported selection is as visible as SetPlayoutDevice's no-op on iOS.
            Utils.Warning(
                "PlatformAudio.SetRecordingDevice has no effect on iOS: the OS pairs the microphone " +
                "with the active audio route.");
#elif UNITY_ANDROID && !UNITY_EDITOR
            Utils.Warning(
                "PlatformAudio.SetRecordingDevice has no effect on Android: the OS pairs the microphone " +
                "with the active call route.");
#else
            using var request = FFIBridge.Instance.NewRequest<SetRecordingDeviceRequest>();
            request.request.PlatformAudioHandle = (ulong)Handle.DangerousGetHandle();
            request.request.DeviceId = deviceId;

            using var response = request.Send();
            FfiResponse res = response;

            if (res.SetRecordingDevice.HasError && !string.IsNullOrEmpty(res.SetRecordingDevice.Error))
                throw new InvalidOperationException($"Failed to set recording device: {res.SetRecordingDevice.Error}");

            Utils.Debug($"PlatformAudio: set recording device to {deviceId}");
#endif
        }

        /// <summary>
        /// Sets the playout device (speaker/headphones) by index.
        ///
        /// Convenience wrapper around <see cref="SetPlayoutDevice(string)"/> that looks
        /// up the GUID from <see cref="GetDevices"/>; see that overload for the
        /// per-platform behavior. Prefer the GUID overload for code that persists a
        /// selection — indices can shift when devices are added/removed.
        /// </summary>
        /// <param name="index">Device index from GetDevices().Playout</param>
        /// <exception cref="InvalidOperationException">
        /// Thrown if the device index is out of range or the operation failed.
        /// </exception>
        public void SetPlayoutDevice(uint index)
        {
            ThrowIfDisposed();
            var (_, playout) = GetDevices();
            if (index >= playout.Count)
                throw new InvalidOperationException($"Playout device index {index} out of range (max: {playout.Count - 1})");

            SetPlayoutDevice(playout[(int)index].Guid ?? "");
        }

        /// <summary>
        /// Sets the playout device (speaker/headphones) by device ID (GUID).
        ///
        /// Platform notes:
        /// - Desktop (Windows/macOS/Linux): selects the ADM playout device.
        /// - Android and iOS: no effect (a warning is logged) — the OS owns output routing.
        ///   Use <see cref="PreferSpeakerOutput"/> to choose between the built-in outputs;
        ///   on iOS the system route picker (AVRoutePickerView) lets the user pick any
        ///   output. <see cref="GetDevices"/> only exposes a single placeholder entry
        ///   (index 0) for the OS default output there; this overload never throws on
        ///   these platforms.
        /// </summary>
        /// <param name="deviceId">Device ID/GUID from GetDevices().Playout[i].Guid</param>
        /// <exception cref="InvalidOperationException">
        /// Thrown if the device is not found or the operation failed.
        /// </exception>
        public void SetPlayoutDevice(string deviceId)
        {
            ThrowIfDisposed();
#if (UNITY_IOS || UNITY_ANDROID) && !UNITY_EDITOR
            Utils.Warning(
                "PlatformAudio.SetPlayoutDevice has no effect on mobile: the OS owns output routing. " +
                "Use PreferSpeakerOutput to choose between the loudspeaker and the earpiece.");
#else
            using var request = FFIBridge.Instance.NewRequest<SetPlayoutDeviceRequest>();
            request.request.PlatformAudioHandle = (ulong)Handle.DangerousGetHandle();
            request.request.DeviceId = deviceId;

            using var response = request.Send();
            FfiResponse res = response;

            if (res.SetPlayoutDevice.HasError && !string.IsNullOrEmpty(res.SetPlayoutDevice.Error))
                throw new InvalidOperationException($"Failed to set playout device: {res.SetPlayoutDevice.Error}");

            Utils.Debug($"PlatformAudio: set playout device to {deviceId}");
#endif
        }

        /// <summary>
        /// Starts recording from the microphone.
        ///
        /// Recording does not start on its own when PlatformAudio is created — call
        /// this to start capturing, and again to resume after <see cref="StopRecording"/>.
        /// On Android and iOS the coroutine first awaits the OS microphone-permission
        /// dialog when the permission has not been granted yet, and only then opens the
        /// capture — a capture opened while the prompt is pending would record silence.
        /// This turns on the system's recording privacy indicator (e.g., on macOS/iOS).
        /// On iOS this also switches the audio session to its recording state
        /// (voice/video-chat mode per <see cref="PreferSpeakerOutput"/>, enabling
        /// hardware echo cancellation).
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown if the operation failed.
        /// </exception>
        public IEnumerator StartRecording()
        {
            // Iterator method: this throws on the first MoveNext, like the other
            // exceptions below — Unity's StartCoroutine runs that synchronously.
            ThrowIfDisposed();

#if PLATFORM_ANDROID
            if (!Permission.HasUserAuthorizedPermission(Permission.Microphone))
            {
                // Fire the system permission dialog and yield until the user resolves it.
                // PermissionCallbacks delivers the result asynchronously from the Android OS;
                // we poll the captured flag from this coroutine until one of the callbacks
                // sets it. Without this gate, the WebRTC Android ADM would crash the process
                // when AudioRecord fails to open due to the missing permission.
                bool? granted = null;
                var callbacks = new PermissionCallbacks();
                callbacks.PermissionGranted += _ => granted = true;
                callbacks.PermissionDenied += _ => granted = false;
                callbacks.PermissionDeniedAndDontAskAgain += _ => granted = false;
                Permission.RequestUserPermission(Permission.Microphone, callbacks);

                while (granted == null)
                    yield return null;

                if (granted == false)
                    throw new InvalidOperationException(
                        "Microphone permission denied by user; cannot start recording.");
            }
#endif

#if UNITY_IOS && !UNITY_EDITOR
            if (!UnityEngine.Application.HasUserAuthorization(UnityEngine.UserAuthorization.Microphone))
            {
                // Ask for the record permission BEFORE the ADM opens the input unit. The
                // system prompt is asynchronous: a capture opened while it is still
                // pending records silence, and nothing reopens the input after the user
                // grants — so without this gate the first run of an app publishes a
                // silent microphone track.
                yield return UnityEngine.Application.RequestUserAuthorization(
                    UnityEngine.UserAuthorization.Microphone);
                if (!UnityEngine.Application.HasUserAuthorization(UnityEngine.UserAuthorization.Microphone))
                    throw new InvalidOperationException(
                        "Microphone permission denied by user; cannot start recording.");
            }
#endif

            using var request = FFIBridge.Instance.NewRequest<StartRecordingRequest>();
            request.request.PlatformAudioHandle = (ulong)Handle.DangerousGetHandle();

            using var response = request.Send();
            FfiResponse res = response;

            if (res.StartRecording.HasError && !string.IsNullOrEmpty(res.StartRecording.Error))
                throw new InvalidOperationException($"Failed to start recording: {res.StartRecording.Error}");

            _isRecording = true;
#if UNITY_IOS && !UNITY_EDITOR
            UpdateIosSessionState();
#endif

            Utils.Debug("PlatformAudio: started recording");

            // Re-assert the routing policy now that capture is active. Since Android 13
            // the app's MODE_IN_COMMUNICATION request — and with it the
            // communication-device pin — is only honored while the app has active
            // voice-communication capture, so the platform may have moved the route
            // while it was un-owned.
#if UNITY_ANDROID && !UNITY_EDITOR
            _androidSession?.ApplySpeakerPreference(_preferSpeakerOutput);
#endif

            // Ensures this method is always a valid iterator even when the PLATFORM_ANDROID
            // branch is compiled out (no `yield return` would otherwise be reachable on
            // non-Android builds, which is a compile error for IEnumerator-returning methods).
            yield break;
        }

        /// <summary>
        /// Stops recording from the microphone.
        ///
        /// Use this to temporarily stop recording without disposing PlatformAudio.
        /// This turns off the system's recording privacy indicator (e.g., on macOS/iOS).
        /// Call StartRecording to resume recording.
        /// On iOS this also switches the audio session back to its playout-only state
        /// (music-friendly default mode).
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown if the operation failed.
        /// </exception>
        public void StopRecording()
        {
            ThrowIfDisposed();
            using var request = FFIBridge.Instance.NewRequest<StopRecordingRequest>();
            request.request.PlatformAudioHandle = (ulong)Handle.DangerousGetHandle();

            using var response = request.Send();
            FfiResponse res = response;

            if (res.StopRecording.HasError && !string.IsNullOrEmpty(res.StopRecording.Error))
                throw new InvalidOperationException($"Failed to stop recording: {res.StopRecording.Error}");

            _isRecording = false;
#if UNITY_IOS && !UNITY_EDITOR
            UpdateIosSessionState();
#endif

            Utils.Debug("PlatformAudio: stopped recording");
        }

        /// <summary>
        /// Whether the platform's call audio session is currently held: true while at
        /// least one <see cref="Room"/> is connected. Exposed for tests.
        /// </summary>
        internal bool SessionAudioEnabled { get; private set; }

        // Room raises this on the Unity main thread whenever a room's connection state
        // crosses into or out of ConnDisconnected, before its public events. The count
        // is re-read at apply time, so a stale argument from a posted call can never win
        // over a later change.
        private void OnConnectedRoomCountChanged(int connectedRooms)
        {
            if (_disposed) return;

            if (_syncContext != null && _syncContext != SynchronizationContext.Current)
            {
                _syncContext.Post(_ => OnConnectedRoomCountChanged(Room.ConnectedRoomCount), null);
                return;
            }

            var enabled = Room.ConnectedRoomCount > 0;
            if (enabled == SessionAudioEnabled) return;
            try
            {
                ApplySessionAudio(enabled);
            }
            catch (Exception e)
            {
                // A platform hiccup here must not surface in Room's connect or
                // disconnect path.
                Utils.Warning($"PlatformAudio: failed to {(enabled ? "take" : "release")} the call audio session: {e.Message}");
            }
        }

        // Takes (true) or releases (false) the platform's call audio session.
        //
        // On iOS this gates WebRTC's VPIO audio unit while the app retains ownership of
        // the shared AVAudioSession. Releasing stops the microphone/remote audio path and
        // the hardware voice processing and drops the session to its idle state
        // (music-friendly default mode), but keeps the audio session active so other
        // Unity audio (e.g. background music) is not interrupted — which is why Unity
        // audio survives a hang-up.
        //
        // On Android 12 (API 31) and newer this gates the voice-communication audio
        // session AndroidCallSession holds: while taken the SDK requests
        // MODE_IN_COMMUNICATION and keeps the output route pinned per PreferSpeakerOutput;
        // while released it holds neither, so the OS applies its normal routing and the
        // call session covers the call rather than the lifetime of this instance. Releasing does not
        // stop the ADM or the capture: StopRecording stays the app's call at the end of
        // a call — an active capture without the session is what lets the platform take
        // routing back (see StartRecording).
        //
        // On the remaining platforms this is a no-op: the OS/ADM manages the session
        // directly.
        private void ApplySessionAudio(bool enabled)
        {
            SessionAudioEnabled = enabled;
#if UNITY_IOS && !UNITY_EDITOR
            IOSAudioSessionHelper.LiveKit_SetAudioEnabled(enabled);
            _iosSessionAudioEnabled = enabled;
            UpdateIosSessionState();
#elif UNITY_ANDROID && !UNITY_EDITOR
            _androidSession?.SetSessionAudioEnabled(enabled);
#endif
            Utils.Debug($"PlatformAudio: call audio session {(enabled ? "taken" : "released")} ({Room.ConnectedRoomCount} connected room(s))");
        }

        /// <summary>
        /// Releases the PlatformAudio resources.
        ///
        /// When disposed, the platform ADM may be disabled if this was the last
        /// PlatformAudio instance.
        ///
        /// Disposing is idempotent. After disposal every public member throws
        /// <see cref="ObjectDisposedException"/>.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Room.ConnectedRoomCountChanged -= OnConnectedRoomCountChanged;
#if UNITY_ANDROID && !UNITY_EDITOR
            _androidSession?.Dispose();
#endif
            Handle.Dispose();
            _isRecording = false;

#if UNITY_IOS && !UNITY_EDITOR
            // Once the last instance is gone, relinquish the app-owned audio session:
            // disable call audio, release our activation, leave manual mode, restore
            // the session Unity had before LiveKit touched it, and reactivate it so
            // Unity audio output resumes. Balances LiveKit_ConfigureAudioSessionForVoIP()
            // in the constructor so the session isn't left stuck in PlayAndRecord.
            if (System.Threading.Interlocked.Decrement(ref _instanceCount) == 0)
                IOSAudioSessionHelper.LiveKit_RestoreDefaultAudioSession();
#endif

            Utils.Debug("PlatformAudio disposed");
        }
    }
}
