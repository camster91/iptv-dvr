using System.Globalization;
using System.Security.Cryptography;
using Dvr.Core;
using Microsoft.AspNetCore.Identity;

namespace Dvr.Host;

internal sealed record PasswordChange(string Current, string Password);
internal sealed record PasswordReset(string Code, string Password);

// Choosing another password, and getting back in after forgetting it. For that there is no e-mail to send a link to, so the
// proof is the same as at the first setup: being able to read a file in the DVR's own data folder.
internal sealed class Passwords
{
    internal const string FileName = "password-reset.txt";
    private const string Letters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // Without the ones that look alike.
    private const long Lasts = 30 * 60_000;
    private readonly DvrStore store; private readonly PasswordHasher<string> hasher; private readonly AuthThrottle throttle;
    private readonly object gate = new();
    private readonly string nobody;

    public Passwords(DvrStore store, PasswordHasher<string> hasher, AuthThrottle throttle)
    {
        (this.store, this.hasher, this.throttle) = (store, hasher, throttle);
        store.Db.Execute("CREATE TABLE IF NOT EXISTS password_reset(id INTEGER PRIMARY KEY CHECK(id=1),user_id TEXT NOT NULL,code_hash TEXT NOT NULL,expires_ms INTEGER NOT NULL)");
        nobody = hasher.HashPassword("", SecretHash.NewToken());
    }

    internal static bool Allowed(string password) => password.Length is >= 12 and <= 256;
    internal static string LoginScope(string username) => "login:" + SecretHash.Token(username.ToUpperInvariant());

    // Takes as long for a name that doesn't exist, so the answer doesn't tell which names do.
    internal bool Right(string? username, string? hash, string password) =>
        hasher.VerifyHashedPassword(username ?? "", hash ?? nobody, password) != PasswordVerificationResult.Failed && hash is not null;

    internal void Change(string userId, string sessionId, string current, string password, long now)
    {
        var scope = "password:" + userId;
        if (!throttle.Try(scope, now)) throw new FindException(429, "password-rate-limited");
        var user = store.Db.Query("SELECT username,password_hash FROM users WHERE id=?", userId).Single();
        if (current.Length > 256 || !Right((string)user["username"]!, (string)user["password_hash"]!, current)) throw new FindException(403, "password-wrong");
        throttle.Success(scope);
        if (!Allowed(password)) throw new FindException(422, "password-length");
        Set(userId, (string)user["username"]!, password, sessionId, now);
    }

    private string ResetFile => Path.Combine(store.StateRoot, FileName);

    // Writes the code down and returns where. A code that still works stays: someone else pressing the button must not undo it.
    internal string Forgotten(long now)
    {
        lock (gate)
        {
            if (store.Db.Scalar<long>("SELECT EXISTS(SELECT 1 FROM password_reset WHERE expires_ms>?)", now) == 1 && File.Exists(ResetFile)) return ResetFile;
            var user = store.Db.Query("SELECT id,username FROM users ORDER BY created_ms,id LIMIT 1").SingleOrDefault() ?? throw new FindException(409, "setup-required");
            var code = RandomNumberGenerator.GetString(Letters, 5) + "-" + RandomNumberGenerator.GetString(Letters, 5);
            var until = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(now + Lasts), HomeTime.Zone).ToString("h:mm tt", CultureInfo.InvariantCulture);
            var fresh = ResetFile + ".new";
            File.WriteAllLines(fresh, ["Enter this code on the sign-in page of the DVR and choose another password.", "Didn't ask for this? Then do nothing.", "", "Username: " + user["username"], "Code: " + code, "", $"The code works until {until}."]);
            store.Db.Execute("INSERT INTO password_reset(id,user_id,code_hash,expires_ms) VALUES(1,?,?,?) ON CONFLICT(id) DO UPDATE SET user_id=excluded.user_id,code_hash=excluded.code_hash,expires_ms=excluded.expires_ms",
                user["id"], SecretHash.Token(code), now + Lasts);
            File.Move(fresh, ResetFile, overwrite: true);
            return ResetFile;
        }
    }

    // Returns the username, which may be forgotten too.
    internal string Reset(string code, string password, long now)
    {
        const string scope = "password-reset";
        lock (gate)
        {
            if (throttle.IsBlocked(scope, now)) throw new FindException(429, "password-rate-limited");
            var typed = string.Concat(code.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
            var row = typed.Length != 10 ? null : store.Db.Query("SELECT r.user_id,u.username FROM password_reset r JOIN users u ON u.id=r.user_id WHERE r.code_hash=? AND r.expires_ms>?", SecretHash.Token(typed[..5] + "-" + typed[5..]), now).SingleOrDefault();
            if (row is null) { throttle.Failure(scope, now); throw new FindException(403, "password-code-wrong"); }
            if (!Allowed(password)) throw new FindException(422, "password-length");
            var username = (string)row["username"]!;
            Set((string)row["user_id"]!, username, password, null, now);
            try { File.Delete(ResetFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throttle.Success(scope); throttle.Success(LoginScope(username));
            return username;
        }
    }

    // Whoever knew the old password is out: every other browser, and the access keys that were made with it. Followed series belong
    // to the owner and go on as they were.
    private void Set(string userId, string username, string password, string? keepSession, long now) => store.Db.Transaction(() =>
    {
        store.Db.Execute("UPDATE series_subscriptions SET owner_version=owner_version+1 WHERE owner_id=? AND owner_version=(SELECT auth_version FROM users WHERE id=?)", userId, userId);
        store.Db.Execute("UPDATE users SET password_hash=?,auth_version=auth_version+1 WHERE id=?", hasher.HashPassword(username, password), userId);
        store.Db.Execute("UPDATE sessions SET revoked_ms=? WHERE user_id=? AND revoked_ms IS NULL AND id IS NOT ?", now, userId, keepSession);
        store.Db.Execute("DELETE FROM password_reset");
    });
}
