namespace SharpDeps.Analysis.Core.Identity;

internal static class SymbolNameFilter
{
    internal static IEnumerable<string> QualifiedMemberKeys(string fullName, string shortName, string? ns)
    {
        if (fullName == shortName || string.IsNullOrEmpty(ns) || fullName.Length <= ns.Length ||
            fullName[ns.Length] != '.' || !fullName.StartsWith(ns, StringComparison.Ordinal)) yield break;
        if (fullName.AsSpan(ns.Length + 1).SequenceEqual(shortName)) yield break;
        var relative = fullName[(ns.Length + 1)..];
        var depth = 0;
        var start = 0;
        var lastGeneric = relative.LastIndexOf('<');
        var simple = lastGeneric >= 0 ? new System.Text.StringBuilder(relative.Length) : null;
        for (var i = 0; i < relative.Length; i++)
        {
            if (relative[i] == '<') depth++;
            else if (relative[i] == '>') depth--;
            else if (depth == 0)
            {
                simple?.Append(relative[i]);
                if (relative[i] != '.') continue;
                if (simple == null || start < lastGeneric) yield return relative[start..];
                start = i + 1;
            }
        }
        if (simple == null || depth != 0) yield break;
        var plain = simple.ToString();
        for (var i = 0; plain.IndexOf('.', i) is >= 0 and var next; i = next + 1)
            yield return plain[i..];
    }

    internal static bool Check(Span<byte> bits, string name, bool add = false)
    {
        uint hash = 2166136261;
        foreach (var ch in name) hash = unchecked((hash ^ ch) * 16777619);
        var step = (hash >> 16) | 1;
        for (var i = 0; i < 5; i++, hash = unchecked(hash + step))
        {
            var index = (int)(hash % (bits.Length * 8));
            var mask = (byte)(1 << (index & 7));
            if (add) bits[index >> 3] |= mask;
            else if ((bits[index >> 3] & mask) == 0) return false;
        }
        return true;
    }
}
