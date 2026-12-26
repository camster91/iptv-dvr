namespace Dvr.Host;

internal sealed class StoragePolicyRefusal(int status, string code) : Exception
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
}

internal sealed class StoragePolicyOutcomeUnknown : Exception { }

internal sealed record StoragePolicyReceipt(long SettingsVersion, string StorageRoot,
    bool StorageRootApproved, bool StoragePolicyApproved, long FreeSpaceReserveBytes,
    long QuotaBytes, bool RetentionExecutionEnabled);

// Registered once; both authenticated adapters publish through this gate.
internal sealed class StoragePolicyCommands(DvrStore store)
{
    private readonly SemaphoreSlim policyGate = new(1, 1);

    internal StoragePolicyReceipt ExplicitMachineUpdate(MachineControlActor actor,
        string expectedActorUserId, long expectedSettingsVersion, string expectedStorageRoot,
        long freeSpaceReserveBytes, long quotaBytes, bool approveStorageRoot,
        bool approveStoragePolicy, CancellationToken cancellationToken)
        => Update(actor, expectedActorUserId, expectedSettingsVersion, expectedStorageRoot,
            freeSpaceReserveBytes, quotaBytes, approveStorageRoot, approveStoragePolicy,
            cancellationToken);

    // The existing API group supplies browser authentication. No machine principal
    // or fabricated browser session is accepted by this adapter.
    internal StoragePolicyReceipt BrowserUpdate(StorageWrite request, CancellationToken cancellationToken)
        => Update(null, null, request.ExpectedSettingsVersion, request.ExpectedStorageRoot,
            request.FreeSpaceReserveBytes, request.QuotaBytes, request.ApproveStorageRoot,
            request.ApproveStoragePolicy, cancellationToken);

    private StoragePolicyReceipt Update(MachineControlActor? actor, string? expectedActorUserId,
        long? expectedSettingsVersion, string? expectedStorageRoot, long reserve, long quota,
        bool approveRoot, bool approvePolicy, CancellationToken cancellationToken)
    {
        if (!policyGate.Wait(0)) throw new StoragePolicyRefusal(503, "storage-command-capacity");
        try
        {
            return store.Db.Transaction(() =>
            {
                // BEGIN IMMEDIATE and the policy gate are both held here. Actor
                // revocation and competing database writers cannot interleave.
                if (actor is not null)
                {
                    actor.RequireCurrent(store);
                    if (!string.Equals(expectedActorUserId, actor.UserId, StringComparison.Ordinal))
                        throw new StoragePolicyRefusal(409, "machine-actor-changed");
                }
                var current = store.Db.Query("SELECT version,storage_approved,reserve_bytes,quota_bytes,root_volume,root_file_id,retention_enabled FROM settings WHERE id=1").Single();
                var version = (long)current["version"]!;
                var root = store.MediaRoot;
                if (!string.Equals(expectedStorageRoot, root, StringComparison.Ordinal))
                    throw new StoragePolicyRefusal(409, "storage-root-changed");
                if (expectedSettingsVersion.HasValue && expectedSettingsVersion.Value != version)
                    throw new StoragePolicyRefusal(409, "settings-version-changed");
                if (!approveRoot || !approvePolicy || reserve <= 0 || quota <= reserve
                    || version <= 0 || version == long.MaxValue
                    || (expectedSettingsVersion.HasValue && expectedSettingsVersion.Value <= 0))
                    throw new StoragePolicyRefusal(422, "invalid-storage-policy");
                var retention = (long)current["retention_enabled"]!;
                if (cancellationToken.IsCancellationRequested)
                    throw new StoragePolicyRefusal(503, "storage-command-cancelled");

                // Directory creation is not transactional. From this point onward
                // unexpected failures are unknown outcomes; never remove the root.
                Directory.CreateDirectory(root);
                var identity = OwnedFileDeletion.ReadDirectory(root);
                if (store.Db.Execute("UPDATE settings SET reserve_bytes=?,quota_bytes=?,storage_approved=1,root_volume=?,root_file_id=?,version=version+1 WHERE id=1 AND version=?",
                    reserve, quota, identity.Volume, identity.FileId, version) != 1)
                    throw new InvalidOperationException();
                var saved = store.Db.Query("SELECT version,storage_approved,reserve_bytes,quota_bytes,root_volume,root_file_id,retention_enabled FROM settings WHERE id=1").Single();
                if (saved["version"] is not long next || next != version + 1
                    || saved["storage_approved"] is not long approved || approved != 1
                    || saved["reserve_bytes"] is not long savedReserve || savedReserve != reserve
                    || saved["quota_bytes"] is not long savedQuota || savedQuota != quota
                    || saved["retention_enabled"] is not long savedRetention || savedRetention != retention
                    || !Equals(saved["root_volume"], identity.Volume)
                    || !Equals(saved["root_file_id"], identity.FileId)
                    || OwnedFileDeletion.ReadDirectory(root) != identity)
                    throw new InvalidOperationException();
                return new StoragePolicyReceipt(next, root, true, true, savedReserve,
                    savedQuota, savedRetention == 1);
            });
        }
        catch (StoragePolicyRefusal) { throw; }
        catch (LibraryCommandRefusal) { throw; }
        catch (Exception) { throw new StoragePolicyOutcomeUnknown(); }
        finally { policyGate.Release(); }
    }
}
