using System.ComponentModel;
using Talvora.Shared;

namespace Talvora.Tools;

internal static class GitUserExcludes
{
    private static readonly Lock Gate = new();
    private static (string Home, long Stamp, string? Path)? _cached;
    private static readonly Dictionary<string, (long Stamp, bool RepositoryScope)> RepositoryCache =
        [with(StringComparer.OrdinalIgnoreCase)];

    internal static string? ResolvePath(
        string home, string? xdgConfigHome, string? configuredValue)
    {
        string path;
        if (!string.IsNullOrWhiteSpace(configuredValue))
        {
            var value = configuredValue.StartsWith(":(optional)", StringComparison.Ordinal)
                ? configuredValue[11..] : configuredValue;
            if (value is ['~', '/' or '\\', .. var rest])
            {
                path = Path.Join(home, rest);
            }
            else if (Path.IsPathFullyQualified(value))
            {
                path = value;
            }
            else
            {
                return null;
            }
        }
        else
        {
            var configHome = string.IsNullOrWhiteSpace(xdgConfigHome)
                ? Path.Combine(home, ".config") : xdgConfigHome;
            path = Path.Combine(configHome, "git", "ignore");
        }

        var absolutePath = Path.GetFullPath(path);
        return File.Exists(absolutePath) ? absolutePath : null;
    }

    internal static string[] AddArgument(
        IReadOnlyList<string> arguments, string? excludesPath)
    {
        if (excludesPath is null ||
            arguments.Any(argument =>
                argument.StartsWith("core.excludesFile=", StringComparison.OrdinalIgnoreCase)))
        {
            return [.. arguments];
        }

        var i = 0;
        while (i + 1 < arguments.Count && arguments[i] == "-c")
        {
            i += 2;
        }

        return
        [
            .. arguments.Take(i),
            "-c",
            "core.excludesFile=" + excludesPath.Replace('\\', '/'),
            .. arguments.Skip(i),
        ];
    }

    internal static async Task<string[]> ArgumentsForAsync(
        string git, string? workingDirectory, IReadOnlyList<string> arguments,
        string? excludesPath, CancellationToken cancellationToken)
    {
        if (excludesPath is null || arguments.Any(argument =>
            argument.StartsWith("core.excludesFile=", StringComparison.OrdinalIgnoreCase)))
        {
            return [.. arguments];
        }

        if (workingDirectory is null)
        {
            return AddArgument(arguments, excludesPath);
        }

        var key = Path.GetFullPath(workingDirectory);
        lock (Gate)
        {
            if (RepositoryCache.TryGetValue(key, out var cached) &&
                TimeProvider.System.GetElapsedTime(cached.Stamp) < TimeSpan.FromSeconds(60))
            {
                return cached.RepositoryScope ? [.. arguments] : AddArgument(arguments, excludesPath);
            }
        }

        var i = 0;
        while (i + 1 < arguments.Count && arguments[i] == "-c")
        {
            i += 2;
        }

        var result = await ProcessRunner.RunAsync(
            git, workingDirectory,
            [.. arguments.Take(i), "config", "get", "--show-scope", "core.excludesFile"],
            timeoutSeconds: 10,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var firstLine = result.StandardOutput.Split('\n', 2)[0];
        var scope = firstLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var repositoryScope = !result.TimedOut && result.ExitCode == 0 && scope is "local" or "worktree";
        if (!result.TimedOut && result.ExitCode is 0 or 1)
        {
            lock (Gate)
            {
                if (RepositoryCache.Count >= 256)
                {
                    RepositoryCache.Clear();
                }

                RepositoryCache[key] = (TimeProvider.System.GetTimestamp(), repositoryScope);
            }
        }

        return repositoryScope ? [.. arguments] : AddArgument(arguments, excludesPath);
    }

    internal static async Task<string?> ResolveForSignedInUserAsync(
        string git, CancellationToken cancellationToken)
    {
        InteractiveUserContext user;
        try
        {
            user = WindowsSessionLauncher.GetActiveInteractiveUser();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (Win32Exception)
        {
            return null;
        }

        var home = user.Environment.TryGetValue("HOME", out var configuredHome) &&
            !string.IsNullOrWhiteSpace(configuredHome)
                ? configuredHome : user.UserProfile;
        if (string.IsNullOrWhiteSpace(home))
        {
            return null;
        }

        lock (Gate)
        {
            if (_cached is { } cached &&
                string.Equals(cached.Home, home, StringComparison.OrdinalIgnoreCase) &&
                TimeProvider.System.GetElapsedTime(cached.Stamp) < TimeSpan.FromSeconds(60))
            {
                return cached.Path;
            }
        }

        var xdgConfigHome = user.Environment.TryGetValue("XDG_CONFIG_HOME", out var configuredXdg)
            ? configuredXdg : null;
        var excludesSetting = await ReadExcludesSettingAsync(
            git, home, xdgConfigHome, cancellationToken).ConfigureAwait(false);
        var resolved = ResolvePath(home, xdgConfigHome, excludesSetting);
        lock (Gate)
        {
            _cached = (home, TimeProvider.System.GetTimestamp(), resolved);
        }

        return resolved;
    }

    internal static async Task<string?> ReadExcludesSettingAsync(
        string git, string home, string? xdgConfigHome, CancellationToken cancellationToken)
    {
        var gitConfigHome = string.IsNullOrWhiteSpace(xdgConfigHome)
            ? Path.Join(home, ".config") : xdgConfigHome;
        string? excludesSetting = null;

        foreach (var configurationFile in new[]
        {
            Path.Join(home, ".gitconfig"),
            Path.Join(gitConfigHome, "git", "config"),
        })
        {
            if (!File.Exists(configurationFile))
            {
                continue;
            }

            var result = await ProcessRunner.RunAsync(
                git, workingDirectory: null,
                arguments: ["config", "get", "--includes", "--file", configurationFile, "core.excludesFile"],
                timeoutSeconds: 10,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.TimedOut)
            {
                continue;
            }

            excludesSetting = result.StandardOutput.Split(
                '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(excludesSetting))
            {
                break;
            }
        }

        return excludesSetting;
    }
}
