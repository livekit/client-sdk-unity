---
io.livekit.livekit-sdk: minor
---

Add the `LIVEKIT_DISABLE_SDK` scripting define. A platform that defines it does not compile the SDK's assemblies, so a project can use `client-sdk-unity-web` on WebGL and this SDK on the other platforms. Without the define nothing changes.
