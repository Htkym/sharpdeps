namespace SharpDeps.Analysis.Core.Identity;

internal static class SymbolNameFilter
{
    internal static IEnumerable<string> QualifiedMemberKeys(string fullName, string shortName, string? ns)
    {
        if (fullName == shortName || ns == null) yield break;
        if (ns.Length > 0 && (fullName.Length <= ns.Length || fullName[ns.Length] != '.' ||
            !fullName.StartsWith(ns, StringComparison.Ordinal))) yield break;
        var start = ns.Length == 0 ? 0 : ns.Length + 1;
        if (fullName.AsSpan(start).SequenceEqual(shortName)) yield break;
        var depth = 0;
        var lastGeneric = fullName.LastIndexOf('<');
        var simple = lastGeneric >= 0 ? new System.Text.StringBuilder(fullName.Length - start) : null;
        for (var i = start; i < fullName.Length; i++)
        {
            if (fullName[i] == '<') depth++;
            else if (fullName[i] == '>') depth--;
            else if (depth == 0)
            {
                simple?.Append(fullName[i]);
                if (fullName[i] != '.') continue;
                if (start > 0 && (simple == null || start < lastGeneric)) yield return fullName[start..];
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
