using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Connectivity;
using AlicePC.Firmware;
using AlicePC.Localization;
using AlicePC.Protocol;
using AlicePC.SystemIntegration;
using AlicePC.Update;

namespace AlicePC.Tray;

internal enum SettingsTab
{
    Status = 0,
    Pairing = 1,
    Settings = 2,
    System = 3,
    Update = 4,
}

/// <summary>
/// Agent window (v0.2.0): four tabs — "Status" (default), "Settings", "System settings", "Update".
/// Status: connection/PC state, the selected shutdown mode line and three radio buttons (v0.5.0: no renaming;
/// a click sends @A|SELECT to the dongle; the endpoint→action mapping is fixed: 4 hibernate, 5 sleep,
/// 6 shutdown) plus the delay countdown/cancel from 0.1.3 (manual action buttons were removed in 0.5.0).
/// Settings: everything automatic by default (COM auto, WOL MAC
/// auto-detect, HID, delay, language, logs/config), manual COM only here. System settings: powercfg/registry
/// settings applied by the service through allowlisted pipe commands with confirmation and read-back (read-only
/// in the dev console). Update: current versions and the updater placeholder (full updater is ).
/// </summary>
internal sealed class SettingsForm : Form
{
    private const int FormWidth = 1040;
    private const int PageWidth = FormWidth - 32;
    private const int MarginX = 24;
    private const int ContentWidth = 940;
    private const int RowH = 30;
    private const int ButtonH = 34;
    // v0.7.2: full width of the OTA progress bar (the bar stays Visible; width 0 = the empty idle row).
    private const int UpdateBarWidth = 400;

    private static readonly (string Action, string Key)[] ModeDefinitions =
    {
        ("hibernate", "settings.action.hibernate"),
        ("sleep", "settings.action.sleep"),
        ("shutdown", "settings.action.shutdown"),
    };

    private static readonly (string Key, string LocalizationKey)[] HidKeyItems =
    {
        ("SPACE", "settings.hid.key.space"),
        ("ESC", "settings.hid.key.esc"),
        ("RCLICK", "settings.hid.key.rclick"),
        ("NONE", "settings.hid.key.none"),
    };

    private readonly PipeClient _pipe;
    private readonly string _dataDir;
    private readonly ILogger _log;
    private readonly Action _onSaved;
    private SettingsTab _initialTab;
    private readonly bool _mockFlash;
    private readonly string? _mockFlashScenario;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 800 };
    // v0.7.16: the Settings tab saves automatically (no Save button, no shared footer). _autosave owns the
    // form revision / dirty / saving state (SettingsAutosaveRules in AlicePC.Core); _autosaveTimer is the debounce.
    private readonly SettingsAutosaveState _autosave = new();
    private readonly System.Windows.Forms.Timer _autosaveTimer = new();
    private Task<bool>? _saveInFlightTask;
    private bool _closingInProgress;
    // v0.7.16 (review m1): the last autosave pass saw the service/config unavailable and is waiting for it;
    // RefreshStatusAsync restarts the save promptly (with a fresh backoff) when the service is back.
    private bool _autosaveAwaitingService;

    private AgentConfig _config = AgentConfig.CreateDefault();
    private AgentStatus? _status;
    private SystemSettingsSnapshot? _systemStatus;
    private string _lang = L10n.English;
    private bool _built;
    private bool _loading = true;
    private bool _allowClose;
    private bool _busy;
    private bool _configFromService;
    private bool _serviceAvailable;
    private bool _devSimulated;
    private bool _systemLoading;
    private string _adapterSignature = string.Empty;
    private List<AdapterStatus> _adapters = new();
    private readonly Dictionary<int, RadioButton> _modeRadios = new();
    private bool _syncingModeRadios;
    private bool _modeSelecting;
    private int? _pendingModeEndpoint;
    private string? _modeNoteText;
    private bool _modeNoteError;
    // v0.7.2: (control, extra condition) pairs applied by UpdateEnabledState with the busy-focus rule.
    private readonly List<(Control Control, bool Extra)> _systemEnabledControls = new();

    // chrome
    private TableLayoutPanel _root = null!;
    private FlowLayoutPanel _banners = null!;
    private Label _banner = null!;
    private Label _devBanner = null!;
    private TabControl _tabs = null!;
    private TabPage _pageStatus = null!;
    private TabPage _pagePairing = null!;
    private TabPage _pageSettings = null!;
    private TabPage _pageSystem = null!;
    private TabPage _pageUpdate = null!;
    private Label _lblSaveState = null!;

    // status tab
    private Label _lblConnection = null!;
    private Label _lblPort = null!;
    private Label _lblWifiHint = null!;
    private Label _lblFirmware = null!;
    private Label _lblPc = null!;
    private Label _lblService = null!;
    private Label _lblModeLine = null!;
    private Label _lblModeNote = null!;
    private Label _lblCountdown = null!;
    private Button _btnCancelAction = null!;
    // v0.7.1: the scheduled-action banner (countdown + remaining bar + "Cancel action") sits at the top of the
    // Status block; when no action is scheduled the banner is hidden and every block below moves up (no empty gap).
    // v0.7.1 (M1): the layout state is in StatusActionBannerLayout — the panel is created hidden with its slot
    // reserved, and the first refresh (window opened while an action is already scheduled) must still make it visible;
    // setting Visible only on a layout change left an empty 58 px gap and no "Cancel action" button.
    private Panel _pnlStatusAction = null!;
    private Panel _pnlActionBarBg = null!;
    private Panel _pnlActionBarFill = null!;
    private int _statusActionTop;
    private int _statusActionHeight;
    private readonly StatusActionBannerLayout _statusActionBanner = new();
    private readonly List<(Control Control, int Top)> _statusBelowAction = new();
    // v0.6.0: Status hint about renaming the "bulbs" + the persistent pairing QR block.
    private Label _lblModeRenameHint = null!;
    private PictureBox _picStatusQr = null!;
    private Label _lblStatusQrCode = null!;
    private Label _lblStatusQrHint = null!;
    private Label _lblStatusQrNote = null!;
    // v0.6.0: "Pairing" tab state.
    private Label _lblPairState = null!;
    private Label _lblPairResult = null!;
    private Label _lblPairFullHint = null!;
    private Button _btnPairOpen = null!;
    private Button _btnPairRefresh = null!;
    private Button _btnPairResetPairing = null!;
    private Button _btnPairResetFull = null!;
    private Label _lblPairQrTitle = null!;
    private PictureBox _picPairQr = null!;
    private Label _lblPairQrCode = null!;
    private Label _lblPairQrHint = null!;
    private Label _lblPairQrNote = null!;
    // v0.7.1: the Pairing tab is composed of a fixed status card + a fixed actions slot, followed by dynamic
    // blocks (result line, QR block, collapsible Details) that are positioned by ApplyPairingLayout().
    private Panel _pnlPairStatus = null!;
    private Label _lblPairStateIcon = null!;
    private Label _lblPairStateSub = null!;
    private Panel _pnlPairBarBg = null!;
    private Panel _pnlPairBarFill = null!;
    private Panel _pnlPairOld = null!;
    private Panel _pnlPairActions = null!;
    private Button _btnPairGoUpdate = null!;
    private Image? _pairQrImage;
    private int _pairActionsTop;
    private int _pairActionsHeight;
    private int _pairQrBlockHeight;
    private int _pairQrTextX;
    private bool _pairShowQrNow;
    private bool _pairOldFirmwareNow;
    private string? _pairLayoutKey;
    private PairingInfo? _pairing;
    private bool _pairLoaded;
    private bool _pairOffline;
    private bool _pairAfterResetOk;
    private bool _pairSuppressAutoQr;
    private bool _pairActionBusy;
    private bool _pairShowQr;
    private string? _pairResultText;
    private bool _pairResultError;
    private DateTime _pairLastPollUtc = DateTime.MinValue;
    private string? _pairLastUiStateLog;

    // settings tab
    private CheckBox _chkWolEnabled = null!;
    private ComboBox _cmbAdapter = null!;
    private TextBox _txtMac = null!;
    private Button _btnDetectMac = null!;
    private Label _lblWolDetected = null!;
    private Button _btnTestWol = null!;
    private Label _lblTestResult = null!;
    private CheckBox _chkHidEnabled = null!;
    private ComboBox _cmbHidKey = null!;
    private ComboBox _cmbLang = null!;
    private ComboBox _cmbPortMode = null!;
    private TextBox _txtPort = null!;
    private CheckBox _chkPortProbe = null!;
    private NumericUpDown _numDelay = null!;
    private Button _btnOpenLogs = null!;
    private Button _btnOpenConfig = null!;
    // v0.4.0: Wi‑Fi fallback (reserve transport)
    private CheckBox _chkWifiEnabled = null!;
    private TextBox _txtWifiHost = null!;
    private TextBox _txtWifiPort = null!;
    private Label _lblWifiAccess = null!;
    private Label _lblWifiState = null!;
    private Label _lblWifiFound = null!;
    private Button _btnWifiFind = null!;
    private Button _btnWifiRebind = null!;

    // system tab (dynamic)
    private ComboBox? _sysPowerAc;
    private ComboBox? _sysPowerDc;
    private ComboBox? _sysSleepAc;
    private ComboBox? _sysSleepDc;
    private ComboBox? _sysLidAc;
    private ComboBox? _sysLidDc;
    private Button? _btnSysRefresh;

    // update tab (v0.3.0: firmware updater / OTA)
    private Label _lblUpdateAgent = null!;
    private Label _lblUpdateFirmware = null!;
    private Label _lblUpdateConnection = null!;
    private Label _lblUpdateOta = null!;
    private Label _lblOtaUsbOnly = null!;
    private Button _btnUpdateCheck = null!;
    private Button _btnUpdateFile = null!;
    private Button _btnUpdateAgent = null!;
    // v0.7.9: "Update agent from file..." — starts a Setup the user already has; the feed is only used
    // to verify it (match -> launch, mismatch with a known feed -> refusal, no feed -> warning + confirmation).
    private Button _btnUpdateAgentFile = null!;
    private Button _btnUpdateApply = null!;
    private Button _btnUpdateAbort = null!;
    // v0.7.9 (UX): ONE board-wizard button for both modes — the mode ("New board" / "Restore my board") is
    // chosen inside the wizard; the old pair of buttons opened the same wizard with the same image/segments.
    private Button _btnFlash = null!;
    private Label _lblUpdateAvailable = null!;
    private CheckBox _chkReinstall = null!;
    private Label _lblUpdateProgress = null!;
    private ProgressBar _barUpdate = null!;
    private OtaStatus? _otaStatus;
    private UpdateCandidate? _updateCandidate;
    private bool _otaPolling;
    // v0.7.7: GitHub feed state — the newest agent build known from updates/agent.json, the firmware
    // version available from the firmware feed, and whether each check was definite (false after a failed fetch:
    // the status line then claims nothing / keeps the last known update). The tray passes its last
    // background-check snapshot in, so the window opens already knowing about available updates.
    private AgentUpdateInfo? _agentUpdate;
    // v0.7.9: the latest parsed agent feed entry even when it is not newer than the installed agent —
    // "Update agent from file..." verifies the picked Setup against it (size + SHA-256). Null = no feed answer
    // (offline / parse error): the file cannot be verified and the user is warned before it may be launched.
    private AgentUpdateInfo? _agentFeedInfo;
    // v0.7.9: throttles the "Downloading: NN% (X / Y)" status-line refreshes (at most ~5 per second; the
    // final 100% is always shown).
    private DateTime _lastAgentProgressUtc = DateTime.MinValue;
    private string? _firmwareAvailable;
    private bool _agentCheckKnown;
    private bool _firmwareCheckKnown;
    // v0.7.7 (user decision 31.12 ~11:30): the Update tab has NO log text box any more. The status line
    // (_lblUpdateAvailable) shows the availability summary or the last result/error; the OTA progress caption keeps
    // progress and terminal states; details/errors also appear in dialogs (manual actions) and in tray.log.
    private string? _updateMessage;
    private Color _updateMessageColor = UiTheme.Muted;
    private bool _checking;
    // v0.7.3: a terminal OTA result (done/failed/aborted) stays on the progress line while the user is on
    // the Update tab (no timeout) and is dismissed for good when the user leaves the tab, minimizes the window or
    // starts a new check/update; a terminal status merely read back later does not bring the bar back.
    private bool _otaTerminalVisible;

    private sealed record UpdateCandidate(string Path, string Version, long Size, string Sha256, bool FromManifest, string MinVersion = "", bool Reinstall = false);

    public SettingsForm(PipeClient pipe, string dataDir, ILogger log, Action onSaved, SettingsTab initialTab = SettingsTab.Status, bool mockFlash = false, string? mockFlashScenario = null, UpdateAvailability? initialAvailability = null)
    {
        _pipe = pipe;
        _dataDir = dataDir;
        _log = log;
        _onSaved = onSaved;
        _initialTab = initialTab;
        _mockFlash = mockFlash;
        _mockFlashScenario = mockFlashScenario;
        // v0.7.7: the tray's last background availability snapshot (if any) — the window opens with it.
        if (initialAvailability != null)
        {
            _agentUpdate = initialAvailability.Agent;
            _agentFeedInfo = initialAvailability.AgentLatest ?? initialAvailability.Agent;
            _firmwareAvailable = initialAvailability.Firmware?.Version;
            _agentCheckKnown = initialAvailability.AgentChecked;
            _firmwareCheckKnown = initialAvailability.FirmwareChecked;
        }

            Text = "Smart PC";
        Icon = TrayIcons.App;
        Font = UiTheme.Font;
        BackColor = Color.White;
        ForeColor = UiTheme.Text;
        StartPosition = FormStartPosition.CenterScreen;
        // v0.7.6 (; user report 31.12 ~01:55): a normal taskbar window — the second click on its taskbar button
        // minimizes it (and the caption gets the minimize button). FixedDialog carried no WS_MINIMIZEBOX, so the click
        // never minimized; FixedSingle + MinimizeBox=true adds the minimize box while MaximizeBox=false keeps the
        // window non-maximizable (the size, CenterScreen position and ShowInTaskbar are unchanged).
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = WindowChromeRules.MaximizeBox;
        MinimizeBox = WindowChromeRules.MinimizeBox;
        ShowInTaskbar = WindowChromeRules.ShowInTaskbar;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        var workHeight = Screen.PrimaryScreen?.WorkingArea.Height ?? 900;
        ClientSize = new Size(FormWidth, Math.Min(880, Math.Max(640, workHeight - 80)));
        DoubleBuffered = true;

        _timer.Tick += async (_, _) => await RefreshStatusAsync();
        // v0.7.16: the autosave debounce timer (the delay is chosen per changed field in MarkDirty).
        _autosaveTimer.Interval = SettingsAutosaveRules.ImmediateDelayMs;
        _autosaveTimer.Tick += async (_, _) =>
        {
            _autosaveTimer.Stop();
            await RunAutosaveAsync();
        };
        // v0.7.3: minimizing the window dismisses the finished-OTA progress line; restoring it does not
        // bring the result back (only a run that is actually in progress is shown again).
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                _otaTerminalVisible = false;
                if (_built)
                {
                    UpdateOtaUi();
                }
            }
        };
        Shown += async (_, _) =>
        {
            _timer.Start();
            await LoadAsync();
        };
    }

    private string T(string key, params object?[] args) => L10n.Get(_lang, key, args);

    // v0.7.2: each "allowed" rule has an Idle twin without the transient _busy flag; UpdateEnabledState /
    // UpdatePairingUi / UpdateOtaUi pass both to BusyFocusRules.EffectiveEnabled, so the control that has focus keeps
    // its enabled state while its own action runs (otherwise disabling it moved focus to a far control and the
    // AutoScroll page jumped). All other conditions stay in both twins, so the invariants are unchanged.
    private bool ConfigEditableIdle => _configFromService;
    private bool ConfigEditable => ConfigEditableIdle && !_busy;

    private bool SystemApplyAllowedIdle => _built && _serviceAvailable && _configFromService && !_devSimulated && _systemStatus?.ReadOnly != true;
    private bool SystemApplyAllowed => SystemApplyAllowedIdle && !_busy;

    /// <summary>Selects a tab (tray menu: Status / Settings / Update). While the window is still loading the tab is remembered.</summary>
    public void ShowTab(SettingsTab tab)
    {
        _initialTab = tab;
        if (!_built || _tabs == null || _tabs.IsDisposed)
        {
            return;
        }

        _tabs.SelectedIndex = Math.Clamp((int)tab, 0, 4);
        if (tab == SettingsTab.System && _systemStatus == null && !_systemLoading)
        {
            _ = RefreshSystemStatusAsync();
        }

        if (tab == SettingsTab.Pairing)
        {
            _ = RefreshPairingAsync(force: true);
        }

        if (tab == SettingsTab.Update)
        {
            ResetUpdateScroll();
            // v0.7.8 (m4 of the 0.7.7 review): showing an already-open window straight on the Update tab (the index
            // may not change, so SelectedIndexChanged does not fire) with a known newer firmware and no verified
            // candidate also needs the full check — otherwise "Update firmware" stays disabled until "Check for updates".
            if (_firmwareAvailable != null && _updateCandidate == null && !_busy && !_otaPolling && _serviceAvailable && _configFromService)
            {
                _ = CheckUpdatesAsync();
            }
        }

        UpdateStatusUi();
    }

    /// <summary>v0.7.0: the Update tab opens scrolled to the first tabbable control (the update-source text box), which
    /// hides the "Current versions" rows. Reset the scroll to the top once focus/scroll has been processed (the
    /// source box is still visible then), both on --tab update and when the tab is selected by the user.</summary>
    private void ResetUpdateScroll()
    {
        if (!_built || _pageUpdate == null || _pageUpdate.IsDisposed)
        {
            return;
        }

        _pageUpdate.BeginInvoke(new Action(() =>
        {
            if (!_pageUpdate.IsDisposed)
            {
                _pageUpdate.AutoScrollPosition = new Point(0, 0);
            }
        }));
    }

    public void ForceClose()
    {
        _autosaveTimer.Stop();
        _allowClose = true;
        Close();
    }

    /// <summary>v0.7.16: the tray "Exit" path (TrayAppContext.ExitApp) asks the form to save its pending valid
    /// edits before the process leaves — ForceClose itself bypasses OnFormClosing. Waits for an in-flight request and
    /// saves the latest state again when needed. Returns false when the pending input is invalid, the service is
    /// unavailable or a save fails; the caller still exits (an explicit tray exit) and logs the outcome. The caller
    /// bounds the wait so a dead service cannot hang the tray; a request still in flight after ForceClose is ignored
    /// (SaveConfigCoreAsync checks _allowClose / IsDisposed before touching the UI).</summary>
    public async Task<bool> FlushPendingForExitAsync()
    {
        if (!_built || IsDisposed || (!_autosave.Dirty && _saveInFlightTask is not { IsCompleted: false }))
        {
            return true;
        }

        _autosaveTimer.Stop();
        _closingInProgress = true;
        _busy = true;
        UpdateEnabledState();
        try
        {
            return await FlushAllPendingSavesAsync();
        }
        finally
        {
            _closingInProgress = false;
            _busy = false;
            if (!IsDisposed)
            {
                UpdateEnabledState();
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing)
        {
            _autosaveTimer.Stop();
            return;
        }

        if (_allowClose || !_built)
        {
            _autosaveTimer.Stop();
            return;
        }

        // v0.7.16: the window has no "Save"/"Close" buttons — it is closed with the X button / Alt+F4 (or
        // the tray "Exit"). Pending valid edits are saved first (waiting for a request already in flight, then saving
        // the latest state); only when saving is impossible right now (invalid input, service unavailable, another
        // action is running) the user is asked whether to stay (default) or close without saving.
        var decision = SettingsAutosaveRules.CloseDecision(_autosave.Dirty, _busy, _serviceAvailable, _configFromService);
        if (decision == SettingsCloseDecision.Close)
        {
            _autosaveTimer.Stop();
            return;
        }

        e.Cancel = true;
        if (_closingInProgress)
        {
            return;
        }

        _closingInProgress = true;
        _ = CloseAfterAutosaveAsync(decision);
    }

    /// <summary>v0.7.16: the close handler: wait for the in-flight save, save the latest valid state, then
    /// close. When that is not possible the existing dialog is shown with "Stay" (default) and "Close without saving"
    /// — there is no "Save" button in the dialog (the window has no Save button at all any more).</summary>
    private async Task CloseAfterAutosaveAsync(SettingsCloseDecision decision)
    {
        var saved = false;
        if (decision == SettingsCloseDecision.FlushThenClose)
        {
            _autosaveTimer.Stop();
            // The rest of the form is disabled while the close-time save is in flight (the focused control stays
            // enabled by BusyFocusRules). A change made there is still tracked (MarkDirty bumps the revision); no
            // separate timer is armed during the flush, and FlushAllPendingSavesAsync re-checks the revision (a
            // Superseded request leaves the state dirty) so the latest state is saved before the window closes.
            _busy = true;
            UpdateEnabledState();
            try
            {
                saved = await FlushAllPendingSavesAsync() && !_autosave.Dirty;
            }
            finally
            {
                _busy = false;
                if (!IsDisposed)
                {
                    UpdateEnabledState();
                }
            }
        }

        _closingInProgress = false;
        if (saved)
        {
            _allowClose = true;
            Close();
            return;
        }

        var choice = DialogForm.Show(
            this,
            T("dialog.title"),
            T("dialog.unsaved"),
            new[] { new DialogChoice(T("dialog.closeWithoutSaving"), Primary: true), new DialogChoice(T("dialog.stay"), Cancel: true) },
            defaultIndex: 1);
        if (choice == 0)
        {
            _autosaveTimer.Stop();
            _autosave.Discard();
            _allowClose = true;
            Close();
            return;
        }

        // Stay: keep the pending edits so they are not lost; the autosave retries once the input is fixed / the service
        // is back (or the user edits again).
        if (_autosave.Dirty)
        {
            ScheduleAutosave(SettingsAutosaveRules.ImmediateDelayMs);
        }
    }

    // ------------------------------------------------------------------ loading

    private async Task LoadAsync()
    {
        _loading = true;
        try
        {
            var cfgResponse = await _pipe.GetConfigAsync();
            _configFromService = cfgResponse?.Ok == true && cfgResponse.Config != null;
            AgentConfig? cfg = _configFromService ? cfgResponse!.Config : null;
            if (cfg == null)
            {
                try
                {
                    new ConfigStore(_dataDir).TryRead(out cfg);
                }
                catch
                {
                    cfg = null;
                }
            }

            _config = cfg ?? AgentConfig.CreateDefault();
            _config = ConfigNormalizer.Normalize(_config, strict: false).Config;
            _lang = L10n.ResolveLanguage(_config.Language, CultureInfo.CurrentUICulture);

            if (_configFromService)
            {
                var statusResponse = await _pipe.GetStatusAsync();
                _status = statusResponse?.Ok == true ? statusResponse.Status : null;
            }
            else
            {
                _status = null;
            }

            _devSimulated = _status?.SimulatedPower == true;
            _serviceAvailable = _configFromService && _status != null;
            _loading = false;
            BuildUi((int)_initialTab);
        }
        catch (Exception ex)
        {
            _log.Error($"SETTINGS load failed: {ex.GetType().Name}: {ex.Message}");
            _serviceAvailable = false;
            _status = null;
            _configFromService = false;
            _loading = false;
            BuildUi((int)_initialTab);
        }
        finally
        {
            _loading = false;
            _built = true;
            Text = T("settings.title");
            UpdateStatusUi();
            if (_tabs.SelectedTab == _pageSystem)
            {
                _ = RefreshSystemStatusAsync();
            }

            if (_tabs.SelectedTab == _pagePairing)
            {
                _ = RefreshPairingAsync(force: true);
            }

            // v0.7.7 / v0.7.8 (m4 of the 0.7.7 review): the tray's background check already knows a newer
            // firmware; the Update tab needs the full check (manifest + verified image) to arm "Update firmware".
            // LoadAsync runs after BuildUi has selected the initial tab — SelectedIndexChanged is subscribed after that
            // first selection and does not fire for it — so the first open straight on "Update" is handled here.
            if ((_initialTab == SettingsTab.Update || _tabs.SelectedTab == _pageUpdate) && _firmwareAvailable != null &&
                _updateCandidate == null && !_busy && !_otaPolling && _serviceAvailable && _configFromService)
            {
                _ = CheckUpdatesAsync();
            }
        }
    }

    // ------------------------------------------------------------------ UI construction

    private void BuildUi(int tabIndex)
    {
        SuspendLayout();
        _built = false;
        _loading = true;
        _modeRadios.Clear();
        _syncingModeRadios = false;
        _modeSelecting = false;
        _pendingModeEndpoint = null;
        _modeNoteText = null;
        _modeNoteError = false;
        _systemEnabledControls.Clear();
        _adapterSignature = string.Empty;

        Controls.Clear();
        _root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(16, 8, 16, 8),
            BackColor = Color.White,
            Margin = new Padding(0),
        };
        _root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52F));
        _root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        Controls.Add(_root);

        // header
        var header = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0), BackColor = Color.White };
        try
        {
            var iconBitmap = TrayIcons.App.ToBitmap();
            header.Controls.Add(new PictureBox
            {
                Image = iconBitmap,
                Size = new Size(40, 40),
                Location = new Point(0, 2),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.Transparent,
            });
        }
        catch
        {
            // icon is cosmetic
        }

        header.Controls.Add(new Label
        {
            Text = T("app.name"),
            Font = UiTheme.FontTitle,
            ForeColor = UiTheme.Text,
            AutoSize = true,
            Location = new Point(52, 6),
            BackColor = Color.Transparent,
        });
        header.Controls.Add(new Label
        {
            Text = T("settings.version", BuildInfo.Version),
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.Muted,
            AutoSize = false,
            Size = new Size(320, 22),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(PageWidth - 8 - 320, 14),
            BackColor = Color.White,
        });
        _root.Controls.Add(header, 0, 0);

        // banners (service unavailable / dev mode)
        _banners = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0),
            Padding = new Padding(0),
            BackColor = Color.White,
        };
        var bannerText = T("settings.serviceUnavailableBanner");
        _banner = new Label
        {
            Text = bannerText,
            Font = UiTheme.Font,
            ForeColor = Color.FromArgb(185, 28, 28),
            BackColor = Color.FromArgb(254, 242, 242),
            AutoSize = false,
            Width = PageWidth - 8,
            Height = MeasureWrappedHeight(bannerText, UiTheme.Font, PageWidth - 28) + 18,
            Padding = new Padding(10, 7, 10, 7),
            Margin = new Padding(0, 0, 0, 6),
            Visible = false,
        };
        var devText = T("settings.devBanner");
        _devBanner = new Label
        {
            Text = devText,
            Font = UiTheme.Font,
            ForeColor = Color.FromArgb(146, 64, 14),
            BackColor = Color.FromArgb(255, 251, 235),
            AutoSize = false,
            Width = PageWidth - 8,
            Height = MeasureWrappedHeight(devText, UiTheme.Font, PageWidth - 28) + 18,
            Padding = new Padding(10, 7, 10, 7),
            Margin = new Padding(0, 0, 0, 6),
            Visible = false,
        };
        _banners.Controls.Add(_banner);
        _banners.Controls.Add(_devBanner);
        _root.Controls.Add(_banners, 0, 1);

        // tabs
        _tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Font = UiTheme.Font,
            Margin = new Padding(0, 2, 0, 2),
            Padding = new Point(18, 6),
        };
        _pageStatus = CreatePage(T("tab.status"));
        _pagePairing = CreatePage(T("tab.pairing"));
        _pageSettings = CreatePage(T("tab.settings"));
        // v0.7.16: the window has no footer any more (no Save / Close buttons). The autosave status is part
        // of the Settings tab: the tab page hosts a scrollable content panel plus a fixed status row (BuildSettingsPage).
        _pageSettings.AutoScroll = false;
        _pageSettings.Padding = new Padding(0);
        _pageSystem = CreatePage(T("tab.system"));
        _pageUpdate = CreatePage(T("tab.update"));
        _tabs.TabPages.Add(_pageStatus);
        _tabs.TabPages.Add(_pagePairing);
        _tabs.TabPages.Add(_pageSettings);
        _tabs.TabPages.Add(_pageSystem);
        _tabs.TabPages.Add(_pageUpdate);
        _root.Controls.Add(_tabs, 0, 2);

        BuildStatusPage();
        BuildPairingPage();
        BuildSettingsPage();
        _pageSystem.Controls.Clear();
        BuildUpdatePage();

        _tabs.SelectedIndex = Math.Clamp(tabIndex, 0, 4);
        _tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (!_built || _loading)
            {
                return;
            }

            if (_tabs.SelectedTab == _pageSystem && _systemStatus == null && !_systemLoading)
            {
                await RefreshSystemStatusAsync();
            }

            if (_tabs.SelectedTab == _pagePairing)
            {
                await RefreshPairingAsync(force: true);
            }

            if (_tabs.SelectedTab == _pageUpdate)
            {
                ResetUpdateScroll();
                // v0.7.7: a newer firmware is already known from the background check — run the full
                // check once so the verified image is prepared and "Update firmware" becomes usable.
                if (_firmwareAvailable != null && _updateCandidate == null && !_busy && !_otaPolling && _serviceAvailable && _configFromService)
                {
                    _ = CheckUpdatesAsync();
                }
            }
            else
            {
                // v0.7.3: leaving the Update tab dismisses the finished-OTA progress line for good; coming
                // back does not show the old terminal state again (UpdateStatusUi below repaints the line hidden).
                _otaTerminalVisible = false;
            }

            UpdateStatusUi();
        };

        _loading = false;
        _built = true;
        ResumeLayout(true);
    }

    private TabPage CreatePage(string title) => new(title)
    {
        BackColor = Color.White,
        AutoScroll = true,
        Padding = new Padding(MarginX, 12, MarginX, 12),
        UseVisualStyleBackColor = false,
        Margin = new Padding(0),
    };

    private int AddSectionTitle(Control parent, int x, int y, string text)
    {
        var label = new Label
        {
            Text = text,
            Font = UiTheme.FontSection,
            ForeColor = UiTheme.Accent,
            AutoSize = true,
            Location = new Point(x, y),
            BackColor = Color.White,
        };
        parent.Controls.Add(label);
        return y + label.PreferredSize.Height + 6;
    }

    private Label AddStatusPair(Control parent, int labelX, int y, int labelW, int valueX, int valueW, string labelText)
    {
        var title = new Label
        {
            Text = labelText,
            Font = UiTheme.Font,
            ForeColor = UiTheme.Muted,
            AutoSize = false,
            Size = new Size(labelW, 24),
            Location = new Point(labelX, y),
            BackColor = Color.White,
        };
        parent.Controls.Add(title);
        var value = new Label
        {
            Text = "—",
            Font = UiTheme.Font,
            ForeColor = UiTheme.Text,
            AutoSize = false,
            Size = new Size(valueW, 24),
            Location = new Point(valueX, y),
            AutoEllipsis = true,
            BackColor = Color.White,
        };
        value.Tag = title; // v0.4.0: lets UpdateStatusUi retitle the row (e.g. "COM-порт:" → "Адрес:" over Wi‑Fi)
        parent.Controls.Add(value);
        return value;
    }

    private Label AddInlineLabel(Control parent, int x, int y, int width, string text, Font font, Color color)
    {
        var label = new Label
        {
            Text = text,
            Font = font,
            ForeColor = color,
            AutoSize = false,
            Size = new Size(width, 24),
            Location = new Point(x, y),
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.White,
        };
        parent.Controls.Add(label);
        return label;
    }

    private Label AddWrappedLabel(Control parent, Point location, int width, string text, Font font, Color color)
    {
        var height = MeasureWrappedHeight(text, font, width);
        var label = new Label
        {
            Text = text,
            Font = font,
            ForeColor = color,
            AutoSize = false,
            Size = new Size(width, height + 2),
            Location = location,
            BackColor = Color.White,
        };
        parent.Controls.Add(label);
        return label;
    }

    private static int MeasureWrappedHeight(string text, Font font, int width)
    {
        // v0.7.1: measure the way a Label actually renders (its default padding, no NoPadding). With NoPadding a
        // line that exactly filled the width was counted as one line while the label wrapped it to two and clipped the
        // second one (seen on the English QR note in the Pairing tab: "... show the QR" was cut). A small margin absorbs
        // rounding at other DPI; labels below are always laid out from the returned height, so a taller label never
        // overlaps the next block.
        var measured = TextRenderer.MeasureText(text, font, new Size(Math.Max(16, width - 4), int.MaxValue), TextFormatFlags.WordBreak);
        return Math.Max(16, measured.Height + 2);
    }

    private Button CreateButton(string text, bool primary, int fixedWidth = 0, Color? fore = null)
    {
        var measured = TextRenderer.MeasureText(text, UiTheme.Font);
        var button = new Button
        {
            Text = text,
            Font = UiTheme.Font,
            FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false,
            Height = ButtonH,
            Width = fixedWidth > 0 ? fixedWidth : measured.Width + 30,
            TabStop = true,
        };
        if (primary)
        {
            button.BackColor = UiTheme.Accent;
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = UiTheme.AccentDark;
        }
        else
        {
            button.BackColor = Color.White;
            button.ForeColor = fore ?? UiTheme.Text;
            button.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(243, 244, 246);
        }

        // Flat buttons keep their custom colours when disabled, so a disabled button otherwise looks clickable
        // (e.g. the action buttons and system-apply buttons in read-only/dev mode). Apply an explicit muted look.
        var enabledBack = button.BackColor;
        var enabledFore = button.ForeColor;
        var enabledBorder = button.FlatAppearance.BorderColor;
        button.EnabledChanged += (_, _) =>
        {
            if (button.Enabled)
            {
                button.BackColor = enabledBack;
                button.ForeColor = enabledFore;
                button.FlatAppearance.BorderColor = enabledBorder;
            }
            else
            {
                button.BackColor = primary ? Color.FromArgb(203, 213, 225) : Color.FromArgb(241, 245, 249);
                button.ForeColor = primary ? Color.White : Color.FromArgb(148, 163, 184);
                button.FlatAppearance.BorderColor = Color.FromArgb(226, 232, 240);
            }
        };

        return button;
    }

    // ------------------------------------------------------------------ Status tab

    private void BuildStatusPage()
    {
        var page = _pageStatus;
        page.SuspendLayout();
        page.Controls.Clear();
        _modeRadios.Clear();
        _syncingModeRadios = false;
        _modeSelecting = false;
        _pendingModeEndpoint = null;
        _modeNoteText = null;
        _modeNoteError = false;
        var x = MarginX;
        var y = 12;

        y = AddSectionTitle(page, x, y, T("settings.status.section"));
        var col2LabelX = x + 470;
        var col2ValueX = x + 620;
        const int col2ValueW = 300;
        _lblConnection = AddStatusPair(page, x, y, 160, x + 170, 280, T("settings.status.connection"));
        _lblPc = AddStatusPair(page, col2LabelX, y, 150, col2ValueX, col2ValueW, T("settings.status.pc"));
        y += RowH;
        _lblPort = AddStatusPair(page, x, y, 160, x + 170, 280, T("settings.status.port"));
        _lblFirmware = AddStatusPair(page, col2LabelX, y, 150, col2ValueX, col2ValueW, T("settings.status.firmware"));
        y += RowH;
        _lblService = AddStatusPair(page, x, y, 160, x + 170, 280, T("settings.status.service"));
        y += RowH;

        // v0.7.1: a scheduled action / countdown and its "Cancel action" button live in the top "Status"
        // block, right under the connection rows (before the hint and the mode controls) — not at the bottom of the
        // page in an empty field. The banner is shown only while an action is scheduled; when hidden, every block
        // below moves up by its height (UpdateStatusActionBanner), so there is no empty gap.
        _statusActionTop = y + 4;
        _statusActionHeight = 48 + 10;
        _pnlStatusAction = new Panel
        {
            Location = new Point(x, _statusActionTop),
            Size = new Size(ContentWidth, 48),
            BackColor = Color.FromArgb(255, 247, 237),
            Visible = false,
        };
        _lblCountdown = new Label
        {
            Text = string.Empty,
            Font = UiTheme.FontBold,
            ForeColor = Color.FromArgb(154, 52, 18),
            AutoSize = false,
            Location = new Point(12, 8),
            Size = new Size(ContentWidth - 24 - 220, 22),
            AutoEllipsis = true,
            BackColor = Color.Transparent,
        };
        _pnlStatusAction.Controls.Add(_lblCountdown);
        _pnlActionBarBg = new Panel
        {
            Location = new Point(12, 34),
            Size = new Size(ContentWidth - 24 - 220, 6),
            BackColor = Color.FromArgb(254, 215, 170),
        };
        _pnlActionBarFill = new Panel
        {
            Location = new Point(0, 0),
            Size = new Size(0, 6),
            BackColor = Color.FromArgb(234, 88, 12),
        };
        _pnlActionBarBg.Controls.Add(_pnlActionBarFill);
        _pnlStatusAction.Controls.Add(_pnlActionBarBg);
        _btnCancelAction = CreateButton(T("settings.power.cancel"), primary: true, fixedWidth: 200);
        _btnCancelAction.Location = new Point(ContentWidth - 12 - 200, 9);
        _btnCancelAction.Click += async (_, _) => await CancelScheduledActionAsync();
        _pnlStatusAction.Controls.Add(_btnCancelAction);
        page.Controls.Add(_pnlStatusAction);
        y = _statusActionTop + _statusActionHeight;

        // v0.4.0: Wi‑Fi fallback hint under the connection rows (dongle on charger, no link, USB priority, ...).
        _lblWifiHint = new Label
        {
            Text = string.Empty,
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.Muted,
            AutoSize = false,
            Location = new Point(x, y),
            Size = new Size(ContentWidth, 36),
            BackColor = Color.White,
        };
        page.Controls.Add(_lblWifiHint);
        y += 40;

        _lblModeLine = new Label
        {
            Text = string.Empty,
            Font = UiTheme.FontSection,
            ForeColor = UiTheme.AccentDark,
            AutoSize = false,
            Location = new Point(x, y),
            Size = new Size(ContentWidth, 28),
            AutoEllipsis = true,
            BackColor = Color.White,
        };
        page.Controls.Add(_lblModeLine);
        y += 38;

        // v0.5.0: three radio buttons (stacked) — no renaming, no text input. A click changes the mode
        // on the dongle via @A|SELECT (see SelectModeAsync); STATE sel=… (incl. a change from Yandex) moves the check.
        y = AddSectionTitle(page, x, y, T("status.modes.section"));
        var modesHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("status.modes.hint"), UiTheme.FontSmall, UiTheme.Muted);
        y += modesHint.Height + 10;
        for (var i = 0; i < ModeDefinitions.Length; i++)
        {
            var endpoint = 4 + i;
            var radio = new RadioButton
            {
                Text = T(ModeDefinitions[i].Key),
                AutoSize = false,
                Location = new Point(x + 8, y),
                Size = new Size(ContentWidth - 16, 30),
                Font = UiTheme.FontBold,
                ForeColor = UiTheme.Text,
                BackColor = Color.White,
                UseVisualStyleBackColor = false,
                TabStop = true,
            };
            radio.CheckedChanged += (_, _) => OnModeRadioChanged(endpoint, radio);
            _modeRadios[endpoint] = radio;
            page.Controls.Add(radio);
            y += 32;
        }

        y += 2;
        // v0.6.0: hint next to the three switches — in Yandex Home they may appear as "bulbs" and can be
        // renamed there (the agent itself never renames anything; 0.5.0 removed renaming).
        _lblModeRenameHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("status.modes.renameHint"), UiTheme.FontSmall, UiTheme.Muted);
        y += _lblModeRenameHint.Height + 8;

        _lblModeNote = new Label
        {
            Text = string.Empty,
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.Muted,
            AutoSize = false,
            Location = new Point(x, y),
            Size = new Size(ContentWidth, 44), // v0.6.0: 2 lines for the old-firmware / disabled hint
            AutoEllipsis = false,
            BackColor = Color.White,
        };
        page.Controls.Add(_lblModeNote);
        y += 48;

        // v0.5.0: manual action buttons were removed at the user's request (they are already in the Start menu).
        // v0.7.1: the countdown and "Cancel action" moved into the top "Status" block (see above); they
        // still serve an action scheduled from Yandex (MAIN_OFF, 10 s delay).

        // v0.6.0: persistent pairing block — the QR/code are the same for every board of this firmware and
        // never expire, so they can live on the Status tab. The wizard's embedded QR resource is reused (PairingQr).
        y = AddSectionTitle(page, x, y, T("status.pairing.section"));
        // v0.7.0 (0.6.0 review N5): 198 px = 33 modules × 6 px — integer module size, NearestNeighbor (see PairingQr).
        // The PictureBox shows the bitmap unscaled (Normal) without a border: Zoom would fit 198 into 196 and blur it.
        const int qrSize = 198;
        _picStatusQr = new PictureBox
        {
            Location = new Point(x, y),
            Size = new Size(qrSize, qrSize),
            SizeMode = PictureBoxSizeMode.Normal,
            BackColor = Color.White,
            BorderStyle = BorderStyle.None,
        };
        var statusQr = PairingQr.Create(qrSize, out var statusQrError);
        if (statusQr != null)
        {
            _picStatusQr.Image = statusQr;
        }
        else
        {
            _log.Warn($"PAIR QR load failed for the Status tab: {statusQrError}");
        }

        page.Controls.Add(_picStatusQr);
        var statusQrTextX = x + qrSize + 20;
        var statusQrTextW = ContentWidth - qrSize - 20;
        _lblStatusQrCode = new Label
        {
            Text = T("status.pairing.code", EmbeddedFirmware.PairingCode),
            Font = new Font("Consolas", 12f, FontStyle.Bold),
            ForeColor = UiTheme.Text,
            AutoSize = false,
            Location = new Point(statusQrTextX, y),
            Size = new Size(statusQrTextW, 28),
            BackColor = Color.White,
        };
        page.Controls.Add(_lblStatusQrCode);
        _lblStatusQrHint = AddWrappedLabel(page, new Point(statusQrTextX, y + 34), statusQrTextW, T("status.pairing.hint"), UiTheme.FontBold, UiTheme.Text);
        _lblStatusQrNote = AddWrappedLabel(page, new Point(statusQrTextX, y + 34 + _lblStatusQrHint.Height + 8), statusQrTextW, T("status.pairing.note"), UiTheme.FontSmall, UiTheme.Muted);
        y += Math.Max(qrSize, 34 + _lblStatusQrHint.Height + 8 + _lblStatusQrNote.Height) + 12;

        // v0.7.1: remember the "with banner" top of every block below the action banner, so the banner can be hidden
        // without leaving an empty gap (UpdateStatusActionBanner shifts these controls up/down).
        _statusBelowAction.Clear();
        foreach (Control control in page.Controls)
        {
            if (!ReferenceEquals(control, _pnlStatusAction) && control.Top >= _statusActionTop + _statusActionHeight)
            {
                _statusBelowAction.Add((control, control.Top));
            }
        }

        // v0.7.1 (M1): controls above are laid out "with the banner slot reserved"; the panel itself stays
        // hidden until the first UpdateStatusActionBanner decides (a window opened during a countdown must show it).
        _statusActionBanner.Reset();
        page.AutoScrollMinSize = new Size(0, y + 12);
        page.ResumeLayout(true);
    }

    /// <summary>v0.5.0: localized name of a shutdown mode endpoint (4/5/6). Mode names from config are no longer
    /// shown; an unknown endpoint falls back to its action name.</summary>
    private string ModeName(int endpoint)
    {
        var index = endpoint - 4;
        if (index >= 0 && index < ModeDefinitions.Length)
        {
            return T(ModeDefinitions[index].Key);
        }

        return ActionMapper.DefaultActionForEndpoint(endpoint);
    }

    /// <summary>v0.5.0: the mode radios are clickable only when the service is ours, the config is editable, the
    /// dongle is connected (USB or Wi‑Fi), it is not the dev console / simulated power, nothing else is busy and
    /// no selection is already in progress. The engine additionally refuses dev/read-only (read_only) and
    /// no-connection (not_connected); power actions and OTA are never started by a selection.</summary>
    private bool ModeSelectionAllowedIdle =>
        _built && _serviceAvailable && _configFromService && !_devSimulated &&
        _status?.DevMode != true && _status?.Connection?.Connected == true &&
        // v0.6.0 (nit N2 of 0.5.0): @A|SELECT needs firmware 0.5.0+; older firmware shows the update hint instead.
        PairingRules.IsModeSelectionFirmwareSupported(_status?.Dongle?.Firmware);

    private bool ModeSelectionAllowed => ModeSelectionAllowedIdle && !_busy;

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    /// <summary>v0.7.2: the control that currently has keyboard focus in this window, or null. Used by the
    /// busy-focus rule: the clicked button keeps focus (and the AutoScroll page stays where it is) while its own action
    /// runs. The handlers guard re-entry with the busy flag, so an enabled-looking clicked button cannot start a second
    /// action.</summary>
    private Control? FocusedControl()
    {
        if (!IsHandleCreated || !ContainsFocus)
        {
            return null;
        }

        var hwnd = GetFocus();
        return hwnd == IntPtr.Zero ? null : Control.FromHandle(hwnd);
    }

    /// <summary>Moves the radio check to the dongle's selected endpoint (STATE sel=…, including a change made in
    /// Yandex). While a selection is in flight the clicked radio stays checked until the answer arrives.</summary>
    private void SyncModeRadios()
    {
        if (_modeRadios.Count == 0)
        {
            return;
        }

        var selected = _modeSelecting && _pendingModeEndpoint is int pending ? pending : _status?.Pc?.Selected;
        if (selected is not (4 or 5 or 6))
        {
            selected = null;
        }

        _syncingModeRadios = true;
        try
        {
            foreach (var pair in _modeRadios)
            {
                pair.Value.Checked = selected == pair.Key;
            }
        }
        finally
        {
            _syncingModeRadios = false;
        }
    }

    private void OnModeRadioChanged(int endpoint, RadioButton radio)
    {
        if (_syncingModeRadios || !_built || !radio.Checked)
        {
            return;
        }

        _ = SelectModeAsync(endpoint);
    }

    /// <summary>v0.5.0: a radio click selects the shutdown mode on the dongle (@A|SELECT|sel=N through
    /// the service, which waits for STATE|sel=N / SELECT|ok|sel=N up to 3 s). The controls are locked and
    /// "Applying…" is shown meanwhile. On success the fresh status updates the line and the radios; on an ERR,
    /// timeout or link loss the user sees a simple message and the check returns to the dongle's actual selection.
    /// No power action is started and pc/pending are not changed by a selection.</summary>
    private async Task SelectModeAsync(int endpoint)
    {
        if (!ModeSelectionAllowed)
        {
            SyncModeRadios();
            return;
        }

        if (_status?.Pc?.Selected == endpoint)
        {
            // Already selected on the dongle: nothing to send (the click only re-checked the same radio).
            ClearModeNote();
            SyncModeRadios();
            return;
        }

        _busy = true;
        _modeSelecting = true;
        _pendingModeEndpoint = endpoint;
        _modeNoteText = null;
        _modeNoteError = false;
        UpdateStatusUi();
        try
        {
            _log.Info($"SETTINGS select mode requested endpoint={endpoint}");
            var response = await _pipe.SelectModeAsync(endpoint);
            if (response?.Ok == true)
            {
                _modeNoteText = T("status.modes.selectOk");
                _modeNoteError = false;
                _log.Info($"SETTINGS select mode ok endpoint={endpoint}");
            }
            else
            {
                _modeNoteText = T("status.modes.selectFailed");
                _modeNoteError = true;
                _log.Warn($"SETTINGS select mode failed endpoint={endpoint} error={response?.Error ?? "service_unavailable"} detail={response?.Detail ?? "-"}");
            }

            // Refresh the status so the selected-mode line and the radios show the dongle's real selection
            // (after a success it is the new mode; after a failure the previous one is restored).
            var statusResp = await _pipe.GetStatusAsync();
            if (statusResp?.Ok == true && statusResp.Status != null)
            {
                _status = statusResp.Status;
            }
        }
        catch (Exception ex)
        {
            _modeNoteText = T("status.modes.selectFailed");
            _modeNoteError = true;
            _log.Error($"SETTINGS select mode failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _modeSelecting = false;
            _pendingModeEndpoint = null;
            _busy = false;
            if (!IsDisposed)
            {
                UpdateStatusUi();
            }
        }
    }

    private void ClearModeNote()
    {
        _modeNoteText = null;
        _modeNoteError = false;
    }

    // ------------------------------------------------------------------ Pairing tab (v0.6.0)

    private void BuildPairingPage()
    {
        var page = _pagePairing;
        page.SuspendLayout();
        page.Controls.Clear();
        var x = MarginX;
        var y = 12;

        y = AddSectionTitle(page, x, y, T("pairing.section"));
        var hint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("pairing.hint"), UiTheme.FontSmall, UiTheme.Muted);
        y += hint.Height + 10;

        // v0.7.1: status card — icon + colour + text (+ a remaining-time bar for the open pairing window).
        // While the first @A|PAIR answer has not arrived the card shows "Checking the state…" (never an empty field);
        // on firmware older than 0.6.0 it becomes an amber "firmware 0.6.0 required" card and the action grid is
        // replaced by a compact block with an "Open Update" button (see below).
        _pnlPairStatus = new Panel
        {
            Location = new Point(x, y),
            Size = new Size(ContentWidth, 68),
            BackColor = Color.FromArgb(248, 250, 252),
        };
        _lblPairStateIcon = new Label
        {
            Text = "●",
            Font = new Font("Segoe UI", 15f, FontStyle.Bold),
            AutoSize = false,
            Size = new Size(30, 34),
            Location = new Point(8, 16),
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Transparent,
            ForeColor = UiTheme.Muted,
        };
        _lblPairState = new Label
        {
            Text = T("pairing.state.loading"),
            Font = UiTheme.FontSection,
            ForeColor = UiTheme.Text,
            AutoSize = false,
            Location = new Point(42, 20),
            Size = new Size(ContentWidth - 58, 26),
            AutoEllipsis = true,
            BackColor = Color.Transparent,
        };
        _lblPairStateSub = new Label
        {
            Text = string.Empty,
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.Muted,
            AutoSize = false,
            Location = new Point(42, 36),
            Size = new Size(ContentWidth - 58, 20),
            BackColor = Color.Transparent,
            Visible = false,
        };
        _pnlPairBarBg = new Panel
        {
            Location = new Point(42, 58),
            Size = new Size(ContentWidth - 58, 4),
            BackColor = Color.FromArgb(219, 234, 254),
            Visible = false,
        };
        _pnlPairBarFill = new Panel
        {
            Location = new Point(0, 0),
            Size = new Size(0, 4),
            BackColor = UiTheme.Accent,
        };
        _pnlPairBarBg.Controls.Add(_pnlPairBarFill);
        _pnlPairStatus.Controls.Add(_lblPairStateIcon);
        _pnlPairStatus.Controls.Add(_lblPairState);
        _pnlPairStatus.Controls.Add(_lblPairStateSub);
        _pnlPairStatus.Controls.Add(_pnlPairBarBg);
        page.Controls.Add(_pnlPairStatus);
        y += 68 + 14;

        // v0.7.1: compact action grid right under the status card (two rows, left aligned) — no centring in an empty
        // field. The same slot hosts the old-firmware block (shown instead of the buttons on 0.5.0 and older), so the
        // blocks below never move when the firmware is too old.
        _pairActionsTop = y;
        _pnlPairActions = new Panel
        {
            Location = new Point(x, _pairActionsTop),
            Size = new Size(ContentWidth, 108),
            BackColor = Color.White,
        };
        page.Controls.Add(_pnlPairActions);
        var ay = 0;
        _btnPairOpen = CreateButton(T("pairing.btnOpen"), primary: true, fixedWidth: 360);
        _btnPairOpen.Location = new Point(0, ay);
        _btnPairOpen.Click += async (_, _) => await PairOpenAsync();
        _pnlPairActions.Controls.Add(_btnPairOpen);
        _btnPairRefresh = CreateButton(T("pairing.btnRefresh"), primary: false, fixedWidth: 140);
        _btnPairRefresh.Location = new Point(370, ay);
        _btnPairRefresh.Click += async (_, _) => await RefreshPairingAsync(force: true);
        _pnlPairActions.Controls.Add(_btnPairRefresh);
        ay += ButtonH + 10;
        _btnPairResetPairing = CreateButton(T("pairing.btnResetPairing"), primary: false, fixedWidth: 270);
        _btnPairResetPairing.Location = new Point(0, ay);
        _btnPairResetPairing.Click += async (_, _) => await ResetAsync(full: false);
        _pnlPairActions.Controls.Add(_btnPairResetPairing);
        _btnPairResetFull = CreateButton(T("pairing.btnResetFull"), primary: false, fixedWidth: 310);
        _btnPairResetFull.Location = new Point(280, ay);
        _btnPairResetFull.Click += async (_, _) => await ResetAsync(full: true);
        _pnlPairActions.Controls.Add(_btnPairResetFull);
        ay += ButtonH + 8;
        _lblPairFullHint = AddWrappedLabel(_pnlPairActions, new Point(0, ay), ContentWidth, T("pairing.fullUsbOnlyHint"), UiTheme.FontSmall, UiTheme.Warn);
        _lblPairFullHint.Visible = false;
        ay += Math.Max(19, _lblPairFullHint.Height);
        _pairActionsHeight = ay;
        _pnlPairActions.Size = new Size(ContentWidth, _pairActionsHeight);

        // v0.7.2: the old-firmware block is a child of the always-visible actions panel (the same slot):
        // switching between the action grid and this block only toggles children of a fixed panel, never a direct
        // child of the AutoScroll page (WinForms places a hidden control shown after scrolling at its unscrolled
        // position — see ApplyPairingLayout).
        _pnlPairOld = new Panel
        {
            Location = new Point(0, 0),
            Size = new Size(ContentWidth, _pairActionsHeight),
            BackColor = Color.FromArgb(255, 251, 235),
            Visible = false,
        };
        var oldText = new Label
        {
            // The amber status card above already says "Firmware 0.6.0 is required — update it on the Update tab"; this
            // block explains why (which firmware supports pairing/reset) and offers the jump to the Update tab.
            Text = T("pairing.oldFirmwareHint"),
            Font = UiTheme.FontBold,
            ForeColor = Color.FromArgb(146, 64, 14),
            AutoSize = false,
            Location = new Point(12, 12),
            Size = new Size(ContentWidth - 24, 44),
            BackColor = Color.Transparent,
        };
        _pnlPairOld.Controls.Add(oldText);
        _btnPairGoUpdate = CreateButton(T("pairing.btnGoUpdate"), primary: true, fixedWidth: 260);
        _btnPairGoUpdate.Location = new Point(12, 62);
        _btnPairGoUpdate.Click += (_, _) => ShowTab(SettingsTab.Update);
        _pnlPairOld.Controls.Add(_btnPairGoUpdate);
        _pnlPairActions.Controls.Add(_pnlPairOld);
        y = _pairActionsTop + _pairActionsHeight + 12;

        // The result line ("Pairing mode is on…", "Pairing has been reset…", errors) is dynamic: it is placed under the
        // actions only while a result exists (ApplyPairingLayout) — no reserved empty space.
        _lblPairResult = new Label
        {
            Text = string.Empty,
            Font = UiTheme.Font,
            ForeColor = UiTheme.Good,
            AutoSize = false,
            Location = new Point(x, y),
            Size = new Size(ContentWidth, 64),
            BackColor = Color.White,
            Visible = false,
        };
        page.Controls.Add(_lblPairResult);

        // v0.6.0 QR block — shown only when needed (open window / not paired / right after a reset); its
        // height is dynamic (v0.7.1): no ~250 px empty field for a paired dongle. Controls stay Visible and are driven
        // by their content (WinForms + AutoScroll: see the note in ApplyPairingLayout).
        _lblPairQrTitle = new Label
        {
            Text = T("pairing.qr.title"),
            Font = UiTheme.FontSection,
            ForeColor = UiTheme.Accent,
            AutoSize = true,
            Location = new Point(x, y),
            BackColor = Color.White,
        };
        page.Controls.Add(_lblPairQrTitle);
        // v0.7.0 (0.6.0 review N5): 198 px = 33 modules × 6 px — integer module size, NearestNeighbor (see PairingQr).
        // The PictureBox shows the bitmap unscaled (Normal) without a border: Zoom would fit 198 into 196 and blur it.
        const int qrSize = 198;
        _picPairQr = new PictureBox
        {
            Location = new Point(x, y + 30),
            Size = new Size(qrSize, qrSize),
            SizeMode = PictureBoxSizeMode.Normal,
            BackColor = Color.White,
            BorderStyle = BorderStyle.None,
        };
        var pairQr = PairingQr.Create(qrSize, out var pairQrError);
        if (pairQr != null)
        {
            _pairQrImage = pairQr;
        }
        else
        {
            _log.Warn($"PAIR QR load failed for the Pairing tab: {pairQrError}");
        }

        page.Controls.Add(_picPairQr);
        _pairQrTextX = x + qrSize + 20;
        var qrTextW = ContentWidth - qrSize - 20;
        _lblPairQrCode = new Label
        {
            Text = T("pairing.qr.code", EmbeddedFirmware.PairingCode),
            Font = new Font("Consolas", 12f, FontStyle.Bold),
            ForeColor = UiTheme.Text,
            AutoSize = false,
            Location = new Point(_pairQrTextX, y + 30),
            Size = new Size(qrTextW, 28),
            BackColor = Color.White,
        };
        page.Controls.Add(_lblPairQrCode);
        _lblPairQrHint = AddWrappedLabel(page, new Point(_pairQrTextX, y + 64), qrTextW, T("pairing.qr.hint"), UiTheme.FontBold, UiTheme.Text);
        _lblPairQrNote = AddWrappedLabel(page, new Point(_pairQrTextX, y + 64 + _lblPairQrHint.Height + 8), qrTextW, T("pairing.qr.note"), UiTheme.FontSmall, UiTheme.Muted);
        _pairQrBlockHeight = 30 + Math.Max(qrSize, 34 + _lblPairQrHint.Height + 8 + _lblPairQrNote.Height) + 12;

        // v0.7.2: the collapsible "Details" block was removed from the Pairing tab (user decision: it was not
        // needed, and the box rendered as clipped pieces on the scrolled AutoScroll page). The technical details of the
        // pairing actions are written to tray.log instead (LogPairDetail).

        // Initial layout: no result, QR hidden. The first UpdatePairingUi refreshes the card and the actions as soon as
        // the status / the first @A|PAIR answer is known.
        _pairShowQrNow = false;
        _pairOldFirmwareNow = false;
        _pairLayoutKey = null;
        ApplyPairingLayout();
        page.ResumeLayout(true);
    }

    /// <summary>v0.6.0: firmware 0.6.0+ supports @A|PAIR / @A|RESET; an unknown firmware is "try it" (unknown_cmd
    /// switches the tab to the "firmware 0.6.0 required" state).</summary>
    private bool PairingFirmwareOk => PairingRules.IsPairingFirmwareSupported(_status?.Dongle?.Firmware);

    private void LogPairDetail(string line)
    {
        // v0.7.2: the on-screen "Details" box of the Pairing tab was removed (user decision). The technical
        // detail of every pairing action stays in tray.log for diagnostics — command names, ok/failed, error codes and
        // window counters, the same lines the box used to show (no secrets).
        _log.Info($"PAIR detail: {line}");
    }

    /// <summary>Auto-QR rule: show the QR when the window is open or the board is not paired, and right after a
    /// successful open/reset; a failed reset does not show it (until the next successful action).</summary>
    private void ApplyAutoQr()
    {
        if (!_pairSuppressAutoQr)
        {
            _pairShowQr = PairingRules.ShouldAutoShowQr(_pairing, _pairAfterResetOk);
        }
    }

    /// <summary>v0.6.0: reads @A|PAIR through the service (pairStatus → pipe). Polled on tab open, after actions and
    /// every ~4–5 s while the Pairing tab is visible; the engine logs PAIR state only when it changes.</summary>
    private async Task RefreshPairingAsync(bool force)
    {
        if (!_built || _loading || _pairActionBusy)
        {
            return;
        }

        _pairLastPollUtc = DateTime.UtcNow;
        var connected = _serviceAvailable && _status?.Connection?.Connected == true;
        if (!connected)
        {
            _pairing = null;
            _pairOffline = true;
            _pairLoaded = true;
            ApplyAutoQr();
            UpdatePairingUi();
            return;
        }

        try
        {
            var response = await _pipe.GetPairingAsync();
            if (response?.Ok == true && response.Pairing != null)
            {
                _pairing = response.Pairing;
                _pairing.Firmware = _status?.Dongle?.Firmware;
                _pairing.Transport = _status?.Connection?.Transport;
                _pairOffline = false;
                _pairLoaded = true;
                _pairAfterResetOk = false; // the live state is authoritative again
                _log.Debug($"PAIR status poll ok supported={_pairing.Supported} commissioned={_pairing.Commissioned?.ToString() ?? "?"} window={_pairing.WindowOpen?.ToString() ?? "?"} remaining={_pairing.RemainingSeconds?.ToString() ?? "?"}");
            }
            else if (response?.Ok == true)
            {
                _pairing = null;
                _pairOffline = false;
                _pairLoaded = true;
            }
            else
            {
                _pairOffline = response?.Error == PipeProtocol.ErrNotConnected;
                _pairLoaded = true;
                if (_pairOffline)
                {
                    _pairing = null;
                }

                _log.Warn($"PAIR status failed: error={response?.Error ?? "unreachable"} detail={response?.Detail ?? "-"}");
                LogPairDetail($"PAIR|GET failed error={response?.Error ?? "-"} detail={response?.Detail ?? "-"}");
            }
        }
        catch (Exception ex)
        {
            _pairing = null;
            _pairOffline = true;
            _pairLoaded = true;
            _log.Warn($"PAIR status error: {ex.GetType().Name}: {ex.Message}");
        }

        ApplyAutoQr();
        UpdatePairingUi();
    }

    private async Task MaybePollPairingAsync()
    {
        if (!_built || _loading || _busy || _pairActionBusy || _tabs.SelectedTab != _pagePairing)
        {
            return;
        }

        if (DateTime.UtcNow - _pairLastPollUtc < TimeSpan.FromSeconds(4))
        {
            return;
        }

        await RefreshPairingAsync(force: false);
    }

    /// <summary>Renders the Pairing tab from the last @A|PAIR answer and the status snapshot. Tolerant to unknown
    /// firmware: shows "firmware 0.6.0 required" and disables the actions. FULL is disabled over Wi‑Fi with the
    /// "connect over USB" hint; the actions are locked during OTA / board flashing / another pairing request.</summary>
    private void UpdatePairingUi()
    {
        if (!_built || _lblPairState == null || _lblPairState.IsDisposed)
        {
            return;
        }

        var connected = _serviceAvailable && _status?.Connection?.Connected == true;
        var transport = connected ? _status!.Connection.Transport : null;
        var oldFirmware = (connected && !PairingFirmwareOk) || (_pairing != null && !_pairing.Supported);
        var supported = connected && !oldFirmware;
        var otaBusy = _otaStatus?.InProgress == true;
        var flashBusy = _status?.Agent?.FlashBusy == true;
        var busy = _busy || _pairActionBusy || otaBusy || flashBusy;
        // v0.7.2: busy-focus rule (see BusyFocusRules): the control with keyboard focus keeps its enabled
        // state while the transient busy flags (_busy/_pairActionBusy) are set if it would be enabled when they are
        // clear; otaBusy/flashBusy keep the action buttons disabled regardless of focus. The handlers guard re-entry.
        var idleBusy = otaBusy || flashBusy;
        var focused = FocusedControl();
        void SetEnabled(Control control, bool enabledNow, bool enabledWhenIdle) =>
            control.Enabled = BusyFocusRules.EffectiveEnabled(enabledNow, enabledWhenIdle, _busy || _pairActionBusy, ReferenceEquals(control, focused));
        var statusReady = connected && _pairLoaded && _pairing != null;
        // v0.7.3: an already paired dongle with a closed window must not receive PAIR|OPEN (0.6.0–0.7.1
        // rebooted without opening a usable window, and BLE advertising is off after commissioning); re-pairing is
        // "Reset pairing". An open window keeps the primary button as "Show QR"; v0.7.5 (N1 of the 0.7.4
        // review) clicking it only reveals the QR and re-reads the state — no PAIR|OPEN is sent.
        var alreadyPaired = statusReady && _pairing?.Commissioned == true && _pairing?.WindowOpen != true;
        var openAllowed = PairingRules.CanOpenPairingWindow(_pairing?.Commissioned, _pairing?.WindowOpen);

        // v0.7.1: status card (icon + colour + text + remaining-time bar). No answer yet → "Checking the
        // state…" (never an empty field); the action buttons stay disabled until the status is known.
        string stateText;
        string icon;
        Color iconColor;
        Color textColor;
        Color cardBack;
        var subText = string.Empty;
        var showBar = false;
        var remaining = 0;
        if (!connected)
        {
            stateText = T(PairingRules.StateKey(null, offline: true, afterResetOk: _pairAfterResetOk, loaded: _pairLoaded));
            icon = _pairAfterResetOk ? "●" : "●";
            iconColor = _pairAfterResetOk ? UiTheme.Accent : UiTheme.Muted;
            textColor = _pairAfterResetOk ? UiTheme.AccentDark : UiTheme.Muted;
            cardBack = _pairAfterResetOk ? Color.FromArgb(239, 246, 255) : Color.FromArgb(248, 250, 252);
        }
        else if (oldFirmware)
        {
            stateText = T("pairing.oldFirmware");
            icon = "!";
            iconColor = UiTheme.Warn;
            textColor = Color.FromArgb(146, 64, 14);
            cardBack = Color.FromArgb(255, 251, 235);
        }
        else if (_pairing == null)
        {
            var loaded = _pairLoaded;
            stateText = T(loaded ? "pairing.state.unknown" : "pairing.state.loading");
            icon = loaded ? "●" : "…";
            iconColor = UiTheme.Muted;
            textColor = loaded ? UiTheme.Text : UiTheme.Muted;
            cardBack = Color.FromArgb(248, 250, 252);
            if (loaded)
            {
                subText = T("pairing.state.unknownSub");
            }
        }
        else
        {
            var key = PairingRules.StateKey(_pairing, offline: false, afterResetOk: false, loaded: true);
            if (key == "pairing.state.windowOpen" && _pairing.RemainingSeconds is int r)
            {
                stateText = T(key, Math.Max(1, (r + 59) / 60));
                icon = "●";
                iconColor = UiTheme.Accent;
                textColor = UiTheme.AccentDark;
                cardBack = Color.FromArgb(239, 246, 255);
                showBar = true;
                remaining = Math.Max(0, r);
            }
            else if (key == "pairing.state.windowOpenNoRemaining")
            {
                stateText = T(key);
                icon = "●";
                iconColor = UiTheme.Accent;
                textColor = UiTheme.AccentDark;
                cardBack = Color.FromArgb(239, 246, 255);
            }
            else if (key.StartsWith("pairing.state.notCommissioned", StringComparison.Ordinal))
            {
                stateText = T(key);
                icon = "●";
                iconColor = UiTheme.Text;
                textColor = UiTheme.Text;
                cardBack = Color.FromArgb(248, 250, 252);
                subText = T("pairing.state.unpairedSub");
            }
            else
            {
                // commissioned / commissionedNoFabrics → green "paired" card
                stateText = T(key);
                icon = "●";
                iconColor = UiTheme.Good;
                textColor = Color.FromArgb(22, 101, 52);
                cardBack = Color.FromArgb(240, 253, 244);
                // v0.7.3: the OPEN button is disabled here (already paired, window closed); the card's
                // sub-line says how to re-pair — through "Reset pairing" (the window opens after the reboot).
                subText = T("pairing.commissionedSub");
            }
        }

        _lblPairState.Text = stateText;
        _lblPairState.ForeColor = textColor;
        _lblPairStateIcon.Text = icon;
        _lblPairStateIcon.ForeColor = iconColor;
        _lblPairStateSub.Text = subText;
        _lblPairStateSub.Visible = subText.Length > 0;
        _pnlPairStatus.BackColor = cardBack;
        // With a second line (sub-text or the remaining bar) the main text sits higher; otherwise it is vertically centred.
        var secondLine = subText.Length > 0 || showBar;
        _lblPairState.Location = new Point(42, secondLine ? 8 : 20);
        _lblPairStateIcon.Location = new Point(8, secondLine ? 14 : 16);
        _pnlPairBarBg.Visible = showBar;
        if (showBar)
        {
            var width = _pnlPairBarBg.Width;
            var fraction = Math.Clamp(remaining / 900.0, 0.0, 1.0); // 15-minute window (PairingRules.WindowSeconds)
            _pnlPairBarFill.Width = Math.Max(0, Math.Min(width, (int)Math.Round(width * fraction)));
        }

        var stateLogKey = oldFirmware
            ? "old_firmware"
            : !connected
                ? (_pairAfterResetOk ? "restarting" : "offline")
                : _pairing == null
                    ? (_pairLoaded ? "unknown" : "loading")
                    : $"commissioned={_pairing.Commissioned?.ToString() ?? "?"} window={_pairing.WindowOpen?.ToString() ?? "?"} min={(_pairing.RemainingSeconds is int rem ? Math.Max(1, (rem + 59) / 60) : 0)}";
        if (!string.Equals(_pairLastUiStateLog, stateLogKey, StringComparison.Ordinal))
        {
            _pairLastUiStateLog = stateLogKey;
            _log.Info($"PAIR ui state: {stateLogKey} (fw={_status?.Dongle?.Firmware ?? "?"}, transport={transport ?? "?"})");
        }

        // v0.7.3: the card's sub-line already explains the "already paired" state; do not repeat the same
        // hint in the result line if the dongle answered OPEN with reason=commissioned (stale state race).
        if (alreadyPaired && string.Equals(_pairResultText, T("pairing.error.commissioned"), StringComparison.Ordinal))
        {
            _pairResultText = null;
        }

        // Result line and QR block content. The QR controls stay Visible and are driven by their content (empty text /
        // Image=null); the result label is the only direct child of the AutoScroll page whose Visible is toggled, and
        // ApplyPairingLayout() does that only after scrolling the page to the top (WinForms places a control that was
        // hidden while the page scrolled at its unscrolled position).
        _lblPairResult.Text = _pairResultText ?? string.Empty;
        _lblPairResult.ForeColor = _pairResultError ? UiTheme.Bad : UiTheme.Good;

        // v0.7.2: on old firmware the action buttons are hidden and the old-firmware block is shown in the
        // same fixed actions panel; both are children of _pnlPairActions (not direct children of the AutoScroll page),
        // so the switch is not affected by the WinForms placement quirk. Buttons: nothing is clickable until the
        // pairing status is known (statusReady) and the transport supports it.
        _btnPairOpen.Visible = !oldFirmware;
        _btnPairRefresh.Visible = !oldFirmware;
        _btnPairResetPairing.Visible = !oldFirmware;
        _btnPairResetFull.Visible = !oldFirmware;
        _pnlPairOld.Visible = oldFirmware;
        var canAct = supported && !busy && statusReady;
        var canActIdle = supported && !idleBusy && statusReady;
        SetEnabled(_btnPairOpen, canAct && openAllowed, canActIdle && openAllowed);
        SetEnabled(_btnPairResetPairing, canAct, canActIdle);
        var fullAllowed = PairingRules.CanResetFull(transport);
        SetEnabled(_btnPairResetFull, canAct && fullAllowed, canActIdle && fullAllowed);
        SetEnabled(_btnPairRefresh, connected && !_busy && !_pairActionBusy, connected);
        SetEnabled(_btnPairGoUpdate, !_busy && !_pairActionBusy, true);

        // The primary button says "Show QR" when the window is already open; it only reveals the QR (no PAIR|OPEN).
        var windowOpenNow = connected && !oldFirmware && _pairing?.WindowOpen == true;
        var openText = T(windowOpenNow ? "pairing.btnShowQr" : "pairing.btnOpen");
        if (_btnPairOpen.Text != openText)
        {
            _btnPairOpen.Text = openText;
        }

        var externalBusy = otaBusy || flashBusy;
        var hintText = connected && supported && statusReady && (externalBusy || !fullAllowed)
            ? T(externalBusy ? "pairing.busyHint" : "pairing.fullUsbOnlyHint")
            : string.Empty;
        _lblPairFullHint.Text = hintText;
        _lblPairFullHint.Visible = !oldFirmware && hintText.Length > 0;

        _pairOldFirmwareNow = oldFirmware;
        _pairShowQrNow = _pairShowQr && connected && !oldFirmware;
        var showQr = _pairShowQrNow;
        _lblPairQrTitle.Text = showQr ? T("pairing.qr.title") : string.Empty;
        _picPairQr.Image = showQr ? _pairQrImage : null;
        _lblPairQrCode.Text = showQr ? T("pairing.qr.code", EmbeddedFirmware.PairingCode) : string.Empty;
        _lblPairQrHint.Text = showQr ? T("pairing.qr.hint") : string.Empty;
        _lblPairQrNote.Text = showQr ? T("pairing.qr.note") : string.Empty;

        ApplyPairingLayout();
    }

    /// <summary>
    /// v0.7.1: positions the dynamic blocks of the Pairing tab — the result line and the QR block — under the
    /// fixed status card + actions slot. Nothing is reserved when a block is not shown (the page is compact for a
    /// paired dongle: no ~250 px empty QR field). v0.7.2: the "Details" block is gone. The layout-changing
    /// controls stay Visible and are driven by their content; the result label's Visible is toggled here only after the
    /// page has been scrolled to the top (WinForms places a control that was hidden while the AutoScroll page scrolled
    /// at its unscrolled position, which is how a shown block used to overlap the buttons). When the layout changes the
    /// page is scrolled to the top so the new state/result/QR is in view.
    /// </summary>
    private void ApplyPairingLayout()
    {
        if (_lblPairResult == null || _lblPairResult.IsDisposed || _lblPairQrTitle == null || _lblPairQrTitle.IsDisposed)
        {
            return;
        }

        var showResult = !string.IsNullOrEmpty(_pairResultText);
        var showQr = _pairShowQrNow && !_pairOldFirmwareNow;
        var key = $"r={(showResult ? 1 : 0)}|q={(showQr ? 1 : 0)}";
        if (string.Equals(key, _pairLayoutKey, StringComparison.Ordinal))
        {
            return;
        }

        _pairLayoutKey = key;
        if (_pagePairing.AutoScrollPosition.Y != 0 || _pagePairing.AutoScrollPosition.X != 0)
        {
            _pagePairing.AutoScrollPosition = new Point(0, 0);
        }

        var x = MarginX;
        var y = _pairActionsTop + _pairActionsHeight + 12;

        _lblPairResult.Visible = showResult;
        if (showResult)
        {
            _lblPairResult.Location = new Point(x, y);
            y += 64 + 8;
        }

        if (showQr)
        {
            _lblPairQrTitle.Location = new Point(x, y);
            _picPairQr.Location = new Point(x, y + 30);
            _lblPairQrCode.Location = new Point(_pairQrTextX, y + 30);
            _lblPairQrHint.Location = new Point(_pairQrTextX, y + 64);
            _lblPairQrNote.Location = new Point(_pairQrTextX, y + 64 + _lblPairQrHint.Height + 8);
            y += _pairQrBlockHeight;
        }

        _pagePairing.AutoScrollMinSize = new Size(0, y + 12);
    }

    /// <summary>v0.7.1: "Включить режим сопряжения и показать QR" (or "Показать QR" while the window is open) →
    /// pairOpen (@A|PAIR|OPEN). On success the QR block is shown; on any error the QR is NOT auto-shown and a simple
    /// message is displayed. v0.7.3: never sent on an already paired dongle with a closed window (the
    /// button is disabled; a stale click/race must not reboot the dongle) — re-pairing goes through "Reset pairing".</summary>
    private async Task PairOpenAsync()
    {
        if (_busy || _pairActionBusy || !_built)
        {
            return;
        }

        if (!PairingRules.CanOpenPairingWindow(_pairing?.Commissioned, _pairing?.WindowOpen))
        {
            return;
        }

        if (!PairingRules.ShouldSendOpenOnClick(_pairing?.Commissioned, _pairing?.WindowOpen))
        {
            // v0.7.5 (; N1 of the 0.7.4 review): the window is already open, so the button only says "Show QR".
            // The dongle already advertises; no PAIR|OPEN is sent (firmware 0.7.2+ would answer ERR commissioned on a
            // paired dongle, and 0.7.1 could not be trusted to keep the link alive in that state). Reveal the QR and
            // re-read the state: if the window has just expired the refresh shows the real state — for a paired dongle
            // the QR is hidden, for an unpaired one it stays by the auto-QR rule and only the button caption changes.
            _pairShowQr = true;
            _pairSuppressAutoQr = false;
            _pairAfterResetOk = false;
            _pairResultText = null;
            _pairResultError = false;
            _log.Info("PAIR show QR requested; window already open — PAIR|OPEN not sent");
            LogPairDetail("PAIR|OPEN not sent: window already open — showing the QR");
            await RefreshPairingAsync(force: true);
            return;
        }

        _pairActionBusy = true;
        _busy = true;
        _pairResultText = null;
        _pairResultError = false;
        UpdatePairingUi();
        UpdateEnabledState();
        try
        {
            _log.Info("PAIR open requested");
            LogPairDetail("PAIR|OPEN TX");
            var response = await _pipe.PairOpenAsync();
            if (response?.Ok == true)
            {
                _pairing = response.Pairing ?? _pairing;
                _pairOffline = false;
                _pairLoaded = true;
                _pairAfterResetOk = false;
                _pairSuppressAutoQr = false;
                _pairShowQr = true;
                _pairResultText = T("pairing.openOk");
                _pairResultError = false;
                _log.Info($"PAIR open ok window={(response.Pairing?.WindowOpen == true ? 1 : 0)} remaining={response.Pairing?.RemainingSeconds?.ToString() ?? "?"}");
                LogPairDetail($"PAIR|OPEN ok window={(response.Pairing?.WindowOpen == true ? 1 : 0)} remaining={response.Pairing?.RemainingSeconds?.ToString() ?? "?"}");
            }
            else
            {
                var errorKey = PairingRules.ErrorKey(response?.Error, response?.Detail);
                _pairShowQr = false;
                _pairSuppressAutoQr = true;
                _pairResultText = T(errorKey);
                // v0.7.3: ERR|cmd=PAIR|reason=commissioned (firmware 0.7.2+) is not an error — it is the
                // same hint as for the disabled button ("already paired — use Reset pairing"), shown as information.
                _pairResultError = !string.Equals(errorKey, "pairing.error.commissioned", StringComparison.Ordinal);
                _log.Warn($"PAIR open failed: error={response?.Error ?? "unreachable"} detail={response?.Detail ?? "-"}");
                LogPairDetail($"PAIR|OPEN failed error={response?.Error ?? "-"} detail={response?.Detail ?? "-"}");
            }
        }
        catch (Exception ex)
        {
            _pairShowQr = false;
            _pairSuppressAutoQr = true;
            _pairResultText = T("pairing.error.generic");
            _pairResultError = true;
            _log.Warn($"PAIR open error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _pairActionBusy = false;
            _busy = false;
            // Re-read the real state after the action (the dongle may have refused / the window may already be open).
            await RefreshPairingAsync(force: true);
            UpdateEnabledState();
        }
    }

    /// <summary>v0.6.0: "Сбросить сопряжение" (@A|RESET|PAIRING) / "Сбросить устройство полностью" (@A|RESET|FULL,
    /// USB only). Both ask for confirmation in simple words first. On success the QR is shown automatically; the
    /// dongle reboots and the engine does NOT retry. On a definite error the QR is NOT shown and nothing changed.
    /// Ambiguous failures (timeout/link lost before the answer) are treated as "unknown": after the reconnect the
    /// @A|PAIR state decides whether the QR is shown. The PC-side config.json is never touched here.</summary>
    private async Task ResetAsync(bool full)
    {
        if (_busy || _pairActionBusy || !_built)
        {
            return;
        }

        var connected = _serviceAvailable && _status?.Connection?.Connected == true;
        var transport = connected ? _status!.Connection.Transport : null;
        if (!connected)
        {
            _pairResultText = T("pairing.error.not_connected");
            _pairResultError = true;
            _pairShowQr = false;
            UpdatePairingUi();
            return;
        }

        if (full && !PairingRules.CanResetFull(transport))
        {
            _pairResultText = T("pairing.error.usb_only");
            _pairResultError = true;
            _pairShowQr = false;
            _pairSuppressAutoQr = true;
            _log.Info("PAIR reset full refused: full reset is USB-only (Wi‑Fi link)");
            UpdatePairingUi();
            return;
        }

        var titleKey = full ? "pairing.confirm.titleFull" : "pairing.confirm.titlePairing";
        var textKey = full ? "pairing.confirm.textFull" : "pairing.confirm.textPairing";
        var confirmed = DialogForm.Ask(this, T(titleKey), T(textKey), T("pairing.confirm.yes"), T("confirm.cancel"));
        if (!confirmed)
        {
            _log.Info($"PAIR reset {(full ? "full" : "pairing")} cancelled by user");
            return;
        }

        var kind = full ? "full" : "pairing";
        _pairActionBusy = true;
        _busy = true;
        _pairResultText = null;
        _pairResultError = false;
        UpdatePairingUi();
        UpdateEnabledState();
        var succeeded = false;
        try
        {
            _log.Info($"PAIR reset requested kind={kind} transport={transport ?? "?"}");
            LogPairDetail($"RESET|{kind.ToUpperInvariant()} TX");
            var response = await _pipe.ResetDeviceAsync(kind);
            if (response?.Ok == true)
            {
                succeeded = true;
                _pairing = new PairingInfo
                {
                    Supported = true,
                    Commissioned = false,
                    Fabrics = 0,
                    WindowOpen = true,
                    RemainingSeconds = PairingRules.WindowSeconds,
                };
                _pairOffline = false;
                _pairLoaded = true;
                _pairAfterResetOk = true;
                _pairSuppressAutoQr = false;
                _pairShowQr = true;
                _pairResultText = T(full ? "pairing.resetFullOk" : "pairing.resetPairingOk");
                _pairResultError = false;
                _log.Info($"PAIR reset ok kind={kind} (the dongle is rebooting; waiting for the reconnect; no retry)");
                LogPairDetail($"RESET|{kind.ToUpperInvariant()} ok kind={response.Detail ?? kind} — dongle rebooting, pairing window opens automatically");
            }
            else
            {
                _pairShowQr = false;
                var detail = (response?.Detail ?? string.Empty).Trim().ToLowerInvariant();
                // A definite refusal (usb_only/nvs/internal/unknown_cmd/…) means nothing was reset: no auto QR until the
                // next successful action. timeout/disconnected/write_failed are ambiguous: @A|PAIR after the reconnect
                // decides (the reset may have happened before the ack was lost).
                var ambiguous = detail is "timeout" or "disconnected" or "reconnected" or "write_failed" or "wait_error";
                _pairSuppressAutoQr = !ambiguous;
                _pairResultText = T(PairingRules.ErrorKey(response?.Error, response?.Detail));
                _pairResultError = true;
                _log.Warn($"PAIR reset failed kind={kind}: error={response?.Error ?? "unreachable"} detail={response?.Detail ?? "-"} ambiguous={ambiguous}");
                LogPairDetail($"RESET|{kind.ToUpperInvariant()} failed error={response?.Error ?? "-"} detail={response?.Detail ?? "-"}");
            }
        }
        catch (Exception ex)
        {
            _pairShowQr = false;
            _pairSuppressAutoQr = true;
            _pairResultText = T("pairing.error.generic");
            _pairResultError = true;
            _log.Warn($"PAIR reset error kind={kind}: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _pairActionBusy = false;
            _busy = false;
            if (!succeeded)
            {
                await RefreshPairingAsync(force: true);
            }

            UpdatePairingUi();
            UpdateEnabledState();
        }
    }

    // ------------------------------------------------------------------ Settings tab

    private void BuildSettingsPage()
    {
        var outer = _pageSettings;
        outer.SuspendLayout();
        outer.Controls.Clear();

        // v0.7.16: the autosave status is part of the Settings tab only — a fixed row under the scrollable
        // form, so it is visible while editing any field and does not exist on the other tabs. There is no shared
        // footer and no "Save" / "Close" button in the window (closing is the caption X / Alt+F4).
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0),
            Padding = new Padding(0),
            BackColor = Color.White,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
        var page = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = Color.White,
            Margin = new Padding(0),
            Padding = new Padding(MarginX, 12, MarginX, 12),
        };
        _lblSaveState = new Label
        {
            Dock = DockStyle.Fill,
            Font = UiTheme.Font,
            ForeColor = UiTheme.Muted,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.White,
            Padding = new Padding(MarginX, 0, MarginX, 0),
            Margin = new Padding(0),
            Text = T("settings.autosaveHint"),
        };
        layout.Controls.Add(page, 0, 0);
        layout.Controls.Add(_lblSaveState, 0, 1);
        outer.Controls.Add(layout);
        var x = MarginX;
        var y = 12;

        // ---- connection: auto by default, manual only here
        y = AddSectionTitle(page, x, y, T("settings.connection.section"));
        AddInlineLabel(page, x, y + 4, 170, T("settings.general.portMode"), UiTheme.Font, UiTheme.Text);
        _cmbPortMode = new ComboBox
        {
            Location = new Point(x + 180, y),
            Size = new Size(250, 26),
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = UiTheme.Font,
        };
        _cmbPortMode.Items.Add(T("settings.general.portAuto"));
        _cmbPortMode.Items.Add(T("settings.general.portManual"));
        _cmbPortMode.SelectedIndex = _config.Port.Mode == "manual" ? 1 : 0;
        _cmbPortMode.SelectedIndexChanged += (_, _) =>
        {
            if (_built)
            {
                _txtPort.Enabled = _cmbPortMode.SelectedIndex == 1 && ConfigEditable;
            }

            MarkDirty();
        };
        page.Controls.Add(_cmbPortMode);
        AddInlineLabel(page, x + 450, y + 4, 120, T("settings.general.portName"), UiTheme.Font, UiTheme.Text);
        _txtPort = new TextBox
        {
            Location = new Point(x + 580, y + 1),
            Size = new Size(140, 26),
            Font = UiTheme.Font,
            BorderStyle = BorderStyle.FixedSingle,
            MaxLength = 10,
            PlaceholderText = T("settings.general.portPlaceholder"),
            Text = _config.Port.Name,
            Enabled = _config.Port.Mode == "manual",
        };
        WireAutosaveText(_txtPort);
        page.Controls.Add(_txtPort);
        y += 34;
        var autoHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("settings.connection.autoHint"), UiTheme.FontSmall, UiTheme.Muted);
        y += autoHint.Height + 4;
        _chkPortProbe = new CheckBox
        {
            Text = T("settings.general.portProbe"),
            Checked = _config.Port.Probe,
            AutoSize = true,
            Font = UiTheme.Font,
            ForeColor = UiTheme.Text,
            Location = new Point(x, y),
            BackColor = Color.White,
        };
        _chkPortProbe.CheckedChanged += (_, _) => MarkDirty();
        page.Controls.Add(_chkPortProbe);
        y += 32 + 10;

        // ---- v0.4.0: Wi‑Fi fallback (reserve transport). Main UI never shows the access secret or technical jargon.
        y = AddSectionTitle(page, x, y, T("wifi.section"));
        var wifiHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("wifi.hint"), UiTheme.FontSmall, UiTheme.Muted);
        y += wifiHint.Height + 6;
        _chkWifiEnabled = new CheckBox
        {
            Text = T("wifi.enabled"),
            Checked = _config.Wifi.Enabled,
            AutoSize = true,
            Font = UiTheme.Font,
            ForeColor = UiTheme.Text,
            Location = new Point(x, y),
            BackColor = Color.White,
        };
        _chkWifiEnabled.CheckedChanged += (_, _) => MarkDirty();
        page.Controls.Add(_chkWifiEnabled);
        y += 30;
        AddInlineLabel(page, x, y + 4, 240, T("wifi.host"), UiTheme.Font, UiTheme.Text);
        _txtWifiHost = new TextBox
        {
            Location = new Point(x + 250, y + 1),
            Size = new Size(260, 26),
            Font = UiTheme.Font,
            BorderStyle = BorderStyle.FixedSingle,
            MaxLength = 253,
            PlaceholderText = T("wifi.hostPlaceholder"),
            Text = _config.Wifi.Host,
        };
        WireAutosaveText(_txtWifiHost);
        page.Controls.Add(_txtWifiHost);
        AddInlineLabel(page, x + 530, y + 4, 60, T("wifi.port"), UiTheme.Font, UiTheme.Text);
        _txtWifiPort = new TextBox
        {
            Location = new Point(x + 590, y + 1),
            Size = new Size(70, 26),
            Font = UiTheme.Font,
            BorderStyle = BorderStyle.FixedSingle,
            MaxLength = 5,
            TextAlign = HorizontalAlignment.Center,
            Text = _config.Wifi.Port.ToString(CultureInfo.InvariantCulture),
        };
        WireAutosaveText(_txtWifiPort);
        page.Controls.Add(_txtWifiPort);
        y += 34;
        var wifiHostHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("wifi.hostHint"), UiTheme.FontSmall, UiTheme.Muted);
        y += wifiHostHint.Height + 6;
        _lblWifiAccess = AddInlineLabel(page, x, y, 400, string.Empty, UiTheme.Font, UiTheme.Text);
        y += 26;
        _lblWifiState = new Label
        {
            Text = string.Empty,
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.Muted,
            AutoSize = false,
            Location = new Point(x, y),
            Size = new Size(ContentWidth, 36),
            BackColor = Color.White,
        };
        page.Controls.Add(_lblWifiState);
        y += 38;
        _btnWifiFind = CreateButton(T("wifi.findNow"), primary: false);
        _btnWifiFind.Location = new Point(x, y);
        _btnWifiFind.Click += async (_, _) => await WifiFindNowAsync();
        page.Controls.Add(_btnWifiFind);
        _btnWifiRebind = CreateButton(T("wifi.rebind"), primary: false);
        _btnWifiRebind.Location = new Point(x + _btnWifiFind.Width + 10, y);
        _btnWifiRebind.Click += async (_, _) => await WifiRebindAsync();
        page.Controls.Add(_btnWifiRebind);
        y += ButtonH + 6;
        _lblWifiFound = new Label
        {
            Text = string.Empty,
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.Muted,
            AutoSize = false,
            Location = new Point(x, y),
            Size = new Size(ContentWidth, 36),
            BackColor = Color.White,
        };
        page.Controls.Add(_lblWifiFound);
        y += 40;

        // ---- wake: WOL + HID
        y = AddSectionTitle(page, x, y, T("settings.wake.section"));
        AddInlineLabel(page, x, y, 500, T("settings.wol.section"), UiTheme.FontBold, UiTheme.Text);
        y += 28;
        _chkWolEnabled = new CheckBox
        {
            Text = T("settings.wol.enabled"),
            Checked = _config.Wol.Enabled,
            AutoSize = true,
            Font = UiTheme.Font,
            ForeColor = UiTheme.Text,
            Location = new Point(x, y),
            BackColor = Color.White,
        };
        _chkWolEnabled.CheckedChanged += (_, _) => MarkDirty();
        page.Controls.Add(_chkWolEnabled);
        y += 30;

        AddInlineLabel(page, x, y + 4, 170, T("settings.wol.adapter"), UiTheme.Font, UiTheme.Text);
        _cmbAdapter = new ComboBox
        {
            Location = new Point(x + 180, y),
            Size = new Size(600, 26),
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = UiTheme.Font,
        };
        _cmbAdapter.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || _cmbAdapter.SelectedIndex < 0 || _cmbAdapter.SelectedIndex >= _adapters.Count)
            {
                return;
            }

            _txtMac.Text = _adapters[_cmbAdapter.SelectedIndex].MacDisplay;
            MarkDirty();
        };
        page.Controls.Add(_cmbAdapter);
        y += 32;

        AddInlineLabel(page, x, y + 4, 110, T("settings.wol.mac"), UiTheme.Font, UiTheme.Text);
        _txtMac = new TextBox
        {
            Location = new Point(x + 120, y + 1),
            Size = new Size(300, 26),
            Font = UiTheme.Font,
            BorderStyle = BorderStyle.FixedSingle,
            MaxLength = 32,
        };
        WireAutosaveText(_txtMac, normalizeMac: true);
        page.Controls.Add(_txtMac);
        _btnDetectMac = CreateButton(T("settings.wol.auto"), primary: false);
        _btnDetectMac.Location = new Point(x + 434, y - 2);
        _btnDetectMac.Click += (_, _) => DetectMac();
        page.Controls.Add(_btnDetectMac);
        y += 36;

        _lblWolDetected = new Label
        {
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.Muted,
            AutoSize = false,
            Location = new Point(x, y),
            Size = new Size(ContentWidth, 22),
            BackColor = Color.White,
        };
        page.Controls.Add(_lblWolDetected);
        y += 24;
        var macHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("settings.wol.macHint"), UiTheme.FontSmall, UiTheme.Muted);
        y += macHint.Height + 8;

        _btnTestWol = CreateButton(T("settings.wol.test"), primary: false);
        _btnTestWol.Location = new Point(x, y);
        _btnTestWol.Click += async (_, _) => await TestWolAsync();
        page.Controls.Add(_btnTestWol);
        _lblTestResult = new Label
        {
            Font = UiTheme.Font,
            ForeColor = UiTheme.Muted,
            AutoSize = false,
            Location = new Point(x + 190, y + 7),
            Size = new Size(ContentWidth - 190, 24),
            AutoEllipsis = true,
            BackColor = Color.White,
        };
        page.Controls.Add(_lblTestResult);
        y += ButtonH + 10;

        AddInlineLabel(page, x, y, 500, T("settings.hid.section"), UiTheme.FontBold, UiTheme.Text);
        y += 28;
        _chkHidEnabled = new CheckBox
        {
            Text = T("settings.hid.enabled"),
            Checked = _config.Hid.Enabled,
            AutoSize = true,
            Font = UiTheme.Font,
            ForeColor = UiTheme.Text,
            Location = new Point(x, y),
            BackColor = Color.White,
        };
        _chkHidEnabled.CheckedChanged += (_, _) => MarkDirty();
        page.Controls.Add(_chkHidEnabled);
        y += 30;

        AddInlineLabel(page, x, y + 4, 170, T("settings.hid.key"), UiTheme.Font, UiTheme.Text);
        _cmbHidKey = new ComboBox
        {
            Location = new Point(x + 176, y),
            Size = new Size(250, 26),
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = UiTheme.Font,
        };
        foreach (var item in HidKeyItems)
        {
            _cmbHidKey.Items.Add(T(item.LocalizationKey));
        }

        var hidIndex = Array.FindIndex(HidKeyItems, k => k.Key == _config.Hid.Key);
        _cmbHidKey.SelectedIndex = hidIndex >= 0 ? hidIndex : 0;
        _cmbHidKey.SelectedIndexChanged += (_, _) => MarkDirty();
        page.Controls.Add(_cmbHidKey);
        y += 34;
        var hidNote = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("settings.hid.note"), UiTheme.FontSmall, UiTheme.Muted);
        y += hidNote.Height + 10;

        // ---- behaviour: delay
        y = AddSectionTitle(page, x, y, T("settings.behavior.section"));
        AddInlineLabel(page, x, y + 4, 300, T("settings.general.delay"), UiTheme.Font, UiTheme.Text);
        _numDelay = new NumericUpDown
        {
            Location = new Point(x + 310, y),
            Size = new Size(80, 26),
            Font = UiTheme.Font,
            Minimum = AgentConfig.MinPowerDelaySeconds,
            Maximum = AgentConfig.MaxPowerDelaySeconds,
            Value = Math.Clamp(_config.PowerDelaySeconds, AgentConfig.MinPowerDelaySeconds, AgentConfig.MaxPowerDelaySeconds),
            TextAlign = HorizontalAlignment.Center,
        };
        _numDelay.ValueChanged += (_, _) => MarkDirty();
        page.Controls.Add(_numDelay);
        y += 32;
        var delayHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("settings.general.delayHint"), UiTheme.FontSmall, UiTheme.Muted);
        y += delayHint.Height + 10;

        // ---- interface: language
        y = AddSectionTitle(page, x, y, T("settings.interface.section"));
        AddInlineLabel(page, x, y + 4, 110, T("settings.general.language"), UiTheme.Font, UiTheme.Text);
        _cmbLang = new ComboBox
        {
            Location = new Point(x + 120, y),
            Size = new Size(270, 26),
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = UiTheme.Font,
        };
        _cmbLang.Items.Add(T("settings.general.languageAuto"));
        _cmbLang.Items.Add("Русский");
        _cmbLang.Items.Add("English");
        _cmbLang.SelectedIndex = _config.Language switch { "ru" => 1, "en" => 2, _ => 0 };
        _cmbLang.SelectedIndexChanged += (_, _) => MarkDirty();
        page.Controls.Add(_cmbLang);
        y += 38;

        // ---- maintenance: logs/config
        y = AddSectionTitle(page, x, y, T("settings.service.section"));
        _btnOpenLogs = CreateButton(T("settings.buttons.openLogs"), primary: false);
        _btnOpenLogs.Location = new Point(x, y);
        _btnOpenLogs.Click += (_, _) => OpenLogs();
        page.Controls.Add(_btnOpenLogs);
        _btnOpenConfig = CreateButton(T("settings.buttons.openConfig"), primary: false);
        _btnOpenConfig.Location = new Point(x + _btnOpenLogs.Width + 10, y);
        _btnOpenConfig.Click += (_, _) => OpenConfig();
        page.Controls.Add(_btnOpenConfig);
        y += ButtonH + 16;

        // Initial MAC: configured value or the auto-detected adapter. Set while _loading is true so it does not
        // mark the form dirty; UpdateAdaptersUi then selects the matching adapter.
        var initialMac = _config.Wol.Mac;
        if (initialMac.Length == 0 && _status?.DetectedMac is { Length: 12 } detectedMac)
        {
            initialMac = detectedMac;
        }

        _txtMac.Text = initialMac.Length == 12 ? ProtocolValues.FormatMacForDisplay(initialMac) : initialMac;

        page.AutoScrollMinSize = new Size(0, y + 12);
        page.ResumeLayout(true);
        outer.ResumeLayout(true);
    }

    // ------------------------------------------------------------------ Update tab (firmware updater, v0.3.0)

    private void BuildUpdatePage()
    {
        var page = _pageUpdate;
        page.SuspendLayout();
        page.Controls.Clear();
        var x = MarginX;
        var y = 12;

        y = AddSectionTitle(page, x, y, T("update.section.versions"));
        _lblUpdateAgent = AddInlineLabel(page, x, y, ContentWidth, string.Empty, UiTheme.Font, UiTheme.Text);
        y += RowH;
        _lblUpdateFirmware = AddInlineLabel(page, x, y, ContentWidth, string.Empty, UiTheme.Font, UiTheme.Text);
        y += RowH;
        _lblUpdateConnection = AddInlineLabel(page, x, y, ContentWidth, string.Empty, UiTheme.Font, UiTheme.Text);
        y += RowH;
        _lblUpdateOta = AddInlineLabel(page, x, y, ContentWidth, string.Empty, UiTheme.Font, UiTheme.Text);
        y += RowH;
        // v0.4.0 (Q4): over Wi‑Fi the firmware update buttons are disabled and this explanation is shown.
        // v0.7.2: the label keeps its reserved row and stays Visible; UpdateOtaUi sets its text only when
        // Wi‑Fi OTA is blocked (empty text draws nothing). Toggling Visible on a scrolled AutoScroll page put the
        // label at its unscrolled position (WinForms quirk) — the same class as the progress bar over the buttons.
        _lblOtaUsbOnly = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("update.otaUsbOnly"), UiTheme.FontBold, UiTheme.Warn);
        _lblOtaUsbOnly.Text = string.Empty;
        y += _lblOtaUsbOnly.Height + 8;

        y = AddSectionTitle(page, x, y, T("update.section.firmware"));
        var hint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("update.hint"), UiTheme.Font, UiTheme.Text);
        y += hint.Height + 10;

        // v0.7.7 (; user decisions 31.12 11:04–11:30): the update source is the GitHub repository — the
        // "Update location" row, its text box and the "Browse…" button are gone, and the config override
        // update.source is no longer edited in the UI. The log text box is gone too: this status line carries the
        // availability ("Available: agent X · firmware Y" / "The latest version is installed."), the idle hint
        // and the last result or error sentence; details go to dialogs and tray.log.
        _lblUpdateAvailable = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("update.idle"), UiTheme.FontBold, UiTheme.Muted);
        // Reserve a third line: error sentences can be longer than the two-line summary.
        _lblUpdateAvailable.Size = new Size(ContentWidth, _lblUpdateAvailable.Height + 20);
        y += _lblUpdateAvailable.Height + 6;

        // v0.7.0: reinstall the same version. Firmware accepts an image with the same version (the dongle
        // only compares BEGIN version with desc.version); the agent's "must be newer" rule stays the default. The
        // checkbox lets a same-version manifest/file be used for a reinstall (needed for the 0.7.0→0.7.0 Wi‑Fi OTA
        // check); the tray passes otaForce only for that same-version case.
        _chkReinstall = new CheckBox
        {
            Text = T("update.reinstall"),
            AutoSize = true,
            Location = new Point(x, y),
            Font = UiTheme.Font,
            ForeColor = UiTheme.Text,
            BackColor = Color.White,
            UseVisualStyleBackColor = false,
        };
        page.Controls.Add(_chkReinstall);
        // v0.7.1 (; 0.7.0 review N3): if the checkbox is toggled after a candidate was picked, re-evaluate whether
        // it is a same-version reinstall — the confirmation note and otaForce follow the checkbox, not the old choice.
        _chkReinstall.CheckedChanged += (_, _) =>
        {
            if (_updateCandidate is { } cand && _status?.Dongle?.Firmware is string currentFwForToggle)
            {
                var reinstallNow = OtaReinstallRules.NeedsForce(cand.Version, currentFwForToggle, _chkReinstall.Checked);
                if (cand.Reinstall != reinstallNow)
                {
                    _updateCandidate = cand with { Reinstall = reinstallNow };
                }
            }
        };
        y += 30;

        _btnUpdateCheck = CreateButton(T("update.check"), primary: false);
        _btnUpdateCheck.Location = new Point(x, y);
        _btnUpdateCheck.Click += async (_, _) => await CheckUpdatesAsync(userInitiated: true);
        page.Controls.Add(_btnUpdateCheck);
        // v0.7.7: "Update agent" — downloads the published Setup, verifies it and starts it (UAC);
        // enabled only when the agent feed offers a newer build and nothing else is running (AgentUpdateRules).
        _btnUpdateAgent = CreateButton(T("update.agentApply"), primary: false);
        _btnUpdateAgent.Location = new Point(x + _btnUpdateCheck.Width + 10, y);
        _btnUpdateAgent.Click += async (_, _) => await UpdateAgentAsync();
        page.Controls.Add(_btnUpdateAgent);
        // v0.7.9: "Update agent from file..." — start a Setup the user already has (offline-friendly: no
        // feed update is needed for the button; the feed only verifies the file, see UpdateAgentFromFileAsync).
        _btnUpdateAgentFile = CreateButton(T("update.agentFile"), primary: false);
        _btnUpdateAgentFile.Location = new Point(x + _btnUpdateCheck.Width + _btnUpdateAgent.Width + 20, y);
        _btnUpdateAgentFile.Click += async (_, _) => await UpdateAgentFromFileAsync();
        page.Controls.Add(_btnUpdateAgentFile);
        _btnUpdateFile = CreateButton(T("update.fromFile"), primary: false);
        _btnUpdateFile.Location = new Point(x + _btnUpdateCheck.Width + _btnUpdateAgent.Width + _btnUpdateAgentFile.Width + 30, y);
        _btnUpdateFile.Click += async (_, _) => await PickUpdateFileAsync();
        page.Controls.Add(_btnUpdateFile);
        y += ButtonH + 12;

        _barUpdate = new ProgressBar
        {
            Location = new Point(x, y + 4),
            Size = new Size(UpdateBarWidth, 18),
            Minimum = 0,
            Maximum = 100,
            Style = ProgressBarStyle.Continuous,
        };
        page.Controls.Add(_barUpdate);
        _lblUpdateProgress = AddInlineLabel(page, x + 414, y, ContentWidth - 414, string.Empty, UiTheme.FontSmall, UiTheme.Text);
        y += 30;

        _btnUpdateApply = CreateButton(T("update.apply"), primary: true);
        _btnUpdateApply.Location = new Point(x, y);
        _btnUpdateApply.Click += async (_, _) => await ApplyUpdateAsync();
        page.Controls.Add(_btnUpdateApply);
        _btnUpdateAbort = CreateButton(T("update.abort"), primary: false);
        _btnUpdateAbort.Location = new Point(x + _btnUpdateApply.Width + 10, y);
        _btnUpdateAbort.Click += async (_, _) => await AbortUpdateAsync();
        page.Controls.Add(_btnUpdateAbort);
        y += ButtonH + 14;

        var otaNote = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("update.otaNote"), UiTheme.FontSmall, UiTheme.Muted);
        y += otaNote.Height + 16;

        // v0.3.3: the board wizard — a separate section at the end of the Update tab; the wizard itself is a
        // modal dialog (FlashBoardForm) with simple user-facing texts.
        // v0.7.9 (UX): ONE button instead of "Flash a new board" + "Restore my board": both opened the same
        // wizard, which writes the same three segments and keeps NVS/otadata; the mode is picked inside the wizard
        // ("New board" / "Restore my board", flash.modeNew/flash.modeRecovery). The button opens it in the NewBoard
        // mode; the user can switch to Recovery in the wizard.
        y = AddSectionTitle(page, x, y, T("flash.section"));
        var flashHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("flash.sectionHint"), UiTheme.Font, UiTheme.Text);
        y += flashHint.Height + 10;
        _btnFlash = CreateButton(T("flash.btn"), primary: false);
        _btnFlash.Location = new Point(x, y);
        _btnFlash.Click += (_, _) => OpenFlashWizard(FlashMode.NewBoard);
        page.Controls.Add(_btnFlash);
        y += ButtonH + 14;

        page.AutoScrollMinSize = new Size(0, y + 12);
        page.ResumeLayout(true);
    }

    private void OpenFlashWizard(FlashMode mode)
    {
        if (_busy || _otaPolling || _otaStatus?.InProgress == true)
        {
            return;
        }

        // v0.3.3: never open the wizard during a PC action/countdown or while the PC is going off —
        // the service would hibernate/shut down the PC right in the middle of a flash. The same check is
        // repeated with a fresh status right before the flash starts and is enforced server-side by the flash
        // lock (flashBusy); in mock/demo mode there is no service-side PC action, so only the real mode matters.
        if (!_mockFlash && (_status?.Agent?.ActionInProgress == true || _status?.Agent?.PcOn == false))
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("flash.err.pc_busy"), T("dialog.ok"));
            return;
        }

        try
        {
            using var form = new FlashBoardForm(
                _pipe,
                _log,
                _lang,
                // v0.7.7: the flash wizard's manifest option uses the same effective update source (config
                // override update.source or the GitHub firmware feed); the UI no longer has a source field.
                GitHubUpdateFeed.ResolveFirmwareSource(_config.Update?.Source),
                _mockFlash,
                _mockFlashScenario,
                BuildInfo.Version,
                mode);
            _log.Info($"UPDATE flash wizard opened mode={mode}");
            form.ShowDialog(this);
            _log.Info($"UPDATE flash wizard closed mode={mode}");
        }
        catch (Exception ex)
        {
            _log.Error($"UPDATE flash wizard error: {ex.GetType().Name}: {ex.Message}");
            DialogForm.ShowMessage(this, T("dialog.title"), T("flash.err.generic"), T("dialog.ok"));
        }
    }

    // ------------------------------------------------------------------ System settings tab

    private void BuildSystemPage()
    {
        var page = _pageSystem;
        page.SuspendLayout();
        page.Controls.Clear();
        _systemEnabledControls.Clear();
        _sysPowerAc = _sysPowerDc = _sysSleepAc = _sysSleepDc = _sysLidAc = _sysLidDc = null;
        _btnSysRefresh = null;
        var x = MarginX;
        var y = 12;

        _btnSysRefresh = CreateButton(T("system.refresh"), primary: false);
        _btnSysRefresh.Location = new Point(x, y);
        _btnSysRefresh.Click += async (_, _) => await RefreshSystemStatusAsync();
        page.Controls.Add(_btnSysRefresh);
        var noteText = T(_devSimulated ? "system.readOnlyDev" : "system.adminNote");
        var adminNote = AddWrappedLabel(page, new Point(x + _btnSysRefresh.Width + 14, y + 4), ContentWidth - _btnSysRefresh.Width - 14, noteText, UiTheme.FontSmall, _devSimulated ? UiTheme.Warn : UiTheme.Muted);
        y += Math.Max(ButtonH, adminNote.Height + 8) + 10;

        if (_systemStatus == null)
        {
            AddInlineLabel(page, x, y, ContentWidth, T("system.loading"), UiTheme.Font, UiTheme.Muted);
            page.AutoScrollMinSize = new Size(0, y + 40);
            page.ResumeLayout(true);
            return;
        }

        var snap = _systemStatus;
        if (!string.IsNullOrEmpty(snap.Error))
        {
            var err = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.loadFailed", TrayAppContext.LocalizeError(_lang, snap.Error, null)), UiTheme.Font, UiTheme.Bad);
            y += err.Height + 8;
        }

        var canApplyBase = _serviceAvailable && !_devSimulated && !snap.ReadOnly;
        void Register(Control control, bool extra)
        {
            // v0.7.2: UpdateEnabledState applies (allowed && extra) with the busy-focus rule.
            _systemEnabledControls.Add((control, extra));
        }

        // ---- 1. power / sleep button / lid actions
        y = AddSectionTitle(page, x, y, T("system.section.power"));
        var powerHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.hint.power"), UiTheme.FontSmall, UiTheme.Muted);
        y += powerHint.Height + 8;

        const int actComboW = 122;
        const int actAcLabelX = 206;
        const int actAcX = 272;
        const int actDcLabelX = 404;
        const int actDcX = 492;
        const int actCurrentX = 626;

        // v0.7.12: the power and sleep buttons accept action 4 ("Turn off the display"); the lid row keeps 0..3.
        ComboBox AddActionRow(string title, SystemButtonActions actions, int maxAction, bool? present, string deviceLabel, out ComboBox acCombo, out ComboBox dcCombo)
        {
            var titleLabel = AddInlineLabel(page, x, y + 2, 180, title, UiTheme.FontBold, UiTheme.Text);
            titleLabel.AutoEllipsis = true;
            AddInlineLabel(page, actAcLabelX, y + 2, 64, T("system.ac"), UiTheme.FontSmall, UiTheme.Muted);
            acCombo = new ComboBox
            {
                Location = new Point(actAcX, y),
                Size = new Size(actComboW, 26),
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = UiTheme.Font,
            };
            for (var i = 0; i <= maxAction; i++)
            {
                acCombo.Items.Add(T("system.action." + i.ToString(CultureInfo.InvariantCulture)));
            }

            if (actions.Ac is int acValue)
            {
                acCombo.SelectedIndex = Math.Clamp(acValue, 0, maxAction);
            }

            // v0.7.12 (addendum 2): the row is editable only when Windows exposes the action AND the ACPI
            // device actually exists (a desktop has no lid / sleep button, yet Windows keeps LIDACTION/SBUTTONACTION
            // in the scheme). Addendum 3: when the detection failed (present unknown) the row stays editable (fail-open)
            // and a hint says that the presence could not be determined.
            Register(acCombo, actions.Supported && present != false);
            page.Controls.Add(acCombo);

            AddInlineLabel(page, actDcLabelX, y + 2, 86, T("system.dc"), UiTheme.FontSmall, UiTheme.Muted);
            dcCombo = new ComboBox
            {
                Location = new Point(actDcX, y),
                Size = new Size(actComboW, 26),
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = UiTheme.Font,
            };
            for (var i = 0; i <= maxAction; i++)
            {
                dcCombo.Items.Add(T("system.action." + i.ToString(CultureInfo.InvariantCulture)));
            }

            if (actions.Dc is int dcValue)
            {
                dcCombo.SelectedIndex = Math.Clamp(dcValue, 0, maxAction);
            }

            Register(dcCombo, actions.Supported && present != false);
            page.Controls.Add(dcCombo);

            var currentText = actions.Supported
                ? T("system.current", $"{T("system.ac")}: {ActionName(actions.Ac)} · {T("system.dc")}: {ActionName(actions.Dc)}")
                : T("system.notSupported");
            var current = new Label
            {
                Text = currentText,
                Font = UiTheme.FontSmall,
                ForeColor = UiTheme.Muted,
                AutoSize = false,
                Location = new Point(actCurrentX, y + 4),
                Size = new Size(x + ContentWidth - actCurrentX, 20),
                AutoEllipsis = true,
                BackColor = Color.White,
            };
            page.Controls.Add(current);
            y += 38;
            if (present == false)
            {
                var noDevice = AddWrappedLabel(
                    page,
                    new Point(x, y),
                    ContentWidth,
                    T("system.noButtonDevice", deviceLabel),
                    UiTheme.FontSmall,
                    UiTheme.Muted);
                y += noDevice.Height + 8;
            }
            else if (present == null)
            {
                // v0.7.12 (addendum 3): the device detection failed — fail-open: the row stays editable, the
                // hint says that the presence could not be determined.
                var unknownDevice = AddWrappedLabel(
                    page,
                    new Point(x, y),
                    ContentWidth,
                    T("system.deviceUnknown", deviceLabel),
                    UiTheme.FontSmall,
                    UiTheme.Warn);
                y += unknownDevice.Height + 8;
            }

            return acCombo;
        }

        AddActionRow(T("system.powerButton"), snap.PowerButton, 4, snap.PowerButtonPresent, T("system.device.powerButton"), out var powerAc, out var powerDc);
        _sysPowerAc = powerAc;
        _sysPowerDc = powerDc;
        AddActionRow(T("system.sleepButton"), snap.SleepButton, 4, snap.SleepButtonPresent, T("system.device.sleepButton"), out var sleepAc, out var sleepDc);
        _sysSleepAc = sleepAc;
        _sysSleepDc = sleepDc;
        AddActionRow(T("system.lid"), snap.LidClose, 3, snap.LidPresent, T("system.device.lid"), out var lidAc, out var lidDc);
        _sysLidAc = lidAc;
        _sysLidDc = lidDc;
        var anyButtonSupported = snap.PowerButton.Supported || snap.SleepButton.Supported || snap.LidClose.Supported;
        // v0.7.12 (addendum 2): "Apply" needs at least one device that actually exists; absent devices are
        // neither shown as editable nor sent to powercfg. Addendum 3: a failed detection (null) is fail-open — a
        // supported action whose device presence is unknown does not block the button.
        var anyButtonPresent = (snap.PowerButton.Supported && snap.PowerButtonPresent != false)
            || (snap.SleepButton.Supported && snap.SleepButtonPresent != false)
            || (snap.LidClose.Supported && snap.LidPresent != false);
        if (!anyButtonSupported)
        {
            // v0.2.1 (review 0.2.0 M2): on PCs where Windows exposes only UIBUTTON_ACTION the whole section is
            // disabled; explain why instead of leaving a terse "not supported" that looks broken.
            // v0.7.12: on this Windows build (10 Enterprise 26H2) the SUB_BUTTONS definitions were hidden
            // (Attributes=1, ATTRIB_HIDE) — the explanation now points at the "Show button settings" action below.
            var noButtons = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.buttonsUnsupportedExplain"), UiTheme.FontSmall, UiTheme.Muted);
            y += noButtons.Height + 8;
        }

        // v0.7.12: "Show button settings" — Windows hides the power/sleep/lid settings by default on some
        // builds (Attributes bit 0 = ATTRIB_HIDE), so powercfg lists only UIBUTTON_ACTION and the rows stay disabled.
        // The button asks the service to run the fixed allowlisted action buttons.unhide (powercfg -attributes
        // SUB_BUTTONS <guid> -ATTRIB_HIDE for the five known GUIDs; reversible), then the tab is rebuilt and the rows
        // become editable. Shown only while an action is not exposed AND the known definitions are actually hidden;
        // an explicit user action with a confirmation — never automatic. Read-only/dev mode: disabled like the rest.
        var buttonsNeedUnhide = (!snap.PowerButton.Supported || !snap.SleepButton.Supported || !snap.LidClose.Supported)
            && snap.HiddenButtonSettings.Count > 0;
        if (buttonsNeedUnhide)
        {
            var hiddenNote = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.buttonsHiddenNote"), UiTheme.FontSmall, UiTheme.Muted);
            y += hiddenNote.Height + 6;
            var btnUnhide = CreateButton(T("system.buttonsUnhide"), primary: false);
            btnUnhide.Location = new Point(x, y);
            btnUnhide.Click += async (_, _) => await UnhideButtonSettingsAsync();
            Register(btnUnhide, true);
            page.Controls.Add(btnUnhide);
            y += ButtonH + 8;
        }

        var btnApplyPower = CreateButton(T("system.applyPower"), primary: true);
        btnApplyPower.Location = new Point(x, y);
        btnApplyPower.Click += async (_, _) => await ApplyPowerButtonsAsync();
        Register(btnApplyPower, anyButtonSupported && anyButtonPresent);
        page.Controls.Add(btnApplyPower);
        y += ButtonH + 16;

        // ---- 2. hibernation
        y = AddSectionTitle(page, x, y, T("system.section.hibernate"));
        var hbHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.hint.hibernate"), UiTheme.FontSmall, UiTheme.Muted);
        y += hbHint.Height + 8;
        var hbState = snap.HibernateEnabled switch { true => T("system.hibernateOn"), false => T("system.hibernateOff"), null => T("system.unknown") };
        AddInlineLabel(page, x, y + 4, 300, T("system.current", hbState), UiTheme.Font, UiTheme.Text);
        var hbEnable = snap.HibernateEnabled != true;
        var btnHibernate = CreateButton(hbEnable ? T("system.enable") : T("system.disable"), primary: false);
        btnHibernate.Location = new Point(x + 320, y);
        btnHibernate.Click += async (_, _) => await ChangeHibernateAsync(hbEnable);
        Register(btnHibernate, snap.HibernateEnabled != null);
        page.Controls.Add(btnHibernate);
        y += ButtonH + 14;

        // ---- 3. Fast Startup
        y = AddSectionTitle(page, x, y, T("system.section.fastStartup"));
        var fsHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.hint.fastStartup"), UiTheme.FontSmall, UiTheme.Muted);
        y += fsHint.Height + 8;
        var fsState = snap.FastStartupEnabled switch { true => T("system.fastStartupOn"), false => T("system.fastStartupOff"), null => T("system.unknown") };
        AddInlineLabel(page, x, y + 4, 300, T("system.current", fsState), UiTheme.Font, UiTheme.Text);
        var fsEnable = snap.FastStartupEnabled != true;
        var sysHibernateOff = snap.HibernateEnabled != true;
        var btnFastStartup = CreateButton(fsEnable ? T("system.enable") : T("system.disable"), primary: false);
        btnFastStartup.Location = new Point(x + 320, y);
        btnFastStartup.Click += async (_, _) => await ChangeFastStartupAsync(fsEnable);
        // Fast Startup needs hiberfil.sys: do not offer "Enable" while hibernation is off (review 0.2.0 M1).
        Register(btnFastStartup, snap.FastStartupEnabled != null && (!fsEnable || !sysHibernateOff));
        page.Controls.Add(btnFastStartup);
        y += ButtonH + 6;
        if (sysHibernateOff)
        {
            var fsWarn = AddWrappedLabel(
                page,
                new Point(x, y),
                ContentWidth,
                fsEnable ? T("system.fastStartupNeedsHibernate") : T("system.fastStartupOnNoHibernate"),
                UiTheme.FontSmall,
                UiTheme.Warn);
            y += fsWarn.Height + 8;
        }

        y += 8;

        // ---- 4. wake (NIC + dongle HID)
        y = AddSectionTitle(page, x, y, T("system.section.wake"));
        var wakeHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.hint.wake"), UiTheme.FontSmall, UiTheme.Muted);
        y += wakeHint.Height + 8;

        var nicTitle = snap.NicName != null ? T("system.nic", $"{snap.NicName} — {snap.NicDescription}") : T("system.nic", T("system.nicNone"));
        AddInlineLabel(page, x, y, ContentWidth, nicTitle, UiTheme.FontBold, UiTheme.Text);
        y += 28;
        if (snap.NicName == null)
        {
            AddInlineLabel(page, x, y, ContentWidth, T("system.nicNoneHint"), UiTheme.FontSmall, UiTheme.Warn);
            y += 24;
        }
        else
        {
            AddInlineLabel(page, x, y, 420, T("system.nicWol", BoolText(snap.NicWakeOnMagicPacket, T("system.on"), T("system.off"), T("system.unknown"))), UiTheme.Font, UiTheme.Text);
            AddInlineLabel(page, x + 430, y, 260, T("system.nicArmed", BoolText(snap.NicWakeArmed, T("system.yes"), T("system.no"), T("system.unknown"))), UiTheme.Font, UiTheme.Text);
            y += 26;
            AddInlineLabel(page, x, y, 500, T("system.nicProgrammable", BoolText(snap.NicWakeProgrammable, T("system.yes"), T("system.no"), T("system.unknown"))), UiTheme.Font, UiTheme.Text);
            y += 28;
            if (snap.NicWakeArmed == true)
            {
                AddInlineLabel(page, x, y, ContentWidth, T("system.nicAlready"), UiTheme.FontSmall, UiTheme.Good);
                y += 26;
            }
            else if (snap.NicWakeProgrammable == true)
            {
                var btnNic = CreateButton(T("system.nicEnableWake"), primary: false);
                btnNic.Location = new Point(x, y);
                btnNic.Click += async (_, _) => await EnableNicWakeAsync();
                Register(btnNic, true);
                page.Controls.Add(btnNic);
                y += ButtonH + 8;
            }
            else
            {
                var nicHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.nicNotProgrammable"), UiTheme.FontSmall, UiTheme.Warn);
                y += nicHint.Height + 6;
            }
        }

        // v0.4.3: Wake on Pattern Match — status, plain explanation and an explicit user button.
        // The agent never changes this setting by itself (not on install/update/start): only the user's click
        // (with a confirmation) applies it; it may cause random wake-ups, while the dongle wakes the PC with WOL.
        if (snap.NicName != null)
        {
            y += 4;
            var patternStatus = BoolText(snap.NicWakeOnPattern, T("system.patternOn"), T("system.patternOff"), T("system.patternUnavailable"));
            AddInlineLabel(page, x, y, ContentWidth, T("system.nicPattern", patternStatus), UiTheme.FontBold, snap.NicWakeOnPattern == true ? UiTheme.Warn : UiTheme.Text);
            y += 26;
            var patternHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.patternHint"), UiTheme.FontSmall, UiTheme.Muted);
            y += patternHint.Height + 6;
            if (snap.NicWakeOnPattern == true)
            {
                var btnPatternOff = CreateButton(T("system.patternDisable"), primary: false);
                btnPatternOff.Location = new Point(x, y);
                btnPatternOff.Click += async (_, _) => await ChangeNicWakePatternAsync(false);
                Register(btnPatternOff, true);
                page.Controls.Add(btnPatternOff);
                y += ButtonH + 8;
            }
            else if (snap.NicWakeOnPattern == false)
            {
                var btnPatternOn = CreateButton(T("system.patternEnable"), primary: false);
                btnPatternOn.Location = new Point(x, y);
                btnPatternOn.Click += async (_, _) => await ChangeNicWakePatternAsync(true);
                Register(btnPatternOn, true);
                page.Controls.Add(btnPatternOn);
                y += ButtonH + 8;
            }
            else
            {
                var patternUnavailable = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.patternNotSupported"), UiTheme.FontSmall, UiTheme.Muted);
                y += patternUnavailable.Height + 6;
            }
        }

        y += 6;
        AddInlineLabel(page, x, y, ContentWidth, T("system.hidTitle"), UiTheme.FontBold, UiTheme.Text);
        y += 26;
        if (snap.DongleHid.Count == 0)
        {
            var hidNone = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.hidNone"), UiTheme.FontSmall, UiTheme.Muted);
            y += hidNone.Height + 6;
        }
        else
        {
            foreach (var device in snap.DongleHid)
            {
                var stateText = device.Armed ? T("system.hidArmed") : T("system.hidNotArmed");
                AddInlineLabel(page, x, y, ContentWidth, T("system.hidRow", device.Name, stateText), UiTheme.Font, device.Armed ? UiTheme.Good : UiTheme.Text);
                y += 24;
                if (device.MatchingEntries.Count > 0)
                {
                    var entries = AddWrappedLabel(page, new Point(x + 16, y), ContentWidth - 16, T("system.hidEntries", string.Join(", ", device.MatchingEntries)), UiTheme.FontSmall, UiTheme.Muted);
                    y += entries.Height + 2;
                }
            }

            if (snap.DongleHidAllArmed == true)
            {
                AddInlineLabel(page, x, y + 2, ContentWidth, T("system.hidAlready"), UiTheme.FontSmall, UiTheme.Good);
                y += 26;
            }
            else if (snap.DongleHidCanEnable)
            {
                var candidates = snap.DongleHid.Where(d => !d.Armed && d.UniqueCandidate != null).Select(d => d.UniqueCandidate!).ToList();
                var btnHid = CreateButton(T("system.hidEnableWake"), primary: false);
                btnHid.Location = new Point(x, y);
                btnHid.Click += async (_, _) => await EnableHidWakeAsync(candidates);
                Register(btnHid, true);
                page.Controls.Add(btnHid);
                y += ButtonH + 6;
            }
            else
            {
                var reasonText = snap.DongleHidReason == "ambiguous" ? T("system.hidAmbiguous") : T("system.hidNotProgrammable");
                var hidReason = AddWrappedLabel(page, new Point(x, y), ContentWidth, reasonText, UiTheme.FontSmall, UiTheme.Warn);
                y += hidReason.Height + 4;
            }

            var hidNote = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.hidNote"), UiTheme.FontSmall, UiTheme.Muted);
            y += hidNote.Height + 8;
        }

        // ---- 6. wake from a full shutdown (S5) — v0.7.12
        // Live case 01.01.2027: the PC did not wake from S5 (it did from sleep/hibernation): Wake on Magic Packet was
        // on, but "Enable PME" was off (an Intel I211 does not wake from S5 without PME), Wake on Pattern Match was on
        // and Fast Startup was on. After Enable PME = Enabled, Pattern = Disabled and HiberbootEnabled = 0 WOL from S5
        // worked. This block shows the S5-relevant settings, explains what is needed (in S5 only WOL wakes the PC —
        // the dongle's USB HID does not work in S5), has one "Set up wake from S5" button that applies only what is
        // missing (after a confirmation) and gives the BIOS/power/check recommendations. Nothing is changed
        // automatically — only the user's click.
        y = AddSectionTitle(page, x, y, T("system.section.s5"));
        var s5Hint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.hint.s5"), UiTheme.FontSmall, UiTheme.Muted);
        y += s5Hint.Height + 8;
        var s5 = S5WakeRules.Evaluate(snap);
        var s5Color = (S5ItemState state) => state == S5ItemState.Ok ? UiTheme.Good : state == S5ItemState.NeedsFix ? UiTheme.Bad : UiTheme.Muted;
        AddInlineLabel(page, x, y, ContentWidth, T("system.s5.womp", BoolText(snap.NicWakeOnMagicPacket, T("system.s5.on"), T("system.s5.off"), T("system.s5.unavailable"))), UiTheme.Font, s5Color(s5.WakeOnMagicPacket));
        y += 24;
        AddInlineLabel(page, x, y, ContentWidth, T("system.s5.pme", BoolText(snap.NicEnablePme, T("system.s5.on"), T("system.s5.off"), T("system.s5.unavailable"))), UiTheme.Font, s5Color(s5.EnablePme));
        y += 24;
        var s5PmeHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.s5.pmeHint"), UiTheme.FontSmall, UiTheme.Muted);
        y += s5PmeHint.Height + 6;
        AddInlineLabel(page, x, y, ContentWidth, T("system.s5.armed", BoolText(snap.NicWakeArmed, T("system.yes"), T("system.no"), T("system.unknown"))), UiTheme.Font, s5Color(s5.WakeArmed));
        y += 24;
        AddInlineLabel(page, x, y, ContentWidth, T("system.s5.fastStartup", BoolText(snap.FastStartupEnabled, T("system.s5.on"), T("system.s5.off"), T("system.unknown"))), UiTheme.Font, s5.FastStartup == S5ItemState.Ok ? UiTheme.Good : s5.FastStartup == S5ItemState.NeedsFix ? UiTheme.Warn : UiTheme.Muted);
        y += 28;
        if (snap.NicName != null)
        {
            if (snap.NicWakeOnMagicPacket == false)
            {
                var btnS5Womp = CreateButton(T("system.s5.enableWomp"), primary: false);
                btnS5Womp.Location = new Point(x, y);
                btnS5Womp.Click += async (_, _) => await EnableS5WakeOnMagicPacketAsync();
                Register(btnS5Womp, true);
                page.Controls.Add(btnS5Womp);
                y += ButtonH + 8;
            }

            if (snap.NicEnablePme == false)
            {
                var btnS5Pme = CreateButton(T("system.s5.enablePme"), primary: false);
                btnS5Pme.Location = new Point(x, y);
                btnS5Pme.Click += async (_, _) => await EnableS5EnablePmeAsync();
                Register(btnS5Pme, true);
                page.Controls.Add(btnS5Pme);
                y += ButtonH + 8;
            }

            var btnS5Configure = CreateButton(T("system.s5.configure"), primary: true);
            btnS5Configure.Location = new Point(x, y);
            btnS5Configure.Click += async (_, _) => await ConfigureS5WakeAsync();
            Register(btnS5Configure, true);
            page.Controls.Add(btnS5Configure);
            y += ButtonH + 8;
        }

        var s5Summary = AddWrappedLabel(
            page,
            new Point(x, y),
            ContentWidth,
            T("system.s5.summary", ReadyText(s5.Status)),
            UiTheme.FontBold,
            s5.Status == S5WakeStatus.Ready ? UiTheme.Good : s5.Status == S5WakeStatus.NotReady ? UiTheme.Bad : UiTheme.Warn);
        y += s5Summary.Height + 6;
        var s5Recommendations = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.s5.recommendations"), UiTheme.FontSmall, UiTheme.Text);
        y += s5Recommendations.Height + 10;

        // ---- 7. BIOS / USB power checklist (manual, never "verified")
        y = AddSectionTitle(page, x, y, T("system.section.bios"));
        var biosHint = AddWrappedLabel(page, new Point(x, y), ContentWidth, T("system.hint.bios"), UiTheme.FontSmall, UiTheme.Muted);
        y += biosHint.Height + 8;
        foreach (var key in new[] { "system.bios.pcie", "system.bios.erp", "system.bios.usb" })
        {
            var item = AddWrappedLabel(page, new Point(x, y), ContentWidth, "• " + T(key) + " — " + T("system.bios.checkManual"), UiTheme.Font, UiTheme.Text);
            y += item.Height + 4;
        }

        y += 10;
        page.AutoScrollMinSize = new Size(0, y + 16);
        page.ResumeLayout(true);
    }

    private string ActionName(int? value) =>
        value is >= 0 and <= 4 ? T("system.action." + value.Value.ToString(CultureInfo.InvariantCulture)) : "—";

    private string BoolText(bool? value, string on, string off, string unknown) => value switch { true => on, false => off, _ => unknown };

    /// <summary>v0.7.12: the verdict word of the S5 readiness line ("да" / "нет" / "неизвестно").</summary>
    private string ReadyText(S5WakeStatus status) => status switch
    {
        S5WakeStatus.Ready => T("system.s5.readyYes"),
        S5WakeStatus.NotReady => T("system.s5.readyNo"),
        _ => T("system.s5.readyUnknown"),
    };

    /// <summary>v0.7.12: plain display name of one S5 item (confirmation list / summary).</summary>
    private string S5ItemLabel(S5WakeItem item) => item switch
    {
        S5WakeItem.WakeOnMagicPacket => T("system.s5.itemWomp"),
        S5WakeItem.EnablePme => T("system.s5.itemPme"),
        S5WakeItem.WakeOnPattern => T("system.s5.itemPattern"),
        S5WakeItem.FastStartup => T("system.s5.itemFastStartup"),
        _ => T("system.s5.itemDeviceWake"),
    };

    // ------------------------------------------------------------------ adapters / WOL

    private void UpdateAdaptersUi(bool force)
    {
        if (!_built && !force)
        {
            return;
        }

        var adapters = _status?.Adapters ?? new List<AdapterStatus>();
        var signature = string.Join(";", adapters.Select(a => $"{a.Name}|{a.Description}|{a.Mac}|{a.IsUp}"));
        var changed = signature != _adapterSignature;
        if (changed || force)
        {
            _adapterSignature = signature;
            _adapters = adapters.ToList();
            var wasLoading = _loading;
            _loading = true;
            try
            {
                var currentMac = GetNormalizedMacOrEmpty(_txtMac?.Text);
                _cmbAdapter.Items.Clear();
                foreach (var adapter in _adapters)
                {
                    var statusText = T(adapter.IsUp ? "settings.wol.adapterUp" : "settings.wol.adapterDown");
                    _cmbAdapter.Items.Add($"{adapter.Name} — {adapter.Description} — {adapter.MacDisplay} ({statusText})");
                }

                var selected = -1;
                if (currentMac.Length == 12)
                {
                    selected = _adapters.FindIndex(a => string.Equals(a.Mac, currentMac, StringComparison.OrdinalIgnoreCase));
                }

                _cmbAdapter.SelectedIndex = selected >= 0 ? selected : -1;
            }
            finally
            {
                _loading = wasLoading;
            }
        }

        if (_lblWolDetected != null)
        {
            _lblWolDetected.Text = _adapters.Count > 0
                ? T("settings.wol.detected", _adapters[0].MacDisplay)
                : T("settings.wol.notDetected");
        }
    }

    private static string GetNormalizedMacOrEmpty(string? text) =>
        ProtocolValues.TryNormalizeMac(text, out var mac) ? mac : string.Empty;

    private void DetectMac()
    {
        // v0.7.3 (; 0.7.2 review N4): same busy guard as the other action handlers (the button stays enabled
        // while focused only for its own action; a second click must not change the MAC while another action runs).
        if (_busy)
        {
            return;
        }

        if (_adapters.Count == 0)
        {
            UpdateStatusForTest(T("settings.wol.notDetected"), false);
            return;
        }

        var best = _adapters[0];
        var wasLoading = _loading;
        _loading = true;
        try
        {
            _txtMac.Text = best.MacDisplay;
            _cmbAdapter.SelectedIndex = 0;
        }
        finally
        {
            _loading = wasLoading;
        }

        MarkDirty();
    }

    private void UpdateStatusForTest(string text, bool ok)
    {
        _lblTestResult.Text = text;
        _lblTestResult.ForeColor = ok ? UiTheme.Good : UiTheme.Bad;
    }

    // ------------------------------------------------------------------ status refresh

    private async Task RefreshStatusAsync()
    {
        if (!_built || _busy || _loading)
        {
            return;
        }

        try
        {
            var response = await _pipe.GetStatusAsync();
            var wasServiceAvailable = _serviceAvailable;
            _status = response?.Ok == true ? response.Status : null;
            _serviceAvailable = _status != null && _configFromService;
            // v0.7.16 (review m1): the service may have come back (the unavailable -> available edge, or the
            // autosave was waiting for it) — with pending edits, save promptly instead of leaving the red status
            // until the next edit.
            ResumeAutosaveAfterServiceRecovery(wasServiceAvailable);
            // v0.3.0: reflect an OTA session even if it was started by another client (or show its final state);
            // the tray's own polling loop (PollOtaAsync) handles progress/dialog when this window started the update.
            if (!_otaPolling && (_otaStatus?.InProgress == true || _tabs.SelectedTab == _pageUpdate))
            {
                try
                {
                    var previousOta = _otaStatus;
                    var otaResponse = await _pipe.GetOtaStatusAsync();
                    if (otaResponse?.Ota != null)
                    {
                        NoteOtaStatus(otaResponse.Ota);
                        // An OTA started by another client (e.g. CLI/script) finishes without PollOtaAsync. Keep the
                        // tab consistent: once it is done, the old "ready to update" candidate must not stay offered.
                        if (previousOta?.InProgress == true && otaResponse.Ota.Phase == "done" &&
                            _updateCandidate != null &&
                            string.Equals(_updateCandidate.Version, otaResponse.Ota.TargetVersion, StringComparison.Ordinal))
                        {
                            _updateCandidate = null;
                            // v0.7.7: the installed version is no longer "available"; the status line shows the done
                            // notice (and the progress caption the finished state) — no log box any more.
                            if (_firmwareAvailable != null && string.Equals(_firmwareAvailable, otaResponse.Ota.TargetVersion, StringComparison.Ordinal))
                            {
                                _firmwareAvailable = null;
                            }

                            SetUpdateMessage(T("update.progressDone", otaResponse.Ota.TargetVersion ?? "?"), UiTheme.Good);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.Debug($"SETTINGS ota status poll failed: {ex.Message}");
                }
            }

            UpdateStatusUi();
            await MaybePollPairingAsync();
        }
        catch (Exception ex)
        {
            _log.Warn($"SETTINGS refresh failed: {ex.Message}");
        }
    }

    private void UpdateUpdateUi()
    {
        if (_lblUpdateAgent == null)
        {
            return;
        }

        var connected = _serviceAvailable && _status?.Connection?.Connected == true;
        _lblUpdateAgent.Text = T("update.agentVersion", _status?.ServiceVersion ?? BuildInfo.Version);
        // v0.7.5 (; user decision 31.12 ~01:37): the user-visible firmware text is just the version — no
        // "(proto N)" suffix. The protocol number stays in the status model, logs and compatibility checks.
        _lblUpdateFirmware.Text = T(
            "update.firmwareVersion",
            FirmwareDisplayRules.ForUpdateTab(_status?.Dongle, connected, T("update.firmwareUnknown")));
        var transport = connected ? _status!.Connection.Transport : null;
        var connectedText = !connected
            ? T("update.disconnected")
            : string.Equals(transport, "wifi", StringComparison.OrdinalIgnoreCase)
                ? T("update.connectedWifi", _status!.Connection.Port ?? "—")
                : string.Equals(transport, "usb", StringComparison.OrdinalIgnoreCase)
                    ? T("update.connectedUsb", _status!.Connection.Port ?? "—")
                    : T("update.connected", _status!.Connection.Port ?? "—");
        _lblUpdateConnection.Text = T("update.connection", connectedText);
        var otaCap = connected && _status?.Dongle?.Ota == true;
        var wifiLink = OtaTransportRules.IsWifiTransport(transport);
        var wifiOtaSupported = !wifiLink || OtaTransportRules.IsOtaOverWifiSupported(_status?.Dongle?.Firmware);
        _lblUpdateOta.Text = !connected
            ? T("update.otaUnavailableNoDongle")
            : !otaCap
                ? T("update.otaUnavailableOld")
                : wifiLink
                    ? T(wifiOtaSupported ? "update.otaAvailableWifi" : "update.otaWifiOldFirmware")
                    : T("update.otaAvailable");
        _lblUpdateOta.ForeColor = otaCap && wifiOtaSupported ? UiTheme.Good : connected ? UiTheme.Warn : UiTheme.Muted;
        UpdateOtaUi();
    }

    private void UpdateStatusUi()
    {
        if (!_built)
        {
            return;
        }

        var connected = _serviceAvailable && _status?.Connection?.Connected == true;
        _banner.Visible = !(_serviceAvailable && _configFromService);
        _devBanner.Visible = _devSimulated;

        var transport = connected ? _status!.Connection.Transport : null;
        var wifiLink = string.Equals(transport, "wifi", StringComparison.OrdinalIgnoreCase);
        _lblConnection.Text = !_serviceAvailable
            ? T("settings.status.serviceUnavailable")
            : connected
                ? wifiLink
                    ? T("status.connectionWifi", _status!.Connection.Port ?? "—")
                    : string.Equals(transport, "usb", StringComparison.OrdinalIgnoreCase)
                        ? T("status.connectionUsb", _status!.Connection.Port ?? "—")
                        : T("status.connectionDev", _status!.Connection.Port ?? "—")
                : T("status.connectionNone");
        _lblConnection.ForeColor = connected ? UiTheme.Good : _serviceAvailable ? UiTheme.Text : UiTheme.Bad;

        if (_lblPort.Tag is Label portTitle)
        {
            portTitle.Text = T(wifiLink ? "settings.status.address" : "settings.status.port");
        }

        _lblPort.Text = connected ? _status!.Connection.Port ?? "—" : "—";
        // v0.7.5 (; user decision 31.12 ~01:37): just the firmware version — no "(proto N)" (and no "?" for a
        // missing protocol). Protocol remains in the model, logs and compatibility checks.
        _lblFirmware.Text = FirmwareDisplayRules.ForStatusTab(_status?.Dongle, connected);

        if (connected && _status!.Pc != null)
        {
            if (_status.Pc.Pending == true)
            {
                _lblPc.Text = T("settings.status.pcPending");
                _lblPc.ForeColor = UiTheme.Warn;
            }
            else if (_status.Pc.Pc == true)
            {
                _lblPc.Text = T("settings.status.pcOn");
                _lblPc.ForeColor = UiTheme.Good;
            }
            else if (_status.Pc.Pc == false)
            {
                _lblPc.Text = T("settings.status.pcOff");
                _lblPc.ForeColor = UiTheme.Text;
            }
            else
            {
                _lblPc.Text = T("settings.status.pcUnknown");
                _lblPc.ForeColor = UiTheme.Muted;
            }
        }
        else
        {
            _lblPc.Text = connected ? T("settings.status.pcUnknown") : "—";
            _lblPc.ForeColor = UiTheme.Muted;
        }

        _lblService.Text = _serviceAvailable
            ? (_devSimulated
                ? T("settings.status.serviceDev", _status?.ServiceVersion ?? BuildInfo.Version)
                : T("settings.status.serviceRunning", _status?.ServiceVersion ?? BuildInfo.Version))
            : T("settings.status.serviceStopped");

        // v0.5.0: the three radio buttons mirror the dongle's selected mode (STATE sel=…, incl. a change made in
        // Yandex); there is no renaming anymore — the localized names are fixed (Hibernate / Sleep / Shut down).
        SyncModeRadios();
        if (connected && _status!.Pc?.Selected is int selectedEndpoint && selectedEndpoint is 4 or 5 or 6)
        {
            _lblModeLine.Text = T("status.modeLine", ModeName(selectedEndpoint));
            _lblModeLine.ForeColor = UiTheme.AccentDark;
        }
        else
        {
            _lblModeLine.Text = T("status.modeLine", T("status.modeNone"));
            _lblModeLine.ForeColor = UiTheme.Muted;
        }

        if (_lblModeNote != null)
        {
            if (_modeSelecting)
            {
                _lblModeNote.Text = T("status.modes.applying");
                _lblModeNote.ForeColor = UiTheme.AccentDark;
            }
            else if (_modeNoteText != null)
            {
                _lblModeNote.Text = _modeNoteText;
                _lblModeNote.ForeColor = _modeNoteError ? UiTheme.Bad : UiTheme.Good;
            }
            else if (!ModeSelectionAllowed)
            {
                // v0.6.0 (nit N2 of 0.5.0): on firmware older than 0.5.0 the selection cannot work — point to the Update tab.
                var oldModeFirmware = connected && !PairingRules.IsModeSelectionFirmwareSupported(_status?.Dongle?.Firmware);
                _lblModeNote.Text = T(oldModeFirmware ? "status.modes.oldFirmwareHint" : "status.modes.disabledHint");
                _lblModeNote.ForeColor = UiTheme.Muted;
            }
            else
            {
                _lblModeNote.Text = string.Empty;
            }
        }

        // v0.7.1: the countdown / "Cancel action" banner at the top of the Status block (hidden when idle).
        UpdateStatusActionBanner(_serviceAvailable ? _status?.Agent?.ScheduledAction : null);

        if (!_serviceAvailable && !_busy && _lblTestResult != null)
        {
            _lblTestResult.Text = string.Empty;
        }

        UpdateWifiUi();
        UpdateAdaptersUi(force: false);
        UpdateUpdateUi();
        UpdateEnabledState();
        UpdatePairingUi();
    }

    /// <summary>v0.4.0: Wi‑Fi fallback texts in Status/Settings (no secrets; access is shown as configured / not).</summary>
    private void UpdateWifiUi()
    {
        if (!_built)
        {
            return;
        }

        var wifi = _serviceAvailable ? _status?.Wifi : null;
        var connected = _serviceAvailable && _status?.Connection?.Connected == true;
        var transport = connected ? _status!.Connection.Transport : null;
        var tokenConfigured = wifi?.TokenConfigured ?? WifiAuth.IsValidTokenHex(_config.Wifi?.Token ?? string.Empty);

        if (_lblWifiHint != null)
        {
            string hint;
            if (!_serviceAvailable)
            {
                hint = string.Empty;
            }
            else if (connected)
            {
                if (string.Equals(transport, "wifi", StringComparison.OrdinalIgnoreCase))
                {
                    hint = T("wifi.onBattery");
                }
                else if (string.Equals(transport, "usb", StringComparison.OrdinalIgnoreCase) && _status?.Dongle?.NetAvailable == false)
                {
                    hint = T("wifi.dongleNoNet");
                }
                else
                {
                    hint = string.Empty;
                }
            }
            else
            {
                var state = wifi?.State ?? "searching";
                hint = state switch
                {
                    "disabled" => T("wifi.state.disabled"),
                    "token_missing" => T("wifi.needUsbBind"),
                    "no_device" => T("wifi.notFoundBoth"),
                    "usb_priority" => T("wifi.state.usb_priority"),
                    "busy" => T("wifi.state.busy"),
                    "auth_failed" => T("wifi.state.auth_failed"),
                    "error" => T("wifi.state.error"),
                    _ => T("wifi.state.searching"),
                };
            }

            // v0.7.2: the hint keeps its reserved 36 px and stays Visible; only its text changes. An empty
            // text draws nothing, and toggling Visible on a scrolled AutoScroll page put the label at its unscrolled
            // position (WinForms quirk).
            _lblWifiHint.Text = hint;
        }

        if (_lblWifiAccess != null)
        {
            _lblWifiAccess.Text = T("wifi.access", T(tokenConfigured ? "wifi.accessConfigured" : "wifi.accessNotConfigured"));
            _lblWifiAccess.ForeColor = tokenConfigured ? UiTheme.Good : UiTheme.Warn;
        }

        if (_lblWifiState != null)
        {
            var state = wifi?.State;
            _lblWifiState.Text = string.IsNullOrEmpty(state)
                ? (_serviceAvailable ? T("wifi.state.searching") : string.Empty)
                : WifiStateText(state);
        }
    }

    private string WifiStateText(string state) => state switch
    {
        "disabled" => T("wifi.state.disabled"),
        "token_missing" => T("wifi.state.token_missing"),
        "no_device" => T("wifi.state.no_device"),
        "auth_failed" => T("wifi.state.auth_failed"),
        "usb_priority" => T("wifi.state.usb_priority"),
        "busy" => T("wifi.state.busy"),
        "connected" => T("wifi.state.connected"),
        "error" => T("wifi.state.error"),
        _ => T("wifi.state.searching"),
    };

    private static int RemainingSecondsFor(AgentStatus? status)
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

    private string ActionLabel(string? action)
    {
        if (string.IsNullOrEmpty(action))
        {
            return string.Empty;
        }

        var key = "settings.action." + action;
        return L10n.HasKey(_lang, key) ? L10n.Get(_lang, key) : action;
    }

    /// <summary>
    /// v0.7.1: the scheduled-action banner at the top of the Status block. Shown only while an action is
    /// scheduled: a bold "Scheduled: Hibernate in 7 s" line, a remaining-time bar and the "Cancel action" button in
    /// the same row. When hidden, every block below moves up by the banner height (no empty gap). The countdown,
    /// cancel request and STATE behaviour themselves are unchanged.
    /// </summary>
    private void UpdateStatusActionBanner(string? scheduled)
    {
        if (_pnlStatusAction == null || _pnlStatusAction.IsDisposed || _statusBelowAction.Count == 0)
        {
            return;
        }

        var show = scheduled != null;
        // v0.7.1 (M1): Visible follows the state on EVERY refresh. The window can be opened while an action is
        // already scheduled (countdown after "Off" in Yandex): the first refresh then has show=true right after
        // BuildStatusPage, where the panel is hidden with its slot reserved. Apply() reports the required visibility
        // and whether the layout must shift; only the shift is skipped when the layout state has not changed.
        var shiftLayout = _statusActionBanner.Apply(show);
        _pnlStatusAction.Visible = _statusActionBanner.Visible;
        // v0.7.2: on an AutoScroll page that is scrolled, WinForms keeps child.Top viewport-relative
        // (logical − scroll) and does not move a hidden control while the page scrolls. The banner is hidden while
        // idle, so when it is shown on a scrolled page it must be placed explicitly; the blocks below are shifted in
        // viewport coordinates too (AutoScrollPosition.Y is negative when scrolled). Without this the banner and the
        // shifted blocks landed at their unscrolled positions and overlapped.
        var scrollOffset = _pageStatus.AutoScrollPosition.Y;
        if (show)
        {
            _pnlStatusAction.Top = _statusActionTop + scrollOffset;
        }
        if (shiftLayout)
        {
            var shift = show ? 0 : -_statusActionHeight;
            foreach (var (control, top) in _statusBelowAction)
            {
                if (!control.IsDisposed)
                {
                    control.Top = top + shift + scrollOffset;
                }
            }

            // AutoScrollMinSize is built with the banner shown; follow the banner so the page has no trailing gap.
            var height = _pageStatus.AutoScrollMinSize.Height;
            if (height > 0)
            {
                _pageStatus.AutoScrollMinSize = new Size(0, height + shift);
            }
        }

        if (!show)
        {
            if (_lblCountdown.Text.Length > 0)
            {
                _lblCountdown.Text = string.Empty;
            }

            return;
        }

        var remaining = RemainingSecondsFor(_status);
        _lblCountdown.Text = T("settings.power.countdown", ActionLabel(scheduled), remaining);
        // Remaining-time bar: fraction = remaining / total delay (ExecuteAtUtc - ScheduledAtUtc) when both are known;
        // an action without a known delay shows a full bar while it is pending.
        var total = 0.0;
        if (_status?.Agent?.ExecuteAtUtc is DateTime executeAt &&
            _status.Agent.ScheduledAtUtc is DateTime scheduledAt &&
            executeAt > scheduledAt)
        {
            total = (executeAt - scheduledAt).TotalSeconds;
        }

        var width = _pnlActionBarBg.Width;
        var fraction = total > 0 ? Math.Clamp(remaining / total, 0.0, 1.0) : (remaining > 0 ? 1.0 : 0.0);
        _pnlActionBarFill.Width = Math.Max(0, Math.Min(width, (int)Math.Round(width * fraction)));
    }

    private void UpdateEnabledState()
    {
        if (!_built)
        {
            return;
        }

        // v0.7.2: a control that currently has keyboard focus keeps its enabled state while an action is
        // running if it would be enabled when nothing is busy (BusyFocusRules). Otherwise disabling the clicked button
        // makes WinForms move focus to the next enabled control — "Open logs"/"Open configuration" at the bottom of the
        // Settings page — and the AutoScroll page jumps to the bottom. All non-busy invariants (no service, dev/
        // read-only, old firmware, OTA blocked, flash lock, …) are still applied through the idle/now pair.
        var focused = FocusedControl();
        void SetEnabled(Control control, bool enabledNow, bool enabledWhenIdle) =>
            control.Enabled = BusyFocusRules.EffectiveEnabled(enabledNow, enabledWhenIdle, _busy, ReferenceEquals(control, focused));

        var editable = ConfigEditable;
        var editableIdle = ConfigEditableIdle;
        var serviceActions = _serviceAvailable && _configFromService && !_busy;
        var serviceActionsIdle = _serviceAvailable && _configFromService;
        SetEnabled(_btnTestWol, serviceActions, serviceActionsIdle);
        SetEnabled(_btnCancelAction, serviceActions && _status?.Agent?.ScheduledAction != null, serviceActionsIdle && _status?.Agent?.ScheduledAction != null);

        SetEnabled(_numDelay, editable, editableIdle);
        SetEnabled(_chkWolEnabled, editable, editableIdle);
        SetEnabled(_chkHidEnabled, editable, editableIdle);
        SetEnabled(_cmbHidKey, editable, editableIdle);
        SetEnabled(_cmbLang, editable, editableIdle);
        SetEnabled(_cmbPortMode, editable, editableIdle);
        SetEnabled(_txtPort, editable && _cmbPortMode.SelectedIndex == 1, editableIdle && _cmbPortMode.SelectedIndex == 1);
        SetEnabled(_chkPortProbe, editable, editableIdle);
        SetEnabled(_txtMac, editable, editableIdle);
        SetEnabled(_btnDetectMac, editable, editableIdle);
        SetEnabled(_cmbAdapter, editable && _adapters.Count > 0, editableIdle && _adapters.Count > 0);
        // v0.4.0: Wi‑Fi fallback controls. "Find now" needs Wi‑Fi enabled; re-bind requires the service and USB
        // (the engine answers usb_required / net_not_ready if the dongle is not attached over USB).
        if (_chkWifiEnabled != null)
        {
            SetEnabled(_chkWifiEnabled, editable, editableIdle);
            SetEnabled(_txtWifiHost, editable, editableIdle);
            SetEnabled(_txtWifiPort, editable, editableIdle);
            SetEnabled(_btnWifiFind, editable && _chkWifiEnabled.Checked, editableIdle && _chkWifiEnabled.Checked);
            SetEnabled(_btnWifiRebind, serviceActions, serviceActionsIdle);
        }

        // v0.5.0: mode selection is available only over a live dongle link (USB or Wi‑Fi); dev console,
        // simulated power, a missing service, an in-flight selection and busy operations disable the radios.
        var modeSelectable = ModeSelectionAllowed;
        var modeSelectableIdle = ModeSelectionAllowedIdle;
        foreach (var radio in _modeRadios.Values)
        {
            SetEnabled(radio, modeSelectable, modeSelectableIdle);
        }

        UpdatePairingUi();

        var systemAllowed = SystemApplyAllowed;
        var systemAllowedIdle = SystemApplyAllowedIdle;
        foreach (var (control, extra) in _systemEnabledControls)
        {
            if (!control.IsDisposed)
            {
                SetEnabled(control, systemAllowed && extra, systemAllowedIdle && extra);
            }
        }

        if (_btnSysRefresh != null)
        {
            // The Refresh button does not set _busy itself (only _systemLoading guards re-entry) and its page keeps the
            // view across the rebuild; it stays disabled while another action is running, as before.
            _btnSysRefresh.Enabled = !_busy;
        }

        if (_btnUpdateCheck != null)
        {
            UpdateOtaUi();
        }
    }

    /// <summary>v0.7.16: a Settings field changed. The change bumps the form revision (latest wins), shows
    /// the muted "Saving..." state and arms the debounce: switches/lists/numbers ~450 ms, text fields ~850 ms. A text
    /// field also commits immediately on Leave / Enter. Nothing here blocks the window or opens a dialog; the request
    /// itself runs in RunAutosaveAsync and an invalid value is reported in the status line. A change made during the
    /// close-time flush is still tracked (revision): FlushAllPendingSavesAsync sees it as Superseded and saves again,
    /// while ScheduleAutosave does not arm a timer then (v0.7.16, review N1).</summary>
    private void MarkDirty(SettingsChangeKind kind = SettingsChangeKind.Immediate)
    {
        if (_loading || !_built || _allowClose)
        {
            return;
        }

        var delay = _autosave.OnChanged(kind);
        SetSaveState(T("settings.saving"), UiTheme.Muted);
        ScheduleAutosave(delay);
    }

    /// <summary>v0.7.16: text fields of the Settings tab: typing waits for the text debounce, leaving the
    /// field or Enter commits immediately (when valid; otherwise the error is shown and nothing is sent).</summary>
    private void WireAutosaveText(TextBox box, bool normalizeMac = false)
    {
        box.TextChanged += (_, _) => MarkDirty(SettingsChangeKind.Text);
        box.Leave += (_, _) =>
        {
            if (normalizeMac)
            {
                NormalizeMacOnLeave();
            }

            CommitTextEdit();
        };
        box.KeyDown += OnTextKeyDown;
    }

    private void CommitTextEdit()
    {
        if (_loading || !_built || _closingInProgress || _allowClose || !_autosave.Dirty)
        {
            return;
        }

        _autosaveTimer.Stop();
        _ = RunAutosaveAsync();
    }

    private void OnTextKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Enter)
        {
            return;
        }

        e.SuppressKeyPress = true;
        CommitTextEdit();
    }

    /// <summary>v0.7.16: a valid MAC is shown in the canonical XX:XX:XX:XX:XX:XX form when the field is
    /// left. Typing is never reformatted; the same value is saved either way.</summary>
    private void NormalizeMacOnLeave()
    {
        if (_loading || !_built)
        {
            return;
        }

        if (ProtocolValues.TryNormalizeMac(_txtMac.Text, out var mac) && mac.Length == 12)
        {
            var shown = ProtocolValues.FormatMacForDisplay(mac);
            if (!string.Equals(shown, _txtMac.Text, StringComparison.Ordinal))
            {
                _txtMac.Text = shown;
            }
        }
    }

    // ------------------------------------------------------------------ actions

    private async Task TestWolAsync()
    {
        if (_busy)
        {
            return;
        }

        // v0.7.16: "Test WOL" uses the saved config — wait for / flush the pending autosave first. An
        // invalid pending value is reported in the status line and the test does not start.
        if (!await FlushPendingSaveAsync())
        {
            return;
        }

        if (_busy)
        {
            return;
        }

        _busy = true;
        UpdateEnabledState();
        UpdateStatusForTest(T("settings.wol.testing"), true);
        _lblTestResult.ForeColor = UiTheme.Muted;
        try
        {
            var response = await _pipe.TestWolAsync();
            if (response == null)
            {
                UpdateStatusForTest(T("settings.wol.testFailed", T("settings.wol.testServiceTimeout")), false);
            }
            else if (response.Test != null && response.Test.Ok)
            {
                var statusResp = await _pipe.GetStatusAsync();
                if (statusResp?.Ok == true)
                {
                    _status = statusResp.Status;
                }

                var mac = _status?.Dongle?.Mac;
                var shown = !string.IsNullOrEmpty(mac) && mac.Length == 12 ? ProtocolValues.FormatMacForDisplay(mac) : ProtocolValues.FormatMacForDisplay(GetNormalizedMacOrEmpty(_txtMac.Text));
                UpdateStatusForTest(T("settings.wol.testOk", shown), true);
            }
            else
            {
                var error = response.Test?.Error ?? response.Error ?? PipeProtocol.ErrInternal;
                var message = error switch
                {
                    PipeProtocol.ErrNotConnected => T("settings.wol.testNoLink"),
                    PipeProtocol.ErrNoMac => T("settings.wol.testNoMac"),
                    PipeProtocol.ErrNoResponse => T("settings.wol.testTimeout"),
                    PipeProtocol.ErrWolNotSent => T("error.wol_not_sent"),
                    _ => TrayAppContext.LocalizeError(_lang, error, null),
                };
                UpdateStatusForTest(T("settings.wol.testFailed", message), false);
            }
        }
        catch (Exception ex)
        {
            _log.Error($"SETTINGS test WOL failed: {ex.GetType().Name}: {ex.Message}");
            UpdateStatusForTest(T("settings.wol.testFailed", T("error.internal")), false);
        }
        finally
        {
            _busy = false;
            UpdateEnabledState();
        }
    }

    private async Task CancelScheduledActionAsync()
    {
        if (_busy || !_built)
        {
            return;
        }

        _busy = true;
        UpdateEnabledState();
        try
        {
            _log.Info("SETTINGS cancel action requested");
            var response = await _pipe.CancelActionAsync();
            if (response?.Ok == true)
            {
                _log.Info($"SETTINGS action cancelled action={response.Action} detail={response.Detail}");
                var statusResp = await _pipe.GetStatusAsync();
                _status = statusResp?.Ok == true ? statusResp.Status : null;
                _serviceAvailable = _status != null && _configFromService;
            }
            else
            {
                var error = response?.Error ?? "service_unavailable";
                DialogForm.ShowMessage(this, T("dialog.title"), TrayAppContext.LocalizeError(_lang, error, response?.Detail), T("dialog.ok"));
            }
        }
        catch (Exception ex)
        {
            _log.Error($"SETTINGS cancel action failed: {ex.GetType().Name}: {ex.Message}");
            DialogForm.ShowMessage(this, T("dialog.title"), T("error.internal"), T("dialog.ok"));
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                UpdateStatusUi();
            }
        }
    }

    private void OpenLogs()
    {
        var logsDir = AppPaths.LogsDirectory(_dataDir);
        try
        {
            Directory.CreateDirectory(logsDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{logsDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error($"SETTINGS open logs failed: {ex.Message}");
            DialogForm.ShowMessage(this, T("dialog.title"), T("error.logs_missing"), T("dialog.ok"));
        }
    }

    private void OpenConfig()
    {
        var path = AppPaths.ConfigPath(_dataDir);
        if (!File.Exists(path))
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("error.config_missing"), T("dialog.ok"));
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error($"SETTINGS open config failed: {ex.Message}");
            DialogForm.ShowMessage(this, T("dialog.title"), T("error.read_failed"), T("dialog.ok"));
        }
    }

    // ------------------------------------------------------------------ saving

    /// <summary>v0.7.0: OTA over Wi‑Fi is blocked only on firmware older than 0.7.0 (0.5.0–0.6.0 reject OTA
    /// over TCP with usb_only). Last-minute guard for the update actions; the buttons are disabled in the same state.</summary>
    private bool IsOtaBlockedOnWifi() =>
        _serviceAvailable &&
        _status?.Connection?.Connected == true &&
        OtaTransportRules.IsOtaBlockedOnWifi(_status.Connection.Transport, _status.Dongle?.Firmware);

    /// <summary>v0.4.0: "Find now" — UDP discovery (up to ~1 s); shows what was found, never changes the config.</summary>
    private async Task WifiFindNowAsync()
    {
        if (_busy || _otaPolling || !_built || !_serviceAvailable || !_configFromService)
        {
            return;
        }

        // v0.7.16: the scan uses the saved config (Wi-Fi enabled etc.) — flush the pending autosave first.
        if (!await FlushPendingSaveAsync() || _busy || _otaPolling)
        {
            return;
        }

        _busy = true;
        UpdateEnabledState();
        try
        {
            // v0.7.2: _lblWifiFound is always Visible (its 36 px row is reserved); only text/colour change.
            _lblWifiFound.ForeColor = UiTheme.Muted;
            _lblWifiFound.Text = T("wifi.finding");
            var response = await _pipe.WifiScanAsync(timeoutMs: 900);
            if (response?.Ok == true)
            {
                var found = response.WifiFound ?? new List<WifiFoundInfo>();
                if (found.Count == 1)
                {
                    _lblWifiFound.Text = T("wifi.found", $"{found[0].Name} — {found[0].Ip}:{found[0].Port}");
                    _lblWifiFound.ForeColor = UiTheme.Good;
                }
                else if (found.Count > 1)
                {
                    _lblWifiFound.Text = T("wifi.foundMany", found.Count, string.Join("; ", found.Select(f => $"{f.Name} — {f.Ip}:{f.Port}")));
                    _lblWifiFound.ForeColor = UiTheme.Good;
                }
                else
                {
                    _lblWifiFound.Text = T("wifi.notFound");
                    _lblWifiFound.ForeColor = UiTheme.Warn;
                }
            }
            else if (response?.Error == PipeProtocol.ErrWifiDisabled)
            {
                _lblWifiFound.Text = T("wifi.scanDisabled");
                _lblWifiFound.ForeColor = UiTheme.Warn;
            }
            else
            {
                _lblWifiFound.Text = T("wifi.notFound");
                _lblWifiFound.ForeColor = UiTheme.Warn;
            }

            _log.Info($"SETTINGS wifi scan: ok={response?.Ok == true} found={response?.WifiFound?.Count ?? 0} error={response?.Error ?? "none"}");
        }
        catch (Exception ex)
        {
            _log.Debug($"SETTINGS wifi scan failed: {ex.Message}");
            _lblWifiFound.Text = T("wifi.notFound");
            _lblWifiFound.ForeColor = UiTheme.Warn;
        }
        finally
        {
            _busy = false;
            UpdateEnabledState();
            UpdateStatusUi();
        }
    }

    /// <summary>v0.4.0: "Re-bind Wi‑Fi access" — rotates the access secret on the service and re-provisions the
    /// dongle over USB. Requires an active USB connection; the secret itself never crosses the pipe or the UI.</summary>
    private async Task WifiRebindAsync()
    {
        if (_busy || _otaPolling || !_built || !_serviceAvailable || !_configFromService)
        {
            return;
        }

        // v0.7.16: re-binding provisions the dongle from the saved config — flush the pending autosave first.
        if (!await FlushPendingSaveAsync() || _busy || _otaPolling)
        {
            return;
        }

        _busy = true;
        UpdateEnabledState();
        try
        {
            var response = await _pipe.WifiRebindAsync();
            if (response?.Ok == true)
            {
                _lblWifiFound.ForeColor = UiTheme.Good;
                _lblWifiFound.Text = T("wifi.rebindOk");
                _log.Info("SETTINGS wifi access re-bound over USB (value redacted)");
            }
            else
            {
                _lblWifiFound.ForeColor = UiTheme.Warn;
                var error = response?.Error ?? "service_unavailable";
                // v0.4.1 (review 0.4.0 N3): the service only says ok after the dongle confirmed PROVISION|ok. A failed
                // confirmation rolls the access back and is shown with a simple "try again over USB" message.
                _lblWifiFound.Text = error switch
                {
                    PipeProtocol.ErrProvisionFailed => T("wifi.rebindFailed"),
                    PipeProtocol.ErrBusy => T("wifi.rebindFailed"),
                    PipeProtocol.ErrInternal => T("wifi.rebindFailed"),
                    _ => response?.Detail == "net_not_ready" ? T("wifi.rebindNetNotReady") : T("wifi.rebindNeedUsb"),
                };
                _log.Info($"SETTINGS wifi re-bind refused: error={error} detail={response?.Detail ?? "-"}");
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"SETTINGS wifi re-bind failed: {ex.Message}");
            _lblWifiFound.ForeColor = UiTheme.Warn;
            _lblWifiFound.Text = T("wifi.rebindNeedUsb");
        }
        finally
        {
            _busy = false;
            UpdateEnabledState();
            UpdateStatusUi();
        }
    }

    // ------------------------------------------------------------------ autosave (v0.7.16)

    /// <summary>v0.7.16: the autosave status line lives at the bottom of the Settings tab only — it is not
    /// a shared footer. Colour: muted (Saving... / the idle hint), green (Saved), red (validation / service error).</summary>
    private void SetSaveState(string text, Color color)
    {
        if (_lblSaveState == null || _lblSaveState.IsDisposed)
        {
            return;
        }

        _lblSaveState.Text = text ?? string.Empty;
        _lblSaveState.ForeColor = color;
    }

    private void ScheduleAutosave(int delayMs)
    {
        if (!_built || IsDisposed || _allowClose || _closingInProgress)
        {
            return;
        }

        _autosaveTimer.Stop();
        _autosaveTimer.Interval = Math.Max(1, delayMs);
        _autosaveTimer.Start();
    }

    /// <summary>v0.7.16 (review m1): RefreshStatusAsync recomputes _serviceAvailable and passes the previous
    /// value. If the service is back — the autosave was waiting for it (red status, Dirty) or this refresh saw the
    /// unavailable -> available edge — retry promptly with a fresh backoff instead of waiting for the 2 s service timer
    /// or the next edit. A Failed request while the service was available all along keeps its own backoff: otherwise
    /// every 800 ms status poll would reset the pause into a request storm.</summary>
    private void ResumeAutosaveAfterServiceRecovery(bool wasServiceAvailable)
    {
        if (!_built || _allowClose || _closingInProgress || _busy)
        {
            return;
        }

        if (!_serviceAvailable || !_configFromService || !_autosave.Dirty || _saveInFlightTask is { IsCompleted: false })
        {
            return;
        }

        if (!_autosaveAwaitingService && wasServiceAvailable)
        {
            return; // the service was available throughout: a Failed request keeps its 1 / 2 / 5 s backoff
        }

        _autosaveAwaitingService = false;
        _autosave.ResetBackoff();
        ScheduleAutosave(SettingsAutosaveRules.RecoveredRetryMs);
    }

    /// <summary>v0.7.16: saves the pending valid state now (the debounce elapsed / the text field was left /
    /// Enter). An invalid value is reported in the status line and nothing is sent; the pending edits are kept so that
    /// fixing the value saves automatically (or the close handler asks). An unavailable service is reported in the
    /// status line too, and a slow local retry is armed (v0.7.16, review m1) — nothing is sent until it is
    /// back; a failed request is retried with a growing backoff by SaveConfigCoreAsync.</summary>
    private async Task RunAutosaveAsync()
    {
        if (!_built || _allowClose || _closingInProgress)
        {
            return;
        }

        if (_saveInFlightTask is { IsCompleted: false })
        {
            return; // the running request's completion re-schedules when newer edits arrived meanwhile
        }

        if (!_autosave.Dirty)
        {
            return;
        }

        if (_busy)
        {
            // Another action (Test WOL, OTA, ...) is running: no CONFIG request concurrently with it; retry shortly.
            ScheduleAutosave(SettingsAutosaveRules.BusyRetryMs);
            return;
        }

        if (!_serviceAvailable || !_configFromService)
        {
            // v0.7.16 (review m1): the service is not reachable — red status and a slow local retry (2 s);
            // nothing is sent until it is back. No _busy: the window stays usable.
            _autosaveAwaitingService = true;
            SetSaveState(T("error.save_failed"), UiTheme.Bad);
            ScheduleAutosave(SettingsAutosaveRules.ServiceUnavailableRetryMs);
            return;
        }

        _autosaveAwaitingService = false; // the service is considered available again

        if (!TryBuildConfig(out var cfg, out var errorText))
        {
            SetSaveState(errorText, UiTheme.Bad);
            return;
        }

        await StartSaveAsync(cfg);
    }

    /// <summary>v0.7.16: starts one SetConfig request for the current revision. SettingsAutosaveState owns
    /// the revision / dirty / saving flags, so a change that arrives while the request is in flight is not lost.</summary>
    private Task<bool> StartSaveAsync(AgentConfig cfg)
    {
        var task = SaveConfigCoreAsync(cfg);
        _saveInFlightTask = task;
        return task;
    }

    private async Task<bool> SaveConfigCoreAsync(AgentConfig cfg)
    {
        if (_autosave.TryBeginSave() is not long rev)
        {
            return false;
        }

        SetSaveState(T("settings.saving"), UiTheme.Muted);
        AgentConfig? savedConfig = null;
        var failureText = T("error.save_failed");
        try
        {
            var response = await _pipe.SetConfigAsync(cfg);
            if (response?.Ok == true)
            {
                savedConfig = response.Config ?? cfg;
            }
            else
            {
                var error = response?.Error ?? "service_unavailable";
                _log.Info($"SETTINGS save failed: error={error} detail={response?.Detail ?? "-"}");
                failureText = T("error.save_failed") + ": " + TrayAppContext.LocalizeError(_lang, error, response?.Detail);
            }
        }
        catch (Exception ex)
        {
            _log.Error($"SETTINGS save failed: {ex.GetType().Name}: {ex.Message}");
        }

        if (_allowClose || IsDisposed)
        {
            _autosave.CompleteSave(rev, false);
            return false;
        }

        if (savedConfig == null)
        {
            _autosave.CompleteSave(rev, false);
            SetSaveState(failureText, UiTheme.Bad);
            // v0.7.16 (review m1): retry with backoff (1 s → 2 s → 5 s, cap) — FailedAttempts is incremented
            // by CompleteSave above and reset by a success, a new change (revision) or the service recovery. Invalid
            // input is not retried at all: TryBuildConfig shows the validation error until the value is fixed.
            ScheduleAutosave(SettingsAutosaveRules.DelayAfterFailure(_autosave.FailedAttempts));
            return false;
        }

        _config = savedConfig;
        _log.Info($"SETTINGS saved (delay={_config.PowerDelaySeconds}s, language={_config.Language})");
        _onSaved();
        _autosaveAwaitingService = false;
        var outcome = _autosave.CompleteSave(rev, true);
        if (outcome == SettingsSaveOutcome.Saved)
        {
            var newLang = L10n.ResolveLanguage(_config.Language, CultureInfo.CurrentUICulture);
            if (!string.Equals(newLang, _lang, StringComparison.Ordinal))
            {
                _lang = newLang;
                RebuildUi(_tabs.SelectedIndex);
            }
            else
            {
                SetSaveState(T("settings.saved"), UiTheme.Good);
                UpdateStatusUi();
            }
        }
        else if (outcome == SettingsSaveOutcome.Superseded)
        {
            // A newer change arrived while the request was in flight: keep it pending and save again promptly (latest
            // wins). The language rebuild, if any, waits for a save with no newer edits so that nothing is lost.
            SetSaveState(T("settings.saving"), UiTheme.Muted);
            ScheduleAutosave(SettingsAutosaveRules.RetryDelayMs);
        }

        return true;
    }

    /// <summary>v0.7.16: waits for the save in flight (if any) and saves the current state once for an action
    /// that depends on the saved config (Test WOL / Find now / Re-bind Wi-Fi). Edits made after the click are left to
    /// the autosave (the action uses the config saved at the click).</summary>
    private async Task<bool> FlushPendingSaveAsync()
    {
        _autosaveTimer.Stop();
        var inFlight = _saveInFlightTask;
        if (inFlight is { IsCompleted: false })
        {
            try
            {
                await inFlight;
            }
            catch
            {
                // the request reports its own failure in the status line
            }
        }

        if (!_autosave.Dirty)
        {
            return true;
        }

        if (!_built || !_serviceAvailable || !_configFromService)
        {
            SetSaveState(T("error.save_failed"), UiTheme.Bad);
            // v0.7.16 (review m1): this path stopped the autosave timer above, so the slow retry must be
            // re-armed here — otherwise a service that went down between the action's entry check and this flush
            // would leave the pending edits dirty with no timer until the next edit / close (and the action is
            // aborted: nothing was sent). RefreshStatusAsync still resumes it promptly once the service is back.
            if (_built && !_allowClose && !_closingInProgress)
            {
                _autosaveAwaitingService = true;
                ScheduleAutosave(SettingsAutosaveRules.ServiceUnavailableRetryMs);
            }
            return false;
        }

        if (!TryBuildConfig(out var cfg, out var errorText))
        {
            SetSaveState(errorText, UiTheme.Bad);
            return false;
        }

        return await StartSaveAsync(cfg);
    }

    /// <summary>v0.7.16: close-time flush: waits for the save in flight, then saves until there are no
    /// pending edits or a save fails / the input is invalid. The close handler shows Stay / Close-without-saving when
    /// this returns false.</summary>
    private async Task<bool> FlushAllPendingSavesAsync()
    {
        _autosaveTimer.Stop();
        var inFlight = _saveInFlightTask;
        if (inFlight is { IsCompleted: false })
        {
            try
            {
                await inFlight;
            }
            catch
            {
                // reported in the status line
            }
        }

        while (_autosave.Dirty)
        {
            if (_allowClose || IsDisposed)
            {
                return false;
            }

            if (!_serviceAvailable || !_configFromService)
            {
                SetSaveState(T("error.save_failed"), UiTheme.Bad);
                return false;
            }

            if (!TryBuildConfig(out var cfg, out var errorText))
            {
                SetSaveState(errorText, UiTheme.Bad);
                return false;
            }

            if (!await StartSaveAsync(cfg))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>v0.7.16: builds the config from the Settings tab and validates it with the same rules as the
    /// old Save (MAC / COM port / Wi-Fi host / port). No modal dialogs and no focus changes here: the autosave or the
    /// caller reports the returned text in the status line and sends nothing when invalid.</summary>
    private bool TryBuildConfig(out AgentConfig cfg, out string errorText)
    {
        cfg = null!;
        errorText = string.Empty;
        if (!ProtocolValues.TryNormalizeMac(_txtMac.Text, out var mac))
        {
            errorText = T("error.invalid_mac");
            return false;
        }

        var portMode = _cmbPortMode.SelectedIndex == 1 ? "manual" : "auto";
        if (!ProtocolValues.TryNormalizeComPort(_txtPort.Text, out var portName))
        {
            errorText = T("error.invalid_port");
            return false;
        }

        if (portMode == "manual" && portName.Length == 0)
        {
            errorText = T("error.invalid_port");
            return false;
        }

        // v0.4.0: Wi-Fi fallback settings. The access secret is managed by the service (generated / rotated via
        // "Re-bind"); the tray never sends or displays it — setconfig ignores the token field.
        var wifiHost = (_txtWifiHost.Text ?? string.Empty).Trim();
        if (wifiHost.Length > 0 && !ConfigNormalizer.IsValidWifiHost(wifiHost))
        {
            errorText = T("wifi.invalidHost");
            return false;
        }

        if (!int.TryParse((_txtWifiPort.Text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wifiPort) ||
            wifiPort < 1 || wifiPort > 65535)
        {
            errorText = T("wifi.invalidPort");
            return false;
        }

        var built = new AgentConfig
        {
            Version = AgentConfig.CurrentVersion,
            Language = _cmbLang.SelectedIndex switch { 1 => "ru", 2 => "en", _ => "auto" },
            PowerDelaySeconds = (int)_numDelay.Value,
            Lamps = new Dictionary<string, LampConfig>(StringComparer.Ordinal),
            Wol = new WolConfig { Enabled = _chkWolEnabled.Checked, Mac = mac },
            Hid = new HidConfig
            {
                Enabled = _chkHidEnabled.Checked,
                Key = _cmbHidKey.SelectedIndex >= 0 && _cmbHidKey.SelectedIndex < HidKeyItems.Length ? HidKeyItems[_cmbHidKey.SelectedIndex].Key : "SPACE",
            },
            Port = new PortConfig { Mode = portMode, Name = portMode == "manual" ? portName : string.Empty, Probe = _chkPortProbe.Checked },
            // v0.7.7: update.source is no longer edited in the UI (the GitHub feed is the default);
            // the config override is preserved as-is when the settings are saved.
            Update = new UpdateConfig { Source = (_config.Update?.Source ?? string.Empty).Trim() },
            Wifi = new WifiConfig
            {
                Enabled = _chkWifiEnabled.Checked,
                Host = wifiHost,
                Port = wifiPort,
                Token = string.Empty,
            },
        };

        // Preserve endpoints beyond the three fixed modes (their names).
        foreach (var pair in _config.Lamps)
        {
            if (int.TryParse(pair.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ep) && ep is not (4 or 5 or 6))
            {
                built.Lamps[pair.Key] = new LampConfig { Name = pair.Value.Name, Action = ActionMapper.DefaultActionForEndpoint(ep) };
            }
        }

        // v0.5.0: mode names are no longer shown or editable, but existing lamps.*.name values are preserved
        // (config compatibility: old configs and the firmware keep their names untouched).
        for (var ep = 4; ep <= 6; ep++)
        {
            var key = ep.ToString(CultureInfo.InvariantCulture);
            _config.Lamps.TryGetValue(key, out var existing);
            built.Lamps[key] = new LampConfig
            {
                Name = existing?.Name ?? string.Empty,
                Action = ActionMapper.DefaultActionForEndpoint(ep),
            };
        }

        cfg = built;
        return true;
    }

    private void RebuildUi(int selectedTab)
    {
        BuildUi(selectedTab);
        Text = T("settings.title");
        _autosaveTimer.Stop();
        SetSaveState(T("settings.saved"), UiTheme.Good);
        UpdateStatusUi();
        if (_tabs.SelectedTab == _pageSystem)
        {
            _ = RefreshSystemStatusAsync();
        }
    }

    // ------------------------------------------------------------------ system settings

    /// <summary>v0.7.2: the vertical scroll offset and the focused control (type + page position) of the
    /// System settings page before it is rebuilt. WinForms keeps child coordinates viewport-relative on a scrolled
    /// AutoScroll page; the recreated controls are laid out with the page at the top, so both values are stored in
    /// logical page coordinates.</summary>
    private (int ScrollY, Type? FocusType, Point FocusLocation) CaptureSystemPageView()
    {
        var scrollY = -_pageSystem.AutoScrollPosition.Y;
        var focused = FocusedControl();
        if (focused != null && ReferenceEquals(focused.Parent, _pageSystem))
        {
            return (scrollY, focused.GetType(), focused.Location);
        }

        return (scrollY, null, Point.Empty);
    }

    /// <summary>v0.7.2: restores the view of the System settings page after RefreshSystemStatusAsync rebuilt
    /// it (Controls.Clear + BuildSystemPage reset the AutoScroll position to the top and dropped the focused control).
    /// The recreated control at the same page position (same type + Location — BuildSystemPage creates them in the same
    /// order) gets focus again only if it was inside the remembered viewport (WinForms scrolls the page to a focused
    /// control on layout); the scroll offset is then applied in viewport coordinates and clamped to the new content, so
    /// clicking "Refresh status"/"Apply"/a toggle leaves the page where the user was.</summary>
    private void RestoreSystemPageView((int ScrollY, Type? FocusType, Point FocusLocation) view)
    {
        if (IsDisposed || _pageSystem.IsDisposed)
        {
            return;
        }

        if (view.FocusType != null)
        {
            // Only a control that was inside the viewport the user was looking at is focused again. WinForms scrolls
            // the page to the focused control on layout (ScrollToControl); focusing a control far above the saved
            // position would immediately override the restored scroll offset. In the normal case (a clicked button or
            // a combo box on screen) the control is inside that viewport, focus is kept and the scroll is unchanged;
            // an off-screen control (e.g. Refresh invoked programmatically while the page is scrolled down) is not
            // focused, so the saved position holds.
            var viewportTop = view.ScrollY;
            var viewportBottom = view.ScrollY + _pageSystem.ClientSize.Height;
            foreach (Control control in _pageSystem.Controls)
            {
                if (control.GetType() == view.FocusType && control.Location == view.FocusLocation &&
                    control.CanFocus && control.Enabled && control.Visible && !control.IsDisposed &&
                    control.Top >= viewportTop && control.Bottom <= viewportBottom)
                {
                    control.Focus();
                    break;
                }
            }
        }

        var y = ScrollRestoreRules.ClampOffset(view.ScrollY, _pageSystem.AutoScrollMinSize.Height, _pageSystem.ClientSize.Height);
        _pageSystem.AutoScrollPosition = new Point(0, y);
        _log.Info($"SYSTEM view: scroll saved={view.ScrollY} restored={-_pageSystem.AutoScrollPosition.Y}");
    }

    private async Task RefreshSystemStatusAsync()
    {
        if (!_built || _systemLoading)
        {
            return;
        }

        _systemLoading = true;
        // v0.7.2: every refresh/apply rebuilds the page (Controls.Clear + BuildSystemPage), which reset the
        // AutoScroll position to the top and dropped focus — clicking a button on the System settings tab made the page
        // jump ("всё куда-то улетает"). Remember the view now and restore it after the final build; the intermediate
        // "Loading…" layout is not the one the user sees.
        var savedView = CaptureSystemPageView();
        _systemStatus = null;
        BuildSystemPage();
        try
        {
            if (!_serviceAvailable || !_configFromService)
            {
                _systemStatus = new SystemSettingsSnapshot { Error = "service_unavailable", ReadOnly = true, ReadAtUtc = DateTime.UtcNow };
            }
            else
            {
                var response = await _pipe.GetSystemStatusAsync();
                if (response?.Ok == true && response.System != null)
                {
                    _systemStatus = response.System;
                }
                else
                {
                    _log.Warn($"SETTINGS system status failed: {response?.Error ?? "service_unavailable"} {response?.Detail}");
                    _systemStatus = new SystemSettingsSnapshot { Error = response?.Error ?? "service_unavailable", ReadOnly = true, ReadAtUtc = DateTime.UtcNow };
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"SETTINGS system status error: {ex.GetType().Name}: {ex.Message}");
            _systemStatus = new SystemSettingsSnapshot { Error = "internal", ReadOnly = true, ReadAtUtc = DateTime.UtcNow };
        }
        finally
        {
            _systemLoading = false;
        }

        if (!IsDisposed)
        {
            BuildSystemPage();
            UpdateEnabledState();
            RestoreSystemPageView(savedView);
        }
    }

    private async Task ApplyPowerButtonsAsync()
    {
        if (!SystemApplyAllowed || _systemStatus == null)
        {
            return;
        }

        var snap = _systemStatus;
        var changes = new List<(string Key, int Value, string Label)>();
        void Consider(SystemButtonActions actions, bool? present, ComboBox? ac, ComboBox? dc, string title, string acKey, string dcKey)
        {
            // v0.7.12 (addendum 2): apply only to devices that actually exist — powercfg is never called for
            // an absent sleep button / lid even though Windows keeps the action in the scheme. Addendum 3: presence
            // unknown (null) is fail-open — the edit is allowed, the service refuses only a known-absent device.
            if (!actions.Supported || present == false || ac == null || dc == null)
            {
                return;
            }

            if (actions.Ac is int oldAc && ac.SelectedIndex >= 0 && ac.SelectedIndex != oldAc)
            {
                changes.Add((acKey, ac.SelectedIndex, $"{title} ({T("system.ac")})"));
            }

            if (actions.Dc is int oldDc && dc.SelectedIndex >= 0 && dc.SelectedIndex != oldDc)
            {
                changes.Add((dcKey, dc.SelectedIndex, $"{title} ({T("system.dc")})"));
            }
        }

        Consider(snap.PowerButton, snap.PowerButtonPresent, _sysPowerAc, _sysPowerDc, T("system.powerButton"), SystemSettingKeys.PowerButtonAc, SystemSettingKeys.PowerButtonDc);
        Consider(snap.SleepButton, snap.SleepButtonPresent, _sysSleepAc, _sysSleepDc, T("system.sleepButton"), SystemSettingKeys.SleepButtonAc, SystemSettingKeys.SleepButtonDc);
        Consider(snap.LidClose, snap.LidPresent, _sysLidAc, _sysLidDc, T("system.lid"), SystemSettingKeys.LidActionAc, SystemSettingKeys.LidActionDc);

        if (changes.Count == 0)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("system.noChanges"), T("dialog.ok"));
            return;
        }

        // old values per key (for the confirmation "was → will be")
        var lines = new List<string>();
        foreach (var change in changes)
        {
            var oldValue = change.Key switch
            {
                SystemSettingKeys.PowerButtonAc => ActionName(snap.PowerButton.Ac),
                SystemSettingKeys.PowerButtonDc => ActionName(snap.PowerButton.Dc),
                SystemSettingKeys.SleepButtonAc => ActionName(snap.SleepButton.Ac),
                SystemSettingKeys.SleepButtonDc => ActionName(snap.SleepButton.Dc),
                SystemSettingKeys.LidActionAc => ActionName(snap.LidClose.Ac),
                _ => ActionName(snap.LidClose.Dc),
            };
            lines.Add(T("system.change", change.Label, oldValue, ActionName(change.Value)));
        }

        var confirmed = DialogForm.Ask(this, T("dialog.title"), T("system.confirmPower", string.Join("\n", lines)), T("confirm.yes"), T("confirm.cancel"), defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        await ApplySystemChangesAsync(changes.Select(c => (c.Key, c.Value)).ToList());
    }

    private async Task ChangeHibernateAsync(bool enable)
    {
        if (!SystemApplyAllowed)
        {
            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            enable ? T("system.confirmHibernateOn") : T("system.confirmHibernateOff"),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        await ApplySystemChangesAsync(new[] { (SystemSettingKeys.HibernateEnabled, enable ? 1 : 0) });
    }

    private async Task ChangeFastStartupAsync(bool enable)
    {
        if (!SystemApplyAllowed)
        {
            return;
        }

        // The server also refuses this (hibernate_disabled), but telling the user before the confirmation dialog
        // is clearer and avoids a pointless "applied" attempt (review 0.2.0 M1).
        if (enable && _systemStatus?.HibernateEnabled != true)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("system.fastStartupNeedsHibernate"), T("dialog.ok"));
            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            enable ? T("system.confirmFastStartupOn") : T("system.confirmFastStartupOff"),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        await ApplySystemChangesAsync(new[] { (SystemSettingKeys.FastStartupEnabled, enable ? 1 : 0) });
    }

    private async Task EnableNicWakeAsync()
    {
        if (!SystemApplyAllowed || _systemStatus == null || string.IsNullOrEmpty(_systemStatus.NicDescription))
        {
            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            T("system.confirmNicWake", _systemStatus.NicDescription),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        await ApplySystemChangesAsync(new[] { (SystemSettingKeys.NicWake, 1) });
    }

    /// <summary>v0.4.3: explicit user action — disable or re-enable Wake on Pattern Match on the selected
    /// adapter. The service applies the allowlisted setting (<c>nic.wakepattern</c>), checks it by reading back and
    /// returns the fresh snapshot; nothing is changed without this confirmation.</summary>
    private async Task ChangeNicWakePatternAsync(bool enable)
    {
        if (!SystemApplyAllowed || _systemStatus == null || string.IsNullOrEmpty(_systemStatus.NicName) || _systemStatus.NicWakeOnPattern == null)
        {
            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            enable ? T("system.confirmPatternOn") : T("system.confirmPatternOff"),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        await ApplySystemChangesAsync(new[] { (SystemSettingKeys.NicWakePattern, enable ? 1 : 0) });
    }

    private async Task EnableHidWakeAsync(IReadOnlyList<string> candidates)
    {
        if (!SystemApplyAllowed || candidates.Count == 0)
        {
            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            T("system.confirmHidWake", string.Join(", ", candidates)),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        await ApplySystemChangesAsync(new[] { (SystemSettingKeys.DongleHidWake, 1) });
    }

    /// <summary>v0.7.12: explicit user action — enable "Wake on Magic Packet" (the dongle wakes the PC with
    /// a magic packet; without it the PC does not wake from a full shutdown). Confirmation → the allowlisted setting
    /// nic.wol → read-back. Nothing is changed automatically.</summary>
    private async Task EnableS5WakeOnMagicPacketAsync()
    {
        if (!SystemApplyAllowed || _systemStatus == null || string.IsNullOrEmpty(_systemStatus.NicName) || _systemStatus.NicWakeOnMagicPacket != false)
        {
            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            T("system.s5.confirmWomp", _systemStatus.NicDescription ?? _systemStatus.NicName),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        await ApplySystemChangesAsync(new[] { (SystemSettingKeys.NicWol, 1) });
    }

    /// <summary>v0.7.12: explicit user action — enable "Enable PME" (without PME an Intel NIC does not wake
    /// the PC from a full shutdown, S5). Confirmation → the allowlisted setting nic.pme → read-back.</summary>
    private async Task EnableS5EnablePmeAsync()
    {
        if (!SystemApplyAllowed || _systemStatus == null || string.IsNullOrEmpty(_systemStatus.NicName) || _systemStatus.NicEnablePme != false)
        {
            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            T("system.s5.confirmPme", _systemStatus.NicDescription ?? _systemStatus.NicName),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        await ApplySystemChangesAsync(new[] { (SystemSettingKeys.NicPme, 1) });
    }

    /// <summary>v0.7.12: "Set up wake from S5" — applies ONLY what is missing (Wake on Magic Packet = on,
    /// Enable PME = on, Wake on Pattern Match = off, Fast Startup = off, and the adapter allowed to wake when it is
    /// known to be programmable), after a confirmation that lists the changes. Each step is an allowlisted setting
    /// verified by read-back; a failed step is reported and does not stop the others. Then the page is refreshed and
    /// a summary is shown: applied / already set / errors + the fresh readiness verdict. When everything is already
    /// in place — "already configured". Items whose value could not be determined are not guessed: they are listed
    /// as unavailable and the readiness stays "unknown".</summary>
    private async Task ConfigureS5WakeAsync()
    {
        if (!SystemApplyAllowed || _systemStatus == null)
        {
            return;
        }

        var snap = _systemStatus;
        if (string.IsNullOrEmpty(snap.NicName))
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("system.nicNoneHint"), T("dialog.ok"));
            return;
        }

        var plan = S5WakeRules.Plan(snap);
        if (plan.AlreadyDone)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("system.s5.already"), T("dialog.ok"));
            return;
        }

        var lines = new List<string>();
        if (plan.EnableWakeOnMagicPacket) lines.Add(T("system.s5.changeWomp"));
        if (plan.EnablePme) lines.Add(T("system.s5.changePme"));
        if (plan.DisableWakeOnPattern) lines.Add(T("system.s5.changePattern"));
        if (plan.DisableFastStartup) lines.Add(T("system.s5.changeFastStartup"));
        if (plan.EnableDeviceWake) lines.Add(T("system.s5.changeDeviceWake"));
        foreach (var item in plan.Unavailable) lines.Add(T("system.s5.changeUnavailable", S5ItemLabel(item)));
        if (!plan.HasChanges)
        {
            // Nothing can be changed, but some items could not be determined — never claim "already configured".
            DialogForm.ShowMessage(
                this,
                T("dialog.title"),
                T("system.s5.nothingToChange") + "\n\n" + T("system.s5.unknownItems", string.Join(", ", plan.Unavailable.Select(S5ItemLabel))),
                T("dialog.ok"));
            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            T("system.s5.confirm", snap.NicDescription ?? snap.NicName, string.Join("\n", lines)),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        var steps = new List<(string Key, int Value, string Label)>();
        if (plan.EnableWakeOnMagicPacket) steps.Add((SystemSettingKeys.NicWol, 1, T("system.s5.itemWomp")));
        if (plan.EnablePme) steps.Add((SystemSettingKeys.NicPme, 1, T("system.s5.itemPme")));
        if (plan.DisableWakeOnPattern) steps.Add((SystemSettingKeys.NicWakePattern, 0, T("system.s5.itemPattern")));
        if (plan.DisableFastStartup) steps.Add((SystemSettingKeys.FastStartupEnabled, 0, T("system.s5.itemFastStartup")));
        if (plan.EnableDeviceWake) steps.Add((SystemSettingKeys.NicWake, 1, T("system.s5.itemDeviceWake")));

        _busy = true;
        UpdateEnabledState();
        var applied = new List<string>();
        var already = new List<string>();
        var failed = new List<string>();
        try
        {
            foreach (var (key, value, label) in steps)
            {
                var response = await _pipe.ApplySystemSettingAsync(key, value);
                if (response == null)
                {
                    failed.Add(T("error.service_unavailable"));
                    break;
                }

                if (response.System != null)
                {
                    _systemStatus = response.System;
                }

                if (response.Ok == true)
                {
                    if (response.Detail is "already_enabled" or "already_disabled" or "already_armed")
                    {
                        already.Add(label);
                    }
                    else
                    {
                        applied.Add(label);
                    }

                    _log.Info($"SETTINGS s5 apply ok key={key} value={value} detail={response.Detail}");
                }
                else
                {
                    var error = response.Error ?? "internal";
                    _log.Warn($"SETTINGS s5 apply failed key={key} value={value} error={error} detail={response.Detail}");
                    failed.Add($"{label} — {TrayAppContext.LocalizeError(_lang, error, response.Detail)}");
                }
            }
        }
        catch (Exception ex)
        {
            _log.Error($"SETTINGS s5 configure error: {ex.GetType().Name}: {ex.Message}");
            failed.Add(T("error.internal"));
        }
        finally
        {
            _busy = false;
        }

        await RefreshSystemStatusAsync();
        if (IsDisposed)
        {
            return;
        }

        UpdateStatusUi();
        var after = S5WakeRules.Evaluate(_systemStatus);
        var result = T(
            "system.s5.result",
            applied.Count > 0 ? string.Join(", ", applied) : T("system.s5.none"),
            already.Count > 0 ? string.Join(", ", already) : T("system.s5.none"),
            failed.Count > 0 ? string.Join("; ", failed) : T("system.s5.none"),
            T("system.s5.summary", ReadyText(after.Status)));
        DialogForm.ShowMessage(this, T("dialog.title"), result, T("dialog.ok"));
    }

    /// <summary>v0.7.12: explicit user action — reveal the hidden power-button settings. Windows hides the
    /// SUB_BUTTONS definitions by default on some builds (Attributes=1, ATTRIB_HIDE), so powercfg shows only
    /// UIBUTTON_ACTION and the rows stay disabled. The service runs the fixed allowlisted action buttons.unhide
    /// (powercfg -attributes SUB_BUTTONS &lt;guid&gt; -ATTRIB_HIDE for the five known GUIDs), reads the settings back and
    /// the tab is rebuilt; the rows can then be changed. Reversible (powercfg ... +ATTRIB_HIDE); never automatic.</summary>
    private async Task UnhideButtonSettingsAsync()
    {
        if (!SystemApplyAllowed || _systemStatus == null || _systemStatus.HiddenButtonSettings.Count == 0)
        {
            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            T("system.confirmUnhide"),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        await ApplySystemChangesAsync(new[] { (SystemSettingKeys.ButtonsUnhide, 1) });
    }

    /// <summary>Applies allowlisted changes through the service one by one (each verified by read-back), then refreshes the tab.</summary>
    private async Task ApplySystemChangesAsync(IReadOnlyList<(string Key, int Value)> changes)
    {
        if (_busy || !_built)
        {
            return;
        }

        if (!_serviceAvailable || !_configFromService)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("error.service_unavailable"), T("dialog.ok"));
            return;
        }

        if (_devSimulated || _systemStatus?.ReadOnly == true)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("error.read_only"), T("dialog.ok"));
            return;
        }

        _busy = true;
        UpdateEnabledState();
        var errors = new List<string>();
        var applied = 0;
        try
        {
            foreach (var (key, value) in changes)
            {
                var response = await _pipe.ApplySystemSettingAsync(key, value);
                if (response == null)
                {
                    errors.Add(T("error.service_unavailable"));
                    break;
                }

                if (response.System != null)
                {
                    _systemStatus = response.System;
                }

                if (response.Ok != true)
                {
                    var error = response.Error ?? "internal";
                    _log.Warn($"SETTINGS system apply failed key={key} value={value} error={error} detail={response.Detail}");
                    errors.Add(TrayAppContext.LocalizeError(_lang, error, response.Detail));
                    break;
                }

                applied++;
                _log.Info($"SETTINGS system apply ok key={key} value={value} detail={response.Detail}");
            }
        }
        catch (Exception ex)
        {
            _log.Error($"SETTINGS system apply error: {ex.GetType().Name}: {ex.Message}");
            errors.Add(T("error.internal"));
        }
        finally
        {
            _busy = false;
        }

        await RefreshSystemStatusAsync();
        if (IsDisposed)
        {
            return;
        }

        UpdateStatusUi();
        if (errors.Count == 0)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("system.applyOk"), T("dialog.ok"));
        }
        else
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("system.applyFailed", string.Join("; ", errors)), T("dialog.ok"));
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _timer.Dispose();
        _autosaveTimer.Stop();
        _autosaveTimer.Dispose();
        base.OnFormClosed(e);
    }

    // ------------------------------------------------------------------ firmware update (OTA, v0.3.0)

    /// <summary>v0.7.3: stores the OTA status and decides whether a terminal result belongs to this
    /// Update-tab view. A run that was active in this view (polling here, or the previous status was in progress) and
    /// reaches done/failed/aborted while the Update tab is selected and the window is not minimized is revealed and
    /// stays visible while the user looks at it. A terminal status merely read back later (window reopened, tab
    /// revisited, external finish while on another tab) does not reveal it. In-progress statuses always clear the flag
    /// (the run is shown because it is running).</summary>
    private void NoteOtaStatus(OtaStatus? status)
    {
        var wasActive = _otaPolling || _otaStatus?.InProgress == true;
        _otaStatus = status;
        if (status == null || status.InProgress)
        {
            _otaTerminalVisible = false;
            return;
        }

        if (OtaProgressRules.IsTerminalPhase(status.Phase) && _otaTerminalVisible == false &&
            OtaProgressRules.ShouldRevealTerminal(
                wasActiveInThisView: wasActive,
                updateTabSelected: _tabs != null && _tabs.SelectedTab == _pageUpdate,
                windowMinimized: WindowState == FormWindowState.Minimized))
        {
            _otaTerminalVisible = true;
        }
    }

    /// <summary>v0.7.3: a new "Check for updates", file pick or OTA start dismisses a finished-run result
    /// (and starts a new progress session); the bar comes back only when a new run is running or finishes.</summary>
    private void ResetOtaProgressResult()
    {
        _otaTerminalVisible = false;
        if (_built && _btnUpdateApply != null && !IsDisposed)
        {
            UpdateOtaUi();
        }
    }

    private void UpdateOtaUi()
    {
        if (_btnUpdateApply == null || _btnUpdateCheck == null)
        {
            return;
        }

        var connected = _serviceAvailable && _status?.Connection?.Connected == true;
        var otaCap = connected && _status?.Dongle?.Ota == true;
        var serviceReady = _serviceAvailable && _configFromService;
        var otaRunning = _otaStatus?.InProgress == true;
        // v0.7.0: OTA over Wi‑Fi (AUTH-TCP) works on firmware 0.7.0+; on older firmware over Wi‑Fi the
        // previous rule stays (all update controls disabled + the "connect over USB" hint). USB keeps priority by
        // failover: when the dongle is connected over USB the transport is "usb" and the update goes over USB.
        var transport = connected ? _status?.Connection?.Transport : null;
        var otaBlocked = OtaTransportRules.IsOtaBlockedOnWifi(transport, _status?.Dongle?.Firmware);
        if (_lblOtaUsbOnly != null)
        {
            // v0.7.2: the explanation label keeps its reserved row and stays Visible; only its text changes
            // (empty text draws nothing). Toggling Visible on a scrolled AutoScroll page placed the label at its
            // unscrolled position — the same WinForms quirk as the progress bar over the buttons.
            _lblOtaUsbOnly.Text = otaBlocked ? T("update.otaUsbOnly") : string.Empty;
        }

        // v0.7.2: busy-focus rule (see UpdateEnabledState): the control with keyboard focus keeps its enabled
        // state while a transient busy flag (_busy/_otaPolling) is set, if it would be enabled when idle. All other
        // conditions (no service, OTA blocked/running, PC off/action, candidate missing) still disable the control.
        var focused = FocusedControl();
        var busy = _busy || _otaPolling;
        void SetEnabled(Control control, bool enabledNow, bool enabledWhenIdle) =>
            control.Enabled = BusyFocusRules.EffectiveEnabled(enabledNow, enabledWhenIdle, busy, ReferenceEquals(control, focused));

        if (_chkReinstall != null)
        {
            SetEnabled(_chkReinstall, serviceReady && !_busy && !_otaPolling && !otaRunning && !otaBlocked, serviceReady && !otaRunning && !otaBlocked);
        }

        // v0.7.7: "Check for updates" also checks the agent feed, so it stays available even when the
        // firmware OTA is blocked over Wi‑Fi on old firmware (the firmware part then reports the USB-only hint in
        // the status line/dialog/log; the agent part still works). "Update from file…" and the reinstall checkbox
        // stay firmware-only.
        SetEnabled(_btnUpdateCheck, serviceReady && !_busy && !_otaPolling && !otaRunning, serviceReady && !otaRunning);
        SetEnabled(_btnUpdateFile, serviceReady && !_busy && !_otaPolling && !otaRunning && !otaBlocked, serviceReady && !otaRunning && !otaBlocked);

        var agentBusy = _status?.Agent?.ActionInProgress == true;
        var pcOn = _status?.Agent?.PcOn == true;
        SetEnabled(_btnUpdateApply, !_busy && !_otaPolling && !otaRunning && !otaBlocked && _updateCandidate != null && otaCap && pcOn && !agentBusy,
            !otaRunning && !otaBlocked && _updateCandidate != null && otaCap && pcOn && !agentBusy);
        // Abort stays clickable during the transfer even while the window is busy polling (ApplyUpdateAsync awaits
        // the poll loop, so _busy is true for the whole UI-initiated update).
        _btnUpdateAbort.Enabled = otaRunning && _otaStatus!.CanAbort && !otaBlocked;
        // v0.7.7: "Update agent" — a newer agent build is known and no OTA / PC action / UI operation is
        // running. OTA being blocked over Wi‑Fi on old firmware does NOT block it (the agent installer is
        // independent of the dongle); a PC action/countdown does (the installer restarts the service).
        SetEnabled(_btnUpdateAgent,
            AgentUpdateRules.ButtonEnabled(serviceReady, _busy, _otaPolling, otaRunning, agentBusy, _agentUpdate != null),
            AgentUpdateRules.ButtonEnabled(serviceReady, false, false, otaRunning, agentBusy, _agentUpdate != null));
        // v0.7.9: "Update agent from file..." needs no feed update and no dongle: a ready service and no
        // busy work (an OTA, a power action/countdown or another UI operation). Same busy-focus rule as the others.
        SetEnabled(_btnUpdateAgentFile,
            AgentUpdateRules.FileButtonEnabled(serviceReady, _busy, _otaPolling, otaRunning, agentBusy),
            AgentUpdateRules.FileButtonEnabled(serviceReady, false, false, otaRunning, agentBusy));
        UpdateStatusLine();
        // The board wizard button ("Flash or restore the board…") is independent of the dongle/OTA state (the board is
        // flashed through its own bootloader port), but is blocked while an OTA or another UI operation is running.
        if (_btnFlash != null)
        {
            // v0.3.3: also disabled while a PC action/countdown is running (the service would hibernate/shut
            // down the PC during a flash) — see OpenFlashWizard and the service-side flash lock. When the
            // service is unavailable the offline flash stays available (there is no service to run an action).
            var flashPcOk = _status?.Agent == null || (pcOn && !agentBusy);
            SetEnabled(_btnFlash, !_busy && !_otaPolling && !otaRunning && flashPcOk, !otaRunning && flashPcOk);
        }

        // v0.7.2: the progress bar and its caption stay Visible and are driven by their content: in idle the
        // bar has width 0 and the caption is empty (the row keeps its reserved 30 px, as before). A hidden bar shown on
        // a scrolled page was placed by WinForms at its unscrolled position — 38 px too low — and covered the
        // "Update firmware"/"Cancel update" buttons. Only Width/Value/Text change now, never Visible or Location.
        // v0.7.3: a finished result stays while the user is on the Update tab (no timeout) and is dismissed
        // by leaving the tab, minimizing the window or a new check/update (OtaProgressRules + _otaTerminalVisible); an
        // OTA that is really running is always shown.
        var showProgress = OtaProgressRules.ShowProgress(
            inProgress: _otaStatus?.InProgress == true,
            polling: _otaPolling,
            hasStatus: _otaStatus != null,
            terminalVisible: _otaTerminalVisible);
        _barUpdate.Width = showProgress ? UpdateBarWidth : 0;
        _lblUpdateProgress.Text = string.Empty;
        if (!showProgress || _otaStatus == null)
        {
            _barUpdate.Value = 0;
            return;
        }

        var percent = Math.Clamp(_otaStatus.Percent, 0, 100);
        _barUpdate.Value = percent;
        if (_otaStatus.Phase == "done")
        {
            _lblUpdateProgress.Text = T("update.progressDone", _otaStatus.TargetVersion ?? "?");
            _lblUpdateProgress.ForeColor = UiTheme.Good;
        }
        else if (_otaStatus.Phase == "failed")
        {
            _lblUpdateProgress.Text = T("update.progressFailed", OtaErrorText(_otaStatus.Error, _otaStatus.Detail));
            _lblUpdateProgress.ForeColor = UiTheme.Bad;
        }
        else if (_otaStatus.Phase == "aborted")
        {
            _lblUpdateProgress.Text = T("update.progressAborted");
            _lblUpdateProgress.ForeColor = UiTheme.Muted;
        }
        else
        {
            var phase = T("update.phase." + _otaStatus.Phase);
            _lblUpdateProgress.Text = T("update.progress", _otaStatus.BytesSent, _otaStatus.Size, percent, phase);
            _lblUpdateProgress.ForeColor = UiTheme.Text;
        }
    }

    /// <summary>v0.3.1 (review 0.3.0 m1): user-facing text for an HTTPS fetch failure (no URLs/HTTP codes in the UI).</summary>
    private string HttpErrorText(HttpFetchException ex, bool download) => ex.Code switch
    {
        "insecure_url" or "redirect_insecure" => T("update.insecureSource"),
        "too_large" => T("update.tooLarge"),
        "timeout" => T("update.downloadTimeout"),
        _ => T(download ? "update.downloadFailed" : "update.checkFailed"),
    };

    private string OtaErrorText(string? error, string? detail)
    {
        var code = error ?? "internal";
        if (detail is { Length: > 0 })
        {
            var detailKey = "update.err." + detail;
            if (L10n.HasKey(_lang, detailKey))
            {
                return T(detailKey);
            }

            var invalidKey = "update.invalid." + detail;
            if (L10n.HasKey(_lang, invalidKey))
            {
                return T(invalidKey);
            }
        }

        var key = "update.err." + code;
        return L10n.HasKey(_lang, key) ? T(key) : T("update.err.generic", code);
    }

    /// <summary>Verifies a local app-only image: size, SHA-256, ESP app descriptor (project/version). Returns an error token or null.</summary>
    private static string? VerifyImageFile(string path, string expectedVersion, long expectedSize, string expectedSha)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.LongLength != expectedSize)
            {
                return "file_size";
            }

            if (!string.Equals(EspAppImage.Sha256Hex(bytes), expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                return "sha_mismatch";
            }

            if (!EspAppImage.TryReadInfo(bytes, out var version, out var project))
            {
                return "image";
            }

            if (!EspAppImage.IsSupportedProject(project))
            {
                return "project";
            }

            return string.Equals(version, expectedVersion, StringComparison.Ordinal) ? null : "version_mismatch";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// v0.7.7: "Check for updates" — the agent feed updates/agent.json and the firmware feed
    /// updates/firmware.json (update.source in the config is an override only: https URL or local manifest/folder).
    /// The agent feed is checked first and independently of the dongle/OTA state; a newer agent arms "Update agent".
    /// The firmware part keeps the previous manifest → verified image → candidate flow. There is no log box any more:
    /// the status line shows the availability summary or the last error sentence, details/errors go to dialogs
    /// (manual checks only) and to tray.log. userInitiated=true means the user pressed the button.
    /// </summary>
    private async Task CheckUpdatesAsync(bool userInitiated = false)
    {
        if (_busy || _otaPolling || !_built || !_serviceAvailable || !_configFromService)
        {
            return;
        }

        // v0.7.3: a new check starts a new progress session — the finished-run result is dismissed.
        ResetOtaProgressResult();

        // v0.7.7: the firmware source is the GitHub feed; update.source in the config is an override only
        // (https URL or a local manifest/release folder) and is not edited in the UI any more.
        var source = GitHubUpdateFeed.ResolveFirmwareSource(_config.Update?.Source);
        // v0.3.1 (review 0.3.0 m1): remote sources are HTTPS-only — plain http:// is refused before any request.
        if (FirmwareUpdate.IsRemoteUrl(source) && !FirmwareUpdate.IsHttpsUrl(source))
        {
            _log.Warn($"UPDATE check refused: non-HTTPS source '{source}'");
            SetUpdateMessage(T("update.insecureSource"), UiTheme.Bad);
            if (userInitiated && !IsDisposed)
            {
                DialogForm.ShowMessage(this, T("dialog.title"), T("update.insecureSource"), T("dialog.ok"));
            }

            return;
        }

        _busy = true;
        _checking = true;
        _updateMessage = null;
        _updateMessageColor = UiTheme.Muted;
        _updateCandidate = null;
        _agentCheckKnown = false;
        _firmwareCheckKnown = false;
        UpdateEnabledState();
        UpdateOtaUi();
        var info = new StringBuilder();
        try
        {
            // v0.7.7: first the agent feed — independent of the dongle, the OTA state and the Wi‑Fi
            // firmware rule. A newer build arms "Update agent"; a failed agent feed never prevents the firmware
            // check. "Checked" means the feed was parsed and compared (no error).
            var currentAgent = string.IsNullOrWhiteSpace(_status?.ServiceVersion) ? BuildInfo.Version : _status!.ServiceVersion!;
            var agentCheck = await GitHubUpdateChecker.CheckAgentAsync(currentAgent);
            if (agentCheck.Checked)
            {
                _agentUpdate = agentCheck.Agent;
                // v0.7.9: the latest feed entry regardless of whether it is newer (file verification).
                _agentFeedInfo = agentCheck.Latest;
                _agentCheckKnown = true;
            }

            if (agentCheck.Agent != null)
            {
                _log.Info($"UPDATE agent available version={agentCheck.Agent.Version} current={currentAgent}");
                // v0.7.11: the message names the agent and shows both versions: the available one and the
                // installed one ("Агент: доступно обновление 0.7.11 (установлена 0.7.10). …").
                info.Append(T("update.agentAvailable", agentCheck.Agent.Version, currentAgent));
            }
            else if (agentCheck.Checked)
            {
                info.Append(T("update.agentUpToDate", currentAgent));
            }
            else
            {
                _log.Warn($"UPDATE agent feed check failed code={agentCheck.Error}");
                info.Append(T("update.agentCheckFailed"));
            }

            info.Append('\n');
            if (IsOtaBlockedOnWifi())
            {
                info.Append(T("update.otaUsbOnly"));
                FinishUpdateCheck(info, userInitiated, error: false);
                return;
            }

            var manifestLocation = FirmwareUpdate.ResolveManifestLocation(source);
            string json;
            if (FirmwareUpdate.IsRemoteUrl(manifestLocation))
            {
                try
                {
                    var fetched = await FirmwareHttp.GetBytesAsync(
                        manifestLocation,
                        FirmwareHttp.MaxManifestBytes,
                        TimeSpan.FromSeconds(20),
                        GitHubUpdateFeed.UserAgent);
                    // v0.3.2 (review 0.3.1 m3): a relative app_url must be resolved against the FINAL manifest URL
                    // after redirects (e.g. …/latest/… → …/releases/vX/…), not against the URL the user typed.
                    manifestLocation = fetched.FinalUrl;
                    json = Encoding.UTF8.GetString(fetched.Bytes);
                }
                catch (HttpFetchException ex)
                {
                    _log.Warn($"UPDATE manifest fetch failed code={ex.Code} url={manifestLocation}: {ex.Message}");
                    var fetchText = HttpErrorText(ex, download: false);
                    info.Append(fetchText);
                    FinishUpdateCheck(info, userInitiated, error: true, errorText: fetchText);
                    return;
                }
            }
            else
            {
                if (!File.Exists(manifestLocation))
                {
                    var missingText = T("update.manifestNotFound", manifestLocation);
                    info.Append(missingText);
                    FinishUpdateCheck(info, userInitiated, error: true, errorText: missingText);
                    return;
                }

                json = await File.ReadAllTextAsync(manifestLocation);
            }

            var manifest = FirmwareUpdate.TryParse(json, out var parseError);
            if (manifest == null)
            {
                _log.Warn($"UPDATE manifest invalid: {parseError}");
                var invalidText = parseError.Contains("https://", StringComparison.OrdinalIgnoreCase)
                    ? T("update.insecureSource")
                    : T("update.manifestInvalid", parseError);
                info.Append(invalidText);
                FinishUpdateCheck(info, userInitiated, error: true, errorText: invalidText);
                return;
            }

            _log.Info($"UPDATE manifest version={manifest.Version} app_size={manifest.AppSize} app_sha256={manifest.AppSha256} chunk={manifest.OtaChunk} window={manifest.OtaWindow} source={source} manifest_url={manifestLocation}");
            var connected = _serviceAvailable && _status?.Connection?.Connected == true;
            var currentFw = connected ? _status!.Dongle?.Firmware : null;
            var otaCap = connected && _status!.Dongle?.Ota == true;
            info.Append('\n');
            if (!connected || string.IsNullOrEmpty(currentFw))
            {
                // v0.7.8 (m3 of the 0.7.7 review): no dongle is a short notice in the status line + the details dialog on
                // a manual check; nothing is "available" without a dongle and "the latest version" is not claimed.
                var noDongleText = T("update.needDongle");
                info.Append(noDongleText);
                _firmwareAvailable = null;
                _firmwareCheckKnown = false;
                FinishUpdateCheck(info, userInitiated, error: false, noticeText: noDongleText, noticeColor: UiTheme.Warn);
                return;
            }

            // v0.7.1 (; 0.7.0 review m1): the same-version decision is a pure rule (OtaReinstallRules, unit-tested):
            // newer → normal update; same version → only with the reinstall checkbox; older → never offered.
            var verdict = OtaReinstallRules.Classify(manifest.Version, currentFw, _chkReinstall.Checked);
            var reinstall = verdict == OtaReinstallRules.CandidateVerdict.SameVersionReinstall;
            // v0.7.8 (m3 of the 0.7.7 review): "Available: firmware X" only for an update that can actually be installed.
            // UpdateOfferRules (pure, unit-tested) checks otaCap/minVersion BEFORE the availability is set; a newer
            // firmware that cannot be installed is a short notice (status line + details dialog on a manual check) and
            // is not reported as "the latest version" either.
            var minVersionOk = reinstall || manifest.MinVersion.Length == 0 || FirmwareVersions.Compare(currentFw, manifest.MinVersion) >= 0;
            var offerOutcome = UpdateOfferRules.Classify(verdict, otaCap, minVersionOk);
            _firmwareCheckKnown = UpdateOfferRules.SummaryDefinite(offerOutcome);
            _firmwareAvailable = UpdateOfferRules.FirmwareAvailable(offerOutcome) ? manifest.Version : null;
            if (offerOutcome != UpdateOfferOutcome.Installable)
            {
                var noticeKey = UpdateOfferRules.NoticeKey(offerOutcome)!;
                var noticeText = offerOutcome switch
                {
                    UpdateOfferOutcome.UpToDate => T(noticeKey, currentFw),
                    UpdateOfferOutcome.OlderFeed => T(noticeKey, manifest.Version, currentFw),
                    UpdateOfferOutcome.MinVersionNotMet => T(noticeKey, manifest.MinVersion, currentFw),
                    _ => T(noticeKey),
                };
                info.Append(noticeText);
                FinishUpdateCheck(info, userInitiated, error: false, noticeText: noticeText,
                    noticeColor: offerOutcome == UpdateOfferOutcome.UpToDate ? UiTheme.Muted : UiTheme.Warn);
                return;
            }

            // v0.7.9 (; m2 of the 0.7.8 review): "Available: firmware X" and the release notes are details of
            // an INSTALLABLE offer only. They are added after the classification, so a non-installable outcome (no
            // dongle / up to date / older feed / no OTA / minVersion) never shows "Available: firmware X" next to
            // "The latest version is installed." (or the OTA/minVersion notice) in the manual-check dialog. The
            // status line was already right in 0.7.8 and is unchanged.
            info.Append(T("update.found", manifest.Version, manifest.AppSize, manifest.AppSha256));
            // v0.3.1 (review 0.3.0 N4): manifest notes are free-form and real releases carry technical internals
            // (chunk/window/LED/RX/TX...). Only human-readable lines are shown to the user (dialog); see FirmwareUpdate.HumanNotes.
            var humanNotes = FirmwareUpdate.HumanNotes(manifest.Notes);
            if (humanNotes != null)
            {
                info.Append('\n').Append(T("update.notes", humanNotes));
            }

            info.Append('\n');
            if (reinstall)
            {
                info.Append(T("update.reinstallFound", manifest.Version));
                info.Append('\n');
            }

            // Resolve the app-only image. For https it is downloaded to %TEMP%\SmartPC\ota and verified; for a
            // local manifest the relative app_url is taken next to the manifest.
            var appLocation = FirmwareUpdate.ResolveAppLocation(manifestLocation, manifest.AppUrl);
            string localPath;
            if (FirmwareUpdate.IsRemoteUrl(appLocation))
            {
                if (!FirmwareUpdate.IsHttpsUrl(appLocation))
                {
                    _log.Warn($"UPDATE refused: non-HTTPS image URL '{appLocation}'");
                    info.Append(T("update.insecureSource"));
                    FinishUpdateCheck(info, userInitiated, error: true, errorText: T("update.insecureSource"));
                    return;
                }

                var otaDir = Path.Combine(Path.GetTempPath(), "SmartPC", "ota");
                Directory.CreateDirectory(otaDir);
                localPath = Path.Combine(otaDir, $"smartpc-{manifest.Version}-{manifest.AppSha256[..8]}.bin");
                var cached = File.Exists(localPath)
                    && new FileInfo(localPath).Length == manifest.AppSize
                    && string.Equals(EspAppImage.Sha256File(localPath), manifest.AppSha256, StringComparison.OrdinalIgnoreCase);
                if (!cached)
                {
                    // Streamed download with a hard cap (manifest app_size, never above the slot limit): a lying
                    // server is cut off while streaming; Content-Length over the cap fails before the body.
                    var partPath = localPath + ".part";
                    try
                    {
                        await using (var file = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            await FirmwareHttp.DownloadAsync(
                                appLocation,
                                file,
                                Math.Min(FirmwareHttp.MaxImageBytes, manifest.AppSize),
                                TimeSpan.FromSeconds(90),
                                GitHubUpdateFeed.UserAgent);
                        }

                        if (new FileInfo(partPath).Length != manifest.AppSize)
                        {
                            try { File.Delete(partPath); } catch { }
                            var sizeText = T("update.imageMismatch", "size");
                            info.Append(sizeText);
                            FinishUpdateCheck(info, userInitiated, error: true, errorText: sizeText);
                            return;
                        }

                        File.Move(partPath, localPath, overwrite: true);
                    }
                    catch (HttpFetchException ex)
                    {
                        _log.Warn($"UPDATE image download failed code={ex.Code} url={appLocation}: {ex.Message}");
                        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                        var downloadText = T(HttpErrorText(ex, download: true));
                        info.Append(downloadText);
                        FinishUpdateCheck(info, userInitiated, error: true, errorText: downloadText);
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _log.Warn($"UPDATE image save failed: {ex.GetType().Name}: {ex.Message}");
                        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                        var saveText = T("update.downloadFailed");
                        info.Append(saveText);
                        FinishUpdateCheck(info, userInitiated, error: true, errorText: saveText);
                        return;
                    }
                }
            }
            else
            {
                localPath = appLocation;
            }

            if (!File.Exists(localPath))
            {
                _log.Warn($"UPDATE image missing: {localPath}");
                var notFoundText = T("update.downloadFailed");
                info.Append(notFoundText);
                FinishUpdateCheck(info, userInitiated, error: true, errorText: notFoundText);
                return;
            }

            var problem = VerifyImageFile(localPath, manifest.Version, manifest.AppSize, manifest.AppSha256);
            if (problem != null)
            {
                _log.Warn($"UPDATE image check failed: {problem} path={localPath}");
                var mismatchText = T("update.imageMismatch", problem);
                info.Append(mismatchText);
                FinishUpdateCheck(info, userInitiated, error: true, errorText: mismatchText);
                return;
            }

            _updateCandidate = new UpdateCandidate(localPath, manifest.Version, manifest.AppSize, manifest.AppSha256, FromManifest: true, manifest.MinVersion, Reinstall: reinstall);
            info.Append(T(reinstall ? "update.readyReinstall" : "update.ready", manifest.Version));
            FinishUpdateCheck(info, userInitiated, error: false);
        }
        catch (Exception ex)
        {
            _log.Warn($"UPDATE check failed: {ex.GetType().Name}: {ex.Message}");
            FinishUpdateCheck(info, userInitiated, error: true, errorText: T("update.checkFailed"));
            _updateCandidate = null;
        }
        finally
        {
            _busy = false;
            _checking = false;
            if (!IsDisposed)
            {
                UpdateEnabledState();
                UpdateOtaUi();
            }
        }
    }

    /// <summary>v0.7.7: ends a firmware check. The full details go to tray.log; the status line gets the short error
    /// sentence (or returns to the availability summary); a user-initiated check that found something to install or
    /// failed also shows the full details in a dialog (notes, found, ready / the error). A quiet all-up-to-date
    /// result has no dialog — the status line already says "The latest version is installed.".</summary>
    /// <summary>v0.7.8 (m3 of the 0.7.7 review): ends a firmware check. error → a red sentence in the status line;
    /// noticeText (a definite non-installable outcome: no dongle / up to date / older feed / no OTA / minVersion) →
    /// that short sentence instead of the availability summary; otherwise the status line returns to the summary.
    /// The details dialog is shown for a user-initiated check on an error, when something can be installed (a
    /// firmware candidate / an agent update), or for a notice — see UpdateOfferRules.ShouldShowDetailsDialog.</summary>
    private void FinishUpdateCheck(StringBuilder info, bool userInitiated, bool error, string? errorText = null, string? noticeText = null, Color? noticeColor = null)
    {
        var text = info.ToString().Trim();
        _log.Info($"UPDATE check result: {text.Replace("\r", string.Empty).Replace("\n", " | ")}");
        var notice = !error && !string.IsNullOrWhiteSpace(noticeText);
        if (error)
        {
            _updateMessage = string.IsNullOrWhiteSpace(errorText) ? T("update.checkFailed") : errorText;
            _updateMessageColor = UiTheme.Bad;
        }
        else if (notice)
        {
            _updateMessage = noticeText!.Trim();
            _updateMessageColor = noticeColor ?? UiTheme.Warn;
        }
        else
        {
            _updateMessage = null;
            _updateMessageColor = UiTheme.Muted;
        }

        UpdateOtaUi();
        var somethingToInstall = _agentUpdate != null || _updateCandidate != null;
        if (!IsDisposed && text.Length > 0 && UpdateOfferRules.ShouldShowDetailsDialog(userInitiated, error, somethingToInstall, notice))
        {
            DialogForm.ShowMessage(this, T("dialog.title"), text, T("dialog.ok"));
        }
    }

    /// <summary>v0.7.7: the Update status line. Order: a running check → a one-off message (error/result/
    /// "downloading…") → the availability summary → the idle hint. "The latest version is installed." is claimed only
    /// when both checks were definite and found nothing; a failed check leaves the line empty or keeps the last known
    /// update (the log has the details).</summary>
    private void UpdateStatusLine()
    {
        if (_lblUpdateAvailable == null || _lblUpdateAvailable.IsDisposed)
        {
            return;
        }

        if (_checking)
        {
            _lblUpdateAvailable.Text = T("update.checking");
            _lblUpdateAvailable.ForeColor = UiTheme.Muted;
            return;
        }

        if (!string.IsNullOrEmpty(_updateMessage))
        {
            _lblUpdateAvailable.Text = _updateMessage;
            _lblUpdateAvailable.ForeColor = _updateMessageColor;
            return;
        }

        var parts = new List<string>();
        if (_agentUpdate != null)
        {
            parts.Add(T("update.availableAgent", _agentUpdate.Version));
        }

        if (!string.IsNullOrEmpty(_firmwareAvailable))
        {
            parts.Add(T("update.availableFirmware", _firmwareAvailable));
        }

        if (parts.Count > 0)
        {
            _lblUpdateAvailable.Text = T("update.available", string.Join(" · ", parts));
            _lblUpdateAvailable.ForeColor = UiTheme.Good;
        }
        else if (_agentCheckKnown && _firmwareCheckKnown)
        {
            _lblUpdateAvailable.Text = T("update.allUpToDate");
            _lblUpdateAvailable.ForeColor = UiTheme.Muted;
        }
        else
        {
            _lblUpdateAvailable.Text = T("update.idle");
            _lblUpdateAvailable.ForeColor = UiTheme.Muted;
        }
    }

    /// <summary>v0.7.7: writes a one-off result/notice into the Update status line (the tab no longer has a log box);
    /// the message stays until the next check/availability result replaces it. null clears it.</summary>
    private void SetUpdateMessage(string? text, Color color)
    {
        _updateMessage = string.IsNullOrWhiteSpace(text) ? null : text;
        _updateMessageColor = color;
        if (_lblUpdateAvailable != null && !IsDisposed)
        {
            UpdateOtaUi();
        }
    }

    /// <summary>v0.7.7: the tray's background check result. Stores the availability and, when the Update
    /// tab is open and a newer firmware is known but no verified candidate is prepared yet, starts the full check so
    /// "Update firmware" becomes usable. Called on the UI thread.</summary>
    public void ApplyUpdateAvailability(UpdateAvailability result)
    {
        if (IsDisposed || !_built || result == null)
        {
            return;
        }

        if (result.AgentChecked)
        {
            _agentUpdate = result.Agent;
            // v0.7.9: the latest feed entry even when it is not newer (file verification).
            _agentFeedInfo = result.AgentLatest ?? result.Agent;
            _agentCheckKnown = true;
        }
        else
        {
            _agentCheckKnown = false;
        }

        if (result.FirmwareChecked)
        {
            // v0.7.8 (m3 of the 0.7.7 review): the background check only compares the feed version with the dongle
            // firmware. A newer firmware counts as "available" only when it can actually be installed (dongle connected
            // with OTA and minVersion satisfied); otherwise it is neither "available" nor "up to date" — the full
            // check, triggered below when the Update tab is open, shows the short notice (needDongle/needOta/minVersion).
            var connectedForOffer = _serviceAvailable && _status?.Connection?.Connected == true;
            var currentFwForOffer = connectedForOffer ? _status!.Dongle?.Firmware : null;
            var otaCapForOffer = connectedForOffer && _status!.Dongle?.Ota == true;
            var fwInfo = result.Firmware;
            var minVersionOkForOffer = fwInfo == null || fwInfo.MinVersion.Length == 0 || FirmwareVersions.Compare(currentFwForOffer, fwInfo.MinVersion) >= 0;
            _firmwareAvailable = fwInfo != null && otaCapForOffer && minVersionOkForOffer ? fwInfo.Version : null;
            _firmwareCheckKnown = fwInfo == null || (otaCapForOffer && minVersionOkForOffer);
        }
        else
        {
            // Not a definite firmware answer (no dongle / fetch or parse error): claim nothing; keep the last known
            // availability until the next definite check.
            _firmwareCheckKnown = false;
        }

        if ((result.AgentChecked || result.FirmwareChecked) && !_checking)
        {
            // A fresh definite answer replaces a stale error/notice from an earlier check.
            _updateMessage = null;
            _updateMessageColor = UiTheme.Muted;
        }

        UpdateOtaUi();
        if (result.Firmware != null && _updateCandidate == null && _tabs != null && _tabs.SelectedTab == _pageUpdate &&
            !_busy && !_otaPolling && _serviceAvailable && _configFromService)
        {
            _ = CheckUpdatesAsync();
        }
    }

    /// <summary>v0.7.7: "Update agent" — download the published Setup to %LOCALAPPDATA%\SmartPC\updates,
    /// verify its size and SHA-256 against updates/agent.json, then start it silently with a UAC prompt (runas).
    /// The installer (0.7.6+) updates the service and starts the new tray; any failure before the launch leaves the
    /// installed version untouched. Guarded like the firmware update: not during an OTA, a PC action or another UI
    /// operation (AgentUpdateRules). Messages: the status line shows progress/result; failures also show a dialog.</summary>
    private async Task UpdateAgentAsync()
    {
        var info = _agentUpdate;
        var agentBusy = _status?.Agent?.ActionInProgress == true;
        if (info == null || !AgentUpdateRules.CanStart(_built, _serviceAvailable && _configFromService, _busy, _otaPolling, _otaStatus?.InProgress == true, agentBusy, hasUpdate: true))
        {
            if (info != null && agentBusy && !_busy && !_otaPolling)
            {
                SetUpdateMessage(T("update.agentBusy"), UiTheme.Warn);
                DialogForm.ShowMessage(this, T("dialog.title"), T("update.agentBusy"), T("dialog.ok"));
            }

            return;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            T("update.agentConfirm", info.Version, info.SetupSize),
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        _busy = true;
        UpdateEnabledState();
        UpdateOtaUi();
        SetUpdateMessage(T("update.agentDownloading", info.Version), UiTheme.Muted);
        // v0.7.9: the multi-part downloader reports its aggregate progress; the Update status line shows
        // "Downloading: NN% (X / Y)" (at most ~5 refreshes per second; the final value is always shown).
        // Progress<T> posts the callback to the UI thread. The OTA progress bar and its caption are not touched.
        _lastAgentProgressUtc = DateTime.MinValue;
        var progress = new Progress<(long Done, long Total)>(OnAgentDownloadProgress);
        try
        {
            var path = await AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, _log, progress: progress);
            if (IsDisposed)
            {
                return;
            }

            if (!AgentUpdateInstaller.TryLaunch(path, out var launchError))
            {
                _log.Warn($"AGENT_UPDATE launch failed code={launchError} path={path}");
                var launchText = T(AgentUpdateErrorKey(launchError));
                SetUpdateMessage(launchText, UiTheme.Bad);
                DialogForm.ShowMessage(this, T("dialog.title"), launchText, T("dialog.ok"));
                return;
            }

            _log.Info($"AGENT_UPDATE installer launched version={info.Version} size={info.SetupSize} path={path}");
            SetUpdateMessage(T("update.agentLaunched"), UiTheme.Good);
        }
        catch (AgentUpdateException ex)
        {
            _log.Warn($"AGENT_UPDATE failed code={ex.Code}: {ex.Message}");
            var text = T(AgentUpdateErrorKey(ex.Code));
            SetUpdateMessage(text, UiTheme.Bad);
            if (!IsDisposed)
            {
                DialogForm.ShowMessage(this, T("dialog.title"), text, T("dialog.ok"));
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"AGENT_UPDATE failed: {ex.GetType().Name}: {ex.Message}");
            var text = T("update.agentErr.generic");
            SetUpdateMessage(text, UiTheme.Bad);
            if (!IsDisposed)
            {
                DialogForm.ShowMessage(this, T("dialog.title"), text, T("dialog.ok"));
            }
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                UpdateEnabledState();
                UpdateOtaUi();
            }
        }
    }

    /// <summary>v0.7.9: aggregate Setup download progress -> the Update status line. Runs on the UI thread
    /// (Progress&lt;T&gt; posts to the window's SynchronizationContext). At most ~5 text refreshes per second; the
    /// final value (done == total) is always shown. Only the one-off status message is written — the OTA progress
    /// bar and its caption are not touched.</summary>
    private void OnAgentDownloadProgress((long Done, long Total) p)
    {
        if (IsDisposed || p.Total <= 0)
        {
            return;
        }

        var done = Math.Clamp(p.Done, 0, p.Total);
        var final = done >= p.Total;
        var now = DateTime.UtcNow;
        if (!final && (now - _lastAgentProgressUtc).TotalMilliseconds < 200)
        {
            return;
        }

        _lastAgentProgressUtc = now;
        var percent = (int)Math.Clamp(done * 100 / p.Total, 0, 100);
        SetUpdateMessage(
            T("update.agentDownloadProgress", percent, SetupDownloader.FormatMegabytes(done, _lang), SetupDownloader.FormatMegabytes(p.Total, _lang)),
            UiTheme.Muted);
    }

    /// <summary>v0.7.9: "Update agent from file..." — start a Setup the user picked. The file is hashed
    /// and compared with the latest published agent feed entry (AgentUpdateFileRules): the same size + SHA-256 ->
    /// confirmation and launch; a known feed entry with a different size/SHA-256 -> refused (nothing is launched);
    /// no feed answer (offline / parse error) -> a warning that integrity is not confirmed and a launch only after an
    /// explicit confirmation. The launch is AgentUpdateInstaller.TryLaunch (silent install, UAC/runas). Guarded like
    /// "Update agent": no OTA / PC action / other UI operation (AgentUpdateRules.CanStartFile); an old dongle with OTA
    /// blocked over Wi-Fi does not block the agent installer.</summary>
    private async Task UpdateAgentFromFileAsync()
    {
        var agentBusy = _status?.Agent?.ActionInProgress == true;
        if (!AgentUpdateRules.CanStartFile(_built, _serviceAvailable && _configFromService, _busy, _otaPolling, _otaStatus?.InProgress == true, agentBusy))
        {
            if (agentBusy && !_busy && !_otaPolling)
            {
                SetUpdateMessage(T("update.agentBusy"), UiTheme.Warn);
                DialogForm.ShowMessage(this, T("dialog.title"), T("update.agentBusy"), T("dialog.ok"));
            }

            return;
        }

        using var dialog = new OpenFileDialog
        {
            Title = T("update.agentFileDialogTitle"),
            Filter = T("update.agentFileDialogFilter"),
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var path = dialog.FileName;
        _busy = true;
        UpdateEnabledState();
        UpdateOtaUi();
        SetUpdateMessage(T("update.agentFileChecking"), UiTheme.Muted);
        try
        {
            var fileSize = new FileInfo(path).Length;
            var fileSha = await Task.Run(() => AgentUpdateInstaller.Sha256FileHex(path));
            if (IsDisposed)
            {
                return;
            }

            var verdict = AgentUpdateFileRules.Classify(_agentFeedInfo, fileSize, fileSha);
            _log.Info($"AGENT_UPDATE file picked verdict={verdict} size={fileSize} sha256={fileSha} name={Path.GetFileName(path)} feed_version={_agentFeedInfo?.Version ?? "none"}");
            if (verdict == AgentFileVerdict.Mismatch)
            {
                // The feed entry is known and the file does not match it: refuse to launch (the published entry is the
                // reference). Nothing is started; the user can re-download the Setup or pick another file.
                var mismatchText = T("update.agentFileMismatch", _agentFeedInfo!.Version, _agentFeedInfo.SetupSize);
                SetUpdateMessage(mismatchText, UiTheme.Bad);
                DialogForm.ShowMessage(this, T("dialog.title"), mismatchText, T("dialog.ok"));
                return;
            }

            var confirmText = verdict == AgentFileVerdict.VerifiedMatch
                ? T("update.agentFileConfirm", _agentFeedInfo!.Version, fileSize)
                : T("update.agentFileUnverified", Path.GetFileName(path), fileSize, AgentUpdateFileRules.VersionFromFileName(path) ?? "?");
            if (!DialogForm.Ask(this, T("dialog.title"), confirmText, T("confirm.yes"), T("confirm.cancel"), defaultConfirm: false))
            {
                return;
            }

            if (!AgentUpdateInstaller.TryLaunch(path, out var launchError))
            {
                _log.Warn($"AGENT_UPDATE file launch failed code={launchError} path={path}");
                var launchText = T(AgentUpdateErrorKey(launchError));
                SetUpdateMessage(launchText, UiTheme.Bad);
                DialogForm.ShowMessage(this, T("dialog.title"), launchText, T("dialog.ok"));
                return;
            }

            var versionText = AgentUpdateFileRules.VersionFromFileName(path) ?? _agentFeedInfo?.Version ?? "?";
            _log.Info($"AGENT_UPDATE installer launched version={versionText} size={fileSize} path={path} file=1 verified={(verdict == AgentFileVerdict.VerifiedMatch ? 1 : 0)}");
            SetUpdateMessage(T("update.agentLaunched"), UiTheme.Good);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"AGENT_UPDATE file failed: {ex.GetType().Name}: {ex.Message}");
            var text = T("update.agentErr.io");
            SetUpdateMessage(text, UiTheme.Bad);
            if (!IsDisposed)
            {
                DialogForm.ShowMessage(this, T("dialog.title"), text, T("dialog.ok"));
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"AGENT_UPDATE file failed: {ex.GetType().Name}: {ex.Message}");
            var text = T("update.agentErr.generic");
            SetUpdateMessage(text, UiTheme.Bad);
            if (!IsDisposed)
            {
                DialogForm.ShowMessage(this, T("dialog.title"), text, T("dialog.ok"));
            }
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                UpdateEnabledState();
                UpdateOtaUi();
            }
        }
    }

    private static string AgentUpdateErrorKey(string? code) => code switch
    {
        "download" => "update.agentErr.download",
        "timeout" => "update.agentErr.timeout",
        "sha_mismatch" => "update.agentErr.sha_mismatch",
        "size_mismatch" => "update.agentErr.size_mismatch",
        "io" => "update.agentErr.io",
        "insecure" => "update.agentErr.insecure",
        "bad_info" => "update.agentErr.bad_info",
        "cancelled" => "update.agentErr.cancelled",
        "uac_cancelled" => "update.agentErr.uac_cancelled",
        "launch_failed" => "update.agentErr.launch_failed",
        "missing_setup" => "update.agentErr.missing_setup",
        _ => "update.agentErr.generic",
    };

    private async Task PickUpdateFileAsync()
    {
        if (_busy || _otaPolling || !_built || !_serviceAvailable || !_configFromService)
        {
            return;
        }

        // v0.7.3: picking a file starts a new progress session — the finished-run result is dismissed.
        ResetOtaProgressResult();

        if (IsOtaBlockedOnWifi())
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("update.otaUsbOnly"), T("dialog.ok"));
            return;
        }

        using var dialog = new OpenFileDialog
        {
            Title = T("update.fileDialogTitle"),
            Filter = T("update.fileDialogFilter"),
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var path = dialog.FileName;
        _busy = true;
        _updateCandidate = null;
        UpdateEnabledState();
        UpdateOtaUi();
        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            if (bytes.LongLength < FirmwareUpdate.MinAppSize || bytes.LongLength > FirmwareUpdate.MaxAppSize)
            {
                DialogForm.ShowMessage(this, T("dialog.title"), T("update.invalidFile", T("update.invalid.size")), T("dialog.ok"));
                return;
            }

            if (!EspAppImage.TryReadInfo(bytes, out var version, out var project))
            {
                DialogForm.ShowMessage(this, T("dialog.title"), T("update.invalidFile", T("update.invalid.image")), T("dialog.ok"));
                return;
            }

            if (!EspAppImage.IsSupportedProject(project))
            {
                DialogForm.ShowMessage(this, T("dialog.title"), T("update.invalidFile", T("update.invalid.project")), T("dialog.ok"));
                return;
            }

            if (!FirmwareUpdate.IsValidVersion(version))
            {
                DialogForm.ShowMessage(this, T("dialog.title"), T("update.invalidFile", T("update.invalid.version")), T("dialog.ok"));
                return;
            }

            var connected = _serviceAvailable && _status?.Connection?.Connected == true;
            var currentFw = connected ? _status!.Dongle?.Firmware : null;
            var reinstallFile = false;
            if (connected && !string.IsNullOrEmpty(currentFw))
            {
                // v0.7.1 (; 0.7.0 review m1): same pure rule as for a manifest — a same-version file is accepted
                // only with the reinstall checkbox; an older file is refused as before.
                var verdictFile = OtaReinstallRules.Classify(version, currentFw, _chkReinstall.Checked);
                reinstallFile = verdictFile == OtaReinstallRules.CandidateVerdict.SameVersionReinstall;
                if (verdictFile == OtaReinstallRules.CandidateVerdict.SameVersionBlocked)
                {
                    DialogForm.ShowMessage(this, T("dialog.title"), T("update.fileSameVersion", version), T("dialog.ok"));
                    return;
                }

                if (verdictFile == OtaReinstallRules.CandidateVerdict.OlderBlocked)
                {
                    DialogForm.ShowMessage(this, T("dialog.title"), T("update.fileOlderVersion", version, currentFw), T("dialog.ok"));
                    return;
                }
            }

            var sha = EspAppImage.Sha256Hex(bytes);
            _updateCandidate = new UpdateCandidate(path, version, bytes.LongLength, sha, FromManifest: false, Reinstall: reinstallFile);
            var info = T("update.fileInfo", Path.GetFileName(path), version, bytes.LongLength, sha) + "\n\n" + T("update.fileWarning");
            if (reinstallFile)
            {
                info += "\n" + T("update.reinstallNote", version);
            }
            if (!connected)
            {
                info += "\n" + T("update.needDongle");
            }
            else if (_status!.Dongle?.Ota != true)
            {
                info += "\n" + T("update.needOta");
            }

            // v0.7.7: no log box — the picked-file details/warning are shown in a dialog (and logged). A stale
            // error/notice from an earlier check is dropped: the candidate is ready, the status line shows the summary.
            _updateMessage = null;
            _updateMessageColor = UiTheme.Muted;
            _log.Info($"UPDATE file picked version={version} size={bytes.LongLength} sha256={sha} name={Path.GetFileName(path)}");
            DialogForm.ShowMessage(this, T("dialog.title"), info, T("dialog.ok"));
        }
        catch (Exception ex)
        {
            _log.Warn($"UPDATE file pick failed: {ex.GetType().Name}: {ex.Message}");
            DialogForm.ShowMessage(this, T("dialog.title"), T("update.invalidFile", ex.Message), T("dialog.ok"));
            _updateCandidate = null;
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                UpdateEnabledState();
                UpdateOtaUi();
            }
        }
    }

    private async Task ApplyUpdateAsync()
    {
        if (_busy || _otaPolling || _updateCandidate == null || !_built)
        {
            return;
        }

        // v0.7.3: starting an update starts a new progress session — the finished-run result is dismissed.
        ResetOtaProgressResult();

        if (IsOtaBlockedOnWifi())
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("update.otaUsbOnly"), T("dialog.ok"));
            return;
        }

        var connected = _serviceAvailable && _status?.Connection?.Connected == true;
        if (!connected)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("update.needDongle"), T("dialog.ok"));
            return;
        }

        if (_status!.Dongle?.Ota != true)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("update.needOta"), T("dialog.ok"));
            return;
        }

        if (_status.Agent.PcOn != true)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("update.err.pc_off"), T("dialog.ok"));
            return;
        }

        if (_status.Agent.ActionInProgress == true)
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("update.err.power_action"), T("dialog.ok"));
            return;
        }

        var candidate = _updateCandidate;
        // v0.7.1 (; 0.7.0 review N3): decide the force/reinstall state at "Update firmware" time from the checkbox
        // as it is NOW — a same-version candidate picked earlier is refused if the checkbox has been turned off since.
        var currentFwForApply = _status?.Dongle?.Firmware;
        if (OtaReinstallRules.IsBlockedAtApply(candidate.Version, currentFwForApply, _chkReinstall.Checked))
        {
            DialogForm.ShowMessage(this, T("dialog.title"), T("update.fileSameVersion", candidate.Version), T("dialog.ok"));
            return;
        }

        var force = OtaReinstallRules.NeedsForce(candidate.Version, currentFwForApply, _chkReinstall.Checked);
        // v0.7.0: over Wi‑Fi the confirmation explains that the link drops for a few seconds and recovers; a
        // same-version reinstall is prefixed with a plain note. otaForce is passed ONLY for that reinstall.
        var overWifi = string.Equals(_status?.Connection?.Transport, "wifi", StringComparison.OrdinalIgnoreCase);
        var confirmText = T(overWifi ? "update.confirmWifi" : "update.confirm", candidate.Version, candidate.Size);
        if (force)
        {
            confirmText = T("update.reinstallConfirm", candidate.Version) + "\n\n" + confirmText;
        }

        var confirmed = DialogForm.Ask(
            this,
            T("dialog.title"),
            confirmText,
            T("confirm.yes"),
            T("confirm.cancel"),
            defaultConfirm: false);
        if (!confirmed)
        {
            return;
        }

        _busy = true;
        UpdateEnabledState();
        UpdateOtaUi();
        try
        {
            var response = await _pipe.OtaStartAsync(
                candidate.Path,
                candidate.Version,
                candidate.Size,
                candidate.Sha256,
                string.IsNullOrEmpty(candidate.MinVersion) ? null : candidate.MinVersion,
                force: force);
            if (response == null || response.Ok != true)
            {
                var error = response?.Error ?? "internal";
                var detail = response?.Detail;
                _log.Warn($"UPDATE otaStart failed error={error} detail={detail}");
                DialogForm.ShowMessage(this, T("dialog.title"), T("update.failed", OtaErrorText(error, detail)), T("dialog.ok"));
                return;
            }

            NoteOtaStatus(response.Ota ?? new OtaStatus { InProgress = true, Phase = "starting", TargetVersion = candidate.Version, Size = candidate.Size });
            _otaPolling = true;
            _log.Info($"UPDATE ota started version={candidate.Version} size={candidate.Size} transport={_status?.Connection?.Transport ?? "?"} force={(candidate.Reinstall ? "1" : "0")}");
            UpdateOtaUi();
            await PollOtaAsync();
        }
        catch (Exception ex)
        {
            _log.Error($"UPDATE otaStart error: {ex.GetType().Name}: {ex.Message}");
            DialogForm.ShowMessage(this, T("dialog.title"), T("update.failed", ex.Message), T("dialog.ok"));
        }
        finally
        {
            _busy = false;
            _otaPolling = false;
            if (!IsDisposed)
            {
                UpdateEnabledState();
                UpdateOtaUi();
                await RefreshStatusAsync();
            }
        }
    }

    private async Task PollOtaAsync()
    {
        OtaStatus? last = null;
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(5);
            while (!IsDisposed && DateTime.UtcNow < deadline)
            {
                var response = await _pipe.GetOtaStatusAsync();
                if (IsDisposed)
                {
                    return;
                }

                if (response?.Ota != null)
                {
                    last = response.Ota;
                    NoteOtaStatus(response.Ota);
                    UpdateOtaUi();
                    if (!response.Ota.InProgress)
                    {
                        break;
                    }
                }

                await Task.Delay(250);
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"UPDATE ota poll error: {ex.GetType().Name}: {ex.Message}");
        }

        _otaPolling = false;
        if (IsDisposed || last == null)
        {
            return;
        }

        _log.Info($"UPDATE ota finished phase={last.Phase} error={last.Error} target={last.TargetVersion} current={last.CurrentVersion}");
        if (last.Phase == "done")
        {
            _updateCandidate = null;
            // v0.7.7: the installed version is no longer "available"; a stale error/notice is dropped — the progress
            // caption and the dialog below show the result (no log box any more).
            if (_firmwareAvailable != null && string.Equals(_firmwareAvailable, last.TargetVersion, StringComparison.Ordinal))
            {
                _firmwareAvailable = null;
            }

            _updateMessage = null;
            _updateMessageColor = UiTheme.Muted;
        }

        UpdateOtaUi();
        var message = last.Phase == "done"
            ? T("update.done", last.TargetVersion ?? "?", last.CurrentVersion ?? "?")
            : last.Phase == "aborted"
                ? T("update.aborted")
                : T("update.failed", OtaErrorText(last.Error, last.Detail));
        DialogForm.ShowMessage(this, T("dialog.title"), message, T("dialog.ok"));
    }

    private async Task AbortUpdateAsync()
    {
        if (_otaStatus?.InProgress != true && !_otaPolling)
        {
            return;
        }

        try
        {
            var response = await _pipe.OtaAbortAsync();
            _log.Info($"UPDATE ota abort requested ok={response?.Ok} error={response?.Error}");
            if (response?.Ok == true && response.Ota != null)
            {
                NoteOtaStatus(response.Ota);
                UpdateOtaUi();
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"UPDATE ota abort error: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
