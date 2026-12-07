using System.IO;
using System.Net.Http;
using ModelContextProtocol.Client;
using Talvora.Shared;

namespace Talvora.Tray;

internal enum GiteaConnectionState
{
    Running,
    Degraded,
    Restarting,
    Offline,
}

internal sealed record GiteaStatus(
    GiteaConnectionState State,
    string Summary,
    string Detail);

internal sealed record GiteaRepairOutcome(
    GiteaStatus Status,
    string Strategy,
    string Detail,
    bool Escalated);

internal readonly record struct GiteaChainProbe(
    bool Backend, bool Proxy, bool McpServer, bool Protocol, bool Tunnel);

internal enum GiteaRepairEscalation
{
    NotNeeded,
    TunnelOnlyFailure,
    FullChainRestart,
}

internal sealed class GiteaTunnelOnlyFailureException(string message, Exception? inner)
    : InvalidOperationException(message, inner)
{
}

internal sealed class GiteaLegacyTaskUnrecognisedException()
    : InvalidOperationException("Gitea MCP Tunnel görevi beklenen biçimde değil.")
{
}

internal static class GiteaTrayClient
{
    private const string BackendHealthUrl = "http://127.0.0.1:3001/api/healthz";
    private const string ProxyHealthUrl = "http://127.0.0.1:3000/api/healthz";
    private const string McpHealthUrl = "http://127.0.0.1:8081/healthz";
    private const string TalvoraMcpUrl = "http://127.0.0.1:7676/mcp";
    private const string TunnelAlias = "gitea-business";
    private const int MaximumTunnelHealthUrlBytes =
        4 * 1024;

    private static readonly HttpClient HealthClient = new()
    {
        Timeout = TimeSpan.FromSeconds(2),
    };

    private static string TunnelStateRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Gitea",
            "McpTunnel",
            "state");

    public static async Task<GiteaStatus> GetStatusAsync(
        CancellationToken cancellationToken)
    {
        var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
        var backend = await ProbeAsync(
            BackendHealthUrl,
            "Gitea",
            cancellationToken);

        if (!backend.Success)
        {
            return new GiteaStatus(
                GiteaConnectionState.Offline,
                "Gitea çalışmıyor",
                backend.Detail);
        }

        var proxy = await ProbeAsync(
            ProxyHealthUrl,
            "Caddy",
            cancellationToken);

        if (!proxy.Success)
        {
            return new GiteaStatus(
                GiteaConnectionState.Degraded,
                "Gitea çalışıyor, yerel erişim sorunlu",
                proxy.Detail);
        }

        var mcp = await ProbeAsync(
            McpHealthUrl,
            "Gitea MCP sunucusu",
            cancellationToken);

        if (!mcp.Success)
        {
            return new GiteaStatus(
                GiteaConnectionState.Degraded,
                "Gitea çalışıyor, araç sunucusu hazır değil",
                mcp.Detail);
        }

        var protocol =
            await ProbeMcpProtocolAsync(
                cancellationToken);
        if (!protocol.Success)
        {
            return new GiteaStatus(
                GiteaConnectionState.Degraded,
                "Gitea araç sunucusu açık, protokolü hazır değil",
                protocol.Detail);
        }

        var tunnel = await ProbeTunnelAsync(
            registration?.Tunnel?.StateRoot ?? TunnelStateRoot, cancellationToken);
        if (!tunnel.Success)
        {
            return new GiteaStatus(
                GiteaConnectionState.Degraded,
                "Gitea araç sunucusu çalışıyor, tünel hazır değil",
                tunnel.Detail);
        }

        return new GiteaStatus(
            GiteaConnectionState.Running,
            "Gitea hazır",
            "Gitea, Caddy, araç sunucusu ve güvenli tünel sağlıklı.");
    }

    public static async Task<GiteaStatus> StartAsync(
        CancellationToken cancellationToken)
    {
        var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
        using var operationLease =
            ManagedMcpOperationCoordinator.TryAcquire("gitea");
        if (operationLease is null)
        {
            throw new ManagedMcpOperationInProgressException("gitea");
        }

        await RunPrivilegedScriptAsync(
            IsAdopted(registration) ? BuildLifecycleScript("start-local") : BuildLifecycleScript("start"),
            cancellationToken);

        if (IsAdopted(registration))
        {
            if (!await WaitForLocalChainAsync(cancellationToken))
                return await GetStatusAsync(cancellationToken);
            await ManagedMcpTunnelProvisioningService.ConnectExistingAsync(registration!, cancellationToken);
        }
        return await WaitForReadyAsync(cancellationToken);
    }

    public static async Task<GiteaStatus> StopAsync(
        CancellationToken cancellationToken)
    {
        var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
        using var operationLease =
            ManagedMcpOperationCoordinator.TryAcquire("gitea");
        if (operationLease is null)
        {
            throw new ManagedMcpOperationInProgressException("gitea");
        }

        if (IsAdopted(registration))
        {
            try
            {
                await ManagedMcpTunnelProvisioningService.DisconnectExistingAsync(registration!, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                TrayLog.Write("Gitea tunnel stop returned an error; checking the terminal chain.", ex);
            }
            await RunPrivilegedScriptAsync(BuildLifecycleScript("stop-local"), cancellationToken);
        }
        else
        {
            await RunPrivilegedScriptAsync(BuildLifecycleScript("stop"), cancellationToken);
        }

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var stopped =
                await ProbeStoppedChainAsync(
                    cancellationToken);
            if (stopped.Success)
            {
                return new GiteaStatus(
                    GiteaConnectionState.Offline,
                    "Gitea durduruldu",
                    "Gitea zinciri bu Windows oturumu için elle durduruldu.");
            }

            await Task.Delay(400, cancellationToken);
        }

        var final =
            await ProbeStoppedChainAsync(
                cancellationToken);
        return final.Success
            ? new GiteaStatus(
                GiteaConnectionState.Offline,
                "Gitea durduruldu",
                "Gitea zinciri bu Windows oturumu için elle durduruldu.")
            : new GiteaStatus(
                GiteaConnectionState.Degraded,
                "Gitea tam olarak durdurulamadı",
                final.Detail);
    }

    public static async Task<GiteaStatus> RestartAsync(
        CancellationToken cancellationToken)
    {
        var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
        using var operationLease =
            ManagedMcpOperationCoordinator.TryAcquire("gitea");
        if (operationLease is null)
        {
            throw new ManagedMcpOperationInProgressException("gitea");
        }

        await RunPrivilegedScriptAsync(
            IsAdopted(registration) ? BuildLifecycleScript("restart-local") : BuildLifecycleScript("restart"),
            cancellationToken);

        if (IsAdopted(registration))
        {
            if (!await WaitForLocalChainAsync(cancellationToken))
                return await GetStatusAsync(cancellationToken);
            await ManagedMcpTunnelProvisioningService.ConnectExistingAsync(registration!, cancellationToken);
        }
        return await WaitForReadyAsync(cancellationToken);
    }

    public static async Task<GiteaRepairOutcome> RepairAsync(
        CancellationToken cancellationToken)
    {
        var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
        using var operationLease =
            ManagedMcpOperationCoordinator.TryAcquire("gitea");
        if (operationLease is null)
        {
            throw new ManagedMcpOperationInProgressException("gitea");
        }

        var diagnosis = await DiagnoseRepairAsync(cancellationToken);
        if (diagnosis.Operation is null)
        {
            var ready = await GetStatusAsync(cancellationToken);
            return new GiteaRepairOutcome(
                ready,
                "Doğrulama",
                "Gitea zinciri zaten hazır; onarım uygulanmadı.",
                Escalated: false);
        }

        Exception? targetedFailure = null;
        try
        {
            if (IsAdopted(registration) && diagnosis.Operation == "repair-tunnel")
            {
                if (await ControlCenterRepairService.ClassifyAsync(registration!, cancellationToken) ==
                    ManagedMcpRecoveryFaultKind.UpstreamDegraded)
                    throw new GiteaTunnelOnlyFailureException(ControlCenterRepairService.UpstreamWaitingText, null);
                try
                {
                    await ManagedMcpTunnelProvisioningService.DisconnectExistingAsync(registration!, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    TrayLog.Write("Gitea tunnel stop returned an error before reconnect.", ex);
                }
                await ManagedMcpTunnelProvisioningService.ConnectExistingAsync(registration!, cancellationToken);
            }
            else if (IsAdopted(registration) && diagnosis.Operation == "repair-mcp")
            {
                await RunPrivilegedScriptAsync(BuildLifecycleScript("repair-mcp-local"), cancellationToken);
                await ManagedMcpTunnelProvisioningService.ConnectExistingAsync(registration!, cancellationToken);
            }
            else
            {
                await RunPrivilegedScriptAsync(BuildLifecycleScript(diagnosis.Operation), cancellationToken);
            }

            var targeted = await WaitForReadyAsync(cancellationToken);
            if (targeted.State == GiteaConnectionState.Running)
            {
                return new GiteaRepairOutcome(
                    targeted,
                    diagnosis.Strategy,
                    $"{diagnosis.Strategy} uygulandı; Gitea zinciri bütün hazırlık denetimlerini geçti.",
                    Escalated: false);
            }

            targetedFailure = new InvalidOperationException(
                $"Hedefli Gitea onarımı yetmedi: {targeted.Detail}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (GiteaTunnelOnlyFailureException)
        {
            throw;
        }
        catch (Exception ex)
        {
            targetedFailure = ex;
        }

        var probe = await ProbeChainAsync(cancellationToken);
        var escalation = DecideRepairEscalation(probe);
        if (escalation == GiteaRepairEscalation.NotNeeded)
        {
            var status = await GetStatusAsync(cancellationToken);
            return new GiteaRepairOutcome(
                status,
                diagnosis.Strategy,
                $"{diagnosis.Strategy} uygulandı; Gitea zinciri bütün hazırlık denetimlerini geçti.",
                Escalated: false);
        }

        if (escalation == GiteaRepairEscalation.TunnelOnlyFailure)
        {
            TrayLog.Write(
                $"Targeted Gitea repair did not restore readiness. Strategy={diagnosis.Strategy}; tunnel-only failure, chain restart skipped.",
                targetedFailure);
            throw new GiteaTunnelOnlyFailureException(
                "Gitea çalışıyor, ancak ChatGPT'ye açılan güvenli tünel kurulamadı. Gitea yeniden başlatılmadı; tünel birkaç dakika sonra yeniden denenecek.",
                targetedFailure);
        }

        TrayLog.Write(
            $"Targeted Gitea repair did not restore readiness. Strategy={diagnosis.Strategy}; escalating to full chain restart.",
            targetedFailure);

        await RunPrivilegedScriptAsync(
            IsAdopted(registration) ? BuildLifecycleScript("restart-local") : BuildLifecycleScript("restart"),
            cancellationToken);

        if (IsAdopted(registration) && await WaitForLocalChainAsync(cancellationToken))
            await ManagedMcpTunnelProvisioningService.ConnectExistingAsync(registration!, cancellationToken);
        var restarted = await WaitForReadyAsync(cancellationToken);
        if (restarted.State != GiteaConnectionState.Running)
        {
            throw new InvalidOperationException(
                $"Gitea hedefli onarım ve kontrollü tam yeniden başlatma sonrasında hazır olmadı: {restarted.Detail}",
                targetedFailure);
        }

        return new GiteaRepairOutcome(
            restarted,
            diagnosis.Strategy + " → tam zincir yeniden başlatma",
            "Hedefli onarım yetmedi; Gitea zinciri sırayla yeniden başlatılarak hazırlandı.",
            Escalated: true);
    }

    private static async Task<(string? Operation, string Strategy)>
        DiagnoseRepairAsync(
            CancellationToken cancellationToken)
    {
        var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
        var backend = await ProbeAsync(
            BackendHealthUrl,
            "Gitea",
            cancellationToken);
        if (!backend.Success)
        {
            return (
                "repair-backend",
                "Yalnız Gitea servisini yeniden başlat");
        }

        var proxy = await ProbeAsync(
            ProxyHealthUrl,
            "Caddy",
            cancellationToken);
        if (!proxy.Success)
        {
            return (
                "repair-proxy",
                "Yalnız Caddy servisini yeniden başlat");
        }

        var mcp = await ProbeAsync(
            McpHealthUrl,
            "Gitea MCP sunucusu",
            cancellationToken);
        if (!mcp.Success)
        {
            return (
                "repair-mcp",
                "Gitea araç sunucusunu ve tünelini yenile");
        }

        var protocol = await ProbeMcpProtocolAsync(cancellationToken);
        if (!protocol.Success)
        {
            return (
                "repair-mcp",
                "Gitea araç protokolünü yenile");
        }

        var tunnel = await ProbeTunnelAsync(
            registration?.Tunnel?.StateRoot ?? TunnelStateRoot, cancellationToken);
        if (!tunnel.Success)
        {
            return (
                "repair-tunnel",
                "Yalnız Gitea güvenli tünelini yeniden bağla");
        }

        return (null, "Doğrulama");
    }

    internal static GiteaRepairEscalation DecideRepairEscalation(GiteaChainProbe probe) =>
        probe switch
        {
            { Backend: true, Proxy: true, McpServer: true, Protocol: true, Tunnel: true } =>
                GiteaRepairEscalation.NotNeeded,
            { Backend: true, Proxy: true, McpServer: true, Protocol: true, Tunnel: false } =>
                GiteaRepairEscalation.TunnelOnlyFailure,
            _ => GiteaRepairEscalation.FullChainRestart,
        };

    private static async Task<GiteaChainProbe> ProbeChainAsync(CancellationToken cancellationToken)
    {
        var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
        var backend = await ProbeAsync(BackendHealthUrl, "Gitea", cancellationToken);
        var proxy = await ProbeAsync(ProxyHealthUrl, "Caddy", cancellationToken);
        var mcp = await ProbeAsync(McpHealthUrl, "Gitea MCP sunucusu", cancellationToken);
        var protocol = await ProbeMcpProtocolAsync(cancellationToken);
        var tunnel = await ProbeTunnelAsync(
            registration?.Tunnel?.StateRoot ?? TunnelStateRoot, cancellationToken);
        return new GiteaChainProbe(backend.Success, proxy.Success, mcp.Success,
            protocol.Success, tunnel.Success);
    }

    internal static bool IsAdopted(ManagedMcpRegistration? registration) =>
        string.Equals(registration?.Tunnel?.ConfigPath,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Talvora", "TunnelClient", "gitea-business.json"),
            StringComparison.OrdinalIgnoreCase);

    internal static async Task<bool> IsLocalChainHealthyAsync(CancellationToken cancellationToken) =>
        await ProbeChainAsync(cancellationToken) is
            { Backend: true, Proxy: true, McpServer: true, Protocol: true };

    private static async Task<bool> WaitForLocalChainAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsLocalChainHealthyAsync(cancellationToken))
                return true;
            await Task.Delay(500, cancellationToken);
        }
        return await IsLocalChainHealthyAsync(cancellationToken);
    }

    private static async Task<GiteaStatus> WaitForReadyAsync(
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var status = await GetStatusAsync(cancellationToken);
            if (status.State == GiteaConnectionState.Running)
            {
                return status;
            }

            await Task.Delay(500, cancellationToken);
        }

        return await GetStatusAsync(cancellationToken);
    }

    private static async Task<(bool Success, string Detail)> ProbeAsync(
        string url,
        string component,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await HealthClient.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            return response.IsSuccessStatusCode
                ? (true, $"{component} sağlıklı.")
                : (false, $"{component} HTTP {(int)response.StatusCode} döndürdü.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, $"{component} sağlık denetimi zaman aşımına uğradı.");
        }
        catch (HttpRequestException)
        {
            return (false, $"{component} erişilemiyor.");
        }
    }

    private static async Task<(bool Success, string Detail)> ProbeMcpProtocolAsync(
        CancellationToken cancellationToken)
    {
        var registration =
            new GiteaManagedMcpRecoveryDiscovery()
                .Discover();
        if (registration is null)
        {
            return (
                false,
                "Gitea araç protokolü kaydı bulunamadı.");
        }

        var result =
            await ManagedMcpProtocolProbeService
                .ProbeCachedAsync(
                    registration,
                    cancellationToken);
        return result.Ready
            ? (
                true,
                $"Gitea araç sunucusu yanıt veriyor. Araç sayısı: {result.ToolCount}.")
            : (
                false,
                result.Detail);
    }

    private static async Task<(bool Success, string Detail)> ProbeTunnelAsync(
        string stateRoot,
        CancellationToken cancellationToken)
    {
        var healthUrlPath = Path.Combine(
            stateRoot,
            "health",
            TunnelAlias + ".url");

        if (!File.Exists(healthUrlPath))
        {
            return (false, "Güvenli tünelin çalışma bilgisi bulunamadı.");
        }

        string baseUrl;
        try
        {
            baseUrl = (await TextFileStore.ReadBoundedAsync(
                    healthUrlPath,
                    MaximumTunnelHealthUrlBytes,
                    cancellationToken))
                .Trim();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is IOException or
            InvalidDataException or
            UnauthorizedAccessException)
        {
            return (false, "Güvenli tünelin durumu okunamadı.");
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            return (false, "Güvenli tünelin sağlık adresi geçersiz.");
        }

        try
        {
            using var health = await HealthClient.GetAsync(
                new Uri(baseUri, "/healthz"),
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            using var ready = await HealthClient.GetAsync(
                new Uri(baseUri, "/readyz"),
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            return health.IsSuccessStatusCode && ready.IsSuccessStatusCode
                ? (true, "Güvenli tünel hazır.")
                : (false, "Güvenli tünel henüz hazır değil.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, "Güvenli tünelin sağlık denetimi zaman aşımına uğradı.");
        }
        catch (HttpRequestException)
        {
            return (false, "Güvenli tünele ulaşılamıyor.");
        }
    }

    private static async Task<(bool Success, string Detail)> ProbeStoppedChainAsync(
        CancellationToken cancellationToken)
    {
        var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
        var backend = await ProbeAsync(
            BackendHealthUrl,
            "Gitea",
            cancellationToken);
        var proxy = await ProbeAsync(
            ProxyHealthUrl,
            "Caddy",
            cancellationToken);
        var mcp = await ProbeAsync(
            McpHealthUrl,
            "Gitea MCP sunucusu",
            cancellationToken);
        var tunnel = await ProbeTunnelAsync(
            registration?.Tunnel?.StateRoot ?? TunnelStateRoot, cancellationToken);

        var active = new List<string>(4);
        if (backend.Success)
        {
            active.Add("Gitea");
        }
        if (proxy.Success)
        {
            active.Add("Caddy");
        }
        if (mcp.Success)
        {
            active.Add("Gitea MCP sunucusu");
        }
        if (tunnel.Success)
        {
            active.Add("Güvenli tünel");
        }

        return active.Count == 0
            ? (
                true,
                "Gitea zincirinin bütün sağlık denetimleri kapalı.")
            : (
                false,
                "Durdurma sonrasında hâlâ çalışan bileşenler: " +
                string.Join(", ", active));
    }

    internal static async Task<string> RunPrivilegedScriptAsync(
        string script,
        CancellationToken cancellationToken)
    {
        await using var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(TalvoraMcpUrl),
                TransportMode = HttpTransportMode.StreamableHttp,
                ConnectionTimeout = TimeSpan.FromSeconds(10),
            });

        await using var client = await McpClient.CreateAsync(
            transport,
            cancellationToken: cancellationToken);

        var result = await client.CallToolAsync(
            "talvora_run_powershell",
            new Dictionary<string, object?>
            {
                ["script"] = script,
                ["workingDirectory"] = @"C:\Windows\System32",
                ["timeoutSeconds"] = 120,
            },
            cancellationToken: cancellationToken);

        if (result.StructuredContent is { } legacyResult &&
            legacyResult.TryGetProperty("standardError", out var legacyError) &&
            legacyError.GetString()?.Contains("GITEA_ADOPTION_UNRECOGNISED_TASK", StringComparison.Ordinal) == true)
        {
            throw new GiteaLegacyTaskUnrecognisedException();
        }

        if (result.IsError is true)
        {
            throw new InvalidOperationException(
                "Talvora, Gitea işlemini tamamlayamadı.");
        }

        if (result.StructuredContent is { } structured &&
            structured.TryGetProperty("exitCode", out var exitCode) &&
            exitCode.GetInt32() != 0)
        {
            var error = structured.TryGetProperty("standardError", out var stderr)
                ? stderr.GetString()
                : null;

            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(error)
                    ? $"Gitea yaşam döngüsü komutu exit code {exitCode.GetInt32()} döndürdü."
                    : error);
        }
        return result.StructuredContent is { } output &&
            output.TryGetProperty("standardOutput", out var stdout)
            ? stdout.GetString() ?? string.Empty
            : string.Empty;
    }

    internal static string BuildLifecycleScript(string operation)
    {
        var localOnly = operation is "start-local" or "stop-local" or "restart-local" or "repair-mcp-local";
        if (localOnly)
            operation = operation[..^"-local".Length];
        var operationLiteral = operation.Replace("'", "''", StringComparison.Ordinal);

        var script = $$"""
$ErrorActionPreference = 'Stop'
$operation = '{{operationLiteral}}'

function Wait-ServiceState {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Name,
        [Parameter(Mandatory = $true)]
        [string] $State,
        [int] $TimeoutSeconds = 30
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        $service = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction Stop
        if ([string]::Equals(
                [string] $service.State,
                $State,
                [StringComparison]::OrdinalIgnoreCase)) {
            return $service
        }

        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)

    throw "Service '$Name' did not reach state '$State' within $TimeoutSeconds seconds."
}

function Stop-TaskIfRunning {
    param([Parameter(Mandatory = $true)][string] $Name)

    $task = Get-ScheduledTask -TaskName $Name -ErrorAction SilentlyContinue
    if ($null -eq $task) {
        return
    }

    $owned = [Collections.Generic.HashSet[int]]::new()
    $actions = @($task.Actions | Where-Object {
        -not [string]::IsNullOrWhiteSpace([string]$_.Execute)
    })

    function Add-OwnedTaskProcesses {
        $all = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)
        if ($all.Count -eq 0) {
            return
        }

        $roots = @($all | Where-Object {
            $process = $_
            foreach ($action in $actions) {
                $execute = [Environment]::ExpandEnvironmentVariables(
                    [string]$action.Execute)
                if (-not [string]::Equals(
                        [string]$process.ExecutablePath,
                        $execute,
                        [StringComparison]::OrdinalIgnoreCase)) {
                    continue
                }

                $arguments = [string]$action.Arguments
                if ([string]::IsNullOrWhiteSpace($arguments) -or
                    (-not [string]::IsNullOrWhiteSpace(
                            [string]$process.CommandLine) -and
                     ([string]$process.CommandLine).IndexOf(
                         $arguments,
                         [StringComparison]::OrdinalIgnoreCase) -ge 0)) {
                    return $true
                }
            }

            return $false
        })

        $frontier = @()
        foreach ($root in $roots) {
            if ($owned.Add([int]$root.ProcessId)) {
                $frontier += [int]$root.ProcessId
            }
        }

        while ($frontier.Count -gt 0) {
            $parents = @($frontier)
            $frontier = @()
            foreach ($child in @($all | Where-Object {
                $parents -contains [int]$_.ParentProcessId
            })) {
                if ($owned.Add([int]$child.ProcessId)) {
                    $frontier += [int]$child.ProcessId
                }
            }
        }
    }

    Add-OwnedTaskProcesses

    if ($null -ne $task -and $task.State -eq 'Running') {
        Stop-ScheduledTask -TaskName $Name -ErrorAction Stop
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $task = Get-ScheduledTask -TaskName $Name -ErrorAction SilentlyContinue
        Add-OwnedTaskProcesses

        foreach ($processId in @($owned)) {
            if ($processId -eq $PID) {
                continue
            }

            Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue
        }

        $ownedAlive = @(
            $owned | Where-Object {
                $null -ne (
                    Get-Process -Id $_ -ErrorAction SilentlyContinue)
            })

        if (($null -eq $task -or $task.State -ne 'Running') -and
            $ownedAlive.Count -eq 0) {
            return
        }

        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)

    $remaining = @(
        $owned | Where-Object {
            $null -ne (
                Get-Process -Id $_ -ErrorAction SilentlyContinue)
        })
    throw (
        "Scheduled task '$Name' did not reach terminal stopped state " +
        "within 20 seconds. TaskState=$($task.State); " +
        "OwnedProcesses=$($remaining -join ',')")
}

function Start-TaskIfNeeded {
    param([Parameter(Mandatory = $true)][string] $Name)

    $task = Get-ScheduledTask -TaskName $Name -ErrorAction Stop
    if ($task.State -ne 'Running') {
        Start-ScheduledTask -TaskName $Name -ErrorAction Stop
    }
}

function Stop-ServiceIfRunning {
    param([Parameter(Mandatory = $true)][string] $Name)

    $service = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction Stop
    if ($service.State -eq 'Stopped') {
        return
    }

    # Stop-Service can block indefinitely while a stubborn service stays
    # StopPending. sc.exe submits the control request and returns immediately,
    # so our bounded fallback remains reachable.
    $null = & sc.exe stop $Name 2>&1

    $graceDeadline = [DateTime]::UtcNow.AddSeconds(4)
    do {
        $service = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction Stop
        if ($service.State -eq 'Stopped') {
            return
        }

        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $graceDeadline)

    $service = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction Stop
    if ($service.State -ne 'Stopped' -and [int] $service.ProcessId -gt 0) {
        Stop-Process -Id ([int] $service.ProcessId) -Force -ErrorAction Stop
    }

    $null = Wait-ServiceState -Name $Name -State 'Stopped' -TimeoutSeconds 20
}

function Start-ServiceIfNeeded {
    param([Parameter(Mandatory = $true)][string] $Name)

    $service = Get-Service -Name $Name -ErrorAction Stop
    if ($service.Status -ne [ServiceProcess.ServiceControllerStatus]::Running) {
        Start-Service -Name $Name -ErrorAction Stop
    }

    (Get-Service -Name $Name).WaitForStatus(
        [ServiceProcess.ServiceControllerStatus]::Running,
        [TimeSpan]::FromSeconds(30))
}

function Stop-Chain {
    Stop-TaskIfRunning -Name 'Gitea MCP Tunnel'
    Stop-TaskIfRunning -Name 'Gitea MCP Server'
    Stop-ServiceIfRunning -Name 'caddy'
    Stop-ServiceIfRunning -Name 'gitea'
}

function Start-Chain {
    Start-ServiceIfNeeded -Name 'gitea'
    Start-ServiceIfNeeded -Name 'caddy'
    Start-TaskIfNeeded -Name 'Gitea MCP Server'
    Start-Sleep -Milliseconds 700
    Start-TaskIfNeeded -Name 'Gitea MCP Tunnel'
}

switch ($operation) {
    'start' {
        Start-Chain
    }
    'stop' {
        Stop-Chain
    }
    'restart' {
        Stop-Chain
        Start-Sleep -Milliseconds 500
        Start-Chain
    }
    'repair-backend' {
        Stop-ServiceIfRunning -Name 'gitea'
        Start-ServiceIfNeeded -Name 'gitea'
    }
    'repair-proxy' {
        Stop-ServiceIfRunning -Name 'caddy'
        Start-ServiceIfNeeded -Name 'caddy'
    }
    'repair-mcp' {
        Stop-TaskIfRunning -Name 'Gitea MCP Tunnel'
        Stop-TaskIfRunning -Name 'Gitea MCP Server'
        Start-TaskIfNeeded -Name 'Gitea MCP Server'
        Start-Sleep -Milliseconds 700
        Start-TaskIfNeeded -Name 'Gitea MCP Tunnel'
    }
    'repair-tunnel' {
        Stop-TaskIfRunning -Name 'Gitea MCP Tunnel'
        Start-TaskIfNeeded -Name 'Gitea MCP Tunnel'
    }
    default {
        throw "Unsupported Gitea lifecycle operation: $operation"
    }
}
""";
        return localOnly
            ? string.Join('\n', script.Split('\n').Where(line => !line.Contains("Gitea MCP Tunnel", StringComparison.Ordinal)))
            : script;
    }

    internal static string BuildLegacyTunnelScript(string operation, string legacyClientPath)
    {
        var operationLiteral = operation.Replace("'", "''", StringComparison.Ordinal);
        var clientLiteral = legacyClientPath.Replace("'", "''", StringComparison.Ordinal);
        return $$"""
$ErrorActionPreference = 'Stop'
$operation = '{{operationLiteral}}'
$legacyClient = '{{clientLiteral}}'
$launcher = 'C:\ProgramData\Talvora\BackgroundLaunchers\Gitea-Tunnel.vbs'
$tasks = @(Get-ScheduledTask -TaskName 'Gitea MCP Tunnel' -ErrorAction SilentlyContinue)
if ($tasks.Count -gt 1) { throw 'GITEA_ADOPTION_UNRECOGNISED_TASK' }
$task = $tasks | Select-Object -First 1
$present = $null -ne $task
$owned = $false
if ($present) {
    $actions = @($task.Actions)
    $owned = $actions.Count -eq 1 -and
        [IO.Path]::GetFileName([string]$actions[0].Execute) -ieq 'wscript.exe' -and
        ([string]$actions[0].Arguments).Contains('BackgroundLaunchers\Gitea-Tunnel.vbs', [StringComparison]::OrdinalIgnoreCase)
    if (-not $owned) { throw 'GITEA_ADOPTION_UNRECOGNISED_TASK' }
}
function Get-LegacyTunnelProcesses {
    @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object {
        $_.ProcessId -ne $PID -and (
            [string]::Equals([string]$_.ExecutablePath, $legacyClient, [StringComparison]::OrdinalIgnoreCase) -or
            ([string]$_.CommandLine).Contains('Keep-Gitea-Tunnel.ps1', [StringComparison]::OrdinalIgnoreCase) -or
            ([string]$_.CommandLine).Contains('Gitea-Tunnel.vbs', [StringComparison]::OrdinalIgnoreCase))
    })
}
switch ($operation) {
    'legacy-tunnel-stop' {
        if ($present) {
            if ($task.State -eq 'Running') {
                Stop-ScheduledTask -TaskName 'Gitea MCP Tunnel' -TaskPath $task.TaskPath
            }
            Disable-ScheduledTask -TaskName 'Gitea MCP Tunnel' -TaskPath $task.TaskPath | Out-Null
        }
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        do {
            $remaining = @(Get-LegacyTunnelProcesses)
            if ($remaining.Count -eq 0) { break }
            foreach ($process in $remaining) {
                Stop-Process -Id ([int]$process.ProcessId) -Force -ErrorAction SilentlyContinue
            }
            Start-Sleep -Milliseconds 200
        } while ([DateTime]::UtcNow -lt $deadline)
        if (@(Get-LegacyTunnelProcesses).Count -ne 0) {
            throw 'Gitea tünelinin eski işlemleri durdurulamadı.'
        }
    }
    'legacy-tunnel-remove' {
        if ($present) {
            Unregister-ScheduledTask -TaskName 'Gitea MCP Tunnel' -TaskPath $task.TaskPath -Confirm:$false
        }
        if (Test-Path -LiteralPath $launcher -PathType Leaf) {
            Remove-Item -LiteralPath $launcher -Force
        }
        $folder = Split-Path -Parent $launcher
        if ((Test-Path -LiteralPath $folder -PathType Container) -and
            @(Get-ChildItem -LiteralPath $folder -Force).Count -eq 0) {
            Remove-Item -LiteralPath $folder
        }
    }
    'legacy-tunnel-restore' {
        if (-not $present) { throw 'Gitea MCP Tunnel görevi bulunamadı.' }
        Enable-ScheduledTask -TaskName 'Gitea MCP Tunnel' -TaskPath $task.TaskPath | Out-Null
        Start-ScheduledTask -TaskName 'Gitea MCP Tunnel' -TaskPath $task.TaskPath
    }
    default { throw "Unsupported legacy Gitea tunnel operation: $operation" }
}
@{ TaskWasPresent = $present; TaskWasOwned = $owned } | ConvertTo-Json -Compress
""";
    }
}