using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Talvora.Shared;
using Talvora.Tray.ViewModels;

namespace Talvora.Tray;

internal sealed partial class TrayApplicationContext : ApplicationContext
{
    internal const string GiteaUrl = "http://127.0.0.1:3000/";

    private readonly ControlCenterApplication _controlCenterApplication;
    private readonly DesktopProgressNotificationPresenter _desktopProgressPresenter;
    private readonly DesktopProgressPipeListener _desktopProgressListener;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _updateMenuItem;
    private readonly ToolStripMenuItem _checkUpdatesMenuItem;

    private readonly ToolStripMenuItem _talvoraStatusItem;
    private readonly ToolStripMenuItem _reconnectItem;
    private readonly ToolStripMenuItem _refreshTalvoraItem;

    private readonly ToolStripMenuItem _giteaStatusItem;
    private readonly ToolStripMenuItem _openGiteaItem;
    private readonly ToolStripMenuItem _restartGiteaItem;
    private readonly ToolStripMenuItem _refreshGiteaItem;

    private readonly System.Windows.Forms.Timer _talvoraTimer;
    private readonly System.Windows.Forms.Timer _giteaTimer;
    private DateTimeOffset _giteaAdoptionNextAttemptUtc;
    private readonly System.Windows.Forms.Timer _genericMcpTimer;
    private readonly System.Windows.Forms.Timer _shutdownTimer;
    private readonly EventWaitHandle _shutdownEvent = new(
        initialState: false,
        EventResetMode.AutoReset,
        @"Global\Talvora.Tray.Shutdown");

    private readonly SemaphoreSlim _talvoraOperationGate = new(1, 1);
    private readonly SemaphoreSlim _giteaOperationGate = new(1, 1);
    private readonly SemaphoreSlim _genericMcpOperationGate = new(1, 1);

    private Icon? _statusIcon;
    private TrayIconAppearance _iconAppearance;
    private readonly System.Windows.Forms.Timer _iconAppearanceTimer;
    private bool _disposed;
    private readonly ManagedMcpRecoveryState _talvoraRecoveryState = new("talvora");
    private readonly ManagedMcpRecoveryState _giteaRecoveryState = new("gitea");
    private readonly Dictionary<string, ManagedMcpRecoveryState> _genericRecoveryStates =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Attempts, DateTimeOffset NextProbeUtc)> _genericUpstreamRetry =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ManagedMcpDashboardState> _genericDashboardStates =
        new(StringComparer.OrdinalIgnoreCase);
    private ManagedMcpRegistration? _talvoraRegistration;
    private ManagedMcpRegistration? _giteaRegistration;
    private IReadOnlyList<ManagedMcpRegistration> _genericRegistrations = [];

    private TalvoraStatus _talvoraStatus = new(
        TalvoraConnectionState.LocalOnly,
        "Talvora durumu kontrol ediliyor...",
        string.Empty);

    private GiteaStatus _giteaStatus = new(
        GiteaConnectionState.Restarting,
        "Gitea durumu kontrol ediliyor...",
        string.Empty);

    public TrayApplicationContext(ControlCenterApplication controlCenterApplication)
    {
        _controlCenterApplication = controlCenterApplication;
        SettingsPreferencesStore.Initialize(smokeMode: false);
        _desktopProgressPresenter =
            new DesktopProgressNotificationPresenter(
                _controlCenterApplication);
        _desktopProgressListener =
            new DesktopProgressPipeListener(
                Environment.ProcessId == 0
                    ? 0
                    : Process.GetCurrentProcess().SessionId,
                _desktopProgressPresenter.Publish);
        _desktopProgressListener.Start();

        _statusItem = new ToolStripMenuItem("Durum: " + BuildUi7StatusSentence())
        {
            Enabled = false,
        };

        var openControlCenterItem = new ToolStripMenuItem("Kontrol Merkezi'ni aç");
        openControlCenterItem.Click += (_, _) =>
            _controlCenterApplication.ShowControlCenter();

        _talvoraStatusItem = new ToolStripMenuItem(_talvoraStatus.Summary)
        {
            Enabled = false,
        };
        _reconnectItem = new ToolStripMenuItem("ChatGPT Business'a yeniden bağlan");
        _reconnectItem.Click += async (_, _) => await ReconnectTalvoraAsync();
        _refreshTalvoraItem = new ToolStripMenuItem("Durumu yenile");
        _refreshTalvoraItem.Click += async (_, _) =>
            await RefreshTalvoraStatusAsync(showNotification: true);

        var talvoraMenu = new ToolStripMenuItem("Talvora Çekirdeği");
        talvoraMenu.DropDownItems.Add(_talvoraStatusItem);
        talvoraMenu.DropDownItems.Add(new ToolStripSeparator());
        talvoraMenu.DropDownItems.Add(_reconnectItem);
        talvoraMenu.DropDownItems.Add(_refreshTalvoraItem);

        _giteaStatusItem = new ToolStripMenuItem(_giteaStatus.Summary)
        {
            Enabled = false,
        };
        _openGiteaItem = new ToolStripMenuItem("Gitea'yı aç");
        _openGiteaItem.Click += (_, _) => OpenGitea();
        _restartGiteaItem = new ToolStripMenuItem("Gitea'yı yeniden başlat");
        _restartGiteaItem.Click += async (_, _) => await RestartGiteaAsync();
        _refreshGiteaItem = new ToolStripMenuItem("Durumu yenile");
        _refreshGiteaItem.Click += async (_, _) =>
            await RefreshGiteaStatusAsync(showNotification: true);

        var giteaMenu = new ToolStripMenuItem("Gitea");
        giteaMenu.DropDownItems.Add(_giteaStatusItem);
        giteaMenu.DropDownItems.Add(new ToolStripSeparator());
        giteaMenu.DropDownItems.Add(_openGiteaItem);
        giteaMenu.DropDownItems.Add(_restartGiteaItem);
        giteaMenu.DropDownItems.Add(_refreshGiteaItem);

        var refreshItem = new ToolStripMenuItem("Yenile");
        refreshItem.Click += async (_, _) => await RefreshUi7Async();

        var exitItem = new ToolStripMenuItem("Çıkış");
        exitItem.Click += (_, _) => ExitTray();

        _menu = BuildUi7Menu(openControlCenterItem, _statusItem, refreshItem, exitItem);
        _updateMenuItem = new ToolStripMenuItem { Visible = false, Enabled = false };
        _updateMenuItem.Click += async (_, _) =>
        {
            if (ReleaseCheckService.Instance.Current is not { } release)
                return;
            var outcome = await ReleaseUpdateService.Instance.InstallAsync(release.Version, _lifetimeCts.Token);
            if (outcome is not null)
                ShowNotification(outcome, "", ToolTipIcon.Warning);
        };
        _menu.Items.Insert(1, _updateMenuItem);
        _checkUpdatesMenuItem = new ToolStripMenuItem("Güncellemeleri denetle");
        _checkUpdatesMenuItem.Click += async (_, _) =>
        {
            try
            {
                var result = await ReleaseCheckService.Instance.CheckNowAsync(_lifetimeCts.Token);
                var notice = ReleaseCheckText.Notification(result);
                ShowNotification(notice.Title, notice.Text, notice.Icon);
            }
            catch (OperationCanceledException)
            {
            }
        };
        _menu.Items.Insert(_menu.Items.IndexOf(refreshItem) + 1, _checkUpdatesMenuItem);

        _notifyIcon = new NotifyIcon
        {
            ContextMenuStrip = _menu,
            Text = BuildUi7Tooltip(BuildUi7StatusSentence()),
            Visible = true,
        };
        _notifyIcon.DoubleClick += (_, _) =>
            _controlCenterApplication.ShowControlCenter();
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                _controlCenterApplication.ShowControlCenter();
            }
        };

        UpdateAggregateTrayState();

        ReleaseCheckService.Instance.PropertyChanged += OnReleaseCheckChanged;
        ReleaseCheckService.Instance.ReleaseDiscovered += OnReleaseDiscovered;
        ReleaseUpdateService.Instance.PropertyChanged += OnReleaseUpdateChanged;
        RefreshReleaseUpdateMenu();
        RefreshCheckUpdatesMenu();
        if (ReleaseUpdateService.Instance.ReadStartupNotice(ReleaseCheckService.RunningVersion) is { } notice)
            ShowNotification(notice.Title, notice.Text, notice.Icon);

        // Redraw the tray mark when the taskbar theme, high contrast or the tray icon size changes.
        _iconAppearanceTimer = new System.Windows.Forms.Timer
        {
            Interval = 2_000,
            Enabled = true,
        };
        _iconAppearanceTimer.Tick += (_, _) =>
        {
            if (TrayIconAppearance.Current() != _iconAppearance)
            {
                UpdateAggregateTrayState();
            }
        };

        _talvoraTimer = new System.Windows.Forms.Timer
        {
            Interval = 5_000,
            Enabled = false,
        };
        _talvoraTimer.Tick += async (_, _) => await MaintainTalvoraConnectionAsync();

        _giteaTimer = new System.Windows.Forms.Timer
        {
            Interval = 10_000,
            Enabled = false,
        };
        _giteaTimer.Tick += async (_, _) =>
            await MaintainGiteaConnectionAsync();

        _genericMcpTimer = new System.Windows.Forms.Timer
        {
            Interval = 15_000,
            Enabled = false,
        };
        _genericMcpTimer.Tick += async (_, _) =>
            await MaintainGenericManagedMcpsAsync();

        InitializeStorageMaintenanceTimer();

        _shutdownTimer = new System.Windows.Forms.Timer
        {
            Interval = 250,
            Enabled = true,
        };
        _shutdownTimer.Tick += (_, _) =>
        {
            if (_shutdownEvent.WaitOne(0))
            {
                ExitTray();
            }
        };

        _ = InitializeManagedRegistryAndRecoveryAsync();

        TrayLog.Write("Single Talvora tray controller initialized.");
    }

    private async Task InitializeManagedRegistryAndRecoveryAsync()
    {
        try
        {
            if (ControlCenterAdminCredentialStore.DeleteLegacyIfPresent())
            {
                ControlCenterEventStore.Record(
                    ControlCenterEventSeverity.Info,
                    "setup",
                    "Yönetici anahtarı artık saklanmıyor; yalnızca kurulum sırasında kullanılıyor.",
                    string.Empty,
                    dedupKey: "setup:admin-credential-retired");
            }

            var registry = await ManagedMcpRegistryCoordinator.LoadOrRecoverAsync(
                _lifetimeCts.Token);

            registry = await ManagedMcpTunnelProvisioningService.EnsureMissingTunnelsAsync(
                registry,
                _lifetimeCts.Token);

            _talvoraRegistration = registry.Mcps.FirstOrDefault(entry =>
                string.Equals(entry.Id, "talvora", StringComparison.OrdinalIgnoreCase));
            _giteaRegistration = registry.Mcps.FirstOrDefault(entry =>
                string.Equals(entry.Id, "gitea", StringComparison.OrdinalIgnoreCase));
            _genericRegistrations = registry.Mcps
                .Where(entry =>
                    !string.Equals(entry.Id, "talvora", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(entry.Id, "gitea", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (var registration in _genericRegistrations)
            {
                if (!_genericRecoveryStates.ContainsKey(registration.Id))
                {
                    _genericRecoveryStates[registration.Id] =
                        new ManagedMcpRecoveryState(registration.Id);
                }
            }

            await EnsureOnDemandManagedMcpsStoppedAsync(
                registry,
                _lifetimeCts.Token);

            TrayLog.Write($"Managed MCP registry ready. Count={registry.Mcps.Count}");
            ControlCenterEventStore.Record(
                ControlCenterEventSeverity.Info,
                "system",
                "Kontrol Merkezi hazır",
                $"{registry.Mcps.Count} yönetilen hizmet kaydı yüklendi.",
                dedupKey: "system:control-center-startup");

            var setupState = ControlCenterSetupService.Evaluate(registry);
            if (!ShellWindow.HasSavedWindowPlacement ||
                !setupState.IsComplete)
            {
                _controlCenterApplication.ShowControlCenter();
                TrayLog.Write(
                    setupState.IsComplete
                        ? "Control Center opened for first-use dashboard."
                        : "Control Center opened for incomplete setup.");
            }

            // Startup recovery is deliberately ordered: Talvora provides the
            // LocalSystem broker used by Gitea lifecycle operations.
            await MaintainTalvoraConnectionAsync();
            await MaintainGiteaConnectionAsync();

            foreach (var registration in registry.Mcps.Where(entry =>
                         entry.AutoStart &&
                         !string.Equals(entry.Id, "talvora", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(entry.Id, "gitea", StringComparison.OrdinalIgnoreCase) &&
                         !ManagedMcpSessionState.IsManuallyStopped(entry.Id)))
            {
                try
                {
                    var result = await ControlCenterLifecycleService.StartAsync(
                        registration,
                        _lifetimeCts.Token);
                    TrayLog.Write(
                        $"Startup auto-start completed. MCP={registration.Id}");
                    ControlCenterEventStore.Record(
                        ControlCenterEventSeverity.Info,
                        "startup",
                        result.Summary,
                        result.Detail,
                        registration.Id,
                        $"startup:{registration.Id}:success");
                }
                catch (Exception ex)
                {
                    TrayLog.Write(
                        $"Startup auto-start failed. MCP={registration.Id}",
                        ex);
                    ControlCenterEventStore.Record(
                        ControlCenterEventSeverity.Warning,
                        "startup",
                        $"{registration.DisplayName} başlangıçta hazırlanamadı",
                        "Otomatik kurtarma sonraki sağlık döngüsünde yeniden deneyecek.",
                        registration.Id,
                        $"startup:{registration.Id}:failed");
                }
            }

            await RunStorageMaintenanceAsync(
                registry.Mcps,
                "startup");
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TrayLog.Write("Managed MCP registry/recovery initialization failed", ex);
            ControlCenterEventStore.Record(
                ControlCenterEventSeverity.Error,
                "startup",
                "Kontrol Merkezi başlangıçta hazırlanamadı",
                "Yönetilen hizmet kayıtları ya da otomatik kurtarma hazırlanamadı.",
                dedupKey: "startup:registry-recovery-failed");
        }
        finally
        {
            if (!_disposed && !_lifetimeCts.IsCancellationRequested)
            {
                _talvoraTimer.Start();
                _giteaTimer.Start();
                _genericMcpTimer.Start();
                StartStorageMaintenanceTimer();
            }
        }
    }

    private static async Task EnsureOnDemandManagedMcpsStoppedAsync(
        ManagedMcpRegistryDocument registry,
        CancellationToken cancellationToken)
    {
        foreach (var registration in registry.Mcps.Where(entry =>
                     !entry.AutoStart &&
                     string.Equals(
                         entry.Id,
                         "penpot",
                         StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                await ControlCenterLifecycleService.EnsureOnDemandStoppedAsync(
                    registration,
                    cancellationToken);
                TrayLog.Write(
                    $"On-demand managed MCP kept stopped at tray startup. MCP={registration.Id}");
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                TrayLog.Write(
                    $"On-demand managed MCP startup normalization failed. MCP={registration.Id}",
                    ex);
            }
        }
    }

    private async Task MaintainTalvoraConnectionAsync()
    {
        var lockTaken = false;
        try
        {
            lockTaken = await _talvoraOperationGate.WaitAsync(
                0,
                _lifetimeCts.Token);
            if (!lockTaken)
            {
                return;
            }

            if (ManagedMcpSessionState.IsManuallyStopped("talvora"))
            {
                _talvoraRecoveryState.ResetForManualAction();
                _talvoraTimer.Interval = 30_000;
                SetTalvoraStatus(new TalvoraStatus(
                    TalvoraConnectionState.Offline,
                    "Talvora elle durduruldu",
                    "Kontrol Merkezi'nden Başlat'a basılana kadar otomatik kurtarma kapalı."));
                return;
            }

            var status = await BusinessTunnelClient.GetStatusAsync(
                _lifetimeCts.Token);

            if (status.State == TalvoraConnectionState.Ready)
            {
                var recoveredSeriousIncident =
                    _talvoraRecoveryState.ResetHealthy();

                _talvoraTimer.Interval = 30_000;
                SetTalvoraStatus(status);

                if (recoveredSeriousIncident)
                {
                    NotifyRecoveryResolved(
                        "Talvora Çekirdeği",
                        "Servis ve güvenli bağlantı yeniden hazır.");
                }

                return;
            }

            SetTalvoraStatus(status);
            _talvoraTimer.Interval = 5_000;

            var nowUtc = DateTimeOffset.UtcNow;
            if (!_talvoraRecoveryState.CanAttempt(nowUtc))
            {
                return;
            }

            SetTalvoraActionsEnabled(false);

            try
            {
                if (status.State == TalvoraConnectionState.Offline)
                {
                    SetTalvoraStatus(new TalvoraStatus(
                        TalvoraConnectionState.LocalOnly,
                        "Talvora otomatik onarılıyor...",
                        "Yerel servis ve güvenli bağlantı yeniden hazırlanıyor."));

                    var registration = _talvoraRegistration ??
                        await ResolveManagedRegistrationAsync("talvora");

                    if (registration is null)
                    {
                        throw new InvalidOperationException(
                            "Talvora yönetim kaydı bulunamadı.");
                    }

                    await ControlCenterLifecycleService.StartAsync(
                        registration,
                        _lifetimeCts.Token);
                }
                else
                {
                    SetTalvoraStatus(new TalvoraStatus(
                        TalvoraConnectionState.LocalOnly,
                        "Talvora bağlantıları otomatik onarılıyor...",
                        "Dev ve Admin güvenli bağlantıları yeniden hazırlanıyor."));

                    await ControlCenterLifecycleService
                        .ReconnectTalvoraConnectionsAsync(
                            _lifetimeCts.Token);
                }

                status = await BusinessTunnelClient.GetStatusAsync(
                    _lifetimeCts.Token);

                if (status.State != TalvoraConnectionState.Ready)
                {
                    throw new InvalidOperationException(
                        "Otomatik kurtarma tamamlandı ancak Talvora henüz hazır değil.");
                }

                var recoveredSeriousIncident =
                    _talvoraRecoveryState.ResetHealthy();

                SetTalvoraStatus(status);
                _talvoraTimer.Interval = 30_000;

                TrayLog.Write("Automatic Talvora recovery succeeded.");
                ControlCenterEventStore.Record(
                    ControlCenterEventSeverity.Info,
                    "recovery",
                    "Talvora otomatik olarak düzeltildi",
                    "Yerel servis ile Dev ve Admin güvenli bağlantıları yeniden hazır.",
                    "talvora",
                    "recovery:talvora:success");

                if (recoveredSeriousIncident)
                {
                    NotifyRecoveryResolved(
                        "Talvora Çekirdeği",
                        "Servis ile Dev ve Admin güvenli bağlantıları otomatik olarak düzeltildi.");
                }
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                var failure = _talvoraRecoveryState.RegisterFailure(nowUtc);

                TrayLog.Write(
                    $"Automatic Talvora recovery failed. Attempt={failure.ConsecutiveFailures}; RetryIn={failure.RetryDelay.TotalSeconds:F0}s",
                    ex);
                ControlCenterEventStore.Record(
                    ControlCenterEventSeverity.Warning,
                    "recovery",
                    "Talvora otomatik kurtarma denemesi başarısız",
                    $"Deneme {failure.ConsecutiveFailures}; {failure.RetryDelay.TotalSeconds:F0} saniye sonra yeniden denenecek.",
                    "talvora",
                    "recovery:talvora:failed");

                var localHealthy =
                    await BusinessTunnelClient.IsLocalMcpHealthyAsync(
                        _lifetimeCts.Token);

                SetTalvoraStatus(new TalvoraStatus(
                    localHealthy
                        ? TalvoraConnectionState.Ready
                        : TalvoraConnectionState.Offline,
                    localHealthy
                        ? "Talvora hazır"
                        : "Talvora servisi otomatik kurtarma bekliyor",
                    localHealthy
                        ? "Yerel Talvora servisi hazır. Dev ve Admin bağlantıları ayrı izleniyor."
                        : $"Otomatik yeniden deneme {failure.RetryDelay.TotalSeconds:F0} saniye sonra."));

                HandleRecoveryFailure(
                    _talvoraRecoveryState,
                    "Talvora Çekirdeği",
                    failure,
                    ex.Message);
            }
            finally
            {
                SetTalvoraActionsEnabled(true);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var failure = _talvoraRecoveryState.RegisterFailure(
                DateTimeOffset.UtcNow);
            _talvoraTimer.Interval = 5_000;

            TrayLog.Write(
                $"Talvora connection maintenance failed. Attempt={failure.ConsecutiveFailures}; RetryIn={failure.RetryDelay.TotalSeconds:F0}s",
                ex);
            ControlCenterEventStore.Record(
                ControlCenterEventSeverity.Warning,
                "recovery",
                "Talvora bağlantı bakımı başarısız",
                $"Deneme {failure.ConsecutiveFailures}; {failure.RetryDelay.TotalSeconds:F0} saniye sonra yeniden denenecek.",
                "talvora",
                "recovery:talvora:maintenance-failed");

            SetTalvoraStatus(new TalvoraStatus(
                TalvoraConnectionState.LocalOnly,
                "Talvora bağlantısı hazırlanıyor",
                $"Otomatik yeniden deneme {failure.RetryDelay.TotalSeconds:F0} saniye sonra."));

            HandleRecoveryFailure(
                _talvoraRecoveryState,
                "Talvora Çekirdeği",
                failure,
                ex.Message);
        }
        finally
        {
            if (lockTaken)
            {
                _talvoraOperationGate.Release();
            }
        }
    }

    private async Task RefreshTalvoraStatusAsync(bool showNotification)
    {
        var lockTaken = false;
        try
        {
            lockTaken = await _talvoraOperationGate.WaitAsync(
                0,
                _lifetimeCts.Token);
            if (!lockTaken)
            {
                return;
            }

            if (ManagedMcpSessionState.IsManuallyStopped("talvora"))
            {
                var stopped = new TalvoraStatus(
                    TalvoraConnectionState.Offline,
                    "Talvora elle durduruldu",
                    "Kontrol Merkezi'nden Başlat'a basılana kadar otomatik kurtarma kapalı.");
                SetTalvoraStatus(stopped);

                if (showNotification)
                {
                    ShowNotification(stopped.Summary, stopped.Detail, ToolTipIcon.Info);
                }

                return;
            }

            var status = await BusinessTunnelClient.GetStatusAsync(
                _lifetimeCts.Token);
            SetTalvoraStatus(status);

            if (showNotification)
            {
                ShowNotification(status.Summary, status.Detail);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TrayLog.Write("Talvora status refresh failed", ex);
            var friendly =
                ControlCenterUserMessage.ForOperation(
                    ex,
                    "Talvora durum kontrolü");
            SetTalvoraStatus(new TalvoraStatus(
                TalvoraConnectionState.Offline,
                "Talvora durumu alınamadı",
                friendly));

            if (showNotification)
            {
                ShowNotification(
                    "Talvora durumu alınamadı",
                    friendly,
                    ToolTipIcon.Error);
            }
        }
        finally
        {
            if (lockTaken)
            {
                _talvoraOperationGate.Release();
            }
        }
    }

    private async Task ReconnectTalvoraAsync()
    {
        var lockTaken = false;
        try
        {
            lockTaken = await _talvoraOperationGate.WaitAsync(
                0,
                _lifetimeCts.Token);
            if (!lockTaken)
            {
                return;
            }

            ManagedMcpSessionState.ClearManualStop("talvora");
            _talvoraRecoveryState.ResetForManualAction();

            SetTalvoraActionsEnabled(false);
            SetTalvoraStatus(new TalvoraStatus(
                TalvoraConnectionState.LocalOnly,
                "Talvora bağlantıları yenileniyor...",
                "Dev ve Admin güvenli bağlantıları hazırlanıyor."));

            await ControlCenterLifecycleService
                .ReconnectTalvoraConnectionsAsync(_lifetimeCts.Token);

            var status = await BusinessTunnelClient.GetStatusAsync(
                _lifetimeCts.Token);
            SetTalvoraStatus(status);

            ControlCenterEventStore.Record(
                ControlCenterEventSeverity.Info,
                "connection",
                "Talvora bağlantısı yenilendi",
                "Talvora Dev ve Admin güvenli bağlantıları yeniden kuruldu.",
                "talvora",
                "connection:talvora:tray-reconnect-success");

            ShowNotification(
                "Talvora bağlantısı hazır",
                "Dev ve Admin güvenli bağlantıları yeniden kuruldu.",
                ToolTipIcon.Info);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TrayLog.Write("Reconnect failed", ex);
            var friendly =
                ControlCenterUserMessage.ForOperation(
                    ex,
                    "Talvora bağlantısını yenileme");
            ControlCenterEventStore.Record(
                ControlCenterEventSeverity.Error,
                "connection",
                "Talvora yeniden bağlanamadı",
                "Ayrıntılar ham günlükte bulunuyor.",
                "talvora",
                "connection:talvora:tray-reconnect-failed");
            var localHealthy =
                await BusinessTunnelClient.IsLocalMcpHealthyAsync(
                    _lifetimeCts.Token);

            SetTalvoraStatus(new TalvoraStatus(
                localHealthy
                    ? TalvoraConnectionState.Ready
                    : TalvoraConnectionState.Offline,
                localHealthy
                    ? "Talvora hazır"
                    : "Talvora erişilemiyor",
                friendly));

            ShowNotification(
                "Talvora yeniden bağlanamadı",
                friendly,
                ToolTipIcon.Error);
        }
        finally
        {
            SetTalvoraActionsEnabled(true);
            if (lockTaken)
            {
                _talvoraOperationGate.Release();
            }
        }
    }

    private async Task MaintainGiteaConnectionAsync()
    {
        var lockTaken = false;
        try
        {
            lockTaken = await _giteaOperationGate.WaitAsync(
                0,
                _lifetimeCts.Token);
            if (!lockTaken)
            {
                return;
            }

            if (ManagedMcpSessionState.IsManuallyStopped("gitea"))
            {
                _giteaRecoveryState.ResetForManualAction();
                _giteaTimer.Interval = 30_000;
                SetGiteaStatus(new GiteaStatus(
                    GiteaConnectionState.Offline,
                    "Gitea elle durduruldu",
                    "Kontrol Merkezi'nden Başlat'a basılana kadar otomatik kurtarma kapalı."));
                return;
            }

            if (DateTimeOffset.UtcNow >= _giteaAdoptionNextAttemptUtc)
            {
                using var adoptionLease = ManagedMcpOperationCoordinator.TryAcquire("gitea");
                if (adoptionLease is not null)
                {
                    var adoption = await ManagedMcpTunnelProvisioningService.AdoptLegacyGiteaTunnelAsync(
                        _lifetimeCts.Token);
                    if (adoption is not (GiteaAdoptionResult.NothingToDo or GiteaAdoptionResult.Adopted))
                        _giteaAdoptionNextAttemptUtc = DateTimeOffset.UtcNow.AddMinutes(15);

                    switch (adoption)
                    {
                        case GiteaAdoptionResult.Adopted:
                            ControlCenterEventStore.Record(
                                ControlCenterEventSeverity.Info, "recovery",
                                "Gitea tüneli Talvora'ya taşındı",
                                "Gitea'nın güvenli tüneli artık Talvora'nın kendi tünel istemcisiyle çalışıyor.",
                                "gitea", "gitea-adoption:adopted");
                            break;
                        case GiteaAdoptionResult.RolledBack:
                            ControlCenterEventStore.Record(
                                ControlCenterEventSeverity.Warning, "recovery",
                                "Gitea tüneli taşınamadı",
                                "Gitea'nın güvenli tüneli Talvora'ya taşınamadı; eski düzen geri getirildi. Talvora birkaç dakika sonra yeniden deneyecek.",
                                "gitea", "gitea-adoption:rolled-back");
                            break;
                        case GiteaAdoptionResult.AbortedKeyDiffers:
                            ControlCenterEventStore.Record(
                                ControlCenterEventSeverity.Warning, "recovery",
                                "Gitea tüneli taşınmadı",
                                "Gitea tünelinin anahtarı Talvora'nınkiyle aynı değil; taşıma yapılmadı, eski düzen çalışmaya devam ediyor.",
                                "gitea", "gitea-adoption:key-differs");
                            break;
                        case GiteaAdoptionResult.AbortedUnrecognisedTask:
                            ControlCenterEventStore.Record(
                                ControlCenterEventSeverity.Warning, "recovery",
                                "Gitea tüneli taşınmadı",
                                "\"Gitea MCP Tunnel\" görevi beklenen biçimde değil; taşıma yapılmadı, eski düzen çalışmaya devam ediyor.",
                                "gitea", "gitea-adoption:unrecognised-task");
                            break;
                    }
                }
            }
            var registration = new GiteaManagedMcpRecoveryDiscovery().Discover();
            _giteaRegistration = registration;

            var status = await GiteaTrayClient.GetStatusAsync(
                _lifetimeCts.Token);

            if (status.State == GiteaConnectionState.Running)
            {
                var recoveredSeriousIncident =
                    _giteaRecoveryState.ResetHealthy();

                _giteaTimer.Interval = 30_000;
                SetGiteaStatus(status);

                if (recoveredSeriousIncident)
                {
                    NotifyRecoveryResolved(
                        "Gitea",
                        "Gitea, Caddy, araç sunucusu ve güvenli tünel yeniden hazır.");
                }

                if (GiteaTrayClient.IsAdopted(registration))
                {
                    try
                    {
                        var clientUpdated = await ManagedMcpTunnelProvisioningService
                            .EnsureLatestClientAndReconnectIfNeededAsync(registration!, _lifetimeCts.Token);
                        if (clientUpdated)
                            ManagedMcpTunnelProvisioningService.InvalidateRuntimeStatusCache(registration!.Id);
                    }
                    catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        TrayLog.Write(
                            $"Managed tunnel-client latest check failed. MCP={registration!.Id}", ex);
                        ControlCenterEventStore.Record(
                            ControlCenterEventSeverity.Warning, "tunnel",
                            $"{registration.DisplayName} bağlantı istemcisi güncellemesi ertelendi",
                            "Çalışan sürüm korunuyor; yeni sürüm denetimi daha sonra yeniden yapılacak.",
                            registration.Id, $"tunnel:{registration.Id}:client-update-deferred");
                    }
                }

                return;
            }

            SetGiteaStatus(status);
            _giteaTimer.Interval = 10_000;

            var nowUtc = DateTimeOffset.UtcNow;
            if (!_giteaRecoveryState.CanAttempt(nowUtc))
            {
                return;
            }

            SetGiteaActionsEnabled(false);
            SetGiteaStatus(new GiteaStatus(
                GiteaConnectionState.Restarting,
                "Gitea otomatik onarılıyor…",
                "Sorunlu katman tanılanıyor; mümkünse yalnız ilgili bileşen yeniden hazırlanacak."));

            try
            {
                registration ??= await ResolveManagedRegistrationAsync("gitea");

                if (registration is null)
                {
                    throw new InvalidOperationException(
                        "Gitea yönetim kaydı bulunamadı.");
                }

                var repair = await ControlCenterRepairService.RepairAsync(
                    registration,
                    _lifetimeCts.Token);

                status = await GiteaTrayClient.GetStatusAsync(
                    _lifetimeCts.Token);

                if (status.State != GiteaConnectionState.Running)
                {
                    throw new InvalidOperationException(
                        $"Otomatik kurtarma bitti ama Gitea hazır değil: {status.Detail}");
                }

                var recoveredSeriousIncident =
                    _giteaRecoveryState.ResetHealthy();

                SetGiteaStatus(status);
                _giteaTimer.Interval = 30_000;
                TrayLog.Write("Automatic Gitea MCP recovery succeeded.");
                ControlCenterEventStore.Record(
                    ControlCenterEventSeverity.Info,
                    "recovery",
                    repair.Summary,
                    repair.Detail,
                    "gitea",
                    // D42: an already-ready result is recorded under its own key and never counted as a repair.
                    repair.RepairApplied ? "recovery:gitea:success" : "recovery:gitea:already-ready");

                if (recoveredSeriousIncident)
                {
                    NotifyRecoveryResolved(
                        "Gitea",
                        "Gitea zinciri otomatik olarak düzeltildi.");
                }
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
            {
                return;
            }
            catch (ManagedMcpOperationInProgressException)
            {
                SetGiteaStatus(new GiteaStatus(
                    GiteaConnectionState.Restarting,
                    "Gitea üzerinde işlem sürüyor…",
                    "Kullanıcı tarafından başlatılmış yaşam döngüsü işlemi tamamlanıyor."));
                return;
            }
            catch (GiteaTunnelOnlyFailureException ex)
            {
                var failure = _giteaRecoveryState.RegisterFailure(nowUtc);

                TrayLog.Write(
                    $"Automatic Gitea recovery failed. Attempt={failure.ConsecutiveFailures}; RetryIn={failure.RetryDelay.TotalSeconds:F0}s",
                    ex);
                ControlCenterEventStore.Record(
                    ControlCenterEventSeverity.Warning,
                    "recovery",
                    "Gitea otomatik kurtarma denemesi başarısız",
                    $"Deneme {failure.ConsecutiveFailures}; {failure.RetryDelay.TotalSeconds:F0} saniye sonra yeniden denenecek.",
                    "gitea",
                    "recovery:gitea:tunnel-only");

                SetGiteaStatus(new GiteaStatus(
                    status.State == GiteaConnectionState.Offline
                        ? GiteaConnectionState.Offline
                        : GiteaConnectionState.Degraded,
                    "Gitea MCP otomatik kurtarma bekliyor",
                    $"Otomatik yeniden deneme {failure.RetryDelay.TotalSeconds:F0} saniye sonra."));

                HandleRecoveryFailure(
                    _giteaRecoveryState,
                    "Gitea",
                    failure,
                    ex.Message);
            }
            catch (Exception ex)
            {
                var failure = _giteaRecoveryState.RegisterFailure(nowUtc);

                TrayLog.Write(
                    $"Automatic Gitea recovery failed. Attempt={failure.ConsecutiveFailures}; RetryIn={failure.RetryDelay.TotalSeconds:F0}s",
                    ex);
                ControlCenterEventStore.Record(
                    ControlCenterEventSeverity.Warning,
                    "recovery",
                    "Gitea otomatik kurtarma denemesi başarısız",
                    $"Deneme {failure.ConsecutiveFailures}; {failure.RetryDelay.TotalSeconds:F0} saniye sonra yeniden denenecek.",
                    "gitea",
                    "recovery:gitea:failed");

                SetGiteaStatus(new GiteaStatus(
                    status.State == GiteaConnectionState.Offline
                        ? GiteaConnectionState.Offline
                        : GiteaConnectionState.Degraded,
                    "Gitea MCP otomatik kurtarma bekliyor",
                    $"Otomatik yeniden deneme {failure.RetryDelay.TotalSeconds:F0} saniye sonra."));

                HandleRecoveryFailure(
                    _giteaRecoveryState,
                    "Gitea",
                    failure,
                    ex.Message);
            }
            finally
            {
                SetGiteaActionsEnabled(true);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var failure = _giteaRecoveryState.RegisterFailure(
                DateTimeOffset.UtcNow);
            _giteaTimer.Interval = 10_000;

            TrayLog.Write(
                $"Gitea maintenance failed. Attempt={failure.ConsecutiveFailures}; RetryIn={failure.RetryDelay.TotalSeconds:F0}s",
                ex);
            ControlCenterEventStore.Record(
                ControlCenterEventSeverity.Warning,
                "recovery",
                "Gitea sağlık bakımı yarıda kaldı",
                $"Deneme {failure.ConsecutiveFailures}; {failure.RetryDelay.TotalSeconds:F0} saniye sonra yeniden denenecek.",
                "gitea",
                "recovery:gitea:maintenance-failed");

            SetGiteaStatus(new GiteaStatus(
                GiteaConnectionState.Degraded,
                "Gitea durumu hazırlanıyor",
                $"Otomatik yeniden deneme {failure.RetryDelay.TotalSeconds:F0} saniye sonra."));

            HandleRecoveryFailure(
                _giteaRecoveryState,
                "Gitea",
                failure,
                ex.Message);
        }
        finally
        {
            if (lockTaken)
            {
                _giteaOperationGate.Release();
            }
        }
    }


    private async Task RefreshGiteaStatusAsync(bool showNotification)
    {
        var lockTaken = false;
        try
        {
            lockTaken = await _giteaOperationGate.WaitAsync(
                0,
                _lifetimeCts.Token);
            if (!lockTaken)
            {
                return;
            }

            if (ManagedMcpSessionState.IsManuallyStopped("gitea"))
            {
                var stopped = new GiteaStatus(
                    GiteaConnectionState.Offline,
                    "Gitea elle durduruldu",
                    "Kontrol Merkezi'nden Başlat'a basılana kadar otomatik kurtarma kapalı.");
                SetGiteaStatus(stopped);

                if (showNotification)
                {
                    ShowNotification(stopped.Summary, stopped.Detail, ToolTipIcon.Info);
                }

                return;
            }

            var status = await GiteaTrayClient.GetStatusAsync(
                _lifetimeCts.Token);
            SetGiteaStatus(status);

            if (showNotification)
            {
                ShowNotification(
                    status.Summary,
                    status.Detail,
                    status.State == GiteaConnectionState.Running
                        ? ToolTipIcon.Info
                        : ToolTipIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TrayLog.Write("Gitea status refresh failed", ex);
            var friendly =
                ControlCenterUserMessage.ForOperation(
                    ex,
                    "Gitea durum kontrolü");
            SetGiteaStatus(new GiteaStatus(
                GiteaConnectionState.Offline,
                "Gitea durumu alınamadı",
                friendly));

            if (showNotification)
            {
                ShowNotification(
                    "Gitea durumu alınamadı",
                    friendly,
                    ToolTipIcon.Error);
            }
        }
        finally
        {
            if (lockTaken)
            {
                _giteaOperationGate.Release();
            }
        }
    }

    private async Task RestartGiteaAsync()
    {
        var lockTaken = false;
        try
        {
            lockTaken = await _giteaOperationGate.WaitAsync(
                0,
                _lifetimeCts.Token);
            if (!lockTaken)
            {
                return;
            }

            SetGiteaActionsEnabled(false);
            SetGiteaStatus(new GiteaStatus(
                GiteaConnectionState.Restarting,
                "Gitea yeniden başlatılıyor...",
                "Talvora servis zincirini yeniden hazırlıyor."));

            var status = await GiteaTrayClient.RestartAsync(
                _lifetimeCts.Token);
            SetGiteaStatus(status);

            if (status.State == GiteaConnectionState.Running)
            {
                ShowNotification(
                    "Gitea yeniden başlatıldı",
                    "Gitea ve bağlantı zinciri sağlıklı, kullanıma hazır.",
                    ToolTipIcon.Info);
                TrayLog.Write("Gitea service restart succeeded.");
                ControlCenterEventStore.Record(
                    ControlCenterEventSeverity.Info,
                    "operation",
                    "Gitea yeniden başlatıldı",
                    "Gitea ve bağlantı zinciri sağlıklı, kullanıma hazır.",
                    "gitea",
                    "operation:gitea:tray-restart-success");
            }
            else
            {
                ControlCenterEventStore.Record(
                    ControlCenterEventSeverity.Warning,
                    "operation",
                    "Gitea yeniden başladı ancak hazır değil",
                    status.Detail,
                    "gitea",
                    "operation:gitea:tray-restart-degraded");
                ShowNotification(
                    "Gitea yeniden başladı ancak hazır değil",
                    status.Detail,
                    ToolTipIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TrayLog.Write("Gitea service restart failed", ex);
            var friendly =
                ControlCenterUserMessage.ForOperation(
                    ex,
                    "Gitea'yı yeniden başlatma");
            ControlCenterEventStore.Record(
                ControlCenterEventSeverity.Error,
                "operation",
                "Gitea yeniden başlatılamadı",
                "Ayrıntılar ham günlükte bulunuyor.",
                "gitea",
                "operation:gitea:tray-restart-failed");
            SetGiteaStatus(new GiteaStatus(
                GiteaConnectionState.Offline,
                "Gitea yeniden başlatılamadı",
                friendly));
            ShowNotification(
                "Gitea yeniden başlatılamadı",
                friendly,
                ToolTipIcon.Error);
        }
        finally
        {
            SetGiteaActionsEnabled(true);
            if (lockTaken)
            {
                _giteaOperationGate.Release();
            }
        }
    }



    private async Task MaintainGenericManagedMcpsAsync()
    {
        var lockTaken = false;
        try
        {
            lockTaken = await _genericMcpOperationGate.WaitAsync(
                0,
                _lifetimeCts.Token);
            if (!lockTaken)
            {
                return;
            }

            var registry = await ManagedMcpRegistryCoordinator.LoadOrRecoverAsync(
                _lifetimeCts.Token);

            _genericRegistrations = registry.Mcps
                .Where(entry =>
                    !string.Equals(entry.Id, "talvora", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(entry.Id, "gitea", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            foreach (var registration in _genericRegistrations)
            {
                if (!_genericRecoveryStates.TryGetValue(
                        registration.Id,
                        out var recoveryState))
                {
                    recoveryState = new ManagedMcpRecoveryState(registration.Id);
                    _genericRecoveryStates[registration.Id] = recoveryState;
                }

                if (ManagedMcpSessionState.IsManuallyStopped(registration.Id))
                {
                    recoveryState.ResetForManualAction();
                    _genericUpstreamRetry.Remove(registration.Id);
                    _genericDashboardStates[registration.Id] =
                        new ManagedMcpDashboardState(
                            registration,
                            ControlCenterHealthState.Offline,
                            "Durduruldu",
                            "Bu hizmet bu Windows oturumu için elle durduruldu.");
                    continue;
                }
                var tunnelAssessment =
                    ManagedMcpTunnelProvisioningService.Assess(registration);
                var tunnelSetupComplete =
                    !tunnelAssessment.Required ||
                    (tunnelAssessment.HasTunnelId &&
                     tunnelAssessment.HasConfig &&
                     tunnelAssessment.HasRuntimeCredential);

                if (!tunnelSetupComplete)
                {
                    recoveryState.ResetForManualAction();
                    _genericUpstreamRetry.Remove(registration.Id);
                    _genericDashboardStates[registration.Id] =
                        new ManagedMcpDashboardState(
                            registration,
                            ControlCenterHealthState.Attention,
                            "Kurulum tamamlanmadı",
                            tunnelAssessment.Summary);
                    continue;
                }

                if (_genericUpstreamRetry.TryGetValue(
                        registration.Id, out var upstreamPause) &&
                    DateTimeOffset.UtcNow < upstreamPause.NextProbeUtc)
                {
                    continue;
                }

                if (registration.Tunnel is { Required: true })
                {
                    try
                    {
                        var clientUpdated =
                            await ManagedMcpTunnelProvisioningService
                                .EnsureLatestClientAndReconnectIfNeededAsync(
                                    registration,
                                    _lifetimeCts.Token);
                        if (clientUpdated)
                        {
                            ManagedMcpTunnelProvisioningService
                                .InvalidateRuntimeStatusCache(registration.Id);
                        }
                    }
                    catch (OperationCanceledException)
                        when (_lifetimeCts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        TrayLog.Write(
                            $"Managed tunnel-client latest check failed. MCP={registration.Id}",
                            ex);
                        ControlCenterEventStore.Record(
                            ControlCenterEventSeverity.Warning,
                            "tunnel",
                            $"{registration.DisplayName} bağlantı istemcisi güncellemesi ertelendi",
                            "Çalışan sürüm korunuyor; yeni sürüm denetimi daha sonra yeniden yapılacak.",
                            registration.Id,
                            $"tunnel:{registration.Id}:client-update-deferred");
                    }
                }

                var state = await ControlCenterDashboardService.GetStateAsync(
                    registration,
                    _lifetimeCts.Token);
                _genericDashboardStates[registration.Id] = state;

                if (registration.AutoStart &&
                    state.Health != ControlCenterHealthState.Ready &&
                    registration.Tunnel is { Required: true } &&
                    await ControlCenterRepairService.ClassifyAsync(
                        registration, _lifetimeCts.Token) ==
                    ManagedMcpRecoveryFaultKind.UpstreamDegraded)
                {
                    var attempt = _genericUpstreamRetry.TryGetValue(
                        registration.Id, out var previousRetry)
                        ? previousRetry.Attempts + 1 : 1;
                    var delay = ControlCenterRepairService.GetUpstreamRetryDelay(
                        attempt);
                    _genericUpstreamRetry[registration.Id] =
                        (attempt, DateTimeOffset.UtcNow.Add(delay));
                    _genericDashboardStates[registration.Id] = state with
                    {
                        Health = ControlCenterHealthState.Attention,
                        StatusText = ControlCenterRepairService.UpstreamWaitingText,
                        Detail = ControlCenterRepairService.UpstreamWaitingText,
                    };
                    TrayLog.Write(
                        $"Upstream managed MCP probe postponed. MCP={registration.Id}; Attempt={attempt}; RetryIn={delay.TotalMinutes:F0}min");
                    continue;
                }

                _genericUpstreamRetry.Remove(registration.Id);

                if (state.Health == ControlCenterHealthState.Ready)
                {
                    var recoveredSeriousIncident = recoveryState.ResetHealthy();
                    if (recoveredSeriousIncident)
                    {
                        NotifyRecoveryResolved(
                            registration.DisplayName,
                            "Hizmet zinciri ve gerekli bağlantılar yeniden hazır.",
                            registration.Id);
                    }

                    continue;
                }

                if (!registration.AutoStart)
                {
                    recoveryState.ResetForManualAction();
                    continue;
                }

                var nowUtc = DateTimeOffset.UtcNow;
                if (!recoveryState.CanAttempt(nowUtc))
                {
                    continue;
                }

                try
                {
                    var repair = await ControlCenterRepairService.RepairAsync(
                        registration,
                        state,
                        _lifetimeCts.Token);
                    var refreshed = repair.FinalState;
                    _genericDashboardStates[registration.Id] = refreshed;

                    var recoveredSeriousIncident = recoveryState.ResetHealthy();

                    TrayLog.Write(
                        $"Automatic managed MCP recovery succeeded. MCP={registration.Id}");
                    ControlCenterEventStore.Record(
                        ControlCenterEventSeverity.Info,
                        "recovery",
                        repair.Summary,
                        repair.Detail,
                        registration.Id,
                        // D42: an already-ready result is recorded under its own key and never counted as a repair.
                        repair.RepairApplied
                            ? $"recovery:{registration.Id}:success"
                            : $"recovery:{registration.Id}:already-ready");

                    if (recoveredSeriousIncident)
                    {
                        NotifyRecoveryResolved(
                            registration.DisplayName,
                            "Hizmet zinciri otomatik olarak düzeltildi.",
                            registration.Id);
                    }
                }
                catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
                {
                    return;
                }
                catch (ManagedMcpOperationInProgressException)
                {
                    continue;
                }
                catch (Exception ex)
                {
                    var failure = recoveryState.RegisterFailure(nowUtc);

                    TrayLog.Write(
                        $"Automatic managed MCP recovery failed. MCP={registration.Id}; Attempt={failure.ConsecutiveFailures}; RetryIn={failure.RetryDelay.TotalSeconds:F0}s",
                        ex);
                    ControlCenterEventStore.Record(
                        ControlCenterEventSeverity.Warning,
                        "recovery",
                        $"{registration.DisplayName} otomatik kurtarma denemesi başarısız",
                        $"Deneme {failure.ConsecutiveFailures}; {failure.RetryDelay.TotalSeconds:F0} saniye sonra yeniden denenecek.",
                        registration.Id,
                        $"recovery:{registration.Id}:failed");

                    HandleRecoveryFailure(
                        recoveryState,
                        registration.DisplayName,
                        failure,
                        ex.Message);
                }
            }

            UpdateAggregateTrayState();
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TrayLog.Write("Generic managed MCP maintenance failed", ex);
            ControlCenterEventStore.Record(
                ControlCenterEventSeverity.Warning,
                "recovery",
                "Hizmet sağlık bakımı yarıda kaldı",
                "Sağlık bakımı bu turda bitmedi; Talvora bir sonraki turda yeniden deneyecek.",
                dedupKey: "recovery:generic:maintenance-failed");
        }
        finally
        {
            if (lockTaken)
            {
                _genericMcpOperationGate.Release();
            }
        }
    }

    private void SetTalvoraStatus(TalvoraStatus status)
    {
        if (_disposed)
        {
            return;
        }

        _talvoraStatus = status;
        _talvoraStatusItem.Text = status.Summary;
        UpdateAggregateTrayState();
    }

    private void SetGiteaStatus(GiteaStatus status)
    {
        if (_disposed)
        {
            return;
        }

        _giteaStatus = status;
        _giteaStatusItem.Text = status.Summary;
        UpdateAggregateTrayState();
    }

    private void UpdateAggregateTrayState()
    {
        if (_disposed)
        {
            return;
        }

        var genericStates = _genericRegistrations
            .Select(registration =>
            {
                _genericDashboardStates.TryGetValue(
                    registration.Id,
                    out var state);
                var ignored = ManagedMcpAggregateHealthPolicy.IsIgnored(
                    registration,
                    state?.Health,
                    ManagedMcpSessionState.IsManuallyStopped(registration.Id));
                return new AggregateMcpState(state?.Health, ignored);
            })
            .ToArray();

        var ignoreGitea =
            ManagedMcpSessionState.IsManuallyStopped("gitea") ||
            (_giteaRegistration is { AutoStart: false } &&
             _giteaStatus.State != GiteaConnectionState.Running);
        var evaluation = ManagedMcpAggregateHealthPolicy.Evaluate(
            _talvoraStatus.State,
            _giteaStatus.State,
            ignoreGitea,
            genericStates);
        var aggregateState = evaluation.State;
        var summary = aggregateState switch
        {
            TalvoraConnectionState.Ready => "Her şey hazır",
            TalvoraConnectionState.Offline => "Müdahale gerekiyor",
            _ => $"{evaluation.AttentionCount} MCP dikkat istiyor",
        };
        var detail = BuildAggregateDetail();

        var statusSentence = BuildUi7StatusSentence();
        _statusItem.Text = "Durum: " + statusSentence;

        var tooltip = detail.Length == 0
            ? summary
            : $"{summary} - {detail}";
        _notifyIcon.Text = BuildUi7Tooltip(statusSentence);

        var previous = _statusIcon;
        _iconAppearance = TrayIconAppearance.Current();
        _statusIcon = TrayIconFactory.CreateStatusIcon(
            aggregateState,
            _iconAppearance);
        _notifyIcon.Icon = _statusIcon;
        previous?.Dispose();
    }

    internal static ContextMenuStrip BuildUi7Menu(
        ToolStripMenuItem open,
        ToolStripMenuItem status,
        ToolStripMenuItem refresh,
        ToolStripMenuItem exit)
    {
        open.Font = new Font(SystemFonts.MenuFont ?? Control.DefaultFont, FontStyle.Bold);
        status.Enabled = false;
        var menu = new ContextMenuStrip();
        menu.Items.Add(open);
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(refresh);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exit);
        menu.Opening += (_, _) => open.Select();
        return menu;
    }

    private void OnReleaseCheckChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReleaseCheckService.Current))
            RefreshReleaseUpdateMenu();
        else if (e.PropertyName == nameof(ReleaseCheckService.IsChecking))
            RefreshCheckUpdatesMenu();
    }

    private void OnReleaseUpdateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ReleaseUpdateService.IsBusy) or nameof(ReleaseUpdateService.Launched))
            RefreshReleaseUpdateMenu();
    }

    private void RefreshReleaseUpdateMenu()
    {
        if (_disposed)
            return;
        var release = ReleaseCheckService.Instance.Current;
        var update = ReleaseUpdateService.Instance;
        _updateMenuItem.Visible = release is not null;
        _updateMenuItem.Enabled = release is not null && !update.IsBusy && !update.Launched;
        if (release is not null)
            _updateMenuItem.Text = $"Talvora {release.Version} sürümüne güncelle";
    }

    private void OnReleaseDiscovered(ReleaseCheckService.AvailableRelease release) =>
        ShowNotification($"Talvora {release.Version} hazır",
            ReleaseCheckText.ReadyText,
            ToolTipIcon.Info);

    private void RefreshCheckUpdatesMenu()
    {
        if (_disposed)
            return;
        var checking = ReleaseCheckService.Instance.IsChecking;
        _checkUpdatesMenuItem.Text = checking ? "Denetleniyor…" : "Güncellemeleri denetle";
        _checkUpdatesMenuItem.Enabled = !checking;
    }

    internal static string BuildUi7Tooltip(string statusSentence)
    {
        var text = "Talvora Kontrol Merkezi — " + statusSentence;
        // .NET 11 NotifyIcon accepts 127 characters (63 was the .NET Framework limit, which cut the §9 sentence
        // mid-word); anything longer ends at a word with an ellipsis (audit 2026-10-25 (21)).
        const int maximum = 127;
        if (text.Length <= maximum) return text;
        var wordEnd = text.LastIndexOf(' ', maximum - 2);
        return text[..(wordEnd > 0 ? wordEnd : maximum - 1)].TrimEnd() + "…";
    }

    private string BuildUi7StatusSentence()
    {
        var ignoreGitea = ManagedMcpSessionState.IsManuallyStopped("gitea") ||
            (_giteaRegistration is { AutoStart: false } &&
             _giteaStatus.State != GiteaConnectionState.Running);
        var entries = new List<StatusNarratorEntry>
        {
            new("Talvora Çekirdeği", _talvoraStatus.State switch
                {
                    TalvoraConnectionState.Ready => ComponentVisualState.Ready,
                    TalvoraConnectionState.Offline => ComponentVisualState.Offline,
                    _ => ComponentVisualState.Attention,
                }, PlainReason: _talvoraStatus.Summary),
            new("Gitea", ignoreGitea ? ComponentVisualState.Neutral :
                _giteaStatus.State switch
                {
                    GiteaConnectionState.Running => ComponentVisualState.Ready,
                    GiteaConnectionState.Offline => ComponentVisualState.Offline,
                    GiteaConnectionState.Restarting => ComponentVisualState.Repairing,
                    _ => ComponentVisualState.Attention,
                }, ignoreGitea, _giteaStatus.Summary),
        };
        foreach (var registration in _genericRegistrations)
        {
            _genericDashboardStates.TryGetValue(registration.Id, out var state);
            var optional = ManagedMcpAggregateHealthPolicy.IsIgnored(
                registration, state?.Health,
                ManagedMcpSessionState.IsManuallyStopped(registration.Id));
            var visual = optional && state?.Health != ControlCenterHealthState.Ready
                ? ComponentVisualState.Neutral
                : state?.Health switch
                {
                    ControlCenterHealthState.Ready => ComponentVisualState.Ready,
                    ControlCenterHealthState.Offline => ComponentVisualState.Offline,
                    ControlCenterHealthState.Attention => ComponentVisualState.Attention,
                    _ => ComponentVisualState.Attention,
                };
            entries.Add(new StatusNarratorEntry(
                registration.DisplayName, visual, optional, state?.StatusText ?? ""));
        }
        return StatusNarrator.Build(entries, DateTimeOffset.UtcNow).Title;
    }

    private async Task RefreshUi7Async()
    {
        await RefreshTalvoraStatusAsync(showNotification: false);
        await RefreshGiteaStatusAsync(showNotification: false);
        try
        {
            var snapshot = await ControlCenterDashboardService.GetSnapshotAsync(
                _lifetimeCts.Token);
            foreach (var state in snapshot.Mcps)
                if (state.Registration.Id is not ("talvora" or "gitea"))
                    _genericDashboardStates[state.Registration.Id] = state;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            TrayLog.Write("Tray refresh could not read all components", ex);
        }
        UpdateAggregateTrayState();
    }

    private string BuildAggregateDetail()
    {
        var parts = new List<string>
        {
            $"Talvora: {_talvoraStatus.Summary}",
            $"Gitea: {_giteaStatus.Summary}",
        };

        foreach (var registration in _genericRegistrations)
        {
            parts.Add(
                _genericDashboardStates.TryGetValue(
                    registration.Id,
                    out var state)
                    ? $"{registration.DisplayName}: {state.StatusText}"
                    : $"{registration.DisplayName}: kontrol ediliyor");
        }

        return string.Join("; ", parts);
    }

    private void SetTalvoraActionsEnabled(bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        _reconnectItem.Enabled = enabled;
        _refreshTalvoraItem.Enabled = enabled;
    }

    private void SetGiteaActionsEnabled(bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        _openGiteaItem.Enabled = enabled;
        _restartGiteaItem.Enabled = enabled;
        _refreshGiteaItem.Enabled = enabled;
    }

    private async Task<ManagedMcpRegistration?> ResolveManagedRegistrationAsync(
        string mcpId)
    {
        var registry = await ManagedMcpRegistryCoordinator.LoadOrRecoverAsync(
            _lifetimeCts.Token);

        var registration = registry.Mcps.FirstOrDefault(entry =>
            string.Equals(
                entry.Id,
                mcpId,
                StringComparison.OrdinalIgnoreCase));

        if (string.Equals(mcpId, "talvora", StringComparison.OrdinalIgnoreCase))
        {
            _talvoraRegistration = registration;
        }
        else if (string.Equals(mcpId, "gitea", StringComparison.OrdinalIgnoreCase))
        {
            _giteaRegistration = registration;
        }

        return registration;
    }

    private void HandleRecoveryFailure(
        ManagedMcpRecoveryState recoveryState,
        string displayName,
        ManagedMcpRecoveryFailure failure,
        string technicalDetail)
    {
        if (!failure.BecameSerious ||
            !recoveryState.MarkSeriousIncidentNotified())
        {
            return;
        }

        TrayLog.Write(
            $"Serious recovery incident detected. MCP={recoveryState.McpId}; Failures={failure.ConsecutiveFailures}; Detail={technicalDetail}");
        ControlCenterEventStore.Record(
            ControlCenterEventSeverity.Error,
            "recovery",
            $"{displayName}: müdahale gerekiyor",
            $"Otomatik kurtarma {failure.ConsecutiveFailures} kez başarısız oldu.",
            recoveryState.McpId,
            $"recovery:{recoveryState.McpId}:serious");

        ShowNotification(
            $"{displayName}: müdahale gerekiyor",
            "Otomatik kurtarma birkaç kez başarısız oldu. Ayrıntılar Kontrol Merkezi'nde.",
            ToolTipIcon.Warning);

        _controlCenterApplication.ShowControlCenter();
    }

    private void NotifyRecoveryResolved(
        string displayName,
        string detail,
        string? mcpId = null)
    {
        TrayLog.Write($"Serious recovery incident resolved. MCP={displayName}");
        ControlCenterEventStore.Record(
            ControlCenterEventSeverity.Info,
            "recovery",
            $"{displayName} yeniden hazır",
            detail,
            mcpId ?? (displayName.StartsWith("Gitea", StringComparison.OrdinalIgnoreCase)
                ? "gitea"
                : "talvora"),
            $"recovery:{displayName}:serious-resolved");

        ShowNotification(
            $"{displayName} yeniden hazır",
            detail,
            ToolTipIcon.Info);
    }

    private void OpenGitea()
    {
        try
        {
            using var launched = Process.Start(
                new ProcessStartInfo(GiteaUrl)
                {
                    UseShellExecute = true,
                });
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or
            System.ComponentModel.Win32Exception)
        {
            TrayLog.Write("Opening Gitea in browser failed", ex);
            ShowNotification(
                "Gitea açılamadı",
                ControlCenterUserMessage.ForOperation(
                    ex,
                    "Gitea'yı açma"),
                ToolTipIcon.Error);
        }
    }

    private void ShowNotification(
        string title,
        string text,
        ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (_disposed)
        {
            return;
        }

        var kind = icon switch
        {
            ToolTipIcon.Error => DesktopProgressKind.Failed,
            ToolTipIcon.Warning => DesktopProgressKind.Warning,
            _ => DesktopProgressKind.Info,
        };
        _desktopProgressPresenter.Publish(
            new DesktopProgressMessage(
                $"tray-{Guid.NewGuid():N}",
                "Talvora.Tray",
                title,
                text,
                kind,
                DateTimeOffset.UtcNow,
                ElapsedSeconds: 0,
                Lane: DesktopProgressLane.Alert));
    }

    private void ExitTray()
    {
        if (_disposed)
        {
            return;
        }

        _talvoraTimer.Stop();
        _giteaTimer.Stop();
        _genericMcpTimer.Stop();
        StopStorageMaintenanceTimer();
        _shutdownTimer.Stop();
        _iconAppearanceTimer.Stop();
        _lifetimeCts.Cancel();
        _notifyIcon.Visible = false;
        _controlCenterApplication.ExitFromTray();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            ReleaseCheckService.Instance.PropertyChanged -= OnReleaseCheckChanged;
            ReleaseCheckService.Instance.ReleaseDiscovered -= OnReleaseDiscovered;
            ReleaseUpdateService.Instance.PropertyChanged -= OnReleaseUpdateChanged;
            _lifetimeCts.Cancel();
            _talvoraTimer.Stop();
            _giteaTimer.Stop();
            _genericMcpTimer.Stop();
            StopStorageMaintenanceTimer();
            _shutdownTimer.Stop();
            _iconAppearanceTimer.Stop();
            _talvoraTimer.Dispose();
            _giteaTimer.Dispose();
            _genericMcpTimer.Dispose();
            DisposeStorageMaintenanceTimer();
            _shutdownTimer.Dispose();
            _iconAppearanceTimer.Dispose();
            _shutdownEvent.Dispose();
            _desktopProgressListener.Dispose();
            _desktopProgressPresenter.Dispose();
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Dispose();
            _menu.Dispose();
            _statusIcon?.Dispose();

            // Async operations may still be unwinding after cancellation.
            // Keep gates and CTS alive so their finally blocks remain valid.
        }

        base.Dispose(disposing);
    }
}