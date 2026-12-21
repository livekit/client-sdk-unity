---
io.livekit.livekit-sdk: minor
---

`RtcAudioSource.ResetAudioProcessing()` is now public and starts the Unity-audio processing over: the echo canceller, noise suppressor and gain controller are replaced by a fresh module, and their buffered capture and playout audio is dropped. Call it when echo cancellation degrades and does not recover on its own. The SDK now also does this when Unity changes its audio output device or configuration, and when `MicrophoneSource` restarts the microphone (which previously only cleared the buffers). The Unity audio thread no longer waits on the processing stage's locks: a block that arrives during the switch is passed through unprocessed.
