namespace SharpDeps.Analysis.Markdown;

using SharpDeps.Analysis.Contracts.Harness;
using Syntamark;

public static class MarkdownRuntimePin
{
    public const string ParserVersion = SyntamarkInfo.ParserVersion;
    public const string ContractVersion = "4.0";
    public const string ProfileId = MarkdownProfile.Documentation;
    internal static readonly MarkdownParseOptions Options = new(profileId: ProfileId);
    internal static readonly HarnessMarkdownIdentity Identity = new(ParserVersion, ContractVersion, ProfileId, Options.Hash);

    internal static void RequireFacts(MarkdownDocument facts)
    {
        if (facts.ParserVersion != ParserVersion || facts.ContractVersion != ContractVersion || facts.ProfileId != ProfileId)
            throw new InvalidOperationException("Markdown facts use an incompatible parser, contract or profile.");
    }
}
