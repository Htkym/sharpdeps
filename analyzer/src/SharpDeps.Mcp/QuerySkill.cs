namespace SharpDeps.Mcp;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public sealed partial class McpHost
{
    private const string SkillName = "sharpdeps-query";
    private const string SkillRoot = "skill://" + SkillName;
    private const string Entry = SkillRoot + "/SKILL.md";
    private const string References = SkillRoot + "/references";

    private sealed record SkillFile(string Uri, string Text, int Size, string Digest)
    {
        internal static readonly SkillFile[] Files = typeof(McpHost).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(SkillRoot + "/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(Load).ToArray();

        private const string DescriptionPrefix = "description: ";
        internal static readonly string Description = Files.Single(file => file.Uri == Entry).Text
            .Split('\n').First(line => line.StartsWith(DescriptionPrefix, StringComparison.Ordinal))
            .Substring(DescriptionPrefix.Length).TrimEnd('\r');

        private static SkillFile Load(string uri)
        {
            using var stream = typeof(McpHost).Assembly.GetManifestResourceStream(uri)!;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return new(uri, Encoding.UTF8.GetString(bytes), bytes.Length,
                "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }
    }

    private void ServeSkill(string method, JsonElement args, JsonElement id, bool modern)
    {
        var uri = Text(args, "uri");
        var content = method == "resources/read" ? SkillFile.Files.FirstOrDefault(file => file.Uri == uri) : null;
        if (method == "skills/get" && uri != Entry ||
            method == "resources/read" && content == null ||
            method == "resources/directory/read" && uri is not (SkillRoot or References))
        {
            Error(id, -32602, "Expected a published skill URI for this method.");
            return;
        }
        if (args.TryGetProperty("cursor", out _))
        {
            Error(id, -32602, "This listing has no further pages.");
            return;
        }

        Reply(id, modern, w =>
        {
            switch (method)
            {
                case "skills/list":
                    w.WriteStartArray("skills");
                    WriteSkill(w);
                    w.WriteEndArray();
                    break;
                case "skills/get":
                    w.WritePropertyName("skill");
                    WriteSkill(w);
                    break;
                case "resources/read":
                    w.WriteStartArray("contents");
                    w.WriteStartObject();
                    w.WriteString("uri", content!.Uri);
                    w.WriteString("mimeType", "text/markdown");
                    w.WriteString("text", content.Text);
                    w.WriteEndObject();
                    w.WriteEndArray();
                    break;
                case "resources/templates/list":
                    w.WriteStartArray("resourceTemplates");
                    w.WriteEndArray();
                    break;
                case "resources/list":
                case "resources/directory/read":
                    WriteResources(w, method == "resources/list" ? null : uri);
                    break;
            }
            if (modern) WriteCache(w);
        });
    }

    private static void WriteSkill(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("uri", Entry);
        w.WriteStartObject("frontmatter");
        w.WriteString("name", SkillName);
        w.WriteString("description", SkillFile.Description);
        w.WriteEndObject();
        w.WriteStartArray("resources");
        foreach (var file in SkillFile.Files)
        {
            w.WriteStartObject();
            w.WriteString("uri", file.Uri);
            w.WriteString("digest", file.Digest);
            w.WriteNumber("size", file.Size);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteResources(Utf8JsonWriter w, string? directory)
    {
        w.WriteStartArray("resources");
        foreach (var file in SkillFile.Files)
        {
            var slash = file.Uri.LastIndexOf('/');
            if (directory != null && file.Uri[..slash] != directory) continue;
            w.WriteStartObject();
            w.WriteString("uri", file.Uri);
            w.WriteString("name", file.Uri == Entry ? SkillName : file.Uri[(slash + 1)..]);
            if (file.Uri == Entry) w.WriteString("description", SkillFile.Description);
            w.WriteString("mimeType", "text/markdown");
            w.WriteNumber("size", file.Size);
            w.WriteEndObject();
        }
        if (directory == SkillRoot)
        {
            w.WriteStartObject();
            w.WriteString("uri", References);
            w.WriteString("name", "references");
            w.WriteString("mimeType", "inode/directory");
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }
}
