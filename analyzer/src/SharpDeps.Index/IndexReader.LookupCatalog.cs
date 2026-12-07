namespace SharpDeps.Index;

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

public sealed partial class IndexReader
{
    private static string FormatCoordinate(string path, int line) => FormattableString.Invariant($"{path}:{line}");

    private sealed record LookupArguments(string[] Terms, bool Batch, string? Document, string? Kind, string? Symbol, int Limit, int Milliseconds)
    {
        internal static LookupArguments Parse(JsonElement input)
        {
            if (input.ValueKind != JsonValueKind.Object) throw Invalid();
            string? query = null, kind = null, symbol = null;
            string[]? terms = null;
            var limit = 16;
            var milliseconds = 2000;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in input.EnumerateObject())
            {
                if (!seen.Add(field.Name)) throw Invalid();
                switch (field.Name)
                {
                    case "query": query = Text(field.Value); break;
                    case "queries":
                        if (field.Value.ValueKind != JsonValueKind.Array || field.Value.GetArrayLength() is < 1 or > 32) throw Invalid();
                        terms = field.Value.EnumerateArray().Select(Text).ToArray();
                        break;
                    case "kind": kind = Text(field.Value); break;
                    case "symbol": symbol = Text(field.Value); break;
                    case "maxResults": limit = Number(field.Value, 100); break;
                    case "maxMilliseconds": milliseconds = Number(field.Value, 30000); break;
                    default: throw Invalid();
                }
            }
            if ((query is null) == (terms is null) || kind is not (null or "Type" or "Member")) throw Invalid();
            var document = query is not null && IsDocument(query) ? query : null;
            if ((document is null && symbol is not null) || (document is not null && kind is not null) || terms?.Any(IsDocument) == true) throw Invalid();
            return new(terms ?? (document is null ? [query!] : []), terms is not null, document, kind, symbol, limit, milliseconds);

            static bool IsDocument(string term) => Path.GetExtension(term).ToLowerInvariant() is ".md" or ".markdown" or ".mdx";
            static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString() is { } text &&
                !string.IsNullOrWhiteSpace(text) && text.Length <= 1024 && !text.Any(char.IsControl) ? text : throw Invalid();
            static int Number(JsonElement value, int max) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) &&
                n >= 1 && n <= max ? n : throw Invalid();
            static IndexStoreException Invalid() => new("ARGUMENT_INVALID", "Invalid graph query arguments.");
        }

        internal JsonElement RenderNames(long generation, string coverage, Action<Utf8JsonWriter,int> writeAnswer)
        {
            var bytes = new ArrayBufferWriter<byte>();
            using var output = new Utf8JsonWriter(bytes);
            output.WriteStartObject();
            output.WriteNumber("generation", generation);
            output.WriteString("coverage", coverage);
            output.WritePropertyName("at");
            if (Batch) output.WriteStartArray();
            for (var i = 0; i < Terms.Length; i++) writeAnswer(output, i);
            if (Batch) output.WriteEndArray();
            output.WriteEndObject();
            output.Flush();
            return JsonElement.Parse(bytes.WrittenSpan);
        }
    }

    private const int MaximumCatalogBytes = 24 << 20;

    internal static T ReadGuardedCheckpointed<T>(string path, Guid workspaceUuid, Func<IndexReader, T> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IndexDatabase.InspectHeader(path);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(path).AbsoluteUri + "?immutable=1", Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private, Pooling = false
        }.ToString());
        db.Open();
        using var reader = Begin(db, path, workspaceUuid, ownsConnection: false, token);
        return read(reader);
    }

    internal ExactNameCatalog? BuildExactNameCatalog(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        token.ThrowIfCancellationRequested();
        using var progress = new ReadCancellation(connection, token);
        if (IndexDatabase.Scalar(connection, transaction, "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='graph_exact_catalog'") is null)
            return null;
        using var command = IndexDatabase.Command(connection, transaction, """
            SELECT payload,hash FROM graph_exact_catalog WHERE generation=$g AND typeof(payload)='blob' AND typeof(hash)='blob'
                AND length(payload) BETWEEN 8 AND $max AND length(hash)=32
            """, ("$g",header.Generation), ("$max",MaximumCatalogBytes));
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        var blob = (byte[])rows.GetValue(0);
        token.ThrowIfCancellationRequested();
        if (!SHA256.HashData(blob).AsSpan().SequenceEqual((byte[])rows.GetValue(1)) ||
            !ExactNameCatalog.ValidHeader(blob)) return null;
        token.ThrowIfCancellationRequested();
        return new(blob, header.Generation, header.Coverage.ToString());
    }

    internal static void SaveExactNameCatalog(SqliteConnection connection, SqliteTransaction transaction, long generation, CancellationToken token)
    {
        IndexDatabase.Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS graph_exact_catalog(generation INTEGER PRIMARY KEY REFERENCES generations(generation) ON DELETE CASCADE,payload BLOB NOT NULL,hash BLOB NOT NULL);
            """);
        foreach (var table in new[] { "graph_symbols", "graph_locations" })
        {
            foreach (var (change, generations) in new[] { ("INSERT","NEW.generation"), ("DELETE","OLD.generation"), ("UPDATE","OLD.generation,NEW.generation") })
                IndexDatabase.Execute(connection, transaction, $"""
                    CREATE TRIGGER IF NOT EXISTS {table}_catalog_{change} AFTER {change} ON {table}
                    BEGIN DELETE FROM graph_exact_catalog WHERE generation IN ({generations}); END;
                    """);
        }
        const int maximumRows = 160000;
        const long maximumCharge = 64L << 20;
        using var command = IndexDatabase.Command(connection, transaction, """
            SELECT CASE WHEN length(s.id)<=128 THEN s.id END,
                   CASE WHEN length(s.name)<=1024 THEN s.name END,
                   CASE WHEN length(s.full_name)<=1024 THEN s.full_name END,
                   s.kind='Type', CASE WHEN length(l.path)<=4096 THEN l.path END,l.start_line
            FROM graph_symbols s LEFT JOIN graph_locations l ON l.generation=s.generation AND l.logical_id=s.id
            WHERE s.generation=$g AND s.kind IN ('Type','Member') ORDER BY s.id LIMIT $cap
            """, ("$g", generation), ("$cap", maximumRows+1));
        using var rows = command.ExecuteReader();
        var names = new Dictionary<string,ExactNameCatalog.Binding>(StringComparer.Ordinal);
        string? id = null, name = null, fullName = null, path = null;
        var type = false;
        var line = 0;
        var unique = false;
        long charge = 0;
        var count = 0;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (++count > maximumRows || rows.IsDBNull(0)) return;
            var nextId = rows.GetString(0);
            var nextPath = rows.IsDBNull(4) ? null : rows.GetString(4);
            var nextLine = rows.IsDBNull(5) ? 0 : rows.GetInt32(5);
            if (id == nextId)
            {
                unique &= path == nextPath && line == nextLine;
                continue;
            }
            AddSymbol();
            if (charge > maximumCharge) return;
            id = nextId;
            name = rows.IsDBNull(1) ? null : rows.GetString(1);
            fullName = rows.IsDBNull(2) ? null : rows.GetString(2);
            type = rows.GetBoolean(3);
            path = nextPath;
            line = nextLine;
            unique = path is not null && line > 0;
        }
        AddSymbol();
        token.ThrowIfCancellationRequested();
        if (charge > maximumCharge) return;
        var payload = ExactNameCatalog.Encode(names, token);
        if (payload is not null)
            IndexDatabase.Execute(connection, transaction, "INSERT INTO graph_exact_catalog VALUES($g,$payload,$hash)",
                ("$g",generation), ("$payload",payload), ("$hash",SHA256.HashData(payload)));

        void AddSymbol()
        {
            if (id is null) return;
            var coordinate = unique ? FormatCoordinate(path!, line) : "";
            charge += 32 + coordinate.Length * 2;
            AddName(name);
            if (name != fullName) AddName(fullName);

            void AddName(string? key)
            {
                if (key is null || key.Length > 1024) return;
                if (!names.TryGetValue(key, out var binding)) charge += 144 + key.Length * 2;
                names[key] = type ? binding with { Type = binding.Type is null ? coordinate : "" }
                    : binding with { Member = binding.Member is null ? coordinate : "" };
            }
        }
    }

    internal sealed class ExactNameCatalog(byte[] blob, long generation, string coverage)
    {
        internal readonly record struct Binding(string? Type, string? Member);
        private const int Magic = 0x31434c53;
        private static readonly UTF8Encoding Utf8 = new(false,true);
        private const int EntrySize = 12;

        internal static bool ValidHeader(byte[] bytes) => bytes.Length >= 8 && ReadInt(bytes,0) == Magic &&
            ReadInt(bytes,4) is >= 0 and <= 320000 && 8 + ReadInt(bytes,4)*EntrySize <= bytes.Length;

        internal static byte[]? Encode(Dictionary<string,Binding> names, CancellationToken token)
        {
            var keys = names.Keys.ToArray();
            Array.Sort(keys,StringComparer.Ordinal);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream,Utf8,true);
            writer.Write(Magic);
            writer.Write(keys.Length);
            var dataStart = 8 + keys.Length * EntrySize;
            stream.SetLength(dataStart);
            stream.Position = dataStart;
            var coordinates = new Dictionary<string,int>(StringComparer.Ordinal);
            var paths = new Dictionary<string,int>(StringComparer.Ordinal);
            for (var i = 0; i < keys.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var key = keys[i];
                var nameOffset = WriteString(key);
                var typeOffset = WriteLocation(names[key].Type);
                var memberOffset = WriteLocation(names[key].Member);
                var end = stream.Position;
                if (end > MaximumCatalogBytes) return null;
                stream.Position = 8 + i * EntrySize;
                writer.Write(nameOffset);
                writer.Write(typeOffset);
                writer.Write(memberOffset);
                stream.Position = end;
            }
            return stream.ToArray();

            int WriteString(string value)
            {
                var position = (int)stream.Position;
                var encoded = Utf8.GetBytes(value);
                writer.Write(encoded.Length);
                writer.Write(encoded);
                return position;
            }

            int WriteLocation(string? at)
            {
                if (at is null) return 0;
                if (at.Length == 0) return -1;
                if (coordinates.TryGetValue(at,out var existing)) return existing;
                var separator = at.LastIndexOf(':');
                var path = at[..separator];
                if (!paths.TryGetValue(path,out var pathOffset)) paths[path] = pathOffset = WriteString(path);
                var position = (int)stream.Position;
                writer.Write(pathOffset);
                writer.Write(int.Parse(at.AsSpan(separator+1),System.Globalization.CultureInfo.InvariantCulture));
                coordinates.Add(at,position);
                return position;
            }
        }

        private static int ReadInt(byte[] bytes,int position) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(position));
        private string? TextAt(int offset, int maximum)
        {
            if (offset < 8 || offset > blob.Length - 4) return null;
            var length = ReadInt(blob,offset);
            if (length < 1 || length > maximum * 4 || length > blob.Length - offset - 4) return null;
            try { return Utf8.GetString(blob,offset+4,length); }
            catch (DecoderFallbackException) { return null; }
        }

        private string? Find(string term,string? kind)
        {
            var left = 0;
            var right = ReadInt(blob,4)-1;
            while (left <= right)
            {
                var middle = (left+right)/2;
                var position = 8 + middle*EntrySize;
                var name = TextAt(ReadInt(blob,position),1024);
                if (name is null) return null;
                var comparison = string.CompareOrdinal(term,name);
                if (comparison < 0) { right = middle-1; continue; }
                if (comparison > 0) { left = middle+1; continue; }
                var type = ReadInt(blob,position+4);
                var member = ReadInt(blob,position+8);
                var offset = kind switch { "Type" => type, "Member" => member, _ => type == 0 ? member : member == 0 ? type : 0 };
                if (offset < 8 || offset > blob.Length-8 || TextAt(ReadInt(blob,offset),4096) is not { } path) return null;
                try { IndexSnapshotValidator.ValidateRelativePath(path); }
                catch (IndexStoreException) { return null; }
                var line = ReadInt(blob,offset+4);
                return line > 0 ? FormatCoordinate(path,line) : null;
            }
            return null;
        }

        internal bool TryQueryExactNames(JsonElement input, out JsonElement result, CancellationToken token)
        {
            result = default;
            token.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            LookupArguments lookup;
            try { lookup = LookupArguments.Parse(input); }
            catch (IndexStoreException) { return false; }
            if (lookup.Document is not null) return false;
            var locations = new string[lookup.Terms.Length];
            for (var i = 0; i < locations.Length; i++)
            {
                var location = Find(lookup.Terms[i],lookup.Kind);
                if (location is null) return false;
                locations[i] = location;
            }
            var answer = lookup.RenderNames(generation, coverage, (writer,i) => writer.WriteStringValue(locations[i]));
            token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= lookup.Milliseconds) return false;
            result = answer;
            return true;
        }
    }
}
