namespace SharpDeps.Analysis.Core.Identity;

internal static class SymbolNameFilter
{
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
