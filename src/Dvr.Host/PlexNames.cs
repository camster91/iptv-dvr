using System.Globalization;
using System.Text.RegularExpressions;

namespace Dvr.Host;

// File names Plex can match to the real show or film, which is also how Plex finds the artwork:
//   Show/Season 01/Show - S01E09 - 1a2b3c4d.mkv
//   Show/Season 2026/Show - 2026-11-14 - 1a2b3c4d.mkv        (no episode number, first-aired date known)
//   Show/Season 2026/Show - 2026-11-14 19 30 00 - 1a2b3c4d.mkv  (neither: the time it was on, as Plex's own DVR does)
//   Film (2004)/Film (2004) - 1a2b3c4d.mkv
// The last part is the start of the recording's own ID, so two recordings never want the same file.
internal static partial class PlexNames
{
    internal static string Path(string title, string id, string? category, long? number, string? firstAired, DateTimeOffset localStart, string ending)
    {
        var show = Clean(title);
        var tail = $" - {id[..8]}{ending}";
        if (category == "movie")
        {
            var film = Year(firstAired) is { } made && !show.EndsWith($"({made})", StringComparison.Ordinal) ? $"{show} ({made})" : show;
            return $"{film}/{film}{tail}";
        }
        if (number is { } n) return FormattableString.Invariant($"{show}/Season {n / 1000:00}/{show} - S{n / 1000:00}E{n % 1000:00}{tail}");
        var date = DateOnly.TryParseExact(firstAired, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var aired)
            ? aired.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : localStart.ToString("yyyy-MM-dd HH mm ss", CultureInfo.InvariantCulture);
        return $"{show}/Season {date[..4]}/{show} - {date}{tail}";
    }

    private static string? Year(string? firstAired) => firstAired is { Length: >= 4 } && int.TryParse(firstAired.AsSpan(0, 4), out var year) && year is > 1880 and < 2200
        ? year.ToString(CultureInfo.InvariantCulture) : null;

    internal static string Clean(string title)
    {
        var safe = string.Concat(title.Select(c => c is '?' or '"' or '*' ? "" : FileNames.Forbidden.Contains(c) ? " " : c.ToString()));
        safe = Dots().Replace(Spaces().Replace(safe, " "), ".").Trim();
        if (safe.Length > 80) safe = safe[..(char.IsHighSurrogate(safe[79]) ? 79 : 80)];
        safe = safe.TrimEnd('.', ' ').TrimStart('.', ' ');
        return safe.Length == 0 ? "Recording" : Reserved().IsMatch(safe) ? "_" + safe : safe;
    }

    // A stored name is only ever used when it still looks like one of ours: at most two folders, nothing that climbs out.
    internal static bool Valid(string name, string extension)
    {
        var parts = name.Split('/');
        return parts.Length is >= 1 and <= 3 && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) &&
            !name.Contains("..", StringComparison.Ordinal) && parts.All(p => p.Length > 0 && p == p.TrimEnd('.', ' ') &&
                p.IndexOfAny(FileNames.Forbidden) < 0);
    }

    internal static string Full(string root, string name) => System.IO.Path.GetFullPath(System.IO.Path.Combine(root, name));

    // Make the show and season folders, refusing any that lead somewhere else.
    internal static void MakeFolders(string root, string name)
    {
        var folder = root;
        foreach (var part in name.Split('/')[..^1])
        {
            folder = System.IO.Path.Combine(folder, part);
            Directory.CreateDirectory(folder);
            OwnedFileDeletion.ReadDirectory(folder);
        }
    }

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\.{2,}")] private static partial Regex Dots();
    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM\d|LPT\d)(\..*)?$", RegexOptions.IgnoreCase)] private static partial Regex Reserved();
}
