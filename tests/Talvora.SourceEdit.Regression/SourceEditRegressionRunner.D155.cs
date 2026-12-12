using System.Globalization;
using System.Text.Json;
using Talvora.Tools;

internal static partial class SourceEditRegressionRunner
{
    private static Task D155CultureInvariantPatternsAsync()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("tr-TR");

            var masked = ClaudeCliTools.Safe("a s3cr3t-1 b s3cr3t-2", environment: new()
            {
                ["AZURE_CREDENTIAL"] = "s3cr3t-1",
                ["HTTP_AUTHORIZATION"] = "s3cr3t-2",
            });
            Assert(!masked.Contains("s3cr3t-1", StringComparison.Ordinal) &&
                   !masked.Contains("s3cr3t-2", StringComparison.Ordinal) &&
                   masked.Split("[REDACTED]", StringSplitOptions.None).Length == 3,
                "D155: both credential values must be masked under tr-TR.");

            static TalvoraDotnetRunSummary Summary(string output) =>
                BuildRunnerTools.FormatDotnetResult(
                    new TalvoraCliCommandResponse(0, output, "", false, 0, "", "", [], 0),
                    fullOutput: true).Summary!;

            var mixedTests = Summary("Passed: 5\nFailed: 2");
            var upperTests = Summary("Passed: 5\nFAILED: 2");
            Assert(mixedTests.TestsPassed == 5 && mixedTests.TestsFailed == 2,
                "D155: mixed-case test counts must be parsed.");
            AssertEqual(JsonSerializer.Serialize(mixedTests), JsonSerializer.Serialize(upperTests),
                "D155: test summaries must not depend on case under tr-TR.");

            var mixedWarnings = Summary("  3 Warnings");
            var upperWarnings = Summary("  3 WARNINGS");
            Assert(mixedWarnings.Warnings == 3 && upperWarnings.Warnings == 3,
                "D155: both warning totals must be parsed.");
            AssertEqual(JsonSerializer.Serialize(mixedWarnings), JsonSerializer.Serialize(upperWarnings),
                "D155: warning summaries must not depend on case under tr-TR.");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }

        Console.WriteLine("D155_CULTURE_INVARIANT_GREEN");
        return Task.CompletedTask;
    }
}
