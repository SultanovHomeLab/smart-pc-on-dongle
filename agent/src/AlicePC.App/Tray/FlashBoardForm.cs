using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using AlicePC.Agent;
using AlicePC.Firmware;
using AlicePC.Firmware.Image;
using AlicePC.Firmware.Ports;
using AlicePC.Firmware.Rom;
using AlicePC.Localization;
using AlicePC.SystemIntegration;

namespace AlicePC.Tray;

/// <summary>
/// v0.3.3: "Flash a new board" / "Restore my board" wizard. Simple user-facing texts (no ROM/VID/
/// slot/flasher/MD5/SHA jargon in the main labels); technical details go to the "Details" box and the log.
/// The actual work is done by <see cref="FlashBoardService"/> on a worker thread; the wizard only scans ports,
/// loads/validates the image before the port is opened, shows progress and the pairing QR after success.
/// </summary>
internal sealed class FlashBoardForm : Form
{
    private readonly PipeClient _pipe;
    private readonly ILogger _log;
    private readonly string _lang;
    private readonly string _updateSource;
    private readonly bool _mockFlash;
    private readonly string? _mockScenario;
    private readonly string _agentVersion;
    // Review 0.3.3 N3: the scan now runs in the background (WMI may be slow on real hardware); 1 s is enough.
    private readonly System.Windows.Forms.Timer _scanTimer = new() { Interval = 1000 };

    private IFlashEnvironment _scanEnv;
    private FlashPortSelection _selection = FlashPortSelector.Select(Array.Empty<EspPortInfo>());
    private FlashMode _mode = FlashMode.NewBoard;
    private string _imageChoice = "builtin";
    private FirmwareImage? _image;
    private bool _imageLoading;
    private bool _mockBoardFlashed;
    private bool _mockFaultConsumed;
    private bool _flashLockHeld;
    private int _scanInFlight;
    private long _scanSeq;
    private bool _busy;
    private bool _resultShown;
    private bool _qrVisible;
    private FlashBoardResult? _lastResult;
    private CancellationTokenSource? _flashCts;
    private string _langLast = string.Empty;

    // controls
    private Label _lblTitle = null!;
    private Label _lblIntro = null!;
    private RadioButton _rbNew = null!;
    private RadioButton _rbRecovery = null!;
    private Label _lblModeNote = null!;
    private Label _lblPort = null!;
    private ComboBox _cmbPort = null!;
    private Button _btnRefresh = null!;
    private RadioButton _rbBuiltIn = null!;
    private RadioButton _rbManifest = null!;
    private RadioButton _rbFile = null!;
    private Label _lblImage = null!;
    private Label _lblWarning = null!;
    private Button _btnStart = null!;
    private Button _btnCancel = null!;
    private Button _btnClose = null!;
    private ProgressBar _bar = null!;
    private Label _lblStage = null!;
    private Label _lblResult = null!;
    private PictureBox _picQr = null!;
    private Label _lblPairingCode = null!;
    private Label _lblPairingHint = null!;
    private Label _lblPairingRePair = null!;
    private Button _btnShowQr = null!;
    private Label _lblDetails = null!;
    private TextBox _txtDetails = null!;
    private bool _suppressEvents;

    public FlashBoardForm(PipeClient pipe, ILogger log, string language, string updateSource, bool mockFlash, string? mockScenario, string agentVersion, FlashMode initialMode = FlashMode.NewBoard)
    {
        _pipe = pipe;
        _log = log;
        _lang = language;
        _langLast = language;
        _updateSource = updateSource;
        _mockFlash = mockFlash;
        _mockScenario = mockScenario;
        _agentVersion = agentVersion;
        _mode = initialMode;
        _scanEnv = CreateEnv(forRun: false);

        Text = T("flash.windowTitle");
        Icon = TrayIcons.App;
        Font = UiTheme.Font;
        BackColor = Color.White;
        ForeColor = UiTheme.Text;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(840, 858);
        AutoScroll = true;
        DoubleBuffered = true;

        BuildUi();
        _scanTimer.Tick += (_, _) => _ = ScanPortsAsync();
        Shown += (_, _) =>
        {
            _ = ScanPortsAsync(force: true);
            _scanTimer.Start();
            _ = LoadImageForChoiceAsync();
        };
        FormClosing += OnFormClosing;

        _suppressEvents = true;
        _rbRecovery.Checked = initialMode == FlashMode.Recovery;
        _rbNew.Checked = initialMode == FlashMode.NewBoard;
        _suppressEvents = false;
        ApplyModeNote();
        UpdateButtons();
    }

    // ------------------------------------------------------------------ L10n

    private string T(string key, params object[] args)
    {
        var text = L10n.Get(_lang, key);
        return args.Length == 0 ? text : string.Format(CultureInfo.InvariantCulture, text, args);
    }

    // ------------------------------------------------------------------ layout

    private void BuildUi()
    {
        const int x = 22;
        const int w = 780;
        var y = 14;

        _lblTitle = new Label
        {
            Text = T("flash.title"),
            Font = UiTheme.FontTitle,
            ForeColor = UiTheme.Text,
            Location = new Point(x, y),
            Size = new Size(w, 30),
            AutoEllipsis = true,
        };
        Controls.Add(_lblTitle);
        y += 36;

        _lblIntro = new Label
        {
            Text = T("flash.intro"),
            Font = UiTheme.Font,
            ForeColor = UiTheme.Text,
            Location = new Point(x, y),
            Size = new Size(w, 96),
        };
        Controls.Add(_lblIntro);
        y += 102;

        Controls.Add(new Label { Text = T("flash.mode"), Font = UiTheme.FontBold, Location = new Point(x, y + 2), Size = new Size(70, 22) });
        _rbNew = new RadioButton { Text = T("flash.modeNew"), Font = UiTheme.Font, Location = new Point(x + 74, y), Size = new Size(300, 24), Checked = true };
        _rbRecovery = new RadioButton { Text = T("flash.modeRecovery"), Font = UiTheme.Font, Location = new Point(x + 380, y), Size = new Size(400, 24) };
        _rbNew.CheckedChanged += (_, _) => OnModeChanged();
        _rbRecovery.CheckedChanged += (_, _) => OnModeChanged();
        Controls.Add(_rbNew);
        Controls.Add(_rbRecovery);
        y += 28;
        _lblModeNote = new Label { Text = string.Empty, Font = UiTheme.FontSmall, ForeColor = UiTheme.Muted, Location = new Point(x, y), Size = new Size(w, 20) };
        Controls.Add(_lblModeNote);
        y += 30;

        Controls.Add(new Label { Text = T("flash.port"), Font = UiTheme.FontBold, Location = new Point(x, y + 2), Size = new Size(70, 22) });
        _lblPort = new Label { Text = string.Empty, Font = UiTheme.Font, ForeColor = UiTheme.Text, Location = new Point(x + 74, y + 2), Size = new Size(620, 40) };
        Controls.Add(_lblPort);
        _btnRefresh = new Button
        {
            Text = T("flash.refresh"),
            Font = UiTheme.Font,
            Location = new Point(x + w - 86, y - 2),
            Size = new Size(86, 28),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = UiTheme.Text,
        };
        _btnRefresh.Click += (_, _) => _ = ScanPortsAsync(force: true);
        Controls.Add(_btnRefresh);
        y += 42;
        _cmbPort = new ComboBox
        {
            Location = new Point(x + 74, y),
            Size = new Size(240, 26),
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = UiTheme.Font,
            Visible = false,
        };
        _cmbPort.SelectedIndexChanged += (_, _) => OnPortComboChanged();
        Controls.Add(_cmbPort);
        y += 34;

        // The "Firmware:" caption is wider than the short "Mode:"/"Board:" ones — give it 86 px and shift the
        // radio buttons so the caption is never clipped (review: the label rendered as "Прошивк").
        Controls.Add(new Label { Text = T("flash.image"), Font = UiTheme.FontBold, Location = new Point(x, y + 2), Size = new Size(88, 22) });
        _rbBuiltIn = new RadioButton { Text = T("flash.imageBuiltIn"), Font = UiTheme.Font, Location = new Point(x + 92, y), Size = new Size(162, 24), Checked = true };
        _rbManifest = new RadioButton { Text = T("flash.imageManifest"), Font = UiTheme.Font, Location = new Point(x + 256, y), Size = new Size(300, 24) };
        _rbFile = new RadioButton { Text = T("flash.imageFile"), Font = UiTheme.Font, Location = new Point(x + 562, y), Size = new Size(190, 24) };
        _rbBuiltIn.CheckedChanged += (_, _) => OnImageChoiceChanged("builtin");
        _rbManifest.CheckedChanged += (_, _) => OnImageChoiceChanged("manifest");
        _rbFile.CheckedChanged += (_, _) => OnImageChoiceChanged("file");
        Controls.Add(_rbBuiltIn);
        Controls.Add(_rbManifest);
        Controls.Add(_rbFile);
        y += 28;
        _lblImage = new Label { Text = string.Empty, Font = UiTheme.FontSmall, ForeColor = UiTheme.Muted, Location = new Point(x + 92, y), Size = new Size(w - 92, 36) };
        Controls.Add(_lblImage);
        y += 40;

        _lblWarning = new Label
        {
            Text = T("flash.warning"),
            Font = UiTheme.FontBold,
            ForeColor = UiTheme.Warn,
            Location = new Point(x, y),
            Size = new Size(w, 36),
        };
        Controls.Add(_lblWarning);
        y += 42;

        _btnStart = MakeButton(T("flash.btnStart"), primary: true, new Point(x, y), 130);
        _btnStart.Click += async (_, _) => await StartFlashAsync();
        _btnCancel = MakeButton(T("flash.btnCancel"), primary: false, new Point(x + 140, y), 110);
        _btnCancel.Click += (_, _) => CancelFlash();
        _btnCancel.Enabled = false;
        _btnClose = MakeButton(T("flash.btnClose"), primary: false, new Point(x + w - 110, y), 110);
        _btnClose.Click += (_, _) => Close();
        // Review (demo screenshot, RU): the three action buttons were created but never added to
        // the form, so the wizard had no "Flash"/"Cancel"/"Close" buttons. Add them to the Controls collection.
        Controls.Add(_btnStart);
        Controls.Add(_btnCancel);
        Controls.Add(_btnClose);
        y += 42;

        _bar = new ProgressBar
        {
            Location = new Point(x, y),
            Size = new Size(420, 18),
            Minimum = 0,
            Maximum = 100,
            Style = ProgressBarStyle.Continuous,
            Value = 0,
        };
        Controls.Add(_bar);
        _lblStage = new Label { Text = string.Empty, Font = UiTheme.FontSmall, ForeColor = UiTheme.Text, Location = new Point(x + 432, y + 1), Size = new Size(w - 432, 22) };
        Controls.Add(_lblStage);
        y += 28;

        _lblResult = new Label
        {
            Text = string.Empty,
            Font = UiTheme.Font,
            ForeColor = UiTheme.Text,
            Location = new Point(x, y),
            Size = new Size(w, 58),
            Visible = false,
        };
        Controls.Add(_lblResult);
        y += 60;

        _picQr = new PictureBox
        {
            Location = new Point(x, y),
            Size = new Size(170, 170),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Visible = false,
        };
        Controls.Add(_picQr);
        _lblPairingCode = new Label { Text = string.Empty, Font = UiTheme.FontBold, ForeColor = UiTheme.Text, Location = new Point(x + 190, y + 6), Size = new Size(w - 190, 24), Visible = false };
        _lblPairingHint = new Label { Text = string.Empty, Font = UiTheme.Font, ForeColor = UiTheme.Text, Location = new Point(x + 190, y + 34), Size = new Size(w - 190, 44), Visible = false };
        _lblPairingRePair = new Label { Text = T("flash.pairingRePair"), Font = UiTheme.FontSmall, ForeColor = UiTheme.Muted, Location = new Point(x + 190, y + 82), Size = new Size(w - 190, 40), Visible = false };
        _btnShowQr = MakeButton(T("flash.btnShowQr"), primary: false, new Point(x + 190, y + 88), 260);
        _btnShowQr.Visible = false;
        _btnShowQr.Click += (_, _) => ToggleRecoveryQr();
        Controls.Add(_lblPairingCode);
        Controls.Add(_lblPairingHint);
        Controls.Add(_lblPairingRePair);
        Controls.Add(_btnShowQr);
        y += 178;

        _lblDetails = new Label { Text = T("flash.details"), Font = UiTheme.FontBold, ForeColor = UiTheme.Text, Location = new Point(x, y), Size = new Size(w, 22) };
        Controls.Add(_lblDetails);
        y += 24;
        _txtDetails = new TextBox
        {
            Location = new Point(x, y),
            Size = new Size(w, 104),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Consolas", 8.25f),
            BackColor = Color.FromArgb(248, 250, 252),
            ForeColor = UiTheme.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Text = T("flash.detailsEmpty"),
        };
        Controls.Add(_txtDetails);
        y += 112;
        AutoScrollMinSize = new Size(0, y + 8);
    }

    private static Button MakeButton(string text, bool primary, Point location, int width)
    {
        var button = new Button
        {
            Text = text,
            Font = UiTheme.Font,
            Location = location,
            Size = new Size(width, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? UiTheme.Accent : Color.White,
            ForeColor = primary ? Color.White : UiTheme.Text,
            Cursor = Cursors.Hand,
        };
        button.FlatAppearance.BorderColor = primary ? UiTheme.AccentDark : UiTheme.Border;
        // Flat buttons keep their custom colours when disabled; give the wizard's buttons an explicit muted
        // look so a disabled "Flash"/"Cancel"/"Close" is visibly not clickable (review).
        button.EnabledChanged += (_, _) =>
        {
            button.BackColor = button.Enabled ? (primary ? UiTheme.Accent : Color.White) : Color.FromArgb(241, 245, 249);
            button.ForeColor = button.Enabled ? (primary ? Color.White : UiTheme.Text) : Color.FromArgb(148, 163, 184);
        };
        return button;
    }

    // ------------------------------------------------------------------ environment / state

    private IFlashEnvironment CreateEnv(bool forRun)
    {
        if (!_mockFlash)
        {
            return new WindowsFlashEnvironment(_agentVersion);
        }

        var env = new MockFlashEnvironment();
        if (_mockBoardFlashed)
        {
            env.Ports.Add(MockFlashEnvironment.DonglePort("COM16"));
            return env;
        }

        switch (_mockScenario)
        {
            case "no_board":
                break;
            case "only_dongle":
                env.Ports.Add(MockFlashEnvironment.DonglePort("COM16"));
                break;
            case "multiple":
                env.Ports.Add(MockFlashEnvironment.RomPort("COM15"));
                env.Ports.Add(MockFlashEnvironment.RomPort("COM18"));
                break;
            case "rom_with_dongle":
                env.Ports.Add(MockFlashEnvironment.RomPort("COM15"));
                env.Ports.Add(MockFlashEnvironment.DonglePort("COM16"));
                break;
            default:
                env.Ports.Add(MockFlashEnvironment.RomPort("COM15"));
                break;
        }

        // Fault-injection scenarios: inject the fault on the FIRST flash attempt of the wizard only, so the
        // demo can show "error -> Retry": the retry gets a clean emulated ROM and succeeds. The scan-only
        // environment never injects faults, and hello_no_ota (not a FlasherException: the board starts with
        // ota=0) must be included here too.
        if (forRun && !_mockFaultConsumed && _mockScenario is "port_busy" or "wrong_chip" or "drop_data" or "md5" or "no_hello" or "hello_mismatch" or "hello_no_ota")
        {
            env.Scenario = _mockScenario;
            _mockFaultConsumed = true;
        }

        if (forRun && _mode == FlashMode.Recovery)
        {
            // Simulate an already-used board: pairing/settings regions carry data; the flasher must keep them.
            env.Rom.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).Fill(0xA5);
            env.Rom.Flash.AsSpan(FlashLayout.PhyInitOffset, FlashLayout.PhyInitSize).Fill(0x5A);
            env.Rom.Flash.AsSpan(FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize).Fill(0xCC);
        }

        if (forRun && env.Scenario == null)
        {
            // Demo only: the in-memory ROM is far faster than a real board; slow it down so the "erasing"
            // marquee and the percent progress are visible in demo screenshots. Tests use their own environment.
            env.Rom.EraseDelayMs = 350;
            env.Rom.FlashWriteDelayMs = 3;
        }

        return env;
    }

    /// <summary>
    /// v0.3.4 (review 0.3.3 N3): port scanning runs off the UI thread. The WMI query (FindEspPorts) can be slow on
    /// real hardware; the old 500 ms timer ran it synchronously on the UI thread and could freeze the wizard. Only
    /// one non-forced scan runs at a time; a result is applied only if it is still the newest scan for the current
    /// environment (and no flash started meanwhile). A forced scan (initial, Refresh, after the flash) bypasses the
    /// in-flight guard; stale results are discarded by the sequence check.
    /// </summary>
    private async Task ScanPortsAsync(bool force = false)
    {
        if (_busy || IsDisposed)
        {
            return;
        }

        if (_scanInFlight > 0 && !force)
        {
            return;
        }

        var env = _scanEnv;
        var seq = ++_scanSeq;
        _scanInFlight++;
        IReadOnlyList<EspPortInfo> ports;
        try
        {
            ports = await Task.Run(() => env.FindEspPorts()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Warn($"FLASH scan failed: {ex.GetType().Name}: {ex.Message}");
            ports = Array.Empty<EspPortInfo>();
        }
        finally
        {
            _scanInFlight--;
        }

        if (IsDisposed || _busy || !ReferenceEquals(env, _scanEnv) || seq != _scanSeq)
        {
            return;
        }

        ApplyScanPorts(ports);
    }

    private void ApplyScanPorts(IReadOnlyList<EspPortInfo> ports)
    {
        _selection = FlashPortSelector.Select(ports);

        // Multiple ROM ports: let the user choose; never guess.
        _suppressEvents = true;
        var previous = _cmbPort.SelectedItem as string;
        _cmbPort.Items.Clear();
        foreach (var rom in _selection.RomPorts)
        {
            _cmbPort.Items.Add(rom.ComPort);
        }

        var multiple = _selection.Status == FlashPortStatus.MultipleRoms;
        _cmbPort.Visible = multiple;
        if (multiple)
        {
            if (previous != null && _cmbPort.Items.Contains(previous))
            {
                _cmbPort.SelectedItem = previous;
            }
            else if (_cmbPort.Items.Count > 0)
            {
                _cmbPort.SelectedIndex = 0;
            }
        }

        _suppressEvents = false;
        var romPort = SelectedRomPort();
        _lblPort.ForeColor = romPort != null ? UiTheme.Good : UiTheme.Warn;
        _lblPort.Text = _selection.Status switch
        {
            FlashPortStatus.NoBoard => T("flash.portNoBoard"),
            FlashPortStatus.OnlyDongle => T("flash.portOnlyDongle", _selection.DonglePorts[0].ComPort),
            FlashPortStatus.OneRom => T("flash.portOne", romPort!),
            FlashPortStatus.MultipleRoms => T("flash.portMultiple"),
            FlashPortStatus.RomWithDongle => T("flash.portRomWithDongle", romPort!, _selection.DonglePorts[0].ComPort),
            _ => T("flash.portNoBoard"),
        };
        if (_mode == FlashMode.Recovery && romPort == null && !(_resultShown && _lastResult?.Ok == true))
        {
            _lblPort.Text = T("flash.portNoBoard");
        }

        UpdateButtons();
    }

    private string? SelectedRomPort()
    {
        if (_selection.Status is FlashPortStatus.OneRom or FlashPortStatus.RomWithDongle)
        {
            return _selection.Selected?.ComPort;
        }

        if (_selection.Status == FlashPortStatus.MultipleRoms)
        {
            return _cmbPort.SelectedItem as string;
        }

        return null;
    }

    private void OnPortComboChanged()
    {
        if (_suppressEvents)
        {
            return;
        }

        ResetResultState();
        _ = ScanPortsAsync();
    }

    private void OnModeChanged()
    {
        if (_suppressEvents)
        {
            return;
        }

        _mode = _rbRecovery.Checked ? FlashMode.Recovery : FlashMode.NewBoard;
        ApplyModeNote();
        ResetResultState();
        _ = ScanPortsAsync();
    }

    private void ApplyModeNote()
    {
        _lblModeNote.Text = _mode == FlashMode.Recovery ? T("flash.modeRecoveryNote") : T("flash.modeNewNote");
    }

    private void OnImageChoiceChanged(string choice)
    {
        if (_suppressEvents)
        {
            return;
        }

        if (choice == "builtin" && !_rbBuiltIn.Checked) { return; }
        if (choice == "manifest" && !_rbManifest.Checked) { return; }
        if (choice == "file" && !_rbFile.Checked) { return; }

        if (choice == "file")
        {
            PickImageFile();
            return;
        }

        _imageChoice = choice;
        ResetResultState();
        _ = LoadImageForChoiceAsync();
    }

    private async Task LoadImageForChoiceAsync()
    {
        if (_busy)
        {
            return;
        }

        _imageLoading = true;
        _image = null;
        _lblImage.ForeColor = UiTheme.Muted;
        _lblImage.Text = T("flash.imageLoading");
        UpdateButtons();
        try
        {
            if (_imageChoice == "builtin")
            {
                _image = await Task.Run(EmbeddedFirmware.LoadImage);
            }
            else if (_imageChoice == "manifest")
            {
                if (string.IsNullOrWhiteSpace(_updateSource))
                {
                    _lblImage.ForeColor = UiTheme.Warn;
                    _lblImage.Text = T("flash.imageSourceMissing");
                    AddDetails($"FLASH image: source is empty ({T("flash.imageSourceMissing")})");
                    return;
                }

                _image = await FlashImageLoader.LoadFromSourceAsync(_updateSource, _agentVersion, CancellationToken.None, AddDetails);
            }
        }
        catch (FlasherException ex)
        {
            _lblImage.ForeColor = UiTheme.Bad;
            _lblImage.Text = T("flash.imageError");
            AddDetails($"FLASH image invalid: code={ex.Code} msg={ex.Message}");
        }
        catch (Exception ex)
        {
            _lblImage.ForeColor = UiTheme.Bad;
            _lblImage.Text = T("flash.imageError");
            AddDetails($"FLASH image error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _imageLoading = false;
            if (!IsDisposed)
            {
                if (_image != null)
                {
                    _lblImage.ForeColor = UiTheme.Muted;
                    _lblImage.Text = T("flash.imageInfo", _image.Version, _image.MergedBytes.LongLength);
                    AddDetails($"FLASH image ok: version={_image.Version} size={_image.MergedBytes.LongLength} sha256={EmbeddedFirmware.BuiltInFullSha256[..16]}… source={_imageChoice}");
                }

                UpdateButtons();
            }
        }
    }

    private void PickImageFile()
    {
        using var dialog = new OpenFileDialog
        {
            Title = T("flash.imageFileDialogTitle"),
            Filter = T("flash.imageFileDialogFilter"),
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            // Revert the radio to the previous choice without triggering another load.
            _suppressEvents = true;
            _rbBuiltIn.Checked = _imageChoice == "builtin";
            _rbManifest.Checked = _imageChoice == "manifest";
            _rbFile.Checked = false;
            _suppressEvents = false;
            return;
        }

        _imageChoice = "file";
        ResetResultState();
        _imageLoading = true;
        _image = null;
        _lblImage.ForeColor = UiTheme.Muted;
        _lblImage.Text = T("flash.imageLoading");
        UpdateButtons();
        try
        {
            _image = FlashImageLoader.LoadFromFile(dialog.FileName);
            _lblImage.ForeColor = UiTheme.Muted;
            _lblImage.Text = T("flash.imageInfo", _image.Version, _image.MergedBytes.LongLength);
            AddDetails($"FLASH image ok: version={_image.Version} size={_image.MergedBytes.LongLength} source={dialog.FileName}");
        }
        catch (FlasherException ex)
        {
            _lblImage.ForeColor = UiTheme.Bad;
            _lblImage.Text = T("flash.imageError");
            AddDetails($"FLASH image invalid: code={ex.Code} msg={ex.Message}");
        }
        catch (Exception ex)
        {
            _lblImage.ForeColor = UiTheme.Bad;
            _lblImage.Text = T("flash.imageError");
            AddDetails($"FLASH image error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _imageLoading = false;
            UpdateButtons();
        }
    }

    // ------------------------------------------------------------------ flashing

    private async Task StartFlashAsync()
    {
        if (_busy || _imageLoading || _image == null)
        {
            return;
        }

        var romPort = SelectedRomPort();
        if (romPort == null)
        {
            await ScanPortsAsync(force: true);
            return;
        }

        if (FlashPortSelector.IsActiveDongle(_selection.RomPorts.Concat(_selection.DonglePorts).ToList(), romPort))
        {
            // Defensive: an active dongle (303A:82A0) is never a flash target.
            AddDetails($"FLASH refused: {romPort} is an active dongle");
            return;
        }

        // v0.3.3: real flash — make sure no PC action/countdown/update is running right now and take
        // the service-side flash lock (power actions and OTA are refused while it is held). In mock/demo mode
        // there is no service and no PC action, so this block is skipped.
        if (!_mockFlash && !await TryAcquireFlashLockAsync())
        {
            return;
        }

        ResetResultState();
        _busy = true;
        _flashCts = new CancellationTokenSource();
        _btnStart.Enabled = false;
        _btnCancel.Enabled = true;
        _btnClose.Enabled = false;
        _bar.Style = ProgressBarStyle.Marquee;
        _bar.MarqueeAnimationSpeed = 30;
        _lblStage.Text = T("flash.stage.preparing");
        _lblStage.ForeColor = UiTheme.Text;
        _lblResult.Visible = false;
        HidePairing();
        _log.Info($"FLASH wizard start mode={_mode} port={romPort} image={_image.Version} size={_image.MergedBytes.LongLength} mock={_mockFlash}");
        AddDetails($"FLASH start mode={_mode} port={romPort} image={_image.Version} size={_image.MergedBytes.LongLength} mock={_mockFlash}");

        var runEnv = CreateEnv(forRun: true);
        Func<CancellationToken, Task<FwHelloResult?>>? serviceProbe = null;
        if (!_mockFlash)
        {
            serviceProbe = async ct =>
            {
                try
                {
                    var response = await _pipe.GetStatusAsync(ct).ConfigureAwait(false);
                    var status = response?.Status;
                    if (response?.Ok == true && status?.Connection?.Connected == true && !string.IsNullOrEmpty(status.Dongle?.Firmware))
                    {
                        return new FwHelloResult(status.Dongle!.Firmware!, status.Dongle.Ota == true, status.Connection.Port, FromService: true);
                    }
                }
                catch
                {
                    // best effort: the direct HELLO probe is tried first
                }

                return null;
            };
        }

        var timings = new FlashBoardTimings();
        var flasherTimings = _mockFlash
            ? new FlasherTimings { SyncAttempts = 3, SyncPerAttemptMs = 60, FlashDataTimeoutMs = 80, FlashDataAttempts = 3, CommandTimeoutMs = 400 }
            : null;
        // v0.5.2 (review m2): the service/flasher log goes to the wizard's "Details" box AND the key lines
        // are persisted to the tray log (see AddServiceLog) — the "Details" box itself is not written to disk.
        var service = new FlashBoardService(runEnv, timings, AddServiceLog, serviceProbe, flasherTimings);
        var lastUi = 0L;
        var lastStage = FlashUiStage.Preparing;
        var ui = new Progress<FlashUiProgress>(p => OnProgress(p, ref lastStage, ref lastUi));

        FlashBoardResult result;
        try
        {
            result = await service.RunAsync(_mode, _image, romPort, p => ((IProgress<FlashUiProgress>)ui).Report(p), _flashCts.Token);
        }
        catch (Exception ex)
        {
            _log.Warn($"FLASH wizard error: {ex.GetType().Name}: {ex.Message}");
            AddDetails($"FLASH UI error: {ex.GetType().Name}: {ex.Message}");
            result = new FlashBoardResult { Ok = false, ErrorCode = FlasherErrorCode.Unknown, Detail = ex.Message, FailedStage = "ui", Mode = _mode, Version = _image.Version };
        }
        finally
        {
            if (_flashLockHeld)
            {
                await ReleaseFlashLockAsync();
            }

            _busy = false;
            _flashCts?.Dispose();
            _flashCts = null;
            _btnClose.Enabled = true;
            _btnCancel.Enabled = false;
            _btnCancel.Text = T("flash.btnCancel");
            _scanEnv = CreateEnv(forRun: false);
        }

        ApplyResult(result);
    }

    /// <summary>
    /// v0.3.3: before a real flash, re-check the live status (an action may have been scheduled while
    /// the wizard was open) and take the service-side flash lock. Returns false when the flash must not start
    /// (PC action in progress / PC off / OTA in progress); the reason is shown in the wizard and logged.
    /// A service without the flashBusy command (older build) or an unavailable pipe does not block the flash:
    /// there is then no service to run PC actions/OTA anyway (or it is the old service with no flash lock).
    /// </summary>
    private async Task<bool> TryAcquireFlashLockAsync()
    {
        try
        {
            var statusResp = await _pipe.GetStatusAsync().ConfigureAwait(true);
            var status = statusResp?.Status;
            if (statusResp?.Ok == true && status?.Agent != null &&
                (status.Agent.ActionInProgress || status.Agent.PcOn == false))
            {
                ShowBlocked(
                    T("flash.err.pc_busy"),
                    $"FLASH refused: PC action in progress or PC off (actionInProgress={status.Agent.ActionInProgress}, pcOn={status.Agent.PcOn})");
                return false;
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"FLASH pre-start status check failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            var resp = await _pipe.SetFlashBusyAsync(true).ConfigureAwait(true);
            if (resp?.Ok == true)
            {
                _flashLockHeld = true;
                AddDetails("FLASH service lock: held (power actions and OTA are blocked while flashing)");
                return true;
            }

            var detail = resp?.Detail ?? "-";
            if (string.Equals(detail, "power_action", StringComparison.OrdinalIgnoreCase))
            {
                ShowBlocked(T("flash.err.pc_busy"), "FLASH refused: service reports a PC action in progress (flash lock not acquired)");
                return false;
            }

            if (string.Equals(resp?.Error, "ota_busy", StringComparison.OrdinalIgnoreCase))
            {
                ShowBlocked(T("flash.err.ota_busy"), "FLASH refused: service reports an OTA in progress (flash lock not acquired)");
                return false;
            }

            // No flashBusy command (older service) or no reply: no service-side lock is possible; the flash
            // itself is unaffected and there is no 0.3.3 service to run a power action/OTA concurrently.
            _log.Warn($"FLASH service lock unavailable ({resp?.Error ?? "no response"}/{detail}); continuing without it");
            AddDetails($"FLASH service lock: unavailable ({resp?.Error ?? "no response"}/{detail}) — continuing without it");
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"FLASH service lock request failed: {ex.GetType().Name}: {ex.Message}");
            AddDetails("FLASH service lock: request failed — continuing without it");
            return true;
        }
    }

    private void ShowBlocked(string text, string logLine)
    {
        ResetResultState();
        _lblStage.Text = T("flash.stage.failed");
        _lblStage.ForeColor = UiTheme.Warn;
        _lblResult.Visible = true;
        _lblResult.ForeColor = UiTheme.Warn;
        _lblResult.Text = text;
        _resultShown = true;
        _lastResult = null;
        _log.Warn(logLine);
        AddDetails(logLine);
        UpdateButtons();
    }

    private async Task ReleaseFlashLockAsync()
    {
        _flashLockHeld = false;
        try
        {
            var resp = await _pipe.SetFlashBusyAsync(false).ConfigureAwait(true);
            AddDetails($"FLASH service lock: released ok={resp?.Ok == true}");
            _log.Info($"FLASH service lock released ok={resp?.Ok == true}");
        }
        catch (Exception ex)
        {
            _log.Warn($"FLASH service lock release failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnProgress(FlashUiProgress p, ref FlashUiStage lastStage, ref long lastUi)
    {
        if (IsDisposed || _flashCts == null)
        {
            return;
        }

        var now = Environment.TickCount64;
        var stageChanged = p.Stage != lastStage;
        if (!stageChanged && p.Stage is FlashUiStage.Writing or FlashUiStage.Verifying && now - lastUi < 90)
        {
            return;
        }

        lastStage = p.Stage;
        lastUi = now;
        switch (p.Stage)
        {
            case FlashUiStage.Erasing:
                _bar.Style = ProgressBarStyle.Marquee;
                _bar.MarqueeAnimationSpeed = 30;
                _lblStage.Text = T("flash.stage.erasing");
                _btnCancel.Enabled = false; // erase cannot be interrupted cleanly
                break;
            case FlashUiStage.Writing:
                _bar.Style = ProgressBarStyle.Continuous;
                _bar.Value = Math.Clamp(p.Percent, 0, 100);
                _lblStage.Text = T("flash.stage.writing", Math.Clamp(p.Percent, 0, 100), p.BytesDone, p.BytesTotal);
                _btnCancel.Enabled = true;
                break;
            case FlashUiStage.Verifying:
                _bar.Style = ProgressBarStyle.Continuous;
                _bar.Value = 100;
                _lblStage.Text = T("flash.stage.verifying");
                _btnCancel.Enabled = false;
                break;
            case FlashUiStage.Preparing:
                _lblStage.Text = T("flash.stage.preparing");
                _btnCancel.Enabled = true;
                break;
            case FlashUiStage.Resetting:
                _bar.Style = ProgressBarStyle.Continuous;
                _bar.Value = 100;
                _lblStage.Text = T("flash.stage.resetting");
                _btnCancel.Enabled = false;
                break;
            case FlashUiStage.WaitingForBoard:
                _lblStage.Text = T("flash.stage.waiting");
                _btnCancel.Enabled = false;
                break;
            case FlashUiStage.CheckingVersion:
                _lblStage.Text = T("flash.stage.checking");
                _btnCancel.Enabled = false;
                break;
            case FlashUiStage.Done:
                _bar.Style = ProgressBarStyle.Continuous;
                _bar.Value = 100;
                _lblStage.Text = T("flash.stage.done");
                break;
            case FlashUiStage.Cancelled:
                _lblStage.Text = T("flash.stage.cancelled");
                break;
            case FlashUiStage.Failed:
                _lblStage.Text = T("flash.stage.failed");
                break;
        }
    }

    private void CancelFlash()
    {
        if (!_busy || _flashCts == null)
        {
            return;
        }

        _flashCts.Cancel();
        _btnCancel.Enabled = false;
        _btnCancel.Text = T("flash.stage.cancelled");
        AddDetails("FLASH cancel requested by user");
    }

    private void ApplyResult(FlashBoardResult result)
    {
        _lastResult = result;
        _resultShown = true;
        _busy = false;
        _bar.Style = ProgressBarStyle.Continuous;
        _lblResult.Visible = true;
        HidePairing();

        if (result.Ok)
        {
            _mockBoardFlashed = _mockFlash;
            // Re-scan with a fresh environment: after the flash the ROM port is gone and the board is now an
            // active dongle (new 303A:82A0). Without this the scan environment created before the run still
            // reported "Board found: COM15. Ready to flash." on the success screen.
            _scanEnv = CreateEnv(forRun: false);
            _bar.Value = 100;
            _lblStage.Text = T("flash.stage.done");
            _lblStage.ForeColor = UiTheme.Good;
            _lblResult.ForeColor = UiTheme.Good;
            _lblResult.Text = result.Mode == FlashMode.NewBoard ? T("flash.resultNew", result.Version) : T("flash.resultRecovery", result.Version);
            if (result.Mode == FlashMode.NewBoard)
            {
                ShowPairing(showQr: true, rePairNote: false);
            }
            else
            {
                _btnShowQr.Visible = true;
            }

            AddDetails($"FLASH result ok=true mode={result.Mode} version={result.Version} port={result.DonglePort} chip={result.Chip?.ChipName} mac={result.Chip?.Mac} bytes={result.Flash?.BytesWritten} time={result.Flash?.Duration.TotalSeconds:F1}s speed={(result.Flash?.BytesPerSecond / 1024 ?? 0):F1}KiB/s hello_fw={result.Hello?.Firmware} ota={(result.Hello?.Ota == true ? 1 : 0)}");
        }
        else if (result.Cancelled)
        {
            _lblStage.Text = T("flash.stage.cancelled");
            _lblStage.ForeColor = UiTheme.Warn;
            _lblResult.ForeColor = UiTheme.Warn;
            _lblResult.Text = T("flash.err.cancelled");
            _btnStart.Text = T("flash.btnRetry");
            AddDetails("FLASH result cancelled=true (board may stay in bootloader mode; pairing data untouched)");
        }
        else
        {
            _lblStage.Text = T("flash.stage.failed");
            _lblStage.ForeColor = UiTheme.Bad;
            _lblResult.ForeColor = UiTheme.Bad;
            _lblResult.Text = ErrorText(result);
            _btnStart.Text = T("flash.btnRetry");
            var failedLine = $"FLASH result ok=false stage={result.FailedStage} code={result.ErrorCode?.ToString() ?? "-"} romStatus={(result.RomStatus.HasValue ? "0x" + result.RomStatus.Value.ToString("X4") : "-")} detail={result.Detail}";
            AddDetails(failedLine);
            _log.Warn(failedLine);
        }

        _log.Info($"FLASH wizard finished ok={result.Ok} cancelled={result.Cancelled} mode={result.Mode} version={result.Version} stage={result.FailedStage ?? "-"} code={result.ErrorCode?.ToString() ?? "-"} detail={result.Detail ?? "-"}");
        UpdateButtons();
        if (_scanTimer.Enabled)
        {
            _ = ScanPortsAsync(force: true);
        }
    }

    private string ErrorText(FlashBoardResult result)
    {
        if (result.ErrorCode is FlasherErrorCode code)
        {
            var key = code switch
            {
                FlasherErrorCode.PortBusy => "flash.err.port_busy",
                FlasherErrorCode.PortNotFound or FlasherErrorCode.PortOpenFailed or FlasherErrorCode.SyncFailed or FlasherErrorCode.AlreadyInBootloader => "flash.err.no_board",
                FlasherErrorCode.WrongChip or FlasherErrorCode.SecurityUnsupported or FlasherErrorCode.StubDetected => "flash.err.wrong_device",
                FlasherErrorCode.Md5Mismatch => "flash.err.verify",
                FlasherErrorCode.ImageInvalid or FlasherErrorCode.ImageIntegrityMismatch or FlasherErrorCode.SegmentValidationFailed => "flash.err.image",
                FlasherErrorCode.Cancelled => "flash.err.cancelled",
                FlasherErrorCode.TransportLost or FlasherErrorCode.Timeout or FlasherErrorCode.FlashDataFailed or FlasherErrorCode.FlashEraseFailed or FlasherErrorCode.FlashWriteTimeout or FlasherErrorCode.CommandFailed or FlasherErrorCode.ProtocolError or FlasherErrorCode.Argument => "flash.err.write",
                _ => "flash.err.generic",
            };
            return T(key);
        }

        if (result.NoDongle)
        {
            return T("flash.err.no_dongle");
        }

        if (result.VersionMismatch)
        {
            return T("flash.err.version_mismatch");
        }

        return T("flash.err.generic");
    }

    // ------------------------------------------------------------------ pairing QR

    private void ShowPairing(bool showQr, bool rePairNote)
    {
        if (showQr && _picQr.Image == null)
        {
            try
            {
                using var ms = new MemoryStream(EmbeddedFirmware.PairingQrPng);
                _picQr.Image = Image.FromStream(ms);
            }
            catch (Exception ex)
            {
                _log.Warn($"FLASH pairing QR load failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        _picQr.Visible = showQr;
        _lblPairingCode.Visible = showQr;
        _lblPairingHint.Visible = showQr;
        _lblPairingCode.Text = T("flash.pairingCode", EmbeddedFirmware.PairingCode);
        _lblPairingHint.Text = T("flash.pairingHint") + "\n" + T("flash.pairingRePair");
        _lblPairingRePair.Visible = false;
        _btnShowQr.Visible = false;
        _qrVisible = showQr;
        AddDetails($"FLASH pairing: payload={EmbeddedFirmware.PairingPayload} code={EmbeddedFirmware.PairingCode} window={EmbeddedFirmware.PairingWindowMinutes}min");
    }

    private void ToggleRecoveryQr()
    {
        _btnShowQr.Visible = false;
        ShowPairing(showQr: true, rePairNote: true);
        if (_mode == FlashMode.Recovery)
        {
            _lblPairingHint.Text = T("flash.pairingHint");
            _lblPairingRePair.Visible = true;
        }
    }

    private void HidePairing()
    {
        _picQr.Visible = false;
        _lblPairingCode.Visible = false;
        _lblPairingHint.Visible = false;
        _lblPairingRePair.Visible = false;
        _btnShowQr.Visible = false;
        _qrVisible = false;
    }

    // ------------------------------------------------------------------ misc

    private void ResetResultState()
    {
        if (_busy)
        {
            return;
        }

        _resultShown = false;
        _lastResult = null;
        _lblResult.Visible = false;
        _lblResult.Text = string.Empty;
        _btnStart.Text = T("flash.btnStart");
        _lblStage.Text = string.Empty;
        _lblStage.ForeColor = UiTheme.Text;
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Value = 0;
        HidePairing();
    }

    private void UpdateButtons()
    {
        if (IsDisposed)
        {
            return;
        }

        var romPort = SelectedRomPort();
        var canStart = !_busy && !_imageLoading && _image != null && romPort != null && !(_resultShown && _lastResult?.Ok == true);
        _btnStart.Enabled = canStart;
        _btnRefresh.Enabled = !_busy;
        _rbNew.Enabled = !_busy;
        _rbRecovery.Enabled = !_busy;
        _rbBuiltIn.Enabled = !_busy;
        _rbManifest.Enabled = !_busy && !string.IsNullOrWhiteSpace(_updateSource);
        _rbFile.Enabled = !_busy;
        _btnCancel.Enabled = _busy && _flashCts != null && _btnCancel.Enabled;
    }

    /// <summary>
    /// v0.5.2 (review m2): the wizard's "Details" box is not persisted — route the IMPORTANT flash
    /// diagnostics to the persistent tray log (tray.log) as well, so a field failure leaves evidence. Moderate:
    /// only auto-catch/failure/result lines are persisted; per-block progress stays in "Details" only.
    /// Called from the flash worker thread: AddDetails marshals to the UI, the logger is thread-safe.
    /// </summary>
    private void AddServiceLog(string line)
    {
        AddDetails(line);
        if (!FlashLogPolicy.ShouldPersist(line))
        {
            return;
        }

        if (FlashLogPolicy.IsWarning(line))
        {
            _log.Warn(line);
        }
        else
        {
            _log.Info(line);
        }
    }

    private void AddDetails(string line)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(() => AddDetails(line));
            }
            catch
            {
                // form is closing
            }

            return;
        }

        var text = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + line;
        if (_txtDetails.Text == T("flash.detailsEmpty"))
        {
            _txtDetails.Text = text;
        }
        else
        {
            _txtDetails.AppendText(Environment.NewLine + text);
        }

        _txtDetails.SelectionStart = _txtDetails.TextLength;
        _txtDetails.ScrollToCaret();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            CancelFlash();
            return;
        }

        _scanTimer.Stop();
        _scanTimer.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _scanTimer.Stop();
            _scanTimer.Dispose();
            _picQr?.Image?.Dispose();
        }

        base.Dispose(disposing);
    }
}
