using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Dvr.Host;

internal sealed class SecretStore(string root, NativeSqlite? database = null)
{
    private readonly string root = Directory.CreateDirectory(root).FullName;
    private readonly bool synthetic = string.Equals(Environment.GetEnvironmentVariable("DVR_ALLOW_SYNTHETIC_LOOPBACK"), "true", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Environment.GetEnvironmentVariable("DVR_TEST_FAKE_SECRET_STORE"), "true", StringComparison.OrdinalIgnoreCase);

    internal sealed record PreparedSecret(string Reference, string ProtectedBase64);

    internal const string CatalogIdentityReference = "catalog-identity-key";
    private static readonly object identityKeyGate = new();

    internal byte[] GetCatalogIdentityKey(bool allowInitialize)
    {
        lock (identityKeyGate)
        {
            var path = Path.Combine(root, CatalogIdentityReference + ".dpapi");
            byte[] encrypted;
            try { encrypted = File.ReadAllBytes(path); }
            catch (FileNotFoundException)
            {
                if (!allowInitialize) throw new InvalidOperationException("catalog-identity-key-unavailable");
                var key = RandomNumberGenerator.GetBytes(32);
                try
                {
                    encrypted = ProtectForStore(key);
                    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".new";
                    try
                    {
                        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                        { output.Write(encrypted); output.Flush(true); }
                        File.Move(temporary, path, false);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(encrypted);
                        if (File.Exists(temporary)) File.Delete(temporary);
                    }
                    return key.ToArray();
                }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            try
            {
                var clear = UnprotectForStore(encrypted);
                if (clear.Length == 32) return clear;
                CryptographicOperations.ZeroMemory(clear);
                throw new InvalidOperationException("catalog-identity-key-unavailable");
            }
            finally { CryptographicOperations.ZeroMemory(encrypted); }
        }
    }

    private static void ValidateName(string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "\\A[a-zA-Z0-9-]{1,100}\\z"))
            throw new ArgumentException("invalid-secret-name");
    }

    private NativeSqlite Database => database ?? throw new InvalidOperationException("secret-database-unavailable");

    public PreparedSecret PrepareDatabaseSecret(string name, string plaintext)
    {
        ValidateName(name);
        _ = Database;
        var clear = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            var encrypted = ProtectForStore(clear);
            try { return new PreparedSecret("db:" + name, Convert.ToBase64String(encrypted)); }
            finally { CryptographicOperations.ZeroMemory(encrypted); }
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public void CommitPrepared(PreparedSecret secret)
    {
        if (!secret.Reference.StartsWith("db:", StringComparison.Ordinal)) throw new ArgumentException("invalid-secret-name");
        ValidateName(secret.Reference[3..]);
        var db = Database;
        if (!db.IsInTransaction) throw new InvalidOperationException("secret-transaction-required");
        // Immutable references: a collision must roll back rather than replace ciphertext.
        db.Execute("INSERT INTO stream_secrets(reference,protected_base64) VALUES(?,?)", secret.Reference, secret.ProtectedBase64);
    }

    public string Put(string name, string value)
    {
        ValidateName(name);
        var bytes = Encoding.UTF8.GetBytes(value);
        byte[] encrypted;
        try { encrypted = ProtectForStore(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        var target = Path.Combine(root, name + ".dpapi");
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                output.Write(encrypted); output.Flush(true);
            }
            File.Move(temp, target, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return name;
    }

    public string Get(string name)
    {
        byte[] encrypted;
        if (name.StartsWith("db:", StringComparison.Ordinal))
        {
            ValidateName(name[3..]);
            var encoded = Database.Scalar<string>("SELECT protected_base64 FROM stream_secrets WHERE reference=?", name)
                ?? throw new InvalidOperationException("secret-not-found");
            encrypted = Convert.FromBase64String(encoded);
        }
        else
        {
            ValidateName(name);
            encrypted = File.ReadAllBytes(Path.Combine(root, name + ".dpapi"));
        }
        try
        {
            var clear = UnprotectForStore(encrypted);
            try { return Encoding.UTF8.GetString(clear); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    public void Delete(string name)
    {
        if (name == CatalogIdentityReference) throw new InvalidOperationException("catalog-identity-key-protected");
        if (name.StartsWith("db:", StringComparison.Ordinal))
        {
            ValidateName(name[3..]);
            Database.Execute("DELETE FROM stream_secrets WHERE reference=?", name);
            return;
        }
        ValidateName(name);
        var path = Path.Combine(root, name + ".dpapi");
        if (File.Exists(path)) File.Delete(path);
    }

    // On Windows the account itself keeps the key (DPAPI). Elsewhere it is a file in the state folder that only the
    // DVR's own user can read.
    internal static byte[] ProtectNativeCurrentUser(string stateRoot, byte[] clear) =>
        OperatingSystem.IsWindows() ? Crypt(clear, true) : KeyFileCrypt(KeyFile(stateRoot), clear, true);

    internal static byte[] UnprotectNativeCurrentUser(string stateRoot, byte[] encrypted) =>
        OperatingSystem.IsWindows() ? Crypt(encrypted, false) : KeyFileCrypt(KeyFile(stateRoot), encrypted, false);

    internal static string KeyFile(string stateRoot) => Path.Combine(stateRoot, "secrets", "secret.key");

    private byte[] ProtectForStore(byte[] clear) => synthetic ? KeyFileCrypt(Path.Combine(root, ".synthetic-test-key"), clear, true)
        : OperatingSystem.IsWindows() ? Crypt(clear, true) : KeyFileCrypt(Path.Combine(root, "secret.key"), clear, true);

    private byte[] UnprotectForStore(byte[] encrypted) => synthetic ? KeyFileCrypt(Path.Combine(root, ".synthetic-test-key"), encrypted, false)
        : OperatingSystem.IsWindows() ? Crypt(encrypted, false) : KeyFileCrypt(Path.Combine(root, "secret.key"), encrypted, false);

    private static readonly object keyFileGate = new();

    private static byte[] LoadKey(string path, bool create)
    {
        lock (keyFileGate)
        {
            if (!File.Exists(path))
            {
                if (!create) throw new CryptographicException("secret-key-missing");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var made = RandomNumberGenerator.GetBytes(32);
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.WriteThrough };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                // Written under another name first: a half-written key would make every saved secret unreadable.
                var fresh = path + ".new";
                File.Delete(fresh);
                using (var file = new FileStream(fresh, options)) { file.Write(made); file.Flush(true); }
                File.Move(fresh, path, overwrite: false);
                return made;
            }
            var key = File.ReadAllBytes(path);
            return key.Length == 32 ? key : throw new CryptographicException("secret-key-invalid");
        }
    }

    internal static byte[] KeyFileCrypt(string keyPath, byte[] input, bool encrypt)
    {
        var key = LoadKey(keyPath, encrypt);
        try
        {
            if (encrypt)
            {
                var nonce = RandomNumberGenerator.GetBytes(12); var cipher = new byte[input.Length]; var tag = new byte[16];
                using var aes = new AesGcm(key, 16); aes.Encrypt(nonce, input, cipher, tag);
                return [.. nonce, .. tag, .. cipher];
            }
            if (input.Length < 28) throw new CryptographicException("secret-invalid");
            var clear = new byte[input.Length - 28]; using var decryptor = new AesGcm(key, 16);
            decryptor.Decrypt(input.AsSpan(0, 12), input.AsSpan(28), input.AsSpan(12, 16), clear); return clear;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] Crypt(byte[] input, bool protect)
    {
        var inBlob = Blob.From(input);
        try
        {
            Blob output;
            var ok = protect
                ? CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out output)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out output);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            try { var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, output.Size); return result; }
            finally { LocalFree(output.Data); }
        }
        finally { inBlob.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Blob
    {
        public int Size; public IntPtr Data;
        public static Blob From(byte[] value) { var data = Marshal.AllocHGlobal(value.Length); Marshal.Copy(value, 0, data, value.Length); return new Blob { Size = value.Length, Data = data }; }
        public void Free()
        {
            if (Data == IntPtr.Zero) return;
            for (var i = 0; i < Size; i++) Marshal.WriteByte(Data, i, 0);
            Marshal.FreeHGlobal(Data); Data = IntPtr.Zero;
        }
    }
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
