using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Hosting.Management;

/// <summary>
/// Manages atomic single-file persistence (<c>mods-state.json</c>), deferred cold-start operations, <c>N=1</c> rollback
/// slots, local development directory synchronization, default-enable tracking, and deferred directory cleanup.
/// </summary>
public sealed class ModStateStore
{
    /// <summary>
    /// Gets the canonical filename of the unified mod state file.
    /// </summary>
    public const string DefaultFileName = "mods-state.json";

    /// <summary>
    /// Gets the full path to <c>mods-state.json</c>.
    /// </summary>
    public string StateFilePath { get; }

    /// <summary>
    /// Gets the current in-memory state document. Call <see cref="Load"/> before reading persisted entries.
    /// </summary>
    public ModStateDocument State { get; private set; } = new();

    private readonly ModPackageStore _packageStore;
    private readonly Action<string>? _onModDataDeleted;
    private byte[]? _lastCommittedSnapshot;

    /// <summary>
    /// Initializes a state store bound to <paramref name="stateFilePath"/> and <paramref name="packageStore"/>.
    /// </summary>
    public ModStateStore(string stateFilePath, ModPackageStore packageStore, Action<string>? onModDataDeleted = null)
    {
        StateFilePath = Path.GetFullPath(stateFilePath);
        _packageStore = packageStore;
        _onModDataDeleted = onModDataDeleted;
    }

    /// <summary>
    /// Loads <c>mods-state.json</c> from disk if present, or resets to an empty v1 state document.
    /// </summary>
    public void Load()
    {
        if (!File.Exists(StateFilePath))
        {
            State = new ModStateDocument();
            _lastCommittedSnapshot = null;
            return;
        }

        var bytes = File.ReadAllBytes(StateFilePath);
        State = DeserializeDocument(bytes);
        _lastCommittedSnapshot = bytes;
    }

    /// <summary>
    /// Writes <see cref="State"/> atomically via a temporary sibling file.
    /// Restores the last durable state on failure so uncommitted changes cannot leak into future saves.
    /// </summary>
    public void Save()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(State, HostingJsonSerializerContext.DefaultOptions.ModStateDocument);
        try
        {
            WriteStateBytesToDisk(bytes);
            _lastCommittedSnapshot = bytes;
        }
        catch
        {
            RestoreLastDurableState();
            throw;
        }
    }

    private ModStateDocument DeserializeDocument(byte[] bytes)
    {
        var document = JsonSerializer.Deserialize(bytes, HostingJsonSerializerContext.DefaultOptions.ModStateDocument);
        if (document is null || document.SchemaVersion != 1)
        {
            throw new ModValidationException("InvalidModState", $"Unsupported or empty mod state document at '{StateFilePath}'.");
        }

        return new ModStateDocument
        {
            SchemaVersion = document.SchemaVersion,
            Sources = [.. document.Sources],
            Mods = new Dictionary<string, ModStateRecord>(document.Mods, StringComparer.Ordinal),
            SeenDefaultModIds = new HashSet<string>(document.SeenDefaultModIds, StringComparer.Ordinal),
            RetiredDirectories = new HashSet<string>(document.RetiredDirectories, StringComparer.Ordinal),
            RetiredDataModIds = new HashSet<string>(document.RetiredDataModIds, StringComparer.Ordinal),
            OfficialRevocations = document.OfficialRevocations
        };
    }

    private void WriteStateBytesToDisk(byte[] bytes)
    {
        var directory = Path.GetDirectoryName(StateFilePath) ?? ".";
        Directory.CreateDirectory(directory);
        var temporaryPath = $"{StateFilePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
            }

            File.Move(temporaryPath, StateFilePath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private void TrySaveCleanupProgress()
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(State, HostingJsonSerializerContext.DefaultOptions.ModStateDocument);
            WriteStateBytesToDisk(bytes);
            _lastCommittedSnapshot = bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the already-committed active state intact; retired entries stay retryable on disk.
        }
    }

    private void RestoreLastDurableState()
    {
        try
        {
            Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ModValidationException)
        {
            State = _lastCommittedSnapshot is { Length: > 0 } snapshot
                ? DeserializeDocument(snapshot)
                : new ModStateDocument();
        }
    }

    /// <summary>
    /// Resolves a stored <see cref="ModInstallationSlot"/> to an absolute path under <see cref="ModPackageStore.RootDirectory"/>.
    /// </summary>
    public string ResolveSlotDirectory(ModInstallationSlot slot) => ResolveRelativePackagePath(slot.RelativeDirectory);

    /// <summary>
    /// Attempts to reopen the currently active cached installation for <paramref name="modId"/>.
    /// </summary>
    public bool TryOpenActiveInstallation(string modId, [NotNullWhen(true)] out ModInstallation? installation)
    {
        if (!State.Mods.TryGetValue(modId, out var record) || record.ActiveInstallation is not { } slot)
        {
            installation = null;
            return false;
        }

        var path = ResolveRelativePackagePath(slot.RelativeDirectory);
        return _packageStore.TryOpen(path, out installation);
    }

    /// <summary>
    /// Runs cold-start reconciliation before activating any mods: prepares pending restart operations and
    /// synchronizes changed unpacked development folders, atomically persists state and retirement intent,
    /// then idempotently sweeps retired directories and records cleanup progress.
    /// </summary>
    public async Task<IReadOnlyList<ModDiagnostic>> ReconcileStartupAsync(CancellationToken cancellationToken = default)
    {
        var diagnostics = new List<ModDiagnostic>();
        var isDirty = false;
        var newlyImportedDevInstallations = new List<ModInstallation>();

        foreach (var (modId, record) in State.Mods.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (record.PendingOperation is { } pending)
            {
                switch (pending.Kind)
                {
                    case ModPendingOperationKind.Uninstall:
                    {
                        RetireSlot(record.ActiveInstallation);
                        RetireSlot(record.PreviousInstallation);
                        RetireSlot(pending.TargetInstallation);
                        if (pending.ShouldDeleteData)
                        {
                            RetireDataDirectory(modId);
                        }

                        State.Mods.Remove(modId);
                        isDirty = true;
                        continue;
                    }
                    case ModPendingOperationKind.Update when pending.TargetInstallation is { } targetSlot:
                    {
                        var targetPath = ResolveRelativePackagePath(targetSlot.RelativeDirectory);
                        if (_packageStore.TryOpen(targetPath, out _))
                        {
                            RetireSlot(record.PreviousInstallation);
                            State.RetiredDirectories.Remove(targetSlot.RelativeDirectory);
                            record.PreviousInstallation = record.ActiveInstallation;
                            record.ActiveInstallation = targetSlot;

                            if (pending.TargetSourceId is { } targetSourceId)
                            {
                                ApplySourceProvenance(
                                    record,
                                    targetSourceId,
                                    pending.TargetPreferredChannel,
                                    pending.TargetPinnedVersion,
                                    pending.TargetLocalDirectoryPath,
                                    pending.TargetLocalDirectoryFingerprint);
                            }
                        }
                        else
                        {
                            RetireSlot(targetSlot);
                            diagnostics.Add(
                                new ModDiagnostic
                                {
                                    ModId = modId,
                                    Code = "PendingUpdateMissing",
                                    Detail = $"Staged update installation '{targetSlot.RelativeDirectory}' could not be reopened.",
                                    Arguments = [targetSlot.RelativeDirectory]
                                });
                        }

                        record.PendingOperation = null;
                        isDirty = true;
                        break;
                    }
                }
            }

            if (record.PreviousInstallation is { } previousSlot &&
                !_packageStore.TryOpen(ResolveRelativePackagePath(previousSlot.RelativeDirectory), out _))
            {
                RetireSlot(previousSlot);
                record.PreviousInstallation = null;
                isDirty = true;
            }

            if (!string.Equals(record.SourceId, ModStateRecord.LocalDirectorySourceId, StringComparison.Ordinal))
            {
                if (record.LocalDirectoryPath is not null || record.LocalDirectoryFingerprint is not null)
                {
                    record.LocalDirectoryPath = null;
                    record.LocalDirectoryFingerprint = null;
                    isDirty = true;
                }

                continue;
            }

            if (record.LocalDirectoryPath is not { } devPath) continue;

            if (!Directory.Exists(devPath))
            {
                diagnostics.Add(
                    new ModDiagnostic
                    {
                        ModId = modId,
                        Code = "LocalDirectoryMissing",
                        Detail = $"Tracked development directory '{devPath}' was not found; keeping last cached package.",
                        Arguments = [devPath]
                    });
                continue;
            }

            try
            {
                var fingerprint = await ModPackageStore.ComputeDirectoryFingerprintAsync(devPath, cancellationToken).ConfigureAwait(false);
                var isCacheIntact = TryOpenActiveInstallation(modId, out _);
                if (!isCacheIntact || !string.Equals(fingerprint, record.LocalDirectoryFingerprint, StringComparison.Ordinal))
                {
                    var imported = await _packageStore.ImportDirectoryAsync(devPath, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(imported.Manifest.Id, modId, StringComparison.Ordinal))
                    {
                        _packageStore.TryRemove(imported);
                        diagnostics.Add(
                            new ModDiagnostic
                            {
                                ModId = modId,
                                Code = "LocalDirectoryIdMismatch",
                                Detail = $"Development directory '{devPath}' changed mod ID to '{imported.Manifest.Id}'.",
                                Arguments = [devPath, imported.Manifest.Id]
                            });
                        continue;
                    }

                    newlyImportedDevInstallations.Add(imported);
                    RetireSlot(record.ActiveInstallation);
                    var nextSlot = CreateSlot(imported);
                    State.RetiredDirectories.Remove(nextSlot.RelativeDirectory);
                    record.ActiveInstallation = nextSlot;
                    record.LocalDirectoryFingerprint = fingerprint;
                    isDirty = true;
                }
            }
            catch (Exception exception) when (exception is ModValidationException or IOException or UnauthorizedAccessException)
            {
                diagnostics.Add(
                    new ModDiagnostic
                    {
                        ModId = modId,
                        Code = exception is ModValidationException validation ? validation.Code : "LocalDirectorySyncFailed",
                        Detail = exception.Message,
                        Arguments = [devPath]
                    });
            }
        }

        if (isDirty)
        {
            try
            {
                Save();
            }
            catch
            {
                foreach (var imported in newlyImportedDevInstallations)
                {
                    _packageStore.TryRemove(imported);
                }

                throw;
            }
        }

        if (SweepRetiredDirectories() | SweepRetiredDataDirectories())
        {
            TrySaveCleanupProgress();
        }

        return diagnostics;
    }

    /// <summary>
    /// Records a newly imported or updated installation, maintaining the <c>N=1</c> rollback slot or queueing a pending
    /// cold-start swap when hot replacement cannot complete without restarting.
    /// </summary>
    public void RecordInstallOrUpdate(
        string modId,
        ModInstallation installation,
        string sourceId,
        ModInstallIntent intent,
        bool isRestartRequired = false,
        string? channel = null,
        string? pinnedVersion = null,
        string? localDirectoryPath = null,
        string? localDirectoryFingerprint = null,
        bool shouldSave = true
    )
    {
        var slot = CreateSlot(installation);
        if (!State.Mods.TryGetValue(modId, out var record))
        {
            record = new ModStateRecord
            {
                Id = modId,
                SourceId = sourceId,
                Intent = intent
            };
            State.Mods.Add(modId, record);
        }

        var previousIsEnabled = record.PendingOperation?.PreviousIsEnabled ?? record.IsEnabled;
        record.Intent = intent == ModInstallIntent.Explicit ? ModInstallIntent.Explicit : record.Intent;
        record.IsEnabled = true;

        var normalizedLocalDirectoryPath =
            string.Equals(sourceId, ModStateRecord.LocalDirectorySourceId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(localDirectoryPath)
                ? Path.GetFullPath(localDirectoryPath)
                : null;
        var normalizedLocalDirectoryFingerprint =
            string.Equals(sourceId, ModStateRecord.LocalDirectorySourceId, StringComparison.Ordinal)
                ? localDirectoryFingerprint
                : null;

        if (isRestartRequired && record.ActiveInstallation is not null)
        {
            if (record.PendingOperation?.TargetInstallation is { } previousPending)
            {
                RetireSlot(previousPending);
            }

            record.PendingOperation = new ModPendingOperation
            {
                Kind = ModPendingOperationKind.Update,
                TargetInstallation = slot,
                TargetSourceId = sourceId,
                TargetPreferredChannel = channel,
                TargetPinnedVersion = pinnedVersion,
                TargetLocalDirectoryPath = normalizedLocalDirectoryPath,
                TargetLocalDirectoryFingerprint = normalizedLocalDirectoryFingerprint,
                PreviousIsEnabled = previousIsEnabled
            };
        }
        else
        {
            if (record.PendingOperation?.TargetInstallation is { } previousPending)
            {
                RetireSlot(previousPending);
            }

            record.PendingOperation = null;
            ApplySourceProvenance(
                record,
                sourceId,
                channel,
                pinnedVersion,
                normalizedLocalDirectoryPath,
                normalizedLocalDirectoryFingerprint);

            var canKeepPreviousActive = sourceId != ModStateRecord.LocalDirectorySourceId &&
                record.ActiveInstallation is { } existingActive &&
                !string.Equals(existingActive.RelativeDirectory, slot.RelativeDirectory, StringComparison.Ordinal) &&
                _packageStore.TryOpen(ResolveRelativePackagePath(existingActive.RelativeDirectory), out _);

            if (!canKeepPreviousActive)
            {
                // Repeated dev rebuilds and cache repairs replace the slot directly instead of keeping a dead/duplicate rollback.
                RetireSlot(record.ActiveInstallation);
                RetireSlot(record.PreviousInstallation);
                record.PreviousInstallation = null;
            }
            else
            {
                RetireSlot(record.PreviousInstallation);
                record.PreviousInstallation = record.ActiveInstallation;
            }

            record.ActiveInstallation = slot;
        }

        State.RetiredDirectories.Remove(slot.RelativeDirectory);
        State.RetiredDataModIds.Remove(modId);
        if (shouldSave)
        {
            CommitPendingChanges();
        }
    }

    private static void ApplySourceProvenance(
        ModStateRecord record,
        string sourceId,
        string? channel,
        string? pinnedVersion,
        string? localDirectoryPath,
        string? localDirectoryFingerprint
    )
    {
        var isSameSource = string.Equals(record.SourceId, sourceId, StringComparison.Ordinal);
        record.SourceId = sourceId;

        if (string.Equals(sourceId, ModStateRecord.LocalDirectorySourceId, StringComparison.Ordinal))
        {
            record.PreferredChannel = null;
            record.PinnedVersion = null;
            if (localDirectoryPath is not null)
            {
                record.LocalDirectoryPath = Path.GetFullPath(localDirectoryPath);
            }
            if (localDirectoryFingerprint is not null)
            {
                record.LocalDirectoryFingerprint = localDirectoryFingerprint;
            }
        }
        else if (string.Equals(sourceId, ModStateRecord.LocalZipSourceId, StringComparison.Ordinal))
        {
            record.PreferredChannel = null;
            record.PinnedVersion = null;
            record.LocalDirectoryPath = null;
            record.LocalDirectoryFingerprint = null;
        }
        else
        {
            if (isSameSource)
            {
                if (channel is not null) record.PreferredChannel = channel;
                if (pinnedVersion is not null) record.PinnedVersion = pinnedVersion;
            }
            else
            {
                record.PreferredChannel = channel;
                record.PinnedVersion = pinnedVersion;
            }

            record.LocalDirectoryPath = null;
            record.LocalDirectoryFingerprint = null;
        }
    }

    /// <summary>
    /// Atomically persists all staged state mutations and retirement intent, then idempotently sweeps
    /// unreferenced retired directories and persists cleanup progress.
    /// </summary>
    public void CommitPendingChanges(IReadOnlySet<string>? protectedDirectories = null)
    {
        Save();
        if (SweepRetiredDirectories(protectedDirectories) | SweepRetiredDataDirectories())
        {
            TrySaveCleanupProgress();
        }
    }

    /// <summary>
    /// Rolls back <paramref name="modId"/> to its <c>N=1</c> prior installation slot immediately or at next startup.
    /// </summary>
    public bool TryRollback(string modId, bool isRestartRequired = false)
    {
        if (!State.Mods.TryGetValue(modId, out var record) || record.PreviousInstallation is not { } previous)
        {
            return false;
        }

        if (!_packageStore.TryOpen(ResolveRelativePackagePath(previous.RelativeDirectory), out _))
        {
            RetireSlot(previous);
            record.PreviousInstallation = null;
            CommitPendingChanges();
            return false;
        }

        if (isRestartRequired)
        {
            if (record.PendingOperation?.TargetInstallation is { } previousPending)
            {
                RetireSlot(previousPending);
            }

            record.PendingOperation = new ModPendingOperation
            {
                Kind = ModPendingOperationKind.Update,
                TargetInstallation = previous,
                PreviousIsEnabled = record.PendingOperation?.PreviousIsEnabled ?? record.IsEnabled,
                IsRollback = true
            };
            record.PreviousInstallation = null;
        }
        else
        {
            if (record.PendingOperation?.TargetInstallation is { } previousPending)
            {
                RetireSlot(previousPending);
            }

            RetireSlot(record.ActiveInstallation);
            State.RetiredDirectories.Remove(previous.RelativeDirectory);
            record.ActiveInstallation = previous;
            record.PreviousInstallation = null;
            record.PendingOperation = null;
        }

        CommitPendingChanges();
        return true;
    }

    /// <summary>
    /// Records an uninstall immediately or queues it for next cold startup when active owners could not unload cleanly.
    /// </summary>
    public void RecordUninstall(string modId, bool isRestartRequired = false, bool shouldDeleteData = false, bool shouldSave = true)
    {
        if (!State.Mods.TryGetValue(modId, out var record)) return;

        if (isRestartRequired)
        {
            var previousIsEnabled = record.PendingOperation?.PreviousIsEnabled ?? record.IsEnabled;
            if (record.PendingOperation?.TargetInstallation is { } previousPending)
            {
                RetireSlot(previousPending);
            }

            record.IsEnabled = false;
            record.PendingOperation = new ModPendingOperation
            {
                Kind = ModPendingOperationKind.Uninstall,
                ShouldDeleteData = shouldDeleteData,
                PreviousIsEnabled = previousIsEnabled
            };
        }
        else
        {
            RetireSlot(record.ActiveInstallation);
            RetireSlot(record.PreviousInstallation);
            RetireSlot(record.PendingOperation?.TargetInstallation);

            if (shouldDeleteData)
            {
                RetireDataDirectory(modId);
            }

            State.Mods.Remove(modId);
        }

        if (shouldSave)
        {
            CommitPendingChanges();
        }
    }

    /// <summary>
    /// Cancels a pending restart-time update, rollback, or uninstall for <paramref name="modId"/>
    /// and restores pre-pending metadata before restart reconciliation runs.
    /// </summary>
    public bool TryCancelPendingOperation(string modId, bool shouldSave = true)
    {
        if (!State.Mods.TryGetValue(modId, out var record) || record.PendingOperation is not { } pending)
        {
            return false;
        }

        if (pending.Kind == ModPendingOperationKind.Update && pending.TargetInstallation is { } target)
        {
            if (pending.IsRollback && record.PreviousInstallation is null)
            {
                record.PreviousInstallation = target;
            }
            else
            {
                RetireSlot(target);
            }
        }

        if (pending.PreviousIsEnabled is { } previousEnabled)
        {
            record.IsEnabled = previousEnabled;
        }

        record.PendingOperation = null;

        if (shouldSave)
        {
            CommitPendingChanges();
        }

        return true;
    }

    /// <summary>
    /// Returns default-enabled mods listed in <paramref name="index"/> that have never been processed before,
    /// recording them so user opt-outs are never overridden on subsequent launches.
    /// </summary>
    public IReadOnlyList<string> ClaimDefaultEnabledMods(ModIndex index)
    {
        var claimed = new List<string>();
        foreach (var entry in index.Mods)
        {
            if (entry.IsDefaultEnabled && State.SeenDefaultModIds.Add(entry.Id))
            {
                claimed.Add(entry.Id);
            }
        }

        if (claimed.Count > 0)
        {
            Save();
        }

        return claimed;
    }

    /// <summary>
    /// Determines whether explicit EULA/license confirmation is still required for the supplied license declaration.
    /// </summary>
    public static bool RequiresLicenseAcceptance(
        ModStateRecord? record,
        string? spdx,
        bool isAcceptanceRequired,
        string? licenseTextSha256 = null
    )
    {
        if (!isAcceptanceRequired || string.IsNullOrWhiteSpace(spdx)) return false;

        if (record?.AcceptedLicense is not { } accepted) return true;

        if (!string.Equals(accepted.Spdx, spdx, StringComparison.Ordinal)) return true;

        if (licenseTextSha256 is not null &&
            !string.Equals(accepted.TextSha256, licenseTextSha256, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Records explicit user acceptance of a mod's license terms.
    /// </summary>
    public void RecordLicenseAcceptance(
        string modId,
        string spdx,
        string? licenseTextSha256 = null,
        long? acceptedAtUnixSeconds = null,
        bool shouldSave = true
    )
    {
        if (!State.Mods.TryGetValue(modId, out var record)) return;

        record.AcceptedLicense = new ModAcceptedLicense
        {
            Spdx = spdx,
            TextSha256 = licenseTextSha256,
            AcceptedAtUnixSeconds = acceptedAtUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        if (shouldSave)
        {
            Save();
        }
    }

    private ModInstallationSlot CreateSlot(ModInstallation installation)
    {
        var relative = Path.GetRelativePath(_packageStore.RootDirectory, installation.Directory).Replace('\\', '/');
        return new ModInstallationSlot
        {
            InstallationId = installation.InstallationId,
            Version = installation.Manifest.Version,
            RelativeDirectory = relative,
            Sha256 = installation.PackageSha256
        };
    }

    private string ResolveRelativePackagePath(string relativeDirectory)
    {
        PackagePath.ValidateRelative(relativeDirectory);
        return Path.GetFullPath(Path.Combine(_packageStore.RootDirectory, relativeDirectory.Replace('/', Path.DirectorySeparatorChar)));
    }

    private HashSet<string> CollectReferencedDirectories()
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in State.Mods.Values)
        {
            if (record.ActiveInstallation is { RelativeDirectory.Length: > 0 } active)
            {
                referenced.Add(active.RelativeDirectory);
            }

            if (record.PreviousInstallation is { RelativeDirectory.Length: > 0 } previous)
            {
                referenced.Add(previous.RelativeDirectory);
            }

            if (record.PendingOperation?.TargetInstallation is { RelativeDirectory.Length: > 0 } target)
            {
                referenced.Add(target.RelativeDirectory);
            }
        }

        return referenced;
    }

    private void RetireSlot(ModInstallationSlot? slot)
    {
        if (slot is null) return;

        State.RetiredDirectories.Add(slot.RelativeDirectory);
    }

    private bool SweepRetiredDirectories(IReadOnlySet<string>? protectedDirectories = null)
    {
        if (State.RetiredDirectories.Count == 0) return false;

        var referenced = CollectReferencedDirectories();
        var didChange = false;
        foreach (var relativeDirectory in State.RetiredDirectories.ToArray())
        {
            if (referenced.Contains(relativeDirectory))
            {
                State.RetiredDirectories.Remove(relativeDirectory);
                didChange = true;
                continue;
            }

            if (protectedDirectories is not null && protectedDirectories.Contains(relativeDirectory))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = ResolveRelativePackagePath(relativeDirectory);
            }
            catch (ModValidationException)
            {
                State.RetiredDirectories.Remove(relativeDirectory);
                didChange = true;
                continue;
            }

            if (_packageStore.TryRemoveDirectory(fullPath))
            {
                State.RetiredDirectories.Remove(relativeDirectory);
                didChange = true;
            }
        }

        return didChange;
    }

    private void RetireDataDirectory(string modId)
    {
        if (!ModValidationRules.IsValidIdentifier(modId)) return;

        State.RetiredDataModIds.Add(modId);
    }

    private bool SweepRetiredDataDirectories()
    {
        if (State.RetiredDataModIds.Count == 0) return false;

        var didChange = false;
        foreach (var modId in State.RetiredDataModIds.ToArray())
        {
            if (State.Mods.ContainsKey(modId) || !ModValidationRules.IsValidIdentifier(modId))
            {
                State.RetiredDataModIds.Remove(modId);
                didChange = true;
                continue;
            }

            if (TryDeleteDataDirectory(modId))
            {
                State.RetiredDataModIds.Remove(modId);
                didChange = true;
            }
        }

        return didChange;
    }

    private bool TryDeleteDataDirectory(string modId)
    {
        if (!ModValidationRules.IsValidIdentifier(modId)) return true;

        var path = Path.Combine(_packageStore.DataDirectory, modId);
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            _onModDataDeleted?.Invoke(modId);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
