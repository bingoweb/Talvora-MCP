using System.Net;
using System.Net.Http;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Talvora.Tray;

internal static partial class Program
{
    private sealed class Rl5UpdateClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Rl5UpdateHandler(byte[] installer, string sums) : HttpMessageHandler
    {
        internal List<string> Requested { get; } = [];
        internal long? SumsLength;
        internal long? InstallerLength;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal string FinalHost = "release-assets.githubusercontent.com";

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!.AbsoluteUri);
            if (request.Headers.UserAgent.ToString() != "Talvora/0.0.2.1")
                throw new InvalidOperationException("RL5: update must send the running release as User-Agent.");
            var isSums = request.RequestUri.AbsolutePath.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal);
            var response = new HttpResponseMessage(Status)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://" + FinalHost + "/asset"),
                Content = new ByteArrayContent(isSums ? Encoding.UTF8.GetBytes(sums) : installer),
            };
            if ((isSums ? SumsLength : InstallerLength) is { } length)
                response.Content.Headers.ContentLength = length;
            return Task.FromResult(response);
        }
    }

    private static async Task AssertRl5ReleaseUpdateAsync()
    {
        const string fromVersion = "0.0.2.1";
        const string toVersion = "0.0.9.9";
        const string fileName = "Talvora-Kurulum-0.0.9.9.exe";
        const string downloadError = "Güncelleme indirilemedi. Daha sonra yeniden dene.";
        const string verificationError = "İndirilen dosya doğrulanamadı; kurulum başlatılmadı.";
        const string prefix = "https://github.com/bingoweb/Talvora-MCP/releases/download/v0.0.9.9/";
        var bytes = Encoding.UTF8.GetBytes("RL5 installer fixture; never executed");
        var good = Convert.ToHexStringLower(SHA256.HashData(bytes)) + "  " + fileName + "\n";
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new Rl5UpdateClock(now);
        var folder = Path.Combine(Path.GetTempPath(), "talvora-rl5-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var index = 0;
            async Task RunCase(string sums, string? expected, Action<Rl5UpdateHandler>? configure = null,
                string version = toVersion, Func<ProcessStartInfo, Process?>? launch = null)
            {
                var root = Path.Combine(folder, (++index).ToString(System.Globalization.CultureInfo.InvariantCulture));
                var handler = new Rl5UpdateHandler(bytes, sums);
                configure?.Invoke(handler);
                using var http = new HttpClient(handler);
                ProcessStartInfo? launched = null;
                var service = new ReleaseUpdateService(http, root, start =>
                {
                    launched = start;
                    return launch is null ? Process.GetCurrentProcess() : launch(start);
                }, clock, fromVersion);
                var result = await service.InstallAsync(version, CancellationToken.None);
                if (result != expected)
                    throw new InvalidOperationException("RL5 update outcome mismatch: " + result + " expected " + expected);
                var pending = Path.Combine(root, "pending.json");
                var exe = Path.Combine(root, toVersion, fileName);
                if (expected is null)
                {
                    if (launched?.FileName != exe || launched.Arguments != "--silent" || !launched.UseShellExecute ||
                        !File.Exists(exe) || !service.Launched || !File.Exists(pending) ||
                        !handler.Requested.SequenceEqual(new[] { prefix + "SHA256SUMS.txt", prefix + fileName }))
                        throw new InvalidOperationException("RL5: verified installer must launch silently with the expected paths and marker.");
                    using var json = JsonDocument.Parse(File.ReadAllText(pending));
                    if (json.RootElement.GetProperty("fromVersion").GetString() != fromVersion ||
                        json.RootElement.GetProperty("toVersion").GetString() != toVersion)
                        throw new InvalidOperationException("RL5: pending update marker must describe both releases.");
                    var notice = service.ReadStartupNotice(toVersion);
                    if (notice != new ReleaseUpdateService.StartupNotice("Talvora 0.0.9.9 sürümüne güncellendi",
                            "Ayarların ve bağlantıların olduğu gibi korundu.", ToolTipIcon.Info) ||
                        File.Exists(pending) || Directory.Exists(Path.Combine(root, toVersion)))
                        throw new InvalidOperationException("RL5: successful update must report success and clean old downloads.");
                }
                else
                {
                    if ((launch is null && launched is not null) || service.Launched || File.Exists(pending) ||
                        (Directory.Exists(root) && Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                            .Any(path => path.EndsWith(".exe", StringComparison.Ordinal) || path.EndsWith(".part", StringComparison.Ordinal))))
                        throw new InvalidOperationException("RL5: a failed update must not leave an executable, partial file or pending marker.");
                }
            }

            await RunCase(good, null);
            await RunCase(new string('0', 64) + "  " + fileName + "\n", verificationError);
            await RunCase(good.Replace(fileName, "other.exe", StringComparison.Ordinal), verificationError);
            await RunCase(good + good, verificationError);
            await RunCase(good, downloadError, handler => handler.SumsLength = 5000);
            await RunCase(good, downloadError, handler => handler.InstallerLength = 600L * 1024 * 1024);
            await RunCase(good, downloadError, handler => handler.Status = HttpStatusCode.NotFound);
            await RunCase(good, downloadError, handler => handler.FinalHost = "evil.example");
            await RunCase(good, downloadError, version: "0.0.9");
            await RunCase(good, "Güncelleme iptal edildi.", launch: _ => throw new Win32Exception(1223));
            await RunCase(good, downloadError, launch: _ => null);

            var markerRoot = Path.Combine(folder, "startup");
            Directory.CreateDirectory(markerRoot);
            var marker = Path.Combine(markerRoot, "pending.json");
            using var startupHttp = new HttpClient(new Rl5UpdateHandler(bytes, good));
            var startup = new ReleaseUpdateService(startupHttp, markerRoot, _ => null, clock, fromVersion);
            void WriteMarker(int minutes) => File.WriteAllText(marker, JsonSerializer.Serialize(new
            {
                fromVersion, toVersion, startedAtUtc = now.AddMinutes(-minutes),
            }));
            WriteMarker(16);
            if (startup.ReadStartupNotice(fromVersion) != new ReleaseUpdateService.StartupNotice("Güncelleme tamamlanmadı",
                    "Talvora 0.0.2.1 ile çalışmaya devam ediyor; Kontrol Merkezi'nden yeniden deneyebilirsin.", ToolTipIcon.Warning) ||
                File.Exists(marker))
                throw new InvalidOperationException("RL5: an old pending marker must report failure and be removed.");
            WriteMarker(5);
            if (startup.ReadStartupNotice(fromVersion) is not null || !File.Exists(marker))
                throw new InvalidOperationException("RL5: a recent pending marker must remain silent and be preserved.");
            File.WriteAllText(marker, "{broken");
            if (startup.ReadStartupNotice(fromVersion) is not null || File.Exists(marker) ||
                startup.ReadStartupNotice(fromVersion) is not null)
                throw new InvalidOperationException("RL5: malformed or absent update marker must not notify.");

            var checkHandler = new Rl5FakeGitHubHandler { Tag = "v" + toVersion, Url = prefix.Replace("/download/", "/tag/", StringComparison.Ordinal).TrimEnd('/') };
            using var checkHttp = new HttpClient(checkHandler);
            var cache = Path.Combine(folder, "release-check.json");
            using var checker = new ReleaseCheckService(checkHttp, fromVersion, cache);
            var discoveries = 0;
            checker.ReleaseDiscovered += release => { if (release.Version == toVersion) discoveries++; };
            await checker.CheckOnceAsync(CancellationToken.None);
            await checker.CheckOnceAsync(CancellationToken.None);
            using var saved = JsonDocument.Parse(File.ReadAllText(cache));
            if (discoveries != 1 || saved.RootElement.GetProperty("notifiedVersion").GetString() != toVersion)
                throw new InvalidOperationException("RL5: each discovered release must notify once and persist its version.");
            Console.WriteLine("RL5_RELEASE_UPDATE_GREEN");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class Rl5FakeGitHubHandler : HttpMessageHandler
    {
        internal string Tag = "v0.0.2.0";
        internal string Url = "https://github.com/bingoweb/Talvora-MCP/releases/tag/v0.0.2.0";
        internal string Body = "";
        internal int PayloadBytes;
        internal int Calls;
        internal string? UserAgent;
        internal string? Accept;
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.RequestUri?.AbsoluteUri !=
                "https://api.github.com/repos/bingoweb/Talvora-MCP/releases/latest")
                throw new InvalidOperationException("RL5: request may contact only the approved GitHub latest-release endpoint.");
            UserAgent = request.Headers.UserAgent.ToString();
            Accept = request.Headers.Accept.ToString();
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                tag_name = Tag,
                html_url = Url,
                body = Body,
            });
            PayloadBytes = Encoding.UTF8.GetByteCount(payload);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static async Task AssertRl5ReleaseCheckAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "talvora-rl5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var cache = Path.Combine(folder, "release-check.json");
            var mock = new Rl5FakeGitHubHandler();
            using var http = new HttpClient(mock);
            using var service = new ReleaseCheckService(http, "0.0.1.0+abcdef1", cache);
            await service.CheckOnceAsync(CancellationToken.None);
            if (mock.Calls != 1 || mock.UserAgent != "Talvora/0.0.1.0" ||
                mock.Accept != "application/vnd.github+json" ||
                http.Timeout != TimeSpan.FromSeconds(15) ||
                service.Current?.Version != "0.0.2.0" ||
                service.Current?.HtmlUrl != mock.Url ||
                service.Current?.CheckedAtUtc is null ||
                !File.Exists(cache))
                throw new InvalidOperationException("RL5: newer validated GitHub version is not stored with its approved link and request headers.");
            using var reloadHttp = new HttpClient(mock, disposeHandler: false);
            using (var reloaded = new ReleaseCheckService(reloadHttp, "0.0.1.0+abcdef1", cache))
            {
                if (reloaded.Current?.Version != "0.0.2.0")
                    throw new InvalidOperationException("RL5: the persisted newer release is not loaded when the tray restarts.");
            }

            foreach (var invalid in new[]
            {
                (Tag: "v0.0.1.0", Url: mock.Url),
                (Tag: "v0.0.0.9", Url: mock.Url),
                (Tag: "v0.0.2.0-rc1", Url: mock.Url),
                (Tag: "v1.0.2.0", Url: mock.Url),
                (Tag: "v0.0.2.0", Url: "https://attacker.invalid/releases/tag/v0.0.2.0"),
                (Tag: "v0.0.2.0", Url: "http://github.com/bingoweb/Talvora-MCP/releases/tag/v0.0.2.0"),
                (Tag: "v0.0.2.0", Url: "https://github.com/bingoweb/Talvora-MCP/releases.evil/tag/v0.0.2.0"),
            })
            {
                mock.Tag = invalid.Tag;
                mock.Url = invalid.Url;
                await service.CheckOnceAsync(CancellationToken.None);
                if (service.Current is not null)
                    throw new InvalidOperationException("RL5: non-newer, invalid or unsafe GitHub release must not show a notification: " + invalid);
            }

            mock.Body = new string('n', 40_000);
            mock.Tag = "v0.0.3.0";
            mock.Url = "https://github.com/bingoweb/Talvora-MCP/releases/tag/v0.0.3.0";
            await service.CheckOnceAsync(CancellationToken.None);
            if (mock.PayloadBytes is < 39_000 or > 45_000 ||
                service.Current?.Version != "0.0.3.0" ||
                service.Current?.HtmlUrl != mock.Url || !File.Exists(cache))
                throw new InvalidOperationException(
                    "D74: a 40 KB GitHub release response with long notes must set the newer release state.");

            var accepted = service.Current;
            mock.Body = new string('n', 262_145);
            mock.Tag = "v0.0.4.0";
            mock.Url = "https://github.com/bingoweb/Talvora-MCP/releases/tag/v0.0.4.0";
            await service.CheckOnceAsync(CancellationToken.None);
            if (mock.PayloadBytes <= 262_144 || service.Current != accepted)
                throw new InvalidOperationException(
                    "D74: a GitHub release response over 256 KB must be ignored without changing current state.");

            using var devHttp = new HttpClient(mock, disposeHandler: false);
            using var development = new ReleaseCheckService(devHttp, "0.0.0.0-dev+abc1234", cache);
            var before = mock.Calls;
            await development.CheckOnceAsync(CancellationToken.None);
            if (mock.Calls != before || development.Current is not null)
                throw new InvalidOperationException("RL5: development versions must not make even one GitHub request or show cached news.");
            var shared = ReleaseCheckService.Instance;
            shared.ForceNewVersionForSmoke("");
            var shell = new Talvora.Tray.ViewModels.ShellViewModel(() => Task.CompletedTask);
            var settings = new Talvora.Tray.ViewModels.SettingsViewModel();
            if (shell.IsNewVersionKnown || settings.HasNewVersion ||
                shell.NewVersionHelpText.Length > 0)
                throw new InvalidOperationException("RL5: no release should leave the rail and About section quiet.");
            shared.ForceNewVersionForSmoke("0.0.9.9");
            if (!shell.IsNewVersionKnown || !settings.HasNewVersion ||
                shell.NewVersionHelpText != "Yeni sürüm hazır" ||
                settings.NewVersionText != "Yeni sürüm hazır: 0.0.9.9" ||
                settings.NewVersionHtmlUrl?.AbsoluteUri !=
                    "https://github.com/bingoweb/Talvora-MCP/releases/tag/v0.0.9.9" ||
                Talvora.Tray.Controls.NavRailItem.HasDotProperty.DefaultMetadata.DefaultValue is not false)
                throw new InvalidOperationException("RL5: rail dot, screen text or secure release-notes link were not bound.");
            shared.ForceNewVersionForSmoke("");
            if (shell.IsNewVersionKnown || settings.HasNewVersion)
                throw new InvalidOperationException("RL5: the new-version state did not clear.");
            Console.WriteLine("RL5_RELEASE_CHECK_GREEN");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
