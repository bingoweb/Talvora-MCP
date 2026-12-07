using ModelContextProtocol.Client;
using Talvora.Shared;
using static SmokeSupport;

try
{
if (args.Length >= 1 && args[0] == "--knowledge-s6-live")
{
    await SmokeScenarios.RunKnowledgeS6LiveAsync(
        args.Length > 1 ? args[1] : "http://127.0.0.1:7676/mcp");
    return;
}

if (args.Length == 1 && args[0] == "--loopback-policy-live")
{
    await SmokeScenarios.RunLoopbackHostOriginLiveAsync();
    Console.WriteLine("TALVORA LOOPBACK SECURITY GREEN");
    return;
}

if (args.Length >= 1 && args[0] == "--lean-defaults-live")
{
    await SmokeScenarios.RunLeanDefaultsLiveAsync(
        args.Length > 1 ? args[1] : Directory.GetCurrentDirectory());
    Console.WriteLine("TALVORA LEAN DEFAULTS GREEN");
    return;
}

if (args.Length >= 1 && args[0] == "--user-run-live")
{
    await SmokeScenarios.RunUserRunLiveAsync(
        args.Length > 1 ? args[1] : "http://127.0.0.1:7676",
        args.Length > 2 ? args[2] : Directory.GetCurrentDirectory());
    Console.WriteLine("TALVORA USER RUN LIVE GREEN");
    return;
}

if (args.Length >= 1 &&
    string.Equals(args[0], "--agent-brief-live",
        StringComparison.Ordinal))
{
    await SmokeScenarios.RunAgentBriefLiveAsync(
        args.Length > 1 ? args[1] : "http://127.0.0.1:7676",
        args.Length > 2 ? args[2] : Directory.GetCurrentDirectory());
    Console.WriteLine("TALVORA AGENT BRIEF LIVE GREEN");
    return;
}

if (args.Length == 1 && args[0] == "--claude-integration-policy-only")
{
    await SmokeScenarios.RunClaudeIntegrationPolicyAsync();
    Console.WriteLine("TALVORA CLAUDE INTEGRATION GREEN");
    return;
}

if (args.Length == 1 && args[0] == "--agent-jobs-only")
{
    await SmokeScenarios.RunAgentJobRegistryAsync();
    await SmokeScenarios.RunClaudeAgentJobRegistryAsync();
    Console.WriteLine("TALVORA AGENT JOBS GREEN");
    return;
}

if (args.Length == 1 &&
    string.Equals(args[0], "--codex-integration-policy-only",
        StringComparison.Ordinal))
{
    await SmokeScenarios.RunCodexIntegrationPolicyAsync();
    SmokeScenarios.RunToolResultTextPolicy();
    Console.WriteLine("TALVORA CODEX INTEGRATION POLICY GREEN");
    return;
}

if (args.Length == 1 && args[0] == "--argument-validation-unit-only")
{
    SmokeScenarios.RunArgumentValidationUnit();
    Console.WriteLine("TALVORA ARGUMENT VALIDATION UNIT GREEN");
    return;
}

if (args.Length >= 1 && args[0] == "--argument-validation-live")
{
    await SmokeScenarios.RunArgumentValidationLiveAsync(
        args.Length > 1 ? args[1] : "http://127.0.0.1:7676");
    Console.WriteLine("TALVORA ARGUMENT VALIDATION LIVE GREEN");
    return;
}

if (args.Length == 1 &&
    string.Equals(args[0], "--tool-result-text-policy-live",
        StringComparison.Ordinal))
{
    await SmokeScenarios.RunLiveToolResultTextPolicyAsync(
        "http://127.0.0.1:7676/mcp/dev",
        Directory.GetCurrentDirectory());
    Console.WriteLine("TALVORA TOOL RESULT TEXT LIVE GREEN");
    return;
}

if (args.Length >= 3 &&
    string.Equals(
        args[0],
        "--dev-server-fixture",
        StringComparison.Ordinal))
{
    if (!int.TryParse(
            args[1],
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out var fixturePort))
    {
        throw new ArgumentException("Invalid dev-server fixture port.");
    }

    await RunDevServerFixtureAsync(
        fixturePort,
        args[2]);
    return;
}

if (args.Length == 1 &&
    string.Equals(
        args[0],
        "--shared-infrastructure-only",
        StringComparison.Ordinal))
{
    await SmokeScenarios.RunSharedInfrastructureAsync();
    Console.WriteLine("TALVORA SHARED INFRASTRUCTURE GREEN");
    return;
}

if (args.Length == 1 &&
    string.Equals(
        args[0],
        "--storage-maintenance-only",
        StringComparison.Ordinal))
{
    await SmokeScenarios.RunStorageMaintenanceAsync();
    return;
}

if (args.Length == 1 &&
    string.Equals(
        args[0],
        "--privacy-security-only",
        StringComparison.Ordinal))
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "Talvora-Privacy-Smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        await SmokeScenarios.RunPrivacySecurityAsync(root);
        Console.WriteLine("TALVORA PRIVACY SECURITY GREEN");
    }
    finally
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
    return;
}

if (args.Length == 1 &&
    string.Equals(
        args[0],
        "--metadata-policy-source-only",
        StringComparison.Ordinal))
{
    SmokeScenarios.RunMetadataPolicySource();
    Console.WriteLine("TALVORA MCP METADATA POLICY SOURCE GREEN");
    return;
}

if (args.Length == 1 &&
    string.Equals(
        args[0],
        "--surface-policy-source-only",
        StringComparison.Ordinal))
{
    SmokeScenarios.RunSurfacePolicySource();
    Console.WriteLine("TALVORA MCP SURFACE POLICY SOURCE GREEN");
    return;
}

if (args.Length >= 1 &&
    string.Equals(
        args[0],
        "--surface-policy-live",
        StringComparison.Ordinal))
{
    var serverRoot =
        args.Length > 1
            ? args[1]
            : "http://127.0.0.1:7676";
    await SmokeScenarios.RunSurfacePolicyLiveAsync(
        serverRoot);
    Console.WriteLine("TALVORA MCP SURFACE POLICY LIVE GREEN");
    return;
}

if (args.Length >= 1 &&
    string.Equals(
        args[0],
        "--penpot-integration-only",
        StringComparison.Ordinal))
{
    var talvoraRoot =
        args.Length > 1
            ? args[1]
            : "http://127.0.0.1:7676";
    var penpotEndpoint =
        args.Length > 2
            ? args[2]
            : "http://127.0.0.1:4401/mcp";

    await SmokeScenarios.RunPenpotIntegrationAsync(
        talvoraRoot,
        penpotEndpoint);
    Console.WriteLine("TALVORA PENPOT INTEGRATION GREEN");
    return;
}

var devServerOnly =
    args.Length > 0 &&
    string.Equals(
        args[0],
        "--dev-server-only",
        StringComparison.Ordinal);
var metadataPolicyOnly =
    args.Length > 0 &&
    string.Equals(
        args[0],
        "--metadata-policy-only",
        StringComparison.Ordinal);
var semanticSourceEditOnly =
    args.Length > 0 &&
    string.Equals(
        args[0],
        "--semantic-source-edit-only",
        StringComparison.Ordinal);

var endpoint = metadataPolicyOnly
    ? args.Length > 1
        ? args[1]
        : "http://127.0.0.1:7676/mcp"
    : semanticSourceEditOnly
    ? args.Length > 1
        ? args[1]
        : "http://127.0.0.1:7676/mcp"
    : devServerOnly
    ? args.Length > 1
        ? args[1]
        : "http://127.0.0.1:7676/mcp"
    : args.Length > 0
        ? args[0]
        : "http://127.0.0.1:7676/mcp";

var repositoryPath = semanticSourceEditOnly
    ? args.Length > 2
        ? Path.GetFullPath(args[2])
        : Directory.GetCurrentDirectory()
    : devServerOnly
    ? args.Length > 2
        ? Path.GetFullPath(args[2])
        : Directory.GetCurrentDirectory()
    : args.Length > 1
        ? Path.GetFullPath(args[1])
        : Directory.GetCurrentDirectory();
var transport = new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = new Uri(endpoint),
    TransportMode = HttpTransportMode.StreamableHttp,
    ConnectionTimeout = TimeSpan.FromSeconds(20),
});

await using var client = await McpClient.CreateAsync(transport);
var tools = await client.ListToolsAsync();
var byName = tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);

var required = TalvoraToolManifest.Names;

foreach (var name in required)
{
    if (!byName.ContainsKey(name)) throw new InvalidOperationException($"Missing MCP tool: {name}");
}

if (metadataPolicyOnly)
{
    SmokeScenarios.RunMetadataPolicyLive(tools);
    Console.WriteLine("TALVORA MCP METADATA POLICY LIVE GREEN");
    return;
}

if (semanticSourceEditOnly)
{
    await SmokeScenarios.RunSemanticSourceEditAsync(
        tools,
        byName,
        repositoryPath);
    Console.WriteLine("TALVORA SEMANTIC SOURCE EDIT SMOKE GREEN");
    return;
}

if (devServerOnly)
{
    await SmokeScenarios.RunDevServerAsync(
        byName,
        Guid.NewGuid().ToString("N"),
        repositoryPath);
    Console.WriteLine("TALVORA DEV SERVER SMOKE GREEN");
    return;
}

await SmokeScenarios.RunSharedInfrastructureAsync(byName);

await SmokeScenarios.RunServiceAsync(byName);

var smokeId = Guid.NewGuid().ToString("N");
await SmokeScenarios.RunEnvironmentAsync(byName, smokeId);

await SmokeScenarios.RunWorkspaceAsync(byName, smokeId, repositoryPath);

await SmokeScenarios.RunRegistryAsync(byName, smokeId);

await SmokeScenarios.RunSqliteAsync(byName, smokeId);


await SmokeScenarios.RunStructuredConfigAsync(byName, smokeId);

await SmokeScenarios.RunDevServerAsync(byName, smokeId, repositoryPath);

await SmokeScenarios.RunApplicationDevelopmentAsync(
    byName,
    smokeId,
    repositoryPath);

var agentBriefServerRoot = endpoint.EndsWith("/mcp", StringComparison.Ordinal)
    ? endpoint[..^"/mcp".Length] : endpoint;
await SmokeScenarios.RunAgentBriefLiveAsync(agentBriefServerRoot, repositoryPath);

Console.WriteLine("TALVORA MCP SMOKE GREEN");
Console.WriteLine($"endpoint={endpoint}");
Console.WriteLine($"tools={string.Join(',', required)}");
}
catch (Exception ex)
{
    Console.Error.WriteLine("TALVORA MCP SMOKE RED");
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
}
