using System.Globalization;
using System.Reflection;

namespace Talvora.Shared;

public sealed record BuildIdentity(string InformationalVersion, string? BaseRelease, int CommitsSinceRelease, DateTimeOffset? SourceDateUtc)
{
    public static BuildIdentity From(Assembly assembly)
    {
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        string? Read(string key) => metadata.FirstOrDefault(item => item.Key == key)?.Value;
        var count = int.TryParse(Read("TalvoraCommitsSinceRelease"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedCount)
            ? parsedCount : 0;
        DateTimeOffset? date = DateTimeOffset.TryParseExact(Read("TalvoraSourceDateUtc"), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate)
            ? parsedDate : null;
        return new BuildIdentity(version, Read("TalvoraBaseRelease"), count, date);
    }

    public bool IsDevelopment => InformationalVersion.StartsWith("0.0.0.0-dev", StringComparison.Ordinal);

    public string ShortCommit
    {
        get
        {
            var separator = InformationalVersion.IndexOf('+');
            return separator >= 0 && InformationalVersion.Length - separator - 1 >= 7
                ? InformationalVersion.Substring(separator + 1, 7) : "—";
        }
    }

    public string DisplayText(DateTimeOffset now)
    {
        if (!IsDevelopment)
        {
            var separator = InformationalVersion.IndexOf('+');
            var version = separator >= 0 ? InformationalVersion[..separator] : InformationalVersion;
            return string.IsNullOrEmpty(version) ? "Bilinmiyor" : version;
        }

        var head = string.IsNullOrEmpty(BaseRelease) ? "geliştirme sürümü"
            : CommitsSinceRelease == 0 ? BaseRelease : $"{BaseRelease} + {CommitsSinceRelease} değişiklik";
        List<string> parts = [head];
        var commit = ShortCommit;
        if (commit != "—")
            parts.Add(commit);
        if (SourceDateUtc is { } sourceDateUtc)
        {
            var localDate = sourceDateUtc.ToLocalTime();
            var format = localDate.Year == now.Year ? "d MMMM" : "d MMMM yyyy";
            parts.Add(localDate.ToString(format, CultureInfo.GetCultureInfo("tr-TR")));
        }
        return string.Join(" · ", parts);
    }
}
