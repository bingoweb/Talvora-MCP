using System.Text.Json;
using ModelContextProtocol.Protocol;
using Talvora.Shared;
using Talvora.Tools;

namespace Talvora;

internal sealed partial class TalvoraDesktopProgressNotifier
{
    private enum OperationCategory
    {
        SourceEdit,
        Verification,
        PackageBuild,
        Deployment,
        VersionControl,
        ServiceOperation,
        PackageOperation,
        FileMutation,
        NetworkOperation,
        ProcessOperation,
        Inspection,
        GenericExecution,
    }

    private sealed record OperationNarrative(
        OperationCategory Category,
        WorklogTitles Titles,
        string? Subject = null,
        string? Purpose = null,
        WorklogSubject.OperationKind? Kind = null);

    /// <summary>
    /// Category, tense-correct titles and the step's subject (DESIGN-WORKLOG §6.1). Every title names
    /// what it works on when the arguments say so; the tool's own Turkish title replaces "İşlem yürütülüyor".
    /// </summary>
    private static OperationNarrative BuildNarrative(
        string? toolName,
        IDictionary<string, JsonElement>? arguments,
        DesktopProgressEvidence? initialEvidence = null)
    {
        var normalized = NormalizeToolName(toolName);
        var toolTitle = TalvoraToolTitles.Get(toolName ?? string.Empty);
        if (normalized is "claude_exec" or "claude_run" or "claude_start")
        {
            return new(OperationCategory.GenericExecution, WorklogCopy.Claude);
        }

        if (normalized == "agent_brief")
        {
            return new(OperationCategory.GenericExecution, WorklogCopy.AgentBrief);
        }
        if (normalized == "gh_run")
        {
            var subject = WorklogSubject.GhSubcommand(GetArgumentArray(arguments, "arguments"));
            return new(OperationCategory.ProcessOperation,
                WorklogSubject.WithSubject(WorklogCopy.GhRun, subject), subject);
        }
        if (normalized == "ping")
        {
            return new(OperationCategory.GenericExecution, WorklogCopy.Ping);
        }
        if (normalized == "note_write")
        {
            var subject = WorklogSubject.FileName(WorklogSubject.Text(arguments, "path"));
            return new(OperationCategory.GenericExecution,
                WorklogSubject.WithSubject(WorklogCopy.NoteWrite, subject), subject);
        }
        if (normalized == "workspace_inspect")
        {
            return new(OperationCategory.GenericExecution, WorklogCopy.WorkspaceInspect);
        }

        if (normalized is "cargo_run" or "uv_run" or "python_run")
        {
            var executable = normalized switch
            {
                "cargo_run" => "cargo",
                "uv_run" => "uv",
                _ => "python",
            };
            return FromDescription(WorklogSubject.ForExecutable(
                executable, WorklogSubject.Strings(arguments, "arguments")), forceProcessCategory: true);
        }

        if (normalized == "run_powershell")
        {
            var script = GetArgumentText(arguments, "script");
            if (WorklogSubject.ScriptFileName(script) is { } scriptName)
            {
                return FromDescription(WorklogSubject.ForScript(scriptName, script));
            }
            if (IsCanonicalPackageBuildScript(script))
            {
                return new(OperationCategory.PackageBuild, WorklogCopy.PackageBuild);
            }
            return new(OperationCategory.ProcessOperation, WorklogCopy.InlineCommand);
        }

        if (normalized is "user_run" or "run_process" or "job_start" or "user_process_start")
        {
            var executable = GetArgumentText(arguments, "executable");
            return string.IsNullOrWhiteSpace(executable)
                ? FromToolTitle(toolTitle)
                : FromDescription(normalized is "job_start" or "user_process_start"
                    ? WorklogSubject.ForDetachedStart(executable, WorklogSubject.Strings(arguments, "arguments"))
                    : WorklogSubject.ForExecutable(executable, WorklogSubject.Strings(arguments, "arguments")));
        }

        if (normalized is "dotnet_build" or "dotnet_test" or "dotnet_restore" or "dotnet_publish")
        {
            var target = WorklogSubject.FileName(
                WorklogSubject.Text(arguments, "target") ?? WorklogSubject.Text(arguments, "project"));
            var titles = normalized switch
            {
                "dotnet_build" => WorklogCopy.Build,
                "dotnet_test" => WorklogCopy.Tests,
                "dotnet_publish" => WorklogCopy.Publish,
                _ => WorklogCopy.Restore,
            };
            return new(OperationCategory.Verification, WorklogSubject.WithSubject(titles, target), target);
        }

        if (normalized is "apply_patch" or "apply_edits" or "structural_edit" or "semantic_edit")
        {
            var files = initialEvidence?.Files is { Count: > 0 } changed
                ? WorklogSubject.Shorten(DescribeFactFiles(changed))
                : null;
            return new(OperationCategory.SourceEdit, WorklogSubject.WithSubject(WorklogCopy.SourceEdit, files), files);
        }

        if (normalized == "git_run")
        {
            return FromDescription(WorklogSubject.ForGitArguments(GetArgumentArray(arguments, "arguments")));
        }

        if (normalized.Contains("service_", StringComparison.OrdinalIgnoreCase))
        {
            var service = WorklogSubject.Shorten(WorklogSubject.Text(arguments, "name") ?? WorklogSubject.Text(arguments, "serviceName"));
            return new(OperationCategory.ServiceOperation, WorklogSubject.WithSubject(WorklogCopy.Service, service), service);
        }
        if (normalized.Contains("choco_", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("package_", StringComparison.OrdinalIgnoreCase))
        {
            var package = WorklogSubject.Shorten(WorklogSubject.Text(arguments, "packageName") ??
                WorklogSubject.Text(arguments, "package") ?? WorklogSubject.Text(arguments, "name"));
            return new(OperationCategory.PackageOperation, WorklogSubject.WithSubject(WorklogCopy.Package, package), package);
        }

        if (normalized.Contains("file_", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("directory_", StringComparison.OrdinalIgnoreCase) ||
            normalized is "write_text" or "append_text" or "move" or "copy" or "delete")
        {
            var file = WorklogSubject.FileName(WorklogSubject.Text(arguments, "path") ??
                WorklogSubject.Text(arguments, "source") ?? WorklogSubject.Text(arguments, "destination"));
            var titles = normalized switch
            {
                "delete" => WorklogCopy.FileDelete,
                "copy" => WorklogCopy.FileCopy,
                "move" => WorklogCopy.FileMove,
                "write_text" => WorklogCopy.FileWrite,
                "append_text" => WorklogCopy.FileAppend,
                _ => WorklogCopy.FileMutation,
            };
            return new(OperationCategory.FileMutation, WorklogSubject.WithSubject(titles, file), file);
        }

        if (normalized == "http_download")
        {
            var host = WorklogSubject.Host(WorklogSubject.Text(arguments, "url") ?? WorklogSubject.Text(arguments, "uri"));
            return new(OperationCategory.NetworkOperation, WorklogSubject.WithSubject(WorklogCopy.Download, host), host);
        }

        if (normalized.Contains("tunnel", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("network", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("http_", StringComparison.OrdinalIgnoreCase))
        {
            var host = WorklogSubject.Host(WorklogSubject.Text(arguments, "url") ?? WorklogSubject.Text(arguments, "uri"));
            return new(OperationCategory.NetworkOperation, WorklogSubject.WithSubject(WorklogCopy.Network, host), host);
        }

        if (normalized.Contains("process_", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("job_", StringComparison.OrdinalIgnoreCase))
        {
            return new(OperationCategory.ProcessOperation, WorklogCopy.Process);
        }
        return FromToolTitle(toolTitle);
    }

    private static OperationNarrative FromDescription(
        WorklogSubject.Description description, bool forceProcessCategory = false)
    {
        var category = description.Kind switch
            {
                WorklogSubject.OperationKind.Build or WorklogSubject.OperationKind.Tests or
                    WorklogSubject.OperationKind.Restore or WorklogSubject.OperationKind.Publish =>
                    OperationCategory.Verification,
                WorklogSubject.OperationKind.Git => OperationCategory.VersionControl,
                WorklogSubject.OperationKind.PackageBuild => OperationCategory.PackageBuild,
                WorklogSubject.OperationKind.Deploy => OperationCategory.Deployment,
                _ => OperationCategory.ProcessOperation,
            };
        return new(forceProcessCategory ? OperationCategory.ProcessOperation : category,
            description.Titles, description.Subject, Kind: description.Kind);
    }

    /// <summary>Unknown steps say what the tool is (its approved Turkish MCP title), never "İşlem yürütülüyor".</summary>
    private static OperationNarrative FromToolTitle(string? toolTitle) =>
        string.IsNullOrWhiteSpace(toolTitle)
            ? new(OperationCategory.GenericExecution, WorklogCopy.Generic)
            : new(OperationCategory.GenericExecution, WorklogSubject.ForTool(toolTitle.Trim()));

    private static string Wl5SucceededTitle<T>(
        string tool, IDictionary<string, JsonElement>? arguments, T result,
        string original)
    {
        if (tool == "delete" && ResultDeletedIsFalse(result) &&
            original.StartsWith(WorklogCopy.FileDelete.Succeeded, StringComparison.Ordinal))
        {
            // Keep the exact existing subject suffix, if any.
            return WorklogCopy.FileDeleteAlreadyMissing +
                original[WorklogCopy.FileDelete.Succeeded.Length..];
        }
        if (tool != "git_run" ||
            GitArgumentParser.GetSubcommand(GetArgumentArray(arguments, "arguments")) != "pull" ||
            !ResultContainsText(result, "Already up to date"))
            return original;
        var gitArguments = GetArgumentArray(arguments, "arguments");
        var index = gitArguments.ToList().FindIndex(item => item == "pull");
        var operands = gitArguments.Skip(index + 1)
            .Where(item => !item.StartsWith("-", StringComparison.Ordinal)).ToArray();
        var target = operands.Length > 1 ? operands[0] + "/" + operands[1]
            : operands.FirstOrDefault();
        return string.IsNullOrWhiteSpace(target) ? "Zaten güncel" : "Zaten güncel · " + target;
    }

    private static bool ResultDeletedIsFalse<T>(T result)
    {
        try
        {
            var json = result is CallToolResult { StructuredContent: JsonElement structured }
                ? structured
                : JsonSerializer.SerializeToElement(result);
            if (result is CallToolResult { StructuredContent: null } callToolResult)
            {
                foreach (var block in callToolResult.Content.OfType<TextContentBlock>())
                {
                    try
                    {
                        using var document = JsonDocument.Parse(block.Text);
                        if (document.RootElement.ValueKind != JsonValueKind.Object)
                            continue;
                        json = document.RootElement.Clone();
                        break;
                    }
                    catch (JsonException)
                    {
                        // Non-JSON text cannot report that deletion was skipped.
                    }
                }
            }
            return json.ValueKind == JsonValueKind.Object &&
                TryGetPropertyIgnoreCase(json, "deleted", out var deleted) &&
                deleted.ValueKind == JsonValueKind.False;
        }
        catch (Exception)
        {
            // A missing or unreadable field cannot claim that deletion was skipped.
            return false;
        }
    }

    private static bool TryBuildDeferredCompletion<T>(
        OperationNarrative narrative,
        T result,
        out string title,
        out string message)
    {
        if (narrative.Category != OperationCategory.Deployment ||
            !ResultContainsText(result, "TALVORA_UPDATE_DETACHED"))
        {
            title = string.Empty;
            message = string.Empty;
            return false;
        }

        title = WorklogCopy.Deploy.Succeeded;
        message =
            "Güncellemeyi bağımsız kurucuya aktardım. " +
            "Talvora servisi güvenli biçimde yeniden başlatılıyor.\n\n" +
            "Bu mesaj yeni sürümün hazır olduğu anlamına gelmiyor. " +
            "Yeni çalışan sürüm ancak ayrı sağlık doğrulaması başarılı olduğunda hazır sayılacak.";
        return true;
    }

    // D46: Get-CiStatus.ps1 exits 2 while the windows-ci run is still going (AGENTS.md step 10b).
    private static bool IsCiStillRunning<T>(OperationNarrative narrative, T result) =>
        string.Equals(narrative.Subject, "Get-CiStatus.ps1", StringComparison.OrdinalIgnoreCase) &&
        ResultExitCode(result) == 2;

    private static int? ResultExitCode<T>(T result)
    {
        try
        {
            var json = result is CallToolResult { StructuredContent: JsonElement structured }
                ? structured
                : JsonSerializer.SerializeToElement(result);
            return json.ValueKind == JsonValueKind.Object &&
                TryGetPropertyIgnoreCase(json, "exitCode", out var exitCode) &&
                exitCode.ValueKind == JsonValueKind.Number &&
                exitCode.TryGetInt32(out var code)
                    ? code
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool ResultContainsText<T>(
        T result,
        string expected)
    {
        try
        {
            JsonElement json;
            if (result is CallToolResult callToolResult &&
                callToolResult.StructuredContent is JsonElement structured)
            {
                json = structured;
            }
            else
            {
                json = JsonSerializer.SerializeToElement(result);
            }

            return TryGetPropertyIgnoreCase(
                       json,
                       "standardOutput",
                       out var output) &&
                   output.ValueKind == JsonValueKind.String &&
                   (output.GetString() ?? string.Empty).Contains(
                       expected,
                       StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string GetArgumentText(
        IDictionary<string, JsonElement>? arguments,
        string key)
    {
        if (arguments is null ||
            !arguments.TryGetValue(key, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : value.ToString();
    }

    private static IReadOnlyList<string> GetArgumentArray(
        IDictionary<string, JsonElement>? arguments,
        string key)
    {
        if (arguments is null ||
            !arguments.TryGetValue(key, out var value) ||
            value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Select(static item => item.ToString())
            .ToArray();
    }
}
