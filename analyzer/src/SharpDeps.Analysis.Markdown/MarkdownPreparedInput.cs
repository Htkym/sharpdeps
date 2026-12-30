namespace SharpDeps.Analysis.Markdown;

public sealed class MarkdownPreparedInput
{
    internal MarkdownPreparedInput(MarkdownGraphRequest request, MarkdownParseOptions options, MarkdownDocument facts,
        List<MarkdownMetadataValue> attributes, List<string> ignoredMetadataKeys)
    {
        MarkdownRuntimePin.RequireFacts(facts);
        if (options.Hash != facts.OptionsHash || request.ExpectedParserVersion != facts.ParserVersion)
            throw new InvalidOperationException("The Markdown parser or options differ from the requested configuration.");
        RequestedOptionsHash = (request.Options ?? MarkdownRuntimePin.Options).Hash;
        WorkspaceUuid = request.WorkspaceUuid;
        Facts = facts;
        Attributes = attributes.AsReadOnly();
        IgnoredMetadataKeys = ignoredMetadataKeys.AsReadOnly();
    }

    public MarkdownDocument Facts { get; }
    public IReadOnlyList<MarkdownMetadataValue> Attributes { get; }
    public IReadOnlyList<string> IgnoredMetadataKeys { get; }
    internal string RequestedOptionsHash { get; }
    internal string RawText => Facts.RawText;
    internal Guid WorkspaceUuid { get; }

    internal bool Matches(MarkdownGraphRequest request, MarkdownParseOptions options)
        => request.WorkspaceUuid == WorkspaceUuid && request.RawText == RawText
            && request.ScopeId == Facts.ScopeId && request.SourceId == Facts.SourceId
            && request.SourceVersion == Facts.SourceVersion && options.Hash == RequestedOptionsHash;
}
