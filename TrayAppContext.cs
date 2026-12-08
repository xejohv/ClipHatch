using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;

namespace ClipHatch;

internal sealed class TrayAppContext : ApplicationContext
{
    private static readonly JsonSerializerOptions MessageJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly NotifyIcon notifyIcon;
    // 刚落盘的文件路径，等用户点那条“已接收”提示时才打开所在目录。
    private string? pendingRevealPath;
    private bool initialSetupPending;
    private readonly ContextMenuStrip trayMenu;
    private readonly ToolStripMenuItem statusItem;
    private readonly ToolStripMenuItem statusActionItem;
    private readonly ToolStripMenuItem dockVisibleItem;
    private readonly ToolStripMenuItem transfersItem;
    private readonly ToolStripMenuItem textsItem;
    private readonly ToolStripMenuItem clearAllItem;
    private readonly ToolStripMenuItem configureItem;
    private readonly ToolStripMenuItem aboutItem;
    private readonly ToolStripMenuItem exitItem;
    // 一个「退出」入口下面挂两条：只收窗（后台继续）／连隧道一起关。
    private readonly ToolStripMenuItem exitUiItem;
    private readonly ToolStripMenuItem exitFullItem;

    private readonly Dictionary<string, PendingRowState> pendingOffers = [];

    /// <summary>打了这个标记的菜单项只在右键菜单里出现，不进左键面板。</summary>
    internal const string PanelHiddenTag = "panel-hidden";

    internal static bool IsPanelHidden(ToolStripItem item) => item.Tag as string == PanelHiddenTag;
    internal static readonly Color PeerOnlineColor = Color.FromArgb(24, 158, 88);
    private readonly ToolStripMenuItem inputStatusItem;
    private readonly ToolStripMenuItem inputSharingItem;
    private readonly ToolStripMenuItem inputSharingToggleItem;
    private readonly ToolStripMenuItem keyEventHudItem;
    private KeyEventHudForm? keyEventHud;
    private readonly ToolStripMenuItem controlDeviceItem;
    private readonly ToolStripMenuItem checkForUpdatesItem;
    private readonly Dictionary<string, InputDeviceMenuDevice> inputDevices = [];
    private readonly ToolStripMenuItem launchAtLoginItem;
    private readonly ToolStripMenuItem sleepPreventionItem;
    private readonly ToolStripMenuItem sleepPreventionStatusItem;
    private readonly ToolStripMenuItem lowBatterySleepPreventionItem;
    private readonly Dictionary<SleepPreventionDuration, ToolStripMenuItem> sleepPreventionItems = [];
    private TimePlanForm? timePlanForm;
    private readonly SleepPreventionController sleepPreventionController;
    private readonly System.Windows.Forms.Timer sleepPreventionStatusTimer = new() { Interval = 30_000 };
    private readonly ToolStripMenuItem peersItem;
    private readonly ToolStripMenuItem shareConnectionItem;
    private readonly ToolStripMenuItem importConnectionItem;
    private readonly ToolStripMenuItem netCheckItem;
    // 这两条分隔线跟着「待接收 / 最近文本 / 清空」整组一起露脸，否则整组收起来时会剩下两根横线。
    private ToolStripSeparator? exchangeSeparatorTop;
    private ToolStripSeparator? exchangeSeparatorBottom;
    private bool netStartupChecked;
    private bool netRepairAttempted;
    private bool netNoticePending;
    // 收到投送时弹的那条气泡，点它是「去看待接收」，不是「打开目录」。
    private bool panelOpenPending;
    private bool exiting;
    private DateTime lastShareAt = DateTime.MinValue;
    private readonly FileTransferCoordinator fileTransferCoordinator = new();
    private readonly ClipboardMonitor clipboardMonitor;
    private readonly ScreenLayoutStore screenLayoutStore = new();
    private readonly PortForwardStore portForwardStore = new();
    private readonly PortForwardCoordinator portForwardCoordinator = new();
    private readonly Dictionary<string, PortForwardStatus> localForwardStatuses = [];
    private readonly Dictionary<string, PortForwardStatus> remoteForwardStatuses = [];
    private PortForwardForm? portForwardForm;
    // The device-option list the open dialog's rows were last built from, so presence changes only
    // rebuild the rows (which would discard in-progress edits) when the choices actually changed.
    private string portForwardFormDeviceSignature = "";
    private readonly InputSharingCoordinator inputCoordinator;
    private readonly WinUpdateController updateController;
    private readonly object inputCoordinatorLock = new();
    private readonly SynchronizationContext uiContext;
    private readonly Icon trayIcon;
    private readonly TailscaleMenuController tailscale;
    // 面板已经撤掉，但 UI 线程派发和 tailscale 的 BeginInvoke 仍需一个消息宿主；
    // 用一个不可见的 Control，不占屏幕、也不进任务栏。
    private readonly Control uiAnchor = new();
    private DockTabForm? dockTab;
    private readonly List<ClipboardHistoryEntry> history = [];
    private readonly Dictionary<Guid, Image> historyThumbnails = [];
    private ScreenLayoutForm? screenLayoutForm;

    private AppConfig config;
    private ISyncTransport? transport;
    private int peerCount;
    private bool pendingInputConfigSync;
    private string status = AppText.Text("status.stopped");
    private readonly System.Windows.Forms.Timer presenceTimer;
    private DateTimeOffset lastCursorBroadcastAt = DateTimeOffset.MinValue;
    private string? lastCursorBroadcastScreenId;
    private double lastCursorBroadcastX;
    private double lastCursorBroadcastY;
    private readonly Dictionary<string, DateTimeOffset> lastCursorMessageAt = [];
    private static readonly TimeSpan PresenceStaleTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CursorBroadcastInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CursorReceiveInterval = TimeSpan.FromMilliseconds(125);
    private const double CursorBroadcastMinDelta = 0.0025;
    private bool isLocalLayoutWindowOpen;
    private readonly HashSet<string> layoutWatchers = [];
    private System.Windows.Forms.Timer? cursorReportTimer;
    private const int CursorReportIntervalMs = 33;

    /// <summary>面板「文件」栏的一行：本机发出的和対端发来的都记在这里。</summary>
    private sealed class PendingRowState
    {
        public required string Title { get; set; }
        public string Detail { get; set; } = "";
        public string Direction { get; set; } = "down";
        public int Percent { get; set; }
        public bool Started { get; set; }
        public bool Paused { get; set; }
        public bool Completed { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }

    private sealed class InputDeviceMenuDevice
    {
        public string Id { get; init; } = "";
        public string? Name { get; init; }
        public string? Address { get; init; }
        public string? Role { get; init; }
        public bool? InputEnabled { get; init; }
        public DateTimeOffset LastSeen { get; init; } = DateTimeOffset.UtcNow;

        public string BaseTitle
        {
            get
            {
                var name = string.IsNullOrWhiteSpace(Name) ? AppText.Text("device.unknown") : Name!;
                return string.IsNullOrWhiteSpace(Address) ? name : $"{name} ({Address})";
            }
        }

        public string Title
        {
            get
            {
                var status = InputEnabled is null
                    ? AppText.Text("state.unknown")
                    : InputEnabled.Value ? AppText.Text("state.enabled") : AppText.Text("state.disabled");
                return AppText.Format("device.titleStatus", BaseTitle, status);
            }
        }
    }

    public TrayAppContext()
    {
        uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        sleepPreventionController = new SleepPreventionController(uiContext);
        initialSetupPending = !ConfigStore.HasSavedConfiguration;
        config = ConfigStore.Load();
        RepairLaunchAtLoginPath();

        statusItem = new ToolStripMenuItem(AppText.Format("status.prefix", status)) { Enabled = false };
        statusItem.Tag = PanelHiddenTag;
        statusActionItem = new ToolStripMenuItem(AppText.Text("menu.completeSetup"), null, (_, _) => HandleStatusAction());
        dockVisibleItem = new ToolStripMenuItem(AppText.Text("menu.showDock"), null, (_, _) => ToggleDockVisible());
        transfersItem = new ToolStripMenuItem(AppText.Text("menu.transfers"));
        textsItem = new ToolStripMenuItem(AppText.Text("menu.recentTexts"));
        clearAllItem = new ToolStripMenuItem(AppText.Text("menu.clearAll"), null, (_, _) => ClearEverything());
        dockVisibleItem.Tag = PanelHiddenTag;
        inputStatusItem = new ToolStripMenuItem(AppText.Text("input.off")) { Enabled = false };
        inputSharingToggleItem = new ToolStripMenuItem(AppText.Text("menu.enableInputSharing"), null, (_, _) => ToggleInputSharing());
        inputSharingItem = new ToolStripMenuItem(AppText.Text("menu.inputSharing"));
        inputSharingItem.DropDownItems.Add(inputSharingToggleItem);
        keyEventHudItem = new ToolStripMenuItem(AppText.Text("menu.keyEventHUD"), null, (_, _) => ToggleKeyEventHud());
        inputSharingItem.DropDownItems.Add(new ToolStripSeparator());
        inputSharingItem.DropDownItems.Add(keyEventHudItem);
        controlDeviceItem = new ToolStripMenuItem(AppText.Text("menu.controlDevice"));
        // 控制设备、按键浮层只在输入共享开着的时候才有意义，关掉就一起收起来。
        inputSharingItem.DropDownItems.Add(controlDeviceItem);
        launchAtLoginItem = new ToolStripMenuItem(AppText.Text("menu.launchAtLogin"), null, (_, _) => ToggleLaunchAtLogin());
        sleepPreventionItem = new ToolStripMenuItem(AppText.Text("menu.preventSystemSleep"));
        sleepPreventionStatusItem = new ToolStripMenuItem(AppText.Text("sleep.statusOff")) { Enabled = false };
        lowBatterySleepPreventionItem = new ToolStripMenuItem(
            AppText.Text("sleep.disableBelow20OnBattery"),
            null,
            (_, _) => ToggleLowBatterySleepPreventionGuard());
        // 防睡眠的整套选项原本挂在左键面板上，面板删掉后就没人再往菜单里放，
        // 控制器和文案都还在，只是入口断了：这里按原样接回来。
        sleepPreventionItem.DropDownItems.Add(sleepPreventionStatusItem);
        sleepPreventionItem.DropDownItems.Add(new ToolStripSeparator());
        AddSleepPreventionOption(SleepPreventionDuration.Disabled, "sleep.doNotDisable");
        AddSleepPreventionOption(SleepPreventionDuration.Forever, "sleep.forever");
        AddSleepPreventionOption(SleepPreventionDuration.OneHour, "sleep.oneHour");
        AddSleepPreventionOption(SleepPreventionDuration.TwoHours, "sleep.twoHours");
        AddSleepPreventionOption(SleepPreventionDuration.FourHours, "sleep.fourHours");
        AddSleepPreventionOption(SleepPreventionDuration.SixHours, "sleep.sixHours");
        AddSleepPreventionOption(SleepPreventionDuration.EightHours, "sleep.eightHours");
        AddSleepPreventionOption(SleepPreventionDuration.TimePlan, "sleep.timePlan");
        sleepPreventionItem.DropDownItems.Add(new ToolStripSeparator());
        sleepPreventionItem.DropDownItems.Add(new ToolStripMenuItem(
            AppText.Text("sleep.editTimePlan"),
            null,
            (_, _) => ShowTimePlan()));
        sleepPreventionItem.DropDownItems.Add(lowBatterySleepPreventionItem);
        configureItem = new ToolStripMenuItem(AppText.Text("menu.configure"), null, (_, _) => ShowConfiguration());
        configureItem.Tag = PanelHiddenTag;
        aboutItem = new ToolStripMenuItem(AppText.Text("menu.about"), null, (_, _) => ShowAbout());
        // 退出只有一个入口，点开再分两条：界面的收放和进程的生死是两件事，
        // 混在一个「退出」里，用户点一次就会被连隧道一起断掉。
        exitUiItem = new ToolStripMenuItem(AppText.Text("menu.exitUi"), null, (_, _) => HideDockTab());
        exitUiItem.Tag = PanelHiddenTag;
        exitFullItem = new ToolStripMenuItem(AppText.Text("menu.exitFull"), null, (_, _) => RequestExit());
        exitFullItem.Tag = PanelHiddenTag;
        exitItem = new ToolStripMenuItem(AppText.Text("menu.exit"));
        exitItem.Tag = PanelHiddenTag;
        exitItem.DropDownItems.Add(exitUiItem);
        exitItem.DropDownItems.Add(new ToolStripSeparator());
        exitItem.DropDownItems.Add(exitFullItem);
        peersItem = new ToolStripMenuItem(AppText.Text("menu.peers"));
        shareConnectionItem = new ToolStripMenuItem(AppText.Text("menu.shareConnection"), null, (_, _) => ShareConnection());
        shareConnectionItem.Tag = PanelHiddenTag;
        importConnectionItem = new ToolStripMenuItem(AppText.Text("menu.importConnection"), null, (_, _) => ImportConnection());
        netCheckItem = new ToolStripMenuItem(AppText.Text("menu.netSelfCheck"), null, async (_, _) => await RunNetSelfCheckAsync(true));
        importConnectionItem.Tag = PanelHiddenTag;
        trayIcon = LoadTrayIcon();
        tailscale = new TailscaleMenuController();
        if (tailscale.HasBackend)
        {
            tailscale.SetAcceptRoutesState(config.AcceptSubnetRoutes);
            tailscale.AcceptRoutesChanged += on =>
            {
                config.AcceptSubnetRoutes = on;
                ConfigStore.Save(config);
            };
        }

        inputCoordinator = new InputSharingCoordinator(config.DeviceId, screenLayoutStore);
        updateController = new WinUpdateController(trayIcon, CloseForUpdate);
        checkForUpdatesItem = new ToolStripMenuItem(AppText.Text("menu.checkForUpdates"), null, (_, _) => updateController.CheckForUpdates());
        trayMenu = BuildMenu();
        // 设备行是绿字，系统默认的蓝底会把绿字压没；只给这些行换淡绿底，别的菜单项照旧。
        trayMenu.Renderer = new PeerRowRenderer();
        // 菜单收起来就放开悬浮条的收起判定，否则它一直停在展开态。
        trayMenu.Closed += (_, _) => dockTab?.SetMenuOpen(false);

        // 窗口可见时系统会渲染这个通知区域图标：右下角有图标，点一下就把面板叫回来。
        notifyIcon = new NotifyIcon
        {
            Icon = trayIcon,
            Text = AppText.Text("app.name"),
            Visible = true,
            ContextMenuStrip = trayMenu
        };
        notifyIcon.MouseUp += OnNotifyIconMouseUp;
        notifyIcon.BalloonTipClicked += (_, _) =>
        {
            // 自检失败的那条提示点了要跳去管理后台批准子网路由，别当成收文件的提示。
            if (netNoticePending)
            {
                netNoticePending = false;
                NetProbe.OpenAdminPage();
                return;
            }

            if (panelOpenPending)
            {
                panelOpenPending = false;
                ShowTrayMenuAtCursor();
                return;
            }

            RevealPendingReceived();
        };

        clipboardMonitor = new ClipboardMonitor();
        ApplyStorageSettings();
        clipboardMonitor.LocalContentChanged += content => Publish(content);
        clipboardMonitor.LocalSkipped += reason => OnUi(() =>
        {
            status = reason;
            UpdateMenu();
        });
        // Deliberately NOT marshaled to the UI thread: input messages originate on the hook
        // thread and its flush timers, and encrypt+send is thread-safe. Hopping through the UI
        // thread would queue realtime mouse moves behind clipboard polls and menu rebuilds.
        inputCoordinator.MessageReady += message => PublishInput(message);
        inputCoordinator.StatusChanged += text => OnUi(() => inputStatusItem.Text = text);
        inputCoordinator.LocalPhysicalInput += () => OnUi(HandleLocalPhysicalMouseActivity);
        // Like input, tunnel traffic is sent straight from the coordinator's worker threads;
        // encrypt+send is thread-safe and must not queue behind UI-thread work.
        portForwardCoordinator.MessageReady += message => PublishTunnel(message);
        portForwardCoordinator.DataReady += PublishTunnelDataAsync;
        fileTransferCoordinator.ChunkReady += PublishFileChunk;
        portForwardCoordinator.StatusChanged += text => OnUi(() =>
        {
            status = text;
            UpdateMenu();
        });
        portForwardCoordinator.StatusesChanged += statuses => OnUi(() => HandleLocalForwardStatuses(statuses));

        // File-transfer chunks are sent straight from the coordinator's lock, like tunnel data;
        // encrypt+send is thread-safe. Status/completion touch the UI, so those hop threads.
        fileTransferCoordinator.Configure(config.DeviceId);
        fileTransferCoordinator.MessageReady += message =>
        {
            Diag.Write($"file tx kind={message.Kind} target='{message.Target}' transfer={message.TransferId}");
            _ = SendEncrypted(message, realtime: true, routedTo: message.Target);
        };
        fileTransferCoordinator.StatusChanged += text => OnUi(() =>
        {
            status = text;
            UpdateMenu();
        });
        fileTransferCoordinator.FilesReceived += (paths, totalBytes) => OnUi(() =>
        {
            deliveredPaths = paths.Where(path => File.Exists(path) || Directory.Exists(path)).ToArray();
            receivePercent = -1;
            RefreshDockSignal();
            if (paths.Count == 1 && paths[0].EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(paths[0]).StartsWith("clipboard-", StringComparison.OrdinalIgnoreCase))
            {
                if (clipboardMonitor.ApplyReceivedImageFile(paths[0]))
                {
                    status = AppText.Text("status.filesReceived");
                    UpdateMenu();
                    return;
                }
            }
            clipboardMonitor.ApplyReceivedFilePaths(paths);
            status = AppText.Text("status.filesReceived");
            UpdateMenu();
            pendingRevealPath = paths.Count > 0 ? paths[0] : null;
            notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"), AppText.Text("status.filesReceivedRevealHint"), ToolTipIcon.Info);
        });
        fileTransferCoordinator.OfferReceived += offer => OnUi(() =>
        {
            var title = FileRowTitle(offer.Files);
            var row = new PendingRowState
            {
                Title = title,
                Detail = $"{FormatBytes(offer.TotalBytes)} · {AppText.Text("transfer.pending")}",
                Direction = "down",
                Percent = 0
            };
            PruneFileRows();
            pendingOffers[offer.TransferId] = row;
            status = AppText.Format("status.filesOffered", FormatBytes(offer.TotalBytes), offer.Files.Count);
            UpdateMenu();
            pendingRevealPath = null;
            notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"), title, ToolTipIcon.Info);
            panelOpenPending = true;
        });
        fileTransferCoordinator.ReceiveProgress += (transferId, percent) => OnUi(() =>
        {
            receivePercent = percent;
            RefreshDockSignal();
            if (!pendingOffers.TryGetValue(transferId, out var row) || row.Completed)
            {
                return;
            }
            row.Percent = percent;
            row.Started = true;
            RefreshTransferProgress(transferId, percent);
        });
        fileTransferCoordinator.SlotFailed += reason => OnUi(() =>
        {
            dockTab.FlashFailure();
            status = AppText.Format("status.fileTransferFailed", reason);
            UpdateMenu();
            notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"), status, ToolTipIcon.Warning);
        });
        fileTransferCoordinator.TransferCompleted += (transferId, paths, totalBytes) => OnUi(() =>
        {
            // 收完即从「文件」栏消失，不占位。
            if (pendingOffers.Remove(transferId))
            {
                UpdateMenu();
            }
        });
        fileTransferCoordinator.OfferWithdrawn += transferId => OnUi(() =>
        {
            if (pendingOffers.Remove(transferId))
            {
                    }
        });
        fileTransferCoordinator.SendProgress += percent => OnUi(() =>
        {
            sendPercent = percent;
            RefreshDockSignal();
        });
        fileTransferCoordinator.OutgoingFinished += transferId => OnUi(() =>
        {
            sendPercent = -1;
            RefreshDockSignal();
            // 对端收完了，本机"已发出"那一行也一起收掉。
            if (pendingOffers.Remove("out-" + transferId))
            {
                UpdateMenu();
            }
        });

        clipboardMonitor.LocalFilesChanged += paths => OnUi(() =>
        {
            Diag.Write($"local files detected count={paths.Count} first={System.IO.Path.GetFileName(paths[0])}");
            if (transport is null)
            {
                RestartTransport();
            }
            if (transport is null)
            {
                return;
            }
            // 文件不再自动同步：复制文件只在本机剪贴板里待着，
            // 要送到别的机器必须显式投送（拖到悬浮条选设备）。
        });

        // Periodically re-broadcasts our own hello (so peers keep our LastSeen fresh even when we
        // have nothing else to send) and prunes any peer we haven't heard from in a while -
        // otherwise a disconnected device's menu entry would linger forever, since nothing else
        // ever removes it. Its screen layout entries are deliberately NOT touched here - see
        // RemoveKnownDevice.
        presenceTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        presenceTimer.Tick += (_, _) =>
        {
            // Keep our own screens registered (covers monitor hot-plug and display
            // rearrangement) before the hello advertises them.
            RegisterLocalScreen();
            SendInputHello();
            PruneStaleDevices();
            tailscale.Refresh();
        };

        sleepPreventionController.Expired += () =>
        {
            config.SleepPreventionDuration = SleepPreventionDuration.Disabled;
            config.SleepPreventionUntil = null;
            ConfigStore.Save(config);
            UpdateMenu();
        };
        sleepPreventionController.Failure += ShowSleepPreventionError;
        sleepPreventionController.StateChanged += UpdateMenu;
        sleepPreventionStatusTimer.Tick += (_, _) => UpdateSleepPreventionStatus();
        sleepPreventionStatusTimer.Start();
        bool savedSleepPreventionExpired;
        try
        {
            sleepPreventionController.SetLowBatteryGuardEnabled(
                config.DisableSleepPreventionBelow20PercentOnBattery);
            savedSleepPreventionExpired = sleepPreventionController.Restore(
                config.SleepPreventionDuration,
                config.SleepPreventionUntil,
                SleepTimePlan.FromStorageValue(config.SleepPreventionTimePlan));
        }
        catch (Exception ex)
        {
            ShowSleepPreventionError(ex);
            savedSleepPreventionExpired = false;
        }
        if (savedSleepPreventionExpired)
        {
            config.SleepPreventionDuration = SleepPreventionDuration.Disabled;
            config.SleepPreventionUntil = null;
            ConfigStore.Save(config);
        }
        UpdateMenu();

        CreateDockTab();
        _ = uiAnchor.Handle;
        ListenForActivate();
        ListenForExit();
        tailscale.StateChanged += () => UpdateMenu();
        // ClipHatch 自己充当 tailscaled 的启动宿主：开机后把后端拉起来，不依赖 IPN。
        tailscale.EnsureBackendNow();
        if (tailscale.HasBackend && config.AcceptSubnetRoutes)
        {
            tailscale.ApplyAcceptRoutes(true);
        }

        tailscale.Refresh();

        clipboardMonitor.Start();
        RegisterLocalScreen();
        inputCoordinator.Start();
        UpdateInputCoordinator();
        RestartTransport();
        presenceTimer.Start();
        if (initialSetupPending)
        {
            Application.Idle += ShowInitialSetupWhenIdle;
        }
    }

    private void ShowInitialSetupWhenIdle(object? sender, EventArgs e)
    {
        Application.Idle -= ShowInitialSetupWhenIdle;
        if (!initialSetupPending)
        {
            return;
        }
        initialSetupPending = false;
        ShowConfiguration(firstRun: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            presenceTimer.Stop();
            presenceTimer.Dispose();
            cursorReportTimer?.Stop();
            cursorReportTimer?.Dispose();
            transport?.Dispose();
            updateController.Dispose();
            fileTransferCoordinator.Dispose();
            portForwardCoordinator.Dispose();
            portForwardForm?.Dispose();
            inputCoordinator.Dispose();
            clipboardMonitor.Dispose();
            notifyIcon.Dispose();
            trayMenu.Dispose();
            trayIcon.Dispose();
            screenLayoutForm?.Dispose();
            timePlanForm?.Dispose();
            sleepPreventionStatusTimer.Stop();
            sleepPreventionStatusTimer.Dispose();
            sleepPreventionController.Dispose();
        }

        base.Dispose(disposing);
    }

    private void PruneStaleDevices()
    {
        var cutoff = DateTimeOffset.UtcNow - PresenceStaleTimeout;
        var staleIds = inputDevices.Values.Where(d => d.LastSeen < cutoff).Select(d => d.Id).ToList();
        if (staleIds.Count == 0)
        {
            return;
        }

        foreach (var staleId in staleIds)
        {
            RemoveKnownDevice(staleId);
        }

        UpdateCursorReporting();
        UpdateMenu();
        UpdateInputCoordinator();
        RefreshScreenLayoutFormIfVisible();
    }

    /// Forgets everything we knew about one peer device's *live presence*: its menu entry and
    /// layout-watch state. Deliberately does NOT touch screenLayoutStore - a device going offline
    /// (whether it quit, restarted, or just dropped its connection momentarily) shouldn't erase the
    /// position the user dragged it to. Screens for offline devices stay in the layout, drawn as
    /// disconnected, until the user explicitly forgets them (see ForgetDevice). The user's chosen
    /// ControlDeviceId is likewise kept: a restarting control device must get control back when it
    /// returns, and (on a server) clearing it here would make hellos broadcast this device as the
    /// controller, permanently reassigning control on every peer. Only ForgetDevice drops it.
    private void RemoveKnownDevice(string staleId)
    {
        inputDevices.Remove(staleId);
        layoutWatchers.Remove(staleId);
    }

    /// Called the moment the last remaining peer disconnects. At that point we know with certainty
    /// every other device we'd been tracking is gone, so we can mark them offline immediately
    /// instead of waiting for the slower staleness sweep (PruneStaleDevices) to notice one-by-one.
    private void ClearAllKnownPeers()
    {
        if (inputDevices.Count == 0)
        {
            return;
        }
        foreach (var staleId in inputDevices.Keys.ToList())
        {
            RemoveKnownDevice(staleId);
        }

        UpdateCursorReporting();
        UpdateMenu();
        UpdateInputCoordinator();
        RefreshScreenLayoutFormIfVisible();
    }

    /// Explicitly and permanently drops a device's saved screens from the shared layout - the only
    /// path that should ever delete layout entries (offline devices are kept, just drawn as
    /// disconnected). Triggered from the layout window's right-click "Forget This Device" menu, and
    /// only offered there for devices that are currently offline.
    private void ForgetDevice(string id)
    {
        if (id == config.DeviceId)
        {
            return;
        }
        RemoveKnownDevice(id);
        if (config.ControlDeviceId == id)
        {
            config.ControlDeviceId = null;
            ConfigStore.Save(config);
            UpdateInputCoordinator();
            SyncInputConfig();
        }
        var changed = screenLayoutStore.Remove(id);
        UpdateMenu();
        if (changed)
        {
            RefreshScreenLayoutFormIfVisible();
        }
        if (config.Mode == SyncMode.Server)
        {
            if (changed)
            {
                BroadcastLayout();
            }
        }
        else
        {
            SendLayoutForgetRequest(id);
        }
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        // 左键面板不再复述 Tailscale 状态：那一整组只在右键菜单里出现。
        tailscale.Menu.Tag = PanelHiddenTag;
        // 排序按"从上往下读一遍就是一次决策"来排：
        // 现在怎么样（状态、谁在线）→ 该不该动手（完成设置/重新连接，只在需要时出现）
        // → 网络本身和它的体检（组网开关、子网路由、自检）
        // → 这串连接怎么给别人 / 怎么从别人那里拿
        // → 眼下要处理的东西（待接收、最近文本、清空）
        // → 这台机器自己的行为（输入共享、防睡眠、开机自启）
        // → 界面与程序本身（悬浮条、设置、关于、更新）→ 退出。
        menu.Items.Add(statusItem);
        menu.Items.Add(peersItem);
        menu.Items.Add(statusActionItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(tailscale.Menu);
        menu.Items.Add(netCheckItem);
        menu.Items.Add(new ToolStripSeparator());
        // 服务端：显示地址端口密码并一键复制；客户端：一键导入这串信息。
        menu.Items.Add(shareConnectionItem);
        menu.Items.Add(importConnectionItem);
        exchangeSeparatorTop = new ToolStripSeparator();
        menu.Items.Add(exchangeSeparatorTop);
        menu.Items.Add(transfersItem);
        menu.Items.Add(textsItem);
        menu.Items.Add(clearAllItem);
        exchangeSeparatorBottom = new ToolStripSeparator();
        menu.Items.Add(exchangeSeparatorBottom);
        menu.Items.Add(inputSharingItem);
        menu.Items.Add(sleepPreventionItem);
        menu.Items.Add(launchAtLoginItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(dockVisibleItem);
        menu.Items.Add(configureItem);
        menu.Items.Add(aboutItem);
        menu.Items.Add(checkForUpdatesItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);
        return menu;
    }

    private void ListenForActivate()
    {
        try
        {
            var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClipHatch.Activate");
            Task.Run(() =>
            {
                while (true)
                {
                    if (!activateEvent.WaitOne())
                    {
                        continue;
                    }

                    uiContext.Post(_ => ClaimDelivered(), null);
                }
            });
        }
        catch
        {
        }
    }

    /// <summary>
    /// 与 --exit 对接：外部只要打开这个事件并置位，就由本实例自己走完整退出流程，
    /// 不依赖有人去点托盘菜单（卸载器、脚本、关机前都能用）。
    /// </summary>
    private void ListenForExit()
    {
        try
        {
            var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClipHatch.Exit");
            Task.Run(() =>
            {
                while (true)
                {
                    if (!exitEvent.WaitOne())
                    {
                        continue;
                    }

                    uiContext.Post(_ => RequestExit(), null);
                }
            });
        }
        catch
        {
        }
    }

    /// <summary>
    /// 「隐藏悬浮条」：只是 Visible=false，实例留着。隐藏是高频、瞬时的动作，
    /// 每次销毁重建会让下一次唤回出现肉眼可见的空档，贴边位置也要重新算一遍。
    /// 真正的重建只在完整退出后重新启动时发生。
    /// </summary>
    private void HideDockTab()
    {
        if (exiting)
        {
            return;
        }

        // 先关菜单：它可能正挂在悬浮条上，宿主藏起来会留下一个不响应的弹出窗。
        if (trayMenu.Visible)
        {
            trayMenu.Close();
        }

        if (dockTab is { Visible: true })
        {
            dockTab.Visible = false;
        }

        // 关掉就要记住"关掉了"，否则菜单里勾着的还是「显示悬浮条」，
        // 用户再点一次反而变成"收起"。
        config.HideDockTab = true;
        ConfigStore.Save(config);

        status = AppText.Text("status.uiClosed");
        UpdateMenu();
    }

    /// <summary>
    /// 完整退出：先把还在进行的工作收干净，再断开连接、停掉隧道、撤掉托盘图标，
    /// 最后才交给 ApplicationContext 结束消息循环。顺序反了就会留下"图标没了但服务还在"的状态。
    /// </summary>
    private void RequestExit()
    {
        if (exiting)
        {
            return;
        }

        exiting = true;
        status = AppText.Text("status.exiting");
        UpdateMenu();

        try
        {
            // 投送走到一半就退出，对端会一直等一个不会到的块，先整体取消。
            fileTransferCoordinator.CancelAll();
            portForwardCoordinator.Stop();
        }
        catch (Exception ex)
        {
            Diag.Write($"exit cancel failed: {ex}");
        }

        // 断开连接，对端立即看到本机下线，不用等 presence 超时。
        StopTransport();

        // 内置后端形态：退出要把隧道一起关掉，否则托盘没了、8787 还在被转发。
        if (tailscale.HasBackend)
        {
            TailscaleMenuController.RequestStopBackend();
        }

        notifyIcon.Visible = false;
        ExitThread();
    }

    /// <summary>
    /// 悬浮条是现在唯一的界面，只在进程启动时建一次；「隐藏悬浮条」不动这个实例。
    /// </summary>
    private void CreateDockTab()
    {
        if (dockTab is not null)
        {
            return;
        }

        dockTab = new DockTabForm();
        // 左键只有一件事：领取。没有待领取时什么也不做，绝不退化成"打开某某"。
        dockTab.Claim += () => ClaimDelivered();
        // 拖到边上：先在指针处列出设备，选定哪台就往哪台投，不再广播给所有人。
        dockTab.Dropped += paths => ShowTransferTargets(paths);
        // 悬浮条右键就地弹托盘菜单：同一套菜单、同一份勾选状态，不另维护一份精简版。
        dockTab.ContextMenuRequested += point => ShowDockMenu(point);
        ApplyDockVisibility();
        tailscale.Anchor = uiAnchor;
    }

    /// <summary>兜底：正常情况下悬浮条在进程启动时就建好了，这里只防止有人把实例清掉。</summary>
    private void EnsureDockTab()
    {
        if (dockTab is null)
        {
            CreateDockTab();
        }
    }

    private void ApplyDockVisibility()
    {
        EnsureDockTab();
        if (dockTab is null)
        {
            return;
        }
        var show = !config.HideDockTab;
        if (show && !dockTab.Visible)
        {
            dockTab.Show();
        }
        else if (!show && dockTab.Visible)
        {
            dockTab.Visible = false;
        }
    }

    private void ToggleDockVisible()
    {
        config.HideDockTab = !config.HideDockTab;
        ConfigStore.Save(config);
        ApplyDockVisibility();
        UpdateMenu();
    }

    /// <summary>悬浮条右键：就地弹托盘菜单，省得为了点一下设置先跑去通知区域找图标。</summary>
    private void ShowDockMenu(Point screenPoint)
    {
        EnsureDockTab();
        if (dockTab is null)
        {
            return;
        }
        if (trayMenu.Visible)
        {
            trayMenu.Close();
            return;
        }
        UpdateMenu();
        dockTab.SetMenuOpen(true);
        try
        {
            trayMenu.Show(dockTab, dockTab.PointToClient(screenPoint));
        }
        catch (ObjectDisposedException)
        {
            dockTab.SetMenuOpen(false);
        }
    }

    // 接收完成后只弹一条提示，用户点这条提示才把资源管理器摆到文件所在目录，
    // 免得每次传文件都被一个系统窗口打断。单文件 /select 高亮，多文件直接开目录
    // （explorer 的 /select 只认一个目标）。
    private void RevealPendingReceived()
    {
        var path = pendingRevealPath;
        pendingRevealPath = null;
        if (path is null)
        {
            return;
        }

        try
        {
            var arguments = File.Exists(path)
                ? "/select,\"" + path + "\""
                : "\"" + (Path.GetDirectoryName(path) ?? path) + "\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", arguments)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // 资源管理器拉不起来不影响接收本身
        }

    }

    private void OnNotifyIconMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button is not (MouseButtons.Left or MouseButtons.Right))
        {
            return;
        }

        // 托盘左键和悬浮条左键做同一件事：领取眼前那一条。右键才弹菜单。
        if (e.Button == MouseButtons.Left)
        {
            ClaimDelivered();
            return;
        }

        UpdateMenu();
        if (!trayMenu.Visible)
        {
            trayMenu.Show(Cursor.Position);
        }
    }

    private static Icon LoadTrayIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "cliphatch.ico");
        return File.Exists(iconPath) ? new Icon(iconPath) : SystemIcons.Application;
    }

    private void ShowAbout()
    {
        using var form = new AboutForm();
        form.ShowDialog();
    }

    private int addressLogCount;

    private void UpdateMenu()
    {
        // 退出进行中就把入口关掉，避免连点两次把一个已经在收尾的进程又拉一遍流程。
        exitItem.Enabled = !exiting;
        exitUiItem.Enabled = !exiting;
        exitFullItem.Enabled = !exiting;
        // 服务器模式下面板要显示的是"别的设备该填的地址"：优先用配置里 Tailscale 网段的 Host。
        NetworkAddress.SetPreferredHost(
            config.Mode == SyncMode.Server && config.Host.StartsWith("100.", StringComparison.Ordinal)
                ? config.Host
                : tailscale.SelfIp);
        if (addressLogCount < 30)
        {
            addressLogCount++;
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cliphatch-address.log"),
                    $"#{addressLogCount} selfIp=[{tailscale.SelfIp}] server=[{NetworkAddress.ServerAddress(config.Port)}] status=[{status}]\r\n");
            }
            catch
            {
            }
        }

        // 服务器地址会变（先内网、Tailscale 起来后才有 100.x）：每轮刷新把旧地址纠正过来。
        if (config.Mode == SyncMode.Server && status.Contains(":" + config.Port, StringComparison.Ordinal))
        {
            try
            {
                var before = status;
                status = System.Text.RegularExpressions.Regex.Replace(
                    status,
                    @"\d{1,3}(?:\.\d{1,3}){3}:" + config.Port,
                    NetworkAddress.ServerAddress(config.Port));
            }
            catch
            {
                // 文本修正失败不影响状态显示。
            }
        }

        var needsSetup = !CanStartTransport(config);
        var statusSymbol = needsSetup ? "⚠" : peerCount > 0 ? "●" : transport is null ? "○" : "◌";
        // 彩色圆点：绿=在线、黄=重试中、红=断开/未就绪。
        statusItem.ForeColor = needsSetup || transport is null
            ? Color.FromArgb(198, 40, 40)
            : peerCount > 0 ? Color.FromArgb(30, 150, 70) : Color.FromArgb(200, 145, 20);
        statusItem.Enabled = true;
        statusItem.Text = $"● {AppText.Format("status.prefix", status)}";
        dockTab?.SetStatus(needsSetup || transport is null ? false : peerCount > 0 ? true : null);
        var tooltip = $"{AppText.Text("app.name")}: {status}";
        notifyIcon.Text = tooltip.Length <= 63 ? tooltip : tooltip[..63];
        dockVisibleItem.Checked = !config.HideDockTab;
        statusActionItem.Visible = needsSetup || transport is null;
        statusActionItem.Text = AppText.Text(needsSetup ? "menu.completeSetup" : "menu.reconnect");

        // 服务端给出可直接复制的连接串，客户端只需要粘一下。
        var isServerMode = config.Mode == SyncMode.Server;
        shareConnectionItem.Visible = isServerMode;
        importConnectionItem.Visible = !isServerMode;
        if (isServerMode)
        {
            shareConnectionItem.Text = AppText.Text(
                DateTime.UtcNow - lastShareAt < TimeSpan.FromSeconds(4)
                    ? "menu.shareConnectionDone"
                    : "menu.shareConnection");
        }
        else
        {
            importConnectionItem.Text = AppText.Text("menu.importConnection");
        }

        inputSharingToggleItem.Checked = config.InputSharingEnabled;
        inputSharingItem.Text = AppText.Text(config.InputSharingEnabled ? "menu.inputSharingOn" : "menu.inputSharing");
        controlDeviceItem.Visible = config.InputSharingEnabled;
        keyEventHudItem.Visible = config.InputSharingEnabled;
        launchAtLoginItem.Checked = IsLaunchAtLoginEnabled();
        foreach (var (duration, item) in sleepPreventionItems)
        {
            item.Checked = sleepPreventionController.Selection == duration;
        }
        lowBatterySleepPreventionItem.Checked = sleepPreventionController.LowBatteryGuardEnabled;
        UpdateSleepPreventionStatus();
        sleepPreventionItem.Text = sleepPreventionController.SuspensionReason switch
        {
            SleepPreventionSuspensionReason.LowBattery => AppText.Text("menu.preventSystemSleepPausedLowBattery"),
            SleepPreventionSuspensionReason.BatteryStatusUnavailable => AppText.Text("menu.preventSystemSleepPausedBatteryUnavailable"),
            null => AppText.Text("menu.preventSystemSleep"),
            _ => throw new InvalidOperationException("Unknown sleep-prevention suspension reason.")
        };
        RefreshControlDeviceMenu();
        RefreshPeersMenu();
        RefreshTransfersMenu();
        RefreshTextsMenu();
        clearAllItem.Visible = history.Count > 0 || pendingOffers.Count > 0;
        var anyExchange = transfersItem.Visible || textsItem.Visible || clearAllItem.Visible;
        if (exchangeSeparatorTop is not null)
        {
            exchangeSeparatorTop.Visible = anyExchange;
        }
        if (exchangeSeparatorBottom is not null)
        {
            exchangeSeparatorBottom.Visible = anyExchange;
        }
    }

    private string deviceListSignature = "";

    /// <summary>
    /// 右键「设备」列表：服务端显示已连上的接收端，客户端显示服务器与其他在线设备。
    /// 只列已连上服务器的设备（心跳在 20 秒内），不做局域网扫描。
    /// </summary>
    private void RefreshPeersMenu()
    {
        var isServer = config.Mode == SyncMode.Server;
        var rows = new List<(string Id, string Name, string Address, string Tag)>();
        if (!isServer)
        {
            rows.Add((config.DeviceId, LocalDeviceName,
                NetworkAddress.LocalLanIPv4Address() ?? "-", AppText.Text("device.localTag")));
        }
        foreach (var device in inputDevices.Values
                     .Where(item => item.Id != config.DeviceId)
                     .OrderBy(item => item.Role == "server" ? 0 : 1)
                     .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var tag = isServer
                ? ""
                : device.Role == "server" ? AppText.Text("device.serverTag") : AppText.Text("device.clientTag");
            rows.Add((device.Id, device.Name ?? AppText.Text("device.unknown"),
                device.Address ?? "-", tag));
        }

        var signature = (isServer ? "S" : "C") + "#" + string.Join("|",
            rows.Select(row => row.Id + ":" + row.Name + ":" + row.Address + ":" + row.Tag));
        if (signature == deviceListSignature)
        {
            return;
        }
        deviceListSignature = signature;

        var count = isServer ? rows.Count : rows.Count;
        peersItem.Text = AppText.Format(isServer ? "menu.receivers" : "menu.services", count);
        peersItem.DropDownItems.Clear();
        if (rows.Count == 0)
        {
            peersItem.DropDownItems.Add(new ToolStripMenuItem(AppText.Text("menu.noOnlineDevice"))
            {
                Enabled = false
            });
            return;
        }

        foreach (var row in rows)
        {
            var label = string.IsNullOrEmpty(row.Tag)
                ? $"●  {row.Name}    {row.Address}"
                : $"●  {row.Name}    {row.Address}    {row.Tag}";
            // 绿色 = 这台在线上、地址能直接用；圆点跟着整行一起绿，不再是个黑点。
            var item = new ToolStripMenuItem(label)
            {
                Tag = row.Address,
                ForeColor = PeerOnlineColor
            };
            item.ToolTipText = $"{row.Name}  {row.Address}";
            // 投送是定向的，菜单里点一台设备就是"发给它"：选完文件立刻发，不再让人手抄地址。
            item.Click += (_, _) => PickAndSend(row.Id, row.Name);
            peersItem.DropDownItems.Add(item);
        }
    }

    private string transfersSignature = "";
    private string textsSignature = "";

    /// <summary>
    /// 待接收与进行中的投送：原先是面板里的一行按钮，现在整体搬进菜单。
    /// 每一条下面挂两个动作（主操作 + 取消），主操作的措辞跟着状态走，避免"点了没反应"。
    /// </summary>
    private void RefreshTransfersMenu()
    {
        var rows = pendingOffers
            .OrderByDescending(pair => pair.Value.CreatedAt)
            .Take(5)
            .Select(pair => pair)
            .ToList();

        var signature = string.Join("|", rows.Select(pair =>
            $"{pair.Key}:{pair.Value.Title}:{pair.Value.Detail}:{pair.Value.Started}:{pair.Value.Paused}:{pair.Value.Completed}"));
        transfersItem.Text = AppText.Format("menu.transfersCount", rows.Count);
        transfersItem.Visible = rows.Count > 0;
        if (signature == transfersSignature)
        {
            return;
        }
        transfersSignature = signature;

        transfersItem.DropDownItems.Clear();
        foreach (var pair in rows)
        {
            var id = pair.Key;
            var row = pair.Value;
            var label = string.IsNullOrWhiteSpace(row.Detail)
                ? row.Title
                : $"{row.Title}    {row.Detail}";
            var item = new ToolStripMenuItem(label) { Tag = id };
            item.ToolTipText = row.Title;
            if (id.StartsWith("out-", StringComparison.Ordinal))
            {
                // 发送出去的那一条不归本机控制：没有"取消发送"的接口，只显示它还在等对端。
                item.DropDownItems.Add(new ToolStripMenuItem(AppText.Text("menu.transferSent"))
                {
                    Enabled = false
                });
            }
            else
            {
                item.DropDownItems.Add(new ToolStripMenuItem(PrimaryActionText(row), null, (_, _) => PrimaryTransferAction(id)));
                item.DropDownItems.Add(new ToolStripMenuItem(AppText.Text("menu.transferCancel"), null, (_, _) => CancelTransfer(id)));
            }
            transfersItem.DropDownItems.Add(item);
        }
    }

    /// <summary>
    /// 接收其实是自动的（AutoAccept 常开），这里的按钮只在"已暂停/中断"时才真正有用；
    /// 未开工的行给一个"开始接收"，兼容旧行为，也不会误导。
    /// </summary>
    private static string PrimaryActionText(PendingRowState row)
    {
        if (row.Completed)
        {
            return AppText.Text("menu.transferDone");
        }
        if (!row.Started)
        {
            return AppText.Text("menu.transferAccept");
        }
        return AppText.Text(row.Paused ? "menu.transferResume" : "menu.transferPause");
    }

    private void PrimaryTransferAction(string transferId)
    {
        if (transferId.StartsWith("out-", StringComparison.Ordinal))
        {
            return;
        }
        if (!pendingOffers.TryGetValue(transferId, out var row) || row.Completed)
        {
            return;
        }

        if (!row.Started)
        {
            AcceptTransfer(transferId);
            return;
        }

        ToggleTransferPause(transferId);
    }

    /// <summary>进度只改那一行的文字，不重建整个下拉，否则每秒几十次的回调会把菜单翻个底朝天。</summary>
    private void RefreshTransferProgress(string transferId, int percent)
    {
        foreach (ToolStripItem item in transfersItem.DropDownItems)
        {
            if (item is not ToolStripMenuItem rowItem || rowItem.Tag as string != transferId)
            {
                continue;
            }
            if (pendingOffers.TryGetValue(transferId, out var row))
            {
                rowItem.Text = $"{row.Title}    接收中 {percent}%";
                if (rowItem.DropDownItems.Count > 0 && rowItem.DropDownItems[0] is ToolStripMenuItem primary)
                {
                    primary.Text = PrimaryActionText(row);
                }
            }
            return;
        }
    }

    /// <summary>最近几条文本：点一下就重新进剪贴板，替代面板里那张"历史文本"列表。</summary>
    private void RefreshTextsMenu()
    {
        var rows = history
            .Where(entry => entry.Content.Kind == "text")
            .Take(5)
            .ToList();
        var signature = string.Join("|", rows.Select(entry => entry.Id.ToString()));
        textsItem.Visible = rows.Count > 0;
        if (signature == textsSignature)
        {
            return;
        }
        textsSignature = signature;

        textsItem.DropDownItems.Clear();
        foreach (var entry in rows)
        {
            var item = new ToolStripMenuItem(
                $"{entry.CreatedAt.ToLocalTime():HH:mm}    {TextPreview(entry.Content.Text)}")
            {
                Tag = entry.Id.ToString(),
                ToolTipText = entry.Content.Text
            };
            item.Click += (_, _) =>
            {
                UseHistoryItem(entry.Id);
                status = AppText.Text("status.textCopied");
                UpdateMenu();
            };
            textsItem.DropDownItems.Add(item);
        }
    }

    private void AcceptTransfer(string transferId)
    {
        if (!pendingOffers.TryGetValue(transferId, out var row) || row.Started)
        {
            return;
        }
        row.Started = true;
        row.Paused = false;
        row.Percent = 1;
        row.Detail = AppText.Text("transfer.receiving");
        fileTransferCoordinator.AcceptOffer(transferId);
        UpdateMenu();
    }

    private void ToggleTransferPause(string transferId)
    {
        if (!pendingOffers.TryGetValue(transferId, out var row) || !row.Started || row.Completed)
        {
            return;
        }
        row.Paused = !row.Paused;
        if (row.Paused)
        {
            fileTransferCoordinator.PauseIncoming(transferId);
            row.Detail = AppText.Text("transfer.paused");
        }
        else
        {
            fileTransferCoordinator.ResumeIncoming(transferId);
            row.Detail = AppText.Text("transfer.receiving");
        }
        UpdateMenu();
    }

    private void CancelTransfer(string transferId)
    {
        if (transferId.StartsWith("out-", StringComparison.Ordinal))
        {
            return;
        }
        fileTransferCoordinator.CancelIncoming(transferId);
        pendingOffers.Remove(transferId);
        UpdateMenu();
    }

    /// <summary>「清空全部」：剪贴板、记录、所有还没接收/进行中的传输，一次做完。</summary>
    private void ClearEverything()
    {
        // 顺序上先撤传输再清列表，避免撤销回调里再往已清空的字典写行。
        fileTransferCoordinator.ClearAllTransfers();
        pendingOffers.Clear();
        history.Clear();
        PruneHistoryThumbnails();
        clipboardMonitor.ClearClipboard();
        status = AppText.Text("status.cleared");
        UpdateMenu();
    }

    /// <summary>在光标处弹菜单：托盘气泡点一下、悬浮条右键，都落到这里。</summary>
    private void ShowTrayMenuAtCursor()
    {
        UpdateMenu();
        if (!trayMenu.Visible)
        {
            trayMenu.Show(Cursor.Position);
        }
    }

    private void UpdateSleepPreventionStatus()
    {
        var paused = sleepPreventionController.SuspensionReason is not null;
        sleepPreventionStatusItem.Text = sleepPreventionController.Selection switch
        {
            SleepPreventionDuration.Disabled => AppText.Text("sleep.statusOff"),
            SleepPreventionDuration.Forever => AppText.Text(
                paused ? "sleep.statusPausedForever" : "sleep.statusForever"),
            SleepPreventionDuration.TimePlan => FormatTimePlanSleepPreventionStatus(paused),
            _ => FormatTimedSleepPreventionStatus(paused)
        };
    }

    private string FormatTimePlanSleepPreventionStatus(bool paused)
    {
        // The battery pause only matters while the plan would otherwise be preventing sleep;
        // outside every planned hour, reporting "Paused" would blame the wrong thing.
        if (sleepPreventionController.TimePlan.IsEmpty)
        {
            return AppText.Text("sleep.statusTimePlanEmpty");
        }
        if (!sleepPreventionController.IsInsideTimePlan)
        {
            return AppText.Text("sleep.statusTimePlanOff");
        }
        return AppText.Text(paused ? "sleep.statusPausedTimePlan" : "sleep.statusTimePlanOn");
    }

    private void ShowTimePlan()
    {
        // Modeless (like the screen layout window) so the schedule can be adjusted while the tray
        // menu keeps reporting live status.
        if (timePlanForm is null || timePlanForm.IsDisposed)
        {
            timePlanForm = new TimePlanForm();
            timePlanForm.PlanChanged += ApplySleepPreventionTimePlan;
            timePlanForm.FormClosed += (_, _) => timePlanForm = null;
        }
        timePlanForm.UpdatePlan(SleepTimePlan.FromStorageValue(config.SleepPreventionTimePlan));
        timePlanForm.Show();
        timePlanForm.Activate();
    }

    private void ApplySleepPreventionTimePlan(SleepTimePlan plan)
    {
        try
        {
            sleepPreventionController.SetTimePlan(plan);
        }
        catch (Exception ex)
        {
            ShowSleepPreventionError(ex);
            return;
        }
        config.SleepPreventionTimePlan = plan.StorageValue;
        ConfigStore.Save(config);
        UpdateMenu();
    }

    private string FormatTimedSleepPreventionStatus(bool paused)
    {
        var expiration = sleepPreventionController.ExpiresAt
            ?? throw new InvalidOperationException("A timed sleep-prevention selection has no expiration.");
        var remainingMinutes = Math.Max(0, (int)Math.Ceiling((expiration - DateTimeOffset.UtcNow).TotalMinutes));
        var hours = remainingMinutes / 60;
        var minutes = remainingMinutes % 60;
        if (hours > 0)
        {
            return AppText.Format(
                paused ? "sleep.statusPausedRemainingHoursMinutes" : "sleep.statusRemainingHoursMinutes",
                hours,
                minutes);
        }
        return AppText.Format(
            paused ? "sleep.statusPausedRemainingMinutes" : "sleep.statusRemainingMinutes",
            minutes);
    }

    private void HandleStatusAction()
    {
        if (!CanStartTransport(config))
        {
            ShowConfiguration(firstRun: true);
            return;
        }
        RestartTransport();
    }

    private void AddSleepPreventionOption(SleepPreventionDuration duration, string textKey)
    {
        var item = new ToolStripMenuItem(AppText.Text(textKey), null, (_, _) => SetSleepPrevention(duration));
        sleepPreventionItems[duration] = item;
        sleepPreventionItem.DropDownItems.Add(item);
    }

    private void SetSleepPrevention(SleepPreventionDuration duration)
    {
        DateTimeOffset? expiration;
        try
        {
            expiration = sleepPreventionController.Select(duration);
        }
        catch (Exception ex)
        {
            ShowSleepPreventionError(ex);
            return;
        }
        config.SleepPreventionDuration = duration;
        config.SleepPreventionUntil = expiration;
        ConfigStore.Save(config);
        UpdateMenu();

        // Choosing Time Plan with an empty schedule prevents nothing, so surface the editor rather
        // than leaving the user with a selected mode that silently does nothing.
        if (duration == SleepPreventionDuration.TimePlan
            && SleepTimePlan.FromStorageValue(config.SleepPreventionTimePlan).IsEmpty)
        {
            ShowTimePlan();
        }
    }

    private void ToggleLowBatterySleepPreventionGuard()
    {
        var enabled = !sleepPreventionController.LowBatteryGuardEnabled;
        try
        {
            sleepPreventionController.SetLowBatteryGuardEnabled(enabled);
        }
        catch (Exception ex)
        {
            ShowSleepPreventionError(ex);
            return;
        }
        config.DisableSleepPreventionBelow20PercentOnBattery = enabled;
        ConfigStore.Save(config);
        UpdateMenu();
    }

    private void ShowSleepPreventionError(Exception error)
    {
        System.Diagnostics.Trace.WriteLine($"System sleep prevention failed: {error}");
        MessageBox.Show(
            AppText.Format("sleep.errorMessage", error.Message),
            AppText.Text("sleep.errorTitle"),
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
        UpdateMenu();
    }

    /// One entry per online peer: files go to exactly the device the user picks, never to every
    /// peer at once. The parent item is grayed out while the clipboard holds no sendable files,
    /// and names the copied file otherwise.
    /// 自己这台在别的机器上显示成什么名字。没自定义就退回计算机名。
    private string LocalDeviceName => string.IsNullOrWhiteSpace(config.DeviceName)
        ? Environment.MachineName
        : config.DeviceName.Trim();

    private string EffectiveControlDeviceId => string.IsNullOrWhiteSpace(config.ControlDeviceId)
        ? config.DeviceId
        : config.ControlDeviceId!;

    private InputDeviceMenuDevice LocalInputDevice => new()
    {
        Id = config.DeviceId,
        Name = LocalDeviceName,
        Address = NetworkAddress.LocalLanIPv4Address(),
        Role = config.Mode == SyncMode.Server ? "server" : "client",
        InputEnabled = config.InputSharingEnabled,
        LastSeen = DateTimeOffset.UtcNow
    };

    private string? controlDeviceSignature;

    private void RefreshControlDeviceMenu()
    {
        var selectedId = EffectiveControlDeviceId;
        var devices = new List<InputDeviceMenuDevice> { LocalInputDevice };
        devices.AddRange(inputDevices.Values
            .Where(item => item.Id != config.DeviceId)
            .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase));

        if (!devices.Any(item => item.Id == selectedId))
        {
            devices.Add(new InputDeviceMenuDevice
            {
                Id = selectedId,
                Name = AppText.Text("device.unknown"),
                InputEnabled = null,
                LastSeen = DateTimeOffset.MinValue
            });
        }

        var signature = selectedId + "#" + config.ControlDeviceAuto + "#"
            + string.Join("|", devices.Select(device => device.Id + ":" + device.Title));
        if (signature == controlDeviceSignature)
        {
            return;
        }
        controlDeviceSignature = signature;
        controlDeviceItem.DropDownItems.Clear();

        var selectedTitle = devices.FirstOrDefault(item => item.Id == selectedId)?.Title ?? AppText.Text("device.unknown");
        var autoTitle = AppText.Format("menu.controlDeviceAuto", selectedTitle);
        controlDeviceItem.Text = AppText.Format(
            "menu.controlDeviceWithTitle",
            config.ControlDeviceAuto ? autoTitle : selectedTitle);

        var autoItem = new ToolStripMenuItem(autoTitle)
        {
            Checked = config.ControlDeviceAuto
        };
        autoItem.Click += (_, _) => SetAutoControlDevice();
        controlDeviceItem.DropDownItems.Add(autoItem);
        controlDeviceItem.DropDownItems.Add(new ToolStripSeparator());

        foreach (var device in devices)
        {
            var item = new ToolStripMenuItem(device.Title)
            {
                Checked = !config.ControlDeviceAuto && device.Id == selectedId,
                Tag = device.Id
            };
            item.Click += (_, _) => SetControlDevice(device.Id);
            controlDeviceItem.DropDownItems.Add(item);
        }
    }

    private void RememberInputDevice(InputMessage message)
    {
        if (message.Origin == config.DeviceId)
        {
            return;
        }

        // Whether this device was offline a moment ago - its first message back (of any kind, not
        // necessarily one carrying Screens) is what should flip its layout rect from "disconnected"
        // back to normal, even when Merge below finds nothing to actually change.
        var wasOffline = !inputDevices.TryGetValue(message.Origin, out var existing);
        var newInputEnabled = message.Enabled ?? existing?.InputEnabled;
        var inputEnabledChanged = newInputEnabled != existing?.InputEnabled;
        var newName = message.DeviceName ?? existing?.Name;
        var newAddress = message.DeviceAddress ?? existing?.Address;
        // The name/address can resolve on a later message (e.g. a nameless message arrives first,
        // then a hello): the Port Forward dialog needs to swap "Offline Device" for the real name.
        var identityChanged = newName != existing?.Name || newAddress != existing?.Address;
        inputDevices[message.Origin] = new InputDeviceMenuDevice
        {
            Id = message.Origin,
            Name = newName,
            Address = newAddress,
            Role = message.Role ?? existing?.Role,
            InputEnabled = newInputEnabled,
            LastSeen = DateTimeOffset.UtcNow
        };

        var layoutChanged = message.Screens is { } screens && screenLayoutStore.Merge(message.Origin, screens);
        if (layoutChanged && config.Mode == SyncMode.Server)
        {
            BroadcastLayout();
        }
        if (layoutChanged || wasOffline || inputEnabledChanged || identityChanged)
        {
            RefreshScreenLayoutFormIfVisible();
            // The coordinator only sees peers through the enabled/name snapshots passed via
            // Update(). Without this, a peer that restarts (dropped from inputDevices, then
            // hellos back in) never re-enters those snapshots and the controller sits in
            // "waiting for peer screen" until some unrelated event refreshes the coordinator.
            // UpdateInputCoordinator() also runs the signature-gated Port Forward dialog refresh.
            UpdateInputCoordinator();
        }

        UpdateMenu();
    }

    /// Devices currently known to be connected - the local machine plus every peer we're actively
    /// hearing from. Anything in the shared screen layout that isn't in this set is a remembered
    /// device that's offline right now (quit, restarted, or just dropped), not one we've forgotten.
    private HashSet<string> OnlineDeviceIds()
    {
        var ids = new HashSet<string>(inputDevices.Keys) { config.DeviceId };
        return ids;
    }

    private Dictionary<string, bool> DeviceEnabledMap()
    {
        var map = new Dictionary<string, bool> { [config.DeviceId] = config.InputSharingEnabled };
        foreach (var device in inputDevices.Values)
        {
            if (device.InputEnabled is { } enabled)
            {
                map[device.Id] = enabled;
            }
        }
        return map;
    }

    private Dictionary<string, string> DeviceDisplayNames()
    {
        var names = new Dictionary<string, string> { [config.DeviceId] = LocalDeviceName };
        foreach (var device in inputDevices.Values)
        {
            names[device.Id] = device.BaseTitle;
        }
        return names;
    }

    private void RegisterLocalScreen()
    {
        if (screenLayoutStore.Merge(config.DeviceId, InputSharingCoordinator.CurrentScreens()))
        {
            RefreshScreenLayoutFormIfVisible();
            if (config.Mode == SyncMode.Server)
            {
                BroadcastLayout();
            }
        }
    }

    private void ShowScreenLayout()
    {
        RegisterLocalScreen();
        var form = EnsureScreenLayoutForm();
        form.UpdateLayout(screenLayoutStore.Snapshot(), config.DeviceId, DeviceDisplayNames(), OnlineDeviceIds(), DeviceEnabledMap());
        if (!form.Visible)
        {
            form.Show();
        }
        form.Activate();

        isLocalLayoutWindowOpen = true;
        BroadcastLayoutWatch(enabled: true);
        UpdateCursorReporting();
    }

    private ScreenLayoutForm EnsureScreenLayoutForm()
    {
        if (screenLayoutForm is null || screenLayoutForm.IsDisposed)
        {
            screenLayoutForm = new ScreenLayoutForm();
            screenLayoutForm.LayoutChanged += entries => ApplyLocalLayoutChange(entries);
            screenLayoutForm.FormClosed += (_, _) => HandleScreenLayoutFormClosed();
            screenLayoutForm.ForgetDevice += id => ForgetDevice(id);
        }
        return screenLayoutForm;
    }

    /// <summary>
    /// 更新器替换文件前要求本进程让位。这里必须走完整退出，不能直接 ExitThread：
    /// 否则隧道还占着 8787、未完成的投送没人收尾，装完新版就是一个"图标没了但服务还在"的状态。
    /// </summary>
    private void CloseForUpdate()
    {
        if (SynchronizationContext.Current == uiContext)
        {
            RequestExit();
            return;
        }

        uiContext.Send(_ => RequestExit(), null);
    }

    private void HandleScreenLayoutFormClosed()
    {
        isLocalLayoutWindowOpen = false;
        BroadcastLayoutWatch(enabled: false);
        UpdateCursorReporting();
    }

    private void RefreshScreenLayoutFormIfVisible()
    {
        if (screenLayoutForm is { IsDisposed: false, Visible: true })
        {
            screenLayoutForm.UpdateLayout(screenLayoutStore.Snapshot(), config.DeviceId, DeviceDisplayNames(), OnlineDeviceIds(), DeviceEnabledMap());
        }
    }

    private void ApplyLocalLayoutChange(List<ScreenLayoutEntry> entries)
    {
        // Apply to our own persisted copy immediately, regardless of role - a client shouldn't
        // depend on the server's round-trip broadcast landing before the app might quit to have
        // its own drag survive a restart. The server request below still propagates the change to
        // the server's canonical table and other peers.
        screenLayoutStore.ApplyPositionUpdates(entries);
        if (config.Mode == SyncMode.Server)
        {
            BroadcastLayout();
        }
        else
        {
            SendLayoutRequest(entries);
        }
        UpdateInputCoordinator();
    }

    private void BroadcastLayout()
    {
        if (transport is null)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "layout",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            Layout = screenLayoutStore.Snapshot(),
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void SendLayoutRequest(List<ScreenLayoutEntry> entries)
    {
        if (transport is null)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "layout",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            Layout = entries,
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    /// Asks the server (the canonical layout owner) to drop a device's screens. Only meaningful
    /// when we're a client - the server applies it locally and rebroadcasts the resulting layout.
    private void SendLayoutForgetRequest(string forgottenId)
    {
        if (transport is null)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Target = forgottenId,
            Kind = "layoutForget",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleLayoutForgetMessage(InputMessage message)
    {
        if (config.Mode != SyncMode.Server || message.Target is not { } target)
        {
            return;
        }
        inputDevices.Remove(target);
        layoutWatchers.Remove(target);
        if (screenLayoutStore.Remove(target))
        {
            BroadcastLayout();
        }
        UpdateMenu();
        RefreshScreenLayoutFormIfVisible();
    }

    /// The device choices offered by the Port Forward dialog: this machine first, then every
    /// online peer, then any offline device still referenced by an existing rule (so its rows
    /// stay editable instead of silently losing their selection).
    private List<PortForwardForm.DeviceOption> PortForwardDeviceOptions()
    {
        var options = new List<PortForwardForm.DeviceOption>
        {
            new(config.DeviceId, LocalInputDevice.BaseTitle)
        };
        options.AddRange(inputDevices.Values
            .Where(device => device.Id != config.DeviceId)
            .OrderBy(device => device.BaseTitle, StringComparer.CurrentCultureIgnoreCase)
            .Select(device => new PortForwardForm.DeviceOption(device.Id, device.BaseTitle)));

        var knownIds = options.Select(option => option.Id).ToHashSet();
        foreach (var rule in portForwardStore.Snapshot())
        {
            foreach (var referencedId in new[] { rule.InDeviceId, rule.OutDeviceId })
            {
                if (!string.IsNullOrEmpty(referencedId) && knownIds.Add(referencedId))
                {
                    var shortId = referencedId.Length > 8 ? referencedId[..8] : referencedId;
                    options.Add(new PortForwardForm.DeviceOption(referencedId, $"{AppText.Text("forward.offlineDevice")} ({shortId})"));
                }
            }
        }
        return options;
    }

    private static string PortForwardDeviceSignature(List<PortForwardForm.DeviceOption> options)
    {
        return string.Join("|", options.Select(option => $"{option.Id}:{option.Title}"));
    }

    private void ShowPortForward()
    {
        // Modeless (like the screen layout window) so live status can be pushed while it stays open;
        // rebuilt each open so its rows reflect the current rule table and device list.
        portForwardForm?.Dispose();
        var options = PortForwardDeviceOptions();
        portForwardFormDeviceSignature = PortForwardDeviceSignature(options);
        portForwardForm = new PortForwardForm(portForwardStore.Snapshot(), options);
        portForwardForm.RulesApplied += ApplyPortForwardRules;
        portForwardForm.FormClosed += (_, _) => portForwardForm = null;
        portForwardForm.UpdateStatuses(PortForwardDisplayStatuses());
        portForwardForm.Show();
        portForwardForm.Activate();
    }

    private void ApplyPortForwardRules(List<PortForwardRule> rules)
    {
        // Apply locally right away (mirroring layout edits), then let the server's canonical copy
        // propagate: a server broadcasts the accepted table, a client sends a change request.
        portForwardStore.ApplySnapshot(rules);
        PruneForwardStatuses();
        SendForwards();
        UpdatePortForwardCoordinator();
        RefreshPortForwardFormIfVisible();
    }

    private void HandleLocalForwardStatuses(List<PortForwardStatus> statuses)
    {
        localForwardStatuses.Clear();
        foreach (var s in statuses)
        {
            localForwardStatuses[s.Id] = s;
        }
        SendForwardStatuses();
        RefreshPortForwardFormIfVisible();
    }

    /// Broadcasts this device's own listen state so peers can show accurate status lights for rules
    /// that listen here. Only this device's local statuses are sent; each device reports its own.
    private void SendForwardStatuses()
    {
        if (transport is null || peerCount == 0)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "forwardStatus",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            ForwardStatuses = localForwardStatuses.Values.ToList(),
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleForwardStatusMessage(InputMessage message)
    {
        if (message.ForwardStatuses is not { } statuses)
        {
            return;
        }
        foreach (var s in statuses)
        {
            remoteForwardStatuses[s.Id] = s;
        }
        RefreshPortForwardFormIfVisible();
    }

    /// Drops status entries for rules no longer in the table, keeping the two status maps bounded.
    private void PruneForwardStatuses()
    {
        var liveIds = portForwardStore.Snapshot().Select(rule => rule.Id).ToHashSet();
        foreach (var id in localForwardStatuses.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            localForwardStatuses.Remove(id);
        }
        foreach (var id in remoteForwardStatuses.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            remoteForwardStatuses.Remove(id);
        }
    }

    /// Computes the status light + hover tooltip for every rule, merging this device's own listen
    /// state with peer reports and gating by the rule's enabled flag and its In device's presence.
    private Dictionary<string, PortForwardForm.RuleStatus> PortForwardDisplayStatuses()
    {
        var online = OnlineDeviceIds();
        var result = new Dictionary<string, PortForwardForm.RuleStatus>();
        foreach (var rule in portForwardStore.Snapshot())
        {
            result[rule.Id] = DisplayStatus(rule, online);
        }
        return result;
    }

    private PortForwardForm.RuleStatus DisplayStatus(PortForwardRule rule, HashSet<string> online)
    {
        if (!rule.Enabled)
        {
            return new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Gray, AppText.Text("forward.statusDisabled"));
        }
        // A forward only works when both ends are reachable: the In device has to be up to listen,
        // and the Out device has to be up to receive. A peer (not us) is offline when it isn't in
        // the online set. Gray out either way so a quit/offline peer stops reading as healthy.
        if (rule.InDeviceId != config.DeviceId && !online.Contains(rule.InDeviceId))
        {
            return new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Gray, AppText.Text("forward.statusOffline"));
        }
        if (rule.OutDeviceId != config.DeviceId && !online.Contains(rule.OutDeviceId))
        {
            return new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Gray, AppText.Text("forward.statusOutOffline"));
        }
        var status = rule.InDeviceId == config.DeviceId
            ? localForwardStatuses.GetValueOrDefault(rule.Id)
            : remoteForwardStatuses.GetValueOrDefault(rule.Id);
        if (status is null)
        {
            return new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Gray, AppText.Text("forward.statusStarting"));
        }
        return status.Ok
            ? new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Green, AppText.Format("forward.statusListening", rule.InPort))
            : new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Red, AppText.Format("forward.statusFailed", status.Reason ?? ""));
    }

    /// Refreshes the open dialog after a presence or status change: rebuilds the rows only when the
    /// device options changed (a peer went offline/online, or its name resolved), otherwise just
    /// recolors the status lights so in-progress edits survive.
    private void RefreshPortForwardFormIfVisible()
    {
        if (portForwardForm is not { IsDisposed: false, Visible: true })
        {
            return;
        }
        var options = PortForwardDeviceOptions();
        var signature = PortForwardDeviceSignature(options);
        if (signature != portForwardFormDeviceSignature)
        {
            portForwardFormDeviceSignature = signature;
            portForwardForm.SetRules(portForwardStore.Snapshot(), options, PortForwardDisplayStatuses());
        }
        else
        {
            portForwardForm.UpdateStatuses(PortForwardDisplayStatuses());
        }
    }

    private void SendForwards()
    {
        if (transport is null)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "forwards",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            Forwards = portForwardStore.Snapshot(),
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleForwardsMessage(InputMessage message)
    {
        if (message.Forwards is not { } forwards)
        {
            return;
        }
        if (config.Mode == SyncMode.Server)
        {
            if (message.Role != "client")
            {
                return;
            }
            portForwardStore.ApplySnapshot(forwards);
            SendForwards();
        }
        else
        {
            if (message.Role != "server")
            {
                return;
            }
            portForwardStore.ApplySnapshot(forwards);
        }
        PruneForwardStatuses();
        UpdatePortForwardCoordinator();
        // A peer changed the shared table - rebuild the dialog's rows (a new/removed rule), not just
        // the status lights.
        RefreshPortForwardFormRowsIfVisible();
    }

    /// Forces a full rows rebuild from the current (possibly peer-updated) rule table, if the dialog
    /// is open - used when the rule set itself changed rather than just presence.
    private void RefreshPortForwardFormRowsIfVisible()
    {
        if (portForwardForm is { IsDisposed: false, Visible: true })
        {
            var options = PortForwardDeviceOptions();
            portForwardFormDeviceSignature = PortForwardDeviceSignature(options);
            portForwardForm.SetRules(portForwardStore.Snapshot(), options, PortForwardDisplayStatuses());
        }
    }

    private void UpdatePortForwardCoordinator()
    {
        portForwardCoordinator.Update(
            config.DeviceId,
            portForwardStore.Snapshot(),
            transport is not null,
            new HashSet<string>(inputDevices.Keys));
        // Presence and transport changes flow through here; refresh the dialog's lights so remote
        // rules flip to "offline"/back live.
        RefreshPortForwardFormIfVisible();
    }

    private void PublishTunnel(TunnelMessage message)
    {
        _ = SendEncrypted(message, realtime: true, routedTo: message.Target);
    }

    /// Puts one forwarded TCP chunk on the wire as a binary TunnelFrame - no base64, no JSON and
    /// no UTF-8 round trip, unlike the envelope path every other message takes.
    private async Task PublishTunnelDataAsync(string connectionId, string target, byte[] payload)
    {
        byte[] frame;
        try
        {
            frame = TunnelFrame.Encode(connectionId, config.DeviceId, target, payload, config.Password, config.EncryptTransport);
        }
        catch
        {
            OnUi(() =>
            {
                status = AppText.Text("status.encryptionFailed");
                UpdateMenu();
            });
            return;
        }

        if (frame.Length > ClipboardLimits.MaxWebSocketMessageBytes)
        {
            OnUi(() =>
            {
                status = AppText.Text("status.clipboardPayloadTooLarge");
                UpdateMenu();
            });
            return;
        }

        var active = transport;
        if (active is not null)
        {
            // Awaited, not fire-and-forget: completing only once the frame reaches the transport
            // is what paces the tunnel's reader.
            await active.SendBinaryAsync(frame, target).ConfigureAwait(false);
        }
    }

    /// A binary frame is always a port-forward "data" chunk. Awaited by the transport's receive
    /// loop, so blocking on a full tunnel queue back-pressures the connection.
    private async Task HandleBinaryFrameAsync(byte[] frame)
    {
        // A binary frame is either a port-forward "data" chunk (TunnelFrame) or a large
        // clipboard/file payload (BulkFrame); the first wire byte says which.
        if (BulkFrame.IsBulkFrame(frame))
        {
            HandleBulkFrame(frame);
            return;
        }

        TunnelFrame.Decoded decoded;
        try
        {
            decoded = TunnelFrame.Decode(frame, config.Password);
        }
        catch
        {
            // Wrong password, tampering, or a malformed frame: drop it silently, exactly as the
            // envelope path does for a payload it cannot authenticate.
            return;
        }

        if (decoded.Origin == config.DeviceId || decoded.Target != config.DeviceId)
        {
            return;
        }
        await portForwardCoordinator.HandleDataAsync(decoded.ConnectionId, decoded.Payload).ConfigureAwait(false);
    }

    private void HandleBulkFrame(byte[] frame)
    {
        BulkFrame.Decoded decoded;
        try
        {
            decoded = BulkFrame.Decode(frame, config.Password);
        }
        catch
        {
            return;
        }
        // A clipboard image is a broadcast (empty target); a file chunk is addressed to us.
        if (decoded.Origin == config.DeviceId
            || (decoded.Target.Length != 0 && decoded.Target != config.DeviceId))
        {
            return;
        }

        switch (decoded.Kind)
        {
            case BulkFrame.Kind.ClipboardImage:
            {
                if (decoded.Target.Length != 0)
                {
                    return;
                }
                SyncMessage? meta;
                try
                {
                    meta = JsonSerializer.Deserialize<SyncMessage>(decoded.Meta, MessageJsonOptions);
                }
                catch
                {
                    return;
                }
                if (meta?.Image is not { } metaImage)
                {
                    return;
                }
                // Rebuild the payload the existing clipboard path expects: the metadata's image
                // with its emptied DataBase64 refilled from the raw frame bytes.
                metaImage.DataBase64 = Convert.ToBase64String(decoded.Payload);
                OnUi(() =>
                {
                    var content = ClipboardContent.FromMessage(meta);
                    if (content is not null && clipboardMonitor.ApplyContent(content))
                    {
                        AddHistory(content);
                    }
                });
                break;
            }
            case BulkFrame.Kind.FileChunk:
            {
                FileTransferMessage? meta;
                try
                {
                    meta = JsonSerializer.Deserialize<FileTransferMessage>(decoded.Meta, MessageJsonOptions);
                }
                catch
                {
                    return;
                }
                if (meta is not null)
                {
                    fileTransferCoordinator.HandleChunk(meta, decoded.Payload);
                }
                break;
            }
        }
    }

    private void HandleTunnelMessage(byte[] plaintext)
    {
        TunnelMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<TunnelMessage>(plaintext, MessageJsonOptions);
        }
        catch
        {
            return;
        }

        if (message?.Type != "tunnel" || message.Origin == config.DeviceId || message.Target != config.DeviceId)
        {
            return;
        }
        portForwardCoordinator.Handle(message);
    }

    private void HandleFileMessage(byte[] plaintext)
    {
        FileTransferMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<FileTransferMessage>(plaintext, MessageJsonOptions);
        }
        catch
        {
            return;
        }

        if (message?.Type != "file" || message.Origin == config.DeviceId)
        {
            Diag.Write($"file drop: type/origin filter origin={message?.Origin} self={config.DeviceId}");
            return;
        }

        // 文件 offer 走广播（Target 为空）；accept/chunk/ack 才是点对点，必须核对自己是不是目标。
        if (!string.IsNullOrEmpty(message.Target) && message.Target != config.DeviceId)
        {
            Diag.Write($"file drop: target mismatch target={message.Target} self={config.DeviceId} kind={message.Kind}");
            return;
        }
        Diag.Write($"file rx kind={message.Kind} origin={message.Origin} target='{message.Target}' transfer={message.TransferId} files={message.Files?.Count ?? 0}");
        fileTransferCoordinator.Handle(message);
    }

    /// Lets every peer know whether this device is (or isn't) watching the shared layout, so peers
    /// with their own window closed still start reporting their live cursor position - otherwise
    /// only whichever device already has its window open would ever show up moving.
    private void BroadcastLayoutWatch(bool enabled)
    {
        if (transport is null || peerCount == 0)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "layoutWatch",
            Enabled = enabled,
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleLayoutWatchMessage(InputMessage message)
    {
        if (message.Enabled == true)
        {
            layoutWatchers.Add(message.Origin);
        }
        else
        {
            layoutWatchers.Remove(message.Origin);
        }
        UpdateCursorReporting();
    }

    /// Starts or stops the periodic local-cursor report: active whenever this device's own layout
    /// window is open, or at least one peer has told us (via `layoutWatch`) that theirs is.
    private void UpdateCursorReporting()
    {
        var shouldReport = isLocalLayoutWindowOpen || layoutWatchers.Count > 0;
        if (!shouldReport)
        {
            cursorReportTimer?.Stop();
            cursorReportTimer?.Dispose();
            cursorReportTimer = null;
            return;
        }

        if (cursorReportTimer is not null)
        {
            return;
        }
        cursorReportTimer = new System.Windows.Forms.Timer { Interval = CursorReportIntervalMs };
        cursorReportTimer.Tick += (_, _) => ReportLocalCursor();
        cursorReportTimer.Start();
        ReportLocalCursor();
    }

    private void ReportLocalCursor()
    {
        var report = InputSharingCoordinator.CurrentLocalCursorReport(config.DeviceId, screenLayoutStore.Snapshot());
        if (isLocalLayoutWindowOpen && screenLayoutForm is { IsDisposed: false } form)
        {
            form.SetLocalCursor(report?.ScreenId, report?.NormalizedX, report?.NormalizedY);
        }
        if (report is { } value)
        {
            BroadcastCursorPosition(value.ScreenId, value.NormalizedX, value.NormalizedY);
        }
    }

    private void BroadcastCursorPosition(string screenId, double normalizedX, double normalizedY)
    {
        if (transport is null || peerCount == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var movedEnough =
            lastCursorBroadcastScreenId != screenId ||
            Math.Abs(normalizedX - lastCursorBroadcastX) >= CursorBroadcastMinDelta ||
            Math.Abs(normalizedY - lastCursorBroadcastY) >= CursorBroadcastMinDelta;

        if (!movedEnough || now - lastCursorBroadcastAt < CursorBroadcastInterval)
        {
            return;
        }

        lastCursorBroadcastAt = now;
        lastCursorBroadcastScreenId = screenId;
        lastCursorBroadcastX = normalizedX;
        lastCursorBroadcastY = normalizedY;

        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "cursor",
            Cursor = new InputCursorPayload { ScreenId = screenId, NormalizedX = normalizedX, NormalizedY = normalizedY },
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleCursorMessage(InputMessage message)
    {
        if (message.Cursor is not { } cursor || screenLayoutForm is not { IsDisposed: false, Visible: true } form)
        {
            return;
        }
        form.UpdateRemoteCursor(message.Origin, cursor.ScreenId, cursor.NormalizedX, cursor.NormalizedY);
    }

    private void HandleLayoutMessage(InputMessage message)
    {
        if (message.Layout is not { } layout)
        {
            return;
        }

        if (config.Mode == SyncMode.Server)
        {
            if (message.Role != "client")
            {
                return;
            }
            screenLayoutStore.ApplyPositionUpdates(layout);
            BroadcastLayout();
        }
        else
        {
            if (message.Role != "server")
            {
                return;
            }
            screenLayoutStore.ApplySnapshot(layout);
        }

        RefreshScreenLayoutFormIfVisible();
        UpdateInputCoordinator();
    }

    /// <summary>Session-only debug toggle: the HUD shows every keystroke, so it never survives a relaunch.</summary>
    private void ToggleKeyEventHud()
    {
        if (keyEventHud is not null)
        {
            inputCoordinator.KeyEvent -= OnKeyEventForHud;
            keyEventHud.Close();
            keyEventHud.Dispose();
            keyEventHud = null;
            keyEventHudItem.Checked = false;
            System.Diagnostics.Trace.WriteLine("Key event HUD disabled");
            return;
        }
        keyEventHud = new KeyEventHudForm();
        keyEventHud.Show();
        inputCoordinator.KeyEvent += OnKeyEventForHud;
        keyEventHudItem.Checked = true;
        System.Diagnostics.Trace.WriteLine("Key event HUD enabled");
    }

    private void OnKeyEventForHud(KeyHudDirection direction, string detail) =>
        OnUi(() => keyEventHud?.Record(direction, detail));

    private void ToggleInputSharing()
    {
        config.InputSharingEnabled = !config.InputSharingEnabled;
        ConfigStore.Save(config);
        // 关掉输入共享时按键浮层留在屏幕上没有意义，顺手收干净。
        if (!config.InputSharingEnabled && keyEventHud is not null)
        {
            ToggleKeyEventHud();
        }
        UpdateInputCoordinator(sendHello: true);
        RefreshScreenLayoutFormIfVisible();
        UpdateMenu();
    }

    private void SetControlDevice(string controlDeviceId)
    {
        config.ControlDeviceAuto = false;
        config.ControlDeviceId = controlDeviceId;
        ConfigStore.Save(config);
        System.Diagnostics.Trace.WriteLine($"Control device set manually: {controlDeviceId[..Math.Min(8, controlDeviceId.Length)]}");
        UpdateInputCoordinator();
        SyncInputConfig();
    }

    private void SetAutoControlDevice()
    {
        // Selecting Auto from this device is an explicit local interaction. Make it the first
        // election rather than requiring another physical mouse event after the tray click.
        config.ControlDeviceAuto = true;
        config.ControlDeviceId = config.DeviceId;
        ConfigStore.Save(config);
        System.Diagnostics.Trace.WriteLine("Control device set to Auto; local mouse is the initial controller.");
        UpdateInputCoordinator();
        SyncInputConfig();
    }

    /// <summary>服务端一键复制：cliphatch://主机:端口?pwd=密码，粘到另一台机器即可。</summary>
    private void ShareConnection()
    {
        var code = ConnectionCode.Encode(NetworkAddress.HostAddress(), config.Port, config.Password);
        if (code.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(code);
        }
        catch
        {
            return;
        }

        lastShareAt = DateTime.UtcNow;
        UpdateMenu();
    }

    /// <summary>客户端一键导入：从剪贴板或手粘的串里取出主机、端口、密码并立刻重连。</summary>
    private void ImportConnection()
    {
        string? clipboardText = null;
        try
        {
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (ConnectionCode.TryParse(text, out _, out _, out var pastedPassword) && pastedPassword.Length > 0)
                {
                    clipboardText = text;
                }
            }
        }
        catch
        {
        }

        using var form = new ImportForm(clipboardText);
        if (form.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        var nextConfig = config.Clone();
        nextConfig.Mode = SyncMode.Client;
        nextConfig.Host = form.Host;
        nextConfig.Port = form.Port;
        nextConfig.Password = form.Password;
        nextConfig.Normalize();

        config = nextConfig;
        ConfigStore.Save(config);
        ApplyStorageSettings();
        pendingInputConfigSync = true;
        RestartTransport();
        UpdateMenu();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return $"{bytes / 1024d / 1024d / 1024d:0.#} GB";
        }
        if (bytes >= 1024L * 1024)
        {
            return $"{bytes / 1024d / 1024d:0.#} MB";
        }
        if (bytes >= 1024L)
        {
            return $"{bytes / 1024d:0.#} KB";
        }
        return $"{bytes} B";
    }

    private void ApplyStorageSettings()
    {
        clipboardMonitor.ReceiveRoot = config.ReceiveRoot;
        // 投送模式：文件不再落到用户配置的接收目录，统一进内部缓存。
        // 单槽位——新任务进来顶掉旧的，所以这块目录永远只有一条。
        fileTransferCoordinator.SetReceiveRoot(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipHatch", "cache"));
        fileTransferCoordinator.AutoAccept = true;
    }

    /// 缓存里已落地、还没被领走的那一条。领取后清空，灯回静默。
    private string[]? deliveredPaths;
    private int sendPercent = -1;
    private int receivePercent = -1;

    /// 一颗灯承载三种状态：发送进度 > 接收进度 > 待领取 > 静默。发送优先，因为那是主动动作。
    private void RefreshDockSignal()
    {
        if (sendPercent >= 0)
        {
            dockTab.SetSignal(DockTabForm.Signal.Landing, sendPercent / 100f);
        }
        else if (receivePercent >= 0)
        {
            dockTab.SetSignal(DockTabForm.Signal.Landing, receivePercent / 100f);
        }
        else if (deliveredPaths is { Length: > 0 })
        {
            dockTab.SetSignal(DockTabForm.Signal.Pending);
        }
        else
        {
            dockTab.SetSignal(DockTabForm.Signal.Silent);
        }
    }

    /// <summary>拖到悬浮条之后：列出这台能投送的目标，点哪台就发哪台。</summary>
    private void ShowTransferTargets(string[] files)
    {
        var menu = new ContextMenuStrip { Renderer = new PeerRowRenderer() };
        var candidates = inputDevices.Values
            .Where(item => item.Id != config.DeviceId)
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (candidates.Count == 0)
        {
            menu.Items.Add(new ToolStripMenuItem(AppText.Text("menu.noOnlineDevice")) { Enabled = false });
        }
        foreach (var device in candidates)
        {
            var name = string.IsNullOrWhiteSpace(device.Name) ? AppText.Text("device.unknown") : device.Name;
            var item = new ToolStripMenuItem($"●  {name}")
            {
                ForeColor = PeerOnlineColor,
                Tag = device.Id
            };
            // 点击时菜单正在关闭，直接在回调里干活会撞上已被释放的菜单；先排队再做。
            var targetId = device.Id;
            var targetName = name;
            item.Click += (_, _) => dockTab.BeginInvoke(new Action(() => SendToDevice(files, targetId, targetName)));
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) =>
        {
            dockTab.SetMenuOpen(false);
            // 关闭回调里立刻 Dispose 会让菜单自身的收尾代码访问到已释放对象，延后一拍再扔。
            var closing = menu;
            dockTab.BeginInvoke(new Action(() => closing.Dispose()));
        };
        dockTab.SetMenuOpen(true);
        menu.Show(Cursor.Position);
    }

    private void PickAndSend(string target, string targetName)
    {
        using var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Title = AppText.Text("menu.pickFiles"),
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != DialogResult.OK || dialog.FileNames.Length == 0)
        {
            return;
        }
        SendToDevice(dialog.FileNames, target, targetName);
    }

    private void SendToDevice(string[] files, string target, string targetName)
    {
        if (transport is null)
        {
            RestartTransport();
        }
        if (transport is null)
        {
            status = AppText.Format("status.fileTransferFailed", "-");
            UpdateMenu();
            return;
        }
        var sentId = fileTransferCoordinator.SendFiles(files.ToList(), target, targetName);
        if (sentId is not null)
        {
            sendPercent = 0;
            RefreshDockSignal();
            TrackOutgoingFiles(files, sentId);
        }
    }

    /// <summary>悬浮条左键：把待领取的那一项放进剪贴板，用户随后在目标目录直接粘。</summary>
    private void ClaimDelivered()
    {
        var paths = deliveredPaths;
        if (paths is null || paths.Length == 0)
        {
            return;
        }
        try
        {
            var list = new StringCollection();
            foreach (var path in paths)
            {
                if (File.Exists(path) || Directory.Exists(path))
                {
                    list.Add(path);
                }
            }
            if (list.Count == 0)
            {
                deliveredPaths = null;
                dockTab.SetSignal(DockTabForm.Signal.Silent);
                return;
            }
            Clipboard.SetFileDropList(list);
            deliveredPaths = null;
            dockTab.SetSignal(DockTabForm.Signal.Silent);
            Diag.Write($"dock claim items={list.Count}");
        }
        catch (Exception ex)
        {
            Diag.Write($"dock claim failed: {ex.Message}");
        }
    }

    private void ChooseReceiveDirectory()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = AppText.Text("settings.receiveDirHint"),
            SelectedPath = Directory.Exists(config.ReceiveRoot) ? config.ReceiveRoot : ""
        };
        if (dialog.ShowDialog() != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            return;
        }
        config.ReceiveDirectory = dialog.SelectedPath;
        ConfigStore.Save(config);
        ApplyStorageSettings();
        UpdateMenu();
    }

    private void ShowConfiguration(bool firstRun = false)
    {
        using var form = new ConfigForm(config, firstRun);
        if (form.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        var previousConfig = config.Clone();
        var nextConfig = form.Config;
        nextConfig.DeviceId = config.DeviceId;
        nextConfig.Normalize();

        var shouldRestartTransport = RequiresTransportRestart(previousConfig, nextConfig);
        var shouldSendHello = previousConfig.InputSharingEnabled != nextConfig.InputSharingEnabled;
        var shouldSyncInputConfig = previousConfig.ControlDeviceId != nextConfig.ControlDeviceId ||
            previousConfig.ControlDeviceAuto != nextConfig.ControlDeviceAuto;

        config = nextConfig;
        ConfigStore.Save(config);
        if (shouldRestartTransport)
        {
            pendingInputConfigSync = true;
            RestartTransport();
            return;
        }

        UpdateInputCoordinator(sendHello: shouldSendHello);
        if (shouldSyncInputConfig)
        {
            SyncInputConfig();
        }
        if (shouldSendHello)
        {
            RefreshScreenLayoutFormIfVisible();
        }
    }

    private bool RequiresTransportRestart(AppConfig previous, AppConfig next)
    {
        if (transport is null && CanStartTransport(next))
        {
            return true;
        }
        if (CanStartTransport(previous) != CanStartTransport(next))
        {
            return true;
        }
        if (previous.Mode != next.Mode || previous.Port != next.Port)
        {
            return true;
        }
        if ((previous.Mode == SyncMode.Client || next.Mode == SyncMode.Client) &&
            previous.Host != next.Host)
        {
            return true;
        }
        return false;
    }

    private static bool CanStartTransport(AppConfig item)
    {
        // The password is always required: it authenticates every message even
        // when transport encryption is turned off.
        if (string.IsNullOrEmpty(item.Password))
        {
            return false;
        }
        if (item.Mode == SyncMode.Client)
        {
            return !string.IsNullOrWhiteSpace(item.Host) && !NetworkAddress.IsLoopbackHost(item.Host);
        }
        return true;
    }

    private void RestartTransport()
    {
        transport?.Dispose();
        peerCount = 0;
        fileTransferCoordinator.CancelAll();
        layoutWatchers.Clear();
        UpdateCursorReporting();
        UpdateInputCoordinator();

        if (string.IsNullOrEmpty(config.Password))
        {
            transport = null;
            status = AppText.Text("status.setSyncPassword");
            UpdateMenu();
            return;
        }

        if (config.Mode == SyncMode.Client && string.IsNullOrWhiteSpace(config.Host))
        {
            transport = null;
            status = AppText.Text("status.setServerLanIp");
            UpdateMenu();
            return;
        }

        if (config.Mode == SyncMode.Client && NetworkAddress.IsLoopbackHost(config.Host))
        {
            transport = null;
            status = AppText.Text("status.useLanIp");
            UpdateMenu();
            return;
        }

        transport = config.Mode == SyncMode.Server
            ? new ServerTransport(config.Port) { LocalDeviceId = config.DeviceId }
            : (ISyncTransport)new ClientTransport(config.Host, config.Port);

        transport.StatusChanged += text => OnUi(() =>
        {
            status = text;
            UpdateMenu();
        });
        // Each connection reads on its own task, so input frames arriving on the dedicated
        // channel are decrypted in parallel with (never behind) bulk clipboard/file frames.
        transport.MessageReceived += (payload, _) => HandleMessage(payload);
        transport.BinaryReceived += HandleBinaryFrameAsync;
        transport.PeerCountChanged += count => OnUi(() =>
        {
            var previousCount = peerCount;
            peerCount = count;
            UpdateInputCoordinator(sendHello: true);
            if (config.Mode == SyncMode.Server || pendingInputConfigSync)
            {
                SendInputConfig();
                pendingInputConfigSync = false;
            }
            if (isLocalLayoutWindowOpen)
            {
                BroadcastLayoutWatch(enabled: true);
            }
            // The server's rule table is canonical; push it whenever peers change so a newly
            // connected device starts (or an offline editor catches up) with the shared rules.
            if (config.Mode == SyncMode.Server && count > 0)
            {
                SendForwards();
            }
            // Re-announce our own listen state so a newly connected peer's status lights are
            // accurate without waiting for the next local change.
            if (count > 0)
            {
                SendForwardStatuses();
            }
            if (count == 0 && previousCount > 0)
            {
                ClearAllKnownPeers();
            }
        });
        transport.Start();
        UpdateMenu();

        // 外部组网（本机不跑 tailscaled）时，先让 tailnet 和路由表有十秒钟落定，再做一次
        // 静默自检：通了什么都不做，不通就自动跑一次修复任务，仍然不通才提示一次。
        // 内置后端形态自己管路由，不需要这一步。
        if (!tailscale.HasBackend
            && config.Mode == SyncMode.Client
            && !string.IsNullOrWhiteSpace(config.Host)
            && !netStartupChecked)
        {
            netStartupChecked = true;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                await RunNetSelfCheckAsync(false).ConfigureAwait(false);
            });
        }
    }

    private void StopTransport()
    {
        transport?.Dispose();
        transport = null;
        peerCount = 0;
        fileTransferCoordinator.CancelAll();
        layoutWatchers.Clear();
        UpdateCursorReporting();
        UpdateInputCoordinator();
        status = AppText.Text("status.stopped");
        UpdateMenu();
    }

    /// <summary>
    /// 一次自检 = 探测 + 必要时自动修复 + 复查。用户点菜单时给结论，开机时静默跑，
    /// 只有真的修不好才冒一条可点击的提示（点开是 Tailscale 管理后台的子网路由批准页）。
    /// </summary>
    private async Task RunNetSelfCheckAsync(bool userInitiated)
    {
        if (config.Mode != SyncMode.Client || string.IsNullOrWhiteSpace(config.Host))
        {
            if (userInitiated)
            {
                ShowNetNotice(AppText.Text("net.serverSide"), ToolTipIcon.Info);
            }

            return;
        }

        var host = config.Host;
        var port = config.Port;
        if (userInitiated)
        {
            ShowNetNotice(AppText.Format("net.checking", host, port), ToolTipIcon.Info);
        }

        if (await NetProbe.ProbeWithRetryAsync(host, port, userInitiated ? 3 : 2, TimeSpan.FromSeconds(1)).ConfigureAwait(false))
        {
            if (userInitiated)
            {
                ShowNetNotice(AppText.Format("net.ok", host, port), ToolTipIcon.Info);
            }

            return;
        }

        // 修复任务只有装过 1.3.3+ 的机器才有；没有就只能指路，不能假装能修。
        if (!NetProbe.RepairTaskExists())
        {
            ShowNetNotice(AppText.Format("net.unreachable", host, port), ToolTipIcon.Warning);
            return;
        }

        if (!netRepairAttempted)
        {
            netRepairAttempted = true;
            NetProbe.RunRepairTask();
            await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            if (await NetProbe.ProbeWithRetryAsync(host, port, 3, TimeSpan.FromSeconds(3)).ConfigureAwait(false))
            {
                ShowNetNotice(AppText.Text("net.repaired"), ToolTipIcon.Info);
                return;
            }
        }

        ShowNetNotice(AppText.Format("net.unreachable", host, port), ToolTipIcon.Warning);
    }

    private void ShowNetNotice(string text, ToolTipIcon icon)
    {
        OnUi(() =>
        {
            netNoticePending = icon == ToolTipIcon.Warning;
            notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"), text, icon);
        });
    }

    private const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunRegistryValueName = "ClipHatch";
    private const string LegacyRunRegistryValueName = "ClipboardSync";

    /// An existing launch-at-login entry keeps working across updates only while the executable
    /// path is stable; the rename from ClipboardSyncWin.exe to ClipboardSync.exe broke that once,
    /// so rewrite a stale entry to wherever this process actually runs from.
    private static void RepairLaunchAtLoginPath()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: true);
            // 旧版以 ClipboardSync 为值名登记开机启动，改名后这个值会指向已不存在的 exe。
            key?.DeleteValue(LegacyRunRegistryValueName, throwOnMissingValue: false);
            if (key?.GetValue(RunRegistryValueName) is string current)
            {
                var expected = $"\"{Application.ExecutablePath}\"";
                if (!string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(RunRegistryValueName, expected);
                }
            }
        }
        catch
        {
            // Best effort; the menu toggle can still rewrite the entry.
        }
    }

    private static bool IsLaunchAtLoginEnabled()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath);
        return key?.GetValue(RunRegistryValueName) is not null;
    }

    private void ToggleLaunchAtLogin()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath);
            if (key.GetValue(RunRegistryValueName) is null)
            {
                key.SetValue(RunRegistryValueName, $"\"{Application.ExecutablePath}\"");
            }
            else
            {
                key.DeleteValue(RunRegistryValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            status = ex.Message;
        }
        UpdateMenu();
    }

    private bool Publish(ClipboardContent content, bool recordHistory = true)
    {
        // 文本走 JSON 立即同步；图片和文件已在 ClipboardMonitor 里改走 offer + 分块通道，
        // 只有用户在对端点了那行才真正传输，所以这里只会遇到文本。
        if (!SendEncrypted(content.ToMessage(config.DeviceId)))
        {
            return false;
        }

        if (recordHistory)
        {
            AddHistory(content);
        }

        return true;
    }

    private void PublishClipboardImage(ClipboardImagePayload image, byte[] pixels)
    {
        var meta = new SyncMessage
        {
            Type = "clipboard",
            Origin = config.DeviceId,
            Kind = "image",
            Image = new ClipboardImagePayload
            {
                MimeType = image.MimeType,
                FileName = image.FileName,
                DataBase64 = "",
                Size = image.Size
            },
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        };
        PublishBulk(BulkFrame.Kind.ClipboardImage, meta, target: null, pixels);
    }

    /// Ships a file-transfer chunk as a targeted BulkFrame: metadata JSON with a null DataBase64,
    /// the chunk bytes as the binary payload.
    private void PublishFileChunk(FileTransferMessage message, byte[] data)
    {
        PublishBulk(BulkFrame.Kind.FileChunk, message, message.Target, data);
    }

    private void PublishBulk<T>(BulkFrame.Kind kind, T meta, string? target, byte[] payload)
    {
        byte[] frame;
        try
        {
            var metaBytes = JsonSerializer.SerializeToUtf8Bytes(meta, MessageJsonOptions);
            frame = BulkFrame.Encode(kind, metaBytes, config.DeviceId, target, payload, config.Password, config.EncryptTransport);
        }
        catch
        {
            OnUi(() =>
            {
                status = AppText.Text("status.encryptionFailed");
                UpdateMenu();
            });
            return;
        }

        if (frame.Length > ClipboardLimits.MaxWebSocketMessageBytes)
        {
            OnUi(() =>
            {
                status = AppText.Text("status.clipboardPayloadTooLarge");
                UpdateMenu();
            });
            return;
        }

        _ = transport?.SendBinaryAsync(frame, target);
    }

    private void PublishInput(InputMessage message)
    {
        _ = SendEncrypted(message, realtime: true, routedTo: message.Target, viaInputChannel: true);
    }

    private bool SendEncrypted<T>(T message, bool realtime = false, string? routedTo = null, bool viaInputChannel = false)
    {
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(message, MessageJsonOptions);
        byte[] envelopeBytes;
        try
        {
            // The password always authenticates the message; the setting only
            // chooses between AES-GCM encryption and the cheaper HMAC-signed
            // plaintext envelope for trusted networks.
            if (!config.EncryptTransport)
            {
                var envelope = CryptoBox.Sign(payloadBytes, config.Password);
                envelope.From = config.DeviceId;
                envelope.To = routedTo;
                envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, MessageJsonOptions);
            }
            else
            {
                var envelope = realtime
                    ? CryptoBox.EncryptRealtime(payloadBytes, config.Password)
                    : CryptoBox.Encrypt(payloadBytes, config.Password);
                envelope.From = config.DeviceId;
                envelope.To = routedTo;
                envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, MessageJsonOptions);
            }
        }
        catch
        {
            OnUi(() =>
            {
                status = AppText.Text("status.encryptionFailed");
                UpdateMenu();
            });
            return false;
        }

        if (envelopeBytes.Length > ClipboardLimits.MaxWebSocketMessageBytes)
        {
            OnUi(() =>
            {
                status = AppText.Text(realtime ? "status.inputPayloadTooLarge" : "status.clipboardPayloadTooLarge");
                UpdateMenu();
            });
            return false;
        }

        var payload = System.Text.Encoding.UTF8.GetString(envelopeBytes);
        _ = transport?.SendAsync(payload, routedTo, viaInputChannel);
        return true;
    }

    private void HandleMessage(string payload)
    {
        try
        {
            byte[] plaintext;
            MessageHeader? header;
            var envelope = JsonSerializer.Deserialize<EncryptedEnvelope>(payload, MessageJsonOptions);
            if (envelope is null)
            {
                return;
            }
            // Both envelope kinds prove knowledge of the sync password, so
            // either is accepted regardless of this device's own transport
            // setting; anything else is unauthenticated and dropped.
            if (envelope.Type == "encrypted")
            {
                plaintext = CryptoBox.Decrypt(envelope, config.Password);
            }
            else if (envelope.Type == "signed")
            {
                var signedEnvelope = JsonSerializer.Deserialize<SignedEnvelope>(payload, MessageJsonOptions);
                if (signedEnvelope is null)
                {
                    return;
                }
                plaintext = CryptoBox.Verify(signedEnvelope, config.Password);
            }
            else
            {
                return;
            }
            header = JsonSerializer.Deserialize<MessageHeader>(plaintext, MessageJsonOptions);

            switch (header?.Type)
            {
                case "clipboard":
                    OnUi(() => HandleClipboardMessage(plaintext));
                    break;
                case "input":
                    if (header.Kind == "cursor" && screenLayoutForm is not { IsDisposed: false, Visible: true })
                    {
                        return;
                    }
                    HandleInputMessage(plaintext);
                    break;
                case "tunnel":
                    HandleTunnelMessage(plaintext);
                    break;
                case "file":
                    HandleFileMessage(plaintext);
                    break;
            }
        }
        catch
        {
            return;
        }
    }

    private void HandleClipboardMessage(byte[] plaintext)
    {
        SyncMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<SyncMessage>(plaintext, MessageJsonOptions);
        }
        catch
        {
            return;
        }

        if (message?.Type != "clipboard" || message.Origin == config.DeviceId)
        {
            return;
        }

        var content = ClipboardContent.FromMessage(message);
        if (content is not null && clipboardMonitor.ApplyContent(content))
        {
            AddHistory(content);
            if (content.Kind == "files")
            {
                status = AppText.Text("status.filesReceived");
                UpdateMenu();
                notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"), AppText.Text("status.filesReceivedPasteHint"), ToolTipIcon.Info);
            }
        }
    }

    private void HandleInputMessage(byte[] plaintext)
    {
        InputMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<InputMessage>(plaintext, MessageJsonOptions);
        }
        catch
        {
            return;
        }

        if (message?.Type != "input" || message.Origin == config.DeviceId)
        {
            return;
        }

        if (IsRealtimeInputMessage(message))
        {
            HandleRealtimeInputMessage(message);
            return;
        }

        OnUi(() => HandleInputControlMessage(message));
    }

    private static bool IsRealtimeInputMessage(InputMessage message)
    {
        return message.Kind is "capture" or "mouseMove" or "mouseButton" or "mouseWheel" or "key";
    }

    private void HandleRealtimeInputMessage(InputMessage message)
    {
        lock (inputCoordinatorLock)
        {
            inputCoordinator.Handle(message);
        }
    }

    private void HandleInputControlMessage(InputMessage message)
    {
        if (message.Kind == "cursor")
        {
            if (ShouldHandleCursorMessage(message))
            {
                HandleCursorMessage(message);
            }
            return;
        }

        RememberInputDevice(message);

        if (message.Kind == "autoControlActivity")
        {
            HandleAutoControlActivity(message);
            return;
        }

        if (message.Kind == "config")
        {
            HandleInputConfig(message);
            return;
        }

        if (message.Kind == "layout")
        {
            HandleLayoutMessage(message);
            return;
        }

        if (message.Kind == "layoutForget")
        {
            HandleLayoutForgetMessage(message);
            return;
        }

        if (message.Kind == "layoutWatch")
        {
            HandleLayoutWatchMessage(message);
            return;
        }

        if (message.Kind == "forwards")
        {
            HandleForwardsMessage(message);
            return;
        }

        if (message.Kind == "forwardStatus")
        {
            HandleForwardStatusMessage(message);
            return;
        }

        if (message.Kind == "hello" && config.Mode == SyncMode.Client && message.Role == "server")
        {
            if (!string.IsNullOrEmpty(message.ControlDeviceId) &&
                (config.ControlDeviceId != message.ControlDeviceId ||
                 config.ControlDeviceAuto != (message.ControlDeviceAuto ?? false)))
            {
                config.ControlDeviceId = message.ControlDeviceId;
                config.ControlDeviceAuto = message.ControlDeviceAuto ?? false;
                ConfigStore.Save(config);
                UpdateInputCoordinator();
            }
        }

        lock (inputCoordinatorLock)
        {
            inputCoordinator.Handle(message);
        }
        if (message.Kind == "hello" && config.Mode == SyncMode.Server)
        {
            SendInputHello();
        }
    }

    private bool ShouldHandleCursorMessage(InputMessage message)
    {
        if (message.Cursor is null || screenLayoutForm is not { IsDisposed: false, Visible: true })
        {
            return false;
        }

        var key = $"{message.Origin}\0{message.Cursor.ScreenId}";
        var now = DateTimeOffset.UtcNow;
        if (lastCursorMessageAt.TryGetValue(key, out var lastSeen) && now - lastSeen < CursorReceiveInterval)
        {
            return false;
        }

        lastCursorMessageAt[key] = now;
        return true;
    }

    private void HandleInputConfig(InputMessage message)
    {
        if (config.Mode == SyncMode.Server)
        {
            if (message.Role != "client")
            {
                return;
            }
            ApplyInputConfig(message);
            SendInputConfig();
            return;
        }

        if (message.Role == "server")
        {
            ApplyInputConfig(message);
        }
    }

    private bool ApplyInputConfig(InputMessage message)
    {
        if (string.IsNullOrEmpty(message.ControlDeviceId))
        {
            return false;
        }
        var controlDeviceAuto = message.ControlDeviceAuto ?? false;
        if (config.ControlDeviceId == message.ControlDeviceId && config.ControlDeviceAuto == controlDeviceAuto)
        {
            return false;
        }
        config.ControlDeviceId = message.ControlDeviceId;
        config.ControlDeviceAuto = controlDeviceAuto;
        ConfigStore.Save(config);
        UpdateInputCoordinator();
        return true;
    }

    /// Auto election stays server-authoritative. A child can report only local physical mouse
    /// activity; the server verifies that the reporting peer has input sharing enabled before
    /// committing and broadcasting the new active controller.
    private void HandleAutoControlActivity(InputMessage message)
    {
        if (config.Mode != SyncMode.Server)
        {
            return;
        }
        if (message.Role != "client" || !config.InputSharingEnabled ||
            !config.ControlDeviceAuto || !inputDevices.TryGetValue(message.Origin, out var device) ||
            device.InputEnabled != true)
        {
            System.Diagnostics.Trace.WriteLine($"Ignoring Auto-control mouse activity from {message.Origin}.");
            return;
        }
        ElectAutoControlDevice(message.Origin);
    }

    private void HandleLocalPhysicalMouseActivity()
    {
        if (!config.ControlDeviceAuto || !config.InputSharingEnabled || peerCount == 0)
        {
            return;
        }
        if (config.Mode == SyncMode.Server)
        {
            ElectAutoControlDevice(config.DeviceId);
            return;
        }
        if (transport is null)
        {
            return;
        }
        System.Diagnostics.Trace.WriteLine("Requesting Auto control election from local physical mouse input.");
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "autoControlActivity",
            Role = "client",
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void ElectAutoControlDevice(string controlDeviceId)
    {
        if (!config.ControlDeviceAuto || config.ControlDeviceId == controlDeviceId)
        {
            return;
        }
        config.ControlDeviceId = controlDeviceId;
        ConfigStore.Save(config);
        System.Diagnostics.Trace.WriteLine(
            $"Auto control elected {controlDeviceId[..Math.Min(8, controlDeviceId.Length)]} after physical mouse input.");
        UpdateInputCoordinator();
        SendInputConfig();
    }

    private void UpdateInputCoordinator(bool sendHello = false)
    {
        lock (inputCoordinatorLock)
        {
            inputCoordinator.Update(config, config.Mode, peerCount, DeviceEnabledMap(), DeviceDisplayNames());
        }
        // Piggybacks on this catch-all "config/peers changed" hook so forward listeners follow
        // transport state and peer presence without a parallel set of call sites.
        UpdatePortForwardCoordinator();
        UpdateMenu();
        if (sendHello)
        {
            SendInputHello();
        }
    }

    private void SendInputHello()
    {
        if (transport is null)
        {
            return;
        }
        // Resolved before taking the lock: interface enumeration can take hundreds of
        // milliseconds, and the receive thread needs this same lock to inject every remote
        // mouse event — computing it under the lock froze the cursor on each heartbeat.
        var deviceName = LocalDeviceName;
        var deviceAddress = NetworkAddress.LocalLanIPv4Address();
        InputMessage hello;
        lock (inputCoordinatorLock)
        {
            hello = inputCoordinator.MakeHello(deviceName, deviceAddress);
        }
        PublishInput(hello);
    }

    private void SendInputConfig()
    {
        if (transport is null)
        {
            return;
        }

        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "config",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            DeviceName = LocalDeviceName,
            DeviceAddress = NetworkAddress.LocalLanIPv4Address(),
            ControlDeviceId = EffectiveControlDeviceId,
            ControlDeviceAuto = config.ControlDeviceAuto,
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void SyncInputConfig()
    {
        pendingInputConfigSync = true;
        SendInputConfig();
        if (transport is not null)
        {
            pendingInputConfigSync = false;
        }
    }

    private static string TextPreview(string text)
    {
        var line = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        while (line.Contains("  "))
        {
            line = line.Replace("  ", " ");
        }
        return line.Length <= 34 ? line : line[..34] + "…";
    }

    private static string FileRowTitle(List<FileTransferFileInfo> files)
    {
        var names = files
            .Select(file => Path.GetFileName(file.Name))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();
        if (names.Count == 0)
        {
            return AppText.Text("app.name");
        }
        return names.Count == 1 ? names[0]! : $"{names[0]} 等 {names.Count} 个文件";
    }

    /// <summary>「文件」栏只保留最近的十几行，避免无限增长。</summary>
    private void PruneFileRows()
    {
        if (pendingOffers.Count <= 12)
        {
            return;
        }
        foreach (var pair in pendingOffers.OrderBy(pair => pair.Value.CreatedAt).Take(pendingOffers.Count - 12).ToList())
        {
            if (!pair.Value.Completed && pair.Value.Started && pair.Value.Direction == "down")
            {
                continue;
            }
            pendingOffers.Remove(pair.Key);
        }
    }

    /// <summary>本机发出的文件也在「文件」栏留一行，行尾是上箭头。</summary>
    private void TrackOutgoingFiles(IReadOnlyList<string> paths, string transferId)
    {
        long total = 0;
        var names = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                var info = new FileInfo(path);
                total += info.Exists ? info.Length : 0;
                names.Add(info.Name);
            }
            catch (Exception)
            {
                names.Add(Path.GetFileName(path));
            }
        }
        PruneFileRows();
        // 上一条发出的 offer 已经被新的一次覆盖，面板上不再保留它的残留行。
        foreach (var stale in pendingOffers
                     .Where(pair => pair.Key.StartsWith("out-", StringComparison.Ordinal) && !pair.Value.Completed)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            pendingOffers.Remove(stale);
        }
        var id = "out-" + transferId;
        pendingOffers[id] = new PendingRowState
        {
            Title = names.Count == 1 ? names[0] : $"{names[0]} 等 {names.Count} 个文件",
            Detail = $"{FormatBytes(total)} · 已发出，等对端接收",
            Direction = "up",
            Started = false
        };
    }

    private void AddHistory(ClipboardContent content)
    {
        var signature = content.Signature;
        history.RemoveAll(item => item.Content.Signature == signature);
        history.Insert(0, new ClipboardHistoryEntry { Content = content });
        if (history.Count > ClipboardLimits.HistoryLimit)
        {
            history.RemoveRange(ClipboardLimits.HistoryLimit, history.Count - ClipboardLimits.HistoryLimit);
        }
        PruneHistoryThumbnails();
    }

    /// Disposes thumbnails for dropped entries. Called before the history menu is rebuilt so no
    /// menu item still references a disposed image.
    private void PruneHistoryThumbnails()
    {
        var liveIds = history.Select(entry => entry.Id).ToHashSet();
        foreach (var staleId in historyThumbnails.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            historyThumbnails[staleId].Dispose();
            historyThumbnails.Remove(staleId);
        }
    }

    private Image? HistoryThumbnail(ClipboardHistoryEntry entry)
    {
        if (entry.Content.Kind != "image" || entry.Content.Image is null)
        {
            return null;
        }
        if (historyThumbnails.TryGetValue(entry.Id, out var cached))
        {
            return cached;
        }

        try
        {
            var bytes = Convert.FromBase64String(entry.Content.Image.DataBase64);
            using var stream = new MemoryStream(bytes);
            using var source = Image.FromStream(stream);
            const int maxSide = 40;
            var scale = Math.Min(1.0, Math.Min((double)maxSide / source.Width, (double)maxSide / source.Height));
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
            var thumbnail = new Bitmap(width, height);
            using (var graphics = Graphics.FromImage(thumbnail))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(source, new Rectangle(0, 0, width, height));
            }
            historyThumbnails[entry.Id] = thumbnail;
            return thumbnail;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void UseHistoryItem(Guid id)
    {
        var entry = history.FirstOrDefault(item => item.Id == id);
        if (entry is null)
        {
            return;
        }

        if (!clipboardMonitor.ApplyContent(entry.Content))
        {
            status = AppText.Text("status.restoreHistoryFailed");
            UpdateMenu();
            return;
        }

        AddHistory(entry.Content);
        Publish(entry.Content, recordHistory: false);
    }

    private void OnUi(Action action)
    {
        void Run()
        {
            try
            {
                action();
            }
            catch
            {
                // Ignore stale or malformed network/UI callbacks.
            }
        }

        if (SynchronizationContext.Current == uiContext)
        {
            Run();
        }
        else
        {
            uiContext.Post(_ => Run(), null);
        }
    }
}
