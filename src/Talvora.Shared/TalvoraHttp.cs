using System.Net.Http.Headers;
using System.Reflection;

namespace Talvora.Shared;

public static class TalvoraHttp
{
    private static readonly ProductInfoHeaderValue UserAgent = new("Talvora", Version());

    public static string ChromeUserAgent(int major) =>
        FormattableString.Invariant($"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{major}.0.0.0 Safari/537.36");

    private static string Version()
    {
        var version = typeof(TalvoraHttp).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0.0";
        return version.Split('+')[0];
    }

    public static HttpClient CreateClient(
        bool ignoreTlsErrors = false,
        bool allowAutoRedirect = true,
        TimeSpan? timeout = null,
        string? userAgent = null)
    {
        HttpClientHandler? handler = null;
        HttpClient? client = null;

        try
        {
            handler = new HttpClientHandler
            {
                AllowAutoRedirect = allowAutoRedirect,
            };

            if (ignoreTlsErrors)
            {
                handler.ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            }

            client = new HttpClient(handler, disposeHandler: true);
            handler = null; // Ownership transferred to HttpClient.
            if (userAgent is null)
                client.DefaultRequestHeaders.UserAgent.Add(UserAgent);
            else
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
            client.Timeout = timeout ?? Timeout.InfiniteTimeSpan;
            return client;
        }
        catch
        {
            client?.Dispose();
            handler?.Dispose();
            throw;
        }
    }
}
