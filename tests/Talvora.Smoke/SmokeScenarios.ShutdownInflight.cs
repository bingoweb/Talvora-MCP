using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Text.Json;

internal static partial class SmokeScenarios
{
    internal static async Task RunShutdownInflightLiveAsync(string baseUrl, string resultPath)
    {
        resultPath = Path.GetFullPath(resultPath);
        var directory = Path.GetDirectoryName(resultPath)!;
        var repositoryRoot = Path.GetFullPath(Path.Combine(directory, "..", ".."));
        Directory.CreateDirectory(directory);
        var waitPath = Path.Combine(directory, "never.log");
        var pidPath = Path.Combine(directory, "sleeper.pid");
        File.WriteAllText(waitPath, "start");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(600));

        async Task<string> WaitForShutdownAsync()
        {
            try
            {
                await using var client = await OpenClientAsync();
                while (!deadline.IsCancellationRequested)
                {
                    var result = await client.CallToolAsync(
                        "talvora_tail_text",
                        new Dictionary<string, object?>
                        {
                            ["path"] = waitPath,
                            ["waitSeconds"] = 100,
                            ["waitForPattern"] = "^NEVER$"
                        },
                        cancellationToken: deadline.Token);
                    var outcome = ReadOutcome(result);
                    if (outcome.Contains("yeniden başlatılıyor", StringComparison.Ordinal))
                    {
                        return outcome;
                    }
                }

                return "Wait deadline expired.";
            }
            catch (Exception exception)
            {
                return exception.Message;
            }
        }

        async Task<string> RunSleeperAsync()
        {
            try
            {
                await using var client = await OpenClientAsync();
                string[] arguments =
                [
                    "-NoProfile",
                    "-Command",
                    $"$PID | Set-Content '{pidPath.Replace("'", "''", StringComparison.Ordinal)}'; Start-Sleep 600"
                ];
                var result = await client.CallToolAsync(
                    "talvora_run_process",
                    new Dictionary<string, object?>
                    {
                        ["executable"] = @"C:\Program Files\PowerShell\7\pwsh.exe",
                        ["arguments"] = arguments,
                        ["workingDirectory"] = repositoryRoot,
                        ["timeoutSeconds"] = 900
                    },
                    cancellationToken: deadline.Token);
                return ReadOutcome(result);
            }
            catch (Exception exception)
            {
                return exception.Message;
            }
        }

        async Task<McpClient> OpenClientAsync()
        {
            return await McpClient.CreateAsync(
                new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri(baseUrl.TrimEnd('/') + "/mcp"),
                    TransportMode = HttpTransportMode.StreamableHttp,
                    ConnectionTimeout = TimeSpan.FromSeconds(20)
                }),
                cancellationToken: deadline.Token);
        }

        static string ReadOutcome(CallToolResult result) =>
            string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

        var outcomes = await Task.WhenAll(WaitForShutdownAsync(), RunSleeperAsync());
        File.WriteAllText(resultPath, JsonSerializer.Serialize(new { tail = outcomes[0], process = outcomes[1] }));
    }
}
