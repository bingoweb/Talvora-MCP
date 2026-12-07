using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using Talvora.Shared;

internal static partial class SmokeScenarios
{
    internal static async Task RunSharedInfrastructureAsync(
        IReadOnlyDictionary<string, McpClientTool>? byName = null)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "Talvora-Shared-Smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            await RunPrivacySecurityAsync(root);

            if (byName is not null)
            {
                var context7 = byName["talvora_context7_docs"];
                const string context7Question =
                    "HttpClient Timeout and HttpMessageHandler for tests with a capped response read";
                var evidencePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Talvora", "Context7", $"lookups-{DateTime.UtcNow:yyyy-MM-dd}.jsonl");
                var askedToday = false;
                try
                {
                    var evidence = await SmokeSupport.ReadToolText(byName["talvora_read_text"], evidencePath);
                    askedToday = evidence.Split('\n').Any(line =>
                        line.Contains("\"caller\":\"Talvora.Smoke\"", StringComparison.Ordinal) &&
                        line.Contains("\"libraryId\":\"/dotnet/docs\"", StringComparison.Ordinal) &&
                        line.Contains("\"status\":200", StringComparison.Ordinal) &&
                        line.Contains(context7Question, StringComparison.Ordinal));
                }
                catch (Exception)
                {
                    // Before the first lookup of the UTC day, the ledger may not exist.
                }

                if (!askedToday)
                {
                    var answer = await SmokeSupport.EnsureSuccess(context7, new()
                    {
                        ["libraryId"] = "/dotnet/docs",
                        ["query"] = context7Question,
                    });
                    if (answer.StructuredContent is not { } answerJson ||
                        !answerJson.TryGetProperty("text", out var answerText) ||
                        string.IsNullOrWhiteSpace(answerText.GetString()))
                        throw new InvalidOperationException("CTX1 live Context7 lookup returned no text.");

                    var evidenceFound = false;
                    for (var attempt = 0; attempt < 30; attempt++)
                    {
                        try
                        {
                            var evidence = await SmokeSupport.ReadToolText(byName["talvora_read_text"], evidencePath);
                            if (evidence.Contains(context7Question, StringComparison.Ordinal))
                            {
                                evidenceFound = true;
                                break;
                            }
                        }
                        catch (Exception) when (attempt < 29)
                        {
                            // The ledger writer is asynchronous; the first read may race the flush.
                        }
                        await Task.Delay(100);
                    }
                    if (!evidenceFound)
                        throw new InvalidOperationException("CTX1 live Context7 question was not recorded.");

                    const string missingId = "/talvora-smoke/does-not-exist";
                    var missing = await SmokeSupport.EnsureError(context7, new()
                    {
                        ["libraryId"] = missingId,
                        ["query"] = context7Question,
                    });
                    if (!missing.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>()
                        .Any(block => block.Text.Contains(missingId, StringComparison.Ordinal)))
                        throw new InvalidOperationException("CTX1 live Context7 404 did not name the library.");
                }

                var tailTool = byName["talvora_tail_text"];
                var tailPath = Path.Combine(root, "tail-wait.log");
                await File.WriteAllTextAsync(tailPath, "Starting" + Environment.NewLine);
                var writer = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(3));
                    await File.AppendAllTextAsync(tailPath, "Hepsi geçti." + Environment.NewLine);
                });
                var waitTimer = Stopwatch.StartNew();
                try
                {
                    var matched = await SmokeSupport.EnsureSuccess(tailTool, new()
                    {
                        ["path"] = tailPath,
                        ["lineCount"] = 10,
                        ["waitForPattern"] = @"^Hepsi geçti\.$",
                        ["waitSeconds"] = 10,
                    });
                    waitTimer.Stop();
                    if (waitTimer.Elapsed < TimeSpan.FromSeconds(3) ||
                        waitTimer.Elapsed > TimeSpan.FromSeconds(6) ||
                        matched.StructuredContent is not { } matchedJson ||
                        !matchedJson.GetProperty("text").GetString()!
                            .Contains("Hepsi geçti.", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("TW1 matching tail wait did not return in 3-6 seconds.");
                    }
                }
                finally
                {
                    await writer;
                }

                waitTimer.Restart();
                var unmatched = await SmokeSupport.EnsureSuccess(tailTool, new()
                {
                    ["path"] = tailPath,
                    ["lineCount"] = 10,
                    ["waitForPattern"] = "^never-matches$",
                    ["waitSeconds"] = 4,
                });
                waitTimer.Stop();
                if (waitTimer.Elapsed < TimeSpan.FromSeconds(3.5) ||
                    waitTimer.Elapsed > TimeSpan.FromSeconds(7) ||
                    unmatched.StructuredContent is not { } unmatchedJson ||
                    !unmatchedJson.GetProperty("text").GetString()!
                        .Contains("Hepsi geçti.", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("TW1 unmatched tail wait did not expire near waitSeconds.");
                }

                await SmokeSupport.EnsureError(tailTool, new()
                {
                    ["path"] = tailPath,
                    ["waitForPattern"] = "any",
                    ["waitSeconds"] = 101,
                });
            }

            var batchPath = Path.Combine(root, "args.cmd");
            await File.WriteAllTextAsync(
                batchPath,
                "@echo off\r\n" +
                "setlocal DisableDelayedExpansion\r\n" +
                "set \"ARG1=%~1\"\r\n" +
                "set \"ARG2=%~2\"\r\n" +
                "set \"ARG3=%~3\"\r\n" +
                "set \"ARG4=%~4\"\r\n" +
                "set \"ARG5=%~5\"\r\n" +
                "set \"ARG6=%~6\"\r\n" +
                "set \"ARG7=%~7\"\r\n" +
                "set \"ARG8=%~8\"\r\n" +
                "set ARG1\r\n" +
                "set ARG2\r\n" +
                "set ARG3\r\n" +
                "set ARG4\r\n" +
                "set ARG5\r\n" +
                "set ARG7\r\n" +
                "set ARG8\r\n");

            var batch = await ProcessRunner.RunAsync(
                batchPath,
                root,
                ["alpha beta", "a&b", "%PATH%", "x!y", "(z)", "", @"C:\tail\", "a|b"],
                timeoutSeconds: 30);

            if (batch.ExitCode != 0 ||
                !batch.StandardOutput.Contains("ARG1=alpha beta", StringComparison.Ordinal) ||
                !batch.StandardOutput.Contains("ARG2=a&b", StringComparison.Ordinal) ||
                !batch.StandardOutput.Contains("ARG3=%PATH%", StringComparison.Ordinal) ||
                !batch.StandardOutput.Contains("ARG4=x!y", StringComparison.Ordinal) ||
                !batch.StandardOutput.Contains("ARG5=(z)", StringComparison.Ordinal) ||
                !batch.StandardOutput.Contains(@"ARG7=C:\tail\", StringComparison.Ordinal) ||
                !batch.StandardOutput.Contains("ARG8=a|b", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "ProcessRunner did not preserve batch-file arguments.");
            }

            var embeddedQuoteBatch = await ProcessRunner.RunAsync(
                batchPath,
                root,
                ["a\"b", "normal", "a<b", "a>b", "a&&b", "six", "seven", "eight"],
                timeoutSeconds: 30);

            if (embeddedQuoteBatch.ExitCode != 0 ||
                !embeddedQuoteBatch.StandardOutput.Contains("ARG1=a\"\"b", StringComparison.Ordinal) ||
                !embeddedQuoteBatch.StandardOutput.Contains("ARG2=normal", StringComparison.Ordinal) ||
                !embeddedQuoteBatch.StandardOutput.Contains("ARG3=a<b", StringComparison.Ordinal) ||
                !embeddedQuoteBatch.StandardOutput.Contains("ARG4=a>b", StringComparison.Ordinal) ||
                !embeddedQuoteBatch.StandardOutput.Contains("ARG5=a&&b", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "ProcessRunner did not preserve batch argument boundaries around an embedded quote. " +
                    $"ExitCode={embeddedQuoteBatch.ExitCode}; " +
                    $"stdout={embeddedQuoteBatch.StandardOutput}; " +
                    $"stderr={embeddedQuoteBatch.StandardError}");
            }

            var runnerFolder = Path.Combine(root, "interactive");
            Directory.CreateDirectory(runnerFolder);
            var runnerPath = Environment.GetEnvironmentVariable("TALVORA_USER_RUNNER_PATH");
            if (string.IsNullOrWhiteSpace(runnerPath) || !File.Exists(runnerPath))
            {
                throw new InvalidOperationException(
                    $"talvora-user-runner.exe is missing: {runnerPath}; run cargo build --release --locked");
            }
            var pwsh = CommandResolver.Resolve(["pwsh.exe", "pwsh"], [@"C:\Program Files\PowerShell\7\pwsh.exe"])
                ?? throw new InvalidOperationException("PowerShell 7 was not found.");
            var relayFolder = Path.Combine(root, "relay");
            Directory.CreateDirectory(relayFolder);
            async Task CheckRelayAsync(
                string executable, string[] arguments, string? stdin,
                int expectedExit, string[] expectedOutput, string expectedError,
                bool exactOutput)
            {
                var identity = Guid.NewGuid().ToString("N");
                var prefix = "talvora-relay-smoke-" + identity;
                var requestPath = Path.Combine(relayFolder, identity + "-request.json");
                var childPidPath = Path.Combine(relayFolder, identity + "-pid.txt");
                var exitPath = Path.Combine(relayFolder, identity + "-exit.txt");
                var request = new UserJobRelay.UserJobRequest(
                    executable, root, arguments, new Dictionary<string, string?>(),
                    false, prefix + "-in", prefix + "-out", prefix + "-err",
                    childPidPath, exitPath);
                await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(request));
                using var inputPipe = new NamedPipeServerStream(prefix + "-in",
                    PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                using var outputPipe = new NamedPipeServerStream(prefix + "-out",
                    PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                using var errorPipe = new NamedPipeServerStream(prefix + "-err",
                    PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var connected = Task.WhenAll(
                    inputPipe.WaitForConnectionAsync(connectTimeout.Token),
                    outputPipe.WaitForConnectionAsync(connectTimeout.Token),
                    errorPipe.WaitForConnectionAsync(connectTimeout.Token));
                var running = ProcessRunner.RunAsync(UserRunnerLocator.Resolve(), root,
                    ["relay", "--request", requestPath], timeoutSeconds: 60);
                try
                {
                    var first = await Task.WhenAny(running, connected);
                    if (first == running && !connected.IsCompletedSuccessfully)
                    {
                        var earlyResult = await running;
                        throw new InvalidOperationException(
                            $"D55: relay exited before connecting. Exit={earlyResult.ExitCode}; stderr={earlyResult.StandardError}");
                    }
                    await connected;
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("D55: relay did not connect all three pipes within 10 seconds.", ex);
                }

                using (var writer = new StreamWriter(
                    inputPipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: false))
                {
                    if (stdin is not null)
                        await writer.WriteLineAsync(stdin);
                    await writer.FlushAsync();
                }
                using var stdoutReader = new StreamReader(outputPipe, Encoding.UTF8);
                using var stderrReader = new StreamReader(errorPipe, Encoding.UTF8);
                var captured = await Task.WhenAll(
                    stdoutReader.ReadToEndAsync(), stderrReader.ReadToEndAsync())
                    .WaitAsync(TimeSpan.FromSeconds(15));
                var code = (await running.WaitAsync(TimeSpan.FromSeconds(15))).ExitCode;
                var stdout = captured[0].Trim();
                var stderr = captured[1].Trim();
                if (code != expectedExit ||
                    (exactOutput
                        ? stdout != expectedOutput[0]
                        : expectedOutput.Any(line => !stdout.Contains(line, StringComparison.Ordinal))) ||
                    stderr != expectedError ||
                    !File.Exists(exitPath) ||
                    !int.TryParse(await File.ReadAllTextAsync(exitPath), out var savedExit) ||
                    savedExit != expectedExit ||
                    !File.Exists(childPidPath) ||
                    !int.TryParse(await File.ReadAllTextAsync(childPidPath),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var childPid) ||
                    childPid <= 0)
                {
                    throw new InvalidOperationException(
                        $"D55: relay streams, exit code or child PID were incorrect. Exit={code}; stdout={stdout}; stderr={stderr}");
                }
            }
            await CheckRelayAsync(pwsh,
                ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                 "$line = [Console]::In.ReadLine(); [Console]::Out.WriteLine('got:' + $line); [Console]::Error.WriteLine('relay-err'); exit 3"],
                "ping", 3, ["got:ping"], "relay-err", exactOutput: true);
            await CheckRelayAsync(batchPath,
                ["alpha beta", "a&b", "%PATH%", "x!y", "(z)", "", @"C:\tail\", "a|b"],
                null, 0,
                ["ARG1=alpha beta", "ARG2=a&b", "ARG3=%PATH%", "ARG4=x!y",
                 "ARG5=(z)", @"ARG7=C:\tail\", "ARG8=a|b"],
                "", exactOutput: false);

            async Task CheckInteractiveBatch(string[] arguments, string[] expected)
            {
                var requestPath = Path.Combine(runnerFolder, "request.json");
                var stdoutPath = Path.Combine(runnerFolder, "stdout.raw");
                await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(new
                {
                    Executable = batchPath,
                    WorkingDirectory = root,
                    Arguments = arguments,
                    Environment = new Dictionary<string, string?>(),
                    StandardOutputPath = stdoutPath,
                    StandardErrorPath = Path.Combine(runnerFolder, "stderr.raw"),
                    MaximumRawBytes = 1_073_741_824UL,
                    CloseStandardInput = true,
                    StandardInputPath = (string?)null,
                }), new UTF8Encoding(false));
                var run = await ProcessRunner.RunAsync(runnerPath, root,
                    ["run", "--request", requestPath], timeoutSeconds: 60);
                using var result = JsonDocument.Parse(
                    await File.ReadAllTextAsync(Path.Combine(runnerFolder, "result.json")));
                var output = File.Exists(stdoutPath) ? await File.ReadAllTextAsync(stdoutPath) : "";
                if (run.ExitCode != 0 || result.RootElement.GetProperty("ExitCode").GetInt32() != 0 ||
                    expected.Any(line => !output.Contains(line, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException("D52: the interactive runner did not preserve batch-file arguments.");
                }
            }
            await CheckInteractiveBatch(
                ["alpha beta", "a&b", "%PATH%", "x!y", "(z)", "", @"C:\tail\", "a|b"],
                ["ARG1=alpha beta", "ARG2=a&b", "ARG3=%PATH%", "ARG4=x!y", "ARG5=(z)", @"ARG7=C:\tail\", "ARG8=a|b"]);
            await CheckInteractiveBatch(
                ["a\"b", "normal", "a<b", "a>b", "a&&b", "six", "seven", "eight"],
                ["ARG1=a\"\"b", "ARG2=normal", "ARG3=a<b", "ARG4=a>b", "ARG5=a&&b"]);

            var powershell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");

            var timeout = await ProcessRunner.RunAsync(
                powershell,
                root,
                [
                    "-NoLogo",
                    "-NoProfile",
                    "-NonInteractive",
                    "-Command",
                    "Start-Sleep -Seconds 30",
                ],
                timeoutSeconds: 1);

            if (!timeout.TimedOut || timeout.ElapsedMilliseconds >= 15_000)
            {
                throw new InvalidOperationException(
                    "ProcessRunner timeout did not terminate the process promptly.");
            }

            const int boundedCaptureCharacters = 64 * 1024;
            var oversizedCharacterCount =
                boundedCaptureCharacters * 4;
            var boundedOutput = await ProcessRunner.RunAsync(
                powershell,
                root,
                [
                    "-NoLogo",
                    "-NoProfile",
                    "-NonInteractive",
                    "-Command",
                    $"[Console]::Out.Write('HEAD-MARKER' + ('x' * {oversizedCharacterCount}) + 'TAIL-MARKER')",
                ],
                timeoutSeconds: 30,
                maxCapturedCharactersPerStream:
                    boundedCaptureCharacters);
            if (boundedOutput.ExitCode != 0 ||
                !boundedOutput.StandardOutputTruncated ||
                boundedOutput.StandardOutputTotalCharacters <=
                    boundedCaptureCharacters ||
                !boundedOutput.StandardOutput.Contains(
                    "HEAD-MARKER",
                    StringComparison.Ordinal) ||
                !boundedOutput.StandardOutput.Contains(
                    "TAIL-MARKER",
                    StringComparison.Ordinal) ||
                !boundedOutput.StandardOutput.Contains(
                    "Talvora output truncated",
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "ProcessRunner bounded output capture contract failed.");
            }

            var descendantPidPath =
                Path.Combine(root, "drain-child.pid");
            var escapedPowerShell =
                powershell.Replace("'", "''", StringComparison.Ordinal);
            var escapedPidPath =
                descendantPidPath.Replace(
                    "'",
                    "''",
                    StringComparison.Ordinal);
            var inheritedHandleCommand =
                "$psi = [Diagnostics.ProcessStartInfo]::new();" +
                $"$psi.FileName = '{escapedPowerShell}';" +
                "$psi.UseShellExecute = $false;" +
                "$psi.CreateNoWindow = $true;" +
                "[void]$psi.ArgumentList.Add('-NoLogo');" +
                "[void]$psi.ArgumentList.Add('-NoProfile');" +
                "[void]$psi.ArgumentList.Add('-NonInteractive');" +
                "[void]$psi.ArgumentList.Add('-Command');" +
                "[void]$psi.ArgumentList.Add('Start-Sleep -Seconds 20');" +
                "$child = [Diagnostics.Process]::Start($psi);" +
                $"[IO.File]::WriteAllText('{escapedPidPath}', [string]$child.Id);" +
                "Write-Output 'parent-exit';";

            Process? descendant = null;
            try
            {
                var drain = await ProcessRunner.RunAsync(
                    powershell,
                    root,
                    [
                        "-NoLogo",
                        "-NoProfile",
                        "-NonInteractive",
                        "-Command",
                        inheritedHandleCommand,
                    ],
                    timeoutSeconds: 10);

                if (!drain.TimedOut ||
                    !drain.OutputDrainTimedOut ||
                    drain.ElapsedMilliseconds >= 15_000 ||
                    !drain.StandardOutput.Contains(
                        "parent-exit",
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"ProcessRunner output-drain deadline contract failed. " +
                        $"TimedOut={drain.TimedOut}, OutputDrainTimedOut={drain.OutputDrainTimedOut}, " +
                        $"ElapsedMilliseconds={drain.ElapsedMilliseconds}, Stdout={drain.StandardOutput}");
                }
            }
            finally
            {
                if (File.Exists(descendantPidPath) &&
                    int.TryParse(
                        await File.ReadAllTextAsync(descendantPidPath),
                        out var descendantPid))
                {
                    try
                    {
                        descendant =
                            Process.GetProcessById(descendantPid);
                        if (!descendant.HasExited)
                        {
                            descendant.Kill(entireProcessTree: true);
                            descendant.WaitForExit(5_000);
                        }
                    }
                    catch (ArgumentException)
                    {
                    }
                    finally
                    {
                        descendant?.Dispose();
                    }
                }
            }

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var cancellationStarted = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                _ = await ProcessRunner.RunAsync(
                    powershell,
                    root,
                    [
                        "-NoLogo",
                        "-NoProfile",
                        "-NonInteractive",
                        "-Command",
                        "Start-Sleep -Seconds 30",
                    ],
                    cancellationToken: cancellation.Token);
                throw new InvalidOperationException(
                    "ProcessRunner cancellation did not propagate.");
            }
            catch (OperationCanceledException)
            {
                cancellationStarted.Stop();
                if (cancellationStarted.Elapsed >= TimeSpan.FromSeconds(15))
                {
                    throw new InvalidOperationException(
                        "ProcessRunner cancellation cleanup took too long.");
                }
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
