using Talvora.Shared;
using Talvora.Tray;

internal static partial class Program
{
    private static void AssertD118PenpotRetired()
    {
        var core = new ManagedMcpRegistration
        {
            Id = "talvora",
            DisplayName = "Talvora",
            Description = "Core",
            Endpoint = "http://127.0.0.1:7676/mcp",
        };
        var existing = new ManagedMcpRegistryDocument
        {
            Mcps =
            [
                core,
                new ManagedMcpRegistration
                {
                    Id = "penpot",
                    DisplayName = "Penpot",
                    Description = "Retired design integration",
                    Endpoint = "http://127.0.0.1:4401/mcp",
                    AutoStart = false,
                },
            ],
        };

        var merged = ManagedMcpRegistryCoordinator.MergeDiscovered(existing, [core]);
        if (!merged.Select(entry => entry.Id).SequenceEqual(["talvora"]))
            throw new InvalidOperationException("D118: a retired Penpot registration survived discovery.");

        Console.WriteLine("D118_PENPOT_RETIRED_GREEN");
    }
}
