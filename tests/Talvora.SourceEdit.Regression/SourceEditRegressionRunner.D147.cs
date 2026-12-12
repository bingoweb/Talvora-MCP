using System.Net;
using System.Net.Sockets;
using Talvora.Tools;

internal static partial class SourceEditRegressionRunner
{
    private static async Task HttpToolsSendUserAgentAsync()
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
            _ = await ConfigAssetTools.HttpDownload(prefix, Path.Combine(fixture.OrdinaryRoot, "d147.bin"));
            _ = await DeveloperTools.HttpRequest("GET", prefix, headers: new() { ["User-Agent"] = "Ozel/1.0" });
            var requests = HttpMockTools.Read(started.ListenerId, consume: false).Requests;
            AssertEqual(3, requests.Count, "D147: all three HTTP requests must be captured.");

            static string[] UserAgents(TalvoraHttpMockRequest request) =>
                request.Headers.FirstOrDefault(pair => pair.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)).Value ?? [];

            foreach (var request in requests.Take(2))
            {
                var agents = UserAgents(request);
                Assert(agents.Length == 1 && agents[0].StartsWith("Mozilla/5.0 (Windows NT 10.0; Win64; x64)", StringComparison.Ordinal) &&
                    agents[0].Contains("Chrome/", StringComparison.Ordinal), "D157: HTTP requests and downloads must send one Chrome User-Agent.");
            }
            var custom = UserAgents(requests[2]);
            Assert(custom.Length == 1 && custom[0] == "Ozel/1.0",
                "D147: an explicit User-Agent must replace the default.");
        }
        finally
        {
            _ = HttpMockTools.Stop(started.ListenerId);
        }
    }
}
