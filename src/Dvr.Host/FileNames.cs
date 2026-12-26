namespace Dvr.Host;

// Recordings are often read over a network share or moved to another computer, so a name has to work on all of them.
// This is the set Windows refuses, whatever the DVR runs on.
internal static class FileNames
{
    internal static readonly char[] Forbidden =
        [.. Enumerable.Range(0, 32).Select(i => (char)i), '"', '<', '>', '|', ':', '*', '?', '\\', '/'];
}
