using UnityEngine;

namespace LiveKit.Internal
{
public static class PackageVersion
{
    static bool _warned;

    /// <summary>
    /// The SDK version reported to the server during the join handshake.
    ///
    /// The value is embedded at edit time by PackageVersionEmbedder. "unknown" means
    /// that did not run, and the install cannot be told apart from any other in
    /// per-release telemetry.
    /// </summary>
    public static string Get()
    {
        var asset = Resources.Load<TextAsset>("LiveKitSdkVersionInfo");
        var version = asset != null ? asset.text.Trim() : null;
#if UNITY_EDITOR
        // PackageVersionEmbedder writes the file during the same domain reload that
        // initializes FFI, but its import is deferred until the reload ends, so
        // Resources.Load cannot see it yet. The file itself is already on disk.
        const string editorPath = "Assets/Resources/LiveKitSdkVersionInfo.txt";
        if (string.IsNullOrEmpty(version) && System.IO.File.Exists(editorPath))
        {
            version = System.IO.File.ReadAllText(editorPath).Trim();
        }
#endif
        if (!string.IsNullOrEmpty(version))
        {
            return version;
        }

        // Covers both a missing asset and one that was written empty; each reaches
        // the server as an unidentifiable version.
        WarnOnce();
        return "unknown";
    }

    static void WarnOnce()
    {
        if (_warned)
        {
            return;
        }
        _warned = true;

        Debug.LogWarning(
            "LiveKit: SDK version resource is missing or empty, so sessions will report " +
            "their version as \"unknown\". This is embedded at edit time by " +
            "PackageVersionEmbedder; check the Editor log for the warning it emits when " +
            "it cannot resolve the package.");
    }
}
}
