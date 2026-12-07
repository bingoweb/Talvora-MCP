using System.IO;
using System.Text;
using System.Text.Json;
using Talvora.Shared;

namespace Talvora.Tray;

internal enum GiteaAdoptionKeyState { SharedMissing, Equal, Different }
internal sealed record GiteaAdoptionFacts(
    bool JournalUnfinished, bool MarkerExists, bool NewConfigValid, bool OldConfigExists,
    bool ReferenceConfigExists, GiteaAdoptionKeyState KeyState, bool LocalChainHealthy);
internal enum GiteaAdoptionStep
{
    RecoverFirst, Done, FinishRemoval, NotApplicable, DeferNoReference,
    AbortKeyDiffers, DeferLocalChain, Adopt
}
internal enum GiteaAdoptionResult
{
    NothingToDo, Adopted, Deferred, RolledBack, AbortedKeyDiffers, AbortedUnrecognisedTask
}

internal static partial class ManagedMcpTunnelProvisioningService
{
    internal static GiteaAdoptionStep PlanGiteaAdoption(GiteaAdoptionFacts facts) =>
        facts switch
        {
            { JournalUnfinished: true } => GiteaAdoptionStep.RecoverFirst,
            { MarkerExists: true, NewConfigValid: true } => GiteaAdoptionStep.Done,
            { NewConfigValid: true } => GiteaAdoptionStep.FinishRemoval,
            { OldConfigExists: false } => GiteaAdoptionStep.NotApplicable,
            { ReferenceConfigExists: false } => GiteaAdoptionStep.DeferNoReference,
            { KeyState: GiteaAdoptionKeyState.Different } => GiteaAdoptionStep.AbortKeyDiffers,
            { LocalChainHealthy: false } => GiteaAdoptionStep.DeferLocalChain,
            _ => GiteaAdoptionStep.Adopt,
        };

    private sealed record GiteaAdoptionJournal(
        int SchemaVersion, string Phase, bool TaskWasPresent, bool TaskWasOwned, DateTimeOffset UpdatedAtUtc);

    private sealed record GiteaLegacyTaskFacts(bool TaskWasPresent, bool TaskWasOwned);

    internal static async Task<GiteaAdoptionResult> AdoptLegacyGiteaTunnelAsync(CancellationToken cancellationToken)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var legacyRoot = Path.Combine(localAppData, "Gitea", "McpTunnel");
        var legacyPath = Path.Combine(legacyRoot, "business.json");
        var legacyClientPath = Path.Combine(legacyRoot, "bin", "tunnel-client.exe");
        var newRoot = Path.Combine(localAppData, "Talvora", "TunnelClient");
        var newPath = Path.Combine(newRoot, "gitea-business.json");
        var journalPath = newPath + ".adoption.pending.json";
        var markerPath = Path.Combine(localAppData, "Talvora", "Migrations", "gitea-tunnel-adopted-v1.json");
        var referencePath = Path.Combine(newRoot, "dev-business.json");
        if (!File.Exists(referencePath))
            referencePath = Path.Combine(newRoot, "admin-business.json");

        GiteaAdoptionJournal? journal = null;
        if (File.Exists(journalPath))
        {
            try
            {
                journal = await JsonFileStore.ReadBoundedAsync<GiteaAdoptionJournal>(
                    journalPath, MaximumTunnelMetadataJsonBytes, ConfigJsonOptions, cancellationToken);
                if (journal is not { SchemaVersion: 1, Phase: "prepared" or "candidate-configured" or "committed" })
                    return DeferGiteaAdoption("The adoption journal is invalid.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                return DeferGiteaAdoption("The adoption journal could not be read.");
            }
        }

        var newConfig = TryLoadGiteaAdoptionConfig(newPath);
        var newValid = newConfig is not null &&
            string.Equals(newConfig.StateRoot, Path.Combine(newRoot, "state"), StringComparison.OrdinalIgnoreCase);
        var facts = new GiteaAdoptionFacts(
            journal is { Phase: not "committed" }, File.Exists(markerPath), newValid,
            File.Exists(legacyPath), File.Exists(referencePath), GiteaAdoptionKeyState.Equal, true);

        switch (PlanGiteaAdoption(facts))
        {
            case GiteaAdoptionStep.RecoverFirst:
                return await RollBackGiteaAdoptionAsync(legacyPath, legacyClientPath, newPath, journalPath);
            case GiteaAdoptionStep.Done:
                if (journal is { Phase: "committed" })
                    File.Delete(journalPath);
                return GiteaAdoptionResult.NothingToDo;
            case GiteaAdoptionStep.FinishRemoval:
                return await FinishGiteaAdoptionAsync(journal, legacyRoot, legacyClientPath,
                    journalPath, markerPath, cancellationToken);
            case GiteaAdoptionStep.NotApplicable:
                return GiteaAdoptionResult.NothingToDo;
            case GiteaAdoptionStep.DeferNoReference:
                return DeferGiteaAdoption("No Dev or Admin reference configuration exists.");
        }

        var legacyConfig = TryLoadGiteaAdoptionConfig(legacyPath);
        if (legacyConfig is null)
            return DeferGiteaAdoption("The legacy Gitea configuration is invalid.");

        BusinessConfig reference;
        try
        {
            reference = LoadBusinessConfig(referencePath);
            if (string.IsNullOrWhiteSpace(reference.TunnelClientVersion))
                return DeferGiteaAdoption("The reference tunnel-client version is missing.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        {
            return DeferGiteaAdoption("The reference configuration is invalid.");
        }

        var sharedKeyPath = GetRuntimeCredentialPath(newPath);
        string? legacyKey = null;
        var sharedKeyCreated = false;
        try
        {
            legacyKey = DpapiSecretStore.ReadString(GetRuntimeCredentialPath(legacyPath), "tunnel Runtime API key");
            var keyState = !DpapiSecretStore.Exists(sharedKeyPath)
                ? GiteaAdoptionKeyState.SharedMissing
                : string.Equals(legacyKey, DpapiSecretStore.ReadString(sharedKeyPath, "tunnel Runtime API key"),
                    StringComparison.Ordinal)
                    ? GiteaAdoptionKeyState.Equal : GiteaAdoptionKeyState.Different;
            if (keyState == GiteaAdoptionKeyState.Different)
                return GiteaAdoptionResult.AbortedKeyDiffers;

            var localHealthy = await GiteaTrayClient.IsLocalChainHealthyAsync(cancellationToken);
            var step = PlanGiteaAdoption(facts with { KeyState = keyState, LocalChainHealthy = localHealthy });
            if (step == GiteaAdoptionStep.DeferLocalChain)
                return DeferGiteaAdoption("The local Gitea chain is not ready.");
            if (step != GiteaAdoptionStep.Adopt)
                return DeferGiteaAdoption("The adoption prerequisites changed.");

            if (keyState == GiteaAdoptionKeyState.SharedMissing)
            {
                DpapiSecretStore.WriteString(sharedKeyPath, legacyKey);
                sharedKeyCreated = true;
            }

            journal = new GiteaAdoptionJournal(1, "prepared", false, false, DateTimeOffset.UtcNow);
            await WriteGiteaAdoptionJournalAsync(journalPath, journal);
            try
            {
                var stopped = await RunGiteaLegacyTaskOperationAsync(
                    "legacy-tunnel-stop", legacyClientPath, cancellationToken);
                journal = journal with
                {
                    TaskWasPresent = stopped.TaskWasPresent,
                    TaskWasOwned = stopped.TaskWasOwned,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };
                await WriteGiteaAdoptionJournalAsync(journalPath, journal);
                var candidate = legacyConfig with
                {
                    TunnelClient = reference.TunnelClient,
                    TunnelClientVersion = reference.TunnelClientVersion,
                    StateRoot = Path.Combine(newRoot, "state"),
                    UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                };
                WriteBusinessConfig(newPath, candidate);
                var registration = new GiteaManagedMcpRecoveryDiscovery().Discover()
                    ?? throw new InvalidOperationException("Gitea yönetim kaydı bulunamadı.");
                journal = journal with { Phase = "candidate-configured", UpdatedAtUtc = DateTimeOffset.UtcNow };
                await WriteGiteaAdoptionJournalAsync(journalPath, journal);
                await ConnectExistingWithConfigAsync(registration, newPath, candidate, cancellationToken);
                journal = journal with { Phase = "committed", UpdatedAtUtc = DateTimeOffset.UtcNow };
                await WriteGiteaAdoptionJournalAsync(journalPath, journal);
            }
            catch (GiteaLegacyTaskUnrecognisedException)
            {
                // The broker checks ownership before it changes the task or stops a process.
                if (sharedKeyCreated && DpapiSecretStore.Exists(sharedKeyPath) &&
                    string.Equals(legacyKey, DpapiSecretStore.ReadString(sharedKeyPath, "tunnel Runtime API key"),
                        StringComparison.Ordinal))
                    File.Delete(sharedKeyPath);
                File.Delete(journalPath);
                return GiteaAdoptionResult.AbortedUnrecognisedTask;
            }
            catch (Exception)
            {
                return await RollBackGiteaAdoptionAsync(legacyPath, legacyClientPath, newPath, journalPath);
            }

            return await FinishGiteaAdoptionAsync(journal, legacyRoot, legacyClientPath,
                journalPath, markerPath, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Never log credential values or exceptions from credential operations.
            return DeferGiteaAdoption("A Gitea adoption prerequisite could not be read or persisted.");
        }
        finally
        {
            legacyKey = null;
        }
    }

    private static BusinessConfig? TryLoadGiteaAdoptionConfig(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            var config = LoadBusinessConfig(path);
            return string.Equals(config.Alias, "gitea-business", StringComparison.Ordinal) &&
                string.Equals(config.McpUrl, "http://127.0.0.1:8081/mcp", StringComparison.Ordinal)
                ? config : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task WriteGiteaAdoptionJournalAsync(string path, GiteaAdoptionJournal journal) =>
        _ = await AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(journal, ConfigJsonOptions),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), createBackup: false, CancellationToken.None);

    private static async Task<GiteaLegacyTaskFacts> RunGiteaLegacyTaskOperationAsync(
        string operation, string legacyClientPath, CancellationToken cancellationToken)
    {
        var output = await GiteaTrayClient.RunPrivilegedScriptAsync(
            GiteaTrayClient.BuildLegacyTunnelScript(operation, legacyClientPath), cancellationToken);
        return JsonSerializer.Deserialize<GiteaLegacyTaskFacts>(output, ConfigJsonOptions)
            ?? throw new InvalidOperationException("Gitea eski tünel görevinin durumu okunamadı.");
    }

    private static async Task<GiteaAdoptionResult> FinishGiteaAdoptionAsync(
        GiteaAdoptionJournal? journal, string legacyRoot, string legacyClientPath, string journalPath,
        string markerPath, CancellationToken cancellationToken)
    {
        try
        {
            var removed = await RunGiteaLegacyTaskOperationAsync(
                "legacy-tunnel-remove", legacyClientPath, cancellationToken);
            var marker = new
            {
                SchemaVersion = 1,
                Migration = "gitea-tunnel-adopted-v1",
                CompletedAtUtc = DateTimeOffset.UtcNow,
                LegacyRoot = legacyRoot,
                TaskName = "Gitea MCP Tunnel",
                TaskWasPresent = journal?.TaskWasPresent ?? removed.TaskWasPresent,
                TaskWasOwned = journal?.TaskWasOwned ?? removed.TaskWasOwned,
                TaskPreservedBecauseUnowned = false,
                LocalTunnelStateRemoved = false,
            };
            _ = await AtomicFile.WriteAllTextAsync(markerPath, JsonSerializer.Serialize(marker, ConfigJsonOptions),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), createBackup: false, cancellationToken);
            File.Delete(journalPath);
            return GiteaAdoptionResult.Adopted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return DeferGiteaAdoption("The new tunnel is retained; legacy task removal will be retried.");
        }
    }

    private static async Task<GiteaAdoptionResult> RollBackGiteaAdoptionAsync(
        string legacyPath, string legacyClientPath, string newPath, string journalPath)
    {
        try
        {
            if (File.Exists(newPath))
            {
                var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
                if (registration is not null)
                {
                    try
                    {
                        await DisconnectExistingAsync(registration, CancellationToken.None);
                    }
                    catch (Exception)
                    {
                        TrayLog.Write("The Gitea candidate tunnel stop returned an error during rollback.");
                    }
                }
                File.Delete(newPath);
            }

            await RunGiteaLegacyTaskOperationAsync("legacy-tunnel-restore", legacyClientPath, CancellationToken.None);
            var oldConfig = LoadBusinessConfig(legacyPath);
            var healthFile = Path.Combine(oldConfig.StateRoot, "health", oldConfig.Alias + ".url");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (File.Exists(healthFile) &&
                    (await GiteaTrayClient.GetStatusAsync(CancellationToken.None)).State == GiteaConnectionState.Running)
                {
                    File.Delete(journalPath);
                    return GiteaAdoptionResult.RolledBack;
                }
                await Task.Delay(500);
            }
            return DeferGiteaAdoption("Legacy tunnel readiness was not restored within 90 seconds; the journal is retained.");
        }
        catch (Exception)
        {
            return DeferGiteaAdoption("Legacy tunnel restoration failed; the journal is retained.");
        }
    }

    private static GiteaAdoptionResult DeferGiteaAdoption(string reason)
    {
        TrayLog.Write($"Gitea tunnel adoption deferred: {reason}");
        return GiteaAdoptionResult.Deferred;
    }
}
