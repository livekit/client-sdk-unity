---
io.livekit.livekit-sdk: patch
---

`LocalParticipant.PublishTrack()` no longer throws a `NullReferenceException` when the publish fails. The `PublishTrackInstruction` now completes with `IsError` set and exposes the failure reason in a new `Error` property.
