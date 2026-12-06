using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Talvora.Shared;

namespace Talvora.Tray;

internal enum ReleaseCheckKind { UpToDate, NewerAvailable, Development, Failed }
internal sealed record ReleaseCheckResult(ReleaseCheckKind Kind, DateTimeOffset CheckedAtUtc,
    string? LatestVersion, string? FailureReason);

/// <summary>RL5: once-a-day release discovery; installing is ReleaseUpdateService's, on the user's click.</summary>
internal sealed class ReleaseCheckService : INotifyPropertyChanged, IDisposable
{
    internal sealed record AvailableRelease(
        string Version, string HtmlUrl, DateTimeOffset CheckedAtUtc, string? NotifiedVersion = null);

    private const string LatestReleaseUrl =
        "https://api.github.com/repos/bingoweb/Talvora-MCP/releases/latest";
    private const string TrustedReleasePrefix =
        "https://github.com/bingoweb/Talvora-MCP/releases/";
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions CacheOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly Lazy<ReleaseCheckService> Default = new(() =>
    {
        // Explicitly prevent GitHub redirect targets outside this approved endpoint.
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var info = typeof(ReleaseCheckService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Talvora", "ControlCenter", "release-check.json");
        var service = new ReleaseCheckService(client, info ?? "", path, ownsClient: true);
        service.Start();
        return service;
    });

    // Module initialization runs when the tray process starts, not when the user opens Settings.
    [ModuleInitializer]
    internal static void BeginReleaseCheckingAtTrayStartup()
    {
        if (Assembly.GetEntryAssembly()?.GetName().Name != "Talvora.Tray")
            return;
        _ = Default.Value;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (Default.IsValueCreated) Default.Value.Dispose();
        };
    }

    internal static ReleaseCheckService Instance => Default.Value;
    internal static string RunningVersion => (typeof(ReleaseCheckService).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "").Split('+')[0];

    private readonly HttpClient _client;
    private readonly string _cachePath;
    private readonly string _lastPath;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private Task<ReleaseCheckResult>? _inFlight;
    private readonly Version? _installedVersion;
    private readonly bool _development;
    private readonly bool _ownsClient;
    private readonly CancellationTokenSource _stop = new();
    private int _started;
    private int _disposed;
    private AvailableRelease? _current;

    internal ReleaseCheckService(
        HttpClient client, string buildVersion, string cachePath, bool ownsClient = false, TimeProvider? time = null)
    {
        _client = client;
        _cachePath = cachePath;
        _lastPath = Path.Combine(Path.GetDirectoryName(cachePath)!, "release-check-last.json");
        _time = time ?? TimeProvider.System;
        _ownsClient = ownsClient;
        _development = buildVersion.StartsWith("0.0.0.0-dev", StringComparison.Ordinal);
        var identity = buildVersion.Split('+')[0];
        _installedVersion = Version.TryParse(identity, out var parsed) ? parsed : null;
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(
            "Talvora", _installedVersion?.ToString() ?? "0.0.0.0"));
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        try
        {
            if (File.Exists(_lastPath))
            {
                var result = JsonFileStore.ReadBounded<ReleaseCheckResult>(_lastPath, 4096, CacheOptions);
                if (Enum.IsDefined(result.Kind) && (result.Kind != ReleaseCheckKind.NewerAvailable ||
                    (!_development && _installedVersion is not null &&
                     Version.TryParse(result.LatestVersion, out var latest) && latest > _installedVersion)))
                    LastResult = result;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   InvalidDataException or JsonException or ArgumentException)
        {
            // Corrupted caches are ignored; no tray error or toast.
        }

        if (_development || _installedVersion is null) return;
        try
        {
            if (!File.Exists(_cachePath)) return;
            var saved = JsonFileStore.ReadBounded<AvailableRelease>(
                _cachePath, 4096, CacheOptions);
            if (ValidNewer(saved.Version, saved.HtmlUrl))
                _current = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   InvalidDataException or JsonException or ArgumentException)
        {
            // Corrupted caches are ignored; no tray error or toast.
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal event Action<AvailableRelease>? ReleaseDiscovered;
    internal AvailableRelease? Current => _current;
    internal bool IsChecking { get; private set; }
    internal ReleaseCheckResult? LastResult { get; private set; }

    private static bool TryReadTag(string tag, out Version? version)
    {
        version = null;
        if (!Regex.IsMatch(tag, @"^v0\.0\.[0-9]+\.[0-9]+$", RegexOptions.CultureInvariant))
            return false;
        return Version.TryParse(tag.AsSpan(1), out version);
    }

    internal static bool IsApprovedReleaseUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.Port == 443 && uri.UserInfo.Length == 0 &&
        uri.AbsoluteUri.StartsWith(TrustedReleasePrefix, StringComparison.Ordinal);

    private bool ValidNewer(string? tagOrVersion, string? url)
    {
        if (_installedVersion is null || string.IsNullOrWhiteSpace(tagOrVersion) ||
            !IsApprovedReleaseUrl(url)) return false;
        var tag = tagOrVersion.StartsWith('v') ? tagOrVersion : "v" + tagOrVersion;
        return TryReadTag(tag, out var incoming) && incoming > _installedVersion;
    }

    private void SetCurrent(AvailableRelease? updated, bool discovered = false)
    {
        Publish(() =>
        {
            _current = updated;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Current)));
            if (discovered && updated is not null)
                ReleaseDiscovered?.Invoke(updated);
        });
    }

    private void SetIsChecking(bool value) => Publish(() =>
    {
        IsChecking = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecking)));
    });

    private void SetLastResult(ReleaseCheckResult result) => Publish(() =>
    {
        LastResult = result;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastResult)));
    });

    private static void Publish(Action publish)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted &&
            !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(publish);
        else
            publish();
    }

    internal async Task CheckOnceAsync(CancellationToken cancellationToken)
    {
        if (_development || _installedVersion is null) return;
        await RunSharedAsync(manual: false, cancellationToken);
    }

    internal Task<ReleaseCheckResult> CheckNowAsync(CancellationToken cancellationToken) =>
        RunSharedAsync(manual: true, cancellationToken);

    private Task<ReleaseCheckResult> RunSharedAsync(bool manual, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_inFlight is { IsCompleted: false } running)
                return running.WaitAsync(cancellationToken);
            SetIsChecking(true);
            _inFlight = RunCheckAsync(manual, cancellationToken);
            return _inFlight;
        }
    }

    private async Task<ReleaseCheckResult> RunCheckAsync(bool manual, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ReadReleaseAsync(manual, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await JsonFileStore.WriteAsync(_lastPath, result, CacheOptions, createBackup: false, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                TrayLog.Write("Son sürüm denetimi kaydedilemedi.", ex);
            }
            SetLastResult(result);
            return result;
        }
        finally
        {
            SetIsChecking(false);
        }
    }

    private async Task<ReleaseCheckResult> ReadReleaseAsync(bool manual, CancellationToken cancellationToken)
    {
        ReleaseCheckResult Failed(string reason) => new(ReleaseCheckKind.Failed, _time.GetUtcNow(), null, reason);
        const string unreadable = "GitHub yanıtı okunamadı";
        cancellationToken.ThrowIfCancellationRequested();
        if (!_development && _installedVersion is null)
            return Failed("Kurulu sürüm okunamadı");
        try
        {
            using var response = await _client.GetAsync(
                LatestReleaseUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return Failed($"GitHub beklenmeyen yanıt verdi (HTTP {(int)response.StatusCode})");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[262_145];
            var length = 0;
            while (length < buffer.Length)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
                if (count == 0) break;
                length += count;
            }
            if (length > 262_144) return Failed(unreadable);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("tag_name", out var tag) ||
                !root.TryGetProperty("html_url", out var htmlUrl) ||
                tag.ValueKind != JsonValueKind.String ||
                htmlUrl.ValueKind != JsonValueKind.String) return Failed(unreadable);
            var latestTag = tag.GetString();
            var link = htmlUrl.GetString();
            if (latestTag is null || !TryReadTag(latestTag, out var latest))
            {
                if (!_development)
                    await SaveCurrentAsync(null, false, cancellationToken);
                return Failed(unreadable);
            }
            var version = latestTag[1..];
            var checkedAt = _time.GetUtcNow();
            if (_development)
                return new(ReleaseCheckKind.Development, checkedAt, version, null);
            if (!IsApprovedReleaseUrl(link))
            {
                await SaveCurrentAsync(null, false, cancellationToken);
                return Failed(unreadable);
            }
            if (latest <= _installedVersion)
            {
                await SaveCurrentAsync(null, false, cancellationToken);
                return new(ReleaseCheckKind.UpToDate, checkedAt, version, null);
            }
            var updated = new AvailableRelease(version, link!, checkedAt, _current?.NotifiedVersion);
            var discovered = updated.NotifiedVersion != updated.Version;
            if (discovered)
                updated = updated with { NotifiedVersion = updated.Version };
            await SaveCurrentAsync(updated, discovered && !manual, cancellationToken);
            return new(ReleaseCheckKind.NewerAvailable, checkedAt, version, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return Failed("GitHub'a ulaşılamadı");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                   InvalidDataException or ArgumentException)
        {
            return Failed(unreadable);
        }
    }

    private async Task SaveCurrentAsync(AvailableRelease? updated, bool discovered, CancellationToken cancellationToken)
    {
        try
        {
            if (updated is not null)
                await JsonFileStore.WriteAsync(_cachePath, updated, CacheOptions, createBackup: false, cancellationToken);
            else if (File.Exists(_cachePath))
                File.Delete(_cachePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            TrayLog.Write("Yeni sürüm bilgisi kaydedilemedi.", ex);
        }
        SetCurrent(updated, discovered);
    }

    private void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        if (_development)
        {
            TrayLog.Write("Sürüm denetimi geliştirme sürümünde kapalı.");
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(InitialDelay, _stop.Token);
                while (!_stop.IsCancellationRequested)
                {
                    await CheckOnceAsync(_stop.Token);
                    await Task.Delay(RefreshInterval, _stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
        });
    }

    internal void ForceNewVersionForSmoke(string version)
    {
        if (TryReadTag("v" + version, out _))
            SetCurrent(new AvailableRelease(version,
                TrustedReleasePrefix + "tag/v" + version, _time.GetUtcNow()));
        else
            SetCurrent(null);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _stop.Dispose();
        if (_ownsClient) _client.Dispose();
    }
}
