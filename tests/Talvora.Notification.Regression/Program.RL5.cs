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

    private sealed class Rl5ScriptedHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return respond(request, cancellationToken);
        }
    }

    private static async Task AssertRl5ManualCheckAsync()
    {
        const string build = "0.0.2.1+abcdef1";
        const string badJson = "GitHub yanıtı okunamadı";
        var now = new DateTimeOffset(2026, 12, 6, 18, 45, 0, TimeSpan.Zero);
        var clock = new Rl5UpdateClock(now);
        var ct = CancellationToken.None;
        var folder = Directory.CreateTempSubdirectory("talvora-rl5-manual-");
        var index = 0;
        string Cache()
        {
            var path = Path.Combine(folder.FullName, (++index).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(path);
            return Path.Combine(path, "release-check.json");
        }
        static string LastPath(string path) => Path.Combine(Path.GetDirectoryName(path)!, "release-check-last.json");
        static void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("RL5 manual: " + message);
        }
        static HttpResponseMessage Reply(string tag) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = tag,
                html_url = "https://github.com/bingoweb/Talvora-MCP/releases/tag/" + tag,
            })),
        };
        try
        {
            var cache = Cache();
            using (var http = new HttpClient(new Rl5ScriptedHandler((_, _) => Task.FromResult(Reply("v0.0.2.1")))))
            using (var service = new ReleaseCheckService(http, build, cache, time: clock))
            {
                var result = await service.CheckNowAsync(ct);
                Check(result == new ReleaseCheckResult(ReleaseCheckKind.UpToDate, now, "0.0.2.1", null) &&
                    service.LastResult == result, "current release result and check time");
                using var reloadHttp = new HttpClient(new Rl5ScriptedHandler((_, _) => Task.FromResult(Reply("v0.0.2.1"))));
                using var reloaded = new ReleaseCheckService(reloadHttp, build, cache, time: clock);
                Check(reloaded.LastResult == result, "last result survives restart");
            }
            cache = Cache();
            using (var http = new HttpClient(new Rl5ScriptedHandler((_, _) => Task.FromResult(Reply("v0.0.2.2")))))
            using (var service = new ReleaseCheckService(http, build, cache, time: clock))
            {
                var notices = 0;
                service.ReleaseDiscovered += _ => notices++;
                var result = await service.CheckNowAsync(ct);
                using var saved = JsonDocument.Parse(File.ReadAllText(cache));
                Check(result.Kind == ReleaseCheckKind.NewerAvailable && service.Current?.Version == "0.0.2.2" &&
                    notices == 0 && saved.RootElement.GetProperty("notifiedVersion").GetString() == "0.0.2.2",
                    "manual discovery marks the new release but does not notify twice");
            }
            cache = Cache();
            var devHandler = new Rl5ScriptedHandler((_, _) => Task.FromResult(Reply("v0.0.2.1")));
            using (var http = new HttpClient(devHandler))
            using (var service = new ReleaseCheckService(http, "0.0.0.0-dev+abc1234", cache, time: clock))
            {
                var result = await service.CheckNowAsync(ct);
                Check(result.Kind == ReleaseCheckKind.Development && result.LatestVersion == "0.0.2.1" &&
                    devHandler.Requests == 1 && service.Current is null && !File.Exists(cache),
                    "development builds can inspect but never offer a release");
                await service.CheckOnceAsync(ct);
                Check(devHandler.Requests == 1, "scheduled development check stays disabled");
            }
            foreach (var failure in new (Func<HttpResponseMessage> Respond, string Reason, bool Clears)[]
            {
                (() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), "GitHub beklenmeyen yanıt verdi (HTTP 503)", false),
                (() => throw new HttpRequestException("fixture"), "GitHub'a ulaşılamadı", false),
                (() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") }, badJson, false),
                (() => Reply("vbad"), badJson, true),
            })
            {
                cache = Cache();
                var fail = false;
                using var http = new HttpClient(new Rl5ScriptedHandler((_, _) => Task.FromResult(fail ? failure.Respond() : Reply("v0.0.2.2"))));
                using var service = new ReleaseCheckService(http, build, cache, time: clock);
                await service.CheckNowAsync(ct);
                var old = service.Current;
                fail = true;
                var result = await service.CheckNowAsync(ct);
                Check(result.Kind == ReleaseCheckKind.Failed && result.FailureReason == failure.Reason &&
                    service.LastResult == result && (failure.Clears ? service.Current is null : service.Current == old),
                    "failure reason and release-cache policy: " + failure.Reason);
            }
            cache = Cache();
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sharedHandler = new Rl5ScriptedHandler(async (_, token) =>
            {
                arrived.TrySetResult();
                await resume.Task.WaitAsync(token);
                return Reply("v0.0.2.1");
            });
            using (var http = new HttpClient(sharedHandler))
            using (var service = new ReleaseCheckService(http, build, cache, time: clock))
            {
                var first = service.CheckNowAsync(ct);
                await arrived.Task;
                var second = service.CheckNowAsync(ct);
                Check(service.IsChecking && sharedHandler.Requests == 1, "concurrent callers share the pending request");
                resume.SetResult();
                Check(await first == await second && !service.IsChecking, "shared result and idle state");
                await service.CheckNowAsync(ct);
                Check(sharedHandler.Requests == 2, "completed requests must not be reused");
            }
            cache = Cache();
            var syncHandler = new Rl5ScriptedHandler((_, _) => Task.FromResult(Reply("v0.0.2.1")));
            using (var http = new HttpClient(syncHandler))
            using (var service = new ReleaseCheckService(http, build, cache, time: clock))
            {
                for (var attempt = 0; attempt < 3; attempt++) await service.CheckNowAsync(ct);
                Check(syncHandler.Requests == 3 && !service.IsChecking, "synchronous responses leave no stale in-flight state");
            }
            foreach (var kind in new[] { 9, (int)ReleaseCheckKind.NewerAvailable })
            {
                cache = Cache();
                File.WriteAllText(LastPath(cache), JsonSerializer.Serialize(new
                {
                    kind, checkedAtUtc = now, latestVersion = "0.0.2.1", failureReason = (string?)null,
                }));
                using var http = new HttpClient(new Rl5ScriptedHandler((_, _) => Task.FromResult(Reply("v0.0.2.1"))));
                using var service = new ReleaseCheckService(http, build, cache, time: clock);
                Check(service.LastResult is null, "invalid or stale last result must not load");
            }
            Check(ReleaseCheckText.Line(null, now, TimeZoneInfo.Utc) == "Güncelleme henüz denetlenmedi", "initial text");
            foreach (var (kind, version, reason, line, title, text, icon) in new[]
            {
                (ReleaseCheckKind.UpToDate, "0.0.2.1", "", "Güncel · en yeni sürüm 0.0.2.1 · son denetim 18:45:00", "Talvora güncel", "En yeni sürüm 0.0.2.1 kurulu.", ToolTipIcon.Info),
                (ReleaseCheckKind.NewerAvailable, "0.0.2.2", "", "Yeni sürüm hazır: 0.0.2.2 · tepsi menüsünden ya da Ayarlar › Hakkında'dan kurabilirsin · son denetim 18:45:00", "Talvora 0.0.2.2 hazır", "Tepsi menüsünden ya da Kontrol Merkezi'nden tek tıkla kurabilirsin; geçiş sırasında Talvora birkaç saniye yanıt vermez.", ToolTipIcon.Info),
                (ReleaseCheckKind.Development, "0.0.2.1", "", "Geliştirme sürümü · yayımlanan en yeni sürüm 0.0.2.1 · son denetim 18:45:00", "Geliştirme sürümü", "Yayımlanan en yeni sürüm 0.0.2.1. Geliştirme sürümüne güncelleme önerilmez.", ToolTipIcon.Info),
                (ReleaseCheckKind.Failed, "", badJson, "Denetlenemedi: GitHub yanıtı okunamadı · son deneme 18:45:00", "Güncelleme denetlenemedi", "GitHub yanıtı okunamadı. Biraz sonra yeniden dene.", ToolTipIcon.Warning),
            })
            {
                var result = new ReleaseCheckResult(kind, now, version, reason);
                Check(ReleaseCheckText.Line(result, now, TimeZoneInfo.Utc) == line &&
                    ReleaseCheckText.Notification(result) == (title, text, icon), "exact result and notice for " + kind);
            }
            var yesterday = new ReleaseCheckResult(ReleaseCheckKind.UpToDate,
                new DateTimeOffset(2026, 12, 5, 9, 3, 4, TimeSpan.Zero), "0.0.2.1", null);
            Check(ReleaseCheckText.Line(yesterday, now, TimeZoneInfo.Utc) == "Güncel · en yeni sürüm 0.0.2.1 · son denetim 5 Aralık 09:03:04",
                "earlier dates include Turkish day and month");
            Console.WriteLine("RL5_MANUAL_CHECK_GREEN");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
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
