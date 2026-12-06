using System.Net.Http.Headers;
using System.Reflection;

namespace Talvora.Shared;

public static class TalvoraHttp
{
    private static readonly ProductInfoHeaderValue UserAgent = new("Talvora", Version());

    private static string Version()
    {
        var version = typeof(TalvoraHttp).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0.0";
        return version.Split('+')[0];
    }

    public static HttpClient CreateClient(
        bool ignoreTlsErrors = false,
        bool allowAutoRedirect = true,
        TimeSpan? timeout = null)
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
            client.DefaultRequestHeaders.UserAgent.Add(UserAgent);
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
