namespace LiveKit.Internal
{
public static class PackageVersion
{
    // Updated by verwalter on each release, together with package.json (see verwalter.toml).
    public const string Version = "2.2.0";

    public static string Get() => Version;
}
}
