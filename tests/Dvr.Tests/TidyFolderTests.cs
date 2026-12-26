using Dvr.Host;
using Microsoft.Extensions.Configuration;
using static R43Fixture;

internal static class TidyFolderTests
{
    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("crash-notes-stay-small", () => WithStore((store, _) =>
        {
            var log = Path.Combine(store.StateRoot, "logs", "crash.log");
            for (var i = 0; i < 40; i++) TidyFolder.Note(log, $"{i} " + new string('x', 100_000));
            Require(new FileInfo(log).Length <= TidyFolder.LargestNote + 101_000 && new FileInfo(log + ".1").Length <= TidyFolder.LargestNote + 101_000, "the notes keep growing");
            Require(Directory.GetFiles(Path.GetDirectoryName(log)!, "crash.log*").Length == 2, "more than one older file");
            Require(File.ReadAllText(log).Contains("39 xxx"), "the newest note is gone");
        }));
        if (OperatingSystem.IsWindows())
        yield return ("a-work-folder-still-in-use-doesnt-spoil-the-work", () => WithStore((store, _) =>
        {
            var folder = Directory.CreateDirectory(Path.Combine(store.StateRoot, "join-x")).FullName; var file = Path.Combine(folder, "a.ts");
            var held = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
            TidyFolder.Remove(folder, tries: 2);
            Require(File.Exists(file), "it wasn't really in use");
            var letGo = Task.Run(() => { Thread.Sleep(300); held.Dispose(); });
            TidyFolder.Remove(folder);
            letGo.Wait();
            Require(!Directory.Exists(folder), "it gave up at once");
        }));
        yield return ("work-folders-a-crash-left-behind-are-cleared-at-the-start", () => WithStore((store, _) =>
        {
            string state = store.StateRoot, media = store.MediaRoot;
            string Make(string root, string name) { var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName; File.WriteAllText(Path.Combine(folder, "half.mkv"), "half"); return folder; }
            var key = Guid.NewGuid().ToString("N");
            var left = new[] { Make(state, "commercial-" + key), Make(state, "join-" + key) };
            var others = new[] { Make(state, "commercial-notes"), Make(state, "join-" + key + "-mine"), Make(state, "holiday"), Make(media, "join-" + key), Make(Path.Combine(state, "holiday"), "join-" + key) };
            File.WriteAllText(Path.Combine(state, "join-" + Guid.NewGuid().ToString("N")), "a file");
            store.Dispose();
            using var again = new DvrStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { { "Dvr:StateRoot", state }, { "Dvr:MediaRoot", media } }).Build());
            Require(!left.Any(Directory.Exists), "half-made work was left lying around");
            Require(others.All(folder => File.Exists(Path.Combine(folder, "half.mkv"))) && Directory.GetFiles(state, "join-*").Length == 1, "something else was deleted");
        }));
    }
}
