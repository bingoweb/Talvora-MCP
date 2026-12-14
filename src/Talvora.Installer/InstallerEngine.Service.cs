using Microsoft.Win32;
using Talvora.Shared;
using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace Talvora.Installer;

internal static partial class InstallerEngine
{
private static async Task RemoveLegacyInstallationAsync(
        InstallUserContext installUser,
        CancellationToken cancellationToken)
    {
        await RetireLegacyPlaywrightMcpAsync(
            installUser,
            cancellationToken);
        await RetireLegacyPenpotAsync(
            installUser,
            cancellationToken);

        var programFiles = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFiles);
        var legacyCloudflareRoot = Path.Combine(
            programFiles,
            "Talvora",
            "Cloudflare");
        var legacyCloudflaredExecutable = Path.Combine(
            legacyCloudflareRoot,
            "cloudflared.exe");
        var cloudflaredServiceExecutable =
            GetServiceExecutablePath("Cloudflared");
        var cloudflaredServiceOwned =
            string.Equals(
                cloudflaredServiceExecutable,
                Path.GetFullPath(legacyCloudflaredExecutable),
                StringComparison.OrdinalIgnoreCase);

        if (cloudflaredServiceOwned)
        {
            await StopAndDeleteServiceAsync(
                "Cloudflared",
                cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(
                     cloudflaredServiceExecutable))
        {
            InstallerLog.Write(
                "Cloudflared service preserved because Talvora ownership could not be proven.");
        }

        if ((cloudflaredServiceOwned ||
             File.Exists(legacyCloudflaredExecutable)) &&
            Directory.Exists(legacyCloudflareRoot))
        {
            await TryDeleteDirectoryAsync(
                legacyCloudflareRoot,
                cancellationToken);
        }

        var genericCloudflaredData = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.CommonApplicationData),
            "cloudflared");
        if (Directory.Exists(genericCloudflaredData))
        {
            InstallerLog.Write(
                "Generic ProgramData cloudflared data preserved because Talvora does not own the directory exclusively.");
        }

        try
        {
            using var userRoot = OpenInstallUserRoot(installUser, writable: true);
            using var legacyKey = userRoot.OpenSubKey(
                @"SOFTWARE\Talvora",
                writable: true);
            if (legacyKey is not null &&
                legacyKey.ValueCount == 0 &&
                legacyKey.SubKeyCount == 0)
            {
                userRoot.DeleteSubKeyTree(
                    @"SOFTWARE\Talvora",
                    throwOnMissingSubKey: false);
            }
        }
        catch (Exception ex) when (
            ex is IOException or
            UnauthorizedAccessException or
            System.Security.SecurityException)
        {
            InstallerLog.Write("Legacy user registry cleanup skipped", ex);
        }
    }
    private static readonly TimeSpan ServiceStopGrace = TimeSpan.FromSeconds(20);

    private static async Task StopServiceForUpgradeAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        var query = await RunScAsync(
            allowNonZero: true,
            cancellationToken,
            "queryex",
            serviceName);

        if (query.ExitCode != 0)
        {
            return;
        }

        var processId = ParseServiceProcessId(query.StandardOutput);
        var stopSucceeded = false;
        var recoveryPolicyCleared = false;

        try
        {
            _ = await RunScAsync(
                allowNonZero: true,
                cancellationToken,
                "failure",
                serviceName,
                "reset=",
                "0",
                "actions=",
                "");
            recoveryPolicyCleared = true;

            _ = await RunScAsync(
                allowNonZero: true,
                cancellationToken,
                "stop",
                serviceName);

            var stopWatch = Stopwatch.StartNew();
            var stopDeadline = DateTime.UtcNow.Add(ServiceStopGrace);
            while (DateTime.UtcNow < stopDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var status = await RunScAsync(
                    allowNonZero: true,
                    cancellationToken,
                    "queryex",
                    serviceName);

                if (status.ExitCode != 0 ||
                    status.StandardOutput.Contains(
                        "STOPPED",
                        StringComparison.OrdinalIgnoreCase))
                {
                    InstallerLog.Write($"Service stopped in {stopWatch.ElapsedMilliseconds} ms.");
                    stopSucceeded = true;
                    return;
                }

                var currentProcessId = ParseServiceProcessId(status.StandardOutput);
                if (currentProcessId > 0 && currentProcessId != processId)
                    throw new InvalidOperationException(
                        $"Windows service was started again by another process during the upgrade (old PID {processId}, new PID {currentProcessId}); registration preserved for rollback. Service={serviceName}");

                await Task.Delay(250, cancellationToken);
            }

            InstallerLog.Write(
                $"Service did not accept STOP; terminating PID={processId} without deleting registration.");

            if (processId > 0)
            {
                try
                {
                    using var process = Process.GetProcessById(processId);
                    // The installer can itself be launched through a Talvora MCP
                    // tool call, which makes it a descendant of the service
                    // process. Killing the complete service process tree would
                    // therefore terminate the updater before it can recreate
                    // the Windows service.
                    process.Kill(entireProcessTree: false);
                    await process.WaitForExitAsync(cancellationToken);
                }
                catch (ArgumentException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }

            var forcedStopDeadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < forcedStopDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var status = await RunScAsync(
                    allowNonZero: true,
                    cancellationToken,
                    "queryex",
                    serviceName);

                if (status.ExitCode != 0 ||
                    status.StandardOutput.Contains(
                        "STOPPED",
                        StringComparison.OrdinalIgnoreCase))
                {
                    stopSucceeded = true;
                    return;
                }

                var currentProcessId = ParseServiceProcessId(status.StandardOutput);
                if (currentProcessId > 0 && currentProcessId != processId)
                    throw new InvalidOperationException(
                        $"Windows service was started again by another process during the upgrade (old PID {processId}, new PID {currentProcessId}); registration preserved for rollback. Service={serviceName}");

                await Task.Delay(250, cancellationToken);
            }

            throw new TimeoutException(
                $"Windows service did not reach STOPPED after forced termination; registration preserved for rollback. Service={serviceName}");
        }
        finally
        {
            if (recoveryPolicyCleared &&
                !stopSucceeded)
            {
                await RestoreCanonicalServiceRecoveryPolicyAsync(
                    serviceName,
                    CancellationToken.None);
            }
        }
    }

    private static async Task RestoreCanonicalServiceRecoveryPolicyAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        try
        {
            _ = await RunScAsync(
                allowNonZero: true,
                cancellationToken,
                "failure",
                serviceName,
                "reset=",
                "86400",
                "actions=",
                "restart/1000/restart/3000/restart/10000/restart/30000/restart/60000");

            _ = await RunScAsync(
                allowNonZero: true,
                cancellationToken,
                "failureflag",
                serviceName,
                "1");
        }
        catch (Exception ex)
        {
            InstallerLog.Write(
                $"Service recovery policy restoration failed. Service={serviceName}",
                ex);
        }
    }

    private static async Task StopAndDeleteServiceAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        var query = await RunScAsync(
            allowNonZero: true,
            cancellationToken,
            "queryex",
            serviceName);

        if (query.ExitCode != 0)
        {
            return;
        }

        var processId = ParseServiceProcessId(query.StandardOutput);

        _ = await RunScAsync(
            allowNonZero: true,
            cancellationToken,
            "stop",
            serviceName);

        var stopWatch = Stopwatch.StartNew();
        var stopDeadline = DateTime.UtcNow.Add(ServiceStopGrace);
        while (DateTime.UtcNow < stopDeadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await RunScAsync(
                allowNonZero: true,
                cancellationToken,
                "queryex",
                serviceName);

            if (status.ExitCode != 0)
            {
                return;
            }

            if (status.StandardOutput.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
            {
                InstallerLog.Write($"Service stopped in {stopWatch.ElapsedMilliseconds} ms.");
                _ = await RunScAsync(
                    allowNonZero: true,
                    cancellationToken,
                    "delete",
                    serviceName);
                await WaitForServiceDeletionAsync(serviceName, cancellationToken);
                return;
            }

            await Task.Delay(250, cancellationToken);
        }

        InstallerLog.Write(
            $"Service did not accept STOP; deleting registration before terminating PID={processId}.");

        _ = await RunScAsync(
            allowNonZero: true,
            cancellationToken,
            "delete",
            serviceName);

        if (processId > 0)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                // Keep the updater alive when service maintenance was initiated
                // from a Talvora MCP child process.
                process.Kill(entireProcessTree: false);
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (ArgumentException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        await WaitForServiceDeletionAsync(serviceName, cancellationToken);
    }

    private static async Task WaitForServiceDeletionAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        var deleteDeadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deleteDeadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await RunScAsync(
                allowNonZero: true,
                cancellationToken,
                "query",
                serviceName);

            if (status.ExitCode != 0)
            {
                return;
            }

            await Task.Delay(250, cancellationToken);
        }

        throw new TimeoutException($"Windows service silinemedi: {serviceName}");
    }

    private static int ParseServiceProcessId(string output)
    {
        foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("PID", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var separator = trimmed.IndexOf(':');
            if (separator >= 0 &&
                int.TryParse(
                    trimmed[(separator + 1)..].Trim(),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var processId))
            {
                return processId;
            }
        }

        return 0;
    }

    private static async Task CreateServiceAsync(
        string executable,
        InstallUserContext installUser,
        CancellationToken cancellationToken)
    {
        var quotedExecutable = $"\"{executable}\"";

        var existing = await RunScAsync(
            allowNonZero: true,
            cancellationToken,
            "query",
            ServiceName);

        if (existing.ExitCode == 0)
        {
            await RunScAsync(
                allowNonZero: false,
                cancellationToken,
                "config",
                ServiceName,
                "binPath=",
                quotedExecutable,
                "start=",
                "auto",
                "obj=",
                "LocalSystem",
                "DisplayName=",
                "Talvora");
        }
        else
        {
            await RunScAsync(
                allowNonZero: false,
                cancellationToken,
                "create",
                ServiceName,
                "binPath=",
                quotedExecutable,
                "start=",
                "auto",
                "obj=",
                "LocalSystem",
                "DisplayName=",
                "Talvora");
        }
        await RunScAsync(
            allowNonZero: false,
            cancellationToken,
            "description",
            ServiceName,
            "Talvora'nın yerel servisi: yapay zekâ ajanlarına bu bilgisayarda gerçek bir çalışma masası açar.");

        await RunScAsync(
            allowNonZero: false,
            cancellationToken,
            "failure",
            ServiceName,
            "reset=",
            "86400",
            "actions=",
            "restart/1000/restart/3000/restart/10000/restart/30000/restart/60000");

        _ = await RunScAsync(
            allowNonZero: true,
            cancellationToken,
            "failureflag",
            ServiceName,
            "1");

        _ = await RunScAsync(
            allowNonZero: true,
            cancellationToken,
            "sidtype",
            ServiceName,
            "unrestricted");

        await ConfigureInteractiveUserServiceAccessAsync(
            installUser,
            cancellationToken);
    }

    private static async Task ConfigureInteractiveUserServiceAccessAsync(
        InstallUserContext installUser,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(installUser.Sid) ||
            !installUser.Sid.StartsWith("S-1-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Talvora service control access could not be configured because the install user SID is invalid.");
        }

        // Keep service configuration/delete/DACL changes privileged, but allow the
        // interactive owner to query, start, stop, pause and interrogate Talvora.
        // This lets the tray restart its own LocalSystem service without UAC, even
        // when that service is currently stopped.
        var serviceSddl =
            "D:" +
            "(A;;CCLCSWRPWPDTLOCRRC;;;SY)" +
            "(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)" +
            "(A;;CCLCSWLOCRRC;;;IU)" +
            "(A;;CCLCSWLOCRRC;;;SU)" +
            $"(A;;CCLCSWRPWPDTLOCRRC;;;{installUser.Sid})";

        await RunScAsync(
            allowNonZero: false,
            cancellationToken,
            "sdset",
            ServiceName,
            serviceSddl);
    }

    private static async Task<ProcessExecutionResult> RunScAsync(
        bool allowNonZero,
        CancellationToken cancellationToken,
        params string[] arguments)
    {
        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var executable = Path.Combine(systemDirectory, "sc.exe");

        var result = await ProcessRunner.RunAsync(
            executable,
            Environment.CurrentDirectory,
            arguments,
            timeoutSeconds: 60,
            cancellationToken: cancellationToken);

        if (!allowNonZero && (result.ExitCode != 0 || result.TimedOut))
        {
            throw new InvalidOperationException(
                $"Windows service işlemi başarısız ({string.Join(' ', arguments)}): " +
                $"{Collapse(result.StandardError, result.StandardOutput)}");
        }

        return result;
    }

    private static async Task<HealthSnapshot> WaitForHealthAsync(
        string sourceCommit,
        CancellationToken cancellationToken)
    {
        using var client = TalvoraHttp.CreateClient(
            timeout: TimeSpan.FromSeconds(3));

        var deadline = DateTime.UtcNow.AddSeconds(45);
        Exception? lastError = null;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var json = await client.GetStringAsync(HealthUrl, cancellationToken);
                var health = JsonSerializer.Deserialize<HealthSnapshot>(
                    json,
                    CaseInsensitiveJsonOptions);

                if (health is not null &&
                    health.IsWindowsService &&
                    string.Equals(health.Sid, "S-1-5-18", StringComparison.Ordinal) &&
                    string.Equals(health.SourceCommit, sourceCommit, StringComparison.OrdinalIgnoreCase))
                {
                    return health;
                }

                lastError = new InvalidOperationException(
                    "Talvora health yanıtı beklenen servis/commit bilgisiyle eşleşmedi.");
            }
            catch (Exception ex)
            {
                lastError = ex;
            }

            await Task.Delay(500, cancellationToken);
        }

        throw new TimeoutException(
            "Talvora servisi 45 saniye içinde sağlıklı hale gelmedi.",
            lastError);
    }
}