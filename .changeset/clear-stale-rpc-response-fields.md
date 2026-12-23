---
io.livekit.livekit-sdk: patch
---

Clear stale error and payload on pooled RPC response requests so a later successful RPC response does not resend an earlier error.
