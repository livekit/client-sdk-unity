---
io.livekit.livekit-sdk: patch
---

Use ConcurrentQueue for ThreadSafeObjectPool so pooled FFI requests used from callback threads do not degrade over time on IL2CPP.
