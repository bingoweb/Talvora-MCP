using Talvora.Tray;

internal static partial class Program
{
    private static void AssertD116GiteaAdoptionPlan()
    {
        var baseline = new GiteaAdoptionFacts(false, false, false, true, true,
            GiteaAdoptionKeyState.Equal, true);
        (GiteaAdoptionFacts Facts, GiteaAdoptionStep Expected)[] cases =
        [
            (baseline with { JournalUnfinished = true }, GiteaAdoptionStep.RecoverFirst),
            (baseline with { MarkerExists = true, NewConfigValid = true }, GiteaAdoptionStep.Done),
            (baseline with { NewConfigValid = true }, GiteaAdoptionStep.FinishRemoval),
            (baseline with { OldConfigExists = false }, GiteaAdoptionStep.NotApplicable),
            (baseline with { ReferenceConfigExists = false }, GiteaAdoptionStep.DeferNoReference),
            (baseline with { KeyState = GiteaAdoptionKeyState.Different }, GiteaAdoptionStep.AbortKeyDiffers),
            (baseline with { LocalChainHealthy = false }, GiteaAdoptionStep.DeferLocalChain),
            (baseline with { KeyState = GiteaAdoptionKeyState.SharedMissing }, GiteaAdoptionStep.Adopt),
            (baseline with { JournalUnfinished = true, NewConfigValid = true }, GiteaAdoptionStep.RecoverFirst),
            (baseline with { MarkerExists = true }, GiteaAdoptionStep.Adopt),
            (baseline with { LocalChainHealthy = false, KeyState = GiteaAdoptionKeyState.Different },
                GiteaAdoptionStep.AbortKeyDiffers),
        ];
        foreach (var (facts, expected) in cases)
        {
            var actual = ManagedMcpTunnelProvisioningService.PlanGiteaAdoption(facts);
            if (actual != expected)
                throw new InvalidOperationException($"D116: {facts} expected {expected}, got {actual}.");
        }
    }

    private static void AssertD116GiteaDiscoveryPrefersTalvoraConfig()
    {
        var root = Path.Combine(Path.GetTempPath(), "talvora-d116-" + Guid.NewGuid().ToString("N"));
        var oldPath = Path.Combine(root, "Gitea", "McpTunnel", "business.json");
        var newPath = Path.Combine(root, "Talvora", "TunnelClient", "gitea-business.json");
        var discovery = new GiteaManagedMcpRecoveryDiscovery();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
            if (discovery.Discover(root)?.Tunnel?.ConfigPath == oldPath)
                throw new InvalidOperationException("D116: nonexistent legacy config was preferred.");
            File.WriteAllText(oldPath, "{}");
            if (discovery.Discover(root)?.Tunnel?.ConfigPath != oldPath)
                throw new InvalidOperationException("D116: legacy config was not discovered.");
            File.WriteAllText(newPath, "{}");
            var adopted = discovery.Discover(root);
            if (adopted?.Tunnel?.ConfigPath != newPath ||
                adopted.Components.Single(item => item.Id == "tunnel").Kind != "tunnel")
                throw new InvalidOperationException("D116: adopted config was not preferred.");
            File.Delete(oldPath);
            if (discovery.Discover(root)?.Tunnel?.ConfigPath != newPath)
                throw new InvalidOperationException("D116: adopted-only config was not discovered.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("D116_GITEA_ADOPTION_GREEN");
    }
}
