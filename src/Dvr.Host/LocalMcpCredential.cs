using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Dvr.Host;

// Startup-loaded authority. Disable + restart revokes live access. Deleting the
// file alone does not revoke this cache; reusing the file restores old authority.
internal sealed class LocalMcpCredential : IDisposable
{
    private readonly object gate = new();
    private byte[]? key;
    internal bool Enabled { get; }
    internal bool Available { get { lock (gate) return key is { Length: 32 }; } }

    public LocalMcpCredential(DvrStore store, IConfiguration configuration)
    {
        Enabled = bool.TryParse(configuration["Dvr:LocalMcpEnabled"], out var enabled) && enabled;
        if (!Enabled) return;
        try { key = Load(store.StateRoot); }
        catch { key = null; } // Finite integration failure; never log exception contents.
    }

    internal byte[] Mac(params string[] fields)
    {
        lock (gate)
        {
            if (key is not { Length: 32 }) throw new InvalidOperationException("machine-key-unavailable");
            return MacWithKey(key, fields);
        }
    }

    internal static byte[] MacWithKey(byte[] signingKey, params string[] fields)
    {
        if (signingKey.Length != 32) throw new InvalidOperationException("machine-key-unavailable");
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, signingKey);
        Span<byte> length = stackalloc byte[4];
        foreach (var field in fields)
        {
            var bytes = Encoding.UTF8.GetBytes(field);
            BinaryPrimitives.WriteUInt32BigEndian(length, checked((uint)bytes.Length));
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        return hash.GetHashAndReset();
    }

    private static byte[] Load(string stateRoot)
    {
        // Pin the verified root and child against rename/delete while operating.
        // Do not apply AclGuard or change any existing ACL.
        using var root = LocalMcpPrivateFiles.OpenDirectory(stateRoot);
        var directory = Path.Combine(stateRoot, "local-mcp");
        LocalMcpPrivateFiles.CreateDirectory(directory);
        using var child = LocalMcpPrivateFiles.OpenDirectory(directory);
        var path = Path.Combine(directory, "credential.dpapi");
        using (var existing = LocalMcpPrivateFiles.OpenCredential(path))
            if (existing is not null) return Read(stateRoot, existing);

        var clear = RandomNumberGenerator.GetBytes(32);
        byte[]? encrypted = null;
        var temporary = Path.Combine(directory, ".credential-" + Guid.NewGuid().ToString("N") + ".tmp");
        var ownsTemporary = false;
        try
        {
            encrypted = SecretStore.ProtectNativeCurrentUser(stateRoot, clear);
            if (encrypted.Length is < 1 or > 16384)
                throw new InvalidOperationException("machine-key-unavailable");
            using (var output = LocalMcpPrivateFiles.CreateFile(temporary))
            {
                ownsTemporary = true;
                LocalMcpPrivateFiles.Validate(output.SafeFileHandle, directory: false);
                output.Write(encrypted);
                output.Flush(true);
            }
            try
            {
                File.Move(temporary, path, overwrite: false);
                ownsTemporary = false;
            }
            catch (IOException)
            {
                // Only a readable, private, valid winner can rescue a publication
                // failure. No overwrite, regeneration, or File.Exists inference.
                using var winner = LocalMcpPrivateFiles.OpenCredential(path);
                if (winner is null) throw;
                return Read(stateRoot, winner);
            }
            using var published = LocalMcpPrivateFiles.OpenCredential(path);
            if (published is null) throw new InvalidOperationException("machine-key-unavailable");
            return Read(stateRoot, published);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            if (ownsTemporary) File.Delete(temporary);
        }
    }

    private static byte[] Read(string stateRoot, FileStream file)
    {
        if (file.Length is < 1 or > 16384) throw new InvalidOperationException("machine-key-unavailable");
        var encrypted = new byte[checked((int)file.Length)];
        try
        {
            file.ReadExactly(encrypted);
            if (file.ReadByte() != -1) throw new InvalidOperationException("machine-key-unavailable");
            var clear = SecretStore.UnprotectNativeCurrentUser(stateRoot, encrypted);
            if (clear.Length == 32) return clear;
            CryptographicOperations.ZeroMemory(clear);
            throw new InvalidOperationException("machine-key-unavailable");
        }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            key = null;
        }
    }
}
