using Talvora.Tray;

internal static partial class Program
{
    private static void AssertD160GiteaRepairNeedsThreePolls()
    {
        var state = new ManagedMcpRecoveryState("gitea");
        if (state.UnhealthyPolls != 0)
            throw new InvalidOperationException("D160: the initial unhealthy poll count must be zero.");
        if (state.ConfirmUnhealthy() || state.UnhealthyPolls != 1)
            throw new InvalidOperationException("D160: the first unhealthy poll must not trigger a repair.");
        if (state.ConfirmUnhealthy() || state.UnhealthyPolls != 2)
            throw new InvalidOperationException("D160: the second unhealthy poll must not trigger a repair.");
        if (!state.ConfirmUnhealthy() || state.UnhealthyPolls != 3)
            throw new InvalidOperationException("D160: the third unhealthy poll must confirm a repair.");
        if (!state.ConfirmUnhealthy())
            throw new InvalidOperationException("D160: the fourth unhealthy poll must remain confirmed.");

        state.ResetHealthy();
        if (state.UnhealthyPolls != 0 || state.ConfirmUnhealthy())
            throw new InvalidOperationException("D160: a healthy poll must reset confirmation.");

        state.ResetForManualAction();
        if (state.UnhealthyPolls != 0 || state.ConfirmUnhealthy())
            throw new InvalidOperationException("D160: manual action must reset confirmation.");

        Console.WriteLine("D160_GITEA_REPAIR_NEEDS_THREE_POLLS_GREEN");
    }
}
