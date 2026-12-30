namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task PolicyExamplesImportOnlyPublicGlobalUsingsForTheSelectedFramework()
    {
        File.WriteAllText(LibrarySourcePath, """
            #if NET11_0
            global using System.Collections.Generic;
            global using static Library;
            global using static System.String;
            global using Names = Models;
            global using PublicAlias = Models.Exports.Item;
            global using Pair = (int Number, Models.Exports.Item Item);
            global using Items = System.Collections.Generic.List<Models.Exports.Item>;
            global using FileAlias = FileOnly;
            global using InternalAlias = Models.Hidden;
            global using HiddenItems = System.Collections.Generic.List<Models.Hidden>;
            global using static Models.Hidden;
            #endif
            file class FileOnly { }
            public static class Library
            {
                public const int Number = 0;
                public static int Read() => 42;
            }
            namespace Models
            {
                public static class Exports { public sealed class Item { } }
                internal class Hidden { public static int Read() => -1; }
            }
            """);
        File.WriteAllText(GuidePath, """
            # Public imports

            ~~~csharp
            Names.Exports.Item item = new PublicAlias();
            Pair pair = (Read() + Empty.Length, item);
            List<PublicAlias> items = new Items { pair.Item };
            ~~~

            ## Inaccessible alias

            ~~~cs
            _ = new InternalAlias();
            ~~~
            """);
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        var report = await RunPolicy(new { examples = new { project = "Library/Library.csproj", tfm = "net11.0" } }, 1);
        Assert.Equal(2, report.GetProperty("examplesChecked").GetInt32());
        var finding = Assert.Single(report.GetProperty("findings").EnumerateArray());
        Assert.Equal("CS0246", finding.GetProperty("code").GetString());
        Assert.Equal("Inaccessible alias", finding.GetProperty("heading").GetString());
    }
}
