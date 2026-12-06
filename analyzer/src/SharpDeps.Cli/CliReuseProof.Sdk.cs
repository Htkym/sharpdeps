namespace SharpDeps.Cli;

using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Index;

internal static partial class CliReuseProof
{
    private static bool Wave3Sdk(string version) => version is "10.0.404" or "11.0.100";

    private static bool SupportsFramework(string sdk, string tfm)
        => tfm == "net10.0" || tfm == "net11.0" && Path.GetFileName(sdk) == "11.0.100";

    private static readonly HashSet<(string Sdk, bool Set)> ProvenPackageProfiles =
    [
        ("10.0.402", false), ("10.0.402", true), ("10.0.403", false), ("10.0.403", true),
        ("10.0.404", false), ("10.0.404", true), ("11.0.100", false), ("11.0.100", true)
    ];

    private static bool AdmitsPackageClosure(string version, IReadOnlyCollection<string> frameworks, int declarations)
        => declarations > 0 && frameworks.Count > 0 && frameworks.All(tfm => tfm == "net10.0")
            && ProvenPackageProfiles.Contains((version, declarations > 1));

    internal static bool CanReuseExactSdkGraph(IndexReuseProof proof, IReadOnlyList<HarnessVariant> variants)
        => Wave3Sdk(Path.GetFileName(proof.SdkPath)) && variants.Count is > 0 and <= 64
            && variants.All(variant => SupportsFramework(proof.SdkPath, variant.TargetFramework))
            && variants.Select(variant => variant.ProjectId).Distinct(StringComparer.Ordinal).Count() == variants.Count;

    private static bool ExactSdkPin(string path, string sdk, ProofBudget budget)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 4096)
            return false;
        budget.Bytes(input.Length);
        using var pin = JsonDocument.Parse(input);
        return pin.RootElement.EnumerateObject().Count() == 1
            && pin.RootElement.TryGetProperty("sdk", out var settings)
            && settings.EnumerateObject().Count() == 2
            && settings.TryGetProperty("version", out var version) && version.GetString() == Path.GetFileName(sdk)
            && settings.TryGetProperty("rollForward", out var rollForward) && rollForward.GetString() == "disable";
    }

    private static bool MatchesSdkPayloads(string sdk, ProofBudget budget)
    {
        var version = Path.GetFileName(sdk);
        var payloads = (version, OperatingSystem.IsLinux()) switch
        {
            ("10.0.404", true) => (Compiler: "a64522b3578106b2c426df3b4e80e03523a4b97dda4b05151be24a22ad88f308",
                MSBuild: "d372332603f90b36f775c98d086e96f6506d69dad3643a4660594bea158572c3"),
            ("11.0.100", true) => (Compiler: "daba8c0337db5d4a6be3060af94d4b3a4ab06ad8f4bd25ef2d66a6888668ae67",
                MSBuild: "6f35de8bdfe96749f8e70b683dac585f8708a03023d7f8c8a0345889eff137c2"),
            ("10.0.404", false) => (Compiler: "6261b74de4ed457e11ca6d0dba1e0b5d81b84d4b34cf95ccaba2b6d4ef7d8742",
                MSBuild: "3043cc9392f816045580bd0d80ab54576623e8316c7108510c10c6c9aaac4a88"),
            ("11.0.100", false) => (Compiler: "4caaec68ef7d6648d913dfe64131e939f1b8cb8ba66d79df7641803c3c774735",
                MSBuild: "73ac03ee1fef8874e8da8690fca807bd7f4e3be74a778383cdda117ac12d6371"),
            _ => default
        };
        return !Wave3Sdk(version) ||
            payloads is (string compiler, string msbuild)
            && PackageSdkPayloads(version) is { } package
            && Matches("Roslyn/bincore/Microsoft.CodeAnalysis.CSharp.dll", compiler)
            && Matches("MSBuild.dll", msbuild)
            && package.All(pin => Matches(pin.Path, pin.Hash));

        bool Matches(string path, string expected)
        {
            var input = Path.Combine(sdk, path);
            if (OperatingSystem.IsLinux() && (File.GetAttributes(input) & FileAttributes.ReparsePoint) != 0)
                input = ResolveSdkFileLink(sdk, input);
            return ReadFile(input, budget, PhaseMetrics.ReadCategory.Sdk).Digest == expected;
        }
    }

    private static (string Path, string Hash)[]? PackageSdkPayloads(string version) => (version, OperatingSystem.IsLinux()) switch
    {
        ("10.0.404", true) =>
        [
            ("Sdks/Microsoft.NET.Sdk/tools/net10.0/Microsoft.NET.Build.Tasks.dll", "b52f6eadded48bd3f853c184031cf97ce4e2862a6c24c3f8d09f65bd82617051"),
            ("Sdks/Microsoft.NET.Sdk/targets/Microsoft.PackageDependencyResolution.targets", "825da447fff4e47d196b41bea5c2453178d5db4ad06f526d9fd671feab4134d8")
        ],
        ("11.0.100", true) =>
        [
            ("Sdks/Microsoft.NET.Sdk/tools/net11.0/Microsoft.NET.Build.Tasks.dll", "77803d196fb71c12d595420bd5ce49dea726c4f1b8e8ef185bcba976750f6066"),
            ("Sdks/Microsoft.NET.Sdk/targets/Microsoft.PackageDependencyResolution.targets", "825da447fff4e47d196b41bea5c2453178d5db4ad06f526d9fd671feab4134d8")
        ],
        ("10.0.402", _) =>
        [
            ("Sdks/Microsoft.NET.Sdk/tools/net10.0/Microsoft.NET.Build.Tasks.dll", "a673d48e1aa2ede63547cf63cc94d59b90b361512e13210943dc70171e1c1ed1"),
            ("Sdks/Microsoft.NET.Sdk/targets/Microsoft.PackageDependencyResolution.targets", "cb0a2cf6ea590fbd3dfbf333d32fc7ee1db3344908ab04dc31288c5591c5136c")
        ],
        ("10.0.403", _) =>
        [
            ("Sdks/Microsoft.NET.Sdk/tools/net10.0/Microsoft.NET.Build.Tasks.dll", "cbb0248c51684837e1d76ba3b9984420fc35817290d0289ff2d9fd48711142f5"),
            ("Sdks/Microsoft.NET.Sdk/targets/Microsoft.PackageDependencyResolution.targets", "cb0a2cf6ea590fbd3dfbf333d32fc7ee1db3344908ab04dc31288c5591c5136c")
        ],
        ("10.0.404", false) =>
        [
            ("Sdks/Microsoft.NET.Sdk/tools/net10.0/Microsoft.NET.Build.Tasks.dll", "a4e967c63b352f490df859735533b721d2baa4d99dc1838b0c8324619eded17c"),
            ("Sdks/Microsoft.NET.Sdk/targets/Microsoft.PackageDependencyResolution.targets", "cb0a2cf6ea590fbd3dfbf333d32fc7ee1db3344908ab04dc31288c5591c5136c")
        ],
        ("11.0.100", false) =>
        [
            ("Sdks/Microsoft.NET.Sdk/tools/net11.0/Microsoft.NET.Build.Tasks.dll", "603db2c897c7dd4ae1e68691497f88665992e703a8d61472f3a5871b869da290"),
            ("Sdks/Microsoft.NET.Sdk/targets/Microsoft.PackageDependencyResolution.targets", "cb0a2cf6ea590fbd3dfbf333d32fc7ee1db3344908ab04dc31288c5591c5136c")
        ],
        _ => null
    };

    private static (string Path, string Hash)[]? GitSdkPayloads(string version) => version switch
    {
        "10.0.402" =>
        [
            ("tools/net/Microsoft.Build.Tasks.Git.dll", "a68655c3c976a8837897f9bae8308069691e3477922d60cc92636a1483fb8ecb"),
            ("build/Microsoft.Build.Tasks.Git.targets", "a3499b2ed15095be71667a690d86e4a18abb7889f224f52c7bc5459c8479ad34"),
            ("build/Microsoft.Build.Tasks.Git.props", "19a1134fa4c2825c016df1b8c42e375f0c744e9b1a2262222c2ac101e74f0544")
        ],
        "10.0.403" =>
        [
            ("tools/net/Microsoft.Build.Tasks.Git.dll", "34e7a0fe3858c8a723122e8d128af9b1f33247b6c42aa3dabc55bbff86ecf8f9"),
            ("build/Microsoft.Build.Tasks.Git.targets", "a3499b2ed15095be71667a690d86e4a18abb7889f224f52c7bc5459c8479ad34"),
            ("build/Microsoft.Build.Tasks.Git.props", "19a1134fa4c2825c016df1b8c42e375f0c744e9b1a2262222c2ac101e74f0544")
        ],
        _ => null
    };
}
