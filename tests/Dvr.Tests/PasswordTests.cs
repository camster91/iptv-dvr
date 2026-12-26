using System.Net;
using System.Text.Json;
using Dvr.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using static R43Fixture;

internal static class PasswordTests
{
    private const string Old = "the old password", New = "another password";
    private static readonly PasswordHasher<string> Hasher = new();

    private static string Refused(Action action) { try { action(); return ""; } catch (FindException ex) { return ex.Code; } }
    private static bool Works(DvrStore store, string password) => Hasher.VerifyHashedPassword("owner", store.Db.Scalar<string>("SELECT password_hash FROM users WHERE id='u'")!, password) != PasswordVerificationResult.Failed;

    private static void WithOwner(Action<DvrStore, Passwords, long> check) => WithStore((store, now) =>
    {
        store.Db.Execute("INSERT INTO users(id,username,password_hash,auth_version,created_ms) VALUES('u','owner',?,1,1)", Hasher.HashPassword("owner", Old));
        store.Db.Execute("INSERT INTO series_subscriptions(id,owner_id,owner_version,guide_id,channel_id,title,title_fold,mode,version) VALUES('w','u',1,'g','c','Judge','judge','auto',1)");
        foreach (var session in new[] { "here", "elsewhere" }) store.Db.Execute("INSERT INTO sessions(id,token_hash,user_id,csrf_hash,idle_expires_ms,absolute_expires_ms) VALUES(?,?,'u','c',?,?)", session, session, now + 3_600_000, now + 3_600_000);
        check(store, new Passwords(store, Hasher, new AuthThrottle(store)), now);
    });

    private static string Open(DvrStore store) => string.Join(",", store.Db.Query("SELECT id FROM sessions WHERE revoked_ms IS NULL ORDER BY id").Select(r => r["id"]));
    private static bool SeriesRuns(DvrStore store) => store.Db.Scalar<long>("SELECT COUNT(*) FROM series_subscriptions w JOIN users u ON u.id=w.owner_id AND u.auth_version=w.owner_version") == 1;

    internal static IEnumerable<(string Name, Action Test)> Cases()
    {
        yield return ("password-change-needs-the-old-one-and-signs-out-the-rest", () => WithOwner((store, passwords, now) =>
        {
            Require(Refused(() => passwords.Change("u", "here", "a wrong guess", New, now)) == "password-wrong" && Works(store, Old), "changed without the old one");
            Require(Refused(() => passwords.Change("u", "here", Old, "short", now)) == "password-length", "accepted a short one");
            passwords.Change("u", "here", Old, New, now);
            Require(Works(store, New) && !Works(store, Old), "the new one doesn't work");
            Require(Open(store) == "here", "still signed in: " + Open(store));
            Require(store.Db.Scalar<long>("SELECT auth_version FROM users") == 2 && SeriesRuns(store), "keys from before still work, or the followed series stopped");
        }));
        yield return ("password-guessing-is-slowed-down", () => WithOwner((store, passwords, now) =>
        {
            for (var i = 0; i < 5; i++) Refused(() => passwords.Change("u", "here", "a wrong guess", New, now));
            Require(Refused(() => passwords.Change("u", "here", Old, New, now)) == "password-rate-limited", "guesses go on without end");
            passwords.Forgotten(now);
            for (var i = 0; i < 5; i++) Require(Refused(() => passwords.Reset("AAAAA-AAAAA", New, now)) == "password-code-wrong", "a guessed code");
            Require(Refused(() => passwords.Reset("AAAAA-AAAAA", New, now)) == "password-rate-limited" && Works(store, Old), "codes can be guessed without end");
        }));
        yield return ("password-guesses-at-the-same-moment-are-counted-too", () => WithOwner((store, passwords, now) =>
        {
            var answers = new System.Collections.Concurrent.ConcurrentBag<string>(); using var together = new Barrier(20);
            var guesses = Enumerable.Range(0, 20).Select(_ => new Thread(() => { together.SignalAndWait(); answers.Add(Refused(() => passwords.Change("u", "here", "a wrong guess", New, now))); })).ToArray();
            foreach (var one in guesses) one.Start(); foreach (var one in guesses) one.Join();
            Require(answers.Count(x => x == "password-wrong") == 5 && answers.Count(x => x == "password-rate-limited") == 15, answers.Count(x => x == "password-wrong") + " guesses were looked at");
        }));
        yield return ("forgotten-password-needs-a-code-from-this-computer", () => WithOwner((store, passwords, now) =>
        {
            Require(Refused(() => passwords.Reset("", New, now)) == "password-code-wrong", "worked without asking for a code");
            var file = passwords.Forgotten(now);
            Require(Path.GetDirectoryName(file) == store.StateRoot, "not in the data folder: " + file);
            string Code() => File.ReadAllLines(file).Single(x => x.StartsWith("Code: ", StringComparison.Ordinal))[6..];
            var code = Code();
            Require(File.ReadAllText(file).Contains("Username: owner") && code.Length == 11, "the file says too little");
            Require(!store.Db.Query("SELECT * FROM password_reset").SelectMany(r => r.Values).Any(x => x is string text && text.Contains(code)), "the code itself is in the database");
            // Someone else pressing the button must not undo the code the owner is typing.
            passwords.Forgotten(now + 60_000);
            Require(Code() == code, "a second click made another code");
            Require(Refused(() => passwords.Reset(code, "short", now)) == "password-length", "accepted a short one");
            Require(passwords.Reset(" " + code.ToLowerInvariant().Replace("-", " "), New, now) == "owner" && Works(store, New), "the code doesn't work the way people type it");
            Require(Open(store) == "" && SeriesRuns(store) && !File.Exists(file), "sessions, series or the file are wrong");
            Require(Refused(() => passwords.Reset(code, Old, now)) == "password-code-wrong", "a code works twice");
            passwords.Forgotten(now); code = Code();
            Require(Refused(() => passwords.Reset(code, Old, now + 31 * 60_000)) == "password-code-wrong", "an old code works");
            passwords.Forgotten(now + 31 * 60_000);
            Require(Code() != code, "the old code stayed");
        }));
        yield return ("only-devices-at-home-reach-the-dvr-directly", () =>
        {
            static bool Trusted(string peer, string host, bool home = true, string? forwarded = null)
            {
                var context = new DefaultHttpContext(); context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                context.Request.Scheme = "http"; context.Request.Host = new HostString(host); context.Request.Path = "/";
                if (forwarded is not null) { context.Request.Headers["X-Forwarded-Host"] = forwarded; context.Request.Headers["X-Forwarded-Proto"] = "https"; }
                return new ProxyOrigin("https://dvr.example.test", home).TryApply(context);
            }
            Require(Trusted("192.168.1.20", "192.168.1.9:18743") && Trusted("100.101.102.103", "100.64.1.1:18743") && Trusted("127.0.0.1", "localhost:18743"), "a device at home or on the VPN was refused");
            foreach (var host in new[] { "203.0.113.9:18743", "localhost:18743", "nas:18743" }) Require(!Trusted("8.8.8.8", host), "the whole internet gets in through a forwarded port, as " + host);
            // Away from home it goes through the secure address, which arrives from a program on this computer.
            Require(Trusted("127.0.0.1", "dvr.example.test", forwarded: "dvr.example.test") && Trusted("127.0.0.1", "dvr.example.test", home: false, forwarded: "dvr.example.test"), "the secure address was refused");
            Require(!Trusted("8.8.8.8", "dvr.example.test", forwarded: "dvr.example.test") && !Trusted("192.168.1.20", "dvr.example.test", forwarded: "dvr.example.test"), "made-up proxy headers were believed");
        });
        yield return ("address-away-from-home-is-checked-before-it-is-saved", () => WithStore((store, _) =>
        {
            string Save(string? address)
            {
                try { AppSettings.Save(store.StateRoot, store.MediaRoot, new Dictionary<string, JsonElement> { ["PublicOrigin"] = JsonSerializer.SerializeToElement(address) }); }
                catch (FindException ex) { return ex.Code; }
                return AppSettings.Saved(store.StateRoot, "PublicOrigin") ?? "none";
            }
            Require(Save("https://Den.tail1234.ts.net/") == "https://den.tail1234.ts.net" && Save("den.tail1234.ts.net") == "https://den.tail1234.ts.net", "a good address was refused or kept as typed");
            // The DVR doesn't start with one of these.
            foreach (var bad in new[] { "http://den.tail1234.ts.net", "https://den.tail1234.ts.net:8443", "https://den.tail1234.ts.net/dvr", "https://localhost", "https://192.168.1.9", "https://me:pw@den.example.test", "my tv" })
                Require(Save(bad) == "setting-invalid:PublicOrigin", "accepted " + bad + ": " + Save(bad));
            Require(Save("") == "none", "it can't be cleared");
        }));
    }
}
