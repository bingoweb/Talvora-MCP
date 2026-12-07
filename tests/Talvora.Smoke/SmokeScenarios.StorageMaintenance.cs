using System.Globalization;
using Talvora.Shared;

internal static partial class SmokeScenarios
{
    internal static async Task RunStorageMaintenanceAsync()
    {
        var fixtureRoot = Path.Combine(Path.GetTempPath(),
            "TalvoraStorageBehavior-" + Guid.NewGuid().ToString("N"));
        var now = TimeProvider.System.GetUtcNow();
        var cutoff = now.AddDays(-7);
        var old = now.UtcDateTime.AddDays(-10);

        try
        {
            var structuralRoot = Path.Combine(fixtureRoot, "Structural");
            var oldStructural = Path.Combine(structuralRoot, Guid.NewGuid().ToString("N"));
            var newStructural = Path.Combine(structuralRoot, Guid.NewGuid().ToString("N"));
            var foreignStructural = Path.Combine(structuralRoot, "not-a-guid");
            foreach (var path in new[] { oldStructural, newStructural, foreignStructural })
            {
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "payload.txt"), path);
            }
            foreach (var path in new[] { oldStructural, foreignStructural })
            {
                File.SetLastWriteTimeUtc(Path.Combine(path, "payload.txt"), old);
                Directory.SetLastWriteTimeUtc(path, old);
            }
            var structuralResult = TalvoraOwnedTempCleanup.CleanupGuidDirectories(
                structuralRoot, cutoff, CancellationToken.None);
            if (structuralResult.DeletedEntries != 1 ||
                Directory.Exists(oldStructural) ||
                !Directory.Exists(newStructural) ||
                !Directory.Exists(foreignStructural))
            {
                throw new InvalidOperationException("Structural child-level retention contract failed.");
            }

            var semanticRoot = Path.Combine(fixtureRoot, "semantic-worker");
            Directory.CreateDirectory(semanticRoot);
            var oldSemantic = Path.Combine(semanticRoot, Guid.NewGuid().ToString("N") + ".json");
            var newSemantic = Path.Combine(semanticRoot, Guid.NewGuid().ToString("N") + ".json");
            var foreignSemantic = Path.Combine(semanticRoot, "notes.json");
            foreach (var path in new[] { oldSemantic, newSemantic, foreignSemantic })
            {
                File.WriteAllText(path, "{}");
            }
            foreach (var path in new[] { oldSemantic, foreignSemantic })
            {
                File.SetLastWriteTimeUtc(path, old);
            }
            var semanticResult = TalvoraOwnedTempCleanup.CleanupGuidJsonFiles(
                semanticRoot, cutoff, CancellationToken.None);
            if (semanticResult.DeletedEntries != 1 ||
                File.Exists(oldSemantic) ||
                !File.Exists(newSemantic) ||
                !File.Exists(foreignSemantic))
            {
                throw new InvalidOperationException("Semantic-worker child-level retention contract failed.");
            }

            var prefixRoot = Path.Combine(fixtureRoot, "PrefixSafety");
            Directory.CreateDirectory(prefixRoot);
            var userNamedFile = Path.Combine(prefixRoot, "TalvoraBugReport.txt");
            var managedDelimited = Path.Combine(prefixRoot, "TalvoraBug-" + Guid.NewGuid().ToString("N"));
            var managedGuidSuffix = Path.Combine(prefixRoot, "TalvoraReparse" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(userNamedFile, "user-data");
            Directory.CreateDirectory(managedDelimited);
            Directory.CreateDirectory(managedGuidSuffix);
            File.SetLastWriteTimeUtc(userNamedFile, old);
            Directory.SetLastWriteTimeUtc(managedDelimited, old);
            Directory.SetLastWriteTimeUtc(managedGuidSuffix, old);
            var prefixResult = TalvoraOwnedTempCleanup.CleanupTopLevel(
                prefixRoot, cutoff, TalvoraOwnedTempCleanup.DefaultPrefixes,
                TalvoraOwnedTempCleanup.DefaultExactNames, CancellationToken.None);
            if (prefixResult.DeletedEntries != 2 ||
                !File.Exists(userNamedFile) ||
                Directory.Exists(managedDelimited) ||
                Directory.Exists(managedGuidSuffix))
            {
                throw new InvalidOperationException(
                    "Legacy prefix matching must preserve unrelated names while retaining delimiter/GUID-shaped Talvora cleanup.");
            }

            var ownershipRoot = Path.Combine(fixtureRoot, "Ownership");
            var ownedCandidate = Path.Combine(ownershipRoot, "Owned-candidate");
            Directory.CreateDirectory(ownedCandidate);
            var systemFile = Path.Combine(ownedCandidate, "system.txt");
            var foreignFile = Path.Combine(ownedCandidate, "foreign.txt");
            File.WriteAllText(systemFile, "system");
            File.WriteAllText(foreignFile, "foreign");
            foreach (var path in new[] { systemFile, foreignFile })
            {
                File.SetLastWriteTimeUtc(path, old);
            }
            Directory.SetLastWriteTimeUtc(ownedCandidate, old);
            var ownershipResult = TalvoraOwnedTempCleanup.CleanupTopLevel(
                ownershipRoot, cutoff, ["Owned-"], [], CancellationToken.None,
                static _ => true,
                static path => !string.Equals(Path.GetFileName(path), "foreign.txt",
                    StringComparison.OrdinalIgnoreCase));
            if (ownershipResult.DeletedEntries != 0 ||
                !Directory.Exists(ownedCandidate) ||
                !File.Exists(foreignFile))
            {
                throw new InvalidOperationException("Descendant ownership fail-closed contract failed.");
            }

            var raceRoot = Path.Combine(fixtureRoot, "OwnershipRace");
            var raceCandidate = Path.Combine(raceRoot, "Owned-race");
            Directory.CreateDirectory(raceCandidate);
            var raceForeign = Path.Combine(raceCandidate, "race-foreign.txt");
            File.WriteAllText(raceForeign, "foreign");
            File.SetLastWriteTimeUtc(raceForeign, old);
            Directory.SetLastWriteTimeUtc(raceCandidate, old);
            var foreignCalls = 0;
            var raceResult = TalvoraOwnedTempCleanup.CleanupTopLevel(
                raceRoot, cutoff, ["Owned-"], [], CancellationToken.None,
                static _ => true,
                path => !string.Equals(Path.GetFileName(path), "race-foreign.txt",
                    StringComparison.OrdinalIgnoreCase) || ++foreignCalls == 1);
            if (raceResult.DeletedEntries != 0 ||
                foreignCalls < 2 ||
                !File.Exists(raceForeign))
            {
                throw new InvalidOperationException("Deletion-time descendant safety revalidation contract failed.");
            }

            var freshRaceRoot = Path.Combine(fixtureRoot, "FreshnessRace");
            var freshRaceCandidate = Path.Combine(freshRaceRoot, "Owned-fresh-race");
            Directory.CreateDirectory(freshRaceCandidate);
            var freshRaceOld = Path.Combine(freshRaceCandidate, "old.txt");
            File.WriteAllText(freshRaceOld, "old");
            File.SetLastWriteTimeUtc(freshRaceOld, old);
            Directory.SetLastWriteTimeUtc(freshRaceCandidate, old);
            var freshRootCalls = 0;
            var injected = false;
            var freshFile = Path.Combine(freshRaceCandidate, "fresh.txt");
            var freshRaceResult = TalvoraOwnedTempCleanup.CleanupTopLevel(
                freshRaceRoot, cutoff, ["Owned-"], [], CancellationToken.None,
                static _ => true,
                path =>
                {
                    if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(freshRaceCandidate),
                            StringComparison.OrdinalIgnoreCase) && ++freshRootCalls == 2)
                    {
                        File.WriteAllText(freshFile, "fresh");
                        injected = true;
                    }
                    return true;
                });
            if (!injected ||
                freshRaceResult.DeletedEntries != 0 ||
                !File.Exists(freshFile))
            {
                throw new InvalidOperationException(
                    "Deletion-time freshness revalidation must preserve a candidate that becomes active after the stale scan.");
            }

            var junctionHolder = Path.Combine(fixtureRoot, "JunctionHolder");
            var junctionOutside = Path.Combine(fixtureRoot, "JunctionOutside");
            var junctionRoot = Path.Combine(junctionHolder, "versions");
            var junctionVictim = Path.Combine(junctionOutside, "old-version");
            Directory.CreateDirectory(junctionHolder);
            Directory.CreateDirectory(junctionVictim);
            var junctionFile = Path.Combine(junctionVictim, "payload.txt");
            File.WriteAllText(junctionFile, "outside");
            File.SetLastWriteTimeUtc(junctionFile, old);
            Directory.SetLastWriteTimeUtc(junctionVictim, old);
            var mklink = await ProcessRunner.RunAsync("cmd.exe", junctionHolder,
                ["/d", "/c", "mklink", "/J", junctionRoot, junctionOutside],
                timeoutSeconds: 30);
            if (mklink.ExitCode != 0 || mklink.TimedOut)
            {
                throw new InvalidOperationException("Junction fixture creation failed.");
            }
            try
            {
                var junctionDeleted = TalvoraOwnedTempCleanup.TryDeleteStaleEntry(
                    junctionRoot, Path.Combine(junctionRoot, "old-version"), cutoff, out _);
                if (junctionDeleted ||
                    !Directory.Exists(junctionVictim) ||
                    TalvoraOwnedTempCleanup.IsDirectoryPathReparseSafe(junctionRoot, junctionRoot))
                {
                    throw new InvalidOperationException(
                        "Cleanup must refuse a reparse allowed root and preserve the outside target.");
                }
            }
            finally
            {
                if (Directory.Exists(junctionRoot))
                {
                    Directory.Delete(junctionRoot);
                }
            }

            var cancelRoot = Path.Combine(fixtureRoot, "Cancellation");
            var cancelCandidate = Path.Combine(cancelRoot, "Owned-cancel");
            Directory.CreateDirectory(cancelCandidate);
            var cancelFile = Path.Combine(cancelCandidate, "payload.txt");
            File.WriteAllText(cancelFile, "payload");
            File.SetLastWriteTimeUtc(cancelFile, old);
            Directory.SetLastWriteTimeUtc(cancelCandidate, old);
            using (var cts = new CancellationTokenSource())
            {
                var cancelRootCalls = 0;
                var cancelThrown = false;
                try
                {
                    _ = TalvoraOwnedTempCleanup.TryDeleteStaleEntry(
                        cancelRoot, cancelCandidate, cutoff, out _, cts.Token,
                        path =>
                        {
                            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(cancelCandidate),
                                    StringComparison.OrdinalIgnoreCase) && ++cancelRootCalls == 2)
                            {
                                cts.Cancel();
                            }
                            return true;
                        });
                }
                catch (OperationCanceledException)
                {
                    cancelThrown = true;
                }
                if (!cancelThrown || !File.Exists(cancelFile))
                {
                    throw new InvalidOperationException(
                        "Deletion cancellation must stop recursive cleanup before removing the next entry.");
                }
            }

            var partialRoot = Path.Combine(fixtureRoot, "PartialCancellation");
            var partialCandidate = Path.Combine(partialRoot, "Owned-partial");
            Directory.CreateDirectory(partialCandidate);
            for (var i = 1; i <= 32; i++)
            {
                var path = Path.Combine(partialCandidate, i.ToString("D2", CultureInfo.InvariantCulture) + ".tmp");
                File.WriteAllText(path, "payload");
                File.SetLastWriteTimeUtc(path, old);
            }
            Directory.SetLastWriteTimeUtc(partialCandidate, old);
            using (var partialCts = new CancellationTokenSource())
            {
                var partialRootCalls = 0;
                var deleteEntryCalls = 0;
                var inDelete = false;
                var partialThrown = false;
                try
                {
                    _ = TalvoraOwnedTempCleanup.TryDeleteStaleEntry(
                        partialRoot, partialCandidate, cutoff, out _, partialCts.Token,
                        path =>
                        {
                            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(partialCandidate),
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                if (++partialRootCalls == 2)
                                {
                                    inDelete = true;
                                }
                                return true;
                            }
                            if (inDelete && ++deleteEntryCalls == 10)
                            {
                                partialCts.Cancel();
                            }
                            return true;
                        });
                }
                catch (OperationCanceledException)
                {
                    partialThrown = true;
                }
                var remaining = Directory.GetFiles(partialCandidate).Length;
                var retainedTimestamp = Directory.GetLastWriteTimeUtc(partialCandidate);
                if (!partialThrown || remaining <= 0 ||
                    Math.Abs((retainedTimestamp - old).TotalSeconds) > 2)
                {
                    throw new InvalidOperationException(
                        "Partial cancellation must preserve the stale directory age so the next maintenance pass can resume cleanup.");
                }
            }

            var boundedJsonPath = Path.Combine(fixtureRoot, "oversized.json");
            File.WriteAllBytes(boundedJsonPath, new byte[65]);
            var oversizedRejected = false;
            try
            {
                _ = JsonFileStore.ReadBounded<object>(boundedJsonPath, 64);
            }
            catch (InvalidDataException)
            {
                oversizedRejected = true;
            }
            if (!oversizedRejected)
            {
                throw new InvalidOperationException(
                    "Bounded JSON reader must reject a snapshot larger than its byte ceiling before deserialization.");
            }

            var boundedTextPath = Path.Combine(fixtureRoot, "oversized.txt");
            File.WriteAllBytes(boundedTextPath, new byte[65]);
            var boundedTextRejected = false;
            try
            {
                _ = await TextFileStore.ReadBoundedAsync(boundedTextPath, 64, CancellationToken.None);
            }
            catch (InvalidDataException)
            {
                boundedTextRejected = true;
            }
            if (!boundedTextRejected)
            {
                throw new InvalidOperationException(
                    "Bounded text reader must reject a snapshot larger than its byte ceiling before text allocation.");
            }

            Console.WriteLine("STORAGE_MAINTENANCE_GREEN");
        }
        finally
        {
            if (Directory.Exists(fixtureRoot))
            {
                Directory.Delete(fixtureRoot, recursive: true);
            }
        }
    }
}
