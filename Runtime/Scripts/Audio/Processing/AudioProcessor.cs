using System;
using System.Collections;
using System.Runtime.InteropServices;
using System.Threading;
using LiveKit.Internal;
using LiveKit.Internal.FFI;
using LiveKit.Internal.Threading;
using UnityEngine;

namespace LiveKit
{
    /// <summary>
    /// The processing stage behind <see cref="AudioProcessingOptions"/> on an
    /// <see cref="RtcAudioSource"/>: owns one <see cref="AudioProcessingModule"/>, re-chunks the
    /// capture and the playout reference into 10 ms frames, and hands every processed capture
    /// chunk to the source for the FFI.
    /// </summary>
    /// <remarks>
    /// Threading. <see cref="TryProcessCapture"/> (from the source's audio callback) and
    /// <see cref="OnPlayoutAudio"/> (from <see cref="PlayoutReference"/>) both run on the Unity
    /// audio thread. Within one DSP tick the capture probes run before the listener tap, so the
    /// reference for tick N arrives after the capture of tick N; that is fine because the acoustic
    /// echo of tick N's playout only reaches the microphone several ticks later. <see cref="Start"/>,
    /// <see cref="Stop"/>, <see cref="ResetModule"/> and the maintenance coroutine run on the main
    /// thread and never touch the ring buffers; they raise flags the audio thread acts on. Nothing
    /// here logs from the audio thread; the two warnings it can raise are posted to the main thread.
    ///
    /// Each feed processes its block under its own lock, and <see cref="ResetModule"/> and
    /// <see cref="Dispose(bool)"/> take both to replace or release the module, so the module is
    /// never released while a feed is using it. The audio thread only ever tries a lock: if a swap
    /// holds it, the block is passed through unprocessed instead of waiting for the main thread.
    ///
    /// The Rust side asserts (and takes the process down) on a frame that is not a whole multiple
    /// of 10 ms, so the chunking here is not optional, and blocks at a rate whose 10 ms chunk is
    /// not a whole number of samples are bypassed.
    /// </remarks>
    internal sealed class AudioProcessor : IDisposable
    {
        /// <summary>Receives one processed 10 ms chunk. The frame is valid only during the call.</summary>
        internal delegate void ProcessedFrameSink(ReadOnlySpan<short> frame, int channels, int sampleRate);

        // Ring capacity in chunks. Bounds the latency added when a DSP block is not a multiple of 10 ms.
        private const int BufferedChunks = 8;
        private const float MaintenanceIntervalSeconds = 2f;

        private readonly AudioProcessingOptions _options;
        private readonly ProcessedFrameSink _sink;
        private readonly bool _echoCancellation;

        // Replaced only on the main thread, while holding both locks. The audio thread reads it
        // under the lock of the feed it is processing.
        private AudioProcessingModule _apm;

        // One per feed, so the two feeds never contend with each other. Each guards its feed's
        // buffers and use of _apm; the reference lock also guards its pinned chunk.
        private readonly object _captureLock = new object();
        private readonly object _referenceLock = new object();

        // Capture side. Audio thread only, under _captureLock.
        private PcmRingBuffer _captureRing;
        private short[] _captureStaging;
        private short[] _captureChunk;
        private int _captureRate;
        private int _captureChannels;
        private int _captureChunkSamples;

        // Reference side. Audio thread only, under _referenceLock. The chunk stays pinned so the
        // module has a stable address to process in place.
        private PcmRingBuffer _referenceRing;
        private short[] _referenceStaging;
        private short[] _referenceChunk;
        private GCHandle _referenceChunkPin;
        private int _referenceRate;
        private int _referenceChannels;
        private int _referenceChunkSamples;

        // Cross-thread flags.
        private volatile bool _running;
        private volatile bool _disposed;
        private int _captureResetRequested;
        private int _referenceResetRequested;
        private int _unsupportedRateWarned;
        private int _moduleFailureWarned;
        private int _maintenanceGeneration;

        // Main thread only.
        private int _delayHintMs = -1;

        /// <exception cref="InvalidOperationException">The FFI could not create the module.</exception>
        public AudioProcessor(AudioProcessingOptions options, ProcessedFrameSink sink)
        {
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _options = options;
            _echoCancellation = options.EchoCancellation;
            _apm = CreateModule(options);
        }

        // The high-pass filter is not exposed as an option: libwebrtc instantiates it anyway
        // whenever AEC or NS is on, and the platform ADM path always runs it, so both paths stay
        // identical.
        private static AudioProcessingModule CreateModule(AudioProcessingOptions options) =>
            new AudioProcessingModule(
                echoCancellerEnabled: options.EchoCancellation,
                gainControllerEnabled: options.AutoGainControl,
                highPassFilterEnabled: true,
                noiseSuppressionEnabled: options.NoiseSuppression);

        /// <summary>The current module's native handle id, for diagnostics.</summary>
        internal ulong ModuleHandle => _apm.Handle;

        /// <summary>Main thread.</summary>
        public void Start()
        {
            if (_disposed || _running) return;
            _running = true;
            RequestBufferClear();

            if (_echoCancellation)
            {
                PlayoutReference.Acquire(OnPlayoutAudio);
                AudioSettings.OnAudioConfigurationChanged += OnAudioConfigurationChanged;
            }

            SeedDelayHint();
            // Only echo cancellation has periodic upkeep. The loop never finishes on its own, so it
            // is not handed to a host that would drain it synchronously.
            if (_echoCancellation && MonoBehaviourContext.CanRunCoroutines)
                MonoBehaviourContext.RunCoroutine(Maintenance(++_maintenanceGeneration));
        }

        /// <summary>Main thread.</summary>
        public void Stop()
        {
            if (!_running) return;
            _running = false;

            if (_echoCancellation)
            {
                AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
                PlayoutReference.Release(OnPlayoutAudio);
            }
        }

        /// <summary>
        /// Any thread. Clears both feeds before their next audio callback. The module keeps what it
        /// has learned; <see cref="ResetModule"/> starts it over.
        /// </summary>
        private void RequestBufferClear()
        {
            Interlocked.Exchange(ref _captureResetRequested, 1);
            Interlocked.Exchange(ref _referenceResetRequested, 1);
        }

        /// <summary>
        /// Main thread. Replaces the module with a fresh one, so the echo canceller, noise suppressor
        /// and gain controller start over, and clears both feeds. If no fresh module can be created,
        /// the current one stays and only the feeds are cleared.
        /// </summary>
        /// <remarks>
        /// The fresh module is created and given its delay hint before the swap, and the old one is
        /// released after it, so the locks are held only for the exchange itself. A block that
        /// arrives while they are held is passed through unprocessed.
        /// </remarks>
        public void ResetModule()
        {
            if (_disposed) return;

            AudioProcessingModule fresh;
            try
            {
                fresh = CreateModule(_options);
            }
            catch (Exception e)
            {
                Utils.Warning($"AudioProcessor: could not create a fresh audio processing module, keeping the current one: {e.Message}");
                RequestBufferClear();
                return;
            }

            // -1 lets the maintenance coroutine retry the hint on its next tick.
            var hint = -1;
            if (_echoCancellation)
            {
                hint = AudioProcessingDelayHint.EstimateMs();
                var error = fresh.SetStreamDelayMs(hint);
                if (error != null)
                {
                    Utils.Warning($"AudioProcessor: set_stream_delay_ms({hint}) failed: {error}");
                    hint = -1;
                }
            }

            AudioProcessingModule retired;
            lock (_captureLock)
            lock (_referenceLock)
            {
                if (_disposed)
                {
                    retired = fresh;
                }
                else
                {
                    retired = _apm;
                    _apm = fresh;
                    RequestBufferClear();
                }
            }

            retired.Dispose();
            if (retired == fresh) return;

            _delayHintMs = hint;
            Utils.Debug($"AudioProcessor: audio processing module reset (handle {fresh.Handle})");
        }

        // Main thread. Unity rebuilt its audio engine for a new output device or configuration: the
        // echo path and its delay have changed, so what the canceller learned no longer applies.
        private void OnAudioConfigurationChanged(bool deviceWasChanged)
        {
            if (!_running || _disposed) return;
            ResetModule();
        }

        // Periodic main-thread upkeep for echo cancellation: re-attach the reference after scene or
        // device changes and refresh the delay hint (iOS reports zero session latency until the
        // session is active). Unscaled time, so a paused game keeps its reference.
        private IEnumerator Maintenance(int generation)
        {
            while (_running && !_disposed && generation == _maintenanceGeneration)
            {
                PlayoutReference.EnsureAttached();
                SeedDelayHint();
                yield return new WaitForSecondsRealtime(MaintenanceIntervalSeconds);
            }
        }

        private void SeedDelayHint()
        {
            if (!_echoCancellation || _disposed) return;

            var hint = AudioProcessingDelayHint.EstimateMs();
            if (hint == _delayHintMs) return;

            string error;
            try
            {
                error = _apm.SetStreamDelayMs(hint);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (error != null)
            {
                Utils.Warning($"AudioProcessor: set_stream_delay_ms({hint}) failed: {error}");
                return;
            }

            _delayHintMs = hint;
        }

        /// <summary>
        /// Unity audio thread. Runs the block through the module in 10 ms chunks and forwards each
        /// chunk to the sink. Returns false when the block must go out unprocessed instead:
        /// processing is stopped, or bypassed for this sample rate.
        /// </summary>
        public bool TryProcessCapture(float[] data, int channels, int sampleRate)
        {
            if (_disposed || !_running) return false;
            if (data == null || data.Length == 0 || channels <= 0 || sampleRate <= 0) return false;

            // Checked per block rather than latched: Unity's output rate can change with the
            // device, and a rate that becomes supported later is processed again.
            if (!AudioProcessingModule.IsSupportedApiRate(sampleRate))
            {
                WarnUnsupportedRate(sampleRate);
                return false;
            }

            // Never wait for the main thread here: while a module swap holds the lock, the block
            // goes out unprocessed.
            if (!Monitor.TryEnter(_captureLock)) return false;
            try
            {
                if (_disposed) return false;

                if (Interlocked.Exchange(ref _captureResetRequested, 0) == 1)
                    _captureRing?.Clear();

                if (_captureStaging == null || sampleRate != _captureRate || channels != _captureChannels || _captureStaging.Length < data.Length)
                    ConfigureCapture(sampleRate, channels, data.Length);

                for (var i = 0; i < data.Length; i++)
                    _captureStaging[i] = PcmConvert.FloatToS16(data[i]);
                _captureRing.Write(_captureStaging, 0, data.Length);

                while (_captureRing.TryDrain(_captureChunk, _captureChunkSamples))
                {
                    ProcessCaptureChunk(_captureChunk, sampleRate, channels);
                    _sink(_captureChunk, channels, sampleRate);
                }

                return true;
            }
            finally
            {
                Monitor.Exit(_captureLock);
            }
        }

        private void ProcessCaptureChunk(short[] chunk, int sampleRate, int channels)
        {
            try
            {
                string error;
                unsafe
                {
                    fixed (short* ptr = chunk)
                        error = _apm.ProcessStream((IntPtr)ptr, chunk.Length * sizeof(short), sampleRate, channels);
                }
                if (error != null) WarnModuleFailure(error);
            }
            catch (Exception e)
            {
                // The chunk goes out unprocessed rather than not at all.
                WarnModuleFailure(e.Message);
            }
        }

        // Unity audio thread, from PlayoutReference. Must not modify data.
        private void OnPlayoutAudio(float[] data, int channels, int sampleRate)
        {
            if (_disposed || !_running) return;
            if (data == null || data.Length == 0 || channels <= 0) return;
            if (!AudioProcessingModule.IsSupportedApiRate(sampleRate)) return;

            // Never wait for the main thread here: while a module swap holds the lock, the
            // reference block is dropped.
            if (!Monitor.TryEnter(_referenceLock)) return;
            try
            {
                if (_disposed) return;

                if (Interlocked.Exchange(ref _referenceResetRequested, 0) == 1)
                    _referenceRing?.Clear();

                if (_referenceStaging == null || sampleRate != _referenceRate || channels != _referenceChannels || _referenceStaging.Length < data.Length)
                    ConfigureReference(sampleRate, channels, data.Length);

                for (var i = 0; i < data.Length; i++)
                    _referenceStaging[i] = PcmConvert.FloatToS16(data[i]);
                _referenceRing.Write(_referenceStaging, 0, data.Length);

                var byteCount = _referenceChunkSamples * sizeof(short);
                while (_referenceRing.TryDrain(_referenceChunk, _referenceChunkSamples))
                {
                    try
                    {
                        var error = _apm.ProcessReverseStream(_referenceChunkPin.AddrOfPinnedObject(), byteCount, sampleRate, channels);
                        if (error != null) WarnModuleFailure(error);
                    }
                    catch (Exception e)
                    {
                        WarnModuleFailure(e.Message);
                    }
                }
            }
            finally
            {
                Monitor.Exit(_referenceLock);
            }
        }

        // Format changes are rare (first block, device switch); the allocations here are accepted
        // on the audio thread for the same reason AudioStream sizes its buffers lazily.
        private void ConfigureCapture(int sampleRate, int channels, int incomingSamples)
        {
            var chunkSamples = AudioProcessingModule.FrameSizeFor(sampleRate) * channels;
            _captureRate = sampleRate;
            _captureChannels = channels;
            _captureChunkSamples = chunkSamples;
            _captureChunk = new short[chunkSamples];
            _captureStaging = new short[incomingSamples];
            // Never smaller than one input block, or a large block would overflow immediately.
            _captureRing = new PcmRingBuffer(Math.Max(chunkSamples * BufferedChunks, incomingSamples + chunkSamples));
        }

        private void ConfigureReference(int sampleRate, int channels, int incomingSamples)
        {
            var chunkSamples = AudioProcessingModule.FrameSizeFor(sampleRate) * channels;
            _referenceRate = sampleRate;
            _referenceChannels = channels;
            _referenceChunkSamples = chunkSamples;

            if (_referenceChunkPin.IsAllocated) _referenceChunkPin.Free();
            _referenceChunk = new short[chunkSamples];
            _referenceChunkPin = GCHandle.Alloc(_referenceChunk, GCHandleType.Pinned);

            _referenceStaging = new short[incomingSamples];
            _referenceRing = new PcmRingBuffer(Math.Max(chunkSamples * BufferedChunks, incomingSamples + chunkSamples));
        }

        // The module rejected a chunk, which went out unprocessed. Warn once.
        private void WarnModuleFailure(string error)
        {
            if (Interlocked.Exchange(ref _moduleFailureWarned, 1) == 1) return;

            PostWarning("AudioProcessor: the audio processing module rejected a chunk, which was published " +
                        $"unprocessed: {error}");
        }

        private void WarnUnsupportedRate(int sampleRate)
        {
            if (Interlocked.Exchange(ref _unsupportedRateWarned, 1) == 1) return;

            PostWarning($"AudioProcessor: Unity's output sample rate {sampleRate} Hz has no whole-sample 10 ms chunk; " +
                        "audio processing is bypassed and the capture is published unprocessed.");
        }

        // Logging is not allowed on the audio thread; hand the message to the main thread.
        private static void PostWarning(string message)
        {
            var context = FfiClient.Instance._context;
            if (context != null)
                context.Post(static m => Utils.Warning(m), message);
            else
                Utils.Warning(message);
        }

        public void Dispose() => Dispose(true);

        /// <summary>
        /// <paramref name="disposing"/> is false on the owner's finalizer path: only the native
        /// module and the pinned chunk are released there. The <see cref="PlayoutReference"/> and
        /// <see cref="AudioSettings.OnAudioConfigurationChanged"/> registrations are main-thread
        /// state and are only touched by <see cref="Stop"/>.
        /// </summary>
        internal void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing) Stop();
            else _running = false;

            lock (_captureLock)
            lock (_referenceLock)
            {
                _disposed = true;
                if (_referenceChunkPin.IsAllocated) _referenceChunkPin.Free();
                _referenceChunk = null;
                _referenceRing = null;
            }
            _apm.Dispose();
        }
    }
}
