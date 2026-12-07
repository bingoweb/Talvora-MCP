using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Talvora;
using Talvora.Shared;

internal static partial class Program
{
    private static async Task AssertD101FollowedStepsStayFreshAsync()
    {
        static Dictionary<string, JsonElement> Args(params (string Key, object Value)[] values) =>
            values.ToDictionary(item => item.Key,
                item => JsonSerializer.SerializeToElement(item.Value));

        static async Task<DesktopWorklogFrame> LatestRunningFactAsync(
            ConcurrentQueue<DesktopProgressMessage> observed, string? title = null)
        {
            for (var attempt = 0; attempt < 80; attempt++)
            {
                var frame = observed.LastOrDefault(message =>
                    message.Kind == DesktopProgressKind.Running &&
                    message.WorklogFrame?.Current.FactLine is not null &&
                    (title is null || message.WorklogFrame.Current.Title == title))?.WorklogFrame;
                if (frame is not null) return frame;
                await Task.Delay(25);
            }
            throw new InvalidOperationException(
                "D101 RED: no followed-running frame was delivered. Frames: " +
                string.Join(" | ", observed.Select(message =>
                    $"{message.Kind}: {message.WorklogFrame?.Current.Title}, " +
                    $"fact={message.WorklogFrame?.Current.FactLine}, " +
                    $"budget={message.WorklogFrame?.ExpectedNextUpdateSeconds}")));
        }

        var directory = Path.Combine(Path.GetTempPath(), "talvora-d101-" + Guid.NewGuid().ToString("N"));
        var pending = Path.Combine(directory, "pending-deploy.json");
        Directory.CreateDirectory(Path.Combine(directory, ".git"));
        var observed = new ConcurrentQueue<DesktopProgressMessage>();
        try
        {
            await using (var notifier = CreateNotifier(observed))
            {
                typeof(TalvoraDesktopProgressNotifier)
                    .GetProperty("PendingDeployWritePath",
                        BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(notifier, pending);
                await notifier.RunToolCallAsync<object>("talvora_run_powershell",
                    Args(("workspaceRoot", directory),
                        ("script", "& ./scripts/Deploy-Windows-Installer.ps1"),
                        ("purpose", "Yeni sürüme geçiş izleniyor")),
                    _ => ValueTask.FromResult<object>(new
                    {
                        exitCode = 0,
                        standardOutput = "{\"launched\":true,\"sourceCommit\":\"abcdef1234567890\"}",
                        standardError = "",
                    }), CancellationToken.None, "/mcp/dev", "ChatGPT");
                var deployment = await LatestRunningFactAsync(observed);
                if (deployment.ExpectedNextUpdateSeconds < 120 ||
                    deployment.Current.State != WorklogStepState.Running)
                    throw new InvalidOperationException(
                        $"D101 RED deploy hand-over: expected >=120 seconds, got " +
                        deployment.ExpectedNextUpdateSeconds);
                if (!File.Exists(pending))
                    throw new InvalidOperationException("D101: deploy hand-over did not persist its snapshot.");

            }

            var ciBekleMessages = new ConcurrentQueue<DesktopProgressMessage>();
            await using (var notifier = CreateNotifier(ciBekleMessages))
            {
                var logPath = Path.Combine(directory, "d142-ci.log");
                var startInfo = new ProcessStartInfo(@"C:\Program Files\PowerShell\7\pwsh.exe")
                {
                    // The sleeping stand-in needs no repository working directory.
                    WorkingDirectory = Path.GetTempPath(), UseShellExecute = false, CreateNoWindow = true,
                };
                string[] childArguments = ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"];
                foreach (var argument in childArguments)
                    startInfo.ArgumentList.Add(argument);
                using var child = Process.Start(startInfo)!;
                try
                {
                    string[] ciArguments = ["--repo-dir", directory, "--log", "d142-ci.log"];
                    await notifier.RunToolCallAsync<object>("talvora_user_process_start",
                        Args(("executable", @"C:\Users\tayla\.claude\hooks\ci-bekle\bin\ci-bekle.exe"),
                            ("workingDirectory", directory), ("arguments", ciArguments)),
                        _ => ValueTask.FromResult<object>(new { success = true, processId = child.Id }),
                        CancellationToken.None, "/mcp/dev", "ChatGPT");
                    await File.WriteAllTextAsync(logPath, "CI d5f1c1d (bingoweb/Talvora-MCP):\n");
                    var ciBekle = await LatestRunningFactAsync(ciBekleMessages, "GitHub denetimi sürüyor");
                    if (ciBekle.Current.State != WorklogStepState.Running || ciBekle.ExpectedNextUpdateSeconds < 120)
                        throw new InvalidOperationException(
                            $"D142 RED ci-bekle: expected >=120 seconds, got {ciBekle.ExpectedNextUpdateSeconds}.");
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                    }
                    await child.WaitForExitAsync();
                }
            }

            var ordinary = new ConcurrentQueue<DesktopProgressMessage>();
            await using (var notifier = CreateNotifier(ordinary))
            {
                await notifier.RunToolCallAsync<object>("talvora_git_run",
                    Args(("repositoryPath", directory), ("arguments", new[] { "status", "--short" })),
                    _ => ValueTask.FromResult<object>(new { exitCode = 0, standardOutput = "" }),
                    CancellationToken.None, "/mcp/dev", "ChatGPT");
                var last = ordinary.LastOrDefault(message => message.Kind == DesktopProgressKind.Completed);
                if (last?.WorklogFrame?.ExpectedNextUpdateSeconds != 15)
                    throw new InvalidOperationException(
                        $"D101: ordinary ChatGPT steps must keep 15 seconds; got " +
                        last?.WorklogFrame?.ExpectedNextUpdateSeconds);
            }
        }
        finally
        {
            // Windows may briefly retain a directory handle after a child exits.
            // Retry only sharing violations and still fail on a persistent lock.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                    break;
                }
                catch (IOException ex) when (attempt < 20 && (ex.HResult & 0xffff) == 32)
                {
                    await Task.Delay(100);
                }
            }
        }
        Console.WriteLine("D101_FOLLOWED_BUDGET_GREEN");
    }
}
