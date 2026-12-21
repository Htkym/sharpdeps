namespace SharpDeps.Analysis.Markdown;

using System.Security.Cryptography;
using Syntamark;

/// <summary>MD-05 immutable runtime pin. Startup verification is host I/O, outside the pure parser.</summary>
public static class MarkdownRuntimePin
{
    public const string ComponentVersion = "3.0.0";
    public const string CanonicalSourceHash = "c6ffb49e460f994f09393424c605fbd075cd3d3ded13e6964a51144f0c2365dd";
    public const string RuntimeAssemblySha256 = "b48739f3753eb4e98827a49c21913957e57c1cac50be159df834cb6407b17c6a";
    public const string ContractVersion = "2.0";
    public const string YamlProfileId = "native-yaml/1";
    public const string ParserVersion = "1/" + CanonicalSourceHash;
    public const string ProfileId = "lithosharp-markdown/1";

    private static readonly Lazy<bool> Verified = new(Verify);

    public static void RequireLoaded(string expectedParserVersion)
    {
        if (!string.Equals(expectedParserVersion, ParserVersion, StringComparison.Ordinal))
            throw new InvalidOperationException("The requested Markdown parser stamp differs from the fixed runtime pin.");
        if (!Verified.Value)
            throw new InvalidOperationException("The loaded Markdown runtime artifact cannot be verified.");
    }

    private static bool Verify()
    {
        var path = typeof(MarkdownParser).Assembly.Location;
        using var stream = string.IsNullOrEmpty(path) ? null : File.OpenRead(path);
        return stream != null && Convert.ToHexStringLower(SHA256.HashData(stream)) == RuntimeAssemblySha256;
    }

    internal static void RequireFacts(MarkdownDocument facts)
    {
        if (facts.ParserVersion != ParserVersion || facts.ContractVersion != ContractVersion || facts.ProfileId != ProfileId)
            throw new InvalidOperationException("Markdown facts differ from the agreed parser/contract/profile.");
        if (facts.YamlProfileId != YamlProfileId)
            throw new InvalidOperationException("Markdown facts differ from the agreed native YAML profile.");
    }
}
