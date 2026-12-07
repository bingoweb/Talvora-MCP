namespace Talvora.Shared;

public static class UserJobRelay
{
    public sealed record UserJobRequest(
        string Executable,
        string WorkingDirectory,
        IReadOnlyList<string> Arguments,
        IReadOnlyDictionary<string, string?> Environment,
        bool ClearEnvironment,
        string StandardInputPipe,
        string StandardOutputPipe,
        string StandardErrorPipe,
        string ChildProcessIdPath,
        string ExitCodePath);
}
