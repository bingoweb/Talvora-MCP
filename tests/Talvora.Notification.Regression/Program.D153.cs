using Talvora;

internal static partial class Program
{
    private static Task AssertD153ShutdownPolicyAsync()
    {
        string[] expected =
        [
            "talvora_tail_text",
            "talvora_watch_wait",
            "talvora_dev_server_wait",
            "talvora_wait_tcp"
        ];
        if (!TalvoraShutdownPolicy.InterruptibleWaitTools.SetEquals(expected) ||
            TalvoraShutdownPolicy.InterruptibleWaitTools.Contains("TALVORA_TAIL_TEXT"))
        {
            throw new InvalidOperationException("D153: interruptible wait tool set must contain exactly the four ordinal names.");
        }

        foreach (var name in expected)
        {
            using var request = new CancellationTokenSource();
            using var stopping = new CancellationTokenSource();
            using var tool = TalvoraShutdownPolicy.CreateToolCancellation(name, request.Token, stopping.Token);
            stopping.Cancel();
            if (!tool.Token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"D153: wait tool {name} must cancel on service stop.");
            }
        }

        using (var request = new CancellationTokenSource())
        using (var stopping = new CancellationTokenSource())
        using (var tool = TalvoraShutdownPolicy.CreateToolCancellation("talvora_run_process", request.Token, stopping.Token))
        {
            stopping.Cancel();
            request.Cancel();
            if (tool.Token.IsCancellationRequested)
            {
                throw new InvalidOperationException("D153: a request abort after stop must not kill a running process.");
            }
            tool.Dispose();
            tool.Dispose();
        }

        using (var request = new CancellationTokenSource())
        using (var stopping = new CancellationTokenSource())
        using (var tool = TalvoraShutdownPolicy.CreateToolCancellation("talvora_run_process", request.Token, stopping.Token))
        {
            request.Cancel();
            if (!tool.Token.IsCancellationRequested)
            {
                throw new InvalidOperationException("D153: a request abort before stop must still cancel a running process.");
            }
        }

        var total = TalvoraShutdownPolicy.HostShutdownTimeout +
            TalvoraDesktopProgressNotifier.ShutdownDrainTimeout +
            TalvoraDesktopProgressNotifier.ForcedShutdownTimeout;
        if (TalvoraShutdownPolicy.HostShutdownTimeout != TimeSpan.FromSeconds(3) ||
            TalvoraDesktopProgressNotifier.ShutdownDrainTimeout != TimeSpan.FromSeconds(1) ||
            TalvoraDesktopProgressNotifier.ForcedShutdownTimeout != TimeSpan.FromMilliseconds(500) ||
            total >= TimeSpan.FromSeconds(5))
        {
            throw new InvalidOperationException($"D153: service shutdown budget must be below five seconds; actual {total}.");
        }

        Console.WriteLine("D153_SHUTDOWN_POLICY_GREEN");
        return Task.CompletedTask;
    }
}
