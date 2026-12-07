using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Talvora.Shared;

public static class InteractiveUserProcessRunner
{
    private static readonly TimeSpan StaleRunRetention =
        TimeSpan.FromHours(24);

    private sealed record Request(
        string Executable,
        string WorkingDirectory,
        IReadOnlyList<string> Arguments,
        IReadOnlyDictionary<string, string?> Environment,
        string StandardOutputPath,
        string StandardErrorPath,
        bool CloseStandardInput,
        string? StandardInputPath,
        ulong MaximumRawBytes);

    private sealed record Result(
        int ExitCode,
        string? Error,
        long ElapsedMilliseconds,
        ulong StandardOutputBytes,
        ulong StandardErrorBytes,
        ulong StandardOutputBytesDropped,
        ulong StandardErrorBytesDropped);

    public static async Task<ProcessExecutionResult> RunAsync(
        string executable,
        string workingDirectory,
        IEnumerable<string>? arguments = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        int timeoutSeconds = 0,
        CancellationToken cancellationToken = default,
        int maxCapturedCharactersPerStream =
            ProcessRunner.DefaultMaximumCapturedCharacters,
        InteractiveUserContext? interactiveUser = null,
        bool discardStandardError = false,
        Action<string>? onStandardOutputSnapshot = null,
Action<CodexCliEventResult>? onCodexProgress = null,
        Action<ClaudeCliProgress>? onClaudeProgress = null,
        bool closeStandardInput = false,
        string? claudeWorkspaceRoot = null,
        Action<int, DateTimeOffset>? onStarted = null,
        string? standardInputText = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        if (maxCapturedCharactersPerStream <= 0 ||
            maxCapturedCharactersPerStream >
            ProcessRunner.AbsoluteMaximumCapturedCharacters)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCapturedCharactersPerStream));
        }

        var context = interactiveUser ??
            WindowsSessionLauncher.GetDefaultInteractiveUser();
        if (interactiveUser is not null)
        {
            var current = WindowsSessionLauncher.GetActiveUserForSession(
                context.SessionId);
            if (!string.Equals(current.Sid, context.Sid,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException(
                    "The Windows user session identity changed before launch.");
            }
        }
        var runsRoot = GetSecureRunsRoot();
        Directory.CreateDirectory(runsRoot);
        if (!TalvoraOwnedTempCleanup.IsDirectoryPathReparseSafe(
                Path.GetDirectoryName(runsRoot)!, runsRoot))
        {
            throw new InvalidOperationException(
                "Interactive run storage contains a reparse point.");
        }
        CleanupStaleRunDirectories(runsRoot);
        var runRoot = CreateProtectedRunDirectory(runsRoot, context.Sid);

        var leasePath = Path.Combine(runRoot, "active.lock");
        var requestPath = Path.Combine(runRoot, "request.json");
        var stdoutPath = Path.Combine(runRoot, "stdout.txt");
        var stderrPath = Path.Combine(runRoot, "stderr.txt");
        var stdoutRawPath = Path.Combine(runRoot, "stdout.raw");
        var stderrRawPath = Path.Combine(runRoot, "stderr.raw");
        var resultPath = Path.Combine(runRoot, "result.json");
        var stdinPath = standardInputText is null
            ? null : Path.Combine(runRoot, "stdin.txt");
        var progressPath = onCodexProgress is null
            ? null
            : Path.Combine(runRoot, "codex-progress.json");

        var claudeProgressPath = onClaudeProgress is null
            ? null : Path.Combine(runRoot, "claude-progress.json");
        var requestedArguments = arguments?.ToArray() ?? [];
        var request = new Request(
            executable,
            Path.GetFullPath(workingDirectory),
            requestedArguments,
            environment is null
                ? new Dictionary<string, string?>()
                : new Dictionary<string, string?>(environment),
            stdoutRawPath,
            stderrRawPath,
            closeStandardInput,
            stdinPath,
            1_073_741_824);

        FileStream? runLease = null;
        try
        {
            runLease = new FileStream(
                leasePath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.Read);

            if (stdinPath is not null)
            {
                await File.WriteAllTextAsync(
                    stdinPath,
                    standardInputText!,
                    new UTF8Encoding(false),
                    cancellationToken).ConfigureAwait(false);
            }

            await File.WriteAllTextAsync(
                requestPath,
                JsonSerializer.Serialize(request),
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);

            var launch = WindowsSessionLauncher.StartProcess(
                UserRunnerLocator.Resolve(),
                ["run", "--request", requestPath],
                context.SessionId,
                runRoot,
                environment: null,
                visible: false,
                newConsole: false,
                expectedUserSid: interactiveUser?.Sid);

            using var process = Process.GetProcessById(launch.ProcessId);
            try
            {
                onStarted?.Invoke(launch.ProcessId,
                    new DateTimeOffset(process.StartTime).ToUniversalTime());
            }
            catch
            {
                TryKill(process);
                await WaitForExitBestEffortAsync(process).ConfigureAwait(false);
                throw;
            }
            using var timeoutCts = timeoutSeconds > 0
                ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds))
                : new CancellationTokenSource();
            using var linkedCts =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    timeoutCts.Token);
            using var stdoutReader = new StreamReader(
                new TailingFileStream(stdoutRawPath, () => process.HasExited), ConsoleOutputEncoding.Instance);
            using var stderrReader = new StreamReader(
                new TailingFileStream(stderrRawPath, () => process.HasExited), ConsoleOutputEncoding.Instance);
            var stdoutPump = ProcessOutputPump.PumpToUtf8FileAsync(
                stdoutReader, stdoutPath, maxCapturedCharactersPerStream, linkedCts.Token,
                progressPath, claudeProgressPath, claudeWorkspaceRoot);
            var stderrPump = ProcessOutputPump.PumpToUtf8FileAsync(
                stderrReader, stderrPath, discardStandardError ? 0 : maxCapturedCharactersPerStream,
                linkedCts.Token);
            using var progressCts = new CancellationTokenSource();
            var progressMonitor = onStandardOutputSnapshot is null
                ? Task.CompletedTask
                : MonitorStandardOutputAsync(
                    stdoutPath, onStandardOutputSnapshot, progressCts.Token);
            var codexMonitor = onCodexProgress is null
                ? Task.CompletedTask
                : MonitorCodexProgressAsync(
                    progressPath!, onCodexProgress, progressCts.Token);

            var claudeMonitor = onClaudeProgress is null
                ? Task.CompletedTask
                : MonitorClaudeProgressAsync(claudeProgressPath!, onClaudeProgress, progressCts.Token);

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(linkedCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                timeoutSeconds > 0 &&
                timeoutCts.IsCancellationRequested &&
                !cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                TryKill(process);
                await WaitForExitBestEffortAsync(process).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                await WaitForExitBestEffortAsync(process).ConfigureAwait(false);
                throw;
            }
            finally
            {
                try
                {
                    await Task.WhenAll(stdoutPump, stderrPump).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                finally
                {
                    progressCts.Cancel();
                    try
                    {
                        await progressMonitor.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected when the interactive process exits.
                    }
                    try
                    {
                        await codexMonitor.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected when the interactive process exits.
                    }
                    try { await claudeMonitor.ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    if (onClaudeProgress is not null)
                    {
                        TryReadClaudeProgress(claudeProgressPath!, onClaudeProgress);
                    }
                    if (onCodexProgress is not null)
                    {
                        TryReadCodexProgress(progressPath!, onCodexProgress);
                    }
                }
            }

            var stdoutPumpResult = stdoutPump.IsCompletedSuccessfully ? stdoutPump.Result : null;
            var stderrPumpResult = stderrPump.IsCompletedSuccessfully ? stderrPump.Result : null;
            Result? result = null;
            // A timed-out helper may leave an incomplete result document.
            // Report the timeout using the already bounded partial output.
            if (!timedOut && File.Exists(resultPath))
            {
                result = JsonSerializer.Deserialize<Result>(
                    await TextFileStore.ReadBoundedAsync(
                        resultPath, 64 * 1024,
                        cancellationToken).ConfigureAwait(false));
            }
            await AppendRawCapMarkerAsync(stdoutPath, result?.StandardOutputBytesDropped ?? 0,
                cancellationToken).ConfigureAwait(false);
            await AppendRawCapMarkerAsync(stderrPath, result?.StandardErrorBytesDropped ?? 0,
                cancellationToken).ConfigureAwait(false);
            var stdoutCapture =
                await BoundedTextCapture.ReadFileAsync(
                    stdoutPath,
                    maxCapturedCharactersPerStream,
                    cancellationToken).ConfigureAwait(false);
            var stderrCapture =
                await BoundedTextCapture.ReadFileAsync(
                    stderrPath,
                    maxCapturedCharactersPerStream,
                    cancellationToken).ConfigureAwait(false);
            var stdout = stdoutCapture.Text;
            var stderr = stderrCapture.Text;
            onStandardOutputSnapshot?.Invoke(stdout);

            if (timedOut)
            {
                return new ProcessExecutionResult(
                    -1,
                    stdout,
                    stderr,
                    true,
                    launch.ProcessId,
                    executable,
                    Path.GetFullPath(workingDirectory),
                    requestedArguments,
                    timeoutSeconds * 1000L,
                    stdoutCapture.Truncated || stdoutPumpResult?.Truncated == true,
                    stderrCapture.Truncated || stderrPumpResult?.Truncated == true,
                    false,
                    stdoutPumpResult?.TotalCharacters ?? stdoutCapture.TotalCharacters,
                    stderrPumpResult?.TotalCharacters ?? stderrCapture.TotalCharacters);
            }

            if (result is null)
            {
                throw new InvalidOperationException(
                    "Interactive user command finished without a result document.");
            }

            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                // The helper may return an exception message after the
                // bounded stderr capture. Do not let it bypass the limit.
                var remaining = Math.Max(0,
                    maxCapturedCharactersPerStream - stderr.Length);
                var safeError = result.Error.Length > remaining
                    ? result.Error[..remaining]
                    : result.Error;
                stderr = string.IsNullOrWhiteSpace(stderr)
                    ? safeError
                    : stderr + Environment.NewLine + safeError;
            }

            return new ProcessExecutionResult(
                result.ExitCode,
                stdout,
                stderr,
                false,
                launch.ProcessId,
                executable,
                Path.GetFullPath(workingDirectory),
                requestedArguments,
                result.ElapsedMilliseconds,
                stdoutCapture.Truncated || stdoutPumpResult?.Truncated == true || result.StandardOutputBytesDropped > 0,
                stderrCapture.Truncated || stderrPumpResult?.Truncated == true || result.StandardErrorBytesDropped > 0 ||
                    stderr.Length >= maxCapturedCharactersPerStream,
                false,
                stdoutPumpResult?.TotalCharacters ?? stdoutCapture.TotalCharacters,
                stderrPumpResult?.TotalCharacters ?? stderrCapture.TotalCharacters);
        }
        finally
        {
            runLease?.Dispose();

            if (stdinPath is not null)
            {
                try { File.Delete(stdinPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            try
            {
                TalvoraOwnedTempCleanup.TryDeleteStaleEntry(
                    runsRoot, runRoot, DateTimeOffset.MaxValue, out _);
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task AppendRawCapMarkerAsync(string path, ulong droppedBytes, CancellationToken cancellationToken)
    {
        if (droppedBytes == 0) { return; }
        var marker = Environment.NewLine +
            FormattableString.Invariant($"...[Talvora raw output cap reached: droppedBytes={droppedBytes}]...") +
            Environment.NewLine;
        await File.AppendAllTextAsync(path, marker, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    private static async Task MonitorClaudeProgressAsync(
        string path, Action<ClaudeCliProgress> observer, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TryReadClaudeProgress(path, observer);
            await Task.Delay(600, token).ConfigureAwait(false);
        }
    }

    private static void TryReadClaudeProgress(string path, Action<ClaudeCliProgress> observer)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 2 * 1024 * 1024) { return; }
            var value = JsonSerializer.Deserialize<ClaudeCliProgress>(File.ReadAllText(path, Encoding.UTF8));
            if (value is not null) { observer(value); }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private static async Task MonitorCodexProgressAsync(
        string path,
        Action<CodexCliEventResult> observer,
        CancellationToken cancellationToken)
    {
        string? previous = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var latest = TryReadCodexProgress(path, observer, previous);
            if (latest is not null) { previous = latest; }
            await Task.Delay(600, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string? TryReadCodexProgress(
        string path,
        Action<CodexCliEventResult> observer,
        string? previous = null)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024)
            {
                return null;
            }
            var json = File.ReadAllText(path, Encoding.UTF8);
            if (json == previous) { return json; }
            var progress = JsonSerializer.Deserialize<CodexCliEventResult>(json);
            if (progress is not null && progress.HasEvents)
            {
                observer(progress);
            }
            return json;
        }
        catch (Exception ex) when (
            ex is FileNotFoundException or DirectoryNotFoundException or
            IOException or JsonException)
        {
            return null;
        }
    }

    private static async Task MonitorStandardOutputAsync(
        string path,
        Action<string> observer,
        CancellationToken cancellationToken)
    {
        long previousLength = -1;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096, useAsync: true);
                var length = Math.Min(stream.Length, 256 * 1024L);
                if (length > 0 && length != previousLength)
                {
                    var bytes = new byte[(int)length];
                    await stream.ReadExactlyAsync(
                        bytes, cancellationToken).ConfigureAwait(false);
                    observer(Encoding.UTF8.GetString(bytes));
                    previousLength = length;
                }
            }
            catch (Exception ex) when (
                ex is FileNotFoundException or DirectoryNotFoundException or
                IOException)
            {
                // The helper may not have opened its pipes yet.
            }
            await Task.Delay(600, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string GetSecureRunsRoot() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Talvora", "InteractiveRuns");

    private static string CreateProtectedRunDirectory(string runsRoot, string userSid)
    {
        if (!TalvoraOwnedTempCleanup.IsDirectoryPathReparseSafe(
                runsRoot, runsRoot))
        {
            throw new InvalidOperationException(
                "Interactive run root contains a reparse point.");
        }
        var runRoot = Path.Combine(runsRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runRoot);
        ProtectDirectory(runRoot, userSid);
        return runRoot;
    }

    public static void ProtectDirectory(string path, string userSid)
    {
        Directory.CreateDirectory(path);
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None,
            AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(userSid),
            FileSystemRights.Modify, inherit, PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(sec);
    }

    private static void CleanupStaleRunDirectories(string runsRoot)
    {
        try
        {
            TalvoraOwnedTempCleanup.CleanupGuidDirectories(
                runsRoot, DateTimeOffset.UtcNow - StaleRunRetention,
                CancellationToken.None, candidateFilter: directory =>
                {
                    var lease = Path.Combine(directory, "active.lock");
                    if (!File.Exists(lease)) { return true; }
                    try
                    {
                        using var stream = new FileStream(
                            lease, FileMode.Open, FileAccess.Read, FileShare.None);
                        return true;
                    }
                    catch (Exception ex) when (ex is IOException or
                        UnauthorizedAccessException)
                    {
                        return false;
                    }
                });
        }
        catch (Exception ex) when (
            ex is IOException or
            UnauthorizedAccessException or
            DirectoryNotFoundException or
            ArgumentException or
            NotSupportedException)
        {
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or
            System.ComponentModel.Win32Exception)
        {
        }
    }

    private static async Task WaitForExitBestEffortAsync(Process process)
    {
        if (process.HasExited)
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (
            ex is OperationCanceledException or InvalidOperationException)
        {
        }
    }

}
