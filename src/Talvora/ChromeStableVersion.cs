using System.Globalization;
using System.Text.Json;
using Talvora.Shared;

namespace Talvora;

internal static class ChromeStableVersion
{
    internal const int FallbackMajor = 160;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Task> Refreshes = [with(StringComparer.OrdinalIgnoreCase)];
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Talvora", "Http");

    internal static int CurrentMajor() => CurrentMajor(Folder, FetchAsync, TimeProvider.System);

    internal static int CurrentMajor(string folder, Func<CancellationToken, Task<string?>> fetch, TimeProvider timeProvider)
    {
        lock (Gate)
        {
            var cache = ReadCache(folder);
            if ((cache is null || timeProvider.GetUtcNow() - cache.Value.CheckedAtUtc > TimeSpan.FromHours(24)) &&
                !Refreshes.ContainsKey(folder))
            {
                Refreshes[folder] = Task.Run(async () =>
                {
                    try
                    {
                        await RefreshAsync(folder, fetch, timeProvider);
                    }
                    finally
                    {
                        lock (Gate)
                        {
                            Refreshes.Remove(folder);
                        }
                    }
                });
            }
            return cache?.Major ?? FallbackMajor;
        }
    }

    internal static Task RefreshCompletion(string folder)
    {
        lock (Gate)
        {
            return Refreshes.GetValueOrDefault(folder) ?? Task.CompletedTask;
        }
    }

    private static (int Major, DateTimeOffset CheckedAtUtc)? ReadCache(string folder)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "chrome-stable.json")));
            var json = document.RootElement;
            var major = json.GetProperty("major").GetInt32();
            if (!TryMajor(json.GetProperty("version").GetString(), out var versionMajor) || major != versionMajor)
                throw new InvalidDataException("Invalid Chrome stable cache version.");
            return (major, json.GetProperty("checkedAtUtc").GetDateTimeOffset());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            FileLog.Write(Path.Combine(folder, "chrome-stable.log"), "Chrome stable cache read failed.", ex);
            return null;
        }
    }

    private static bool TryMajor(string? version, out int major) =>
        int.TryParse(version?.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out major) && major >= 100;

    private static async Task RefreshAsync(string folder, Func<CancellationToken, Task<string?>> fetch, TimeProvider timeProvider)
    {
        string? stage = null;
        try
        {
            var version = await fetch(CancellationToken.None);
            if (!TryMajor(version, out var major))
                throw new InvalidDataException("Invalid Chrome stable version.");

            Directory.CreateDirectory(folder);
            stage = Path.Combine(folder, $".chrome-stable-{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(stage, JsonSerializer.Serialize(new
            {
                major,
                version,
                checkedAtUtc = timeProvider.GetUtcNow(),
            }));
            File.Move(stage, Path.Combine(folder, "chrome-stable.json"), overwrite: true);
            stage = null;
        }
        catch (Exception ex)
        {
            FileLog.Write(Path.Combine(folder, "chrome-stable.log"), "Chrome stable version refresh failed.", ex);
        }
        finally
        {
            if (stage is not null)
            {
                try
                {
                    File.Delete(stage);
                }
                catch (Exception ex)
                {
                    FileLog.Write(Path.Combine(folder, "chrome-stable.log"), "Chrome stable temporary file cleanup failed.", ex);
                }
            }
        }
    }

    private static async Task<string?> FetchAsync(CancellationToken cancellationToken)
    {
        using var client = TalvoraHttp.CreateClient(timeout: TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync(
            "https://versionhistory.googleapis.com/v1/chrome/platforms/win64/channels/stable/versions?pageSize=1",
            cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.GetProperty("versions")[0].GetProperty("version").GetString();
    }
}
