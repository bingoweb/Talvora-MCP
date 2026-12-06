using Talvora.Shared;
using Talvora.Tools;

internal static partial class SourceEditRegressionRunner
{
    private static async Task D140GitRepositoryExcludesAsync()
    {
        var root = Directory.CreateTempSubdirectory("talvora-d140-").FullName;
        try
        {
            var home = Path.Join(root, "home");
            var xdg = Path.Join(root, "xdg");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(Path.Join(xdg, "git"));

            var gitConfig = Path.Join(home, ".gitconfig");
            var xdgConfig = Path.Join(xdg, "git", "config");
            var homeIgnore = Path.Join(home, "ign");
            var xdgIgnore = Path.Join(root, "xdg-ignore");
            File.WriteAllText(homeIgnore, "cli.txt\n");
            File.WriteAllText(xdgIgnore, "local.txt\n");
            var homeValue = homeIgnore.Replace('\\', '/');
            var xdgValue = xdgIgnore.Replace('\\', '/');
            File.WriteAllText(gitConfig, $"[core]\n\texcludesFile = {homeValue}\n");
            File.WriteAllText(xdgConfig, $"[core]\n\texcludesFile = {xdgValue}\n");

            Assert(await GitUserExcludes.ReadExcludesSettingAsync(
                "git", home, xdg, CancellationToken.None) == homeValue,
                "d140-precedence: the supplied HOME .gitconfig must win over the XDG config.");
            File.WriteAllText(gitConfig, "[core]\n\tquotepath = false\n");
            Assert(await GitUserExcludes.ReadExcludesSettingAsync(
                "git", home, xdg, CancellationToken.None) == xdgValue,
                "d140-precedence: XDG must be used when the supplied HOME config lacks the key.");

            var include = Path.Join(home, "inc.cfg");
            File.WriteAllText(include, $"[core]\n\texcludesFile = {homeValue}\n");
            File.WriteAllText(gitConfig, $"[include]\n\tpath = {include.Replace('\\', '/')}\n");
            Assert(await GitUserExcludes.ReadExcludesSettingAsync(
                "git", home, xdg, CancellationToken.None) == homeValue,
                "d140-include: the supplied HOME config's include must be followed.");

            Assert(GitUserExcludes.ResolvePath(home, xdg, ":(optional)~/ign") == homeIgnore,
                "d140-resolve-optional: an existing optional home path must resolve.");
            Assert(GitUserExcludes.ResolvePath(home, xdg, "~/ign") == homeIgnore,
                "d140-resolve-home: an existing home path must resolve.");
            Assert(GitUserExcludes.ResolvePath(home, xdg, "ign") is null,
                "d140-resolve-relative: a relative path must be rejected.");

            var repoA = Directory.CreateDirectory(Path.Join(root, "repo-a")).FullName;
            var repoB = Directory.CreateDirectory(Path.Join(root, "repo-b")).FullName;
            foreach (var repo in new[] { repoA, repoB })
            {
                var init = await ProcessRunner.RunAsync("git", repo, ["init"],
                    timeoutSeconds: 10, cancellationToken: CancellationToken.None);
                Assert(init.ExitCode == 0 && !init.TimedOut, $"d140-init: {repo}: {init.StandardError}");
                File.WriteAllText(Path.Join(repo, "local.txt"), "");
                File.WriteAllText(Path.Join(repo, "cli.txt"), "");
            }

            var config = await ProcessRunner.RunAsync("git", repoA,
                ["config", "set", "core.excludesFile", xdgValue],
                timeoutSeconds: 10, cancellationToken: CancellationToken.None);
            Assert(config.ExitCode == 0 && !config.TimedOut,
                $"d140-config: {config.StandardError}");

            string[] requested = ["status", "--short"];
            var argsA = await GitUserExcludes.ArgumentsForAsync(
                "git", repoA, requested, homeValue, CancellationToken.None);
            Assert(argsA.SequenceEqual(requested),
                "d140-repo-a: repository excludes must keep their precedence.");
            var statusA = await ProcessRunner.RunAsync("git", repoA, argsA,
                timeoutSeconds: 10, cancellationToken: CancellationToken.None);
            Assert(statusA.ExitCode == 0 && !statusA.TimedOut &&
                statusA.StandardOutput.Trim() == "?? cli.txt",
                $"d140-repo-a-status: expected only cli.txt, got {statusA.StandardOutput}");

            var argsB = await GitUserExcludes.ArgumentsForAsync(
                "git", repoB, requested, homeValue, CancellationToken.None);
            Assert(argsB.SequenceEqual(["-c", "core.excludesFile=" + homeValue, "status", "--short"]),
                "d140-repo-b: a different repository without local excludes must get the user file.");
            var statusB = await ProcessRunner.RunAsync("git", repoB, argsB,
                timeoutSeconds: 10, cancellationToken: CancellationToken.None);
            Assert(statusB.ExitCode == 0 && !statusB.TimedOut &&
                statusB.StandardOutput.Trim() == "?? local.txt",
                $"d140-repo-b-status: expected only local.txt, got {statusB.StandardOutput}");

            string[] safeRequested = ["-c", "safe.directory=" + repoA.Replace('\\', '/'), "status", "--short"];
            var safeArgs = await GitUserExcludes.ArgumentsForAsync(
                "git", repoA, safeRequested, homeValue, CancellationToken.None);
            Assert(safeArgs.SequenceEqual(safeRequested),
                "d140-safe-directory: the existing safe.directory argument must be preserved.");

            var repository = new DirectoryInfo(AppContext.BaseDirectory);
            while (repository is not null && !File.Exists(Path.Join(repository.FullName, "Talvora.slnx")))
            {
                repository = repository.Parent;
            }

            Assert(repository is not null, "d140-wiring: could not locate Talvora.slnx.");
            var source = File.ReadAllText(Path.Join(repository!.FullName, "src", "Talvora", "Tools", "GitTools.cs"));
            Assert(source.Split("GitUserExcludes.ArgumentsForAsync(", StringSplitOptions.None).Length == 3,
                "d140-wiring: both GitTools service paths must use ArgumentsForAsync.");
            Assert(!source.Contains("GitUserExcludes.AddArgument(", StringComparison.Ordinal),
                "d140-wiring: no GitTools service path may call AddArgument directly.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        Console.WriteLine("D140_GIT_REPOSITORY_EXCLUDES_GREEN");
    }
}
