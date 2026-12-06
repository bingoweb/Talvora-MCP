using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Talvora.Tools;

namespace Talvora;

/// <summary>
/// Names what a step works on, from the call's real arguments only (DESIGN-WORKLOG §6.1).
/// Never a command line: script, program, project, file, remote or service names.
/// </summary>
internal static partial class WorklogSubject
{
    internal const int MaximumSubjectCharacters = 48;

    internal sealed record Description(WorklogTitles Titles, string? Subject, OperationKind Kind);

    internal enum OperationKind { Program, Build, Tests, Restore, Publish, Git, PackageBuild, Deploy, Script }

    /// <summary>Repository scripts with their own approved titles (§6.1). Matched by file name.</summary>
    private static readonly Dictionary<string, WorklogTitles> KnownScripts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Invoke-QualityGate.ps1"] = new("Kalite kontrolü çalışıyor", "Kalite kontrolü geçti", "Kalite kontrolü başarısız"),
        ["Build-Windows-Installer.ps1"] = WorklogCopy.PackageBuild,
        ["Deploy-Windows-Installer.ps1"] = WorklogCopy.Deploy,
        ["Apply-DependabotPr.ps1"] = new("Paket güncellemesi hazırlanıyor", "Paket güncellemesi hazır", "Paket güncellemesi hazırlanamadı"),
        ["Get-CiStatus.ps1"] = new("GitHub denetimi okunuyor", "GitHub denetimi geçti", "GitHub denetimi başarısız"),
        ["Get-CodexContext.ps1"] = new("Görev bağlamı hazırlanıyor", "Görev bağlamı hazır", "Görev bağlamı hazırlanamadı"),
    };

    internal static WorklogTitles ForProgram(string subject) =>
        new($"{subject} çalışıyor", $"{subject} bitti", $"{subject} hata ile bitti");

    internal static WorklogTitles ForTool(string toolTitle) =>
        new(toolTitle, $"{toolTitle} · tamamlandı", $"{toolTitle} · tamamlanamadı");

    /// <summary>"Derleniyor" + "Talvora.slnx" → "Derleniyor · Talvora.slnx".</summary>
    internal static WorklogTitles WithSubject(WorklogTitles titles, string? subject) =>
        string.IsNullOrWhiteSpace(subject)
            ? titles
            : new($"{titles.Running} · {subject}", $"{titles.Succeeded} · {subject}", $"{titles.Failed} · {subject}");

    internal static string? Shorten(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var trimmed = value.Trim();
        return trimmed.Length <= MaximumSubjectCharacters
            ? trimmed
            : trimmed[..(MaximumSubjectCharacters - 1)] + "…";
    }

    /// <summary>Formats a measured stopwatch duration without estimating any progress.</summary>
    internal static string FormatDuration(TimeSpan elapsed)
    {
        var seconds = Math.Max(0, elapsed.TotalSeconds);
        if (seconds < 60)
            return seconds.ToString("0.0", CultureInfo.GetCultureInfo("tr-TR")) + " sn";
        var rounded = (long)Math.Round(seconds, MidpointRounding.AwayFromZero);
        if (rounded < 3600)
            return rounded / 60 + " dk " + rounded % 60 + " sn";
        return rounded / 3600 + " sa " + rounded % 3600 / 60 + " dk";
    }

    /// <summary>The first *.ps1 file named in a command text (run_powershell script, -File argument).</summary>
    internal static string? ScriptFileName(string? commandText)
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            return null;
        }
        var match = ScriptPattern().Match(commandText);
        return match.Success ? match.Groups["name"].Value : null;
    }

    /// <summary>Invoke-QualityGate.ps1 defaults to full; its scope selects the visible label.</summary>
    private static string? ScriptMode(string scriptName, string commandText)
    {
        if (!string.Equals(scriptName, "Invoke-QualityGate.ps1", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var match = ScopePattern().Match(commandText);
        return match.Success
            ? match.Groups["scope"].Value.ToLowerInvariant() switch
            {
                "full" => "tam",
                "fast" => "hızlı",
                "changed" => "değişenler",
                _ => null,
            }
            : "tam";
    }

    /// <summary>A script run: approved titles for known scripts, "{file} çalışıyor" otherwise.</summary>
    internal static Description ForScript(string scriptName, string commandText)
    {
        if (KnownScripts.TryGetValue(scriptName, out var known))
        {
            var kind = scriptName.ToLowerInvariant() switch
            {
                "build-windows-installer.ps1" => OperationKind.PackageBuild,
                "deploy-windows-installer.ps1" => OperationKind.Deploy,
                _ => OperationKind.Script,
            };
            var mode = ScriptMode(scriptName, commandText);
            return new(WithSubject(known, mode), scriptName, kind);
        }
        return new(IsTestScript(commandText, scriptName)
            ? WithSubject(WorklogCopy.TestScript, scriptName)
            : ForProgram(scriptName), scriptName, OperationKind.Script);
    }

    private static bool IsTestScript(string commandText, string scriptName) =>
        Regex.IsMatch(commandText,
            @"(?:^|[\s""'&])(?:\.?[\\/])?tests[\\/](?:[^\s""']*[\\/])?" +
            Regex.Escape(scriptName) + @"\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsTestProject(string name) =>
        name.EndsWith(".Regression", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase);

    private static Description ForTestProject(string name) =>
        new(WithSubject(WorklogCopy.Tests, name), name, OperationKind.Tests);

    internal static Description ForGitArguments(IReadOnlyList<string> arguments)
    {
        var subcommand = GitArgumentParser.GetSubcommand(arguments)?.ToLowerInvariant();
        var index = subcommand is null ? -1 : arguments.ToList().FindIndex(
            arg => string.Equals(arg, subcommand, StringComparison.OrdinalIgnoreCase));
        var operands = index < 0 ? [] : arguments.Skip(index + 1)
            .Where(arg => !arg.StartsWith("-", StringComparison.Ordinal) && arg != "--").ToArray();
        var remote = operands.FirstOrDefault();
        var destination = operands.Length > 1 ? remote + "/" + operands[1] : remote;
        var titles = subcommand switch
        {
            "fetch" => WithSubject(WorklogCopy.GitFetch, remote),
            "pull" => WithSubject(WorklogCopy.GitPull, destination),
            "push" => WithSubject(WorklogCopy.Push, destination),
            "diff" => WorklogCopy.GitDiff,
            "add" => WorklogCopy.GitAdd,
            "status" => WorklogCopy.GitStatus,
            "log" => WorklogCopy.GitLog,
            "commit" => WorklogCopy.Commit,
            _ => WorklogCopy.OtherGit,
        };
        return new(titles, subcommand, OperationKind.Git);
    }

    internal static bool IsCiBekle(string? executable) =>
        string.Equals(Path.GetFileName(executable?.Trim().Trim('"')), "ci-bekle.exe",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Detached start acknowledges launch, never the child's eventual outcome.</summary>
    internal static Description ForDetachedStart(string executable, IReadOnlyList<string> arguments)
    {
        if (IsCiBekle(executable))
            return new(new WorklogTitles("GitHub denetimi sürüyor",
                "GitHub denetimi arka planda başladı", "GitHub denetimi başlatılamadı"),
                "ci-bekle.exe", OperationKind.Program);
        var description = ForExecutable(executable, arguments);
        if (string.Equals(description.Subject, "Invoke-QualityGate.ps1", StringComparison.OrdinalIgnoreCase))
        {
            var titles = WithSubject(
                new WorklogTitles(KnownScripts["Invoke-QualityGate.ps1"].Running,
                    "Kalite kontrolü arka planda başladı", "Kalite kontrolü başlatılamadı"),
                ScriptMode("Invoke-QualityGate.ps1", string.Join(' ', arguments)));
            return description with { Titles = titles };
        }
        if (string.Equals(description.Subject, "Build-Windows-Installer.ps1", StringComparison.OrdinalIgnoreCase))
        {
            return description with
            {
                Titles = new WorklogTitles(description.Titles.Running,
                    "Kurulum paketi hazırlığı arka planda başladı",
                    "Kurulum paketi hazırlığı başlatılamadı"),
            };
        }
        var subject = description.Subject;
        if (string.IsNullOrWhiteSpace(subject))
        {
            var programName = Path.GetFileNameWithoutExtension(executable.Trim().Trim('"'));
            var firstArgument = arguments.FirstOrDefault(arg => !arg.StartsWith("-", StringComparison.Ordinal));
            subject = Shorten(programName +
                (firstArgument is null ? "" : " " + firstArgument));
        }
        return description with
        {
            Titles = new WorklogTitles(description.Titles.Running,
                subject + " arka planda başladı",
                subject + " başlatılamadı"),
        };
    }

    private static string? ProjectName(string path) =>
        Shorten(Path.GetFileNameWithoutExtension(path.Replace('\\', '/').Trim('"')));

    /// <summary>Recognizes test and build commands without changing unrelated executable naming.</summary>
    internal static Description? ClassifyCommand(string program, IReadOnlyList<string> arguments)
    {
        var executable = Path.GetFileNameWithoutExtension(program.Trim().Trim('"')).ToLowerInvariant();
        var firstWord = arguments.FirstOrDefault(argument =>
            !argument.StartsWith("-", StringComparison.Ordinal) &&
            !argument.StartsWith("+", StringComparison.Ordinal));
        static bool Is(string? value, string expected) =>
            string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
        static bool TestPair(IReadOnlyList<string> args, int start = 0)
        {
            for (var i = start; i + 1 < args.Count; i++)
            {
                if (Is(args[i], "-m") && (Is(args[i + 1], "pytest") || Is(args[i + 1], "unittest")))
                    return true;
            }
            return false;
        }
        if (executable == "cargo")
        {
            if (Is(firstWord, "test") || Is(firstWord, "nextest"))
                return new(WorklogCopy.Tests, null, OperationKind.Tests);
            if (Is(firstWord, "build"))
                return new(WorklogCopy.Build, null, OperationKind.Build);
            var subject = Shorten(firstWord);
            return new(WithSubject(WorklogCopy.CargoRun, subject), subject, OperationKind.Program);
        }
        if (executable == "uv")
        {
            var index = arguments.ToList().FindIndex(argument => Is(argument, "run"));
            if (Is(firstWord, "run") && index >= 0 &&
                (arguments.Skip(index + 1).Any(arg => Is(arg, "pytest")) ||
                    TestPair(arguments, index + 1)))
                return new(WorklogCopy.Tests, null, OperationKind.Tests);
            var subject = Shorten(firstWord);
            return new(WithSubject(WorklogCopy.UvRun, subject), subject, OperationKind.Program);
        }
        if ((executable is "python" or "python3" or "py" && TestPair(arguments)) ||
            executable == "pytest")
            return new(WorklogCopy.Tests, null, OperationKind.Tests);
        return null;
    }

    /// <summary>Describes executable + argument vector runs (user_run, run_process, job_start, user_process_start).</summary>
    internal static Description ForExecutable(string executable, IReadOnlyList<string> arguments)
    {
        var program = Path.GetFileNameWithoutExtension(executable.Trim().Trim('"')).ToLowerInvariant();
        var commandText = string.Join(' ', arguments);
        if (program is "pwsh" or "powershell" && ScriptFileName(commandText) is { } script)
        {
            return ForScript(script, commandText);
        }

        if ((program is "pwsh" or "powershell") &&
            DotnetRunProjectPattern().Match(commandText) is { Success: true } match &&
            ProjectName(match.Groups["project"].Value) is { } shellProject)
        {
            return IsTestProject(shellProject) ? ForTestProject(shellProject)
                : new(ForProgram(shellProject), shellProject, OperationKind.Program);
        }

        if (program == "dotnet" && arguments.Count > 0)
        {
            var verb = arguments[0].ToLowerInvariant();
            var projectIndex = arguments.ToList().FindIndex(
                argument => string.Equals(argument, "--project", StringComparison.OrdinalIgnoreCase));
            if (verb == "run" && projectIndex >= 0 && projectIndex + 1 < arguments.Count &&
                ProjectName(arguments[projectIndex + 1]) is { } runProject)
            {
                return IsTestProject(runProject) ? ForTestProject(runProject)
                    : new(ForProgram(runProject), runProject, OperationKind.Program);
            }
            var target = Shorten(arguments.Skip(1).FirstOrDefault(argument => !argument.StartsWith('-')) is { } path
                ? Path.GetFileName(path.Replace('\\', '/'))
                : null);
            if (verb == "test" && target is { } testTarget &&
                ProjectName(testTarget) is { } testProject && IsTestProject(testProject))
                return ForTestProject(testProject);
            return verb switch
            {
                "build" => new(WithSubject(WorklogCopy.Build, target), target, OperationKind.Build),
                "test" => new(WithSubject(WorklogCopy.Tests, target), target, OperationKind.Tests),
                "restore" => new(WithSubject(WorklogCopy.Restore, target), target, OperationKind.Restore),
                "publish" => new(WithSubject(WorklogCopy.Publish, target), target, OperationKind.Publish),
                _ => new(ForProgram("dotnet " + verb), "dotnet " + verb, OperationKind.Program),
            };
        }

        if (program == "git" && GitArgumentParser.GetSubcommand(arguments) is { } subcommand)
        {
            return ForGitArguments(arguments);
        }

        if (program is "npm" or "pnpm" or "yarn" or "bun" or "npx")
        {
            var runIndex = arguments.ToList().FindIndex(argument => argument == "run");
            var name = runIndex >= 0 && runIndex + 1 < arguments.Count
                ? $"{program} {arguments[runIndex + 1]}"
                : arguments.FirstOrDefault(argument => !argument.StartsWith('-')) is { } first
                    ? $"{program} {first}"
                    : program;
            return new(WorklogCopy.InlineCommand, Shorten(name), OperationKind.Program);
        }

        if (ClassifyCommand(program, arguments) is { } recognized)
            return recognized;

        if (program is "node" or "python" or "py" or "python3" &&
            arguments.FirstOrDefault(argument => !argument.StartsWith('-')) is { } file)
        {
            var subject = Shorten(Path.GetFileName(file.Replace('\\', '/')))!;
            return new(ForProgram(subject), subject, OperationKind.Program);
        }

        if (program is "cmd" &&
            arguments.Any(arg => arg.Equals("/c", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("/k", StringComparison.OrdinalIgnoreCase)) &&
            ScriptFileName(commandText) is null &&
            !Regex.IsMatch(commandText,
                @"(?i)\b[\w.-]+\.(?:exe|cmd|bat|com|py|js)\b", RegexOptions.CultureInvariant))
            return new(WorklogCopy.InlineCommand, null, OperationKind.Program);
        if (program is "pwsh" or "powershell")
            return new(WorklogCopy.InlineCommand, null, OperationKind.Program);
        var programName = Shorten(Path.GetFileName(executable.Trim().Trim('"')))!;
        return new(ForProgram(programName), programName, OperationKind.Program);
    }

    internal static string? Text(IDictionary<string, JsonElement>? arguments, string key) =>
        arguments is not null && arguments.TryGetValue(key, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    internal static IReadOnlyList<string> Strings(IDictionary<string, JsonElement>? arguments, string key) =>
        arguments is not null && arguments.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).ToArray()
            : [];

    internal static string? FileName(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : Shorten(Path.GetFileName(path.Replace('\\', '/').TrimEnd('/')));

    internal static string? GhSubcommand(IReadOnlyList<string> arguments) =>
        Shorten(string.Join(' ', arguments
            .Where(argument => !argument.StartsWith("-", StringComparison.Ordinal) &&
                GhWordPattern().IsMatch(argument))
            .Take(2)));

    internal static string? Host(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;

    [GeneratedRegex(@"^\p{L}+(?:-\p{L}+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex GhWordPattern();

    [GeneratedRegex(@"(?<![\w.-])(?<name>[A-Za-z0-9._-]+\.ps1)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptPattern();

    [GeneratedRegex(@"-Scope\s+(?<scope>\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScopePattern();

    [GeneratedRegex(@"(?<![\w.-])dotnet\s+run\b[^\r\n]*?--project\s+[""']?(?<project>[^\s""';&|<>]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DotnetRunProjectPattern();
}
