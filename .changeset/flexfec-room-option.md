---
io.livekit.livekit-sdk: minor
---

Add a room-level FlexFEC switch: `RoomOptions.FlexFec`, and `LocalTrackPublication.SetFecProtection` to change the protection a published video track sends without renegotiation. Update livekit-ffi from v0.18.0 to v0.20.0 and regenerate the C# protobuf bindings.

**Behavior change:** `RoomOptions.FlexFec` defaults to `true`, so existing apps now send and request adaptive FEC by default after upgrading. Published video tracks without simulcast use adaptive protection unless `TrackPublishOptions.Fec` says otherwise, and subscribed video tracks request adaptive repair packets until `RemoteTrackPublication.SetFecProtection` is called. This costs extra bandwidth. To keep the previous behavior, set `FlexFec = false` in the `RoomOptions` you pass to `Room.Connect`; FlexFEC is then not negotiated in either direction and per-track FEC settings are ignored.
