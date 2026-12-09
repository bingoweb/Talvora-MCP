using Talvora;
using Talvora.Tools;
using Talvora.SourceEditing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

if (SemanticWorkerHost.IsWorkerCommand(
        args))
{
    var responsePath =
        SemanticWorkerHost.GetResponsePath(
            args);
    await SemanticWorkerHost.RunAsync(
        Console.OpenStandardInput(),
        responsePath,
        CancellationToken.None);
    return;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Host.UseWindowsService(options => options.ServiceName = "Talvora");
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TalvoraShutdownPolicy.HostShutdownTimeout);
builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1]";
builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(7676));
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<TalvoraDesktopProgressNotifier>();
builder.Services.AddSingleton<TalvoraLineTrafficMeter>();
builder.Services.AddSingleton<ToolCallTrace>(_ => new ToolCallTrace());
builder.Services.AddSingleton<Context7Ledger>(_ => new Context7Ledger());
builder.Services.AddHostedService<TalvoraSystemStorageMaintenanceService>();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "Talvora",
            Version = TalvoraRuntimeMetadata.InformationalVersion,
        };
        options.ServerInstructions =
            SourceEditRoutingContract.ServerInstructions + " " +
            RemotionTools.ServerInstructions + " " +
            McpToolMetadataWirePolicy.PurposeInstructions + " " +
            "When a Talvora tool call fails, its result ends with 'How to call <tool>' and example arguments; correct the next call exactly as shown.";
    })
    .WithHttpTransport(options =>
    {
        options.SessionMode =
            HttpServerSessionMode.Stateless;
        options.ConfigureSessionOptions = (
            httpContext,
            mcpServerOptions,
            cancellationToken) =>
        {
            McpToolSurfaceWirePolicy.Apply(
                mcpServerOptions,
                httpContext.Request.Path.Value);
            return Task.CompletedTask;
        };
    })
    .WithRequestFilters(filters =>
    {
        filters.AddCallToolFilter(next => async (
            request,
            cancellationToken) =>
        {
            var startedAtUtc = DateTimeOffset.UtcNow;
            var elapsed = Stopwatch.StartNew();
            var headers = request.Services?.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()
                ?.HttpContext?.Request.Headers;
            var clientName = TalvoraLineTrafficMeter.ResolveCallerName(
                headers?["X-Talvora-Client"].ToString(),
                request.Server.ClientInfo?.Name,
                headers?.UserAgent.ToString());
            CallToolResult? completed = null;
            try
            {
                if (ToolArgumentValidator.TryCreateError(request) is { } invalidArguments)
                {
                    completed = ToolFailureGuidance.Apply(request.Params?.Name, invalidArguments);
                    return completed;
                }

                var notifier =
                    request.Services?.GetService<TalvoraDesktopProgressNotifier>();
                var surfacePath = request.Services?.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()
                    ?.HttpContext?.Request.Path.Value;
                Func<CancellationToken, ValueTask<CallToolResult>> operation =
                    token => next(request, token);
                if (notifier is not null)
                {
                    var inner = operation;
                    operation = token => notifier.RunToolCallAsync(
                        request.Params.Name,
                        request.Params.Arguments,
                        inner,
                        token,
                        surfacePath,
                        clientName);
                }

                CallToolResult result;
                var ok = false;
                var stoppingAnswer = false;
                var stopping = request.Services?.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
                using var toolCancellation = TalvoraShutdownPolicy.CreateToolCancellation(request.Params?.Name, cancellationToken, stopping);
                try
                {
                    result = await operation(toolCancellation.Token);
                    ok = result.IsError != true;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && stopping.IsCancellationRequested)
                {
                    result = new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = TalvoraShutdownPolicy.StoppingMessage }] };
                    stoppingAnswer = true;
                }
                catch (Exception exception) when (
                    exception is not ModelContextProtocol.McpProtocolException &&
                    (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
                {
                    // H3: the SDK would answer with only "An error occurred invoking '<tool>'."; the model needs the reason.
                    result = ToolFailureGuidance.FromException(request.Params?.Name, exception);
                }
                finally
                {
                    // SN1: every finished call lights its real line in the Control Center, failed ones included.
                    request.Services?.GetService<TalvoraLineTrafficMeter>()?.Record(surfacePath, clientName, ok);
                }

                completed = stoppingAnswer ? result : ToolFailureGuidance.Apply(
                    request.Params?.Name, ToolResultTextPolicy.Apply(result, request.Params?.Name));
                return completed;
            }
            finally
            {
                try
                {
                    request.Services?.GetService<ToolCallTrace>()?.Record(
                        startedAtUtc, clientName, request.Params?.Name ?? string.Empty,
                        request.Params?.Arguments, elapsed.ElapsedMilliseconds, completed);
                }
                catch (Exception)
                {
                    // No trace failure can affect a tool response.
                }
            }
        });

        filters.AddListToolsFilter(next => async (
            request,
            cancellationToken) =>
        {
            var result =
                await next(
                    request,
                    cancellationToken);
            McpToolMetadataWirePolicy.Apply(
                result,
                Talvora.Shared.TalvoraMcpToolSurfacePolicy.ResolvePath(
                    request.Services?.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()
                        ?.HttpContext?.Request.Path.Value));
            return result;
        });
    })
    .WithToolsFromAssembly();

var app = builder.Build();
_ = app.Services.GetRequiredService<ToolCallTrace>();
_ = app.Services.GetRequiredService<Context7Ledger>();
app.UseLoopbackOriginGuard();
ClaudeBackgroundJobTools.DesktopNotifier =
    app.Services.GetRequiredService<TalvoraDesktopProgressNotifier>();
CodexBackgroundJobTools.DesktopNotifier =
    app.Services.GetRequiredService<TalvoraDesktopProgressNotifier>();
RemotionTools.DesktopNotifier =
    app.Services.GetRequiredService<TalvoraDesktopProgressNotifier>();
var isWindowsService =
    OperatingSystem.IsWindows() &&
    WindowsServiceHelpers.IsWindowsService();

if (isWindowsService)
{
    // The installer ends the old notifier. Only the newly started service can
    // confirm the original deploy step, using the persisted session identifiers.
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await app.Services.GetRequiredService<TalvoraDesktopProgressNotifier>()
                    .ReplayPendingDeploymentAsync(WorklogFollower.PendingDeployPath,
                        TalvoraRuntimeMetadata.Load().SourceCommit);
            }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex, "Pending deploy worklog could not be replayed at startup.");
            }
        });
    });
}

if (isWindowsService)
{
    try
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Talvora");
        if (Directory.Exists(root))
        {
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var unsafeRights = FileSystemRights.WriteData |
                FileSystemRights.AppendData |
                FileSystemRights.WriteExtendedAttributes |
                FileSystemRights.WriteAttributes;
            var allowsWrite = new DirectoryInfo(root).GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true,
                    targetType: typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                    rule.IdentityReference.Equals(users) &&
                    (rule.FileSystemRights & unsafeRights) != 0);
            if (allowsWrite)
            {
                app.Logger.LogWarning(
                    "Talvora klasör izinleri güncel değil. Kurulumu yeniden çalıştırın.");
            }
        }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
        System.Security.SecurityException)
    {
        app.Logger.LogWarning(ex, "Talvora ProgramData ACL inspection could not complete.");
    }
}

try
{
    await SourceEditRuntime.Engine.RecoverAllPendingAsync(CancellationToken.None);
    foreach (var quarantine in SourceEditRuntime.Engine.LastRecoveryQuarantines)
    {
        app.Logger.LogError(
            "Source Edit journal quarantined. TransactionId={TransactionId} WorkspaceRoot={WorkspaceRoot} JournalPath={JournalPath} Reason={Reason}",
            quarantine.TransactionId ?? "unknown",
            quarantine.WorkspaceRoot ?? "unknown",
            quarantine.JournalPath,
            quarantine.Message);
    }
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Source Edit recovery encountered unresolved state during startup. Source mutations in affected workspaces will remain blocked until recovery can prove a safe state.");
}

try
{
    await AgentJobRegistry.Shared.RecoverAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Agent job recovery could not complete at startup.");
}

if (isWindowsService &&
    app.Services.GetService<IHostLifetime>() is WindowsServiceLifetime serviceLifetime)
{
    serviceLifetime.CanStop = true;
    serviceLifetime.CanPauseAndContinue = false;
    serviceLifetime.CanShutdown = true;
}

app.MapGet("/healthz", () =>
{
    var runtime = TalvoraRuntimeMetadata.Load();
    return Results.Json(new
    {
        product = "Talvora",
        version = TalvoraRuntimeMetadata.InformationalVersion,
        sourceCommit = runtime.SourceCommit,
        installedAtUtc = runtime.InstalledAtUtc,
        mcp = "/mcp",
        mcpDev = "/mcp/dev",
        mcpAdmin = "/mcp/admin",
        processId = Environment.ProcessId,
        user = Environment.UserName,
        sid = TalvoraRuntimeIdentity.Sid,
        isWindowsService,
    });
});

app.MapGet("/healthz/traffic", (long? after, TalvoraLineTrafficMeter meter) =>
    Results.Json(meter.Snapshot(Math.Max(0, after ?? 0)), TalvoraLineTrafficMeter.JsonOptions));

EmbeddedMcpIntegrationHealth.Map(app);
app.MapMcp("/mcp");
app.MapMcp("/mcp/dev");
app.MapMcp("/mcp/admin");
try
{
    app.Run();
}
catch (OperationCanceledException)
    when (isWindowsService)
{
    // Windows service shutdown may cancel the host stop token while SCM is
    // waiting for a clean STOPPED transition. Treat that cancellation as the
    // expected service-stop path instead of crashing the process.
}
