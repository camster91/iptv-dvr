using System.Text.RegularExpressions;
using static R43Fixture;

// This code is public. What belongs to one person's computer doesn't go in it.
internal static partial class NothingPersonalTests
{
    [GeneratedRegex(@"(?i)\b[a-z]:[/\\]+users[/\\]+(?!public\b|runneradmin\b)\w|\b[d-z]:[/\\]+(dvr|apps)\b")]
    private static partial Regex OwnFolder();
    [GeneratedRegex(@"\b\d{8,10}:[A-Za-z0-9_-]{35}\b|\b(ghp|gho|github_pat)_[A-Za-z0-9_]{20,}|https?://(?![\w.-]+\.(example|test|invalid)\b)[\w.-]+(:\d+)?/get\.php\?username=\w")]
    private static partial Regex Token();

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("nothing-personal-is-in-the-code", () =>
        {
            Require(OwnFolder().IsMatch("D:/Apps/x") && OwnFolder().IsMatch(@"C:\Users\someone\x") && !OwnFolder().IsMatch(@"C:\Users\Public\Videos"), "it wouldn't notice a folder");
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "Directory.Build.props"))) root = root.Parent;
            if (root is null) return; // Started without the source next to it.
            var found = new List<string>();
            foreach (var part in new[] { "src", "tests", "ui/src", "packaging", ".github" }.Select(x => new DirectoryInfo(Path.Combine(root.FullName, x))).Where(x => x.Exists))
                foreach (var file in Files(part).Where(x => x.Extension is ".cs" or ".py" or ".mjs" or ".ts" or ".tsx" or ".sh" or ".ps1" or ".yml" or ".iss" or ".json" && x.Name != "NothingPersonalTests.cs"))
                {
                    var text = File.ReadAllText(file.FullName);
                    if (OwnFolder().IsMatch(text) || Token().IsMatch(text)) found.Add(file.Name);
                }
            Require(found.Count == 0, "someone's own folder or a token is in " + string.Join(", ", found));
        });
    }

    private static IEnumerable<FileInfo> Files(DirectoryInfo folder) =>
        folder.EnumerateFiles().Concat(folder.EnumerateDirectories().Where(x => x.Name is not ("bin" or "obj" or "node_modules" or "wwwroot" or "__pycache__")).SelectMany(Files));
}
