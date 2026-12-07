using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using Talvora.Shared;
using Talvora.Tools;

namespace Talvora;

internal sealed partial class TalvoraDesktopProgressNotifier
{
    private const int MaximumEvidenceFiles = 16;
    private const int MaximumPreviewCharacters = DesktopProgressProtocol.MaximumCodeCharacters - 128;

    // The command belongs to technical evidence, not the visible 'fark' fact.
    private static string? VisibleFactOnly(string? summary)
    {
        if (summary is null || summary.StartsWith("Komut: ", StringComparison.Ordinal))
            return null;
        var command = summary.IndexOf("  //  Komut: ", StringComparison.Ordinal);
        return command >= 0 ? summary[..command] : summary;
    }

    private static DesktopProgressEvidence? BuildInitialEvidence(
        string? toolName,
        IDictionary<string, JsonElement>? arguments)
    {
        var normalized = NormalizeToolName(toolName);
        // File targets may be named up front; requested text is never an applied preview.
        if (normalized == "apply_patch")
            return BuildPatchEvidence(GetArgumentText(arguments, "patch"),
                GetArgumentText(arguments, "workspaceRoot")) is { } patch
                ? patch with { CodePreview = null } : null;
        if (IsSourceEditTool(normalized))
            return BuildStructuredEditEvidence(arguments) is { } edits
                ? edits with { CodePreview = null } : null;

        if (normalized is "dotnet_build" or "dotnet_test")
        {
            var target = GetArgumentText(arguments, "target");
            var configuration = GetArgumentText(arguments, "configuration");
            var summary = string.IsNullOrWhiteSpace(target)
                ? "Gerçek doğrulama çalışıyor."
                : $"Hedef: {target}";
            if (!string.IsNullOrWhiteSpace(configuration))
            {
                summary += $"  //  Yapı: {configuration}";
            }

            return new DesktopProgressEvidence(Summary: summary);
        }

        // WL5: the technical evidence names the program, not its flags or argument values.
        string? command = null;
        if (normalized == "git_run")
        {
            var subcommand = GitArgumentParser.GetSubcommand(GetArgumentArray(arguments, "arguments"));
            command = "git" + (string.IsNullOrWhiteSpace(subcommand) ? "" : " " + subcommand);
        }
        else if (normalized == "run_powershell")
        {
            command = "pwsh.exe";
        }
        else if (normalized is "user_run" or "run_process" or "job_start" or "user_process_start")
        {
            var executable = GetArgumentText(arguments, "executable").Replace('\\', '/');
            var file = Path.GetFileName(executable);
            var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(file))
                command = name switch
                {
                    "pwsh" or "powershell" => "pwsh.exe",
                    "npm" or "pnpm" or "yarn" or "bun" when
                        GetArgumentArray(arguments, "arguments") is { Count: >= 2 } args &&
                        args[0] == "run" && args[1] == "build" => name + " run build",
                    _ => file,
                };
        }
        return command is null ? null
            : new DesktopProgressEvidence(Summary: "Komut: " + command);
    }

    private static DesktopProgressEvidence? BuildTerminalEvidence<T>(
        DesktopProgressEvidence? initial, T result, string toolName,
        IDictionary<string, JsonElement>? arguments, TimeSpan elapsed)
    {
        try
        {
            var json = result is CallToolResult callToolResult &&
                callToolResult.StructuredContent is JsonElement structured
                    ? structured : JsonSerializer.SerializeToElement(result);
            if (IsSourceEditTool(toolName) && TryGetPropertyIgnoreCase(json, "transaction", out var transaction) &&
                transaction.ValueKind == JsonValueKind.Object) json = transaction;
            var resultSummary = DescribeStructuredResult(json, elapsed);
            var resultFiles = ExtractStructuredFiles(json);
            if (IsSourceEditTool(toolName))
            {
                var committed = TryGetPropertyIgnoreCase(json, "success", out var success) &&
                    success.ValueKind == JsonValueKind.True && result is not CallToolResult { IsError: true } &&
                    string.Equals(FactText(json, "status"), "committed", StringComparison.Ordinal);
                if (!committed)
                    return new DesktopProgressEvidence(
                        Summary: FactText(json, "status") == "rejected" ? "Değişiklik uygulanmadı" : null,
                        Result: resultSummary);
                var counts = ReceiptCounts(json);
                var notes = TryGetPropertyIgnoreCase(json, "files", out var receiptFiles) && receiptFiles.ValueKind == JsonValueKind.Array
                    ? string.Join(" · ", receiptFiles.EnumerateArray().Select(file => FactText(file, "changeSummary")).Where(text => !string.IsNullOrEmpty(text)).Distinct()) : null;
                var fact = $"{resultFiles.Count} dosya" +
                    (counts.Added is not null && counts.Removed is not null
                        ? $" · +{counts.Added} −{counts.Removed}" : "") +
                    (resultFiles.Count > 0 ? " · " + DescribeFactFiles(resultFiles) : "") +
                    (string.IsNullOrEmpty(notes) ? "" : " · " + notes);
                return new DesktopProgressEvidence(fact, resultFiles,
                    counts.Added, counts.Removed, CommittedPreview(json), resultSummary,
                    CodeChangeId: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        Encoding.UTF8.GetBytes(FactText(json, "transactionId") ?? fact))).ToLowerInvariant());
            }
            if (!TryDescribeFailure(result, toolName) && TryGetPropertyIgnoreCase(json, "codeEvidence", out var codeEvidence) &&
                codeEvidence.ValueKind == JsonValueKind.Object)
                return JsonSerializer.Deserialize<DesktopProgressEvidence>(codeEvidence.GetRawText(),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var succeeded = !TryDescribeFailure(result, toolName);
            var resultFact = succeeded
                ? DescribeWl5ResultFact(toolName, json, arguments) ??
                    DescribeResultFact(toolName, json)
                : toolName is "dotnet_build" or "dotnet_test" or "msbuild_run" or "test_report_summary"
                    ? DescribeResultFact(toolName, json) : null;
            if (succeeded)
                resultSummary = "Sonuç: " + (resultFact ??
                    "tamamlandı · " + WorklogSubject.FormatDuration(elapsed));
            else if (toolName is "run_powershell" or "user_run" or "run_process")
            {
                var errorLine = SelectFailedCommandErrorLine(FactText(json, "standardError"));
                if (errorLine is not null)
                {
                    resultFact = LimitEvidenceText(errorLine);
                    resultSummary = "Sonuç: " + resultFact;
                }
            }
            if (initial is null && resultSummary is null && resultFact is null && resultFiles.Count == 0)
                return null;
            var summary = resultFact;
            if (initial?.Summary is { } technical &&
                technical.StartsWith("Komut: ", StringComparison.Ordinal))
                summary = string.IsNullOrWhiteSpace(summary) ? technical : summary + "  //  " + technical;
            return new DesktopProgressEvidence(summary, resultFiles,
                CodePreview: initial?.CodePreview, Result: resultSummary);
        }
        catch
        {
            // Reporting remains best effort; never substitute requested counts for missing results.
            return null;
        }
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex FailedCommandAnsiPattern { get; }

    [GeneratedRegex(@"^\|\s*~+$", RegexOptions.CultureInvariant)]
    private static partial Regex FailedCommandMarkerPattern { get; }

    [GeneratedRegex(@"\b(?:error|errors|fail|failed|failure|failures|fatal|exception)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FailedCommandErrorPattern { get; }

    private static string? SelectFailedCommandErrorLine(string? standardError)
    {
        if (string.IsNullOrWhiteSpace(standardError))
            return null;

        var withoutAnsi = FailedCommandAnsiPattern.Replace(standardError, "");
        var lines = withoutAnsi.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.Trim())
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
        if (lines.Length == 0)
            return null;

        if (lines.Contains("Line |", StringComparer.Ordinal))
        {
            var marker = Array.FindLastIndex(lines, static line =>
                FailedCommandMarkerPattern.IsMatch(line));
            if (marker >= 0 && marker + 1 < lines.Length &&
                lines[marker + 1].StartsWith('|'))
            {
                var thrown = string.Join(" ", lines.Skip(marker + 1)
                    .TakeWhile(static line => line.StartsWith('|'))
                    .Select(static line => line[1..].TrimStart()));
                if (!string.IsNullOrEmpty(thrown))
                    return thrown;
            }
        }

        return lines.FirstOrDefault(static line =>
            !line.EndsWith("... ok", StringComparison.OrdinalIgnoreCase) &&
            (FailedCommandErrorPattern.IsMatch(line) ||
             new[] { "hata", "Hata", "HATA", "başarısız", "Başarısız", "BAŞARISIZ" }
                 .Any(word => line.Contains(word, StringComparison.Ordinal))))
            ?? lines[^1];
    }

    private static string? CommittedPreview(JsonElement json)
    {
        if (!TryGetPropertyIgnoreCase(json, "files", out var files) ||
            files.ValueKind != JsonValueKind.Array) return null;
        var snippets = files.EnumerateArray()
            .Select(file => FactText(file, "codePreview"))
            .Where(text => !string.IsNullOrEmpty(text)).ToArray();
        if (snippets.Length == 0) return null;
        var preview = string.Join("\n", snippets);
        if (preview.Length > MaximumPreviewCharacters)
            preview = preview[..MaximumPreviewCharacters] +
                "\n… (gösterim sınırı aşıldı; kalan kod bu kartta gösterilemiyor)";
        return preview;
    }

    private static DesktopProgressEvidence? BuildPatchEvidence(
        string patch,
        string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(patch))
        {
            return null;
        }

        var files = new List<string>();
        var preview = new List<string>();
        var fileCount = 0;
        string? unifiedOldPath = null;
        var added = 0;
        var removed = 0;

        foreach (var rawLine in patch.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.StartsWith("*** Update File: ", StringComparison.Ordinal) ||
                rawLine.StartsWith("*** Add File: ", StringComparison.Ordinal) ||
                rawLine.StartsWith("*** Delete File: ", StringComparison.Ordinal))
            {
                var separator = rawLine.IndexOf(": ", StringComparison.Ordinal);
                if (separator >= 0)
                {
                    fileCount++;
                    var path = rawLine[(separator + 2)..];
                    AddEvidenceFile(
                        files,
                        path,
                        workspaceRoot);
                    AddPreviewLine(
                        preview,
                        $"@@ FILE {NormalizeEvidencePath(path, workspaceRoot)}");
                }
                continue;
            }

            if (rawLine.StartsWith("--- ", StringComparison.Ordinal))
            {
                unifiedOldPath = rawLine[4..].Split('\t')[0].Trim('"');
                AddPreviewLine(preview, rawLine);
                continue;
            }
            if (rawLine.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var path = rawLine[4..].Split('\t')[0].Trim('"');
                if (path == "/dev/null") path = unifiedOldPath ?? string.Empty;
                if (path.StartsWith("a/", StringComparison.Ordinal) ||
                    path.StartsWith("b/", StringComparison.Ordinal)) path = path[2..];
                if (!string.IsNullOrWhiteSpace(path) && path != "/dev/null")
                {
                    fileCount++;
                    AddEvidenceFile(files, path, workspaceRoot);
                }
                AddPreviewLine(preview, rawLine);
                continue;
            }

            if (rawLine.StartsWith("@@", StringComparison.Ordinal) ||
                rawLine.StartsWith(' '))
            {
                AddPreviewLine(preview, rawLine);
                continue;
            }

            if (rawLine.StartsWith('+') &&
                !rawLine.StartsWith("+++", StringComparison.Ordinal))
            {
                added++;
                AddPreviewLine(preview, rawLine);
            }
            else if (rawLine.StartsWith('-') &&
                     !rawLine.StartsWith("---", StringComparison.Ordinal))
            {
                removed++;
                AddPreviewLine(preview, rawLine);
            }
        }

        var summary =
            $"{fileCount} dosya";
        return new DesktopProgressEvidence(
            Summary: summary,
            Files: files,
            CodePreview: JoinPreview(preview));
    }

    private static DesktopProgressEvidence? BuildStructuredEditEvidence(
        IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null ||
            !arguments.TryGetValue("changes", out var changes) ||
            changes.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var workspaceRoot = GetArgumentText(arguments, "workspaceRoot");
        var files = new List<string>();
        var preview = new List<string>();
        var fileCount = 0;
        var added = 0;
        var removed = 0;

        foreach (var change in changes.EnumerateArray())
        {
            if (change.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var path = TryGetPropertyIgnoreCase(
                    change,
                    "path",
                    out var pathElement) &&
                pathElement.ValueKind == JsonValueKind.String
                    ? pathElement.GetString() ?? string.Empty
                    : string.Empty;
            if (!string.IsNullOrWhiteSpace(path))
            {
                fileCount++;
                AddEvidenceFile(files, path, workspaceRoot);
                AddPreviewLine(
                    preview,
                    $"@@ FILE {NormalizeEvidencePath(path, workspaceRoot)}");
            }

            if (TryGetPropertyIgnoreCase(change, "edits", out var edits) &&
                edits.ValueKind == JsonValueKind.Array)
            {
                foreach (var edit in edits.EnumerateArray())
                {
                    if (edit.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (TryGetPropertyIgnoreCase(
                            edit,
                            "expectedText",
                            out var expectedText) &&
                        expectedText.ValueKind == JsonValueKind.String)
                    {
                        AddChangedText(
                            preview,
                            expectedText.GetString(),
                            '-',
                            ref removed);
                    }

                    if (TryGetPropertyIgnoreCase(
                            edit,
                            "newText",
                            out var newText) &&
                        newText.ValueKind == JsonValueKind.String)
                    {
                        AddChangedText(
                            preview,
                            newText.GetString(),
                            '+',
                            ref added);
                    }
                }
            }
            else if (TryGetPropertyIgnoreCase(
                         change,
                         "content",
                         out var content) &&
                     content.ValueKind == JsonValueKind.String)
            {
                AddChangedText(
                    preview,
                    content.GetString(),
                    '+',
                    ref added);
            }
        }

        if (fileCount == 0 && preview.Count == 0)
        {
            return null;
        }

        return new DesktopProgressEvidence(
            Summary: $"{fileCount} dosya",
            Files: files,
            CodePreview: JoinPreview(preview));
    }

    private static void AddChangedText(
        List<string> preview,
        string? text,
        char prefix,
        ref int lineCount)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            lineCount++;
            AddPreviewLine(preview, $"{prefix}{line}");
        }
    }

    private static void AddEvidenceFile(
        List<string> files,
        string path,
        string workspaceRoot)
    {
        if (files.Count >= MaximumEvidenceFiles ||
            string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var cleaned = path.Trim();
        if (!string.IsNullOrWhiteSpace(workspaceRoot) &&
            cleaned.StartsWith(workspaceRoot, StringComparison.OrdinalIgnoreCase))
        {
            cleaned =
                cleaned[workspaceRoot.Length..]
                    .TrimStart('\\', '/');
        }

        if (!files.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
        {
            files.Add(cleaned);
        }
    }

    private static string NormalizeEvidencePath(
        string path,
        string workspaceRoot)
    {
        var cleaned = path.Trim();
        if (!string.IsNullOrWhiteSpace(workspaceRoot) &&
            cleaned.StartsWith(
                workspaceRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[workspaceRoot.Length..]
                .TrimStart('\\', '/');
        }

        return FileLog.RedactSensitiveData(cleaned);
    }

    private static void AddPreviewLine(
        List<string> preview,
        string line)
    {
        preview.Add(RedactSensitivePreviewLine(line));
    }

    private static string RedactSensitivePreviewLine(string line)
    {
        var lower = line.ToLowerInvariant();
        if (lower.Contains("password") ||
            lower.Contains("secret") ||
            lower.Contains("api_key") ||
            lower.Contains("apikey") ||
            lower.Contains("authorization") ||
            lower.Contains("bearer ") ||
            lower.Contains("private_key") ||
            lower.Contains("access_token") ||
            lower.Contains("auth_token") ||
            lower.Contains("client_secret") ||
            lower.Contains("token =") ||
            lower.Contains("token:") ||
            lower.Contains("\"token\""))
        {
            return line.Length == 0
                ? line
                : $"{line[0]} [gizli değer gösterilmedi]";
        }

        return FileLog.RedactSensitiveData(line);
    }

    private static string? JoinPreview(IReadOnlyList<string> preview)
    {
        if (preview.Count == 0)
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var line in preview)
        {
            if (builder.Length + line.Length + Environment.NewLine.Length >
                MaximumPreviewCharacters)
            {
                builder.AppendLine($"… ({MaximumPreviewCharacters.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"))} karakterlik gösterim sınırı aşıldı; kalan kod bu kartta gösterilemiyor)");
                break;
            }

            builder.AppendLine(line);
        }

        return builder.ToString().TrimEnd();
    }

    private static string? DescribeStructuredResult(JsonElement json, TimeSpan elapsed)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (TryGetPropertyIgnoreCase(json, "success", out var success) &&
            success.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            if (success.GetBoolean())
            {
                return "Sonuç: tamamlandı · " + WorklogSubject.FormatDuration(elapsed);
            }

            var failure = TryDescribeError(json);
            return string.IsNullOrWhiteSpace(failure)
                ? "Sonuç: tamamlanamadı"
                : $"Sonuç: tamamlanamadı  //  {failure}";
        }

        if (TryGetPropertyIgnoreCase(json, "exitCode", out var exitCode) &&
            exitCode.ValueKind == JsonValueKind.Number &&
            exitCode.TryGetInt32(out var code))
        {
            return code == 0
                ? "Sonuç: tamamlandı · " + WorklogSubject.FormatDuration(elapsed)
                : $"Sonuç: tamamlanamadı  //  kod {code}";
        }

        return null;
    }

    private static string? TryDescribeError(JsonElement json)
    {
        if (!TryGetPropertyIgnoreCase(json, "error", out var error))
        {
            return null;
        }

        if (error.ValueKind == JsonValueKind.String)
        {
            return LimitEvidenceText(error.GetString());
        }

        if (error.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? code = null;
        string? message = null;
        if (TryGetPropertyIgnoreCase(error, "code", out var codeElement) &&
            codeElement.ValueKind == JsonValueKind.String)
        {
            code = codeElement.GetString();
        }

        if (TryGetPropertyIgnoreCase(error, "message", out var messageElement) &&
            messageElement.ValueKind == JsonValueKind.String)
        {
            message = messageElement.GetString();
        }

        var combined =
            string.Join(
                " — ",
                new[] { code, message }
                    .Where(static value =>
                        !string.IsNullOrWhiteSpace(value)));
        return LimitEvidenceText(combined);
    }

    private static string? LimitEvidenceText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        const int maximumCharacters = 420;
        var cleaned =
            FileLog.RedactSensitiveData(value)
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();
        return cleaned.Length <= maximumCharacters
            ? cleaned
            : cleaned[..maximumCharacters] + "…";
    }

    private static IReadOnlyList<string> ExtractStructuredFiles(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyIgnoreCase(json, "files", out var filesElement) ||
            filesElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var files = new List<string>();
        foreach (var item in filesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                break;
            }

            string? path = null;
            if (TryGetPropertyIgnoreCase(item, "newPath", out var newPath) &&
                newPath.ValueKind == JsonValueKind.String)
            {
                path = newPath.GetString();
            }
            else if (TryGetPropertyIgnoreCase(item, "oldPath", out var oldPath) &&
                     oldPath.ValueKind == JsonValueKind.String)
            {
                path = oldPath.GetString();
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                files.Add(path);
            }
        }

        return files;
    }
}
