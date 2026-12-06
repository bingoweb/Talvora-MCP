using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Talvora.Shared;

namespace Talvora.Tray;

/// <summary>RL5: verify the release assets before launching a user-requested update.</summary>
internal sealed partial class ReleaseUpdateService : INotifyPropertyChanged
{
    internal sealed record StartupNotice(string Title, string Text, ToolTipIcon Icon);
    private sealed record PendingUpdate(string FromVersion, string ToVersion, DateTimeOffset StartedAtUtc);

    private const string DownloadError = "Güncelleme indirilemedi. Daha sonra yeniden dene.";
    private const string VerificationError = "İndirilen dosya doğrulanamadı; kurulum başlatılmadı.";
    private const string DownloadPrefix = "https://github.com/bingoweb/Talvora-MCP/releases/download/v";
    private const int SumsLimit = 4096;
    private const int InstallerLimit = 536_870_912;
    private static readonly JsonSerializerOptions MarkerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly Lazy<ReleaseUpdateService> Default = new(() => new ReleaseUpdateService(
        TalvoraHttp.CreateClient(allowAutoRedirect: true, timeout: Timeout.InfiniteTimeSpan),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Talvora", "Updates"),
        Process.Start, TimeProvider.System, ReleaseCheckService.RunningVersion));

    internal static ReleaseUpdateService Instance => Default.Value;

    private readonly HttpClient _client;
    private readonly string _updatesRoot;
    private readonly Func<ProcessStartInfo, Process?> _launcher;
    private readonly TimeProvider _time;
    private readonly string _runningVersion;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string MarkerPath => Path.Combine(_updatesRoot, "pending.json");

    internal ReleaseUpdateService(HttpClient client, string updatesRoot,
        Func<ProcessStartInfo, Process?> launcher, TimeProvider time, string runningVersion)
    {
        _client = client;
        _updatesRoot = updatesRoot;
        _launcher = launcher;
        _time = time;
        _runningVersion = runningVersion;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal bool IsBusy { get; private set; }
    internal bool Launched { get; private set; }

    [GeneratedRegex(@"^0\.0\.[0-9]{1,5}\.[0-9]{1,5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^(?<hash>[0-9a-f]{64})  (?<name>\S+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex SumsPattern();

    internal async Task<string?> InstallAsync(string version, CancellationToken cancellationToken)
    {
        if (!_gate.Wait(0))
            return null;
        string? part = null;
        string? executable = null;
        var markerWritten = false;
        var succeeded = false;
        try
        {
            if (Launched)
                return null;
            IsBusy = true;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBusy)));
            if (!VersionPattern().IsMatch(version))
                return DownloadError;
            var fileName = $"Talvora-Kurulum-{version}.exe";
            var prefix = DownloadPrefix + version + "/";
            using var sums = new MemoryStream();
            await DownloadAsync(prefix + "SHA256SUMS.txt", sums, SumsLimit, TimeSpan.FromSeconds(30), cancellationToken);
            var matching = Encoding.UTF8.GetString(sums.ToArray()).Split('\n')
                .Select(line => SumsPattern().Match(line))
                .Where(match => match.Success && match.Groups["name"].Value == fileName)
                .Select(match => match.Groups["hash"].Value)
                .ToArray();
            if (matching.Length != 1)
                return VerificationError;

            var versionRoot = Path.Combine(_updatesRoot, version);
            Directory.CreateDirectory(versionRoot);
            var finalPath = Path.Combine(versionRoot, fileName);
            var partPath = finalPath + ".part";
            await using (var destination = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                part = partPath;
                await DownloadAsync(prefix + fileName, destination, InstallerLimit, TimeSpan.FromMinutes(10), cancellationToken);
            }

            string hash;
            await using (var input = File.OpenRead(partPath))
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken));
            if (!string.Equals(hash, matching[0], StringComparison.Ordinal))
                return VerificationError;

            File.Move(partPath, finalPath, overwrite: true);
            part = null;
            executable = finalPath;
            await JsonFileStore.WriteAsync(MarkerPath, new PendingUpdate(_runningVersion, version, _time.GetUtcNow()),
                MarkerOptions, createBackup: false, cancellationToken);
            markerWritten = true;
            cancellationToken.ThrowIfCancellationRequested();
            using var process = _launcher(new ProcessStartInfo(finalPath) { UseShellExecute = true, Arguments = "--silent" });
            if (process is null)
                return DownloadError;
            succeeded = true;
            Launched = true;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Launched)));
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "Güncelleme iptal edildi.";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
                                   OperationCanceledException or Win32Exception or InvalidOperationException or
                                   InvalidDataException or ArgumentException or JsonException)
        {
            TrayLog.Write("Güncelleme başlatılamadı.", ex);
            return DownloadError;
        }
        finally
        {
            if (!succeeded)
            {
                if (part is not null) TryDeleteFile(part);
                if (executable is not null) TryDeleteFile(executable);
                if (markerWritten) TryDeleteFile(MarkerPath);
            }
            IsBusy = false;
            _gate.Release();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBusy)));
        }
    }

    private async Task DownloadAsync(string url, Stream destination, int limit, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Talvora", _runningVersion));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        var finalUri = response.RequestMessage?.RequestUri;
        var host = finalUri?.Host;
        if (!response.IsSuccessStatusCode || finalUri?.Scheme != Uri.UriSchemeHttps || host is null ||
            (!host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
             !host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)) ||
            response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("Güncelleme dosyası güvenli adresten veya izin verilen boyutta gelmedi.");

        await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var count = await input.ReadAsync(buffer.AsMemory(), deadline.Token);
            if (count == 0) break;
            total += count;
            if (total > limit)
                throw new InvalidDataException("Güncelleme dosyası boyut sınırını aştı.");
            await destination.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
        }
    }

    internal StartupNotice? ReadStartupNotice(string runningVersion)
    {
        if (!File.Exists(MarkerPath))
            return null;
        PendingUpdate marker;
        try
        {
            marker = JsonFileStore.ReadBounded<PendingUpdate>(MarkerPath, SumsLimit, MarkerOptions);
            if (string.IsNullOrEmpty(marker.FromVersion) || string.IsNullOrEmpty(marker.ToVersion) ||
                !VersionPattern().IsMatch(marker.FromVersion) || !VersionPattern().IsMatch(marker.ToVersion) ||
                marker.StartedAtUtc == default)
                throw new InvalidDataException("Güncelleme kaydı geçersiz.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            TryDeleteFile(MarkerPath);
            return null;
        }

        if (string.Equals(runningVersion, marker.ToVersion, StringComparison.Ordinal))
        {
            TryDeleteFile(MarkerPath);
            try
            {
                foreach (var folder in Directory.EnumerateDirectories(_updatesRoot))
                {
                    if (VersionPattern().IsMatch(Path.GetFileName(folder)))
                        Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TrayLog.Write("Eski güncelleme dosyaları temizlenemedi.", ex);
            }
            return new StartupNotice($"Talvora {runningVersion} sürümüne güncellendi",
                "Ayarların ve bağlantıların olduğu gibi korundu.", ToolTipIcon.Info);
        }
        if (_time.GetUtcNow() - marker.StartedAtUtc < TimeSpan.FromMinutes(15))
            return null;
        TryDeleteFile(MarkerPath);
        return new StartupNotice("Güncelleme tamamlanmadı",
            $"Talvora {runningVersion} ile çalışmaya devam ediyor; Kontrol Merkezi'nden yeniden deneyebilirsin.", ToolTipIcon.Warning);
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TrayLog.Write("Güncelleme dosyası temizlenemedi.", ex);
        }
    }
}
