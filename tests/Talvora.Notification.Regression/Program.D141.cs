using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Talvora;
using Talvora.Shared;

internal static partial class Program
{
    private static async Task AssertD141RealReasonsAsync()
    {
        var observed = new ConcurrentQueue<DesktopProgressMessage>();
        await using var notifier = CreateNotifier(observed);

        static CallToolResult Failure(object structured, bool isError = false) => new()
        {
            IsError = isError,
            StructuredContent = JsonSerializer.SerializeToElement(structured),
        };

        async Task<DesktopProgressMessage> CheckAsync(string tool,
            Func<CancellationToken, ValueTask<CallToolResult>> run, WorklogOutcome expected)
        {
            observed.Clear();
            try
            {
                _ = await notifier.RunToolCallAsync<CallToolResult>(tool, null, run, CancellationToken.None);
            }
            catch (McpException) when (tool is "talvora_git_run" or "talvora_dotnet_build") { }

            var timeout = Stopwatch.StartNew();
            DesktopProgressMessage[] frames;
            do
            {
                frames = [.. observed.Where(message =>
                    message.WorklogFrame?.Current.State == WorklogStepState.Failed)];
                if (frames.Length > 0)
                    break;
                await Task.Delay(20);
            }
            while (timeout.Elapsed < TimeSpan.FromSeconds(4));

            if (frames.Length == 0 || !frames.All(f => f.WorklogFrame!.Current.Outcome == expected))
                throw new InvalidOperationException(
                    $"D141 {tool}: expected {expected}; actual: " +
                    string.Join(", ", frames.Select(f => f.WorklogFrame!.Current.Outcome?.ToString() ?? "null")));
            return frames[^1];
        }

        var deliveryFailure = new WorklogOutcome(WorklogFailureKind.DeliveryGate,
            "Teslim kontrolü eksik kanıt nedeniyle gönderimi durdurdu.",
            "Kanıt dosyaları güncellenince tekrar denenebilir.");
        var deliveryBlocked = new WorklogOutcome(WorklogFailureKind.DeliveryGate,
            "Teslim kontrolü gönderimi durdurdu; ayrıntılar teknik kayıtta.", null);

        foreach (var tool in new[] { "talvora_git_run", "talvora_dotnet_build" })
        {
            await CheckAsync(tool, _ => throw new McpException(
                "TALVORA_DELIVERY_GATE_BLOCKED: Context7 evidence is missing in HEAD: .context7/verification.json"),
                deliveryFailure);
            await CheckAsync(tool, _ => throw new McpException(
                "TALVORA_DELIVERY_GATE_BLOCKED: Context7 push requires a current branch."), deliveryBlocked);
        }

        await CheckAsync("talvora_git_run", _ => ValueTask.FromResult(Failure(new
        {
            success = false,
            standardError = "TALVORA_DELIVERY_GATE_BLOCKED: A Git project root is required before Talvora can publish or push a project.",
        })), deliveryBlocked);
        await CheckAsync("talvora_git_run", _ => ValueTask.FromResult(Failure(new
        {
            success = false,
            standardError = "TALVORA_DELIVERY_GATE_BLOCKED",
        })), deliveryBlocked);

        var commandFailure = new WorklogOutcome(WorklogFailureKind.Other, "Komut 3 çıkış koduyla bitti.", null);
        var command = new
        {
            exitCode = 3, timedOut = false,
            standardError = "\u001b[31;1mWrite-Error: \u001b[31;1mdenetim deneme hatası\u001b[0m\r\n",
        };
        var powershell = await CheckAsync("talvora_run_powershell",
            _ => ValueTask.FromResult(Failure(command)), commandFailure);
        var process = await CheckAsync("talvora_run_process",
            _ => ValueTask.FromResult(Failure(command)), commandFailure);
        if (process.Evidence?.Result != powershell.Evidence?.Result ||
            process.Evidence?.Result?.Contains("denetim deneme hatası", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("D141 run_process must retain the same error line as run_powershell.");
        var noError = await CheckAsync("talvora_run_process",
            _ => ValueTask.FromResult(Failure(new { exitCode = 3, timedOut = false })), commandFailure);
        if (noError.Evidence?.Result != "Sonuç: tamamlanamadı  //  kod 3")
            throw new InvalidOperationException($"D141 run_process without stderr: '{noError.Evidence?.Result}'.");

        var timeoutOutcome = await WorklogFollower.FollowProcessAsync(
            async ct =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { }
                return (int?)null;
            },
            null, WorklogFollower.JobKind.Other, _ => { }, DateTimeOffset.UtcNow,
            TimeSpan.FromMilliseconds(10), TimeSpan.Zero, CancellationToken.None);
        if (!timeoutOutcome.TimedOut || timeoutOutcome.Title != "İzleme süresi doldu" ||
            timeoutOutcome.Reason != "İş 2 saatlik izleme süresinde bitmedi; arka planda sürüyor olabilir.")
            throw new InvalidOperationException($"D141 tracking limit: {timeoutOutcome}.");

        const string green = """
            CI d5f1c1d (bingoweb/Talvora-MCP):
            ✓ windows-ci (5 dk 9 sn)
            Sonuç: yeşil (tüm çalışmalar başarılı).
            Çalışma: https://github.com/bingoweb/Talvora-MCP/actions/runs/45482640778
            EXIT:0
            """;
        var temporary = Path.Combine(Path.GetTempPath(), "talvora-d141-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(temporary, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        Directory.CreateDirectory(Path.Combine(workspace, "artifacts"));
        try
        {
            const string relative = "artifacts/stale-ci.log";
            var logPath = Path.GetFullPath(Path.Combine(workspace, relative));
            await File.WriteAllTextAsync(logPath, green);
            File.SetLastWriteTimeUtc(logPath, DateTime.UtcNow.AddHours(-1));
            var startInfo = new ProcessStartInfo(@"C:\Program Files\PowerShell\7\pwsh.exe")
            {
                WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 2" })
                startInfo.ArgumentList.Add(arg);
            var args = new Dictionary<string, JsonElement>
            {
                ["executable"] = JsonSerializer.SerializeToElement(
                    @"C:\Users\tayla\.claude\hooks\ci-bekle\bin\ci-bekle.exe"),
                ["arguments"] = JsonSerializer.SerializeToElement(new[]
                {
                    "--repo-dir", workspace, "--commit", "d5f1c1d",
                    "--require-step", "Validate build and all test suites (including SourceEdit)", "--log", relative,
                }),
                ["workingDirectory"] = JsonSerializer.SerializeToElement(workspace),
            };
            var ciMessages = new ConcurrentQueue<DesktopProgressMessage>();
            await using var ciNotifier = CreateNotifier(ciMessages);
            using var job = Process.Start(startInfo)!;
            await ciNotifier.RunToolCallAsync<object>("talvora_user_process_start", args,
                _ => ValueTask.FromResult<object>(new { success = true, processId = job.Id }),
                CancellationToken.None, "/mcp/dev", "ChatGPT");
            await job.WaitForExitAsync();
            for (var i = 0; i < 80 && !ciMessages.Any(m =>
                m.Kind is DesktopProgressKind.Completed or DesktopProgressKind.Failed or DesktopProgressKind.Cancelled); i++)
                await Task.Delay(50);
            var terminal = ciMessages.LastOrDefault(m =>
                m.Kind is DesktopProgressKind.Completed or DesktopProgressKind.Failed or DesktopProgressKind.Cancelled);
            if (terminal?.Kind != DesktopProgressKind.Cancelled ||
                terminal.Title != "GitHub denetiminin sonucu alınamadı" ||
                ciMessages.Any(m => m.Title == "GitHub denetimi geçti"))
                throw new InvalidOperationException($"D141 stale CI log: {terminal?.Kind} '{terminal?.Title}'.");
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }

        var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var gitea = await File.ReadAllTextAsync(Path.Combine(repository, "src", "Talvora.Tray", "GiteaTrayClient.cs"));
        if (!gitea.Contains("ChatGPT'ye açılan güvenli tünel kurulamadı.", StringComparison.Ordinal) ||
            gitea.Contains("güvenli tüneli kurulamadı", StringComparison.Ordinal))
            throw new InvalidOperationException("D141 tunnel-only failure must use the corrected Turkish sentence.");

        Console.WriteLine("D141_REAL_REASONS_GREEN");
    }
}
