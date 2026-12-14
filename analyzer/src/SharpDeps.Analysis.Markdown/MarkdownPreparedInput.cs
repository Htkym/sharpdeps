namespace SharpDeps.Analysis.Markdown;

using Syntamark;

internal readonly record struct MarkdownOptionKey(int MaxInputUtf16, int MaxOutputItems, int MaxNestingDepth, int MaxScanUnits,
    string ProfileId, int SchemaVersion, MarkdownFrontMatterRecovery FrontMatterRecovery, MarkdownInputKind InputKind)
{
    internal MarkdownOptionKey(MarkdownParseOptions options)
        : this(options.MaxInputUtf16, options.MaxOutputItems, options.MaxNestingDepth, options.MaxScanUnits,
            options.ProfileId, options.OptionsSchemaVersion, options.FrontMatterRecovery, options.InputKind) { }
}

/// <summary>Owned immutable parse output bound to one workspace, source and option set.</summary>
public sealed class MarkdownPreparedInput
{
    private readonly Guid workspaceUuid;
    private readonly string expectedParserVersion;
    private readonly MarkdownOptionKey options;

    internal MarkdownPreparedInput(MarkdownGraphRequest request, MarkdownParseOptions options, MarkdownDocument facts,
        IEnumerable<MarkdownMetadataValue> attributes, IEnumerable<string> ignoredMetadataKeys, MarkdownSyntaxNode? syntaxRoot)
    {
        workspaceUuid = request.WorkspaceUuid;
        expectedParserVersion = request.ExpectedParserVersion;
        this.options = new(options);
        RawText = request.RawText;
        Facts = facts;
        Attributes = Array.AsReadOnly(attributes.ToArray());
        IgnoredMetadataKeys = Array.AsReadOnly(ignoredMetadataKeys.ToArray());
        SyntaxRoot = syntaxRoot;
    }

    public MarkdownDocument Facts { get; }
    public IReadOnlyList<MarkdownMetadataValue> Attributes { get; }
    public IReadOnlyList<string> IgnoredMetadataKeys { get; }
    /// <summary>Auxiliary positive syntax evidence only; a missing node or range never proves absence.</summary>
    public MarkdownSyntaxNode? SyntaxRoot { get; }
    internal string RawText { get; }
    internal Guid WorkspaceUuid => workspaceUuid;

    internal void RequireMatches(MarkdownGraphRequest request, MarkdownParseOptions requestedOptions)
    {
        if (request.ExpectedParserVersion != MarkdownRuntimePin.ParserVersion
            || request.ExpectedParserVersion != expectedParserVersion)
            throw new InvalidOperationException("The requested Markdown parser stamp differs from the prepared input.");
        MarkdownRuntimePin.RequireFacts(Facts);
        if (request.WorkspaceUuid != workspaceUuid || request.RawText != RawText
            || request.ScopeId != Facts.ScopeId || request.SourceId != Facts.SourceId || request.SourceVersion != Facts.SourceVersion
            || new MarkdownOptionKey(requestedOptions) != options)
            throw new ArgumentException("Prepared Markdown input must match its parsed source and options.", nameof(request));
    }
}
