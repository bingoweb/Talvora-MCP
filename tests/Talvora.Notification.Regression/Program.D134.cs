using Talvora;

internal static partial class Program
{
    private static void AssertD134NoSecondCiPath()
    {
        const string OldCiScript = "Get-Ci" + "Status.ps1";
        var workspace = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var titles = WorklogSubject.ForScript(OldCiScript, "").Titles;
        if (File.Exists(Path.Combine(workspace, "scripts", OldCiScript)) ||
            titles.Running.StartsWith("GitHub denetimi ", StringComparison.Ordinal) ||
            titles.Succeeded.StartsWith("GitHub denetimi ", StringComparison.Ordinal) ||
            titles.Failed.StartsWith("GitHub denetimi ", StringComparison.Ordinal))
            throw new InvalidOperationException("D134: the old CI path still exists.");
        Console.WriteLine("D134_SINGLE_CI_PATH_GREEN");
    }
}
