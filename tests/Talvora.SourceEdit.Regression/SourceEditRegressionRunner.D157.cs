using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Talvora;
using Talvora.Shared;
using Talvora.Tools;

internal static partial class SourceEditRegressionRunner
{
    private static async Task D157ChromeIdentityAsync()
    {
        await using var fixture = await TestWorkspace.CreateAsync();
        using var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();

        var prefix = $"http://127.0.0.1:{port}/";
        var started = HttpMockTools.Start([prefix], autoReply: true);
        try
        {
            _ = await DeveloperTools.HttpRequest("GET", prefix);
            _ = await ConfigAssetTools.HttpDownload(prefix, Path.Combine(fixture.OrdinaryRoot, "d157.bin"));
            var requests = HttpMockTools.Read(started.ListenerId, consume: false).Requests;
            AssertEqual(2, requests.Count, "D157: both default requests must be captured.");
            foreach (var request in requests)
            {
                var agents = D157UserAgents(request);
                Assert(agents.Length == 1 &&
                    agents[0].StartsWith("Mozilla/5.0 (Windows NT 10.0; Win64; x64)", StringComparison.Ordinal) &&
                    agents[0].Contains("Chrome/", StringComparison.Ordinal),
                    "D157: each default request must send exactly one Chrome User-Agent.");
            }
        }
        finally
        {
            _ = HttpMockTools.Stop(started.ListenerId);
        }

        AssertEqual("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/160.0.0.0 Safari/537.36",
            TalvoraHttp.ChromeUserAgent(160), "D157: Chrome's reduced Windows User-Agent must be exact.");
        await D157CacheAsync(Path.Combine(fixture.OrdinaryRoot, "chrome-cache"));
        await D157DownloadAsync(fixture.OrdinaryRoot, 403, custom: false, retry: true);
        await D157DownloadAsync(fixture.OrdinaryRoot, 406, custom: false, retry: true);
        await D157DownloadAsync(fixture.OrdinaryRoot, 404, custom: false, retry: false);
        await D157DownloadAsync(fixture.OrdinaryRoot, 403, custom: true, retry: false);
        Console.WriteLine("D157_CHROME_IDENTITY_GREEN");
    }

    private static async Task D157CacheAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "chrome-stable.json");
        var clock = new D157Clock(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var calls = 0;

        Task<string?> Fail(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<string?>(new HttpRequestException("D157 injected fetch failure"));
        }

        AssertEqual(ChromeStableVersion.FallbackMajor, ChromeStableVersion.CurrentMajor(folder, Fail, clock),
            "D157: a missing cache must return the fallback immediately.");
        await ChromeStableVersion.RefreshCompletion(folder).WaitAsync(TimeSpan.FromSeconds(5));
        AssertEqual(1, calls, "D157: the missing cache must attempt one fetch.");
        Assert(!File.Exists(path), "D157: a failed fetch must not publish a cache.");

        string Cache(DateTimeOffset checkedAtUtc) =>
            JsonSerializer.Serialize(new { major = 161, version = "161.0.1.2", checkedAtUtc });

        File.WriteAllText(path, Cache(now));
        calls = 0;
        AssertEqual(161, ChromeStableVersion.CurrentMajor(folder, Fail, clock),
            "D157: a fresh cache must return its major.");
        AssertEqual(0, calls, "D157: a fresh cache must not fetch.");

        var stale = Cache(now.AddHours(-25));
        File.WriteAllText(path, stale);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> Fetch(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return release.Task;
        }

        AssertEqual(161, ChromeStableVersion.CurrentMajor(folder, Fetch, clock),
            "D157: an expired cache must still return the old major without waiting.");
        AssertEqual(161, ChromeStableVersion.CurrentMajor(folder, Fetch, clock),
            "D157: concurrent reads must not wait for the refresh.");
        release.SetResult("162.0.1.2");
        await ChromeStableVersion.RefreshCompletion(folder).WaitAsync(TimeSpan.FromSeconds(5));
        AssertEqual(1, calls, "D157: only one expired-cache refresh may run.");
        using (var json = JsonDocument.Parse(File.ReadAllText(path)))
        {
            AssertEqual(162, json.RootElement.GetProperty("major").GetInt32(), "D157: the new major must be published.");
            AssertEqual("162.0.1.2", json.RootElement.GetProperty("version").GetString()!, "D157: the full version must be published.");
            AssertEqual(now, json.RootElement.GetProperty("checkedAtUtc").GetDateTimeOffset(), "D157: the check time must be published.");
        }
        AssertEqual(162, ChromeStableVersion.CurrentMajor(folder, Fail, clock),
            "D157: the refreshed cache must be read back.");
        AssertEqual(1, calls, "D157: the refreshed cache must not fetch again.");

        foreach (var invalid in new[] { "99.0.1.2", "not-a-number" })
        {
            File.WriteAllText(path, stale);
            AssertEqual(161, ChromeStableVersion.CurrentMajor(folder, _ => Task.FromResult<string?>(invalid), clock),
                "D157: an invalid refresh must not change the returned major.");
            await ChromeStableVersion.RefreshCompletion(folder).WaitAsync(TimeSpan.FromSeconds(5));
            AssertEqual(stale, File.ReadAllText(path), "D157: an invalid version must leave the cache untouched.");
        }
    }

    private sealed class D157Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static async Task D157DownloadAsync(string folder, int status, bool custom, bool retry)
    {
        using var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        var prefix = $"http://127.0.0.1:{port}/";
        var started = HttpMockTools.Start([prefix], autoReply: false, pendingResponseTimeoutSeconds: 10);
        var destination = Path.Combine(folder, $"d157-{status}-{custom}.bin");
        try
        {
            var download = ConfigAssetTools.HttpDownload(prefix, destination,
                headers: custom ? new() { ["uSeR-aGeNt"] = "Ozel/1.0" } : null, timeoutSeconds: 10);

            async Task<TalvoraHttpMockRequest> Captured(int index)
            {
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    var requests = HttpMockTools.Read(started.ListenerId, consume: false).Requests;
                    if (requests.Count > index)
                        return requests[index];
                    await Task.Delay(20);
                }
                throw new InvalidOperationException("D157: expected download request was not captured.");
            }

            var first = await Captured(0);
            var firstAgents = D157UserAgents(first);
            Assert(firstAgents.Length == 1 && (custom ? firstAgents[0] == "Ozel/1.0" :
                firstAgents[0].Contains("Chrome/", StringComparison.Ordinal)),
                "D157: the first attempt must use exactly the selected identity.");
            _ = await HttpMockTools.Reply(started.ListenerId, first.RequestId, statusCode: status, body: "refused");
            if (retry)
            {
                var second = await Captured(1);
                var secondAgents = D157UserAgents(second);
                Assert(secondAgents.Length == 1 && secondAgents[0].StartsWith("Talvora/", StringComparison.Ordinal),
                    "D157: the retry must use exactly one Talvora User-Agent.");
                Assert(!File.Exists(destination), "D157: the refused response must not publish a file.");
                _ = await HttpMockTools.Reply(started.ListenerId, second.RequestId, body: "second-body");
                var result = await download;
                AssertEqual("talvora", result.UserAgent, "D157: the response must report the successful identity.");
                AssertEqual(2, result.Attempts, "D157: the response must report two attempts.");
                AssertEqual("second-body", File.ReadAllText(destination), "D157: only the successful body may be published.");
            }
            else
            {
                try
                {
                    _ = await download;
                    throw new InvalidOperationException("D157: a refused non-retryable download must throw.");
                }
                catch (HttpRequestException ex)
                {
                    AssertEqual((HttpStatusCode)status, ex.StatusCode!.Value, "D157: the original HTTP status must be preserved.");
                    if (status == 404)
                        AssertEqual("HTTP download failed with status 404 Not Found.", ex.Message, "D157: the existing 404 error must be unchanged.");
                }
                Assert(!File.Exists(destination), "D157: a refused download must not publish a file.");
            }
            AssertEqual(retry ? 2 : 1, HttpMockTools.Read(started.ListenerId, consume: false).Requests.Count,
                "D157: there must be no additional attempts.");
        }
        finally
        {
            _ = HttpMockTools.Stop(started.ListenerId);
        }
    }

    private static string[] D157UserAgents(TalvoraHttpMockRequest request) =>
        request.Headers.FirstOrDefault(pair => pair.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)).Value ?? [];
}
