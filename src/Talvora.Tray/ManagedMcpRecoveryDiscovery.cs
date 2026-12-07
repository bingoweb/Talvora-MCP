using System.IO;
using System.Text.Json;
using Talvora.Shared;

namespace Talvora.Tray;

internal interface IManagedMcpRecoveryDiscovery
{
    string Id { get; }
    ManagedMcpRegistration? Discover();
}

internal sealed class TalvoraManagedMcpRecoveryDiscovery : IManagedMcpRecoveryDiscovery
{
    public string Id => "talvora";

    public ManagedMcpRegistration Discover()
    {
        return new ManagedMcpRegistration
        {
            Id = Id,
            DisplayName = "Talvora Çekirdeği",
            Description = "Ana Talvora motoru. Dev ve Admin ChatGPT bağlantıları bu Windows servisini kullanır.",
            Endpoint = TalvoraConstants.McpUrl,
            HealthEndpoint = TalvoraConstants.HealthUrl,
            AutoStart = true,
            Components =
            [
                new ManagedMcpComponentRegistration
                {
                    Id = "service",
                    DisplayName = "Talvora servisi",
                    Kind = "windows-service",
                    Name = TalvoraConstants.ServiceName,
                },
            ],
            DiscoveryHints =
            [
                new ManagedMcpDiscoveryHint
                {
                    Kind = "windows-service",
                    Value = TalvoraConstants.ServiceName,
                },
            ],
        };
    }
}

internal sealed class TalvoraFocusedManagedMcpRecoveryDiscovery(
    string id,
    string displayName,
    string description,
    string endpoint,
    string tunnelAlias,
    string configFileName,
    IReadOnlyList<string> requiredTools)
    : IManagedMcpRecoveryDiscovery
{
    public string Id => id;

    public ManagedMcpRegistration Discover()
    {
        var tunnelPath = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            "Talvora",
            "TunnelClient",
            configFileName);
        var tunnel = ManagedMcpTunnelConfigReader.Read(
            tunnelPath,
            tunnelAlias);

        return new ManagedMcpRegistration
        {
            Id = Id,
            DisplayName = displayName,
            Description = description,
            Endpoint = endpoint,
            HealthEndpoint = TalvoraConstants.HealthUrl,
            AutoStart = true,
            ProtocolProbe = new ManagedMcpProtocolProbeRegistration
            {
                RequiredTools = requiredTools.ToList(),
            },
            Tunnel = tunnel,
            Components =
            [
                new ManagedMcpComponentRegistration
                {
                    Id = "tunnel",
                    DisplayName = "Güvenli tünel",
                    Kind = "tunnel",
                    Name = tunnel.Alias,
                },
            ],
            DiscoveryHints =
            [
                new ManagedMcpDiscoveryHint
                {
                    Kind = "config-file",
                    Value = tunnelPath,
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "tunnel-alias",
                    Value = tunnel.Alias,
                },
            ],
        };
    }
}

internal sealed class GiteaManagedMcpRecoveryDiscovery : IManagedMcpRecoveryDiscovery
{
    public string Id => "gitea";

    public ManagedMcpRegistration? Discover() =>
        Discover(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal ManagedMcpRegistration? Discover(string localAppDataRoot)
    {
        var programFiles = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFiles);

        var giteaExecutable = Path.Combine(programFiles, "Gitea", "gitea.exe");
        var giteaMcpExecutable = Path.Combine(
            programFiles,
            "Gitea MCP",
            "gitea-mcp.exe");
        var legacyTunnelPath = Path.Combine(
            localAppDataRoot,
            "Gitea",
            "McpTunnel",
            "business.json");
        var adoptedTunnelPath = Path.Combine(
            localAppDataRoot, "Talvora", "TunnelClient", "gitea-business.json");
        var adopted = File.Exists(adoptedTunnelPath) || !File.Exists(legacyTunnelPath);
        var tunnelPath = adopted ? adoptedTunnelPath : legacyTunnelPath;

        if (!File.Exists(giteaExecutable) &&
            !File.Exists(giteaMcpExecutable) &&
            !File.Exists(tunnelPath))
        {
            return null;
        }

        var tunnel = ManagedMcpTunnelConfigReader.Read(
            tunnelPath,
            "gitea-business");

        return new ManagedMcpRegistration
        {
            Id = Id,
            DisplayName = "Gitea",
            Description = "Yerel Gitea, Caddy, resmi Gitea araç sunucusu ve güvenli tünel zinciri.",
            Endpoint = "http://127.0.0.1:8081/mcp",
            HealthEndpoint = "http://127.0.0.1:8081/healthz",
            AutoStart = true,
            ProtocolProbe = new ManagedMcpProtocolProbeRegistration
            {
                RequiredTools =
                [
                    "get_gitea_mcp_server_version",
                    "get_me",
                ],
            },
            Tunnel = tunnel,
            Components =
            [
                new ManagedMcpComponentRegistration
                {
                    Id = "gitea-service",
                    DisplayName = "Gitea",
                    Kind = "windows-service",
                    Name = "gitea",
                    HealthEndpoint = "http://127.0.0.1:3001/api/healthz",
                },
                new ManagedMcpComponentRegistration
                {
                    Id = "caddy-service",
                    DisplayName = "Caddy",
                    Kind = "windows-service",
                    Name = "caddy",
                    HealthEndpoint = "http://127.0.0.1:3000/api/healthz",
                },
                new ManagedMcpComponentRegistration
                {
                    Id = "mcp-server",
                    DisplayName = "Gitea araç sunucusu",
                    Kind = "scheduled-task",
                    Name = "Gitea MCP Server",
                    HealthEndpoint = "http://127.0.0.1:8081/healthz",
                },
                new ManagedMcpComponentRegistration
                {
                    Id = "tunnel",
                    DisplayName = "Güvenli tünel",
                    Kind = adopted ? "tunnel" : "scheduled-task",
                    Name = adopted ? tunnel.Alias : "Gitea MCP Tunnel",
                },
            ],
            DiscoveryHints =
            [
                new ManagedMcpDiscoveryHint
                {
                    Kind = "windows-service",
                    Value = "gitea",
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "scheduled-task",
                    Value = "Gitea MCP Server",
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "config-file",
                    Value = tunnelPath,
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "tunnel-alias",
                    Value = tunnel.Alias,
                },
            ],
        };
    }
}

internal sealed class PenpotManagedMcpRecoveryDiscovery : IManagedMcpRecoveryDiscovery
{
    public string Id => "penpot";

    public ManagedMcpRegistration? Discover()
    {
        var programData = Environment.GetFolderPath(
            Environment.SpecialFolder.CommonApplicationData);
        var composePath = Path.Combine(
            programData,
            "Talvora",
            "Penpot",
            "docker-compose.yaml");
        var localMcpRoot = Path.Combine(
            programData,
            "Talvora",
            "Penpot",
            "penpot-2.18.0",
            "mcp");
        var serverScript = Path.Combine(
            localMcpRoot,
            "packages",
            "server",
            "dist",
            "index.js");
        var viteScript = Path.Combine(
            localMcpRoot,
            "packages",
            "plugin",
            "node_modules",
            "vite",
            "bin",
            "vite.js");

        if (!File.Exists(composePath))
        {
            return null;
        }

        return new ManagedMcpRegistration
        {
            Id = Id,
            DisplayName = "Penpot",
            Description = "İsteğe bağlı yerel Penpot tasarım platformu ve resmi Penpot araç sunucusu.",
            Endpoint = "http://127.0.0.1:4401/mcp",
            HealthEndpoint = "http://127.0.0.1:9001/",
            AutoStart = false,
            ProtocolProbe = new ManagedMcpProtocolProbeRegistration
            {
                RequiredTools =
                [
                    "high_level_overview",
                    "execute_code",
                    "penpot_api_info",
                    "export_shape",
                    "import_image",
                ],
            },
            Components =
            [
                new ManagedMcpComponentRegistration
                {
                    Id = "local-mcp-task",
                    DisplayName = "Penpot yerel araç sunucusu",
                    Kind = "scheduled-task",
                    Name = "Talvora Penpot MCP",
                },
                new ManagedMcpComponentRegistration
                {
                    Id = "mcp",
                    DisplayName = "Penpot araç sunucusu",
                    Kind = "mcp-protocol",
                    HealthEndpoint = "http://127.0.0.1:4401/mcp",
                },
                new ManagedMcpComponentRegistration
                {
                    Id = "web",
                    DisplayName = "Penpot arayüzü",
                    Kind = "http",
                    HealthEndpoint = "http://127.0.0.1:9001/",
                },
            ],
            DiscoveryHints =
            [
                new ManagedMcpDiscoveryHint
                {
                    Kind = "config-file",
                    Value = composePath,
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "scheduled-task",
                    Value = "Talvora Penpot MCP",
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "process-match",
                    Value = serverScript,
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "process-match",
                    Value = viteScript,
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "process-name",
                    Value = "node.exe",
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "tcp-endpoint",
                    Value = "127.0.0.1:4401",
                },
                new ManagedMcpDiscoveryHint
                {
                    Kind = "web-endpoint",
                    Value = "http://127.0.0.1:9001/",
                },
            ],
        };
    }
}

internal static class ManagedMcpTunnelConfigReader
{
    public static ManagedMcpTunnelRegistration Read(
        string configPath,
        string fallbackAlias)
    {
        if (!File.Exists(configPath))
        {
            return new ManagedMcpTunnelRegistration
            {
                Alias = fallbackAlias,
                ConfigPath = configPath,
            };
        }

        try
        {
            var config = JsonFileStore.ReadBounded<BusinessConfig>(
                configPath,
                ManagedMcpTunnelProvisioningService.MaximumTunnelMetadataJsonBytes);

            return new ManagedMcpTunnelRegistration
            {
                Alias = string.IsNullOrWhiteSpace(config.Alias)
                    ? fallbackAlias
                    : config.Alias,
                TunnelId = string.IsNullOrWhiteSpace(config.TunnelId)
                    ? null
                    : config.TunnelId,
                ConfigPath = configPath,
                StateRoot = string.IsNullOrWhiteSpace(config.StateRoot)
                    ? null
                    : config.StateRoot,
            };
        }
        catch (Exception ex) when (
            ex is IOException or
            InvalidDataException or
            JsonException or
            UnauthorizedAccessException)
        {
            TrayLog.Write(
                $"Managed MCP tunnel config could not be parsed: {configPath}",
                ex);
            return new ManagedMcpTunnelRegistration
            {
                Alias = fallbackAlias,
                ConfigPath = configPath,
            };
        }
    }

}
