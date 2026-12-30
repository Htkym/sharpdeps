namespace SharpDeps.Index;

using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>), GenerationMode = JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(IEnumerable<string>), GenerationMode = JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(IndexReference[]))]
[JsonSerializable(typeof(IReadOnlySet<string>), GenerationMode = JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(List<int>), GenerationMode = JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(ReferenceChanges))]
[JsonSerializable(typeof(SourceEdits))]
[JsonSerializable(typeof(SourcePartition))]
[JsonSerializable(typeof(ArchitectureCycle[]))]
[JsonSerializable(typeof(string[]))]
internal partial class IndexJson : JsonSerializerContext
{
    private static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T))!;

    internal static byte[] Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Info<T>());
    internal static string Text<T>(T value) => JsonSerializer.Serialize(value, Info<T>());
    internal static T? Read<T>(byte[] bytes) => JsonSerializer.Deserialize(bytes, Info<T>());
    internal static T? Expand<T>(byte[] bytes) => Read<T>(IndexDatabase.Expand(bytes));
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(IndexWriterOwner))]
internal partial class LeaseJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(GraphQuery.Reply))]
internal partial class QueryJson : JsonSerializerContext;
