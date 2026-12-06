using System.Globalization;
using System.Windows.Forms;

namespace Talvora.Tray;

internal static class ReleaseCheckText
{
    internal const string ReadyText =
        "Tepsi menüsünden ya da Kontrol Merkezi'nden tek tıkla kurabilirsin; geçiş sırasında Talvora birkaç saniye yanıt vermez.";

    internal static string Line(ReleaseCheckResult? result, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (result is null) return "Güncelleme henüz denetlenmedi";
        var checkedAt = TimeZoneInfo.ConvertTime(result.CheckedAtUtc, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone);
        var time = checkedAt.ToString(checkedAt.Date == today.Date ? "HH:mm:ss" : "d MMMM HH:mm:ss",
            CultureInfo.GetCultureInfo("tr-TR"));
        return result.Kind switch
        {
            ReleaseCheckKind.UpToDate => $"Güncel · en yeni sürüm {result.LatestVersion} · son denetim {time}",
            ReleaseCheckKind.NewerAvailable => $"Yeni sürüm hazır: {result.LatestVersion} · tepsi menüsünden ya da Ayarlar › Hakkında'dan kurabilirsin · son denetim {time}",
            ReleaseCheckKind.Development => $"Geliştirme sürümü · yayımlanan en yeni sürüm {result.LatestVersion} · son denetim {time}",
            ReleaseCheckKind.Failed => $"Denetlenemedi: {result.FailureReason} · son deneme {time}",
            _ => throw new ArgumentOutOfRangeException(nameof(result)),
        };
    }

    internal static (string Title, string Text, ToolTipIcon Icon) Notification(ReleaseCheckResult result) =>
        result.Kind switch
        {
            ReleaseCheckKind.UpToDate => ("Talvora güncel", $"En yeni sürüm {result.LatestVersion} kurulu.", ToolTipIcon.Info),
            ReleaseCheckKind.NewerAvailable => ($"Talvora {result.LatestVersion} hazır", ReadyText, ToolTipIcon.Info),
            ReleaseCheckKind.Development => ("Geliştirme sürümü", $"Yayımlanan en yeni sürüm {result.LatestVersion}. Geliştirme sürümüne güncelleme önerilmez.", ToolTipIcon.Info),
            ReleaseCheckKind.Failed => ("Güncelleme denetlenemedi", $"{result.FailureReason}. Biraz sonra yeniden dene.", ToolTipIcon.Warning),
            _ => throw new ArgumentOutOfRangeException(nameof(result)),
        };
}
