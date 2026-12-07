namespace Talvora.Shared;

public static class UserRunnerLocator
{
    public static string Resolve()
    {
        var configured = Environment.GetEnvironmentVariable("TALVORA_USER_RUNNER_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        var path = Path.Join(AppContext.BaseDirectory, "tools", "user-runner", "talvora-user-runner.exe");
        return File.Exists(path)
            ? path
            : throw new InvalidOperationException($"Talvora user runner is missing: {path}");
    }
}
