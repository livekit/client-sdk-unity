#if UNITY_EDITOR
using System.IO;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

/// <summary>
/// Writes the SDK version into a Resources text asset so the runtime can report it
/// to the server during the join handshake; see <c>LiveKit.Internal.PackageVersion</c>.
///
/// When this does not run, every session reports its SDK version as "unknown" and the
/// install cannot be told apart from any other in per-release telemetry.
/// </summary>
[InitializeOnLoad]
public static class PackageVersionEmbedder
{
    const string PackageName = "io.livekit.livekit-sdk";
    const string ResourcePath = "Assets/Resources";
    const string AssetName = "LiveKitSdkVersionInfo";

    [System.Serializable]
    class Manifest
    {
        public string version;
    }

    [InitializeOnLoadMethod]
    static void Embed()
    {
        var version = ResolveVersion();
        if (string.IsNullOrEmpty(version))
        {
            Debug.LogWarning(
                $"LiveKit: could not determine the version of {PackageName}. Sessions will " +
                "report their SDK version as \"unknown\", and this install will not be " +
                "distinguishable from any other in per-release telemetry.");
            return;
        }

        string path = $"{ResourcePath}/{AssetName}.txt";
        if (File.Exists(path) && File.ReadAllText(path).Trim() == version)
        {
            // Already current. Skipping the write keeps this off the asset-import
            // path on every domain reload.
            return;
        }

        Directory.CreateDirectory(ResourcePath);
        File.WriteAllText(path, version);
        AssetDatabase.ImportAsset(path);
    }

    /// <summary>
    /// Resolves the version however the SDK was installed: through Package Manager,
    /// from a git URL, or vendored straight into Assets/.
    /// </summary>
    static string ResolveVersion()
    {
        // Resolving from this assembly rather than a literal "Packages/<name>" path
        // is what makes git-URL and local-path installs work: those resolve to a
        // hashed or absolute directory, so the old lookup always returned null.
        var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(PackageVersionEmbedder).Assembly);
        if (info != null && !string.IsNullOrEmpty(info.version))
        {
            return info.version;
        }

        // Vendored into Assets/: there is no package context at all, so read the
        // manifest shipped next to the source.
        return VersionFromVendoredManifest();
    }

    static string VersionFromVendoredManifest()
    {
        foreach (var guid in AssetDatabase.FindAssets($"{nameof(PackageVersionEmbedder)} t:MonoScript"))
        {
            var scriptPath = AssetDatabase.GUIDToAssetPath(guid);
            if (!scriptPath.EndsWith($"/{nameof(PackageVersionEmbedder)}.cs", System.StringComparison.Ordinal))
            {
                continue;
            }

            // scriptPath is <sdkRoot>/Editor/PackageVersionEmbedder.cs, so the
            // manifest sits two levels up.
            var sdkRoot = Path.GetDirectoryName(Path.GetDirectoryName(scriptPath));
            if (string.IsNullOrEmpty(sdkRoot))
            {
                continue;
            }

            var manifestPath = Path.Combine(sdkRoot, "package.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            // JsonUtility ignores the manifest fields it cannot map, so a type with
            // just the one field is enough.
            var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(manifestPath));
            if (!string.IsNullOrEmpty(manifest?.version))
            {
                return manifest.version;
            }
        }

        return null;
    }
}
#endif
