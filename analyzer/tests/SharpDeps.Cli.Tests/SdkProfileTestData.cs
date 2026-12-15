namespace SharpDeps.Cli.Tests;

using System.Text;

internal static class SdkProfileTestData
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Write(string root, string relative, string text)
    {
        var path = CliPaths.InRoot(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, Utf8);
    }

    internal static void Git(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, ".git", "objects"));
        Directory.CreateDirectory(Path.Combine(root, ".git", "refs", "heads"));
        Write(root, ".git/config", "[core]\nrepositoryformatversion = 0\nbare = false\n");
        Write(root, ".git/HEAD", "ref: refs/heads/main\n");
        Write(root, ".git/refs/heads/main", new string('1', 40) + "\n");
    }

}
