using System.Diagnostics;
using System.Globalization;
using System.Windows.Forms;
using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Localization;
using AlicePC.SystemIntegration;
using AlicePC.Update;

namespace AlicePC.Tray;

/// <summary>Tray icon, context menu, single-instance "show settings" signal and state polling.</summary>
internal sealed class TrayAppContext : ApplicationContext
{
    private readonly string _dataDir;
    private readonly PipeClient _pipe;
    private readonly ILogger _log;
    private readonly EventWaitHandle _showSignal;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly SynchronizationContext _ui;
    private readonly Icon _iconConnected = TrayIcons.Load("tray-connected.ico");
    private readonly Icon _iconDisconnected = TrayIcons.Load("tray-disconnected.ico");
    private readonly Icon _iconUnavailable = TrayIcons.Load("tray-unavailable.ico");
    private readonly Thread _showThread;
    private readonly SettingsTab _startupTab;
    private readonly bool _mockFlash;
    private readonly string? _mockFlashScenario;
    private readonly bool _openSettingsOnStart;
    private System.Windows.Forms.Timer? _startupTimer;
    // v0.7.7: background auto-check of the GitHub update feeds (agent + firmware).
    private System.Windows.Forms.Timer? _updateStartTimer;
    private System.Windows.Forms.Timer? _updateTimer;
    private UpdateAvailability? _updateAvailability;
    private bool _autoUpdateBusy;

    private SettingsForm? _settingsForm;
    private AgentStatus? _lastStatus;
    private bool _refreshing;
    private bool _exiting;
    private string _state = string.Empty;
    private DateTime? _shownFactoryReset;
    private string? _shownScheduleKey;

    public TrayAppContext(string dataDir, string pipeName, ILogger log, EventWaitHandle showSignal, SettingsTab startupTab = SettingsTab.Status, bool openSettingsOnStart = false, bool mockFlash = false, string? mockFlashScenario = null)
    {
        _dataDir = dataDir;
        _log = log;
        _showSignal = showSignal;
        _startupTab = startupTab;
        _openSettingsOnStart = openSettingsOnStart;
        _mockFlash = mockFlash;
        _mockFlashScenario = mockFlashScenario;
        _pipe = new PipeClient(pipeName);
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconUnavailable,
            Text = "Smart PC",
            Visible = true,
        };
        _menu = new ContextMenuStrip();
        _menu.Opening += (_, e) =>
        {
            e.Cancel = false;
            BuildMenu();
        };
        _notifyIcon.ContextMenuStrip = _menu;
        _notifyIcon.DoubleClick += (_, _) => ShowSettings(SettingsTab.Status);
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
            ShowSettings(SettingsTab.Status);
            }
        };

        _state = "unavailable";
        ApplyTrayVisual("serviceUnavailable");

        _timer = new System.Windows.Forms.Timer { Interval = 1200 };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _ = RefreshAsync();

        _showThread = new Thread(ShowSignalLoop) { IsBackground = true, Name = "SmartPC.ShowSignal" };
        _showThread.Start();

        // v0.7.7: background auto-check for updates. The first check runs 15 s after the tray starts (so
        // it never delays the first status polls or the window), then every 6 hours. It runs off the UI thread
        // (Task.Run) with a per-feed timeout, never shows a dialog and only logs the outcome; the result is cached
        // for the Settings window (status line, "Update agent"). Updates are NEVER installed silently: the user
        // presses "Update agent" / "Update firmware" and confirms.
        _updateStartTimer = new System.Windows.Forms.Timer { Interval = AutoUpdateSchedule.FirstCheckDelayMs };
        _updateStartTimer.Tick += (_, _) =>
        {
            _updateStartTimer?.Stop();
            _updateStartTimer?.Dispose();
            _updateStartTimer = null;
            StartAutoUpdateCheck();
            _updateTimer = new System.Windows.Forms.Timer { Interval = AutoUpdateSchedule.IntervalMs };
            _updateTimer.Tick += (_, _) => StartAutoUpdateCheck();
            _updateTimer.Start();
        };
        _updateStartTimer.Start();

        if (_openSettingsOnStart)
        {
            // Demo/CLI convenience: `tray --tab <status|settings|system|update>` opens the window on that tab
            // once the message loop is running. The installed tray autostart never passes --tab.
            _startupTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _startupTimer.Tick += (_, _) =>
            {
                _startupTimer?.Stop();
                _startupTimer?.Dispose();
                _startupTimer = null;
                ShowSettings(_startupTab);
            };
            _startupTimer.Start();
        }
    }

    /// <summary>v0.7.7: one background availability check (agent + firmware GitHub feeds; update.source in
    /// config.json is an override, empty = the GitHub feed). Non-blocking: the network work runs on a thread-pool
    /// thread and the result is posted back to the UI thread. Never throws into the message loop, never shows a
    /// dialog, never installs anything. A check is not started while the previous one is running or the tray exits.
    /// The current versions are read from the last status (service/tray version, connected dongle firmware).</summary>
    private void StartAutoUpdateCheck()
    {
        if (!AutoUpdateSchedule.ShouldStart(_autoUpdateBusy, _exiting))
        {
            return;
        }

        _autoUpdateBusy = true;
        var currentAgent = string.IsNullOrWhiteSpace(_lastStatus?.ServiceVersion) ? BuildInfo.Version : _lastStatus!.ServiceVersion!;
        var currentFirmware = _lastStatus?.Connection?.Connected == true ? _lastStatus.Dongle?.Firmware : null;
        string? firmwareSourceOverride = null;
        try
        {
            // update.source in config.json is an override (https URL or local manifest/folder); empty = GitHub feed.
            if (new ConfigStore(_dataDir).TryRead(out var cfg) && cfg != null)
            {
                firmwareSourceOverride = cfg.Update?.Source;
            }
        }
        catch
        {
            // unreadable config must not break the auto-check — the GitHub feed is the default
        }

        _ = Task.Run(async () =>
        {
            UpdateAvailability result;
            try
            {
                result = await GitHubUpdateChecker.CheckAsync(currentAgent, currentFirmware, firmwareSourceOverride).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warn($"UPDATE auto-check failed: {ex.GetType().Name}: {ex.Message}");
                _ui.Post(_ => { _autoUpdateBusy = false; }, null);
                return;
            }

            _log.Info($"UPDATE auto-check: firmware={(result.Firmware?.Version ?? "none")} agent={(result.Agent?.Version ?? "none")} firmware_error={result.FirmwareError ?? "none"} agent_error={result.AgentError ?? "none"}");
            _ui.Post(_ =>
            {
                _autoUpdateBusy = false;
                if (_exiting)
                {
                    return;
                }

                _updateAvailability = result;
                if (_settingsForm != null && !_settingsForm.IsDisposed)
                {
                    _settingsForm.ApplyUpdateAvailability(result);
                }
            }, null);
        });
    }

    private string CurrentLanguage(AgentStatus? status = null)
    {
        string? configured = status?.ConfigLanguage;
        if (configured == null)
        {
            try
            {
                var store = new ConfigStore(_dataDir);
                if (store.TryRead(out var cfg) && cfg != null)
                {
                    configured = cfg.Language;
                }
            }
            catch
            {
                // ignore
            }
        }

        return L10n.ResolveLanguage(configured, CultureInfo.CurrentUICulture);
    }

    private string T(string language, string key, params object?[] args) => L10n.Get(language, key, args);

    /// <summary>Whole seconds left until the scheduled action (recomputed from ExecuteAtUtc; status may be ~1 s old).</summary>
    private static int RemainingSeconds(AgentStatus? status)
    {
        var agent = status?.Agent;
        if (agent?.ScheduledAction == null)
        {
            return 0;
        }

        if (agent.ExecuteAtUtc is DateTime executeAt)
        {
            var remaining = (int)Math.Ceiling((executeAt.ToUniversalTime() - DateTime.UtcNow).TotalSeconds);
            return Math.Max(0, remaining);
        }

        return Math.Max(0, agent.RemainingSeconds);
    }

    private static string ActionLabel(string language, string? action)
    {
        if (string.IsNullOrEmpty(action))
        {
            return string.Empty;
        }

        var key = "settings.action." + action;
        return L10n.HasKey(language, key) ? L10n.Get(language, key) : action;
    }

    /// <summary>v0.5.0: localized name of the shutdown mode selected on the dongle. Mode names are no longer
    /// customizable (the Status tab has radio buttons instead of name fields); lamps.*.name is ignored.</summary>
    private static string SelectedModeName(string language, AgentStatus? status)
    {
        var selected = status?.Pc?.Selected;
        if (selected is not (4 or 5 or 6))
        {
            return L10n.Get(language, "status.modeNone");
        }

        var action = ActionMapper.DefaultActionForEndpoint(selected.Value);
        return L10n.Get(language, "settings.action." + action);
    }

    private async Task RefreshAsync()
    {
        if (_refreshing || _exiting)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var response = await _pipe.GetStatusAsync();
            var status = response?.Ok == true ? response.Status : null;
            if (status != null)
            {
                _lastStatus = status;
                var state = "connectedOn";
                if (status.Connection?.Connected != true)
                {
                    state = "disconnected";
                }
                else if (status.Pc?.Pending == true)
                {
                    state = "connectedPending";
                }
                else if (status.Pc?.Pc == false)
                {
                    state = "connectedOff";
                }

                ApplyTrayVisual(state);

                // A newly scheduled action (delay countdown started): balloon with the action name and remaining
                // seconds. The balloon is shown once per schedule; the tooltip/menu keep showing the countdown.
                var scheduled = status.Agent?.ScheduledAction;
                var scheduleKey = scheduled == null ? null : $"{scheduled}|{status.Agent?.ExecuteAtUtc:O}";
                if (scheduleKey != null && scheduleKey != _shownScheduleKey)
                {
                    _shownScheduleKey = scheduleKey;
                    NotifyScheduled(status, scheduled!, RemainingSeconds(status));
                }
                else if (scheduleKey == null)
                {
                    _shownScheduleKey = null;
                }

                var reset = status.Agent?.LastFactoryResetUtc;
                if (reset.HasValue && reset != _shownFactoryReset)
                {
                    _shownFactoryReset = reset;
                    if ((DateTime.UtcNow - reset.Value).TotalSeconds < 120)
                    {
                        NotifyFactoryReset(status);
                    }
                }
            }
            else
            {
                _lastStatus = null;
                _shownScheduleKey = null;
                ApplyTrayVisual("serviceUnavailable");
            }
        }
        catch (Exception ex)
        {
            _log.Error($"TRAY refresh error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void ApplyTrayVisual(string state)
    {
        var language = CurrentLanguage(_lastStatus);
        if (_state != state)
        {
            _state = state;
            _notifyIcon.Icon = state switch
            {
                "disconnected" => _iconDisconnected,
                "serviceUnavailable" => _iconUnavailable,
                _ => _iconConnected,
            };
            _log.Info($"TRAY state={state}");
        }

        string tooltip;
        var scheduledAction = state == "serviceUnavailable" ? null : _lastStatus?.Agent?.ScheduledAction;
        var pendingAction = state == "serviceUnavailable" ? null : _lastStatus?.Agent?.PendingAction;
        if (scheduledAction != null)
        {
            tooltip = T(language, "tray.tooltip.scheduled", ActionLabel(language, scheduledAction), RemainingSeconds(_lastStatus));
        }
        else if (pendingAction != null)
        {
            // The action is executing or awaiting OS confirmation (e.g. hibernate launched, waiting for Resume).
            tooltip = T(language, "tray.tooltip.actionPending", ActionLabel(language, pendingAction));
        }
        else if (state is "connectedOn" or "connectedOff" or "connectedPending")
        {
            // v0.4.0: name the active transport (USB / Wi‑Fi); other transports keep the v0.2.0 tooltip.
            var transport = _lastStatus?.Connection?.Transport;
            var tooltipKey = string.Equals(transport, "wifi", StringComparison.OrdinalIgnoreCase)
                ? "tray.tooltip.connectedWifi"
                : string.Equals(transport, "usb", StringComparison.OrdinalIgnoreCase)
                    ? "tray.tooltip.connectedUsb"
                    : "tray.tooltip.connectedMode";
            tooltip = T(language, tooltipKey, SelectedModeName(language, _lastStatus));
        }
        else
        {
            tooltip = T(language, state switch
            {
                "disconnected" => "tray.tooltip.disconnected",
                "serviceUnavailable" => "tray.tooltip.serviceUnavailable",
                _ => "tray.tooltip.disconnected",
            });
        }

        // Dev console: make it obvious in the tray that PC actions are simulated, not real.
        if (_lastStatus?.SimulatedPower == true && state != "serviceUnavailable")
        {
            tooltip = "DEV — " + tooltip;
        }

        if (tooltip.Length > 63)
        {
            tooltip = tooltip[..63];
        }

        _notifyIcon.Text = tooltip;
    }

    private void NotifyScheduled(AgentStatus status, string scheduled, int remaining)
    {
        var language = CurrentLanguage(status);
        try
        {
            var actionLabel = ActionLabel(language, scheduled);
            _log.Info($"TRAY balloon scheduled action={scheduled} remaining={remaining}s");
            _notifyIcon.ShowBalloonTip(
                7000,
                T(language, "tray.balloon.scheduled.title", actionLabel, remaining),
                T(language, "tray.balloon.scheduled.text", actionLabel, remaining),
                ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            _log.Warn($"TRAY balloon failed: {ex.Message}");
        }
    }

    private void NotifyFactoryReset(AgentStatus status)
    {
        var language = CurrentLanguage(status);
        try
        {
            _log.Info("TRAY balloon factory_reset shown");
            _notifyIcon.ShowBalloonTip(
                8000,
                T(language, "tray.balloon.factoryReset.title"),
                T(language, "tray.balloon.factoryReset.text"),
                ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            _log.Warn($"TRAY balloon failed: {ex.Message}");
        }
    }

    private void BuildMenu()
    {
        var language = CurrentLanguage(_lastStatus);
        _menu.Items.Clear();

        // v0.2.0 menu: Status (default), Settings, Update, Cancel (only while a countdown is running), Exit.
        // Manual PC actions live on the Status tab; the tray no longer mixes them with mode selection.
        var status = new ToolStripMenuItem(T(language, "tray.menu.status"))
        {
            Font = new Font(_menu.Font, FontStyle.Bold),
        };
        status.Click += (_, _) => ShowSettings(SettingsTab.Status);
        _menu.Items.Add(status);
        _menu.Items.Add(new ToolStripMenuItem(T(language, "tray.menu.settings"), null, (_, _) => ShowSettings(SettingsTab.Settings)));
        _menu.Items.Add(new ToolStripMenuItem(T(language, "tray.menu.update"), null, (_, _) => ShowSettings(SettingsTab.Update)));

        var scheduled = _lastStatus?.Agent?.ScheduledAction;
        if (scheduled != null)
        {
            var remaining = RemainingSeconds(_lastStatus);
            var cancel = new ToolStripMenuItem(T(language, "tray.menu.cancel", ActionLabel(language, scheduled), remaining))
            {
                Font = new Font(_menu.Font, FontStyle.Bold),
            };
            cancel.Click += async (_, _) => await CancelScheduledAsync();
            _menu.Items.Add(cancel);
        }

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem(T(language, "tray.menu.exit"), null, (_, _) => ExitApp()));
    }

    private async Task CancelScheduledAsync()
    {
        _log.Info("TRAY action cancel requested");
        try
        {
            var response = await _pipe.CancelActionAsync();
            if (response?.Ok == true)
            {
                _log.Info($"TRAY action cancelled action={response.Action} detail={response.Detail}");
                _shownScheduleKey = null;
                await RefreshAsync();
                return;
            }

            ShowError(response?.Error ?? "service_unavailable", response?.Detail);
        }
        catch (Exception ex)
        {
            _log.Error($"TRAY action cancel failed: {ex.GetType().Name}: {ex.Message}");
            ShowError("internal", null);
        }
    }

    private void ShowError(string error, string? detail)
    {
        var language = CurrentLanguage(_lastStatus);
        var text = LocalizeError(language, error, detail);
        DialogForm.ShowMessage(
            _settingsForm is { Visible: true } ? _settingsForm : null,
            T(language, "dialog.title"),
            text,
            T(language, "dialog.ok"));
    }

    internal static string LocalizeError(string language, string error, string? detail)
    {
        string[] candidates;
        if (!string.IsNullOrWhiteSpace(detail))
        {
            candidates = detail.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        else
        {
            candidates = new[] { error };
        }

        foreach (var candidate in candidates)
        {
            var key = "error." + candidate;
            if (L10n.HasKey(language, key))
            {
                return L10n.Get(language, key);
            }
        }

        if (L10n.HasKey(language, "error." + error))
        {
            return L10n.Get(language, "error." + error);
        }

        // Composite details like "save_failed" are not shown raw to the user.
        return L10n.Get(language, "error.internal");
    }

    private void ShowSettings(SettingsTab tab = SettingsTab.Status)
    {
        if (_exiting)
        {
            return;
        }

        if (_settingsForm != null && !_settingsForm.IsDisposed)
        {
            _settingsForm.ShowTab(tab);
            if (!_settingsForm.Visible)
            {
                _settingsForm.Show();
            }

            if (_settingsForm.WindowState == FormWindowState.Minimized)
            {
                _settingsForm.WindowState = FormWindowState.Normal;
            }

            _settingsForm.Activate();
            _settingsForm.BringToFront();
            return;
        }

        _log.Info("TRAY settings opened");
        // v0.7.7: the last background-check snapshot opens with the window (status line / "Update agent").
        var form = new SettingsForm(_pipe, _dataDir, _log, () => _ = RefreshAsync(), tab, _mockFlash, _mockFlashScenario, _updateAvailability);
        _settingsForm = form;
        form.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_settingsForm, form))
            {
                _settingsForm = null;
            }
        };
        form.Show();
        form.Activate();
    }

    private void OpenLogs()
    {
        var language = CurrentLanguage(_lastStatus);
        var logsDir = AppPaths.LogsDirectory(_dataDir);
        try
        {
            Directory.CreateDirectory(logsDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{logsDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error($"TRAY open logs failed: {ex.Message}");
            DialogForm.ShowMessage(_settingsForm is { Visible: true } ? _settingsForm : null, T(language, "dialog.title"), T(language, "error.logs_missing"), T(language, "dialog.ok"));
        }
    }

    private void OpenConfig()
    {
        var language = CurrentLanguage(_lastStatus);
        var path = AppPaths.ConfigPath(_dataDir);
        if (!File.Exists(path))
        {
            DialogForm.ShowMessage(_settingsForm is { Visible: true } ? _settingsForm : null, T(language, "dialog.title"), T(language, "error.config_missing"), T(language, "dialog.ok"));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error($"TRAY open config failed: {ex.Message}");
            DialogForm.ShowMessage(_settingsForm is { Visible: true } ? _settingsForm : null, T(language, "dialog.title"), T(language, "error.read_failed"), T(language, "dialog.ok"));
        }
    }

    private void ShowSignalLoop()
    {
        while (!_exiting)
        {
            try
            {
                if (_showSignal.WaitOne(400))
                {
                    _ui.Post(_ => ShowSettings(SettingsTab.Status), null);
                }
            }
            catch
            {
                break;
            }
        }
    }

    private async void ExitApp()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _log.Info("TRAY exit requested");
        _timer.Stop();
        _updateStartTimer?.Stop();
        _updateTimer?.Stop();

        // v0.7.16: "Exit" bypasses the window's OnFormClosing, so the settings window is asked to save its
        // pending valid edits first (the autosave is debounced and a last-second edit may still be pending). The wait is
        // bounded: an explicit tray exit must not hang on a dead service; an invalid value cannot be saved and is not
        // retried here — the user still exits (logged below). The window is closed and the tray disposed on the UI
        // thread via _ui.Post (FinishExit).
        var form = _settingsForm;
        if (form != null)
        {
            try
            {
                var flush = form.FlushPendingForExitAsync();
                var finished = await Task.WhenAny(flush, Task.Delay(2000));
                if (ReferenceEquals(finished, flush))
                {
                    _log.Info($"TRAY exit: pending settings flushed={await flush}");
                }
                else
                {
                    _log.Info("TRAY exit: pending settings flush timed out; exiting without waiting further");
                }
            }
            catch (Exception ex)
            {
                _log.Info($"TRAY exit: pending settings flush failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        _ui.Post(_ => FinishExit(), null);
    }

    private void FinishExit()
    {
        try
        {
            _settingsForm?.ForceClose();
        }
        catch
        {
            // ignore
        }

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _exiting = true;
            try
            {
                _timer.Stop();
                _timer.Dispose();
                _updateStartTimer?.Stop();
                _updateStartTimer?.Dispose();
                _updateTimer?.Stop();
                _updateTimer?.Dispose();
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _menu.Dispose();
            }
            catch
            {
                // ignore
            }
        }

        base.Dispose(disposing);
    }
}
