using System.Diagnostics;
using Talvora.Tray;

internal static partial class Program
{
    private static async Task AssertD127GiteaLifecycleScriptsAsync()
    {
        var folder = Directory.CreateTempSubdirectory("talvora-d127-");
        try
        {
            var stopScript = GiteaTrayClient.BuildLifecycleScript("stop");
            string[] requiredStop =
            [
                "Add-OwnedTaskProcesses", "$process.ExecutablePath", "$action.Execute",
                "$action.Arguments", "$_.ParentProcessId", "Stop-ScheduledTask",
                "Stop-Process -Id $processId -Force", "$ownedAlive.Count -eq 0",
                "OwnedProcesses=", "Stop-ServiceIfRunning -Name 'caddy'",
                "Stop-ServiceIfRunning -Name 'gitea'",
            ];
            foreach (var required in requiredStop)
            {
                if (!stopScript.Contains(required, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Embedded Gitea stop script is missing '{required}'.");
            }

            var captureIndex = stopScript.IndexOf("Add-OwnedTaskProcesses", StringComparison.Ordinal);
            var taskStopIndex = stopScript.IndexOf("Stop-ScheduledTask", captureIndex, StringComparison.Ordinal);
            var processStopIndex = stopScript.IndexOf("Stop-Process -Id $processId -Force", taskStopIndex, StringComparison.Ordinal);
            var terminalIndex = stopScript.IndexOf("$ownedAlive.Count -eq 0", processStopIndex, StringComparison.Ordinal);
            if (captureIndex < 0 || taskStopIndex <= captureIndex ||
                processStopIndex <= taskStopIndex || terminalIndex <= processStopIndex)
                throw new InvalidOperationException("Gitea task stop ordering must capture owned roots/children before task stop, terminate tracked processes, and verify no owned process remains.");

            string[] operations = ["start", "stop", "restart", "repair-mcp", "repair-tunnel"];
            foreach (var operation in operations)
            {
                var legacyScript = GiteaTrayClient.BuildLifecycleScript(operation);
                if (!legacyScript.Contains("Gitea MCP Tunnel", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Legacy Gitea operation '{operation}' must remain valid and retain its tunnel task.");
                await File.WriteAllTextAsync(Path.Combine(folder.FullName, operation + ".ps1"), legacyScript);
                if (operation != "repair-tunnel")
                {
                    var localScript = GiteaTrayClient.BuildLifecycleScript(operation + "-local");
                    var expectedLocal = string.Join('\n', legacyScript.Split('\n')
                        .Where(line => !line.Contains("Gitea MCP Tunnel", StringComparison.Ordinal)));
                    if (localScript.Contains("Gitea MCP Tunnel", StringComparison.Ordinal) ||
                        !string.Equals(localScript, expectedLocal, StringComparison.Ordinal))
                        throw new InvalidOperationException($"Adopted Gitea operation '{operation}-local' must retain only the existing local chain.");
                    await File.WriteAllTextAsync(Path.Combine(folder.FullName, operation + "-local.ps1"), localScript);
                }
            }

            string[] migrationOperations = ["legacy-tunnel-stop", "legacy-tunnel-remove", "legacy-tunnel-restore"];
            foreach (var operation in migrationOperations)
            {
                var migrationScript = GiteaTrayClient.BuildLegacyTunnelScript(operation, @"C:\x\tunnel-client.exe");
                await File.WriteAllTextAsync(Path.Combine(folder.FullName, operation + ".ps1"), migrationScript);
            }
            var removeScript = GiteaTrayClient.BuildLegacyTunnelScript("legacy-tunnel-remove", @"C:\x\tunnel-client.exe");
            if (!removeScript.Contains("Unregister-ScheduledTask", StringComparison.Ordinal) ||
                !removeScript.Contains("Gitea-Tunnel.vbs", StringComparison.Ordinal) ||
                !removeScript.Contains("@(Get-ChildItem -LiteralPath $folder -Force).Count -eq 0", StringComparison.Ordinal) ||
                removeScript.IndexOf("@(Get-ChildItem -LiteralPath $folder -Force).Count -eq 0", StringComparison.Ordinal) >=
                    removeScript.IndexOf("Remove-Item -LiteralPath $folder", StringComparison.Ordinal))
                throw new InvalidOperationException("Legacy Gitea removal must remove the owned task and launcher, then remove only an empty launcher folder.");

            var start = new ProcessStartInfo(@"C:\Program Files\PowerShell\7\pwsh.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                WorkingDirectory = Path.GetTempPath(),
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("$bad = 0; foreach ($f in Get-ChildItem -LiteralPath '<folder>' -Filter *.ps1) { $t = $null; $e = $null; [void][System.Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$t, [ref]$e); if ($e.Count -gt 0) { $bad++; Write-Output ('PARSE_ERROR ' + $f.Name + ': ' + $e[0].Message) } }; exit $bad"
                .Replace("<folder>", folder.FullName.Replace("'", "''", StringComparison.Ordinal), StringComparison.Ordinal));
            using var process = Process.Start(start)
                ?? throw new InvalidOperationException("Gitea lifecycle script parser did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch (TimeoutException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw;
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException(await output);
        }
        finally
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(folder.FullName, recursive: true);
                    break;
                }
                catch (IOException ex) when (attempt < 20 && (ex.HResult & 0xffff) == 32)
                {
                    await Task.Delay(100);
                }
            }
        }
        Console.WriteLine("D127_GITEA_LIFECYCLE_SCRIPTS_GREEN");
    }
}
