using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dvr.Host;
using Microsoft.Extensions.Configuration;

internal static class Program
{
    private const string Issuer = "https://offline-team.cloudflareaccess.com";
    private const string Url = Issuer + "/cdn-cgi/access/certs";
    private const string Audience = "offline-audience";
    private const string Email = "viewer@example.test";
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(15);

    private static async Task<int> Main(string[] args)
    {
        (string Name, Func<Task> Run)[] tests =
        [
            ("cache-forward-wall-jump", () => CacheWallJump(TimeSpan.FromHours(1))),
            ("cache-backward-wall-jump", () => CacheWallJump(TimeSpan.FromHours(-1))),
            ("success-cooldown-forward-wall-jump", () => CooldownWallJump(TimeSpan.FromHours(1), false)),
            ("success-cooldown-backward-wall-jump", () => CooldownWallJump(TimeSpan.FromHours(-1), false)),
            ("failure-cooldown-forward-wall-jump", () => CooldownWallJump(TimeSpan.FromHours(1), true)),
            ("failure-cooldown-backward-wall-jump", () => CooldownWallJump(TimeSpan.FromHours(-1), true)),
            ("deadline-success-forward-wall-jump", DeadlineForwardJump),
            ("deadline-expiry-backward-wall-jump", DeadlineBackwardJump),
            ("delayed-start-backward-wall-jump", DelayedStartBackwardJump),
            ("jwt-claims-follow-utc-with-monotonic-cache", ClaimsWallJump),
            ("cold-success-and-fresh-hit", ColdSuccess),
            ("cold-concurrent-single-flight", ColdBurst),
            ("initial-caller-cancellation", InitialCancellation),
            ("joining-caller-cancellation", JoiningCancellation),
            ("shared-refresh-deadline", Deadline),
            ("deadline-releases-with-blocked-cancellation", DeadlineWithBlockedCancellation),
            ("manual-timer-infinite-after-advance", InfiniteTimer),
            ("delayed-start-uses-absolute-deadline", DelayedStart),
            ("failure-burst-and-completion-backoff", FailureBurst),
            ("expired-cache-failure", Expiry),
            ("unknown-kid-throttle", UnknownThrottle),
            ("fresh-known-key-bypasses-held-refresh", KnownBypasses),
            ("rotation-replaces-cache", Rotation),
            ("empty-replacement-and-recovery", () => Replacement("{\"keys\":[]}")),
            ("malformed-replacement-and-recovery", () => Replacement("{broken")),
            ("invalid-replacement-and-recovery", () => Replacement("{\"keys\":{}}")),
            ("invalid-member-replacement-and-recovery", InvalidMember),
            ("canonical-policy-rejections", PolicyRejections),
            ("fresh-transport-failure-preserves-original-expiry", FreshTransportFailure)
        ];
        if (args.Length != 0 && (args.Length != 2 || args[0] != "--case"))
        {
            Console.Error.WriteLine("Usage: AccessSsoTransport [--case exact-test-name]");
            return 2;
        }
        var selected = tests.Where(t => args.Length == 0 || t.Name == args[1]).ToArray();
        if (selected.Length == 0) { Console.Error.WriteLine("Unknown case"); return 2; }
        int failed = 0;
        foreach (var test in selected)
        {
            try { await test.Run().WaitAsync(Watchdog); Console.WriteLine("PASS " + test.Name); }
            catch (Exception ex) { failed++; Console.Error.WriteLine("FAIL " + test.Name + ": " + ex); }
        }
        Console.WriteLine($"{selected.Length} tests; {selected.Length - failed} passed; {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static async Task Yes(Task<bool> task) => Check(await task.WaitAsync(Watchdog), "Expected acceptance");
    private static async Task No(Task<bool> task) => Check(!await task.WaitAsync(Watchdog), "Expected rejection");
    private static Task Signal(Task task) => task.WaitAsync(Watchdog);
    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void Jump(Fixture f, TimeSpan amount)
    {
        long before = f.Clock.GetTimestamp();
        var utc = f.Clock.GetUtcNow();
        f.Clock.JumpUtc(amount);
        Check(f.Clock.GetTimestamp() == before, "UTC jump must preserve timestamp");
        Check(f.Clock.GetUtcNow() == utc + amount, "UTC jump must change only wall time");
    }

    private static void Policy(Fixture f, string token, RSA key, bool expected = true)
    {
        Check(AccessJwtPolicy.Validate(token, f.Jwks(key), Issuer, Audience, Email,
            f.Clock.GetUtcNow().ToUnixTimeSeconds()) == expected, "Explicit JWT policy expectation");
    }

    private static async Task CacheWallJump(TimeSpan jump)
    {
        using var f = new Fixture();
        await f.Prime();
        Jump(f, jump);
        f.Clock.Advance(TimeSpan.FromSeconds(599));
        string a = f.Token(f.A);
        Policy(f, a, f.A);
        await Yes(f.Validate(a));
        f.Count(1);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        a = f.Token(f.A);
        Policy(f, a, f.A);
        f.Handler.Add(f.Jwks(f.B));
        // Request the KNOWN key: an unknown key would hide a stale TTL.
        await No(f.Validate(a));
        f.Count(2);
        string b = f.Token(f.B);
        Policy(f, b, f.B);
        await Yes(f.Validate(b));
        f.Count(2);
    }

    private static async Task CooldownWallJump(TimeSpan jump, bool fail)
    {
        using var f = new Fixture();
        var step = f.Handler.Add(f.Jwks(f.A), held: true, fail: fail);
        var owner = f.Validate(f.Token(f.A));
        await Signal(step.Entered.Task);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        step.Release();
        if (fail) await No(owner); else await Yes(owner);
        Jump(f, jump);
        f.Clock.Advance(TimeSpan.FromSeconds(59));
        string b = f.Token(f.B);
        Policy(f, b, f.B);
        await No(f.Validate(b));
        f.Count(1);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        f.Handler.Add(f.Jwks(f.B));
        b = f.Token(f.B);
        Policy(f, b, f.B);
        await Yes(f.Validate(b));
        f.Count(2);
    }

    private static async Task DeadlineForwardJump()
    {
        using var f = new Fixture();
        string token = f.Token(f.A);
        var step = f.Handler.Add(f.Jwks(f.A), held: true);
        var owner = f.Validate(token);
        await Signal(step.Entered.Task);
        Jump(f, TimeSpan.FromHours(1));
        f.Clock.Advance(TimeSpan.FromSeconds(9));
        Policy(f, token, f.A);
        Check(!owner.IsCompleted, "Flight remains held before ten elapsed seconds");
        step.Release();
        await Yes(owner);
        await Yes(f.Validate(f.Token(f.A)));
        f.Count(1);
    }

    private static async Task DeadlineBackwardJump()
    {
        using var f = new Fixture();
        Jump(f, TimeSpan.FromHours(-1));
        string token = f.Token(f.A);
        Jump(f, TimeSpan.FromHours(1));
        var step = f.Handler.Add(f.Jwks(f.A), held: true);
        var owner = f.Validate(token);
        await Signal(step.Entered.Task);
        Jump(f, TimeSpan.FromHours(-1));
        Policy(f, token, f.A);
        f.Clock.Advance(TimeSpan.FromSeconds(9));
        Check(!owner.IsCompleted, "Deadline must not expire at nine seconds");
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        Policy(f, token, f.A);
        await No(owner);
        await Signal(step.Canceled.Task);
        f.Count(1);
    }

    private static async Task DelayedStartBackwardJump()
    {
        using var f = new Fixture();
        Jump(f, TimeSpan.FromHours(-1));
        string token = f.Token(f.A);
        Jump(f, TimeSpan.FromHours(1));
        var step = f.Handler.Add(f.Jwks(f.A), held: true);
        // Capture admission, then delay setup and move UTC backward before Start.
        f.Clock.AdvanceAfterNextRead = TimeSpan.FromSeconds(4);
        f.Clock.JumpUtcAfterNextRead = TimeSpan.FromHours(-1);
        var owner = f.Validate(token);
        await Signal(step.Entered.Task);
        Policy(f, token, f.A);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        Check(!owner.IsCompleted, "Original admission deadline has not elapsed at t=9");
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await No(owner);
        await Signal(step.Canceled.Task);
        f.Count(1);
    }

    private static async Task ClaimsWallJump()
    {
        using var f = new Fixture();
        await f.Prime();
        string original = f.Token(f.A);
        Jump(f, TimeSpan.FromSeconds(8000));
        Policy(f, original, f.A, false);
        await No(f.Validate(original));
        string forward = f.Token(f.A);
        Policy(f, forward, f.A);
        await Yes(f.Validate(forward));
        f.Count(1);
        Jump(f, TimeSpan.FromSeconds(-16000));
        Policy(f, forward, f.A, false);
        await No(f.Validate(forward));
        string backward = f.Token(f.A);
        Policy(f, backward, f.A);
        await Yes(f.Validate(backward));
        f.Count(1);
    }

    private static async Task ColdSuccess()
    {
        using var f = new Fixture();
        f.Handler.Add(f.Jwks(f.A));
        await Yes(f.Validate(f.Token(f.A)));
        Check(f.Sso.Email == Email, "Configured email");
        for (int i = 0; i < 5; i++) await Yes(f.Validate(f.Token(f.A)));
        f.Count(1);
    }

    private static async Task ColdBurst()
    {
        using var f = new Fixture();
        var step = f.Handler.Add(f.Jwks(f.A), held: true);
        var owner = f.Validate(f.Token(f.A));
        await Signal(step.Entered.Task);
        var others = Enumerable.Range(0, 24).Select(_ => f.Validate(f.Token(f.A))).ToArray();
        Check(others.All(t => !t.IsCompleted), "Cold joiners must await shared fetch");
        using var cancel = new CancellationTokenSource();
        var canceled = f.Validate(f.Token(f.A), cancel.Token);
        var additional = Enumerable.Range(0, 6).Select(_ => f.Validate(f.Token(f.A))).ToArray();
        Check(!canceled.IsCompleted && additional.All(t => !t.IsCompleted), "All 32 admitted callers, including initiator, await held fetch");
        var excess = Enumerable.Range(0, 8).Select(_ => f.Validate(f.Token(f.A))).ToArray();
        foreach (var task in excess) await No(task);
        Check(!owner.IsCompleted && others.All(t => !t.IsCompleted) && additional.All(t => !t.IsCompleted), "Excess callers reject while shared fetch remains held");
        f.Count(1);
        cancel.Cancel();
        await No(canceled);
        Check(!step.Canceled.Task.IsCompleted, "Admission cancellation must not cancel shared transport");
        var replacement = f.Validate(f.Token(f.A));
        Check(!replacement.IsCompleted, "Canceled caller frees one admission before shared refresh completes");
        await No(f.Validate(f.Token(f.A)));
        f.Count(1);
        step.Release();
        await Yes(owner);
        foreach (var task in others) await Yes(task);
        foreach (var task in additional) await Yes(task);
        await Yes(replacement);
        Check(excess.All(t => t.IsCompletedSuccessfully && !t.Result), "Excess callers remain rejected without queued retries");
        f.Count(1);
    }

    private static async Task InitialCancellation()
    {
        using var f = new Fixture();
        using var cancel = new CancellationTokenSource();
        var step = f.Handler.Add(f.Jwks(f.A), held: true);
        var owner = f.Validate(f.Token(f.A), cancel.Token);
        await Signal(step.Entered.Task);
        var waiter = f.Validate(f.Token(f.A));
        cancel.Cancel();
        await No(owner);
        Check(!step.Canceled.Task.IsCompleted, "Caller must not cancel shared transport");
        Check(!waiter.IsCompleted, "Remaining waiter still awaits held transport");
        step.Release();
        await Yes(waiter);
        await Yes(f.Validate(f.Token(f.A)));
        f.Count(1);
    }

    private static async Task JoiningCancellation()
    {
        using var f = new Fixture();
        using var cancel = new CancellationTokenSource();
        var step = f.Handler.Add(f.Jwks(f.A), held: true);
        var owner = f.Validate(f.Token(f.A));
        await Signal(step.Entered.Task);
        var waiter = f.Validate(f.Token(f.A), cancel.Token);
        cancel.Cancel();
        await No(waiter);
        Check(!owner.IsCompleted && !step.Canceled.Task.IsCompleted, "Owner must continue");
        step.Release();
        await Yes(owner);
        f.Count(1);
    }

    private static async Task Deadline()
    {
        using var f = new Fixture();
        var step = f.Handler.Add(f.Jwks(f.A), held: true);
        var owner = f.Validate(f.Token(f.A));
        await Signal(step.Entered.Task);
        await Signal(f.Clock.TimerCreated.Task);
        var waiters = Enumerable.Range(0, 12).Select(_ => f.Validate(f.Token(f.A))).ToArray();
        f.Clock.Advance(TimeSpan.FromSeconds(9));
        Check(!step.Canceled.Task.IsCompleted && !owner.IsCompleted, "Deadline must not fire before ten seconds");
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await No(owner);
        foreach (var waiter in waiters) await No(waiter);
        await Signal(step.Canceled.Task);
        await No(f.Validate(f.Token(f.A)));
        f.Count(1);
    }

    private static async Task DeadlineWithBlockedCancellation()
    {
        using var f = new Fixture();
        var step = f.Handler.Add(f.Jwks(f.A), held: true);
        using var releaseCallback = new ManualResetEventSlim();
        step.CancellationCallback = () => releaseCallback.Wait();
        var owner = f.Validate(f.Token(f.A));
        await Signal(step.Entered.Task);
        var waiter = f.Validate(f.Token(f.A));
        try
        {
            f.Clock.Advance(TimeSpan.FromSeconds(10));
            await Signal(step.CallbackEntered.Task);
            await No(owner);
            await No(waiter);
            await No(f.Validate(f.Token(f.A)));
            f.Count(1);
        }
        finally
        {
            releaseCallback.Set();
            await Signal(step.CallbackExited.Task);
        }
        await Signal(step.Canceled.Task);
    }

    private static Task InfiniteTimer()
    {
        using var clock = new ManualClock();
        clock.Advance(TimeSpan.FromSeconds(1));
        int calls = 0;
        using var timer = clock.CreateTimer(_ => calls++, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(calls == 0, "Infinite initial due must remain disabled after nonzero ticks");
        Check(timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan), "Arm timer");
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(calls == 1, "Finite due fires once");
        Check(timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan), "Disable timer");
        clock.Advance(TimeSpan.FromSeconds(20));
        Check(calls == 1, "Infinite changed due must remain disabled after nonzero ticks");
        return Task.CompletedTask;
    }

    private static async Task DelayedStart()
    {
        using var f = new Fixture();
        var step = f.Handler.Add(f.Jwks(f.A), held: true);
        string token = f.Token(f.A);
        // Token minting reads the clock; arm the hook only after minting.
        // Return the admission timestamp, then advance before Start can run.
        f.Clock.AdvanceAfterNextRead = TimeSpan.FromSeconds(4);
        var owner = f.Validate(token);
        await Signal(step.Entered.Task);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        Check(!owner.IsCompleted, "Absolute deadline has not elapsed at t=9");
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await No(owner);
        await Signal(step.Canceled.Task);
        f.Count(1);
    }

    private static async Task FailureBurst()
    {
        using var f = new Fixture();
        var step = f.Handler.Add("", held: true, fail: true);
        var owner = f.Validate(f.Token(f.A));
        await Signal(step.Entered.Task);
        var waiters = Enumerable.Range(0, 20).Select(_ => f.Validate(f.Token(f.A))).ToArray();
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        step.Release();
        await No(owner);
        foreach (var waiter in waiters) await No(waiter);
        f.Clock.Advance(TimeSpan.FromSeconds(59));
        await No(f.Validate(f.Token(f.A)));
        f.Count(1);
        f.Handler.Add(f.Jwks(f.A));
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await Yes(f.Validate(f.Token(f.A)));
        f.Count(2);
    }

    private static async Task Expiry()
    {
        using var f = new Fixture();
        await f.Prime();
        f.Clock.Advance(TimeSpan.FromMinutes(10));
        var step = f.Handler.Add("", held: true, fail: true);
        var first = f.Validate(f.Token(f.A));
        await Signal(step.Entered.Task);
        var burst = Enumerable.Range(0, 12).Select(_ => f.Validate(f.Token(f.A))).ToArray();
        step.Release();
        await No(first);
        foreach (var task in burst) await No(task);
        f.Clock.Advance(TimeSpan.FromSeconds(59));
        await No(f.Validate(f.Token(f.A)));
        f.Count(2);
        f.Handler.Add(f.Jwks(f.A));
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await Yes(f.Validate(f.Token(f.A)));
        f.Count(3);
    }

    private static async Task UnknownThrottle()
    {
        using var f = new Fixture();
        await f.Prime();
        await No(f.Validate(f.Token(f.B)));
        f.Count(1);
        f.Clock.Advance(TimeSpan.FromSeconds(60));
        f.Handler.Add(f.Jwks(f.A));
        await No(f.Validate(f.Token(f.B)));
        for (int i = 0; i < 12; i++) await No(f.Validate(f.Token(f.B, kid: "unknown-" + i)));
        f.Clock.Advance(TimeSpan.FromSeconds(59));
        await No(f.Validate(f.Token(f.B)));
        f.Count(2);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        f.Handler.Add(f.Jwks(f.B));
        await Yes(f.Validate(f.Token(f.B)));
        f.Count(3);
    }

    private static async Task KnownBypasses()
    {
        using var f = new Fixture();
        await f.Prime();
        f.Clock.Advance(TimeSpan.FromSeconds(60));
        var step = f.Handler.Add(f.Jwks(f.B), held: true);
        var unknown = f.Validate(f.Token(f.B));
        await Signal(step.Entered.Task);
        var waiters = Enumerable.Range(0, 31).Select(_ => f.Validate(f.Token(f.B))).ToArray();
        Check(waiters.All(t => !t.IsCompleted), "Refresh admission is full while transport is held");
        await No(f.Validate(f.Token(f.B)));
        await Yes(f.Validate(f.Token(f.A)));
        Check(!unknown.IsCompleted, "Unknown refresh remains held while known key completes");
        f.Count(2);
        step.Release();
        await Yes(unknown);
        foreach (var waiter in waiters) await Yes(waiter);
        f.Count(2);
    }

    private static async Task Rotation()
    {
        using var f = new Fixture();
        await f.Prime();
        f.Clock.Advance(TimeSpan.FromSeconds(60));
        f.Handler.Add(f.Jwks(f.B));
        await Yes(f.Validate(f.Token(f.B)));
        await No(f.Validate(f.Token(f.A)));
        await Yes(f.Validate(f.Token(f.B)));
        f.Count(2);
    }

    private static async Task InvalidMember()
    {
        using var material = new Fixture();
        var key = JsonSerializer.Serialize(material.PublicKey(material.A));
        // This separate fixture has different RSA material from either Replacement fixture.
        // Duplicate kid entries invalidate this response: it cannot replace the old snapshot.
        // Existing A tokens therefore still validate against each fixture's own cached A material.
        await Replacement("{\"keys\":[" + key + "," + key + "]}");
    }

    private static async Task Replacement(string body)
    {
        using var f = new Fixture();
        await f.Prime();
        f.Clock.Advance(TimeSpan.FromSeconds(60));
        var step = f.Handler.Add(body, held: true);
        var refresh = f.Validate(f.Token(f.B));
        await Signal(step.Entered.Task);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        step.Release();
        await No(refresh);
        await Yes(f.Validate(f.Token(f.A)));
        await No(f.Validate(f.Token(f.B)));
        f.Clock.Advance(TimeSpan.FromSeconds(59));
        await Yes(f.Validate(f.Token(f.A)));
        await No(f.Validate(f.Token(f.B)));
        f.Count(2);
        f.Handler.Add(f.Jwks(f.B));
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await Yes(f.Validate(f.Token(f.B)));
        await No(f.Validate(f.Token(f.A)));
        f.Count(3);

        // Independent phase preserves the original snapshot until its exact original expiry.
        // Tokens are minted once and remain genuinely valid throughout this phase.
        using var expiry = new Fixture();
        await expiry.Prime();
        var originalExpiry = expiry.Clock.GetUtcNow() + TimeSpan.FromMinutes(10);
        string oldA = expiry.Token(expiry.A);
        string newB = expiry.Token(expiry.B);
        expiry.Clock.Advance(TimeSpan.FromMinutes(9));
        var invalid = expiry.Handler.Add(body, held: true);
        var invalidRefresh = expiry.Validate(newB);
        await Signal(invalid.Entered.Task);
        expiry.Clock.Advance(TimeSpan.FromSeconds(5));
        invalid.Release();
        await No(invalidRefresh);
        await Yes(expiry.Validate(oldA));
        await No(expiry.Validate(newB));
        expiry.Count(2);
        expiry.Clock.Advance(TimeSpan.FromSeconds(54));
        Check(expiry.Clock.GetUtcNow() == originalExpiry - TimeSpan.FromSeconds(1), "One second before ORIGINAL snapshot expiry");
        await Yes(expiry.Validate(oldA));
        await No(expiry.Validate(newB));
        expiry.Count(2);
        expiry.Clock.Advance(TimeSpan.FromSeconds(1));
        Check(expiry.Clock.GetUtcNow() == originalExpiry, "Exact ORIGINAL snapshot expiry");
        Check(AccessJwtPolicy.Validate(oldA, expiry.Jwks(expiry.A), Issuer, Audience, Email,
            expiry.Clock.GetUtcNow().ToUnixTimeSeconds()), "Old A token remains policy-valid at original cache expiry");
        await No(expiry.Validate(oldA));
        await No(expiry.Validate(newB));
        expiry.Count(2);
        // Invalid response completed at t=545; its cooldown ends at t=605, not t=600.
        expiry.Clock.Advance(TimeSpan.FromSeconds(4));
        await No(expiry.Validate(oldA));
        await No(expiry.Validate(newB));
        expiry.Count(2);
        expiry.Handler.Add(expiry.Jwks(expiry.B));
        expiry.Clock.Advance(TimeSpan.FromSeconds(1));
        await Yes(expiry.Validate(newB));
        await No(expiry.Validate(oldA));
        expiry.Count(3);
    }

    private static async Task PolicyRejections()
    {
        using var f = new Fixture();
        await f.Prime();
        string[] bad =
        [
            f.Token(f.A, audience: "wrong"),
            f.Token(f.A, issuer: Issuer + "/wrong"),
            f.Token(f.A, email: "intruder@example.test"),
            f.Token(f.A, expires: f.Clock.GetUtcNow().ToUnixTimeSeconds() - 61),
            f.Token(f.A, corrupt: true)
        ];
        foreach (var token in bad)
        {
            Check(!AccessJwtPolicy.Validate(token, f.Jwks(f.A), Issuer, Audience, Email,
                f.Clock.GetUtcNow().ToUnixTimeSeconds()), "Canonical policy rejects fixture");
            await No(f.Validate(token));
            await Yes(f.Validate(f.Token(f.A)));
        }
        f.Count(1);
    }

    private static async Task FreshTransportFailure()
    {
        using var f = new Fixture();
        await f.Prime();
        f.Clock.Advance(TimeSpan.FromMinutes(9));
        f.Handler.Add("", fail: true);
        await No(f.Validate(f.Token(f.B)));
        await Yes(f.Validate(f.Token(f.A)));
        f.Clock.Advance(TimeSpan.FromSeconds(59));
        await Yes(f.Validate(f.Token(f.A)));
        f.Count(2);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        f.Handler.Add("", fail: true);
        await No(f.Validate(f.Token(f.A)));
        await No(f.Validate(f.Token(f.A)));
        f.Count(3);
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly RSA A = RSA.Create(2048);
        internal readonly RSA B = RSA.Create(2048);
        internal readonly ManualClock Clock = new();
        internal readonly ScriptedHandler Handler = new();
        private readonly HttpClient client;
        internal readonly AccessSso Sso;
        internal Fixture()
        {
            client = new HttpClient(Handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Dvr:AccessTeamDomain"] = "offline-team.cloudflareaccess.com",
                ["Dvr:AccessAudience"] = Audience,
                ["Dvr:AccessEmail"] = Email
            }).Build();
            Sso = new AccessSso(configuration, client, Clock);
        }
        internal Task<bool> Validate(string token, CancellationToken ct = default) => Sso.ValidateAsync(token, ct);
        internal async Task Prime()
        {
            Handler.Add(Jwks(A));
            await Yes(Validate(Token(A)));
            Count(1);
        }
        internal void Count(int expected) => Handler.AssertCount(expected);
        internal object PublicKey(RSA rsa)
        {
            var p = rsa.ExportParameters(false);
            return new { kty = "RSA", kid = ReferenceEquals(rsa, A) ? "A" : "B", alg = "RS256", use = "sig", n = B64(p.Modulus!), e = B64(p.Exponent!) };
        }
        internal string Jwks(params RSA[] keys) => JsonSerializer.Serialize(new { keys = keys.Select(PublicKey).ToArray() });
        internal string Token(RSA rsa, string? kid = null, string? audience = null, string? issuer = null,
            string? email = null, long? expires = null, bool corrupt = false)
        {
            long now = Clock.GetUtcNow().ToUnixTimeSeconds();
            string header = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", kid = kid ?? (ReferenceEquals(rsa, A) ? "A" : "B") }));
            string payload = B64(JsonSerializer.SerializeToUtf8Bytes(new { iss = issuer ?? Issuer, aud = audience ?? Audience, email = email ?? Email, exp = expires ?? now + 7200, iat = now }));
            string input = header + "." + payload;
            byte[] signature = rsa.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            if (corrupt) signature[0] ^= 1;
            return input + "." + B64(signature);
        }
        public void Dispose()
        {
            // Cancellation/release is synchronous; no cleanup waits can hang a failed test.
            Handler.Abort();
            Sso.Dispose();
            client.Dispose();
            Handler.Dispose();
            Clock.Dispose();
            A.Dispose();
            B.Dispose();
        }
    }

    private sealed class Step
    {
        internal readonly TaskCompletionSource<bool> Entered = NewSignal();
        internal readonly TaskCompletionSource<bool> Canceled = NewSignal();
        internal readonly TaskCompletionSource<bool> Gate = NewSignal();
        internal readonly TaskCompletionSource<bool> CallbackEntered = NewSignal();
        internal readonly TaskCompletionSource<bool> CallbackExited = NewSignal();
        internal Action? CancellationCallback;
        internal readonly string Body;
        internal readonly bool Fail;
        internal Step(string body, bool held, bool fail)
        {
            Body = body; Fail = fail;
            if (!held) Release();
        }
        internal void Release() => Gate.TrySetResult(true);
    }
    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly object sync = new();
        private readonly Queue<Step> pending = new();
        private readonly List<Step> all = new();
        private readonly List<(string Method, string Url)> requests = new();
        private readonly CancellationTokenSource shutdown = new();
        private string? unexpected;
        internal Step Add(string body, bool held = false, bool fail = false)
        {
            var step = new Step(body, held, fail);
            lock (sync) { pending.Enqueue(step); all.Add(step); }
            return step;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Step step;
            lock (sync)
            {
                requests.Add((request.Method.Method, request.RequestUri?.AbsoluteUri ?? ""));
                if (requests.Count > 64 || request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri != Url || pending.Count == 0)
                {
                    unexpected = "Unexpected request: " + request.Method + " " + request.RequestUri;
                    throw new InvalidOperationException(unexpected);
                }
                step = pending.Dequeue();
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
            using var blockingRegistration = step.CancellationCallback is { } callback
                ? cancellationToken.Register(() =>
                {
                    step.CallbackEntered.TrySetResult(true);
                    try { callback(); }
                    finally { step.CallbackExited.TrySetResult(true); }
                })
                : default(CancellationTokenRegistration);
            step.Entered.TrySetResult(true);
            try
            {
                await step.Gate.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                step.Canceled.TrySetResult(true);
                throw;
            }
            if (step.Fail) throw new HttpRequestException("Scripted transport failure");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(step.Body, Encoding.UTF8, "application/json") };
        }
        internal void AssertCount(int expected)
        {
            lock (sync)
            {
                Check(unexpected is null, unexpected ?? "");
                Check(requests.Count == expected, $"Expected {expected} requests, observed {requests.Count}");
                Check(pending.Count == 0, "All scripted responses should have been consumed");
                Check(requests.All(r => r.Method == "GET" && r.Url == Url), "Exact method and URL required");
            }
        }
        internal void Abort()
        {
            shutdown.Cancel();
            lock (sync) foreach (var step in all) step.Release();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Abort(); shutdown.Dispose(); }
            base.Dispose(disposing);
        }
    }

    private sealed class ManualClock : TimeProvider, IDisposable
    {
        private readonly object sync = new();
        private readonly List<ManualTimer> timers = new();
        private DateTimeOffset utc = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private long ticks;
        internal readonly TaskCompletionSource<bool> TimerCreated = NewSignal();
        internal TimeSpan AdvanceAfterNextRead;
        internal TimeSpan JumpUtcAfterNextRead;
        private void AfterRead()
        {
            var advance = AdvanceAfterNextRead;
            var jump = JumpUtcAfterNextRead;
            AdvanceAfterNextRead = TimeSpan.Zero;
            JumpUtcAfterNextRead = TimeSpan.Zero;
            if (advance != TimeSpan.Zero) Advance(advance);
            if (jump != TimeSpan.Zero) JumpUtc(jump);
        }
        public override DateTimeOffset GetUtcNow()
        {
            lock (sync)
            {
                var result = utc;
                AfterRead();
                return result;
            }
        }
        public override long GetTimestamp()
        {
            lock (sync)
            {
                long result = ticks;
                AfterRead();
                return result;
            }
        }
        internal void JumpUtc(TimeSpan amount)
        {
            lock (sync) utc += amount;
        }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (sync) { timers.Add(timer); timer.Change(dueTime, period); }
            TimerCreated.TrySetResult(true);
            return timer;
        }
        internal void Advance(TimeSpan amount)
        {
            if (amount < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(amount));
            List<(TimerCallback Callback, object? State)> callbacks = new();
            lock (sync)
            {
                utc += amount;
                ticks = checked(ticks + amount.Ticks);
                foreach (var timer in timers)
                {
                    if (timer.Disposed || timer.Due > ticks) continue;
                    callbacks.Add((timer.Callback, timer.State));
                    timer.Due = timer.Period > 0 ? checked(ticks + timer.Period) : long.MaxValue;
                }
            }
            foreach (var callback in callbacks) callback.Callback(callback.State);
        }
        public void Dispose()
        {
            lock (sync) foreach (var timer in timers) timer.Dispose();
        }
        private sealed class ManualTimer : ITimer
        {
            private readonly ManualClock clock;
            internal readonly TimerCallback Callback;
            internal readonly object? State;
            internal long Due = long.MaxValue;
            internal long Period;
            internal bool Disposed;
            internal ManualTimer(ManualClock clock, TimerCallback callback, object? state)
            { this.clock = clock; Callback = callback; State = state; }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime < Timeout.InfiniteTimeSpan || period < Timeout.InfiniteTimeSpan)
                    throw new ArgumentOutOfRangeException(nameof(dueTime));
                lock (clock.sync)
                {
                    if (Disposed) return false;
                    Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : checked(clock.ticks + dueTime.Ticks);
                    Period = period.Ticks;
                    return true;
                }
            }
            public void Dispose() { lock (clock.sync) { Disposed = true; Due = long.MaxValue; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
