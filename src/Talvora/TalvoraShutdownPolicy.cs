using System.Collections.Frozen;

namespace Talvora;

internal static class TalvoraShutdownPolicy
{
    internal static readonly TimeSpan HostShutdownTimeout = TimeSpan.FromSeconds(3);
    internal static readonly FrozenSet<string> InterruptibleWaitTools = new[]
    {
        "talvora_tail_text",
        "talvora_watch_wait",
        "talvora_dev_server_wait",
        "talvora_wait_tcp"
    }.ToFrozenSet(StringComparer.Ordinal);

    internal const string StoppingMessage = "Talvora hizmeti yeniden başlatılıyor; bekleme yarıda kesildi. Birkaç saniye sonra aynı çağrıyı yineleyin.";

    internal static ToolCancellation CreateToolCancellation(
        string? toolName, CancellationToken request, CancellationToken stopping)
    {
        if (toolName is not null && InterruptibleWaitTools.Contains(toolName))
        {
            return new ToolCancellation(CancellationTokenSource.CreateLinkedTokenSource(request, stopping), default);
        }

        var source = new CancellationTokenSource();
        var registration = request.Register(() =>
        {
            if (!stopping.IsCancellationRequested)
            {
                source.Cancel();
            }
        });
        return new ToolCancellation(source, registration);
    }

    internal sealed class ToolCancellation(
        CancellationTokenSource source, CancellationTokenRegistration registration) : IDisposable
    {
        private int _disposed;

        internal CancellationToken Token => source.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            registration.Dispose();
            source.Dispose();
        }
    }
}
