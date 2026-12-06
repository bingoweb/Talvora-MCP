#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Talvora.Installer;

internal enum PowerShellRemoval { Removed, ScheduledForReboot, Kept }
internal enum PowerShellUpgrade { Upgraded, Kept }

internal static partial class InstallerEngine
{
    private const string DownloadError =
        "PowerShell 7 indirilemedi. İnternet bağlantını kontrol edip kurulumu yeniden başlat.";
    private const string IntegrityError =
        "İndirilen PowerShell 7 paketi doğrulanamadı; güvenlik için kurulmadı.";
    private const string InstallHelp =
        "https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows";

    internal sealed record PowerShellPin(string Version, string Url, string Sha256);

    internal static async Task EnsurePowerShell7Async(
        IProgress<InstallProgress> progress, CancellationToken cancellationToken,
        Func<bool>? availabilityProbe = null)
    {
        if ((availabilityProbe ?? IsPowerShell7Available)())
        {
            InstallerLog.Write("PowerShell 7 hazır.");
            return;
        }

        var pin = ReadPowerShellPin();
        var path = GetPowerShellPackagePath(pin.Version);
        try
        {
            await DownloadPowerShell7PackageAsync(pin, path, progress, cancellationToken);
            using (var verifiedStream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                progress.Report(new InstallProgress(5, "PowerShell 7 kuruluyor…"));
                await InstallPowerShell7FromVerifiedZipAsync(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    verifiedStream, pin, AddMachinePathEntry, cancellationToken);
            }
        }
        finally
        {
            DeletePowerShellPackage(path);
        }
    }

    internal static async Task<(string Folder, string Staging)?> PreparePowerShellUpgradeAsync(
        IProgress<InstallProgress> progress, CancellationToken ct)
    {
        try
        {
            var pin = ReadPowerShellPin();
            var owned = FindTalvoraPowerShellToUpgrade(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), pin.Version);
            if (owned is not { } upgrade)
                return null;

            DeletePowerShellLeftovers(Path.GetDirectoryName(upgrade.Folder)!);
            progress.Report(new InstallProgress(5, "PowerShell 7 güncelleniyor…"));
            var path = GetPowerShellPackagePath(pin.Version);
            try
            {
                await DownloadPowerShell7PackageAsync(pin, path, null, ct);
                using var verifiedStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                ValidatePowerShell7PackageHash(verifiedStream, pin.Sha256);
                return (upgrade.Folder, await StagePowerShellUpgradeAsync(upgrade.Folder,
                    verifiedStream, pin.Version, upgrade.PathEntryAdded, ct));
            }
            finally
            {
                DeletePowerShellPackage(path);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            InstallerLog.Write("PowerShell 7 upgrade skipped", error);
            return null;
        }
    }

    internal static async Task<string> InstallPowerShell7FromVerifiedZipAsync(
        string programFilesRoot, FileStream verifiedStream, PowerShellPin pin,
        Func<string, bool> addPathEntry, CancellationToken ct)
    {
        ValidatePowerShell7PackageHash(verifiedStream, pin.Sha256);
        var folder = await ExtractPowerShell7ZipAsync(verifiedStream, programFilesRoot, pin.Version, ct);
        bool pathEntryAdded;
        try
        {
            pathEntryAdded = addPathEntry(folder);
        }
        catch (Exception error)
        {
            InstallerLog.Write("PowerShell 7 machine PATH update failed", error);
            pathEntryAdded = false;
        }
        if (pathEntryAdded)
        {
            var marker = Path.Combine(folder, "talvora-installed.json");
            var temporary = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, PowerShellMarkerJson(pin.Version, true), ct);
                File.Move(temporary, marker, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        return folder;
    }

    internal static async Task<string> VerifyPowerShell7DownloadAsync(CancellationToken cancellationToken)
    {
        var pin = ReadPowerShellPin();
        var path = GetPowerShellPackagePath(pin.Version);
        try
        {
            await DownloadPowerShell7PackageAsync(pin, path, null, cancellationToken);
            using (var verifiedStream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ValidatePowerShell7PackageHash(verifiedStream, pin.Sha256);
            }
            return pin.Version;
        }
        finally
        {
            DeletePowerShellPackage(path);
        }
    }

    private static bool IsPowerShell7Available()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (File.Exists(Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe")))
            return true;

        var machinePath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine);
        foreach (var entry in (machinePath ?? string.Empty).Split(Path.PathSeparator))
        {
            var directory = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            if (Path.IsPathFullyQualified(directory) &&
                File.Exists(Path.Combine(directory, "pwsh.exe")))
                return true;
        }
        return false;
    }

    private static PowerShellPin ReadPowerShellPin()
    {
        using var resource = typeof(InstallerEngine).Assembly
            .GetManifestResourceStream("Talvora.PowerShellPin.json")
            ?? throw new InvalidOperationException("PowerShell 7 sürüm doğrulama bilgisi bulunamadı.");
        using var reader = new StreamReader(resource);
        return ParsePowerShellPin(reader.ReadToEnd());
    }

    internal static PowerShellPin ParsePowerShellPin(string json)
    {
        using var document = JsonDocument.Parse(json);
        var pin = document.RootElement;
        var version = pin.GetProperty("version").GetString() ?? string.Empty;
        var url = pin.GetProperty("url").GetString() ?? string.Empty;
        var sha256 = pin.GetProperty("sha256").GetString() ?? string.Empty;
        if (!Regex.IsMatch(version, @"^7\.\d+\.\d+$", RegexOptions.CultureInvariant) ||
            !string.Equals(url,
                $"https://github.com/PowerShell/PowerShell/releases/download/v{version}/PowerShell-{version}-win-x64.zip",
                StringComparison.Ordinal) ||
            !Regex.IsMatch(sha256, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("PowerShell 7 sürüm doğrulama bilgisi geçersiz.");
        return new PowerShellPin(version, url, sha256);
    }

    private static string GetPowerShellPackagePath(string version) =>
        Path.Combine(Path.GetTempPath(), $"Talvora-PowerShell-{version}-{Guid.NewGuid():N}.zip");

    private static async Task DownloadPowerShell7PackageAsync(
        PowerShellPin pin, string path, IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await client.GetAsync(
                pin.Url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is not > 0)
                progress?.Report(new InstallProgress(3, "PowerShell 7 indiriliyor…"));
            await using var source = await response.Content.ReadAsStreamAsync(deadline.Token);
            await using var destination = new FileStream(
                path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            long downloaded = 0;
            var lastPercent = -1;
            int read;
            while ((read = await source.ReadAsync(buffer, deadline.Token)) != 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
                downloaded += read;
                if (contentLength is > 0)
                {
                    var percent = (int)(downloaded * 100 / contentLength.Value);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report(new InstallProgress(3,
                            $"PowerShell 7 indiriliyor… %{percent.ToString(CultureInfo.InvariantCulture)}"));
                    }
                }
            }
            await destination.FlushAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or
            OperationCanceledException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(DownloadError, error);
        }
    }

    internal static void ValidatePowerShell7PackageHash(FileStream stream, string expectedHash)
    {
        stream.Position = 0;
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (!string.Equals(hash, expectedHash, StringComparison.Ordinal))
            throw new InvalidOperationException(IntegrityError);
    }

    internal static string PowerShellMarkerJson(string version, bool pathEntryAdded) =>
        $$"""{"version":"{{version}}","pathEntryAdded":{{(pathEntryAdded ? "true" : "false")}}}""";

    internal static async Task StagePowerShell7Async(
        Stream zip, string stagingFolder, string version, bool pathEntryAdded, CancellationToken ct)
    {
        await ZipFile.ExtractToDirectoryAsync(zip, stagingFolder, ct);
        if (!File.Exists(Path.Combine(stagingFolder, "pwsh.exe")))
            throw PowerShellZipError("paket içinde pwsh.exe yok");
        await File.WriteAllTextAsync(Path.Combine(stagingFolder, "talvora-installed.json"),
            PowerShellMarkerJson(version, pathEntryAdded), ct);
    }

    internal static async Task<string> ExtractPowerShell7ZipAsync(
        Stream zip, string programFilesRoot, string version, CancellationToken ct)
    {
        var powerShellRoot = Path.Combine(programFilesRoot, "PowerShell");
        var finalFolder = Path.Combine(powerShellRoot, "7");
        if (Directory.Exists(finalFolder))
            throw PowerShellZipError(@"C:\Program Files\PowerShell\7 klasörü zaten var");

        Directory.CreateDirectory(powerShellRoot);
        var stagingFolder = Path.Combine(powerShellRoot, $"7.talvora-{Guid.NewGuid():N}");
        var moved = false;
        try
        {
            DeletePowerShellLeftovers(powerShellRoot);
            await StagePowerShell7Async(zip, stagingFolder, version, false, ct);
            Directory.Move(stagingFolder, finalFolder);
            moved = true;
            return finalFolder;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw PowerShellZipError($"paket açılamadı ({error.Message})", error);
        }
        finally
        {
            if (!moved)
            {
                try
                {
                    if (Directory.Exists(stagingFolder))
                        Directory.Delete(stagingFolder, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    InstallerLog.Write("PowerShell 7 staging cleanup failed", e);
                }
            }
        }
    }

    internal static void DeletePowerShellLeftovers(string powerShellRoot)
    {
        foreach (var leftover in Directory.EnumerateDirectories(powerShellRoot, "7.talvora-*"))
        {
            try
            {
                Directory.Delete(leftover, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                InstallerLog.Write("PowerShell 7 previous staging cleanup failed", error);
            }
        }
    }

    internal static async Task<string> StagePowerShellUpgradeAsync(
        string folder, Stream verifiedZip, string pinVersion, bool pathEntryAdded, CancellationToken ct)
    {
        var staging = folder + ".talvora-" + Guid.NewGuid().ToString("N");
        try
        {
            await StagePowerShell7Async(verifiedZip, staging, pinVersion, pathEntryAdded, ct);
            return staging;
        }
        catch
        {
            try
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                InstallerLog.Write("PowerShell 7 upgrade staging cleanup failed", e);
            }
            throw;
        }
    }

    internal static string? AppendPathEntry(string rawPath, string entry)
    {
        if (rawPath.Split(';').Any(part => SamePathEntry(part, entry)))
            return null;
        return string.IsNullOrEmpty(rawPath)
            ? entry
            : rawPath.TrimEnd(';') + ";" + entry;
    }

    internal static string? RemovePathEntry(string rawPath, string entry)
    {
        var parts = rawPath.Split(';');
        var retained = parts.Where(part => !SamePathEntry(part, entry)).ToArray();
        return retained.Length != parts.Length ? string.Join(';', retained) : null;
    }

    private static bool SamePathEntry(string part, string wanted) =>
        string.Equals(NormalizePathEntry(part), NormalizePathEntry(wanted),
            StringComparison.OrdinalIgnoreCase);

    private static string NormalizePathEntry(string entry) =>
        entry.Trim().Trim('"').Trim().TrimEnd('\\');

    internal static bool ShouldRemoveTalvoraPowerShell(
        string markerVersion, string? installedFileVersion) =>
        !string.IsNullOrWhiteSpace(markerVersion) &&
        installedFileVersion is not null &&
        installedFileVersion.StartsWith(markerVersion + ".", StringComparison.Ordinal);

    internal static string? FindTalvoraPowerShellToRemove(
        string programFilesRoot, out bool pathEntryAdded)
    {
        pathEntryAdded = false;
        var folder = Path.Combine(programFilesRoot, "PowerShell", "7");
        var marker = Path.Combine(folder, "talvora-installed.json");
        if (!File.Exists(marker))
            return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(marker));
            var version = document.RootElement.GetProperty("version").GetString() ?? "";
            var recordedPath = document.RootElement.GetProperty("pathEntryAdded").GetBoolean();
            var executable = Path.Combine(folder, "pwsh.exe");
            var installedVersion = File.Exists(executable)
                ? FileVersionInfo.GetVersionInfo(executable).FileVersion
                : null;
            if (!ShouldRemoveTalvoraPowerShell(version, installedVersion))
                return null;
            pathEntryAdded = recordedPath;
            return folder;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            InstallerLog.Write("PowerShell 7 installation marker could not be verified", error);
            return null;
        }
    }

    private static string? ReadMarkerVersion(string folder)
    {
        try
        {
            var marker = Path.Combine(folder, "talvora-installed.json");
            if (!File.Exists(marker))
                return null;
            using var document = JsonDocument.Parse(File.ReadAllText(marker));
            return document.RootElement.GetProperty("version").GetString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            InstallerLog.Write("PowerShell 7 upgrade marker could not be verified", error);
            return null;
        }
    }

    internal static (string Folder, bool PathEntryAdded)? FindTalvoraPowerShellToUpgrade(
        string programFilesRoot, string pinVersion)
    {
        var folder = FindTalvoraPowerShellToRemove(programFilesRoot, out var pathEntryAdded);
        if (folder is null ||
            !Version.TryParse(ReadMarkerVersion(folder), out var installed) ||
            !Version.TryParse(pinVersion, out var pinned) ||
            installed >= pinned)
            return null;

        return (folder, pathEntryAdded);
    }

    internal static PowerShellUpgrade SwapPowerShellUpgrade(
        string folder, string staging, Action<string, string> moveDirectory,
        Action<string> scheduleDirectoryDeletionOnReboot)
    {
        var old = folder + ".talvora-old-" + Guid.NewGuid().ToString("N");
        try
        {
            moveDirectory(folder, old);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            InstallerLog.Write("PowerShell 7 upgrade kept the existing folder", error);
            return PowerShellUpgrade.Kept;
        }

        try
        {
            moveDirectory(staging, folder);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            InstallerLog.Write("PowerShell 7 upgrade could not move the staged folder", error);
            try
            {
                moveDirectory(old, folder);
            }
            catch (Exception restoreError) when (restoreError is not OperationCanceledException)
            {
                InstallerLog.Write("PowerShell 7 upgrade could not restore the original folder", restoreError);
            }
            return PowerShellUpgrade.Kept;
        }

        DeleteOrScheduleOnReboot(old, scheduleDirectoryDeletionOnReboot);
        return PowerShellUpgrade.Upgraded;
    }

    internal static bool DeleteOrScheduleOnReboot(
        string folder, Action<string> scheduleDirectoryDeletionOnReboot)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            InstallerLog.Write("PowerShell 7 directory cleanup deferred until reboot", error);
            scheduleDirectoryDeletionOnReboot(folder);
            return false;
        }
    }

    internal static PowerShellRemoval RemoveTalvoraPowerShell(
        string folder, bool pathEntryAdded, Action<string> removePathEntry,
        Action<string> scheduleDirectoryDeletionOnReboot)
    {
        if (pathEntryAdded)
        {
            try
            {
                removePathEntry(folder);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                InstallerLog.Write("PowerShell 7 uninstall kept the folder: PATH entry not removed", error);
                return PowerShellRemoval.Kept;
            }
        }

        var renamed = folder + ".talvora-removed-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.Move(folder, renamed);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            InstallerLog.Write("PowerShell 7 uninstall deferred until reboot", error);
            scheduleDirectoryDeletionOnReboot(folder);
            return PowerShellRemoval.ScheduledForReboot;
        }

        var removed = DeleteOrScheduleOnReboot(renamed, scheduleDirectoryDeletionOnReboot);
        try
        {
            var parent = Directory.GetParent(folder);
            if (parent is not null && !parent.EnumerateFileSystemInfos().Any())
                parent.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            InstallerLog.Write("PowerShell 7 parent folder cleanup failed", e);
        }
        return removed ? PowerShellRemoval.Removed : PowerShellRemoval.ScheduledForReboot;
    }

    private static InvalidOperationException PowerShellZipError(
        string reason, Exception? inner = null) =>
        new($"PowerShell 7 kurulamadı: {reason}. PowerShell 7'yi {InstallHelp} adresindeki adımlarla kurup Talvora kurulumunu yeniden başlat.", inner);

    private static void DeletePowerShellPackage(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            InstallerLog.Write("PowerShell 7 temporary ZIP cleanup failed", error);
        }
    }
}
