namespace SharpDeps.Index;

internal sealed record CallHint(string Name, string Path, int Line, int Column, bool Dynamic, bool Test);

internal sealed class CallerHints(string coverage, ILookup<string, CallHint>? sites)
{
    internal string CodeCoverage => coverage;
    internal CallHint[] Matches(string name, bool tests) => sites == null || !sites.Contains(name) ? [] :
        sites[name].Where(c => tests || !c.Test).DistinctBy(c => (c.Path, c.Line, c.Column, c.Dynamic)).ToArray();

    internal static byte[]? Encode(HarnessCoverage coverage, IEnumerable<CallHint> calls)
    {
        using var stream = new MemoryStream();
        using var writer = new SnapshotEncoder(stream);
        writer.Write((byte)coverage);
        var count = 0;
        foreach (var call in calls.Distinct())
        {
            if (++count > MaximumCollectionItems) return null;
            writer.Text(call.Name);
            writer.Text(call.Path);
            writer.Write7BitEncodedInt(call.Line);
            writer.Write7BitEncodedInt(call.Column);
            writer.Write(call.Dynamic);
            writer.Write(call.Test);
        }
        return stream.ToArray();
    }

    internal static CallerHints Read(IndexReader reader, CancellationToken token)
    {
        if (reader.HasOverlay) return new("unknown", null);
        using var command = reader.Command("SELECT value FROM meta WHERE key='caller_hints'");
        if (command.ExecuteScalar() is not byte[] bytes) return new("unknown", null);
        try
        {
            using var input = new SnapshotDecoder(bytes, token);
            var coverage = (HarnessCoverage)input.ReadByte();
            if (!Enum.IsDefined(coverage)) throw new InvalidDataException();
            if (input.AtEnd) return new(coverage.ToString(), null);
            var calls = new List<CallHint>();
            while (!input.AtEnd)
            {
                token.ThrowIfCancellationRequested();
                var name = input.Required();
                var path = input.Required();
                ValidateRelativePath(path);
                var line = input.Read7BitEncodedInt();
                var column = input.Read7BitEncodedInt();
                if (line < 1 || column < 1 || calls.Count >= MaximumCollectionItems) throw new InvalidDataException();
                calls.Add(new(name, path, line, column, input.ReadBoolean(), input.ReadBoolean()));
            }
            return new(coverage.ToString(), calls.ToLookup(c => c.Name, StringComparer.Ordinal));
        }
        catch (Exception error) when (SnapshotDecoder.Malformed(error))
        {
            throw InvalidSnapshot("Invalid caller evidence.");
        }
    }
}
