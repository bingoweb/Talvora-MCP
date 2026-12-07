using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Talvora;
using Talvora.Shared;

internal static partial class Program
{
    private static async Task AssertD145HttpReasonsAsync()
    {
        var observed = new ConcurrentQueue<DesktopProgressMessage>();
        await using var notifier = CreateNotifier(observed);
        var args = new Dictionary<string, JsonElement>
        {
            ["url"] = JsonSerializer.SerializeToElement("https://upload.wikimedia.org/a.jpg"),
        };
        const string retry = "Ajan biraz bekleyip yeniden deneyebilir.";
        const string failedTitle = "İndirilemedi · upload.wikimedia.org";
        (Exception Error, WorklogOutcome Expected)[] cases =
        [
            (new HttpRequestException("x", null, HttpStatusCode.Forbidden),
                new(WorklogFailureKind.Other, "Sunucu erişime izin vermedi (403).", null)),
            (new HttpRequestException("x", null, HttpStatusCode.Unauthorized),
                new(WorklogFailureKind.Other, "Sunucu erişime izin vermedi (401).", null)),
            (new HttpRequestException("x", null, HttpStatusCode.NotFound),
                new(WorklogFailureKind.Other, "Sunucuda bu adres bulunamadı (404).", null)),
            (new HttpRequestException("x", null, HttpStatusCode.Gone),
                new(WorklogFailureKind.Other, "Sunucuda bu adres bulunamadı (410).", null)),
            (new HttpRequestException("x", null, HttpStatusCode.TooManyRequests),
                new(WorklogFailureKind.Other, "Sunucu çok sık istek geldiğini bildirdi (429).", retry)),
            (new HttpRequestException("x", null, HttpStatusCode.ServiceUnavailable),
                new(WorklogFailureKind.Other, "Sunucu şu an yanıt veremiyor (503).", retry)),
            (new HttpRequestException("x", null, HttpStatusCode.RequestTimeout),
                new(WorklogFailureKind.Other, "Sunucu şu an yanıt veremiyor (408).", retry)),
            (new HttpRequestException("x", null, HttpStatusCode.BadGateway),
                new(WorklogFailureKind.Other, "Sunucu şu an yanıt veremiyor (502).", retry)),
            (new HttpRequestException("x", null, HttpStatusCode.GatewayTimeout),
                new(WorklogFailureKind.Other, "Sunucu şu an yanıt veremiyor (504).", retry)),
            (new HttpRequestException("x", null, HttpStatusCode.InternalServerError),
                new(WorklogFailureKind.Other, "Sunucu bir hata bildirdi (500).", null)),
            (new HttpRequestException("x", null, HttpStatusCode.BadRequest),
                new(WorklogFailureKind.Other, "Sunucu isteği kabul etmedi (400).", null)),
            (new HttpRequestException(HttpRequestError.NameResolutionError, "x"),
                new(WorklogFailureKind.Other, "Sunucunun adresi bulunamadı.", null)),
            (new HttpRequestException(HttpRequestError.SecureConnectionError, "x"),
                new(WorklogFailureKind.Other, "Sunucuyla güvenli bağlantı kurulamadı.", null)),
            (new HttpRequestException(HttpRequestError.ConnectionError, "x"),
                new(WorklogFailureKind.Other, "Sunucuya bağlanılamadı.", null)),
            (new HttpRequestException(HttpRequestError.ResponseEnded, "x"),
                new(WorklogFailureKind.Other, "Sunucuyla bağlantı yarıda kesildi.", null)),
            (new HttpIOException(HttpRequestError.ResponseEnded, "x"),
                new(WorklogFailureKind.Other, "Sunucuyla bağlantı yarıda kesildi.", null)),
            (new TaskCanceledException("x"),
                new(WorklogFailureKind.Timeout, "İşlem zaman sınırını aştı ve tamamlanmış sayılmıyor.", null)),
        ];

        async Task<DesktopProgressMessage[]> WaitFramesAsync(WorklogStepState state)
        {
            var start = Stopwatch.GetTimestamp();
            DesktopProgressMessage[] frames;
            do
            {
                frames = [.. observed.Where(message => message.WorklogFrame?.Current.State == state)];
                if (frames.Length > 0)
                    break;
                await Task.Delay(20);
            }
            while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(4));
            if (frames.Length == 0)
                throw new InvalidOperationException($"D145 did not publish a {state} worklog frame.");
            return frames;
        }

        foreach (var test in cases)
        {
            observed.Clear();
            try
            {
                _ = await notifier.RunToolCallAsync<CallToolResult>("talvora_http_download", args,
                    _ => throw test.Error, CancellationToken.None);
            }
            catch (HttpRequestException) when (test.Error is HttpRequestException) { }
            catch (HttpIOException) when (test.Error is HttpIOException) { }
            catch (TaskCanceledException) when (test.Error is TaskCanceledException) { }

            var frames = await WaitFramesAsync(WorklogStepState.Failed);
            if (!frames.All(f => f.WorklogFrame!.Current.Outcome == test.Expected &&
                f.WorklogFrame.Current.Title == failedTitle))
                throw new InvalidOperationException(
                    $"D145 expected {test.Expected} / {failedTitle}; actual: " +
                    string.Join(", ", frames.Select(f => $"{f.WorklogFrame!.Current.Outcome} / {f.WorklogFrame.Current.Title}")));
        }

        observed.Clear();
        _ = await notifier.RunToolCallAsync<CallToolResult>("talvora_http_download", args,
            _ => ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "ok" }] }),
            CancellationToken.None);
        var succeeded = await WaitFramesAsync(WorklogStepState.Succeeded);
        if (!succeeded.All(f => f.WorklogFrame!.Current.Title == "İndirildi · upload.wikimedia.org"))
            throw new InvalidOperationException("D145 successful download must show its download title.");

        observed.Clear();
        try
        {
            _ = await notifier.RunToolCallAsync<CallToolResult>("talvora_git_run", null,
                _ => throw new HttpRequestException("x", null, HttpStatusCode.Forbidden),
                CancellationToken.None);
        }
        catch (HttpRequestException) { }
        var gitFailed = await WaitFramesAsync(WorklogStepState.Failed);
        if (!gitFailed.All(f => f.WorklogFrame!.Current.Outcome ==
            new WorklogOutcome(WorklogFailureKind.Other, "Sunucu erişime izin vermedi (403).", null)))
            throw new InvalidOperationException("D145 HTTP status reason must also be used for git_run.");

        Console.WriteLine("D145_HTTP_REASONS_GREEN");
    }
}
