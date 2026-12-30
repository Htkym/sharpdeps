namespace SharpDeps.Index;

internal sealed class SnapshotEncoder(Stream output) : BinaryWriter(output, new UTF8Encoding(false, true), true)
{
    private readonly Dictionary<string, int> strings = new(StringComparer.Ordinal);

    internal void Reset()
    {
        BaseStream.SetLength(0);
        strings.Clear();
    }

    internal bool TryIntern(string value) => strings.TryAdd(value, strings.Count + 2);

    internal void Text(string? value)
    {
        if (value is null) { Write7BitEncodedInt(0); return; }
        ref var index = ref CollectionsMarshal.GetValueRefOrAddDefault(strings, value, out var exists);
        if (exists) { Write7BitEncodedInt(index); return; }
        index = strings.Count + 1;
        Write7BitEncodedInt(1);
        Write(value);
    }

    internal void Items<T>(IReadOnlyList<T>? values, Action<T> encode)
    {
        Write7BitEncodedInt(values is null ? 0 : values.Count + 1);
        if (values is not null) foreach (var item in values) encode(item);
    }

    internal bool Present(object? value)
    {
        Write(value is not null);
        return value is not null;
    }

    internal void Span(HarnessRawSpan? value)
    {
        Write7BitEncodedInt(value?.Start + 1 ?? 0);
        if (value is { } span) Write7BitEncodedInt(span.Length);
    }

    internal void Binding(HarnessExtensionBinding? value)
    {
        if (!Present(value)) return;
        Write7BitEncodedInt((int)value!.State);
        Text(value.ReceiverTypeDisplay); Text(value.ConstructedMethodDisplay); Text(value.OmissionReason);
    }

    internal void Http(HarnessHttpGetDeclaration? value)
    {
        if (!Present(value)) return;
        Write7BitEncodedInt((int)value!.State);
        Text(value.Template); Span(value.TemplateSpan); Text(value.OmissionReason);
    }
}

internal sealed class SnapshotDecoder(byte[] data, CancellationToken token = default)
    : BinaryReader(new MemoryStream(data, writable: false), new UTF8Encoding(false, true))
{
    private readonly List<string> strings = [];

    internal static bool Malformed(Exception error) => error is ArgumentException or InvalidDataException
        or IOException or OverflowException or IndexOutOfRangeException or FormatException;

    internal bool AtEnd => BaseStream.Position == data.Length;

    internal ArraySegment<byte> Slice(int size)
    {
        var segment = new ArraySegment<byte>(data, (int)BaseStream.Position, size);
        BaseStream.Position += size;
        return segment;
    }

    internal void Intern(string value) => strings.Add(value);

    internal string Required() => Text() ?? throw new InvalidDataException();

    internal string? Text()
    {
        var index = Read7BitEncodedInt();
        if (index == 0) return null;
        if (index != 1) return strings[index - 2];
        var value = ReadString();
        strings.Add(value);
        return value;
    }

    internal T[] RequiredItems<T>(Func<T> decode) => Items(decode) ?? throw new InvalidDataException();

    internal T[]? Items<T>(Func<T> decode)
    {
        var count = Read7BitEncodedInt();
        if (count == 0) return null;
        if (count < 0 || count > MaximumCollectionItems + 1 ||
            count - 1 > BaseStream.Length - BaseStream.Position) throw new InvalidDataException();
        var values = new T[count - 1];
        for (var i = 0; i < values.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            values[i] = decode();
        }
        return values;
    }

    internal HarnessRawSpan? Span() => Read7BitEncodedInt() is var start && start != 0
        ? new HarnessRawSpan(start - 1, Read7BitEncodedInt()) : null;

    internal HarnessExtensionBinding? Binding() => ReadBoolean()
        ? new((HarnessExtensionBindingState)Read7BitEncodedInt(), Text(), Text(), Text()) : null;

    internal HarnessHttpGetDeclaration? Http() => ReadBoolean()
        ? new((HarnessHttpGetDeclarationState)Read7BitEncodedInt(), Text(), Span(), Text()) : null;
}
