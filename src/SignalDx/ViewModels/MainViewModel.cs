using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SignalDx.Audio;
using SignalDx.Band;
using SignalDx.Cat;
using SignalDx.Controls;
using SignalDx.Dsp;
using SignalDx.Ft8;
using SignalDx.Geo;
using SignalDx.Logging;
using SignalDx.Models;
using SignalDx.Services;
using SignalDx.Wspr;

namespace SignalDx.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    readonly SettingsStore _settingsStore = new();
    readonly QsoLogStore _logStore = new();
    readonly WorkedCallStore _workedCalls = new();
    readonly WantedStore _wanted = new();
    readonly AudioCaptureService _capture = new();
    readonly AudioPlaybackService _playback = new();
    readonly CallAlertService _callAlert = new("call-alert.wav");
    readonly CallAlertService _wantedAlert = new("wanted-alert.wav");
    readonly Dictionary<string, DateTime> _wantedAlertedUtc = new(StringComparer.OrdinalIgnoreCase);
    string _newWantedValue = "";
    int _selectedWantedKindIndex;
    readonly SpectrumAnalyzer _spectrum = new(4096);
    readonly SlotTiming _timing = new();
    readonly JtdxDecoderService _jtdx = new();
    readonly WsprdDecoderService _wsprd = new();
    readonly AutoSequencer _seq = new();
    readonly TxWatchdog _txWatchdog = new();
    int _watchdogUtcMinute = -1;
    int _watchdogUtcSecond = -1;
    string _lastWatchdogTxMessage = "";
    string _watchdogLabel = "";
    bool _watchdogLabelVisible;
    bool _watchdogTripped;
    readonly DxFoxQueue _fox = new();
    /// <summary>Hound calling frequency (1000–4000 Hz), restored after the QSY to the Fox.</summary>
    int _houndCallHz = 1500;
    int _jtdxDecodeSeq;
    bool _logPromptOpen;
    readonly CatService _cat = new();
    readonly ExternalLogRouter _external = new();
    readonly QrzLookupClient _qrzLookup = new();
    readonly UpdateCheckService _updater = new();
    ReleaseUpdateInfo? _availableUpdate;
    bool _updateAvailable;
    bool _isCheckingForUpdates;
    bool _isDownloadingUpdate;
    double _updateDownloadProgress;
    string _updateStatusText = $"Current version {AppInfo.Version}";
    string _updateBadgeText = "";
    string _updateReleaseNotes = "";
    CancellationTokenSource? _updateCts;
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly DispatcherTimer _spectrumTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    readonly DispatcherTimer _heartbeat = new() { Interval = TimeSpan.FromSeconds(15) };
    readonly DispatcherTimer _settingsPersistTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly DispatcherTimer _dialPushTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly DispatcherTimer _statusHoldTimer = new();
    static readonly TimeSpan StatusHoldTime = TimeSpan.FromSeconds(8);
    string? _pendingStatus;
    DateTime _statusShownUtc = DateTime.MinValue;
    bool _dialFromProgram;

    StationSettings _settings;
    string _dxCall = "";
    string _dxGrid = "";
    string _report = "-10";
    string _status = "Ready";
    string _catStatus = "CAT off";
    string _rigFreqText = "—";
    string _rigModeText = "—";
    string _rigPttText = "RX";
    string _rigInfoText = "";
    string _alcText = "ALC —";
    string _rfPowerText = "RF —";
    string _rxLevelText = "IN —";
    string _qrzInfoText = "";
    string _utcClockText = "00:00:00";
    string _currentFreqText = "—";
    string _freeText = "";
    string _newCustomMacroLabel = "CQ DX";
    string _newCustomMacroTemplate = "CQ DX {mycall} {mygrid}";
    string _slotLabel = "00:00";
    string _phaseLabel = "Idle";
    double _slotProgress;
    double _alcLevel;
    double _rxLevelNorm;
    bool _isTransmitting;
    bool _isTuning;
    bool _disposed;
    CancellationTokenSource? _tuneCts;
    bool _rigPtt;
    int _qrzLookupSeq;
    DecodeHit? _selectedActivityDecode;
    DecodeHit? _selectedRxDecode;
    WaterfallControl? _waterfall;
    /// <summary>While a waterfall bar is sliding, skip the receive-list rebuild so the marker can track the pointer.</summary>
    bool _deferHzSideEffects;
    DateTime? _qsoStartUtc;
    /// <summary>True after the log dialog was offered for the current QSO (either side's first 73).</summary>
    bool _qsoLogPrompted;
    /// <summary>True after this station has transmitted 73 or RR73. Their reply must not start another farewell.</summary>
    bool _signedOff;
    /// <summary>After Clear on RX Frequency, do not refill from Band Activity history.</summary>
    bool _rxHistorySuppressed;
    /// <summary>When true, every TX period sends CQ until a real grid reply arrives (or user picks a station).</summary>
    bool _holdCq;
    /// <summary>When true, operator manually picked a custom/free-text macro and AutoSequence must not overwrite FreeText.</summary>
    bool _manualTxOverride;
    /// <summary>
    /// Auto-seq: wait for decode of the prior period before keying this slot,
    /// so a returned call advances the macro before we TX (instead of sending the old one).
    /// </summary>
    bool _deferTxUntilDecode;
    /// <summary>JTDX/WSJT-X “Tx next” — force TX on the next WSPR 2-minute slot once.</summary>
    bool _wsprTxNextArmed;
    /// <summary>Pre-scheduled TX for the upcoming WSPR slot (from Tx % random draw).</summary>
    bool _wsprScheduleThisSlot;
    string _wsprScheduleText = "";
    /// <summary>True while we are pushing DATA-U / digi mode back to the radio.</summary>
    bool _forcingDigiMode;
    DateTime _lastDigiModeForceUtc = DateTime.MinValue;
    DateTime _cqSessionUtc;
    float[]? _txAudioCache;
    string? _txAudioCacheKey;
    int _selectedHamlibModelIndex;
    string _hamlibModelFilter = "";
    string _hamlibModelCountText = "";
    List<HamlibModel> _hamlibModels = [];

    public MainViewModel()
    {
        _settings = _settingsStore.Load();
        if (string.IsNullOrWhiteSpace(_settings.AdifPath))
            _settings.AdifPath = AdifExporter.DefaultPath;
        _settings.MyCall = (_settings.MyCall ?? "").Trim().ToUpperInvariant();
        _settings.MyGrid = (_settings.MyGrid ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(_settings.CqTemplate))
            _settings.CqTemplate = "CQ {mycall} {mygrid}";
        _settings.DxExpeditionMode = DxExpedition.Normalize(_settings.DxExpeditionMode);
        _settings.FoxStreamCount = DxExpedition.ClampFoxStreams(
            _settings.FoxStreamCount <= 0 ? DxExpedition.MaxFoxStreams : _settings.FoxStreamCount);
        // null = first run → seed directed CQ macros; empty list = user cleared them.
        _settings.CustomMacros ??= Ft8MessageBuilder.DefaultCustomMacros
            .Select(m => new CustomMacroEntry { Label = m.Label, Template = m.Template })
            .ToList();
        // Older settings.json omitted Wanted* → deserialized as false; turn alerts on once.
        if (!_settings.WantedFeatureInitialized)
        {
            _settings.WantedAlertEnabled = true;
            _settings.WantedAlertCqOnly = true;
            _settings.WantedFeatureInitialized = true;
            _settingsStore.Save(_settings);
        }
        InitializeAndRestoreAudioHzMemory();
        // Never launch with TX armed — Enable TX is session-only (not restored from disk).
        _settings.EnableTx = false;
        _settings.TxWatchdogMinutes = TxWatchdog.ClampMinutes(_settings.TxWatchdogMinutes);
        _txWatchdog.SetTimeoutMinutes(_settings.TxWatchdogMinutes);
        RefreshWatchdogUi();
        PreferJtdxIfAvailable();

        foreach (var e in _logStore.Entries)
            Log.Add(e);
        // Seed / refresh the running worked-calls text file from the QSO log.
        _workedCalls.MergeFromLog(_logStore.Entries);

        RebuildMacroList();
        ReloadWantedList();
        ReloadBlockedList();

        InputDevices = new ObservableCollection<string>();
        OutputDevices = new ObservableCollection<string>();
        ReloadAudioDeviceLists(save: false);
        ComPorts = new ObservableCollection<string>();
        CatBackends = new ObservableCollection<string>(Enum.GetNames<CatBackend>());
        HamlibModes = new ObservableCollection<string>([
            "DATA-U", "PKTUSB", "DIGU", "USB-D", "USB", "LSB", "PKTLSB", "DATA-L", "FM", "AM", "CW"
        ]);
        // This app always drives digi USB-DATA — never keep plain USB/LSB as the preferred CAT mode.
        if (!LooksDigiMode(_settings.HamlibMode))
            _settings.HamlibMode = "DATA-U";
        WaterfallPalettes = new ObservableCollection<string>(WaterfallPalette.Names);
        UiThemes = new ObservableCollection<string>([ThemeService.Dark, ThemeService.Light]);
        _settings.UiTheme = ThemeService.Normalize(_settings.UiTheme);
        RefreshPorts();
        ReloadHamlibModels(forceRefresh: false);
        RebuildBandPresetList();

        StartMonitorCommand = new RelayCommand(StartMonitor);
        StopMonitorCommand = new RelayCommand(StopMonitor);
        EnableTxCommand = new RelayCommand(() => EnableTx = !EnableTx);
        ToggleAutoReplyCommand = new RelayCommand(() =>
        {
            AutoSequence = !AutoSequence;
            SaveSettingsNow();
            Status = AutoSequence
                ? "Auto reply ON"
                : "Auto reply OFF — macros stay until you pick them";
        });
        ToggleDxHoundCommand = new RelayCommand(() =>
            SetDxExpeditionMode(IsDxHoundMode ? DxExpedition.None : DxExpedition.Hound));
        ToggleDxFoxCommand = new RelayCommand(() =>
            SetDxExpeditionMode(IsDxFoxMode ? DxExpedition.None : DxExpedition.Fox));
        LogQsoCommand = new RelayCommand(() => _ = LogSelectedQsoAsync(), CanLogManualQso);
        ClearActivityCommand = new RelayCommand(() =>
        {
            SelectedActivityDecode = null;
            Activity.Clear();
            // Leave RX Frequency alone. Suppress the history rebuild so the next
            // decode does not refill that pane from the now-empty Band Activity list.
            _rxHistorySuppressed = true;
        });
        ClearRxActivityCommand = new RelayCommand(() =>
        {
            SelectedRxDecode = null;
            RxActivity.Clear();
            _rxHistorySuppressed = true;
            DxCall = "";
            DxGrid = "";
            if (!_holdCq)
            {
                _seq.Reset();
                _deferTxUntilDecode = false;
                PhaseLabel = "Idle";
                FreeText = "";
                InvalidateTxAudioCache();
            }
            RxHz = TxHz;
        });
        SendMacroCommand = new RelayCommand(p => SendMacro(p as MacroDisplayItem), _ => !IsTransmitting);
        HaltTxCommand = new RelayCommand(() => _ = HaltTxAsync(), () => IsTransmitting || IsTuning);
        TuneCommand = new RelayCommand(() => _ = ToggleTuneAsync(), () => !IsTransmitting || IsTuning);
        SaveSettingsCommand = new RelayCommand(() => _ = SaveSettingsAsync());
        OpenSettingsCommand = new RelayCommand(OpenSettings);
        ConnectCatCommand = new RelayCommand(() => _ = ConnectCatAsync());
        DisconnectCatCommand = new RelayCommand(() => _ = DisconnectCatAsync());
        ExportAdifCommand = new RelayCommand(ExportAdif);
        ExportSelectedAdifCommand = new RelayCommand(() => ExportSelected(asAdif: true));
        ExportSelectedTxtCommand = new RelayCommand(() => ExportSelected(asAdif: false));
        BrowseAdifPathCommand = new RelayCommand(BrowseAdifPath);
        BrowseExportFolderCommand = new RelayCommand(BrowseExportFolder);
        OpenExportFolderCommand = new RelayCommand(OpenExportFolder);
        BackupSettingsCommand = new RelayCommand(BackupSettings);
        RestoreSettingsCommand = new RelayCommand(RestoreSettings);
        WsprTxNextCommand = new RelayCommand(ArmWsprTxNext, () => IsWsprMode && !IsTransmitting);
        ResetSeqCommand = new RelayCommand(() =>
        {
            _holdCq = false;
            _signedOff = false;
            _seq.Reset();
            PhaseLabel = "Idle";
        });
        ResetTxMacrosCommand = new RelayCommand(ResetTxMacros);
        AddCustomMacroCommand = new RelayCommand(AddCustomMacro);
        RemoveCustomMacroCommand = new RelayCommand(p => RemoveCustomMacro(p as MacroDisplayItem));
        ApplyManualDxCommand = new RelayCommand(ApplyManualDxCall);
        AddWantedCommand = new RelayCommand(AddWantedItem, () => !string.IsNullOrWhiteSpace(NewWantedValue));
        RemoveWantedCommand = new RelayCommand(p => RemoveWantedItem(p as WantedEntry));
        AddBlockedCommand = new RelayCommand(() => AddBlockedCall(NewBlockedValue), () => !string.IsNullOrWhiteSpace(NewBlockedValue));
        RemoveBlockedCommand = new RelayCommand(p => RemoveBlockedCall(p as string));
        BlockDecodeCallCommand = new RelayCommand(p => AddBlockedCall((p as DecodeHit)?.DxCall));
        RefreshPortsCommand = new RelayCommand(RefreshPorts);
        RefreshAudioDevicesCommand = new RelayCommand(() =>
        {
            ReloadAudioDeviceLists(save: false);
            RestoreAudioDeviceSelectionUi();
        });
        RefreshHamlibModelsCommand = new RelayCommand(() => ReloadHamlibModels(forceRefresh: true));
        StartRigctldCommand = new RelayCommand(StartRigctld);
        StopRigctldCommand = new RelayCommand(() => _cat.StopRigctld());
        SetRigFreqCommand = new RelayCommand(() => _ = SetRigFreqAsync());
        SetRigModeCommand = new RelayCommand(() => _ = SetRigModeAsync());
        TogglePttCommand = new RelayCommand(() => _ = TogglePttAsync());
        RefreshRigCommand = new RelayCommand(() => _ = RefreshRigFromRadioAsync());
        FindRigctldCommand = new RelayCommand(FindRigctld);
        FindJtdxCommand = new RelayCommand(FindJtdx);
        OpenHowtoCommand = new RelayCommand(OpenHowtoGuide);
        OpenReadmeCommand = new RelayCommand(OpenReadme);
        OpenHowtoPdfDownloadCommand = new RelayCommand(() => OpenExternalUrl(AppInfo.HowtoPdfUrl));
        OpenCreatorWebsiteCommand = new RelayCommand(() => OpenExternalUrl(AppInfo.CreatorWebsiteUrl));
        OpenReleasesCommand = new RelayCommand(() => OpenExternalUrl(AppInfo.ReleasesUrl));
        CheckForUpdatesCommand = new RelayCommand(
            () => _ = CheckForUpdatesAsync(userInitiated: true),
            () => !IsCheckingForUpdates && !IsDownloadingUpdate);
        InstallUpdateCommand = new RelayCommand(
            () => _ = InstallUpdateAsync(),
            () => UpdateAvailable && !IsDownloadingUpdate);
        OpenAvailableReleaseCommand = new RelayCommand(
            () => OpenExternalUrl(_availableUpdate?.HtmlUrl ?? AppInfo.ReleasesUrl),
            () => UpdateAvailable);
        TestCallAlertCommand = new RelayCommand(() => _callAlert.Play(CallAlertSoundPath, bypassCooldown: true));
        BrowseCallAlertSoundCommand = new RelayCommand(BrowseCallAlertSound);
        ClearCallAlertSoundCommand = new RelayCommand(() =>
        {
            CallAlertSoundPath = "";
            SaveSettingsNow();
            Status = "Call alert reset to built-in sound";
        });
        TestWantedAlertCommand = new RelayCommand(() => _wantedAlert.Play(WantedAlertSoundPath, bypassCooldown: true));
        BrowseWantedAlertSoundCommand = new RelayCommand(BrowseWantedAlertSound);
        ClearWantedAlertSoundCommand = new RelayCommand(() =>
        {
            WantedAlertSoundPath = "";
            SaveSettingsNow();
            Status = "Wanted alert reset to built-in sound";
        });
        LookupQrzCommand = new RelayCommand(
            () => LookupQrzInBrowser(),
            () => !string.IsNullOrWhiteSpace(ResolveQrzCall()));
        _cat.StatusChanged += s => Application.Current.Dispatcher.BeginInvoke(() => CatStatus = s);
        // Radio VFO is source of truth for Dial/Band — follow CAT frequency changes.
        _cat.FrequencyChanged += hz => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (!RigPtt)
                ApplyDialFromRadio(hz);
            else
                RigFreqText = $"{hz / 1_000_000d:0.000000} MHz";
        });
        _cat.SnapshotChanged += snap => Application.Current.Dispatcher.BeginInvoke(() => ApplySnapshot(snap));
        _external.StatusChanged += s => Application.Current.Dispatcher.BeginInvoke(() => Status = s);

        _timing.SetMode(Mode);
        _external.Configure(_settings);
        SyncWsprPowerFromSettings();
        if (IsWsprMode)
        {
            RefreshWsprFreeText();
            ScheduleNextWsprSlot(announce: false);
        }

        _clock.Tick += OnClock;
        _spectrumTimer.Tick += OnSpectrumTick;
        _heartbeat.Tick += (_, _) => _external.Heartbeat(_settings);
        _statusHoldTimer.Tick += (_, _) =>
        {
            if (_pendingStatus is { } pending) ShowStatus(pending);
        };
        _external.ReplyReceived += reply => RunOnUi(() => OnWsjtxReply(reply));
        _settingsPersistTimer.Tick += (_, _) =>
        {
            _settingsPersistTimer.Stop();
            SaveSettingsNow();
        };
        _dialPushTimer.Tick += (_, _) => OnDialPushTimer();
        _clock.Start();
        _spectrumTimer.Start();
        _heartbeat.Start();

        PhaseLabel = _seq.Phase.ToString();
        UtcClockText = DateTime.UtcNow.ToString("HH:mm:ss");
        RefreshCurrentFreqText();
        Raise(nameof(TxEven));
        Raise(nameof(AutoSequence));
        Raise(nameof(Mode));

        ApplyDriveToAlcMeter();
        Status = "Starting…";
    }

    /// <summary>Call after the main window is visible so CAT/audio cannot block first paint.</summary>
    public void StartAfterUiReady()
    {
        // Restore combo selection after the window binds ItemsSource (Clear during Monitor used to blank it).
        ReloadAudioDeviceLists(save: false);
        RestoreAudioDeviceSelectionUi();
        StartMonitor();
        RestoreAudioDeviceSelectionUi();
        if (_settings.CatBackend != CatBackend.None)
            _ = ConnectCatAsync();
        if (CheckForUpdatesOnStartup)
            _ = CheckForUpdatesAfterStartupDelayAsync();
        if (!_capture.IsRunning && !_cat.IsConnected)
            Status = "Set call/grid, connect CAT if used, start monitor, enable TX when ready.";
    }

    public void RestoreAudioDeviceSelectionUi()
    {
        Raise(nameof(SelectedInputDevice));
        Raise(nameof(SelectedOutputDevice));
        Raise(nameof(SelectedInputIndex));
        Raise(nameof(SelectedOutputIndex));
        // ComboBox often ignores the first raise right after ItemsSource changes — nudge again.
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Raise(nameof(SelectedInputDevice));
            Raise(nameof(SelectedOutputDevice));
        }, DispatcherPriority.Loaded);
    }

    public ObservableCollection<DecodeHit> Activity { get; } = [];
    public ObservableCollection<DecodeHit> RxActivity { get; } = [];
    public ObservableCollection<QsoEntry> Log { get; } = [];
    public ObservableCollection<MacroDisplayItem> Macros { get; } = [];
    public ObservableCollection<WantedEntry> WantedItems { get; } = [];
    public ObservableCollection<string> BlockedItems { get; } = [];
    public ObservableCollection<string> WantedKindChoices { get; } = ["Call", "State", "Country"];
    public ObservableCollection<string> InputDevices { get; }
    public ObservableCollection<string> OutputDevices { get; }
    public ObservableCollection<string> ComPorts { get; }
    public ObservableCollection<string> CatBackends { get; }
    public ObservableCollection<string> BandPresets { get; } = [];
    public ObservableCollection<string> Modes { get; } = ["FT8", "FT4", "WSPR2"];

    public bool IsWsprMode =>
        Mode.Equals("WSPR2", StringComparison.OrdinalIgnoreCase) ||
        Mode.Equals("WSPR", StringComparison.OrdinalIgnoreCase);

    public bool IsFtDigiMode => !IsWsprMode;

    public ObservableCollection<string> WsprPowerChoices { get; } = new(
        WsprEncoder.ValidPowerDbm.Select(WsprEncoder.FormatPowerLabel));

    public ObservableCollection<string> HamlibModelChoices { get; } = [];
    public ObservableCollection<string> HamlibModes { get; }
    public ObservableCollection<string> WaterfallPalettes { get; }
    public ObservableCollection<string> UiThemes { get; }

    public ICommand StartMonitorCommand { get; }
    public ICommand StopMonitorCommand { get; }
    public ICommand EnableTxCommand { get; }
    public ICommand ToggleAutoReplyCommand { get; }
    public ICommand ToggleDxHoundCommand { get; }
    public ICommand ToggleDxFoxCommand { get; }
    public ICommand LogQsoCommand { get; }
    public ICommand ClearActivityCommand { get; }
    public ICommand ClearRxActivityCommand { get; }
    public ICommand SendMacroCommand { get; }
    public ICommand HaltTxCommand { get; }
    public ICommand TuneCommand { get; }
    public ICommand SaveSettingsCommand { get; }

    bool _settingsSaveNeeded;
    /// <summary>True after a Settings edit until Save is clicked. Drives the Save button alert color.</summary>
    public bool SettingsSaveNeeded
    {
        get => _settingsSaveNeeded;
        private set => SetField(ref _settingsSaveNeeded, value);
    }

    public void NoteSettingsEdited() => SettingsSaveNeeded = true;

    public void SetSettingsSaveNeeded(bool needed) => SettingsSaveNeeded = needed;
    public ICommand OpenSettingsCommand { get; }
    public ICommand ConnectCatCommand { get; }
    public ICommand DisconnectCatCommand { get; }
    public ICommand ExportAdifCommand { get; }
    public ICommand ExportSelectedAdifCommand { get; }
    public ICommand ExportSelectedTxtCommand { get; }
    public ICommand BrowseAdifPathCommand { get; }
    public ICommand BrowseExportFolderCommand { get; }
    public ICommand OpenExportFolderCommand { get; }
    public ICommand BackupSettingsCommand { get; }
    public ICommand RestoreSettingsCommand { get; }
    public ICommand WsprTxNextCommand { get; }
    public ICommand ResetSeqCommand { get; }
    public ICommand ResetTxMacrosCommand { get; }
    public ICommand AddCustomMacroCommand { get; }
    public ICommand RemoveCustomMacroCommand { get; }
    public ICommand ApplyManualDxCommand { get; }
    public ICommand AddWantedCommand { get; }
    public ICommand RemoveWantedCommand { get; }
    public ICommand AddBlockedCommand { get; }
    public ICommand RemoveBlockedCommand { get; }
    public ICommand BlockDecodeCallCommand { get; }
    public ICommand RefreshPortsCommand { get; }
    public ICommand RefreshAudioDevicesCommand { get; }
    public ICommand RefreshHamlibModelsCommand { get; }
    public ICommand StartRigctldCommand { get; }
    public ICommand StopRigctldCommand { get; }
    public ICommand SetRigFreqCommand { get; }
    public ICommand SetRigModeCommand { get; }
    public ICommand LookupQrzCommand { get; }
    public ICommand TogglePttCommand { get; }
    public ICommand RefreshRigCommand { get; }
    public ICommand FindRigctldCommand { get; }
    public ICommand FindJtdxCommand { get; }
    public ICommand OpenHowtoCommand { get; }
    public ICommand OpenReadmeCommand { get; }
    public ICommand OpenHowtoPdfDownloadCommand { get; }
    public ICommand OpenCreatorWebsiteCommand { get; }
    public ICommand OpenReleasesCommand { get; }
    public ICommand CheckForUpdatesCommand { get; }
    public ICommand InstallUpdateCommand { get; }
    public ICommand OpenAvailableReleaseCommand { get; }
    public ICommand TestCallAlertCommand { get; }
    public ICommand BrowseCallAlertSoundCommand { get; }
    public ICommand ClearCallAlertSoundCommand { get; }
    public ICommand TestWantedAlertCommand { get; }
    public ICommand BrowseWantedAlertSoundCommand { get; }
    public ICommand ClearWantedAlertSoundCommand { get; }

    public string AboutProductName => AppInfo.ProductName;
    public string AboutCreator => AppInfo.CreatorName;
    public string AboutCreatorCall => AppInfo.CreatorCall;
    public string AboutCreatorEmail => AppInfo.CreatorEmail;
    public string AboutCreatorWebsite => AppInfo.CreatorWebsiteHost;
    public string AboutVersion => AppInfo.Version;
    public string AboutVersionDate => AppInfo.VersionDateDisplay;
    public string AboutDateCreated => AppInfo.DateCreatedDisplay;
    public string AboutTagline => AppInfo.Tagline;
    public string AboutAcknowledgments => AppInfo.Acknowledgments;

    public bool CheckForUpdatesOnStartup
    {
        get => _settings.CheckForUpdatesOnStartup;
        set
        {
            if (_settings.CheckForUpdatesOnStartup == value) return;
            _settings.CheckForUpdatesOnStartup = value;
            Raise();
            ScheduleSettingsPersist();
        }
    }

    public bool UpdateAvailable
    {
        get => _updateAvailable;
        private set
        {
            if (SetField(ref _updateAvailable, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set
        {
            if (SetField(ref _isCheckingForUpdates, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set
        {
            if (SetField(ref _isDownloadingUpdate, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public double UpdateDownloadProgress
    {
        get => _updateDownloadProgress;
        private set => SetField(ref _updateDownloadProgress, value);
    }

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetField(ref _updateStatusText, value);
    }

    public string UpdateBadgeText
    {
        get => _updateBadgeText;
        private set => SetField(ref _updateBadgeText, value);
    }

    public string UpdateReleaseNotes
    {
        get => _updateReleaseNotes;
        private set => SetField(ref _updateReleaseNotes, value);
    }

    public string MyCall
    {
        get => _settings.MyCall;
        set
        {
            _settings.MyCall = (value ?? "").Trim().ToUpperInvariant();
            Raise();
            RefreshMacroPreviews();
            if (IsWsprMode) RefreshWsprFreeText();
        }
    }

    public string MyGrid
    {
        get => _settings.MyGrid;
        set
        {
            _settings.MyGrid = value;
            Raise();
            RefreshMacroPreviews();
            if (IsWsprMode) RefreshWsprFreeText();
        }
    }

    public string Band
    {
        get => _settings.Band;
        set
        {
            bool bandChanged = !string.Equals(_settings.Band, value, StringComparison.OrdinalIgnoreCase);
            _settings.Band = value;
            Raise();
            if (bandChanged)
                ClearActivityPanesForDialChange();
        }
    }

    public string Mode
    {
        get => _settings.Mode;
        set
        {
            string previous = _settings.Mode;
            if (string.Equals(previous, value, StringComparison.OrdinalIgnoreCase))
                return;
            SwapAudioHzForModeSwitch(previous, value);
            _settings.Mode = value;
            _timing.SetMode(value);
            ApplyModeToWaterfall();
            Raise(nameof(WaterfallStartHz));
            if (IsWsprMode)
                EnterWsprMode();
            else if (IsWsprModeName(previous))
                LeaveWsprMode();
            Raise();
            Raise(nameof(IsWsprMode));
            Raise(nameof(IsFtDigiMode));
            if (DxExpedition.IsActive(_settings) &&
                !value.Equals("FT8", StringComparison.OrdinalIgnoreCase))
                SetDxExpeditionMode(DxExpedition.None, announce: false);
            Raise(nameof(TxHzToolTip));
            Raise(nameof(DecoderStatusText));
            if (IsWsprMode)
                ResetTxWatchdog();
            else
                RefreshWatchdogUi();
            CommandManager.InvalidateRequerySuggested();
            ResetDecodesForModeChange();
            QsyForModeSwitch(value);
            RebuildBandPresetList();
        }
    }

    /// <summary>Move the dial (and the radio, via the normal dial push) to this band's frequency for the new mode.</summary>
    void QsyForModeSwitch(string newMode)
    {
        var preset = BandPlan.PresetForModeSwitch(DialMhz, newMode);
        if (preset is null) return;
        DialMhz = preset.DialMhz;
        if (_cat.IsConnected)
            Status = $"{preset.Band} {preset.Mode} → dial {preset.DialMhz:0.0000} MHz (sending to radio)";
    }

    static bool IsWsprModeName(string? mode) =>
        mode is not null &&
        (mode.Equals("WSPR2", StringComparison.OrdinalIgnoreCase) ||
         mode.Equals("WSPR", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Keep FT8/FT4 and WSPR audio markers separate so entering WSPR does not
    /// permanently overwrite digi Tx/Rx (and vice versa).
    /// </summary>
    void SwapAudioHzForModeSwitch(string previous, string next)
    {
        bool wasWspr = IsWsprModeName(previous);
        bool nowWspr = IsWsprModeName(next);
        if (wasWspr == nowWspr) return;

        RememberAudioHzForMode(wasWspr);
        ApplyAudioHzFromModeMemory(nowWspr);
        ScheduleSettingsPersist();
    }

    void InitializeAndRestoreAudioHzMemory()
    {
        if (!_settings.AudioHzMemoryInitialized)
        {
            // First run of this feature: seed both banks from whatever is live now.
            bool wspr = IsWsprModeName(_settings.Mode);
            RememberAudioHzForMode(wspr);
            if (wspr)
            {
                // Digi bank still default — keep last live digi if Tx was already digi-range.
                if (_settings.DigiTxHz is < 200 or > 3000) _settings.DigiTxHz = 1500;
                if (_settings.DigiRxHz is < 200 or > 3000) _settings.DigiRxHz = _settings.DigiTxHz;
            }
            else
            {
                if (_settings.WsprAudioTxHz is < 1400 or > 1600) _settings.WsprAudioTxHz = 1500;
                if (_settings.WsprAudioRxHz is < 1400 or > 1600) _settings.WsprAudioRxHz = _settings.WsprAudioTxHz;
            }
            _settings.AudioHzMemoryInitialized = true;
            _settingsStore.Save(_settings);
        }

        // Authoritative restore for the mode we are launching into.
        ApplyAudioHzFromModeMemory(IsWsprModeName(_settings.Mode));
    }

    void RememberAudioHzForMode(bool wspr)
    {
        if (wspr)
        {
            _settings.WsprAudioTxHz = ClampWsprAudioHz(TxHz);
            _settings.WsprAudioRxHz = ClampWsprAudioHz(RxHz);
        }
        else
        {
            _settings.DigiTxHz = ClampDigiAudioHz(TxHz);
            _settings.DigiRxHz = ClampDigiAudioHz(RxHz);
        }
        _settings.AudioHzMemoryInitialized = true;
    }

    void ApplyAudioHzFromModeMemory(bool wspr)
    {
        if (wspr)
        {
            int tx = ClampWsprAudioHz(_settings.WsprAudioTxHz);
            int rx = ClampWsprAudioHz(_settings.WsprAudioRxHz);
            SetAudioHzCore(tx, rx, remember: false);
        }
        else
        {
            int tx = ClampDigiAudioHz(_settings.DigiTxHz);
            int rx = ClampDigiAudioHz(_settings.DigiRxHz);
            SetAudioHzCore(tx, rx, remember: false);
        }
    }

    void SetAudioHzCore(int tx, int rx, bool remember)
    {
        _settings.TxHz = tx;
        _settings.RxHz = rx;
        if (remember)
            RememberAudioHzForMode(IsWsprMode);
        if (_waterfall is not null)
        {
            _waterfall.TxHz = tx;
            _waterfall.RxHz = rx;
        }
        Raise(nameof(TxHz));
        Raise(nameof(RxHz));
        InvalidateTxAudioCache();
        RebuildRxFilter();
        RefreshCurrentFreqText();
    }

    static int ClampDigiAudioHz(int hz) => hz is >= 200 and <= 3000 ? hz : 1500;
    static int ClampWsprAudioHz(int hz) => hz is >= 1400 and <= 1600 ? hz : 1500;

    void ScheduleSettingsPersist()
    {
        _settingsPersistTimer.Stop();
        _settingsPersistTimer.Start();
    }

    void EnterWsprMode()
    {
        // Beacon mode — no FT8 auto-seq / CQ hold.
        _holdCq = false;
        AutoSequence = false;
        if (DxExpedition.IsActive(_settings))
            SetDxExpeditionMode(DxExpedition.None, announce: false);
        SyncWsprPowerFromSettings();
        RefreshWsprFreeText();
        ScheduleNextWsprSlot(announce: false);
        Status = "WSPR-2 — Enable TX + Tx% (or Tx next). Spots → wsprnet.org when Upload spots is on.";
    }

    /// <summary>
    /// Drop WSPR beacon state when returning to FT8/FT4 so FreeText / cache / auto-seq
    /// are not still armed for "CALL GRID dBm".
    /// </summary>
    void LeaveWsprMode()
    {
        _wsprTxNextArmed = false;
        _wsprScheduleThisSlot = false;
        WsprScheduleText = "";
        _holdCq = false;
        _deferTxUntilDecode = false;
        // WSPR Enable TX must not carry into FT8 — otherwise the next even/odd slot
        // keys CQ automatically from the FreeText we load below.
        if (EnableTx)
            EnableTx = false;
        if (IsTransmitting || IsTuning)
            _ = HaltTxAsync();
        InvalidateTxAudioCache();
        AutoSequence = true;
        _seq.Reset();
        PhaseLabel = "Idle";
        // Replace leftover beacon text — Enable TX again when ready to call CQ.
        FreeText = BuildCqMessage();
        PrimeTxAudioCache(FreeText);
        RefreshMacroPreviews();
        Status = $"{Mode} mode — WSPR cleared; Enable TX when ready";
    }

    public string TxHzToolTip => IsWsprMode
        ? "WSPR audio Tx Hz (use 1400–1600; avoid crowded 1500)"
        : IsDxFoxMode
            ? "Fox Tx audio Hz (300–900). Extra streams sit 60 Hz above this."
            : IsDxHoundMode
                ? "Hound call Tx Hz (1000–4000). R+report moves to the Fox frequency."
                : "FT8/FT4 Tx audio Hz";

    public int WsprTxPercent
    {
        get => _settings.WsprTxPercent;
        set
        {
            int v = Math.Clamp(value, 0, 100);
            if (_settings.WsprTxPercent == v) return;
            _settings.WsprTxPercent = v;
            Raise();
            if (IsWsprMode)
                ScheduleNextWsprSlot(announce: true);
        }
    }

    public bool WsprUploadSpots
    {
        get => _settings.WsprUploadSpots;
        set
        {
            if (_settings.WsprUploadSpots == value) return;
            _settings.WsprUploadSpots = value;
            Raise();
            _external.Configure(_settings);
        }
    }

    public string SelectedWsprPowerLabel
    {
        get => WsprEncoder.FormatPowerLabel(_settings.WsprPowerDbm);
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            // "37 dBm (5 W)" → 37
            int space = value.IndexOf(' ');
            if (space <= 0 || !int.TryParse(value[..space], out int dbm)) return;
            dbm = WsprEncoder.SnapPower(dbm);
            if (_settings.WsprPowerDbm == dbm) return;
            _settings.WsprPowerDbm = dbm;
            _settings.TxPower = FormatWatts(WsprEncoder.DbmToWatts(dbm));
            Raise();
            Raise(nameof(TxPower));
            if (IsWsprMode) RefreshWsprFreeText();
        }
    }

    public string WsprScheduleText
    {
        get => _wsprScheduleText;
        set => SetField(ref _wsprScheduleText, value ?? "");
    }

    public bool WsprTxNextArmed
    {
        get => _wsprTxNextArmed;
        private set
        {
            if (_wsprTxNextArmed == value) return;
            _wsprTxNextArmed = value;
            Raise();
            RefreshWsprScheduleText();
        }
    }

    void ArmWsprTxNext()
    {
        if (!IsWsprMode) return;
        RefreshWsprFreeText();
        EnableTx = true;
        WsprTxNextArmed = true;
        Status = $"WSPR Tx next armed → {FreeText} @ {TxHz} Hz (Tx%={WsprTxPercent})";
        // If we are still early enough in the current 2-min slot, key now.
        if (!IsTransmitting)
            TryStartTxNowIfOurSlot(WsprEncoder.SignalDurationSec + WsprEncoder.LeadInSec - 1.0);
    }

    void SyncWsprPowerFromSettings()
    {
        // Prefer explicit dBm; if watts changed elsewhere, snap dBm from watts.
        int fromWatts = WsprEncoder.WattsToDbm(ParseWatts(TxPower));
        if (_settings.WsprPowerDbm <= 0)
            _settings.WsprPowerDbm = fromWatts;
        _settings.WsprPowerDbm = WsprEncoder.SnapPower(_settings.WsprPowerDbm);
        Raise(nameof(SelectedWsprPowerLabel));
    }

    static string FormatWatts(double watts)
    {
        if (watts >= 1) return watts.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        if (watts >= 0.001) return (watts * 1000).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        return watts.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Random TX schedule like WSJT-X/JTDX: next slot TX with probability Tx%.</summary>
    void ScheduleNextWsprSlot(bool announce)
    {
        int pct = Math.Clamp(_settings.WsprTxPercent, 0, 100);
        if (pct <= 0)
            _wsprScheduleThisSlot = false;
        else if (pct >= 100)
            _wsprScheduleThisSlot = true;
        else
            _wsprScheduleThisSlot = Random.Shared.Next(100) < pct;

        RefreshWsprScheduleText();
        if (announce && IsWsprMode)
        {
            Status = _wsprScheduleThisSlot
                ? $"WSPR next slot: TX scheduled (Tx%={pct})"
                : $"WSPR next slot: RX only (Tx%={pct})";
        }
    }

    void RefreshWsprScheduleText()
    {
        if (!IsWsprMode)
        {
            WsprScheduleText = "";
            return;
        }

        var bits = new List<string>();
        if (_wsprTxNextArmed) bits.Add("Tx next");
        bits.Add(_wsprScheduleThisSlot ? "next=TX" : "next=RX");
        bits.Add($"Tx%{WsprTxPercent}");
        WsprScheduleText = string.Join(" · ", bits);
    }

    bool ShouldTransmitWsprThisSlot()
    {
        if (!EnableTx || IsTransmitting) return false;
        if (_wsprTxNextArmed) return true;
        if (WsprTxPercent <= 0) return false;
        if (WsprTxPercent >= 100) return true;
        return _wsprScheduleThisSlot;
    }

    void ApplyModeToWaterfall()
    {
        if (_waterfall is null) return;
        if (IsWsprMode)
        {
            // Classic WSPR USB audio passband — clean narrow view, soft traces.
            // Tx/Rx Hz are swapped by SwapAudioHzForModeSwitch — do not overwrite digi markers here.
            _waterfall.WsprDisplayMode = true;
            _waterfall.ChannelWidthHz = 5;
            _waterfall.SnapHz = 1;
            _waterfall.SlotSeconds = 120;
            _waterfall.TxHz = TxHz;
            _waterfall.RxHz = RxHz;
        }
        else
        {
            _waterfall.WsprDisplayMode = false;
            _waterfall.ChannelWidthHz = Mode.Equals("FT4", StringComparison.OrdinalIgnoreCase) ? 90 : 50;
            // Continuous 1 Hz placement — the old 6.25 Hz FT8 tone grid felt locked to slots.
            _waterfall.SnapHz = 1;
            _waterfall.SlotSeconds = Mode.Equals("FT4", StringComparison.OrdinalIgnoreCase)
                ? Ft4ChannelEncoder.SlotSeconds
                : 15;
            _waterfall.TxHz = TxHz;
            _waterfall.RxHz = RxHz;
        }

        ApplyWaterfallControls(resetView: true);
    }

    /// <summary>
    /// Waterfall display limits and the Hz covered by one Bins/Pixel step.
    /// FT8/FT4: 0–4500 Hz in 750 Hz steps (4 = 3000 Hz, e.g. 100–3100 from Start 100).
    /// WSPR: 1400–1600 Hz in 50 Hz steps.
    /// </summary>
    (double Min, double Max, double Unit) WaterfallRange =>
        IsWsprMode ? (1400, 1600, 50) : (0, 4500, 750);

    double WaterfallSpanHz()
    {
        var (min, max, unit) = WaterfallRange;
        return Math.Min(max - min, unit * WaterfallBinsPerPixel);
    }

    /// <summary>
    /// WSJT-X wide-graph controls. Bins/Pixel sets how many Hz are visible; Start sets the left edge.
    /// </summary>
    void ApplyWaterfallControls(bool resetView)
    {
        if (_waterfall is null) return;

        _waterfall.Gain = WaterfallGain;
        _waterfall.Zero = WaterfallZero;
        _waterfall.Flatten = WaterfallFlatten;
        _waterfall.AverageCount = WaterfallAvg;
        _waterfall.RowsPerSecond = WaterfallRowsPerSecond;
        _waterfall.ShowSpectrum = ShowSpectrumPlot;
        _waterfall.SpectrumMode = ParseSpectrumTrace(SelectedSpectrumMode);
        _waterfall.SpectrumSmooth = SpectrumSmooth;

        var (passMin, passMax, _) = WaterfallRange;
        double span = WaterfallSpanHz();
        double start = WaterfallStartHz;
        if (start < passMin) start = passMin;
        if (start + span > passMax) start = Math.Max(passMin, passMax - span);
        _waterfall.MinHz = start;
        _waterfall.MaxHz = start + span;
        if (resetView)
            _waterfall.ResetDisplay();
    }

    void RefreshWsprFreeText()
    {
        FreeText = BuildWsprMessage();
        InvalidateTxAudioCache();
        PrimeTxAudioCache(FreeText);
    }

    string BuildWsprMessage()
    {
        try
        {
            int dbm = WsprEncoder.SnapPower(_settings.WsprPowerDbm);
            if (dbm <= 0)
                dbm = WsprEncoder.WattsToDbm(ParseWatts(TxPower));
            string grid4 = (MyGrid ?? "FN42").Trim().ToUpperInvariant();
            if (grid4.Length > 4) grid4 = grid4[..4];
            return WsprEncoder.FormatMessage(MyCall, grid4, dbm);
        }
        catch (Exception ex)
        {
            return $"WSPR encode: {ex.Message}";
        }
    }

    static double ParseWatts(string? text)
    {
        if (double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double w) && w > 0)
            return w;
        if (double.TryParse(text, out w) && w > 0) return w;
        return 5;
    }

    /// <summary>Parse "CALL GRID POWER" from FreeText / Band Activity.</summary>
    static bool TryParseWsprMessage(string message, out string call, out string grid4, out int dbm)
    {
        call = "";
        grid4 = "";
        dbm = 0;
        var parts = (message ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return false;
        if (!int.TryParse(parts[^1], out dbm)) return false;
        grid4 = parts[^2].Trim().ToUpperInvariant();
        if (grid4.Length != 4) return false;
        call = string.Join(" ", parts[..^2]).Trim().ToUpperInvariant();
        return call.Length >= 3;
    }

    static bool LooksLikeWsprFreeText(string? text) =>
        TryParseWsprMessage(text ?? "", out _, out _, out _);

    public double DialMhz
    {
        get => _settings.DialMhz;
        set
        {
            _settings.DialMhz = value;
            string band = BandPlan.BandFromMhz(value);
            bool bandChanged = !string.Equals(_settings.Band, band, StringComparison.OrdinalIgnoreCase);
            if (bandChanged)
            {
                _settings.Band = band;
                Raise(nameof(Band));
            }
            Raise();
            RefreshCurrentFreqText();
            if (!_dialFromProgram)
                ScheduleDialPushToRadio();
            // Only clear Band Activity / RX when hopping bands (e.g. 10m → 20m), not VFO tweaks.
            if (bandChanged)
                ClearActivityPanesForDialChange();
        }
    }

    public int TxHz
    {
        get => _settings.TxHz;
        set
        {
            if (!IsWsprMode && IsDxFoxMode)
                value = DxExpedition.ClampFoxTxHz(value);
            else if (!IsWsprMode && IsDxHoundMode && HoundTxFrequencyControl &&
                     _seq.Phase is not QsoPhase.SentRogerReport)
                value = DxExpedition.ClampHoundCallHz(value);
            if (_settings.TxHz == value) return;
            _settings.TxHz = value;
            if (IsWsprMode)
                _settings.WsprAudioTxHz = ClampWsprAudioHz(value);
            else
                _settings.DigiTxHz = ClampDigiAudioHz(value);
            if (IsDxHoundMode && value >= DxExpedition.HoundCallMinHz)
                _houndCallHz = value;
            _settings.AudioHzMemoryInitialized = true;
            Raise();
            if (_waterfall is not null) _waterfall.TxHz = value;
            InvalidateTxAudioCache();
            if (!_deferHzSideEffects)
                RebuildRxFilter();
            RefreshCurrentFreqText();
            ScheduleSettingsPersist();
        }
    }

    public int RxHz
    {
        get => _settings.RxHz;
        set
        {
            if (_settings.RxHz == value) return;
            _settings.RxHz = value;
            if (IsWsprMode)
                _settings.WsprAudioRxHz = ClampWsprAudioHz(value);
            else
                _settings.DigiRxHz = ClampDigiAudioHz(value);
            _settings.AudioHzMemoryInitialized = true;
            Raise();
            if (_waterfall is not null) _waterfall.RxHz = value;
            if (!_deferHzSideEffects)
                RebuildRxFilter();
            RefreshCurrentFreqText();
            ScheduleSettingsPersist();
        }
    }

    public string UtcClockText
    {
        get => _utcClockText;
        set => SetField(ref _utcClockText, value);
    }

    public string CurrentFreqText
    {
        get => _currentFreqText;
        set => SetField(ref _currentFreqText, value);
    }

    public bool EnableTx
    {
        get => _settings.EnableTx;
        set
        {
            _settings.EnableTx = value;
            Raise();
            Status = value ? "TX armed." : "TX disabled.";
        }
    }

    public int TxWatchdogMinutes
    {
        get => _settings.TxWatchdogMinutes;
        set
        {
            int minutes = TxWatchdog.ClampMinutes(value);
            if (_settings.TxWatchdogMinutes == minutes) return;
            _settings.TxWatchdogMinutes = minutes;
            _txWatchdog.SetTimeoutMinutes(minutes);
            Raise();
            RefreshWatchdogUi();
        }
    }

    public string WatchdogLabel
    {
        get => _watchdogLabel;
        private set => SetField(ref _watchdogLabel, value ?? "");
    }

    public bool WatchdogLabelVisible
    {
        get => _watchdogLabelVisible;
        private set => SetField(ref _watchdogLabelVisible, value);
    }

    public bool WatchdogTripped
    {
        get => _watchdogTripped;
        private set => SetField(ref _watchdogTripped, value);
    }

    /// <summary>JTDX event filter: mouse, key, or window activate resets the Tx watchdog.</summary>
    public void NoteOperatorActivity() => ResetTxWatchdog();

    public string JtdxJt9Path
    {
        get => _settings.JtdxJt9Path;
        set { _settings.JtdxJt9Path = value; Raise(); Raise(nameof(DecoderStatusText)); }
    }

    public int JtdxDecodeDepth
    {
        get => _settings.JtdxDecodeDepth;
        set { _settings.JtdxDecodeDepth = Math.Clamp(value, 1, 3); Raise(); }
    }

    public string DecoderStatusText =>
        IsWsprMode
            ? WsprdPaths.Find() is null
                ? "Decoder: wsprd (not found — install WSJT-X)"
                : "Decoder: wsprd (WSPR)"
            : _jtdx.IsAvailable(_settings.JtdxJt9Path)
                ? "Decoder: JTDX"
                : "Decoder: JTDX (path missing — click Find)";

    string DecoderName => IsWsprMode ? "wsprd" : "JTDX";

    public bool AutoSequence
    {
        get => _settings.AutoSequence;
        set
        {
            if (_settings.AutoSequence == value) return;
            _settings.AutoSequence = value;
            Raise();
        }
    }

    public bool IsDxHoundMode => DxExpedition.IsHound(_settings);
    public bool IsDxFoxMode => DxExpedition.IsFox(_settings);

    public string DxExpeditionMode
    {
        get => DxExpedition.Normalize(_settings.DxExpeditionMode);
        set => SetDxExpeditionMode(value);
    }

    public ObservableCollection<string> DxExpeditionModes { get; } =
        [DxExpedition.None, DxExpedition.Hound, DxExpedition.Fox];

    public bool HoundTxFrequencyControl
    {
        get => _settings.HoundTxFrequencyControl;
        set
        {
            if (_settings.HoundTxFrequencyControl == value) return;
            _settings.HoundTxFrequencyControl = value;
            Raise();
            SaveSettingsNow();
        }
    }

    public int FoxStreamCount
    {
        get => DxExpedition.ClampFoxStreams(_settings.FoxStreamCount);
        set
        {
            int n = DxExpedition.ClampFoxStreams(value);
            if (_settings.FoxStreamCount == n) return;
            _settings.FoxStreamCount = n;
            Raise();
            SaveSettingsNow();
        }
    }

    public bool CallAlertEnabled
    {
        get => _settings.CallAlertEnabled;
        set { _settings.CallAlertEnabled = value; Raise(); }
    }

    public bool IgnoreOwnSignal
    {
        get => _settings.IgnoreOwnSignal;
        set { _settings.IgnoreOwnSignal = value; Raise(); }
    }

    DateTime _lastTxStartUtc = DateTime.MinValue;
    DateTime _lastTxEndUtc = DateTime.MinValue;

    /// <summary>True when our own transmission covered at least a second of the slot [slotStart, slotStart+slotSec].</summary>
    bool OverlapsOwnTx(DateTime slotStartUtc, double slotSec)
    {
        if (_lastTxStartUtc == DateTime.MinValue) return false;
        DateTime slotEnd = slotStartUtc.AddSeconds(slotSec);
        DateTime txEnd = _isTransmitting || _lastTxEndUtc < _lastTxStartUtc ? DateTime.UtcNow : _lastTxEndUtc;
        DateTime from = _lastTxStartUtc > slotStartUtc ? _lastTxStartUtc : slotStartUtc;
        DateTime to = txEnd < slotEnd ? txEnd : slotEnd;
        return (to - from).TotalSeconds >= 1.0;
    }

    public string CallAlertSoundPath
    {
        get => _settings.CallAlertSoundPath;
        set { _settings.CallAlertSoundPath = value ?? ""; Raise(); }
    }

    public bool WantedAlertEnabled
    {
        get => _settings.WantedAlertEnabled;
        set { _settings.WantedAlertEnabled = value; Raise(); }
    }

    public bool WantedAlertCqOnly
    {
        get => _settings.WantedAlertCqOnly;
        set { _settings.WantedAlertCqOnly = value; Raise(); }
    }

    public string WantedAlertSoundPath
    {
        get => _settings.WantedAlertSoundPath;
        set { _settings.WantedAlertSoundPath = value ?? ""; Raise(); }
    }

    public string NewWantedValue
    {
        get => _newWantedValue;
        set
        {
            if (!SetField(ref _newWantedValue, value ?? "")) return;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public int SelectedWantedKindIndex
    {
        get => _selectedWantedKindIndex;
        set => SetField(ref _selectedWantedKindIndex, Math.Clamp(value, 0, 2));
    }

    public string WantedFilePath => _wanted.FilePath;

    string _newBlockedValue = "";
    public string NewBlockedValue
    {
        get => _newBlockedValue;
        set
        {
            if (!SetField(ref _newBlockedValue, value ?? "")) return;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    void ReloadBlockedList()
    {
        BlockedItems.Clear();
        foreach (var c in _settings.BlockedCalls)
            BlockedItems.Add(c);
    }

    void AddBlockedCall(string? value)
    {
        string? entry = CallBlockList.NormalizeEntry(value);
        if (entry is null)
        {
            Status = "Enter a callsign (K1ABC) or wildcard (K1*, *XYZ)";
            return;
        }
        if (_settings.BlockedCalls.Any(c => c.Equals(entry, StringComparison.OrdinalIgnoreCase)))
        {
            Status = $"Already blocked → {entry}";
            return;
        }

        _settings.BlockedCalls.Add(entry);
        BlockedItems.Add(entry);
        NewBlockedValue = "";
        SaveSettingsNow();

        RemoveBlockedFromPanes();
        Status = $"Blocked {entry}";
    }

    void RemoveBlockedCall(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return;
        _settings.BlockedCalls.RemoveAll(c => c.Equals(entry, StringComparison.OrdinalIgnoreCase));
        var match = BlockedItems.FirstOrDefault(c => c.Equals(entry, StringComparison.OrdinalIgnoreCase));
        if (match is not null) BlockedItems.Remove(match);
        SaveSettingsNow();
        Status = $"Unblocked {entry}";
    }

    void RemoveBlockedFromPanes()
    {
        for (int i = Activity.Count - 1; i >= 0; i--)
            if (IsDecodeIgnored(Activity[i]))
                Activity.RemoveAt(i);
        for (int i = RxActivity.Count - 1; i >= 0; i--)
            if (IsDecodeIgnored(RxActivity[i]))
                RxActivity.RemoveAt(i);
    }

    bool IsDecodeIgnored(DecodeHit hit) =>
        CallBlockList.IsBlocked(_settings.BlockedCalls, hit.DxCall) ||
        ContinentMap.IsBlocked(_settings.BlockedContinents, hit.Country);

    public bool BlockContinentNa
    {
        get => IsContinentBlocked("NA");
        set => SetContinentBlocked("NA", value);
    }

    public bool BlockContinentSa
    {
        get => IsContinentBlocked("SA");
        set => SetContinentBlocked("SA", value);
    }

    public bool BlockContinentEu
    {
        get => IsContinentBlocked("EU");
        set => SetContinentBlocked("EU", value);
    }

    public bool BlockContinentAf
    {
        get => IsContinentBlocked("AF");
        set => SetContinentBlocked("AF", value);
    }

    public bool BlockContinentAs
    {
        get => IsContinentBlocked("AS");
        set => SetContinentBlocked("AS", value);
    }

    public bool BlockContinentOc
    {
        get => IsContinentBlocked("OC");
        set => SetContinentBlocked("OC", value);
    }

    public bool BlockContinentAn
    {
        get => IsContinentBlocked("AN");
        set => SetContinentBlocked("AN", value);
    }

    bool IsContinentBlocked(string code) =>
        _settings.BlockedContinents.Any(c => c.Equals(code, StringComparison.OrdinalIgnoreCase));

    void SetContinentBlocked(string code, bool blocked)
    {
        bool was = IsContinentBlocked(code);
        if (was == blocked) return;
        if (blocked)
            _settings.BlockedContinents.Add(code);
        else
            _settings.BlockedContinents.RemoveAll(c => c.Equals(code, StringComparison.OrdinalIgnoreCase));
        Raise(code switch
        {
            "NA" => nameof(BlockContinentNa),
            "SA" => nameof(BlockContinentSa),
            "EU" => nameof(BlockContinentEu),
            "AF" => nameof(BlockContinentAf),
            "AS" => nameof(BlockContinentAs),
            "OC" => nameof(BlockContinentOc),
            "AN" => nameof(BlockContinentAn),
            _ => nameof(BlockContinentNa)
        });
        SaveSettingsNow();
        if (blocked)
            RemoveBlockedFromPanes();
        Status = blocked
            ? $"Ignoring {ContinentMap.DisplayName(code)}"
            : $"Allowing {ContinentMap.DisplayName(code)}";
    }

    void BrowseCallAlertSound()
    {
        string? picked = PickAlertSoundFile("Choose Call alert sound", CallAlertSoundPath);
        if (picked is null) return;
        CallAlertSoundPath = picked;
        SaveSettingsNow();
        _callAlert.Play(picked, bypassCooldown: true);
        Status = $"Call alert sound → {Path.GetFileName(picked)}";
    }

    void BrowseWantedAlertSound()
    {
        string? picked = PickAlertSoundFile("Choose Wanted alert sound", WantedAlertSoundPath);
        if (picked is null) return;
        WantedAlertSoundPath = picked;
        SaveSettingsNow();
        _wantedAlert.Play(picked, bypassCooldown: true);
        Status = $"Wanted alert sound → {Path.GetFileName(picked)}";
    }

    static string? PickAlertSoundFile(string title, string? currentPath)
    {
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = "Audio files (*.wav;*.mp3;*.wma;*.m4a)|*.wav;*.mp3;*.wma;*.m4a|WAV files (*.wav)|*.wav|All files (*.*)|*.*",
            CheckFileExists = true,
            RestoreDirectory = true
        };

        string? startDir = null;
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            string? dir = Path.GetDirectoryName(currentPath.Trim());
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                startDir = dir;
        }

        if (startDir is null)
        {
            string[] candidates =
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HamApps", "Sounds"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "HamApps", "Sounds"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)
            ];
            startDir = candidates.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d));
        }

        if (!string.IsNullOrWhiteSpace(startDir))
            dlg.InitialDirectory = startDir;

        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    void ReloadWantedList()
    {
        WantedItems.Clear();
        foreach (var e in _wanted.Snapshot())
            WantedItems.Add(e);
    }

    void AddWantedItem()
    {
        var kind = SelectedWantedKindIndex switch
        {
            1 => WantedKind.State,
            2 => WantedKind.Country,
            _ => WantedKind.Call
        };
        var entry = WantedEntry.TryCreate(kind, NewWantedValue);
        if (entry is null)
        {
            Status = "Enter a call, state (e.g. IL), or country name";
            return;
        }

        if (!_wanted.Add(entry))
        {
            Status = $"Already on Wanted list → {entry.Display}";
            return;
        }

        WantedItems.Add(entry);
        NewWantedValue = "";
        Status = $"Wanted + {entry.Display}";
        RefreshWantedFlagsInActivity();
    }

    void RemoveWantedItem(WantedEntry? entry)
    {
        if (entry is null) return;
        if (!_wanted.Remove(entry)) return;
        var match = WantedItems.FirstOrDefault(e =>
            e.Kind == entry.Kind &&
            string.Equals(e.Value, entry.Value, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            WantedItems.Remove(match);
        Status = $"Wanted − {entry.Display}";
        RefreshWantedFlagsInActivity();
    }

    void RefreshWantedFlagsInActivity()
    {
        foreach (var hit in Activity)
            hit.IsWanted = _wanted.Match(hit) is not null;
        foreach (var hit in RxActivity)
            hit.IsWanted = _wanted.Match(hit) is not null;
    }

    bool TryWantedAlert(DecodeHit hit, out string reason)
    {
        reason = "";
        if (!WantedAlertEnabled) return false;
        if (WantedAlertCqOnly && !hit.IsCq) return false;
        string? match = _wanted.Match(hit);
        if (match is null) return false;

        // Dedup: same transmitter + match reason within 3 minutes.
        string key = $"{hit.DxCall}|{match}";
        var now = DateTime.UtcNow;
        if (_wantedAlertedUtc.TryGetValue(key, out var last) && (now - last).TotalMinutes < 3)
            return false;
        _wantedAlertedUtc[key] = now;

        // Prune old keys
        if (_wantedAlertedUtc.Count > 200)
        {
            foreach (var stale in _wantedAlertedUtc.Where(kv => (now - kv.Value).TotalMinutes > 10).Select(kv => kv.Key).ToList())
                _wantedAlertedUtc.Remove(stale);
        }

        reason = match;
        return true;
    }

    public bool TxEven
    {
        get => _settings.TxEven;
        set { _settings.TxEven = value; Raise(); }
    }

    public bool LockTxToRx
    {
        get => _settings.LockTxToRx;
        set
        {
            _settings.LockTxToRx = value;
            Raise();
            if (_waterfall is not null)
                _waterfall.LockTxToRx = value;
            if (value)
                TxHz = RxHz;
        }
    }

    public string SelectedUiTheme
    {
        get => ThemeService.Normalize(_settings.UiTheme);
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            string theme = ThemeService.Normalize(value);
            if (_settings.UiTheme == theme && ThemeService.IsLight == (theme == ThemeService.Light))
                return;
            _settings.UiTheme = theme;
            Raise();
            ThemeService.Apply(theme);
            SaveSettingsNow();
        }
    }

    public string SelectedWaterfallPalette
    {
        get => _settings.WaterfallPalette;
        set
        {
            if (string.Equals(_settings.WaterfallPalette, value, StringComparison.Ordinal))
                return;
            _settings.WaterfallPalette = value;
            Raise();
            ApplyWaterfallPalette();
        }
    }

    public bool WaterfallCallSigns
    {
        get => _settings.WaterfallCallSigns;
        set
        {
            _settings.WaterfallCallSigns = value;
            if (_waterfall is not null)
                _waterfall.ShowCallSigns = value;
            Raise();
        }
    }

    public IReadOnlyList<int> WaterfallAvgChoices { get; } = [1, 2, 3, 4, 5, 6, 7, 8];
    public IReadOnlyList<int> WaterfallBinsChoices { get; } = [1, 2, 3, 4, 5, 6];
    public IReadOnlyList<int> WaterfallRateChoices { get; } = [1, 2, 3, 5, 8, 12, 25];
    public IReadOnlyList<string> SpectrumModeChoices { get; } = ["Current", "Cumulative", "Linear Avg"];
    public IReadOnlyList<int> SpectrumSmoothChoices { get; } = [1, 2, 3, 4, 5, 6, 7, 8, 9];

    public int WaterfallRowsPerSecond
    {
        get
        {
            int v = _settings.WaterfallRowsPerSecond;
            return WaterfallRateChoices.Contains(v) ? v : 25;
        }
        set
        {
            if (!WaterfallRateChoices.Contains(value) || _settings.WaterfallRowsPerSecond == value) return;
            _settings.WaterfallRowsPerSecond = value;
            if (_waterfall is not null) _waterfall.RowsPerSecond = value;
            Raise();
        }
    }

    public bool ShowSpectrumPlot
    {
        get => _settings.ShowSpectrumPlot;
        set
        {
            if (_settings.ShowSpectrumPlot == value) return;
            _settings.ShowSpectrumPlot = value;
            if (_waterfall is not null) _waterfall.ShowSpectrum = value;
            Raise();
        }
    }

    public string SelectedSpectrumMode
    {
        get => SpectrumModeChoices.Contains(_settings.SpectrumPlotMode) ? _settings.SpectrumPlotMode : "Current";
        set
        {
            if (string.IsNullOrEmpty(value) || !SpectrumModeChoices.Contains(value)
                || _settings.SpectrumPlotMode == value) return;
            _settings.SpectrumPlotMode = value;
            if (_waterfall is not null) _waterfall.SpectrumMode = ParseSpectrumTrace(value);
            Raise();
        }
    }

    public int SpectrumSmooth
    {
        get => Math.Clamp(_settings.SpectrumPlotSmooth, 1, 9);
        set
        {
            int v = Math.Clamp(value, 1, 9);
            if (_settings.SpectrumPlotSmooth == v) return;
            _settings.SpectrumPlotSmooth = v;
            if (_waterfall is not null) _waterfall.SpectrumSmooth = v;
            Raise();
        }
    }

    static SpectrumTrace ParseSpectrumTrace(string name) => name switch
    {
        "Cumulative" => SpectrumTrace.Cumulative,
        "Linear Avg" => SpectrumTrace.LinearAverage,
        _ => SpectrumTrace.Current
    };

    public int WaterfallGain
    {
        get => _settings.WaterfallGain;
        set
        {
            int v = Math.Clamp(value, 0, 80);
            if (_settings.WaterfallGain == v) return;
            _settings.WaterfallGain = v;
            if (_waterfall is not null) _waterfall.Gain = v;
            Raise();
        }
    }

    public int WaterfallZero
    {
        get => _settings.WaterfallZero;
        set
        {
            int v = Math.Clamp(value, 0, 30);
            if (_settings.WaterfallZero == v) return;
            _settings.WaterfallZero = v;
            if (_waterfall is not null) _waterfall.Zero = v;
            Raise();
        }
    }

    public bool WaterfallFlatten
    {
        get => _settings.WaterfallFlatten;
        set
        {
            if (_settings.WaterfallFlatten == value) return;
            _settings.WaterfallFlatten = value;
            if (_waterfall is not null) _waterfall.Flatten = value;
            Raise();
        }
    }

    public int WaterfallAvg
    {
        get => Math.Clamp(_settings.WaterfallAvg, 1, 8);
        set
        {
            int v = Math.Clamp(value, 1, 8);
            if (_settings.WaterfallAvg == v) return;
            _settings.WaterfallAvg = v;
            if (_waterfall is not null) _waterfall.AverageCount = v;
            Raise();
        }
    }

    public int WaterfallBinsPerPixel
    {
        get => Math.Clamp(_settings.WaterfallBinsPerPixel == 0 ? 4 : _settings.WaterfallBinsPerPixel, 1, 6);
        set
        {
            int v = Math.Clamp(value, 1, 6);
            if (_settings.WaterfallBinsPerPixel == v) return;
            _settings.WaterfallBinsPerPixel = v;
            Raise();
            ApplyWaterfallControls(resetView: true);
            Raise(nameof(WaterfallStartHz));
        }
    }

    public int WaterfallStartHz
    {
        get
        {
            int raw = IsWsprMode ? _settings.WsprWaterfallStartHz : _settings.DigiWaterfallStartHz;
            var (passMin, passMax, _) = WaterfallRange;
            double span = WaterfallSpanHz();
            return (int)Math.Clamp(raw, passMin, Math.Max(passMin, passMax - span));
        }
        set
        {
            var (passMin, passMax, _) = WaterfallRange;
            double span = WaterfallSpanHz();
            int v = (int)Math.Clamp(value, passMin, Math.Max(passMin, passMax - span));
            if (IsWsprMode)
            {
                if (_settings.WsprWaterfallStartHz == v) return;
                _settings.WsprWaterfallStartHz = v;
            }
            else
            {
                if (_settings.DigiWaterfallStartHz == v) return;
                _settings.DigiWaterfallStartHz = v;
            }
            Raise();
            ApplyWaterfallControls(resetView: true);
        }
    }

    public string TxPower
    {
        get => _settings.TxPower;
        set
        {
            _settings.TxPower = value;
            if (IsWsprMode)
            {
                _settings.WsprPowerDbm = WsprEncoder.WattsToDbm(ParseWatts(value));
                Raise(nameof(SelectedWsprPowerLabel));
            }
            Raise();
            if (IsWsprMode) RefreshWsprFreeText();
        }
    }

    /// <summary>TX audio drive 0–100 (Slider binds as double).</summary>
    public double TxDrivePercent
    {
        get => _settings.TxDrivePercent;
        set
        {
            int v = (int)Math.Round(Math.Clamp(value, 0, 100));
            if (_settings.TxDrivePercent == v) return;
            _settings.TxDrivePercent = v;
            Raise();
            Raise(nameof(TxDriveLabel));
            ApplyDriveLevel(v);
        }
    }

    public string TxDriveLabel => $"Drive {_settings.TxDrivePercent}%";

    void ApplyDriveLevel(int percent)
    {
        float gain = Math.Clamp(percent / 100f, 0f, 1f);
        _playback.Gain = gain;
        ApplyDriveToAlcMeter();
        // HRD may map this onto a radio slider. Hamlib ignores it so Drive stays on the PC.
        if (_cat.IsConnected)
            _ = _cat.SetAudioDriveAsync(gain);
    }

    public string AlcText
    {
        get => _alcText;
        set => SetField(ref _alcText, value);
    }

    public string RfPowerText
    {
        get => _rfPowerText;
        set => SetField(ref _rfPowerText, value);
    }

    public double AlcLevel
    {
        get => _alcLevel;
        set => SetField(ref _alcLevel, value);
    }

    public string RxLevelText
    {
        get => _rxLevelText;
        set => SetField(ref _rxLevelText, value);
    }

    /// <summary>0–1 bar for RX audio (maps −54 dBFS → 0, 0 dBFS → 1).</summary>
    public double RxLevelNorm
    {
        get => _rxLevelNorm;
        set => SetField(ref _rxLevelNorm, value);
    }

    Brush _rxLevelBrush = LevelBrush("MutedBrush", 0x8F, 0xA3, 0xBF);

    public Brush RxLevelBrush
    {
        get => _rxLevelBrush;
        set => SetField(ref _rxLevelBrush, value);
    }

    public string DxCall
    {
        get => _dxCall;
        set
        {
            string raw = (value ?? "").Trim().ToUpperInvariant();
            string normalized = raw.Length > 2 && raw[0] == '<' && raw[^1] == '>' && raw != "<...>"
                ? raw[1..^1].Trim()
                : raw;
            string previous = _dxCall;
            if (!SetField(ref _dxCall, normalized)) return;
            // Changing DX must drop the prior station's grid (distance / log would be wrong).
            if (!previous.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                string? preferred = CallGridDatabase.PreferredGrid(normalized, decodedGrid: null);
                DxGrid = preferred ?? "";
            }
            Raise(nameof(ActiveQsoCall));
            RefreshMacroPreviews();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string DxGrid
    {
        get => _dxGrid;
        set
        {
            string normalized = (value ?? "").Trim().ToUpperInvariant();
            if (!SetField(ref _dxGrid, normalized)) return;
            RefreshMacroPreviews();
        }
    }

    public string Report
    {
        get => _report;
        set
        {
            if (!SetField(ref _report, value)) return;
            RefreshMacroPreviews();
        }
    }

    public string FreeText
    {
        get => _freeText;
        set
        {
            if (!SetField(ref _freeText, value)) return;
            RefreshMacroPreviews();
            InvalidateTxAudioCache();
            if (EnableTx && !string.IsNullOrWhiteSpace(value))
                PrimeTxAudioCache(value);
        }
    }

    public string NewCustomMacroLabel
    {
        get => _newCustomMacroLabel;
        set => SetField(ref _newCustomMacroLabel, value ?? "");
    }

    public string NewCustomMacroTemplate
    {
        get => _newCustomMacroTemplate;
        set => SetField(ref _newCustomMacroTemplate, value ?? "");
    }

    public string Status
    {
        get => _status;
        set
        {
            var shownFor = DateTime.UtcNow - _statusShownUtc;
            if (shownFor < StatusHoldTime)
            {
                _pendingStatus = value;
                if (!_statusHoldTimer.IsEnabled)
                {
                    _statusHoldTimer.Interval = StatusHoldTime - shownFor;
                    _statusHoldTimer.Start();
                }
                return;
            }
            ShowStatus(value);
        }
    }

    void ShowStatus(string value)
    {
        _statusHoldTimer.Stop();
        _pendingStatus = null;
        _statusShownUtc = DateTime.UtcNow;
        // CallerMemberName here is ShowStatus, which the status-bar binding does not listen for.
        SetField(ref _status, value, nameof(Status));
    }

    public string CatStatus
    {
        get => _catStatus;
        set => SetField(ref _catStatus, value);
    }

    public string RigFreqText
    {
        get => _rigFreqText;
        set => SetField(ref _rigFreqText, value);
    }

    public string RigModeText
    {
        get => _rigModeText;
        set => SetField(ref _rigModeText, value);
    }

    public string RigPttText
    {
        get => _rigPttText;
        set => SetField(ref _rigPttText, value);
    }

    public string RigInfoText
    {
        get => _rigInfoText;
        set => SetField(ref _rigInfoText, value);
    }

    public bool RigPtt
    {
        get => _rigPtt;
        set => SetField(ref _rigPtt, value);
    }

    public string SlotLabel
    {
        get => _slotLabel;
        set => SetField(ref _slotLabel, value);
    }

    public string PhaseLabel
    {
        get => _phaseLabel;
        set
        {
            SetField(ref _phaseLabel, value);
            Raise(nameof(ActiveQsoCall));
        }
    }

    public double SlotProgress
    {
        get => _slotProgress;
        set => SetField(ref _slotProgress, value);
    }

    public bool IsTransmitting
    {
        get => _isTransmitting;
        private set
        {
            if (_isTransmitting == value) return;
            _isTransmitting = value;
            if (value)
                _lastTxStartUtc = DateTime.UtcNow;
            else
                _lastTxEndUtc = DateTime.UtcNow;
            Raise();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>Continuous tone for SWR/ALC (max 60s); toggle off anytime.</summary>
    public bool IsTuning
    {
        get => _isTuning;
        private set
        {
            if (_isTuning == value) return;
            _isTuning = value;
            Raise();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>Band Activity selection only — must not share SelectedItem with the RX grid (WPF crash).</summary>
    public DecodeHit? SelectedActivityDecode
    {
        get => _selectedActivityDecode;
        set
        {
            if (!SetField(ref _selectedActivityDecode, value)) return;
            if (value is not null)
                ApplySelectedDecode(value);
        }
    }

    /// <summary>RX Frequency pane selection only.</summary>
    public DecodeHit? SelectedRxDecode
    {
        get => _selectedRxDecode;
        set
        {
            if (!SetField(ref _selectedRxDecode, value)) return;
            CommandManager.InvalidateRequerySuggested();
            if (value is not null)
                ApplySelectedDecode(value);
        }
    }

    void RefreshCurrentFreqText()
    {
        double dial = DialMhz;
        double txRf = dial + TxHz / 1_000_000d;
        double rxRf = dial + RxHz / 1_000_000d;
        CurrentFreqText = TxHz == RxHz
            ? $"{txRf:0.000000} MHz"
            : $"TX {txRf:0.000000}  RX {rxRf:0.000000}";
    }

    string HashedCallStatus(DecodeHit hit)
    {
        var suggestions = HashedCallHint.Suggest(hit, Activity, MyCall);
        string where = $"Hashed station on {hit.Hz} Hz — full call not decoded yet.";
        return suggestions.Count == 0
            ? $"{where} Type the callsign into DX Call, then double-click to TX."
            : $"{where} Recently heard here: {string.Join(", ", suggestions)}. Type / confirm DX Call, then double-click to TX.";
    }

    void ApplySelectedDecode(DecodeHit value)
    {
        RxHz = value.Hz;
        if (LockTxToRx)
            TxHz = value.Hz;
        Report = FormatSnr(value.SnrDb);

        if (HashedCallHint.IsUnresolved(value))
        {
            string? resolved = HashedCallHint.ResolveForTx(value, Activity, MyCall, DxCall);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                // DxCall setter replaces any previous station's grid via CALL3.
                DxCall = resolved;
                var (_, hashedGrid, _) = Ft8MessageBuilder.Parse(value.Message);
                string? fromDecode = !string.IsNullOrWhiteSpace(hashedGrid) ? hashedGrid : value.DxGrid;
                if (!string.IsNullOrWhiteSpace(fromDecode))
                    DxGrid = CallGridDatabase.PreferredGrid(resolved, fromDecode) ?? fromDecode!;
                _qsoStartUtc = DateTime.UtcNow;
                _qsoLogPrompted = false;
                Status = $"Hashed decode → {resolved} @ {value.Hz} Hz";
                if (QrzLookupOnSelect)
                    _ = LookupQrzAsync(resolved, openBrowser: false);
                return;
            }

            Status = HashedCallStatus(value);
            return;
        }

        // Always load the transmitting station (caller), never the called party.
        var (txCall, txGrid, _) = Ft8MessageBuilder.Parse(value.Message);
        string? call = !string.IsNullOrWhiteSpace(txCall) ? txCall : value.DxCall;
        if (!string.IsNullOrWhiteSpace(call) &&
            !call.Equals(MyCall, StringComparison.OrdinalIgnoreCase))
        {
            // DxCall setter clears/replaces DxGrid for a new station (CALL3 preferred).
            DxCall = call;
            string? fromDecode = !string.IsNullOrWhiteSpace(txGrid) ? txGrid : value.DxGrid;
            if (!string.IsNullOrWhiteSpace(fromDecode))
                DxGrid = CallGridDatabase.PreferredGrid(call, fromDecode) ?? fromDecode!;
            else if (string.IsNullOrWhiteSpace(DxGrid))
            {
                string? stored = CallGridDatabase.Lookup(call);
                if (!string.IsNullOrWhiteSpace(stored))
                    DxGrid = stored!;
            }
        }
        else
        {
            string? grid = !string.IsNullOrWhiteSpace(txGrid) ? txGrid : value.DxGrid;
            if (!string.IsNullOrWhiteSpace(grid))
                DxGrid = grid!;
        }

        _qsoStartUtc = DateTime.UtcNow;
        _qsoLogPrompted = false;
        // Single-click only loads call/Hz/SNR into the UI.
        // Never StartWorking here — that resets mid-QSO (e.g. after a CQ reply) back to the grid call.
        // Double-click / EnableTxForStation arms a new station; CQ answer advances the sequencer itself.
        if (QrzLookupOnSelect && !string.IsNullOrWhiteSpace(DxCall))
            _ = LookupQrzAsync(DxCall, openBrowser: false); // API enrich only — don't pop a browser on every select
    }

    string? ResolveQrzCall()
    {
        if (!string.IsNullOrWhiteSpace(SelectedRxDecode?.DxCall))
            return SelectedRxDecode.DxCall;
        if (!string.IsNullOrWhiteSpace(SelectedActivityDecode?.DxCall))
            return SelectedActivityDecode.DxCall;
        if (SelectedRxDecode is not null)
        {
            var (dx, _, _) = Ft8MessageBuilder.Parse(SelectedRxDecode.Message);
            if (!string.IsNullOrWhiteSpace(dx)) return dx;
        }
        if (SelectedActivityDecode is not null)
        {
            var (dx, _, _) = Ft8MessageBuilder.Parse(SelectedActivityDecode.Message);
            if (!string.IsNullOrWhiteSpace(dx)) return dx;
        }
        return string.IsNullOrWhiteSpace(DxCall) ? null : DxCall;
    }

    void LookupQrzInBrowser()
    {
        string? call = ResolveQrzCall();
        if (string.IsNullOrWhiteSpace(call))
        {
            Status = "Select a decode or set DX call for QRZ";
            return;
        }
        if (string.IsNullOrWhiteSpace(DxCall))
            DxCall = call;
        OpenQrzInBrowser(call);
        Status = $"QRZ → {call}";
        _ = LookupQrzAsync(call, openBrowser: false);
    }

    /// <summary>Double-click a Band/RX decode: load station, arm TX (and auto-seq reply).</summary>
    public void EnableTxForStation(DecodeHit? hit, bool clearRxPane = true)
    {
        if (hit is null) return;
        ApplySelectedDecode(hit);
        if (string.IsNullOrWhiteSpace(DxCall))
        {
            ShowStatus(HashedCallHint.IsUnresolved(hit)
                ? HashedCallStatus(hit)
                : "No callsign on that decode — TX not armed.");
            return;
        }

        // Watch them on RX only — never move Tx Hz unless the operator (or Lock Tx=Rx) changes it.
        RxHz = hit.Hz;
        if (IsDxHoundMode)
        {
            RememberHoundCallFrequency();
            if (HoundTxFrequencyControl)
                TxHz = _houndCallHz;
        }
        else if (IsDxFoxMode)
            TryFoxObserve(hit);

        // Reply in the opposite FT8/FT4 period from the decode we just heard.
        // FT4 odd periods need SnapFt4DecodeUtc (via IsEvenPeriod) so HHMMSS :07/:22/… are odd.
        // Fox stays on the even period (Hounds answer on odd).
        if (IsDxFoxMode)
            TxEven = true;
        else
            TxEven = !IsEvenPeriod(hit.Utc);

        // User explicitly chose a station — leave CQ hold / any leftover WSPR beacon.
        _holdCq = false;
        _manualTxOverride = false;
        if (IsWsprMode)
        {
            ShowStatus("WSPR-2 is beacon-only — switch to FT8/FT4 to call a station.");
            return;
        }

        bool continuingQso =
            !string.IsNullOrWhiteSpace(_seq.DxCall) &&
            _seq.DxCall.Equals(DxCall, StringComparison.OrdinalIgnoreCase) &&
            _seq.Phase is QsoPhase.CallingDx or QsoPhase.SentReport
                or QsoPhase.SentRogerReport or QsoPhase.Sent73
                or QsoPhase.SendingSeventyThree;
        if (!continuingQso && clearRxPane)
        {
            // New station from Band Activity: RX pane starts fresh and shows only this call from here on.
            SelectedRxDecode = null;
            RxActivity.Clear();
            _rxHistorySuppressed = true;
        }

        // Stale WSPR FreeText after a mode switch must not block FT8 arming.
        bool staleWsprText = LooksLikeWsprFreeText(FreeText);

        // Arm next TX from the decode content (CQ→Tx1, grid→Tx2, report→Tx3, R-report→Tx4).
        // Never blindly StartWorking mid-QSO — that rewound to Tx1 after their signal report.
        // Double-click always loads the station macro unless FreeText is a deliberate FT8 edit
        // with AutoSequence off (and not leftover WSPR).
        if (string.IsNullOrWhiteSpace(FreeText) || AutoSequence || staleWsprText)
        {
            bool sameMidQso =
                !string.IsNullOrWhiteSpace(_seq.DxCall) &&
                _seq.DxCall.Equals(DxCall, StringComparison.OrdinalIgnoreCase) &&
                _seq.Phase is QsoPhase.CallingDx or QsoPhase.SentReport
                    or QsoPhase.SentRogerReport or QsoPhase.Sent73
                    or QsoPhase.SendingSeventyThree;

            if (sameMidQso)
            {
                // Already working them — advance from this decode if it is a new reply.
                _seq.TryAdvanceFromDecode(hit.Message, _settings);
            }
            else
            {
                _signedOff = false;
                _seq.ArmFromDecode(hit.Message, _settings, Report);
                // <...> and some directed-CQ forms leave the sequencer on a stale/empty call —
                // force the UI DxCall (resolved hash or typed) so double-click can still arm.
                if (!string.Equals(_seq.DxCall, DxCall, StringComparison.OrdinalIgnoreCase))
                    _seq.StartWorking(DxCall, DxGrid, Report);
            }

            if (!string.IsNullOrWhiteSpace(_seq.DxCall))
                DxCall = _seq.DxCall;
            if (!string.IsNullOrWhiteSpace(_seq.DxGrid))
                DxGrid = _seq.DxGrid;
            if (_seq.Phase is QsoPhase.SentReport or QsoPhase.SentRogerReport)
            {
                Report = FormatSnr(hit.SnrDb);
                _seq.Report = Report;
            }

            PhaseLabel = _seq.Phase.ToString();
            FreeText = _seq.NextTxMessage(_settings) ?? FreeText;
            ApplyHoundFrequencies(hit);
        }

        ResetTxWatchdog();
        EnableTx = true;
        InvalidateTxAudioCache();
        PrimeTxAudioCache(FreeText);
        RebuildRxFilter();

        // Correct odd/even period → key now even mid-sequence (unkeys at period end).
        if (TryStartTxNowIfOurSlot())
        {
            // Force past the 8s status hold so double-click arming is visible immediately.
            ShowStatus(Status);
            return;
        }

        string period = TxEven ? "even" : "odd";
        ShowStatus($"TX armed → {DxCall} @ {TxHz} Hz ({period})  ({FreeText})");
    }

    /// <summary>
    /// Start transmitting immediately when the current FT8/FT4 period matches TxEven.
    /// Mid-sequence starts are allowed; PTT/audio stop at the period boundary.
    /// </summary>
    /// <param name="minRemainingSec">
    /// Skip only when less than this many seconds remain in the period (default 1s).
    /// </param>
    bool TryStartTxNowIfOurSlot(double? minRemainingSec = null)
    {
        if (!DeferredTxAfterDecode.MayKeyNow(_deferTxUntilDecode)) return false;
        if (_txWatchdog.Tripped) return false;
        if (!EnableTx || IsTransmitting) return false;
        if (IsWsprMode)
        {
            // WSPR needs nearly a full 110.6 s tone — only start near the slot edge.
            minRemainingSec ??= WsprEncoder.SignalDurationSec + WsprEncoder.LeadInSec - 2.0;
            if (!ShouldTransmitWsprThisSlot() && !_wsprTxNextArmed)
                return false;
        }
        else if (!IsDxFoxMode && string.IsNullOrWhiteSpace(FreeText) && !_holdCq &&
            _seq.Phase is QsoPhase.Idle or QsoPhase.Complete)
            return false;

        _timing.Tick(DateTime.UtcNow);
        if (!IsWsprMode && TxEven != _timing.IsEvenSlot)
            return false;

        double remaining = _timing.SlotSeconds - _timing.SecondsIntoSlot;
        double minRemain = minRemainingSec ?? 1.0;
        if (remaining < minRemain)
            return false;

        if (IsDxFoxMode)
        {
            string periodFox = TxEven ? "even" : "odd";
            Status = $"Fox TX now ({periodFox}, {remaining:0.0}s left)";
            _ = TransmitFoxAsync();
            return true;
        }

        string msg;
        if (IsWsprMode)
            msg = BuildWsprMessage();
        else if (_holdCq)
            msg = BuildCqMessage();
        else if (AutoSequence && !_manualTxOverride)
            msg = _seq.NextTxMessage(_settings) ?? FreeText;
        else
            msg = FreeText;

        if (string.IsNullOrWhiteSpace(msg)) return false;
        if (IsDxHoundMode && msg.StartsWith("CQ ", StringComparison.OrdinalIgnoreCase))
        {
            Status = "Hound mode — call the Fox, do not call CQ.";
            return false;
        }

        FreeText = msg;
        PrimeTxAudioCache(FreeText);
        if (IsWsprMode && _wsprTxNextArmed)
            WsprTxNextArmed = false;
        string period = TxEven ? "even" : "odd";
        Status = IsWsprMode
            ? $"WSPR TX now ({remaining:0.0}s left) → {FreeText}"
            : $"TX now ({period}, {remaining:0.0}s left) → {DxCall}: {FreeText}";
        _ = TransmitMessageAsync(FreeText);
        return true;
    }

    bool IsEvenPeriod(DateTime utc)
    {
        double slotSec = _timing.SlotSeconds > 0 ? _timing.SlotSeconds : 15;
        // FT4 decode HHMMSS truncates odd period starts (7.5→7); snap so reply TxEven is correct.
        return SlotTiming.IsEvenPeriodAt(utc, slotSec);
    }

    public int SelectedInputIndex =>
        Math.Max(0, Math.Min(_settings.InputDeviceIndex, Math.Max(0, InputDevices.Count - 1)));

    public int SelectedOutputIndex =>
        Math.Max(0, Math.Min(_settings.OutputDeviceIndex, Math.Max(0, OutputDevices.Count - 1)));

    /// <summary>Bound to the In combo — persist by friendly name so order changes don't lose the device.</summary>
    public string SelectedInputDevice
    {
        get => ResolveDisplayName(InputDevices, _settings.InputDeviceName, _settings.InputDeviceIndex);
        set
        {
            // ComboBox clears selection while ItemsSource refreshes — never wipe the saved name.
            if (string.IsNullOrWhiteSpace(value)) return;
            // Ignore a write-back of a device that is not in the live list (saved USB mic still missing).
            if (IndexOfDevice(InputDevices, value) < 0) return;
            if (string.Equals(_settings.InputDeviceName, value, StringComparison.OrdinalIgnoreCase) &&
                _settings.InputDeviceIndex == IndexOfDevice(InputDevices, value))
                return;
            _settings.InputDeviceName = value;
            _settings.InputDeviceIndex = IndexOfDevice(InputDevices, value);
            SyncInputDeviceIdFromName(value);
            Raise();
            Raise(nameof(SelectedInputIndex));
            SaveSettingsNow();
        }
    }

    /// <summary>Bound to the Out combo — persist by friendly name and WASAPI id.</summary>
    public string SelectedOutputDevice
    {
        get => ResolveDisplayName(OutputDevices, _settings.OutputDeviceName, _settings.OutputDeviceIndex);
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (IndexOfDevice(OutputDevices, value) < 0) return;
            if (string.Equals(_settings.OutputDeviceName, value, StringComparison.OrdinalIgnoreCase) &&
                _settings.OutputDeviceIndex == IndexOfDevice(OutputDevices, value))
                return;
            _settings.OutputDeviceName = value;
            _settings.OutputDeviceIndex = IndexOfDevice(OutputDevices, value);
            SyncOutputDeviceIdFromName(value);
            Raise();
            Raise(nameof(SelectedOutputIndex));
            SaveSettingsNow();
        }
    }

    void ReloadAudioDeviceLists(bool save)
    {
        var capture = AudioCaptureService.ListDevices();
        var render = AudioPlaybackService.ListDevices();

        ReplaceCollection(InputDevices, capture.Select(d => d.Name));
        ReplaceCollection(OutputDevices, render.Select(d => d.Name));

        ApplyRestoredDevice(
            capture,
            _settings.InputDeviceName,
            _settings.InputDeviceId,
            _settings.InputDeviceIndex,
            (name, id, index) =>
            {
                _settings.InputDeviceName = name;
                _settings.InputDeviceId = id;
                _settings.InputDeviceIndex = index;
            });

        ApplyRestoredDevice(
            render,
            _settings.OutputDeviceName,
            _settings.OutputDeviceId,
            _settings.OutputDeviceIndex,
            (name, id, index) =>
            {
                _settings.OutputDeviceName = name;
                _settings.OutputDeviceId = id;
                _settings.OutputDeviceIndex = index;
            });

        if (save)
            SaveSettingsNow();
    }

    static void ApplyRestoredDevice(
        IReadOnlyList<(int Index, string Name, string Id)> devices,
        string savedName,
        string savedId,
        int savedIndex,
        Action<string, string, int> apply)
    {
        var restore = AudioDeviceRestore.Restore(
            ToRestoreDevices(devices),
            new AudioDeviceRestore.SavedChoice(savedName, savedId, savedIndex));
        if (!restore.ShouldUpdateStoredChoice)
            return;
        apply(restore.Name, restore.Id, restore.IndexToPersist);
    }

    static AudioDeviceRestore.Device[] ToRestoreDevices(
        IReadOnlyList<(int Index, string Name, string Id)> devices) =>
        devices.Select(d => new AudioDeviceRestore.Device(d.Name, d.Id)).ToArray();

    static void ReplaceCollection(ObservableCollection<string> target, IEnumerable<string> names)
    {
        var list = names.ToList();
        if (target.Count == list.Count)
        {
            bool same = true;
            for (int i = 0; i < list.Count; i++)
            {
                if (!string.Equals(target[i], list[i], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }
            if (same) return;
        }

        target.Clear();
        foreach (var n in list)
            target.Add(n);
    }

    void SyncInputDeviceIdFromName(string name)
    {
        foreach (var d in AudioCaptureService.ListDevices())
        {
            if (d.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                _settings.InputDeviceId = d.Id;
                return;
            }
        }
    }

    void SyncOutputDeviceIdFromName(string name)
    {
        foreach (var d in AudioPlaybackService.ListDevices())
        {
            if (d.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                _settings.OutputDeviceId = d.Id;
                return;
            }
        }
    }

    static string ResolveDisplayName(IReadOnlyList<string> names, string? preferredName, int savedIndex)
    {
        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            int named = IndexOfDevice(names, preferredName);
            if (named >= 0) return names[named];
            // Keep showing the saved USB (or other) choice while that endpoint is missing.
            return preferredName;
        }

        if (names.Count == 0) return "";
        if (savedIndex >= 0 && savedIndex < names.Count) return names[savedIndex];
        return names[0];
    }

    static int IndexOfDevice(IReadOnlyList<string> devices, string name)
    {
        for (int i = 0; i < devices.Count; i++)
        {
            if (devices[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    int _selectedBandPresetIndex = -1;
    List<BandPreset> _bandPresetItems = [];

    public int SelectedBandPresetIndex
    {
        get => _selectedBandPresetIndex;
        set
        {
            if (_selectedBandPresetIndex == value) return;
            _selectedBandPresetIndex = value;
            Raise();
            // Band/dial are applied only when the user picks from the preset dropdown
            // (ApplySelectedBand) — never from ComboBox index changes during startup binding.
        }
    }

    // CAT bindings
    public string SelectedCatBackend
    {
        get => _settings.CatBackend.ToString();
        set
        {
            if (Enum.TryParse(value, out CatBackend b))
            {
                if (_settings.CatBackend == b) return;
                _settings.CatBackend = b;
            }
            Raise();
        }
    }

    public string CatHost
    {
        get => _settings.CatHost;
        set { _settings.CatHost = value; Raise(); }
    }

    public int CatPort
    {
        get => _settings.CatPort;
        set { _settings.CatPort = value; Raise(); }
    }

    public string CatComPort
    {
        get => _settings.CatComPort;
        set
        {
            _settings.CatComPort = HamlibRigctldLauncher.ExtractPort(value ?? "");
            Raise();
        }
    }

    public int CatBaud
    {
        get => _settings.CatBaud;
        set { _settings.CatBaud = value; Raise(); }
    }

    public bool CatPttEnabled
    {
        get => _settings.CatPttEnabled;
        set { _settings.CatPttEnabled = value; Raise(); }
    }

    public bool CatFollowDial
    {
        get => _settings.CatFollowDial;
        set { _settings.CatFollowDial = value; Raise(); }
    }

    public int SelectedHamlibModelIndex
    {
        get => _selectedHamlibModelIndex;
        set
        {
            if (_selectedHamlibModelIndex == value) return;
            _selectedHamlibModelIndex = value;
            if (value >= 0 && value < _hamlibModels.Count)
            {
                _settings.HamlibModelId = _hamlibModels[value].Id;
                if (_settings.HamlibModelId == HrdCatController.ModelId)
                {
                    _settings.CatBackend = CatBackend.HamRadioDeluxe;
                    if (string.IsNullOrWhiteSpace(_settings.CatHost) || _settings.CatHost == "127.0.0.1")
                        _settings.CatHost = "localhost";
                    Raise(nameof(SelectedCatBackend));
                    Raise(nameof(CatHost));
                }
                else
                {
                    NormalizeCatBackendForModel();
                }
            }
            Raise();
            Raise(nameof(HamlibModelId));
            Raise(nameof(SelectedHamlibModelLabel));
            Raise(nameof(IsHrdSelected));
        }
    }

    public string SelectedHamlibModelLabel =>
        _selectedHamlibModelIndex >= 0 && _selectedHamlibModelIndex < _hamlibModels.Count
            ? _hamlibModels[_selectedHamlibModelIndex].DisplayName
            : $"#{HamlibModelId}";

    public string HamlibModelFilter
    {
        get => _hamlibModelFilter;
        set
        {
            if (!SetField(ref _hamlibModelFilter, value ?? "")) return;
            ApplyHamlibModelFilter();
        }
    }

    public string HamlibModelCountText
    {
        get => _hamlibModelCountText;
        set => SetField(ref _hamlibModelCountText, value);
    }

    public int HamlibModelId
    {
        get => _settings.HamlibModelId;
        set
        {
            _settings.HamlibModelId = value;
            Raise();
            SelectModelById(value);
        }
    }

    public string HamlibDevice
    {
        get => _settings.HamlibDevice;
        set
        {
            // Persist bare COMx / host, keep friendly labels only in the UI list.
            string port = HamlibRigctldLauncher.ExtractPort(value ?? "");
            if (port.Equals(_settings.HamlibDevice, StringComparison.OrdinalIgnoreCase) &&
                port.Equals(_settings.CatComPort, StringComparison.OrdinalIgnoreCase))
                return;
            _settings.HamlibDevice = port;
            _settings.CatComPort = port;
            Raise();
            Raise(nameof(CatComPort));
            Raise(nameof(HamlibDeviceDisplay));
        }
    }

    public string HamlibDeviceDisplay
    {
        get
        {
            string port = HamlibRigctldLauncher.ExtractPort(_settings.HamlibDevice);
            var match = ComPorts.FirstOrDefault(p =>
                HamlibRigctldLauncher.ExtractPort(p).Equals(port, StringComparison.OrdinalIgnoreCase));
            return match ?? port;
        }
        set => HamlibDevice = value;
    }

    public string HamlibRigctldPath
    {
        get => _settings.HamlibRigctldPath;
        set { _settings.HamlibRigctldPath = value; Raise(); }
    }

    public string HamlibMode
    {
        get => _settings.HamlibMode;
        set
        {
            string m = (value ?? "").Trim();
            // Prefer digi labels; plain USB/LSB break Yaesu/Icom USB-audio digi paths.
            if (!LooksDigiMode(m))
                m = "DATA-U";
            _settings.HamlibMode = m;
            Raise();
        }
    }

    static bool LooksDigiMode(string? m)
    {
        if (string.IsNullOrWhiteSpace(m)) return false;
        return m.Contains("DATA", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("PKT", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("DIG", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("USB-D", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("USB_D", StringComparison.OrdinalIgnoreCase);
    }

    public bool HamlibAutoStart
    {
        get => _settings.HamlibAutoStart;
        set { _settings.HamlibAutoStart = value; Raise(); }
    }

    public int HrdPort
    {
        get => _settings.HrdPort;
        set { _settings.HrdPort = value; Raise(); }
    }

    public bool IsHrdSelected =>
        HamlibModelId == HrdCatController.ModelId
        || SelectedCatBackend == nameof(CatBackend.HamRadioDeluxe);

    // Logging bindings
    public bool UdpLogEnabled
    {
        get => _settings.UdpLogEnabled;
        set { _settings.UdpLogEnabled = value; Raise(); }
    }

    public string UdpLogHost
    {
        get => _settings.UdpLogHost;
        set { _settings.UdpLogHost = value; Raise(); }
    }

    public int UdpLogPort
    {
        get => _settings.UdpLogPort;
        set { _settings.UdpLogPort = value; Raise(); }
    }

    public bool UdpStatusDecodeEnabled
    {
        get => _settings.UdpStatusDecodeEnabled;
        set { _settings.UdpStatusDecodeEnabled = value; Raise(); }
    }

    public bool UdpCompanionEnabled
    {
        get => _settings.UdpCompanionEnabled;
        set { _settings.UdpCompanionEnabled = value; Raise(); }
    }

    public string UdpCompanionHost
    {
        get => _settings.UdpCompanionHost;
        set { _settings.UdpCompanionHost = value; Raise(); }
    }

    public int UdpCompanionPort
    {
        get => _settings.UdpCompanionPort;
        set { _settings.UdpCompanionPort = value; Raise(); }
    }

    public bool UdpReplyEnabled
    {
        get => _settings.UdpReplyEnabled;
        set { _settings.UdpReplyEnabled = value; Raise(); }
    }

    public string UdpReplyHost
    {
        get => _settings.UdpReplyHost;
        set { _settings.UdpReplyHost = value; Raise(); }
    }

    public int UdpReplyPort
    {
        get => _settings.UdpReplyPort;
        set { _settings.UdpReplyPort = value; Raise(); }
    }

    void OnWsjtxReply(WsjtxReply reply)
    {
        var hit = FindOrBuildReplyHit(reply);
        ResetTxWatchdog();
        if (hit is null)
        {
            Status = $"Reply from companion app had no callsign: {reply.Message}";
            return;
        }
        EnableTxForStation(hit);
    }

    DecodeHit? FindOrBuildReplyHit(WsjtxReply reply)
    {
        DateTime utc = ReplyUtc(reply.TimeMs);
        var existing = Activity.FirstOrDefault(h =>
            h.Hz == (int)reply.Hz &&
            string.Equals(h.Message, reply.Message, StringComparison.Ordinal) &&
            Math.Abs((h.Utc - utc).TotalSeconds) < 1);
        if (existing is not null) return existing;

        var parsed = Ft8MessageBuilder.Parse(reply.Message);
        if (string.IsNullOrWhiteSpace(parsed.DxCall)) return null;

        var (country, state) = StationLocation.FromCallAndGrid(parsed.DxCall, parsed.DxGrid);
        return new DecodeHit
        {
            Utc = utc,
            Mode = reply.Mode switch { "~" => "FT8", "+" => "FT4", _ => Mode },
            Hz = (int)reply.Hz,
            SnrDb = reply.Snr,
            Dt = reply.Dt,
            Message = reply.Message,
            DxCall = parsed.DxCall,
            DxGrid = parsed.DxGrid,
            Country = country,
            State = state,
            IsCq = parsed.IsCq,
            DistanceMiles = Maidenhead.DistanceMiles(MyGrid, parsed.DxGrid) is double mi ? Math.Round(mi) : null,
        };
    }

    static DateTime ReplyUtc(uint timeMs)
    {
        var now = DateTime.UtcNow;
        var t = now.Date.AddMilliseconds(Math.Min(timeMs, 86_399_999u));
        if (t > now.AddHours(1)) t = t.AddDays(-1);
        return t;
    }

    static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }

    void PushWsjtxStatus()
    {
        if (!_settings.UdpLogEnabled || !_settings.UdpStatusDecodeEnabled) return;
        _external.ReportStatus(new WsjtxStatus(
            DialHz: (ulong)Math.Max(0, Math.Round(DialMhz * 1_000_000d)),
            Mode: Mode,
            DxCall: DxCall,
            Report: Report,
            TxMode: Mode,
            TxEnabled: EnableTx,
            Transmitting: IsTransmitting,
            Decoding: _capture.IsRunning,
            RxDf: (uint)Math.Max(0, RxHz),
            TxDf: (uint)Math.Max(0, TxHz),
            DeCall: MyCall,
            DeGrid: MyGrid,
            DxGrid: DxGrid,
            TrPeriod: WsjtxTrPeriodSeconds(Mode),
            Config: "Signal DX",
            TxMessage: FreeText,
            WatchdogTimeout: _txWatchdog.Tripped), _settings);
    }

    static uint WsjtxTrPeriodSeconds(string? mode) => (mode ?? "").ToUpperInvariant() switch
    {
        // WSJT-X UDP uses whole seconds; 7 is the conventional FT4 TR period field.
        "FT4" => 7,
        "WSPR" or "WSPR-2" => 120,
        _ => 15,
    };

    public bool AdifAppendEnabled
    {
        get => _settings.AdifAppendEnabled;
        set { _settings.AdifAppendEnabled = value; Raise(); }
    }

    public string AdifPath
    {
        get => _settings.AdifPath;
        set { _settings.AdifPath = value; Raise(); }
    }

    public string ExportFolder
    {
        get => ExportPaths.Effective(_settings.ExportFolder);
        set { _settings.ExportFolder = value.Trim(); Raise(); }
    }

    public bool ClubLogEnabled
    {
        get => _settings.ClubLogEnabled;
        set { _settings.ClubLogEnabled = value; Raise(); }
    }

    public string ClubLogApiToken
    {
        get => _settings.ClubLogApiToken;
        set { _settings.ClubLogApiToken = value; Raise(); }
    }

    public bool LotwEnabled
    {
        get => _settings.LotwEnabled;
        set { _settings.LotwEnabled = value; Raise(); }
    }

    public string LotwTqslPath
    {
        get => _settings.LotwTqslPath;
        set { _settings.LotwTqslPath = value; Raise(); }
    }

    public string LotwStationLocation
    {
        get => _settings.LotwStationLocation;
        set { _settings.LotwStationLocation = value; Raise(); }
    }

    public bool QrzEnabled
    {
        get => _settings.QrzEnabled;
        set { _settings.QrzEnabled = value; Raise(); }
    }

    public string QrzApiKey
    {
        get => _settings.QrzApiKey;
        set { _settings.QrzApiKey = value; Raise(); }
    }

    public string QrzUsername
    {
        get => _settings.QrzUsername;
        set
        {
            _settings.QrzUsername = value;
            _qrzLookup.ClearSession();
            Raise();
        }
    }

    public string QrzPassword
    {
        get => _settings.QrzPassword;
        set
        {
            _settings.QrzPassword = value;
            _qrzLookup.ClearSession();
            Raise();
        }
    }

    public bool QrzLookupOnSelect
    {
        get => _settings.QrzLookupOnSelect;
        set { _settings.QrzLookupOnSelect = value; Raise(); }
    }

    public bool QrzFillGrid
    {
        get => _settings.QrzFillGrid;
        set { _settings.QrzFillGrid = value; Raise(); }
    }

    public bool PskReporterEnabled
    {
        get => _settings.PskReporterEnabled;
        set
        {
            _settings.PskReporterEnabled = value;
            Raise();
            _external.Configure(_settings);
        }
    }

    public string PskReporterAntenna
    {
        get => _settings.PskReporterAntenna;
        set
        {
            _settings.PskReporterAntenna = value ?? "";
            Raise();
            _external.Configure(_settings);
        }
    }

    public string QrzInfoText
    {
        get => _qrzInfoText;
        set => SetField(ref _qrzInfoText, value);
    }

    public void AttachWaterfall(WaterfallControl waterfall)
    {
        if (_waterfall is not null)
            _waterfall.FrequencyPicked -= OnWaterfallFrequencyPicked;

        _waterfall = waterfall;
        _waterfall.TxHz = TxHz;
        _waterfall.RxHz = RxHz;
        _waterfall.LockTxToRx = LockTxToRx;
        _waterfall.SampleRate = AudioCaptureService.SampleRate;
        _waterfall.FftSize = _spectrum.FftSize;
        _waterfall.ShowCallSigns = WaterfallCallSigns;
        ApplyModeToWaterfall();
        ApplyWaterfallPalette();
        _waterfall.FrequencyPicked += OnWaterfallFrequencyPicked;
    }

    void ApplyWaterfallPalette()
    {
        if (_waterfall is null) return;
        _waterfall.PaletteKind = WaterfallPalette.Parse(SelectedWaterfallPalette);
    }

    void OnWaterfallFrequencyPicked(object? sender, FrequencyPickEventArgs e)
    {
        int hz = e.Hz;
        // The waterfall can show more than the usable audio range; picks stay inside it.
        if (!IsWsprMode)
            hz = Math.Clamp(hz, 200, 3000);

        if (e.SnapToDecode)
        {
            var near = Activity
                .OrderBy(a => Math.Abs(a.Hz - hz))
                .FirstOrDefault(a => Math.Abs(a.Hz - hz) <= 40);
            if (near is not null)
            {
                hz = near.Hz;
                // Selecting a call on the waterfall loads it like clicking Band Activity.
                if (e.SetRx)
                    SelectedActivityDecode = near;
            }
        }

        // Rebuild the receive list once on release. Doing it on every pointer sample makes the bars jump.
        _deferHzSideEffects = true;
        try
        {
            if (e.SetRx)
                RxHz = hz;
            if (e.SetTx || LockTxToRx)
                TxHz = hz;
        }
        finally
        {
            _deferHzSideEffects = false;
        }

        if (_waterfall is not null)
        {
            _waterfall.RxHz = RxHz;
            _waterfall.TxHz = TxHz;
        }

        if (e.Dragging)
            return;

        RebuildRxFilter();
        Status = LockTxToRx || (e.SetRx && e.SetTx)
            ? $"Waterfall select {hz} Hz (Rx+Tx)"
            : e.SetTx
                ? $"Waterfall TX {hz} Hz"
                : $"Waterfall RX {hz} Hz";
    }

    void OpenSettings()
    {
        var owner = Application.Current.MainWindow;
        var win = new SettingsWindow(this)
        {
            Owner = owner
        };
        win.ShowDialog();
    }

    void RefreshPorts()
    {
        ComPorts.Clear();
        foreach (var d in CatDeviceEnumerator.ListDevices())
            ComPorts.Add(d.DisplayName);
        Raise(nameof(HamlibDeviceDisplay));
        Status = $"Devices: {ComPorts.Count} port(s) found";
    }

    void ReloadHamlibModels(bool forceRefresh)
    {
        var models = HamlibCatalog.GetModels(_settings.HamlibRigctldPath, forceRefresh);
        ApplyHamlibModelFilter(models);
        if (string.IsNullOrWhiteSpace(_settings.HamlibRigctldPath))
        {
            string? found = HamlibPaths.FindRigctld();
            if (found is not null)
                _settings.HamlibRigctldPath = found;
        }
        Status = forceRefresh
            ? $"Loaded {models.Count} Hamlib models from rigctl/catalog"
            : $"Hamlib models ready ({models.Count})";
    }

    void ApplyHamlibModelFilter(IReadOnlyList<HamlibModel>? source = null)
    {
        source ??= HamlibCatalog.GetModels(_settings.HamlibRigctldPath);
        _hamlibModels = string.IsNullOrWhiteSpace(_hamlibModelFilter)
            ? source.ToList()
            : HamlibCatalog.Filter(_hamlibModelFilter, _settings.HamlibRigctldPath).ToList();

        HamlibModelChoices.Clear();
        foreach (var m in _hamlibModels)
            HamlibModelChoices.Add(m.DisplayName);

        HamlibModelCountText = string.IsNullOrWhiteSpace(_hamlibModelFilter)
            ? $"{_hamlibModels.Count} models"
            : $"{_hamlibModels.Count} match / {source.Count} total";

        SelectModelById(_settings.HamlibModelId);
    }

    void SelectModelById(int id)
    {
        int idx = _hamlibModels.FindIndex(m => m.Id == id);
        if (idx < 0 && _hamlibModels.Count > 0)
            idx = 0;
        _selectedHamlibModelIndex = idx;
        if (idx >= 0)
            _settings.HamlibModelId = _hamlibModels[idx].Id;
        Raise(nameof(SelectedHamlibModelIndex));
        Raise(nameof(SelectedHamlibModelLabel));
        Raise(nameof(HamlibModelId));
    }

    void StartMonitor()
    {
        try
        {
            string preferName = _settings.InputDeviceName;
            string preferId = _settings.InputDeviceId;
            int preferIdx = _settings.InputDeviceIndex;

            // Refresh names without blanking the combo when nothing changed.
            ReloadAudioDeviceLists(save: false);

            var devices = AudioCaptureService.ListDevices();
            if (devices.Count == 0)
            {
                Status = "No capture device — spectrum idle / sim only.";
                RestoreAudioDeviceSelectionUi();
                return;
            }

            var restore = AudioDeviceRestore.Restore(
                ToRestoreDevices(devices),
                new AudioDeviceRestore.SavedChoice(preferName, preferId, preferIdx));
            if (restore.HasSavedPreference && !restore.FoundSaved)
            {
                Status = $"Saved input '{preferName}' is not available yet — keeping that choice.";
                RestoreAudioDeviceSelectionUi();
                return;
            }

            int idx = Math.Clamp(restore.LiveIndex, 0, devices.Count - 1);
            if (restore.ShouldUpdateStoredChoice)
            {
                _settings.InputDeviceIndex = idx;
                _settings.InputDeviceName = devices[idx].Name;
                _settings.InputDeviceId = devices[idx].Id;
                SaveSettingsNow();
            }

            _capture.Start(idx, preferredName: _settings.InputDeviceName, preferredId: _settings.InputDeviceId);
            RestoreAudioDeviceSelectionUi();
            Status = $"Monitoring: {_settings.InputDeviceName}";
            AppendDecodeLog($"Monitor start idx={idx} device={_settings.InputDeviceName} id={_settings.InputDeviceId}");
        }
        catch (Exception ex)
        {
            Status = $"Monitor failed: {ex.Message}";
            AppendDecodeLog($"Monitor failed: {ex}");
            RestoreAudioDeviceSelectionUi();
        }
    }

    void StopMonitor()
    {
        _capture.Stop();
        Status = "Monitor stopped.";
    }

    /// <summary>
    /// HRD is only valid with the virtual model 9999. A real Hamlib model (e.g. FT-710 #1049) left over
    /// from an earlier HRD setup would otherwise keep talking to HRD instead of rigctld.
    /// </summary>
    bool NormalizeCatBackendForModel()
    {
        bool changed = false;
        if (_settings.HamlibModelId == HrdCatController.ModelId)
        {
            changed = _settings.CatBackend != CatBackend.HamRadioDeluxe;
            _settings.CatBackend = CatBackend.HamRadioDeluxe;
        }
        else if (_settings.CatBackend == CatBackend.HamRadioDeluxe)
        {
            _settings.CatBackend = CatBackend.HamlibTcp;
            if (string.Equals(_settings.CatHost, "localhost", StringComparison.OrdinalIgnoreCase))
                _settings.CatHost = "127.0.0.1";
            Raise(nameof(CatHost));
            changed = true;
        }

        if (changed)
        {
            Raise(nameof(SelectedCatBackend));
            Raise(nameof(IsHrdSelected));
        }
        return changed;
    }

    async Task ConnectCatAsync()
    {
        if (NormalizeCatBackendForModel() && _settings.CatBackend == CatBackend.HamlibTcp)
            Status = "Backend switched from HRD to Hamlib to match the selected radio model.";

        bool isHrd = _settings.CatBackend == CatBackend.HamRadioDeluxe
                     || _settings.HamlibModelId == HrdCatController.ModelId;

        if (!isHrd && _settings.CatBackend == CatBackend.HamlibTcp && HamlibAutoStart && !_cat.IsRigctldManaged)
            StartRigctld();

        await _cat.ApplySettingsAsync(_settings);
        CatStatus = _cat.IsConnected
            ? (isHrd ? $"HRD OK ({_cat.BackendName})" : $"Hamlib OK ({_cat.BackendName})")
            : CatStatus;
        if (!_cat.IsConnected && !isHrd && _settings.CatBackend == CatBackend.HamlibTcp && !_cat.IsRigctldManaged)
            Status = "Hamlib: could not reach rigctld — click Start rigctld (Settings → Hamlib / CAT) first, then Connect.";
        Raise(nameof(SelectedCatBackend));
        Raise(nameof(IsHrdSelected));
        if (_cat.IsConnected)
        {
            // Always land in DATA-U / digi — band hops and many radios default to plain USB.
            string digi = await EnsureDigiModeAsync();
            // Read VFO a couple of times — HRD/rigctld can return empty on the first poll.
            long? hz = null;
            for (int i = 0; i < 3 && hz is null; i++)
            {
                await _cat.RefreshAsync();
                hz = _cat.LastSnapshot.FrequencyHz;
                if (hz is null)
                    await Task.Delay(200);
            }
            if (hz is long freq && freq > 0)
                ApplyDialFromRadio(freq);
            else
                Status = $"CAT connected ({digi}) — could not read frequency; set band manually or Refresh";
        }
    }

    async Task DisconnectCatAsync()
    {
        await _cat.StopAsync(stopLauncher: false);
        CatStatus = "CAT off";
        RigFreqText = "—";
        RigModeText = "—";
        RigPttText = "RX";
        RigInfoText = "";
        AlcText = "ALC —";
        RfPowerText = "RF —";
        AlcLevel = 0;
    }

    void StartRigctld()
    {
        SelectedCatBackend = nameof(CatBackend.HamlibTcp);
        var (ok, msg) = _cat.StartRigctld(_settings);
        Status = msg;
        if (!ok) CatStatus = msg;
    }

    void FindRigctld()
    {
        string? path = HamlibPaths.FindRigctld(_settings.HamlibRigctldPath);
        if (path is null)
        {
            Status = "rigctld not found. Install Hamlib (hamlib-w32) or browse to rigctld.exe.";
            return;
        }
        HamlibRigctldPath = path;
        ReloadHamlibModels(forceRefresh: true);
        Status = $"Found Hamlib: {path} ({HamlibCatalog.GetModels(path).Count} models)";
    }

    void ScheduleDialPushToRadio()
    {
        _dialPushTimer.Stop();
        _dialPushTimer.Start();
    }

    void OnDialPushTimer()
    {
        _dialPushTimer.Stop();
        if (_disposed) return;

        if (!_cat.IsConnected)
        {
            Status = "Dial changed in app only — CAT is not connected, so the radio was not changed.";
            return;
        }

        if (IsTransmitting || IsTuning || RigPtt)
        {
            Status = "Dial changed in app only — not sent to the radio while transmitting.";
            return;
        }

        long hz = (long)Math.Round(DialMhz * 1_000_000d);
        if (hz <= 0 || DialMhz is < 0.1 or > 2000)
        {
            Status = $"Dial {DialMhz} MHz looks wrong — not sent to the radio.";
            return;
        }
        if (_cat.LastFrequencyHz is long current && Math.Abs(current - hz) < 50)
            return;

        _ = SetRigFreqAsync();
    }

    async Task SetRigFreqAsync()
    {
        if (!_cat.IsConnected)
        {
            Status = "CAT not connected — Settings → Hamlib / CAT: Start rigctld, then Connect.";
            return;
        }

        try
        {
            await _cat.SetDialMhzAsync(DialMhz);
            // Frequency changes often flip Yaesu/Icom out of DATA-U — put digi back.
            string digi = await EnsureDigiModeAsync();
            Status = $"Set rig {DialMhz:0.000000} MHz ({digi})";
        }
        catch (Exception ex)
        {
            Status = $"Set freq failed: {ex.Message}";
        }
    }

    async Task SetRigModeAsync()
    {
        try
        {
            string digi = await EnsureDigiModeAsync();
            Status = $"CAT mode {digi}";
            await _cat.RefreshAsync();
        }
        catch (Exception ex)
        {
            Status = $"Set mode failed: {ex.Message}";
        }
    }

    async Task TogglePttAsync()
    {
        bool next = !RigPtt;
        await _cat.SetPttAsync(next, enabled: true);
        RigPtt = next;
        RigPttText = next ? "TX" : "RX";
    }

    async Task RefreshRigFromRadioAsync()
    {
        await _cat.RefreshAsync();
        ApplyDialFromRadio(_cat.LastSnapshot.FrequencyHz);
    }

    long _lastAppliedDialHz;

    /// <summary>Clear Band Activity and RX Frequency when dial/band frequency changes.</summary>
    void ClearActivityPanesForDialChange()
    {
        ClearActivityPanes();
        _jtdx.ResetHeardCalls();
        RxHz = TxHz;
    }

    /// <summary>Clear both panes and drop any decode still running for the previous mode.</summary>
    void ResetDecodesForModeChange()
    {
        _jtdxDecodeSeq++;
        _deferTxUntilDecode = false;
        _jtdx.CancelInFlight();
        _jtdx.ResetHeardCalls();
        ClearActivityPanes();
    }

    /// <summary>Empty Band Activity and RX Frequency without touching the Rx/Tx audio markers.</summary>
    void ClearActivityPanes()
    {
        SelectedActivityDecode = null;
        SelectedRxDecode = null;
        Activity.Clear();
        RxActivity.Clear();
        _rxHistorySuppressed = false;
    }

    /// <summary>Set operator DialMhz/Band from a CAT frequency (Hz).</summary>
    void ApplyDialFromRadio(long? frequencyHz)
    {
        if (frequencyHz is not long hz || hz <= 0) return;
        double mhz = hz / 1_000_000d;
        if (mhz is < 0.1 or > 2000)
        {
            Status = $"Ignored bogus CAT frequency {hz} Hz";
            return;
        }

        RigFreqText = $"{mhz:0.000000} MHz";

        // Ignore tiny dither so we don't rewrite settings every poll.
        if (Math.Abs(hz - _lastAppliedDialHz) < 50)
            return;
        _lastAppliedDialHz = hz;

        _dialFromProgram = true;
        try { DialMhz = mhz; } // also updates Band via BandPlan
        finally { _dialFromProgram = false; }
        RebuildBandPresetList();
        SaveSettingsNow();
        Status = $"Band from radio: {Band} @ {mhz:0.0000} MHz ({hz} Hz)";
    }

    void ApplySnapshot(RigSnapshot snap)
    {
        if (snap.FrequencyHz is long hz && !RigPtt)
            ApplyDialFromRadio(hz);
        else if (snap.FrequencyHz is long hzDisp)
            RigFreqText = $"{hzDisp / 1_000_000d:0.000000} MHz";
        if (!string.IsNullOrWhiteSpace(snap.Mode))
        {
            RigModeText = snap.PassbandHz is > 0 ? $"{snap.Mode} {snap.PassbandHz}Hz" : snap.Mode;
            if (LooksDigiMode(snap.Mode))
            {
                // Remember the digi label the radio actually accepted (PKTUSB vs DATA-U, etc.).
                if (HamlibModes.Contains(snap.Mode) || !string.IsNullOrWhiteSpace(snap.Mode))
                    HamlibMode = snap.Mode;
            }
            else if (_cat.IsConnected && !_forcingDigiMode)
            {
                // Band/VFO changes commonly drop to plain USB — force digi back.
                _ = RestoreDigiModeAsync(snap.Mode);
            }
        }
        if (snap.Ptt is bool ptt)
        {
            RigPtt = ptt;
            RigPttText = ptt ? "TX" : "RX";
        }
        if (snap.Alc is double alc)
        {
            AlcLevel = Math.Clamp(alc, 0, 1);
            AlcText = $"ALC {AlcLevel * 100:0}%";
        }
        else
        {
            // No CAT ALC — keep the Drive slider reflected on the meter.
            ApplyDriveToAlcMeter();
        }

        if (snap.RfPower is double rf)
            RfPowerText = $"RF {rf * 100:0}%";
        if (!string.IsNullOrWhiteSpace(snap.RigInfo))
            RigInfoText = snap.RigInfo!;
        else if (!string.IsNullOrWhiteSpace(snap.Vfo))
            RigInfoText = $"VFO {snap.Vfo}";
    }

    void ApplyDriveToAlcMeter()
    {
        double drive = Math.Clamp(_settings.TxDrivePercent / 100.0, 0, 1);
        AlcLevel = drive;
        AlcText = $"DRV {_settings.TxDrivePercent}%";
        Raise(nameof(AlcLevel));
        Raise(nameof(AlcText));
    }

    void RebuildBandPresetList()
    {
        // Show current mode first (primaries then secondaries), then the other mode.
        string mode = Mode;
        _bandPresetItems = BandPlan.ForMode(mode)
            .OrderByDescending(p => p.Primary)
            .ThenBy(p => p.DialMhz)
            .Concat(BandPlan.Presets.Where(p => !p.Mode.Equals(mode, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Mode).ThenByDescending(p => p.Primary).ThenBy(p => p.DialMhz))
            .ToList();

        BandPresets.Clear();
        foreach (var p in _bandPresetItems)
            BandPresets.Add(BandPlan.FormatPreset(p));

        int match = _bandPresetItems.FindIndex(p =>
            p.Mode.Equals(mode, StringComparison.OrdinalIgnoreCase) &&
            Math.Abs(p.DialMhz - DialMhz) < 0.00005);
        if (match < 0)
            match = _bandPresetItems.FindIndex(p =>
                p.Band.Equals(Band, StringComparison.OrdinalIgnoreCase) &&
                p.Mode.Equals(mode, StringComparison.OrdinalIgnoreCase));
        if (match < 0)
            match = _bandPresetItems.FindIndex(p =>
                p.Primary && p.Mode.Equals(mode, StringComparison.OrdinalIgnoreCase) &&
                p.Band.Equals(Band, StringComparison.OrdinalIgnoreCase));

        _selectedBandPresetIndex = match >= 0 ? match : -1;
        Raise(nameof(SelectedBandPresetIndex));
    }

    public void ApplySelectedBand()
    {
        if (_selectedBandPresetIndex < 0 || _selectedBandPresetIndex >= _bandPresetItems.Count)
            return;
        var p = _bandPresetItems[_selectedBandPresetIndex];
        // Set fields without recursive RebuildBandPresetList from Mode setter mid-apply.
        string previousMode = _settings.Mode;
        if (!string.Equals(previousMode, p.Mode, StringComparison.OrdinalIgnoreCase))
            SwapAudioHzForModeSwitch(previousMode, p.Mode);
        _settings.Mode = p.Mode;
        _timing.SetMode(p.Mode);
        ApplyModeToWaterfall();
        if (IsWsprMode)
            EnterWsprMode();
        else if (IsWsprModeName(previousMode))
            LeaveWsprMode();
        Raise(nameof(Mode));
        Raise(nameof(IsWsprMode));
        Raise(nameof(IsFtDigiMode));
        Raise(nameof(TxHzToolTip));
        CommandManager.InvalidateRequerySuggested();
        if (!string.Equals(previousMode, p.Mode, StringComparison.OrdinalIgnoreCase))
            ResetDecodesForModeChange();
        Band = p.Band;
        _dialFromProgram = true;
        try { DialMhz = p.DialMhz; }
        finally { _dialFromProgram = false; }
        _dialPushTimer.Stop();
        if (_cat.IsConnected)
            _ = PushBandToRadioAsync(p);
        else
            Status = $"Band {p.Band} {p.Mode} @ {p.DialMhz:0.0000} MHz (CAT not connected)";
    }

    async Task PushBandToRadioAsync(BandPreset p)
    {
        try
        {
            await _cat.SetDialMhzAsync(p.DialMhz);
            // Always re-assert digi after dial change — never leave the radio in plain USB.
            string digi = await EnsureDigiModeAsync();
            await _cat.RefreshAsync();
            Status = $"Band {p.Band} {p.Mode} → radio {p.DialMhz:0.0000} MHz ({digi})";
        }
        catch (Exception ex)
        {
            Status = $"Band {p.Band} set locally; radio failed: {ex.Message}";
        }
    }

    async Task RestoreDigiModeAsync(string? fromMode)
    {
        if ((DateTime.UtcNow - _lastDigiModeForceUtc).TotalSeconds < 2.5)
            return;
        _lastDigiModeForceUtc = DateTime.UtcNow;
        _forcingDigiMode = true;
        try
        {
            string digi = await EnsureDigiModeAsync();
            if (!string.Equals(fromMode, digi, StringComparison.OrdinalIgnoreCase))
                Status = $"Radio was {fromMode} — restored {digi}";
        }
        catch (Exception ex)
        {
            Status = $"Could not restore DATA-U: {ex.Message}";
        }
        finally
        {
            _forcingDigiMode = false;
        }
    }

    /// <summary>
    /// Enter CQ-hold: clear any prior DX/QSO so the next TX slot keeps calling CQ
    /// (not the previous station left in the sequencer).
    /// </summary>
    void ArmCqHold()
    {
        if (IsDxHoundMode)
        {
            Status = "Hound mode — call the Fox, do not call CQ.";
            return;
        }
        SelectedActivityDecode = null;
        SelectedRxDecode = null;
        _holdCq = true;
        if (IsDxFoxMode)
        {
            TxHz = DxExpedition.ClampFoxTxHz(TxHz);
            TxEven = true;
        }
        _manualTxOverride = false;
        _cqSessionUtc = DateTime.UtcNow;
        _qsoLogPrompted = false;
        _signedOff = false;
        _deferTxUntilDecode = false;
        _seq.StartCq();
        PhaseLabel = _seq.Phase.ToString();
        DxCall = "";
        DxGrid = "";
        FreeText = BuildCqMessage();
        EnableTx = true;
        InvalidateTxAudioCache();
        PrimeTxAudioCache(FreeText);
    }

    void SetDxExpeditionMode(string? mode, bool announce = true)
    {
        string next = DxExpedition.Normalize(mode);
        string prev = DxExpedition.Normalize(_settings.DxExpeditionMode);
        if (prev == next)
            return;

        _settings.DxExpeditionMode = next;
        _fox.Clear();

        if (next != DxExpedition.None &&
            !Mode.Equals("FT8", StringComparison.OrdinalIgnoreCase))
            Mode = "FT8";

        if (next == DxExpedition.Hound)
        {
            _holdCq = false;
            AutoSequence = true;
            TxEven = false;
            RememberHoundCallFrequency();
            if (HoundTxFrequencyControl)
                TxHz = _houndCallHz;
            if (_seq.Phase == QsoPhase.CallingCq)
            {
                _seq.Reset();
                PhaseLabel = "Idle";
                FreeText = "";
            }
        }
        else if (next == DxExpedition.Fox)
        {
            AutoSequence = true;
            TxEven = true;
            TxHz = DxExpedition.ClampFoxTxHz(TxHz is >= 300 and <= 900 ? TxHz : 600);
            FreeText = BuildCqMessage();
            PhaseLabel = "Fox";
        }

        RaiseDxExpeditionUi();
        SaveSettingsNow();
        InvalidateTxAudioCache();
        if (announce)
        {
            Status = next switch
            {
                DxExpedition.Hound =>
                    "Hound ON — call the Fox at 1000+ Hz. After their report, R+report on the Fox frequency, then 73.",
                DxExpedition.Fox =>
                    $"Fox ON — TX {TxHz} Hz, up to {FoxStreamCount} streams 60 Hz apart. CQ on even periods.",
                _ => "DX Expedition off"
            };
        }
    }

    void RaiseDxExpeditionUi()
    {
        Raise(nameof(DxExpeditionMode));
        Raise(nameof(IsDxHoundMode));
        Raise(nameof(IsDxFoxMode));
        Raise(nameof(HoundTxFrequencyControl));
        Raise(nameof(FoxStreamCount));
        Raise(nameof(TxHzToolTip));
    }

    void RememberHoundCallFrequency()
    {
        int hz = TxHz;
        if (hz < DxExpedition.HoundCallMinHz)
            hz = 1500;
        _houndCallHz = DxExpedition.ClampHoundCallHz(hz);
    }

    void RestoreHoundCallFrequency()
    {
        if (!IsDxHoundMode || !HoundTxFrequencyControl) return;
        TxHz = _houndCallHz;
    }

    void ApplyHoundFrequencies(DecodeHit hit)
    {
        if (!IsDxHoundMode || !HoundTxFrequencyControl) return;
        if (_seq.Phase == QsoPhase.SentRogerReport)
            TxHz = hit.Hz;
        else if (_seq.Phase is QsoPhase.SendingSeventyThree or QsoPhase.Complete)
            RestoreHoundCallFrequency();
        else if (_seq.Phase is QsoPhase.CallingDx or QsoPhase.SentReport)
            TxHz = _houndCallHz;
    }

    bool TryFoxObserve(DecodeHit hit)
    {
        if (!IsDxFoxMode || !hit.IsToMe || IsDecodeIgnored(hit))
            return false;
        if (!_fox.TryObserve(hit, _settings, out string? logCall))
            return false;

        EnableTx = true;
        TxEven = true;
        _holdCq = true;
        _manualTxOverride = false;
        if (!string.IsNullOrWhiteSpace(logCall))
        {
            DxCall = logCall;
            PromptLogQso($"{logCall} sent 73 — review QSO");
        }
        else if (!string.IsNullOrWhiteSpace(hit.DxCall))
        {
            DxCall = hit.DxCall;
            if (!string.IsNullOrWhiteSpace(hit.DxGrid))
                DxGrid = hit.DxGrid;
        }

        var streams = _fox.BuildStreams(_settings, TxHz, FoxStreamCount, BuildCqMessage());
        if (streams.Count > 0)
            FreeText = string.Join(" | ", streams.Select(s => s.Message));
        PhaseLabel = _fox.ActiveCount > 0 ? "Fox" : "CallingCq";
        Status = _fox.ActiveCount > 0
            ? $"Fox pile-up {_fox.ActiveCount} → {FreeText}"
            : $"Fox CQ → {FreeText}";
        InvalidateTxAudioCache();
        return true;
    }

    async Task TransmitFoxAsync()
    {
        if (_txWatchdog.Tripped) return;
        if (IsTransmitting || IsTuning) return;
        TxHz = DxExpedition.ClampFoxTxHz(TxHz);
        var streams = _fox.BuildStreams(_settings, TxHz, FoxStreamCount, BuildCqMessage());
        if (streams.Count == 0)
        {
            Status = "Fox TX skipped — nothing to send.";
            return;
        }

        IsTransmitting = true;
        _qsoStartUtc ??= DateTime.UtcNow;
        try
        {
            string summary = string.Join(" | ", streams.Select(s => s.Message));
            NoteWatchdogTxMessage(summary);
            FreeText = summary;
            foreach (var stream in streams)
                PushLocalTxDecode(stream.Message, stream.Hz);

            const double seconds = 12.64;
            _timing.Tick(DateTime.UtcNow);
            int startSlot = _timing.SlotIndex;
            double remaining = Math.Max(0, _timing.SlotSeconds - _timing.SecondsIntoSlot - 0.05);
            double holdSec = Math.Min(seconds + 0.2, remaining);
            if (holdSec < 1.0)
            {
                Status = "TX skipped — too late in this period (armed for next)";
                return;
            }

            float drive = (float)Math.Clamp(TxDrivePercent / 100.0, 0, 1);
            string? encoderExe = Ft8CodePaths.FindFt8Code();
            float[] audio;
            try
            {
                audio = Ft8ToneGenerator.Mix(streams, seconds, drive01: 1.0, mode: "FT8", codeExeHint: encoderExe);
            }
            catch (Exception ex)
            {
                Status = $"TX encode failed: {ex.Message}";
                return;
            }

            _fox.RecordTransmitted(streams);

            int outIdx = OutputDevices.Count == 0 ? -1 : SelectedOutputIndex;
            string? outNamePref = string.IsNullOrWhiteSpace(_settings.OutputDeviceName)
                ? (outIdx >= 0 && outIdx < OutputDevices.Count ? OutputDevices[outIdx] : null)
                : _settings.OutputDeviceName;

            ApplyDriveToAlcMeter();
            string digiMode = await EnsureDigiModeAsync();
            _playback.PlayMono(
                audio,
                AudioCaptureService.SampleRate,
                outIdx,
                volume01: drive,
                preferredName: outNamePref,
                preferredId: _settings.OutputDeviceId);
            await Task.Delay(80);
            if (!_playback.IsPlaying)
                throw new InvalidOperationException(
                    $"Audio did not start on '{_playback.ActiveDeviceName ?? outNamePref ?? "?"}'. Check Out device.");

            await _cat.SetPttAsync(true, CatPttEnabled);
            string hzList = string.Join("/", streams.Select(s => s.Hz));
            Status =
                $"Fox TX: {summary} @ {hzList} Hz → {_playback.ActiveDeviceName}  " +
                $"mode {digiMode}  drive {_settings.TxDrivePercent}%";
            AppendTxLog($"FOX TX '{summary}' hz={hzList} streams={streams.Count}");
            await HoldTxUntilAsync(holdSec, startSlot);
        }
        catch (Exception ex)
        {
            Status = $"TX failed: {ex.Message}";
            AppendTxLog($"FOX TX FAIL: {ex.Message}");
        }
        finally
        {
            _playback.Stop();
            await _cat.SetPttAsync(false, CatPttEnabled);
            IsTransmitting = false;
            ApplyDriveToAlcMeter();
        }
    }

    void OnClock(object? sender, EventArgs e)
    {
        _timing.Tick(DateTime.UtcNow);
        TickTxWatchdog(_timing.UtcNow);
        PushWsjtxStatus();
        UtcClockText = _timing.UtcNow.ToString("HH:mm:ss");
        SlotProgress = _timing.Progress;
        SlotLabel =
            $"{_timing.Mode} {_timing.SecondsIntoSlot:00.0}/{_timing.SlotSeconds}s  {(_timing.IsEvenSlot ? "even" : "odd")}";
        RefreshCurrentFreqText();

        if (_timing.JustRolled)
        {
            bool ourSlot;
            if (IsWsprMode)
            {
                // Every 120 s slot is a candidate; Tx% / Tx next decide (not FT8 even/odd).
                ourSlot = ShouldTransmitWsprThisSlot();
            }
            else
            {
                ourSlot = EnableTx && TxEven == _timing.IsEvenSlot && !IsTransmitting;
            }

            // Auto-seq: decode first — a reply in the prior period must advance the macro
            // before we key, otherwise we re-send CQ/Tx1 and wait another cycle.
            // WSPR is beacon-only — no decode-before-TX deferral.
            if (ourSlot && AutoSequence && !IsWsprMode)
                _deferTxUntilDecode = true;

            TriggerSlotDecode();

            if (_deferTxUntilDecode)
                return; // FinishDeferredTxAfterDecode() keys after decode

            if (ourSlot)
                TransmitArmedMessage();

            // After deciding this slot, roll the random schedule for the following one.
            if (IsWsprMode)
                ScheduleNextWsprSlot(announce: false);
        }
    }

    /// <summary>TX whatever is currently armed (CQ hold / seq / FreeText / WSPR beacon).</summary>
    void TransmitArmedMessage()
    {
        if (_txWatchdog.Tripped) return;
        if (!EnableTx || IsTransmitting) return;

        if (IsWsprMode)
        {
            if (!ShouldTransmitWsprThisSlot()) return;
            string beacon = BuildWsprMessage();
            FreeText = beacon;
            PhaseLabel = "WsprBeacon";
            // Consume one-shot Tx next before keying.
            if (_wsprTxNextArmed)
                WsprTxNextArmed = false;
            _ = TransmitMessageAsync(beacon);
            return;
        }

        if (TxEven != _timing.IsEvenSlot) return;

        if (IsDxFoxMode)
        {
            _ = TransmitFoxAsync();
            return;
        }

        if (IsDxHoundMode && (_holdCq || IsFreeTextCq()))
        {
            Status = "Hound mode — call the Fox, do not call CQ.";
            return;
        }

        if (_holdCq)
        {
            string cq = BuildCqMessage();
            FreeText = cq;
            PhaseLabel = "CallingCq";
            _ = TransmitMessageAsync(cq);
            return;
        }

        if (AutoSequence && !_manualTxOverride)
        {
            string? next = _seq.NextTxMessage(_settings);
            if (!string.IsNullOrWhiteSpace(next) && _seq.Phase is not QsoPhase.Idle and not QsoPhase.Complete)
            {
                FreeText = next;
                _ = TransmitMessageAsync(next);
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(FreeText))
            _ = TransmitMessageAsync(FreeText);
    }

    /// <summary>
    /// After decode: if we deferred TX for this slot, key now with the (possibly advanced) macro.
    /// Allows a later start than double-click because decode ate time at the beginning of the period.
    /// </summary>
    void FinishDeferredTxAfterDecode()
    {
        if (!_deferTxUntilDecode) return;
        _deferTxUntilDecode = false;

        if (!EnableTx) return;
        // Already keyed (e.g. double-click) — leave status alone.
        if (IsTransmitting) return;

        _timing.Tick(DateTime.UtcNow);
        if (TxEven != _timing.IsEvenSlot) return;

        // Decode may finish mid-period — key now if this is still our sequence.
        if (TryStartTxNowIfOurSlot())
            return;

        string period = TxEven ? "even" : "odd";
        Status = $"TX armed ({period}) next slot → {FreeText}";
    }

    void OnSpectrumTick(object? sender, EventArgs e)
    {
        var frame = _capture.GetLatestFrame();
        UpdateRxAudioLevel(frame);

        if (_waterfall is null) return;

        if (IsWsprMode)
        {
            PushWsprSpectrum();
            return;
        }

        _waterfall.FftSize = _spectrum.FftSize;
        const int fftN = 4096;
        if (frame.Length == 0)
        {
            var noise = new float[fftN];
            var rng = Random.Shared;
            for (int i = 0; i < noise.Length; i++)
                noise[i] = (float)((rng.NextDouble() - 0.5) * 0.002);
            _spectrum.Analyze(noise);
        }
        else
        {
            _spectrum.Analyze(frame.Length >= fftN ? frame.AsSpan(^fftN) : frame);
        }

        _waterfall.PushSpectrum(_spectrum.MagnitudesDb);
    }

    /// <summary>
    /// WSPR tones are ~1.5 Hz wide, so the 4096-point FT8 view (11.7 Hz bins) buries them in noise.
    /// A 32768-point FFT (1.46 Hz bins, one WSPR symbol long) with a short power average brings them out.
    /// </summary>
    const int WsprFftSize = 32768;
    const double WsprSpectrumIntervalMs = 250;
    readonly SpectrumAnalyzer _wsprSpectrum = new(WsprFftSize);
    readonly SpectrumAverager _wsprSpectrumAvg = new(WsprFftSize / 2, depth: 3);
    long _lastWsprSpectrumTicks;

    void PushWsprSpectrum()
    {
        if (_waterfall is null) return;

        long now = Environment.TickCount64;
        if (_lastWsprSpectrumTicks != 0 && now - _lastWsprSpectrumTicks < WsprSpectrumIntervalMs) return;
        _lastWsprSpectrumTicks = now;

        float[] audio = _capture.IsRunning
            ? _capture.CopyRecent((double)WsprFftSize / AudioCaptureService.SampleRate)
            : [];
        if (audio.Length == 0)
        {
            audio = new float[WsprFftSize];
            var rng = Random.Shared;
            for (int i = 0; i < audio.Length; i++)
                audio[i] = (float)((rng.NextDouble() - 0.5) * 0.002);
        }

        _wsprSpectrum.Analyze(audio);
        // +9 dB keeps the noise floor near the FT8-view level the waterfall AGC expects.
        var shown = _wsprSpectrumAvg.Add(_wsprSpectrum.MagnitudesDb, 9f);
        _waterfall.FftSize = WsprFftSize;
        _waterfall.PushSpectrum(shown);
    }

    double _rxLevelSmoothDb = -80;

    void UpdateRxAudioLevel(float[] frame)
    {
        if (frame.Length == 0 || !_capture.IsRunning)
        {
            _rxLevelSmoothDb = -80;
            RxLevelNorm = 0;
            RxLevelText = "IN —";
            RxLevelBrush = LevelBrush("MutedBrush", 0x8F, 0xA3, 0xBF);
            return;
        }

        double sumSq = 0;
        double peak = 0;
        for (int i = 0; i < frame.Length; i++)
        {
            double s = frame[i];
            sumSq += s * s;
            double a = Math.Abs(s);
            if (a > peak) peak = a;
        }

        double rms = Math.Sqrt(sumSq / frame.Length);
        double db = rms <= 1e-10 ? -80 : 20.0 * Math.Log10(rms);
        db = Math.Clamp(db, -80, 0);
        // Fast attack, slow decay so short peaks are visible between 40 ms ticks.
        _rxLevelSmoothDb = db >= _rxLevelSmoothDb ? db : Math.Max(db, _rxLevelSmoothDb - 0.6);
        db = _rxLevelSmoothDb;
        // Sensitive scale: −70 dBFS → empty, −10 dBFS → full. Typical FT8 band noise (−50…−30 dBFS) lands mid-bar.
        RxLevelNorm = Math.Clamp((db + 70.0) / 60.0, 0, 1);

        bool clipping = peak >= 0.99;
        RxLevelBrush = clipping || db > -12 ? LevelBrush("RxHotBrush", 0xE0, 0x4F, 0x3F)
            : db < -45 ? LevelBrush("RxLowBrush", 0xE3, 0xB3, 0x41)
            : LevelBrush("GoodBrush", 0x4F, 0xCF, 0x8A);
        RxLevelText = clipping ? $"IN {db:0} dB CLIP" : $"IN {db:0} dB";
    }

    static Brush LevelBrush(string key, byte r, byte g, byte b) =>
        Application.Current?.TryFindResource(key) as Brush
        ?? Frozen(new SolidColorBrush(Color.FromRgb(r, g, b)));

    static Brush Frozen(Brush b)
    {
        b.Freeze();
        return b;
    }

    void PreferJtdxIfAvailable()
    {
        // Prefer installer-bundled tools when settings are empty or point at a missing file.
        if (string.IsNullOrWhiteSpace(_settings.JtdxJt9Path) || !File.Exists(_settings.JtdxJt9Path))
        {
            string? found = JtdxPaths.FindJt9();
            if (!string.IsNullOrWhiteSpace(found))
            {
                _settings.JtdxJt9Path = found;
            }
        }

        if (string.IsNullOrWhiteSpace(_settings.HamlibRigctldPath) || !File.Exists(_settings.HamlibRigctldPath))
        {
            string? rig = HamlibPaths.FindRigctld();
            if (!string.IsNullOrWhiteSpace(rig))
                _settings.HamlibRigctldPath = rig;
        }
    }

    void FindJtdx()
    {
        string? path = JtdxPaths.FindJt9(_settings.JtdxJt9Path);
        if (string.IsNullOrWhiteSpace(path))
        {
            Status = "jtdxjt9.exe not found. Install JTDX (contest build recommended).";
            return;
        }

        JtdxJt9Path = path;
        Status = $"JTDX decoder: {path}";
    }

    void TriggerSlotDecode()
    {
        bool wspr = IsWsprMode;
        bool available = wspr
            ? WsprdPaths.Find() is not null
            : _jtdx.IsAvailable(_settings.JtdxJt9Path);
        if (!available)
        {
            Status = wspr
                ? "wsprd.exe not found — install WSJT-X to decode WSPR."
                : "JTDX decoder not configured — open Settings → Decoder and click Find.";
            FinishDeferredTxAfterDecode();
            return;
        }

        if (wspr ? _wsprd.IsBusy : _jtdx.IsBusy)
        {
            DateTime pendingSlot = _timing.UtcNow.AddSeconds(-(_timing.SlotSeconds > 0 ? _timing.SlotSeconds : 15));
            double pendingSec = wspr ? WsprEncoder.SlotSeconds
                : Mode.Equals("FT4", StringComparison.OrdinalIgnoreCase) ? Ft4ChannelEncoder.SlotSeconds : 15.0;
            bool ownTxSlot = !wspr && IgnoreOwnSignal && OverlapsOwnTx(pendingSlot, pendingSec);

            // Contest background can still be finishing the previous RX slot while we transmit.
            // Leave it running; the next RX slot aborts it if it has not finished.
            if (!wspr && _jtdx.IsBackgroundRunning && ownTxSlot)
            {
                AppendDecodeLog($"skip: own TX in slot={pendingSlot:HH:mm:ss}");
                FinishDeferredTxAfterDecode();
                return;
            }

            if (!wspr && _jtdx.IsBackgroundRunning)
            {
                _jtdx.CancelInFlight();
                _ = DecodeAfterBackgroundAbortAsync();
                return;
            }

            Status = $"{DecoderName} still decoding previous slot…";
            AppendDecodeLog("skip: decoder busy");
            FinishDeferredTxAfterDecode(); // don't skip our TX slot entirely
            return;
        }

        _ = DecodeWithJtdxAsync();
    }

    async Task DecodeWithJtdxAsync()
    {
        int seq = ++_jtdxDecodeSeq;
        // JustRolled fires at the start of the new slot — decode the previous period.
        DateTime slotUtc = _timing.UtcNow.AddSeconds(-(_timing.SlotSeconds > 0 ? _timing.SlotSeconds : 15));
        bool ft4 = Mode.Equals("FT4", StringComparison.OrdinalIgnoreCase);
        bool wspr = IsWsprMode;
        double slotSec = wspr ? WsprEncoder.SlotSeconds : ft4 ? Ft4ChannelEncoder.SlotSeconds : 15.0;

        if (IgnoreOwnSignal && OverlapsOwnTx(slotUtc, slotSec))
        {
            Status = "Skipped decode — we transmitted in that slot.";
            AppendDecodeLog($"skip: own TX in slot={slotUtc:HH:mm:ss}");
            FinishDeferredTxAfterDecode();
            return;
        }

        if (!_capture.IsRunning)
        {
            Status = $"{DecoderName}: Start Monitor and select the radio/VAC input device.";
            AppendDecodeLog("abort: monitor not running");
            FinishDeferredTxAfterDecode();
            return;
        }

        // Slightly longer than the period so the decoder sees the full transmission.
        float[] audio = _capture.CopyRecent(slotSec + 0.4);
        double gotSec = audio.Length / (double)AudioCaptureService.SampleRate;
        AppendDecodeLog(
            $"attempt slot={slotUtc:HH:mm:ss} buf={_capture.BufferedSeconds:0.0}s copy={gotSec:0.0}s mon={_capture.IsRunning} in={RxLevelText}");

        if (audio.Length < AudioCaptureService.SampleRate * 5)
        {
            Status =
                $"{DecoderName}: only {gotSec:0.0}s buffered (need ~{slotSec:0}s) — Start Monitor, pick VAC/radio input, wait one slot.";
            FinishDeferredTxAfterDecode();
            return;
        }

        Status = $"{DecoderName} decoding ({gotSec:0.0}s)…";
        try
        {
            var hits = wspr
                ? await _wsprd.DecodeSlotAsync(audio, _settings, slotUtc).ConfigureAwait(true)
                : await _jtdx.DecodeSlotAsync(audio, _settings, slotUtc, dxCall: DxCall, dxGrid: DxGrid)
                    .ConfigureAwait(true);
            if (seq != _jtdxDecodeSeq) return;
            AppendDecodeLog($"done hits={hits.Count}");
            string label = hits.Count == 0
                ? $"{DecoderName} — check IN level / input device"
                : DecoderName;
            PushDecodes(hits, label, slotUtc);
            if (!wspr)
                _ = PushBackgroundDecodesAsync(seq, slotUtc, _jtdx.BackgroundCompletion);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("busy", StringComparison.OrdinalIgnoreCase))
        {
            Status = $"{DecoderName} still decoding previous slot…";
            FinishDeferredTxAfterDecode();
        }
        catch (OperationCanceledException)
        {
            // disposed / shutdown
            _deferTxUntilDecode = false;
        }
        catch (Exception ex)
        {
            if (seq != _jtdxDecodeSeq) return;
            AppendDecodeLog($"error: {ex}");
            Status = $"{DecoderName} decode failed: {ex.Message}";
            FinishDeferredTxAfterDecode();
        }
    }

    async Task DecodeAfterBackgroundAbortAsync()
    {
        for (int i = 0; i < 40 && _jtdx.IsBusy; i++)
            await Task.Delay(50).ConfigureAwait(true);
        if (_jtdx.IsBusy)
        {
            AppendDecodeLog("skip: decoder busy");
            FinishDeferredTxAfterDecode();
            return;
        }
        await DecodeWithJtdxAsync().ConfigureAwait(true);
    }

    async Task PushBackgroundDecodesAsync(
        int seq,
        DateTime slotUtc,
        Task<IReadOnlyList<DecodeHit>> background)
    {
        IReadOnlyList<DecodeHit> extra;
        try
        {
            extra = await background.ConfigureAwait(true);
        }
        catch
        {
            return;
        }

        if (seq != _jtdxDecodeSeq || extra.Count == 0)
            return;

        var fresh = extra
            .Where(h => !Activity.Any(a =>
                a.Utc == h.Utc &&
                a.Hz == h.Hz &&
                string.Equals(a.Message, h.Message, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (fresh.Count == 0)
            return;

        AppendDecodeLog($"background hits={fresh.Count}");
        // Late hits may update the band list. Auto-reply only when it cannot steal
        // this slot's decode-before-TX wait, and never release that wait here.
        PushDecodes(
            fresh,
            DecoderName,
            slotUtc,
            allowAutoReply: DeferredTxAfterDecode.MayBackgroundAutoReply(IsTransmitting, _deferTxUntilDecode),
            releaseDeferredTx: false);
    }

    static void AppendDecodeLog(string line)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SignalDx", "decode");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "decode-log.txt"),
                $"{DateTime.UtcNow:HH:mm:ss.fff}Z {line}{Environment.NewLine}");
        }
        catch
        {
            // ignore
        }
    }

    void PushDecodes(
        IReadOnlyList<DecodeHit> hits,
        string engineLabel,
        DateTime utc,
        bool allowAutoReply = true,
        bool releaseDeferredTx = true)
    {
        void body()
        {
            bool callAlert = false;
            bool wantedAlert = false;
            string? wantedReason = null;
            bool autoReplied = false;
            int blockedCount = 0;
            string myCall = MyCall.Trim();
            if (IgnoreOwnSignal && myCall.Length > 0)
            {
                hits = hits
                    .Where(h => !string.Equals(h.DxCall?.Trim(), myCall, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            if (_settings.BlockedCalls.Count > 0 || _settings.BlockedContinents.Count > 0)
            {
                var visible = hits.Where(h =>
                    !CallBlockList.IsBlocked(_settings.BlockedCalls, h.DxCall) &&
                    !ContinentMap.IsBlocked(_settings.BlockedContinents, h.Country)).ToList();
                blockedCount = hits.Count - visible.Count;
                hits = visible;
            }
            foreach (var hit in hits)
            {
                MarkWorkingFlags(hit);
                string? want = _wanted.Match(hit);
                hit.IsWanted = want is not null;
                hit.IsUnverified = IsUnverifiedDecode(hit);
                if (!string.IsNullOrWhiteSpace(hit.DxCall))
                    _waterfall?.AddCallSign(hit.DxCall, hit.Hz, hit.Utc, WaterfallToneFor(hit));
                Activity.Insert(0, hit);
                if (Activity.Count > 500)
                    Activity.RemoveAt(Activity.Count - 1);

                if (hit.IsToMe)
                    callAlert = true;

                if (TryWantedAlert(hit, out string reason))
                {
                    wantedAlert = true;
                    wantedReason = $"{hit.DxCall} ({reason})";
                }

                // Auto-seq returns the correct next macro when a transmitter answers.
                // Double-click (EnableTxForStation) remains available as a manual override.
                if (IsDxFoxMode)
                {
                    if (TryFoxObserve(hit))
                        autoReplied = true;
                }
                else if (allowAutoReply && AutoSequence && TryAutoReplyToDecode(hit))
                    autoReplied = true;
            }

            UpdateRxActivityAfterNewHits(hits);
            _external.ReportDecodes(hits, _settings);
            bool playedCallAlert = callAlert && CallAlertEnabled;
            if (playedCallAlert)
                _callAlert.Play(CallAlertSoundPath);
            // Wanted audio is independent and uses its own built-in wanted-alert.wav chime.
            if (wantedAlert && WantedAlertEnabled)
            {
                string wav = WantedAlertSoundPath;
                if (playedCallAlert)
                {
                    // Let call-alert finish first so SoundPlayer doesn't cut it off.
                    _ = Task.Delay(450).ContinueWith(_ => _wantedAlert.Play(wav));
                }
                else
                {
                    _wantedAlert.Play(wav);
                }
            }
            if (wantedAlert && !string.IsNullOrWhiteSpace(wantedReason))
                Status = $"★ Wanted {wantedReason}";
            else if (!autoReplied && !_holdCq && !_deferTxUntilDecode)
                Status = $"Decoded {hits.Count} ({engineLabel}) @ {utc:HH:mm:ss} UTC" +
                         (blockedCount > 0 ? $" · {blockedCount} blocked" : "");

            // Current RX pass: key this slot now with the (possibly advanced) macro.
            // Contest background must not release the wait — it can arrive before this slot finishes decoding.
            if (releaseDeferredTx)
                FinishDeferredTxAfterDecode();
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            body();
        else
            dispatcher.BeginInvoke(body);
    }

    /// <summary>
    /// When Auto seq is on: automatically load the next TX macro if a station returns our call
    /// (CQ reply, or reply while we are working them). Returns true if FreeText/phase changed.
    /// </summary>
    bool TryAutoReplyToDecode(DecodeHit hit)
    {
        // Require an explicit address to us. Do not treat "<...> DX …" as to-me while calling a
        // hashed station — that unresolved hash is often their reply to someone else.
        if (!hit.IsToMe)
            return false;
        if (IsDecodeIgnored(hit))
            return false;

        bool midQso = _seq.Phase is QsoPhase.CallingDx or QsoPhase.SentReport
            or QsoPhase.SentRogerReport or QsoPhase.Sent73
            or QsoPhase.SendingSeventyThree;

        var qsoToken = AutoSequencer.ExtractQsoToken(hit.Message);

        // --- CQ: first grid reply only while actually calling CQ — never steal a mid-QSO. ---
        // (IsFreeTextCq alone used to let a second caller yank us off Tx2 after their R-report.)
        if ((_holdCq || _seq.Phase == QsoPhase.CallingCq) && !midQso)
        {
            if (TryAcceptCqReply(hit))
            {
                _holdCq = false;
                _signedOff = false;
                Report = FormatSnr(hit.SnrDb);
                _seq.Report = Report;
                _seq.StartCq();
                _seq.TryAdvanceFromDecode(hit.Message, _settings);
                ApplySeqToUi(hit, $"CQ answered by {_seq.DxCall} → {_seq.NextTxMessage(_settings)}");
                return true;
            }
        }

        // --- Working station sent R-xx / RRR while we are on Tx1/Tx2/Tx3 → RR73 (Tx4) ---
        if (IsDecodeFromWorkingStation(hit) &&
            (qsoToken is Ft8QsoToken.RogerReport or Ft8QsoToken.Rrr) &&
            (_seq.Phase is QsoPhase.CallingDx or QsoPhase.SentReport or QsoPhase.SentRogerReport))
        {
            if (!_seq.TryAdvanceFromDecode(hit.Message, _settings) ||
                _seq.Phase is not (QsoPhase.Sent73 or QsoPhase.Complete))
            {
                _seq.QueueRr73(
                    string.IsNullOrWhiteSpace(_seq.DxCall) ? DxCall : null,
                    DxGrid, Report);
            }
            ApplySeqToUi(hit, $"{_seq.DxCall} sent R-report → Tx4 {_seq.NextTxMessage(_settings)}");
            return true;
        }

        // --- Their 73 / RR73: first farewell from either side opens the log window ---
        if (IsDecodeFromWorkingStation(hit) &&
            (qsoToken is Ft8QsoToken.SeventyThree or Ft8QsoToken.Rr73))
        {
            var parts = Ft8MessageBuilder.UnwrapHashedTokens(hit.Message)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string their = parts.Length >= 2 ? parts[1] : DxCall;

            // We already transmitted 73/RR73. Their reply ends the QSO — do not send another farewell.
            // Still offer the log if the first farewell never opened the dialog.
            if (QsoLogPrompt.TheirReplyEndsQsoWithoutAnotherFarewell(_seq.Phase, _signedOff))
            {
                _seq.MarkComplete();
                EnableTx = false;
                _deferTxUntilDecode = false;
                PhaseLabel = _seq.Phase.ToString();
                Status = $"QSO complete with {_seq.DxCall}";
                OfferLogQsoIfNeeded($"{_seq.DxCall} sent 73 — review QSO");
                return true;
            }

            // Already queued/sent RR73 or plain 73 — reciprocal farewell ends the call.
            // Offer the log if the first farewell never opened the dialog.
            if (_seq.Phase is QsoPhase.Sent73 or QsoPhase.SendingSeventyThree)
            {
                if (!_seq.TryAdvanceFromDecode(hit.Message, _settings))
                    _seq.MarkComplete();
                ApplySeqToUi(hit, $"QSO complete with {_seq.DxCall}");
                OfferLogQsoIfNeeded($"QSO complete with {_seq.DxCall}");
                return true;
            }

            // Hound: Fox RR73 after our R+report — send 73 on the calling frequency.
            if (IsDxHoundMode && qsoToken is Ft8QsoToken.Rr73)
            {
                if (!_seq.TryAdvanceFromDecode(hit.Message, _settings))
                    _seq.SetManualPhase(QsoPhase.SendingSeventyThree, DxCall, DxGrid, Report);
                RestoreHoundCallFrequency();
                ApplySeqToUi(hit, $"{_seq.DxCall} RR73 → Tx {_seq.NextTxMessage(_settings)}");
                PromptLogQso($"{_seq.DxCall} sent RR73 — review QSO");
                return true;
            }

            // They called 73/RR73 first while we were still on Tx1–Tx3 → log once, then Tx4 RR73.
            if (qsoToken is Ft8QsoToken.SeventyThree ||
                (qsoToken is Ft8QsoToken.Rr73 &&
                 (_seq.Phase is QsoPhase.SentReport or QsoPhase.SentRogerReport or QsoPhase.CallingDx)))
            {
                if (string.IsNullOrWhiteSpace(_seq.DxCall))
                    _seq.StartWorking(
                        string.IsNullOrWhiteSpace(DxCall) ? their : DxCall,
                        DxGrid, Report, forceRestart: true);
                _seq.QueueRr73(
                    string.IsNullOrWhiteSpace(_seq.DxCall) ? their : null,
                    DxGrid, Report);
                ApplySeqToUi(hit, $"{_seq.DxCall} sent 73 → Tx4 {_seq.NextTxMessage(_settings)}");
                PromptLogQso($"{_seq.DxCall} sent 73 — review QSO");
                return true;
            }

            // Their RR73 while not mid-farewell TX → done (first farewell → one log prompt).
            if (qsoToken is Ft8QsoToken.Rr73)
            {
                _seq.MarkComplete();
                ApplySeqToUi(hit, $"QSO complete with {_seq.DxCall}");
                PromptLogQso($"{_seq.DxCall} sent RR73 — review QSO");
                return true;
            }
        }

        // --- Already working this transmitter: advance Tx2/Tx3/Tx4 from their reply ---
        if (IsDecodeFromWorkingStation(hit) && midQso)
        {
            if (!_seq.TryAdvanceFromDecode(hit.Message, _settings))
                return false;

            if (_seq.Phase is QsoPhase.SentReport or QsoPhase.SentRogerReport)
            {
                Report = FormatSnr(hit.SnrDb);
                _seq.Report = Report;
            }

            ApplySeqToUi(hit, $"{_seq.DxCall} → {_seq.Phase}: {_seq.NextTxMessage(_settings)}");
            ApplyHoundFrequencies(hit);
            if (_seq.Phase == QsoPhase.Complete)
                PromptLogQso("QSO complete");
            if (_seq.Phase == QsoPhase.SendingSeventyThree && IsDxHoundMode)
                PromptLogQso("Fox sent RR73 — review QSO");
            return true;
        }

        // --- New caller while idle/complete (Enable TX armed): auto-return their call ---
        // Never while mid-QSO — another station's grid must not yank us off Tx2/R-report.
        if (EnableTx && !midQso &&
            (_seq.Phase is QsoPhase.Idle or QsoPhase.Complete) &&
            LooksLikeIncomingCall(hit))
        {
            _signedOff = false;
            Report = FormatSnr(hit.SnrDb);
            _seq.ArmFromDecode(hit.Message, _settings, Report);
            if (string.IsNullOrWhiteSpace(_seq.DxCall))
                return false;

            // Reply in the opposite period from their transmission.
            TxEven = !IsEvenPeriod(hit.Utc);
            if (TxWatchdog.QsoProgressResets(EnableTx, AutoSequence))
                ResetTxWatchdog();
            ApplySeqToUi(hit, $"Auto-reply {_seq.DxCall} → {_seq.NextTxMessage(_settings)}");
            return true;
        }

        return false;
    }

    static bool MessageEndsWith73(string message)
    {
        var token = AutoSequencer.ExtractQsoToken(message);
        return token is Ft8QsoToken.SeventyThree or Ft8QsoToken.Rr73;
    }

    void ApplySeqToUi(DecodeHit hit, string status)
    {
        _manualTxOverride = false;
        PhaseLabel = _seq.Phase.ToString();
        if (!string.IsNullOrWhiteSpace(_seq.DxCall))
            DxCall = _seq.DxCall;
        if (!string.IsNullOrWhiteSpace(_seq.DxGrid))
            DxGrid = _seq.DxGrid;

        RxHz = hit.Hz;
        ApplyHoundFrequencies(hit);
        EnsureInRxActivity(hit);

        string? next = _seq.NextTxMessage(_settings);
        if (_seq.Phase == QsoPhase.Complete)
        {
            // Do not keep transmitting the previous macro (e.g. Tx3 Rxx) after the QSO ends.
            EnableTx = false;
            _deferTxUntilDecode = false;
            InvalidateTxAudioCache();
            Status = status;
            RefreshMacroPreviews();
            return;
        }

        if (!string.IsNullOrWhiteSpace(next))
            FreeText = next;
        EnableTx = true;
        if (TxWatchdog.QsoProgressResets(EnableTx, AutoSequence))
            ResetTxWatchdog();
        InvalidateTxAudioCache();
        PrimeTxAudioCache(FreeText);
        Status = status;
        RefreshMacroPreviews();

        // Key immediately when their 73 advanced us to RR73 (Tx4) in our period —
        // do not wait for another full even/odd cycle.
        TryStartTxNowIfOurSlot();
    }

    bool IsFreeTextCq() =>
        FreeText.StartsWith("CQ ", StringComparison.OrdinalIgnoreCase);

    /// <summary>Incoming call to us with grid, report, or Type 4 nonstandard call (someone initiating / returning).</summary>
    bool LooksLikeIncomingCall(DecodeHit hit)
    {
        string clean = Ft8MessageBuilder.UnwrapHashedTokens(hit.Message);
        var parts = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        string my = MyCall.Trim();
        if (!parts[0].Equals(my, StringComparison.OrdinalIgnoreCase))
            return false;
        if (parts[1].Equals(my, StringComparison.OrdinalIgnoreCase) || parts[1].StartsWith('<'))
            return false;

        if (parts.Length == 2)
            return Ft8MessageBuilder.LooksLikeCall(parts[1]);

        var token = AutoSequencer.ExtractQsoToken(clean);
        return token is Ft8QsoToken.Grid or Ft8QsoToken.Report or Ft8QsoToken.RogerReport;
    }

    /// <summary>True when decode is addressed to us from the station we are currently working.</summary>
    bool IsDecodeFromWorkingStation(DecodeHit hit)
    {
        string work = !string.IsNullOrWhiteSpace(_seq.DxCall) ? _seq.DxCall : DxCall;
        if (string.IsNullOrWhiteSpace(work)) return false;

        string clean = Ft8MessageBuilder.UnwrapHashedTokens(
            Ft8MessageBuilder.StripDecodeDecorations(hit.Message));
        var parts = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;

        string my = MyCall.Trim();
        string first = (Ft8MessageBuilder.UnwrapHashed(parts[0]) ?? parts[0]).Trim();
        string their = (Ft8MessageBuilder.UnwrapHashed(parts[1]) ?? parts[1]).Trim();
        if (string.IsNullOrWhiteSpace(their) || their is "<...>" or "..." || their.StartsWith('<'))
            return false;

        // Must be addressed to our call (MYCALL or resolved <MYCALL>). Never "<...>".
        if (parts[0] is "<...>" or "..." || first is "<...>" or "..." ||
            !first.Equals(my, StringComparison.OrdinalIgnoreCase))
            return false;

        if (their.Equals(work, StringComparison.OrdinalIgnoreCase))
            return true;

        // Also match decode's transmitter call if UI DX matches.
        return !string.IsNullOrWhiteSpace(hit.DxCall) &&
               hit.DxCall.Equals(work, StringComparison.OrdinalIgnoreCase) &&
               their.Equals(hit.DxCall, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when decode is a valid first reply to our CQ (grid, Type 4 compound call, or direct report).</summary>
    bool TryAcceptCqReply(DecodeHit hit)
    {
        // While CQ hold is armed, ignore decodes that predate this CQ session.
        if (_holdCq && hit.Utc < _cqSessionUtc.AddSeconds(-2))
            return false;

        string clean = Ft8MessageBuilder.UnwrapHashedTokens(hit.Message);
        var parts = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;

        string my = MyCall.Trim();
        if (!parts[0].Equals(my, StringComparison.OrdinalIgnoreCase))
            return false;

        string their = parts[1];
        if (their.Equals(my, StringComparison.OrdinalIgnoreCase) || their.StartsWith('<'))
            return false;

        if (parts.Length == 2)
            return Ft8MessageBuilder.LooksLikeCall(their);

        var token = AutoSequencer.ExtractQsoToken(clean);
        return token is Ft8QsoToken.Grid or Ft8QsoToken.Report;
    }

    const bool AllCall7DimmingEnabled = false;

    bool IsUnverifiedDecode(DecodeHit hit)
    {
        if (!AllCall7DimmingEnabled || IsWsprMode) return false;
        string call = hit.DxCall?.Trim() ?? "";
        if (call.Length == 0) return false;
        if (call.Equals(MyCall?.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (call.Equals(DxCall?.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        return !KnownCallsigns.Contains(call);
    }

    /// <summary>
    /// Waterfall green is only the station we are calling right now.
    /// A station that called us, a stale DX call, or a QSO that never started does not qualify.
    /// </summary>
    CallSignTone WaterfallToneFor(DecodeHit hit)
    {
        if (hit.IsWanted) return CallSignTone.Wanted;
        if (!IsActiveDirectedQso()) return CallSignTone.Normal;

        string work = _seq.DxCall.Trim();
        string theirs = hit.DxCall?.Trim() ?? "";
        return theirs.Equals(work, StringComparison.OrdinalIgnoreCase)
            ? CallSignTone.Active
            : CallSignTone.Normal;
    }

    bool IsActiveDirectedQso() =>
        !string.IsNullOrWhiteSpace(_seq.DxCall) &&
        _seq.Phase is QsoPhase.CallingDx or QsoPhase.SentReport or QsoPhase.SentRogerReport
            or QsoPhase.Sent73 or QsoPhase.SendingSeventyThree;

    void MarkWorkingFlags(DecodeHit hit)
    {
        hit.IsPreviouslyWorked = _workedCalls.Contains(hit.DxCall);

        string work = ActiveQsoCall;
        hit.IsWorking = work.Length > 0 &&
            !string.IsNullOrWhiteSpace(hit.DxCall) &&
            hit.DxCall.Trim().Equals(work, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Call of the station in a live directed QSO, or empty. Drives green rows in the activity panes.</summary>
    public string ActiveQsoCall => IsActiveDirectedQso() ? _seq.DxCall.Trim() : "";

    void PushLocalTxDecode(string message, int? hz = null)
    {
        var parsed = Ft8MessageBuilder.Parse(message);
        // Flag / DxCall on Band Activity = transmitter. For our own TX that is MyCall —
        // never the DX we're addressing (ViewModel.DxCall), which was painting the called
        // station's flag on outbound rows.
        string? txCall = !string.IsNullOrWhiteSpace(MyCall) ? MyCall.Trim().ToUpperInvariant() : parsed.DxCall;
        string? txGrid = MyGrid;
        if (!string.IsNullOrWhiteSpace(txGrid) && txGrid.Length > 4)
            txGrid = txGrid[..4];
        var (country, state) = StationLocation.FromCallAndGrid(txCall, MyGrid);
        // Distance still toward the DX we're working (if any).
        string? distGrid = string.IsNullOrWhiteSpace(DxGrid) ? parsed.DxGrid : DxGrid;
        var hit = new DecodeHit
        {
            Utc = DateTime.UtcNow,
            Mode = Mode,
            Hz = hz ?? TxHz,
            SnrDb = 0,
            Dt = 0,
            Message = $"→ {message}",
            DxCall = txCall,
            DxGrid = txGrid,
            Country = country,
            State = state,
            IsNew = false,
            IsCq = parsed.IsCq,
            IsToMe = false,
            IsWorking = true, // our TX — shown green in RX (calling CQ / a station)
            IsPreviouslyWorked = _workedCalls.Contains(txCall),
            DistanceMiles = Maidenhead.DistanceMiles(MyGrid, distGrid) is double mi ? Math.Round(mi) : null
        };

        Activity.Insert(0, hit);
        if (Activity.Count > 500)
            Activity.RemoveAt(Activity.Count - 1);

        // RX pane already includes TX-frequency rows so outbound calls stay visible while split.
        UpdateRxActivityAfterNewHits([hit]);
    }

    void UpdateRxActivityAfterNewHits(IReadOnlyList<DecodeHit> hits)
    {
        if (_rxHistorySuppressed)
        {
            // Only show traffic that arrived after Clear — do not pull old Band Activity rows back in.
            foreach (var hit in hits)
            {
                if (!MatchesRxPane(hit)) continue;
                if (RxActivity.Contains(hit)) continue;
                RxActivity.Insert(0, hit);
                if (RxActivity.Count > 80)
                    RxActivity.RemoveAt(RxActivity.Count - 1);
            }
            return;
        }

        RebuildRxFilter();
    }

    /// <summary>
    /// RX pane: near Rx/Tx audio, plus anything addressed to us (CQ replies often land off our Tx Hz),
    /// plus traffic involving the station we are working.
    /// </summary>
    bool MatchesRxPane(DecodeHit hit)
    {
        if (Math.Abs(hit.Hz - RxHz) <= 50)
            return true;
        if (hit.IsToMe)
            return true;

        // Our own outbound rows always stay. Other stations only show near Rx/Tx audio or when
        // they call us — the station being worked is NOT pulled back in by call sign, so a
        // cleared pane stays clear after a failed call.
        if (hit.Message.StartsWith('→'))
            return true;
        bool qsoLive = EnableTx || _holdCq || IsActiveDirectedQso();
        return Math.Abs(hit.Hz - TxHz) <= 50 && qsoLive;
    }

    /// <summary>Force a decode into the RX pane (CQ reply / working station), even after Clear.</summary>
    void EnsureInRxActivity(DecodeHit hit)
    {
        if (!RxActivity.Contains(hit))
        {
            RxActivity.Insert(0, hit);
            if (RxActivity.Count > 80)
                RxActivity.RemoveAt(RxActivity.Count - 1);
        }

        // Highlight quietly — do not run ApplySelectedDecode / StartWorking.
        _selectedRxDecode = hit;
        Raise(nameof(SelectedRxDecode));
    }

    void RebuildRxFilter()
    {
        if (_rxHistorySuppressed)
            return;

        // Clear selection first — clearing ItemsSource while SelectedItem is set can crash WPF DataGrid automation.
        DecodeHit? keep = _selectedRxDecode;
        SelectedRxDecode = null;
        RxActivity.Clear();
        // Near Rx/Tx Hz, calls-to-me, and working-station traffic.
        foreach (var h in Activity.Where(MatchesRxPane).Take(80))
            RxActivity.Add(h);
        if (keep is not null && RxActivity.Contains(keep))
            _selectedRxDecode = keep; // restore quietly without re-running ApplySelectedDecode
        Raise(nameof(SelectedRxDecode));
    }

    void SyncSequencerForManualMacro(TxMacro macro, string msg)
    {
        QsoPhase? phase = macro.Kind switch
        {
            TxMacroKind.Report => QsoPhase.CallingDx,
            TxMacroKind.RReport => QsoPhase.SentReport,
            TxMacroKind.Rrr => QsoPhase.SentRogerReport,
            TxMacroKind.SeventyThree => QsoPhase.Sent73,
            TxMacroKind.FreeText when AutoSequencer.ExtractQsoToken(msg) == Ft8QsoToken.SeventyThree
                => QsoPhase.SendingSeventyThree,
            _ => null
        };

        if (phase is QsoPhase p)
        {
            _manualTxOverride = false;
            _seq.SetManualPhase(p, DxCall, DxGrid, Report);
            PhaseLabel = _seq.Phase.ToString();
        }
        else
        {
            _manualTxOverride = true;
        }
    }

    void SendMacro(MacroDisplayItem? item)
    {
        if (item is null) return;
        var macro = item.Macro;
        string msg = macro.Kind == TxMacroKind.FreeText && !string.IsNullOrWhiteSpace(FreeText)
            ? FreeText
            : Ft8MessageBuilder.Build(macro.Template, _settings, DxCall, Report);

        bool isCq = (macro.Kind is TxMacroKind.Cq or TxMacroKind.Custom) &&
                    msg.StartsWith("CQ ", StringComparison.OrdinalIgnoreCase);
        if (isCq && IsDxHoundMode)
        {
            Status = "Hound mode — call the Fox, do not call CQ.";
            return;
        }

        if (!EnableTx)
        {
            if (isCq)
            {
                _settings.CqTemplate = string.IsNullOrWhiteSpace(macro.Template)
                    ? "CQ {mycall} {mygrid}"
                    : macro.Template.Trim();
                SaveSettingsNow();
                _manualTxOverride = false;
            }
            else
            {
                SyncSequencerForManualMacro(macro, msg);
            }
            _holdCq = false;
            FreeText = msg;
            Status = $"Macro loaded (TX off) → {msg}";
            return;
        }

        // CQ / CQ DX / CQ EU: arm CQ-hold and clear the prior DX so the next slot
        // does not fall back to AutoSequence calling the previous station.
        if (isCq)
        {
            _settings.CqTemplate = string.IsNullOrWhiteSpace(macro.Template)
                ? "CQ {mycall} {mygrid}"
                : macro.Template.Trim();
            SaveSettingsNow();
            ArmCqHold();
            // Never key a full cycle mid-period — that bleeds into the next sequence.
            if (TryStartTxNowIfOurSlot())
                return;
            string period = TxEven ? "even" : "odd";
            Status = $"CQ hold ON ({period}) → {FreeText}";
            return;
        }

        _holdCq = false;
        SyncSequencerForManualMacro(macro, msg);
        FreeText = msg;
        InvalidateTxAudioCache();
        PrimeTxAudioCache(msg);
        if (TryStartTxNowIfOurSlot())
            return;

        string waitPeriod = TxEven ? "even" : "odd";
        Status = $"TX armed ({waitPeriod}) → {msg}";
    }

    void RefreshMacroPreviews()
    {
        foreach (var item in Macros)
            item.Refresh(_settings, DxCall, Report, FreeText);
    }

    void RebuildMacroList()
    {
        Macros.Clear();
        foreach (var m in Ft8MessageBuilder.DefaultMacros)
            Macros.Add(new MacroDisplayItem(m));
        foreach (var entry in _settings.CustomMacros ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.Template)) continue;
            Macros.Add(new MacroDisplayItem(Ft8MessageBuilder.ToTxMacro(entry)));
        }
        RefreshMacroPreviews();
    }

    string BuildCqMessage() =>
        Ft8MessageBuilder.Build(
            string.IsNullOrWhiteSpace(_settings.CqTemplate) ? "CQ {mycall} {mygrid}" : _settings.CqTemplate,
            _settings, "", Report);

    void AddCustomMacro()
    {
        string label = (NewCustomMacroLabel ?? "").Trim();
        string template = (NewCustomMacroTemplate ?? "").Trim();
        if (string.IsNullOrWhiteSpace(template))
        {
            Status = "Custom macro needs a template (e.g. CQ DX {mycall} {mygrid})";
            return;
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            // First token(s) before placeholders → label
            label = template
                .Replace("{mycall}", "", StringComparison.OrdinalIgnoreCase)
                .Replace("{mygrid}", "", StringComparison.OrdinalIgnoreCase)
                .Replace("{dxcall}", "", StringComparison.OrdinalIgnoreCase)
                .Replace("{snr}", "", StringComparison.OrdinalIgnoreCase)
                .Trim();
            if (string.IsNullOrWhiteSpace(label)) label = "Custom";
        }

        _settings.CustomMacros ??= [];
        var entry = new CustomMacroEntry
        {
            Label = label.ToUpperInvariant(),
            Template = template
        };
        _settings.CustomMacros.Add(entry);
        Macros.Add(new MacroDisplayItem(Ft8MessageBuilder.ToTxMacro(entry)));
        RefreshMacroPreviews();
        SaveSettingsNow();
        Status = $"Custom macro added → {label}: {Ft8MessageBuilder.Build(template, _settings, DxCall, Report)}";
        // Keep the add row usable — blanking it made Add→Remove feel like the slot vanished.
        ResetCustomMacroEditor();
    }

    void RemoveCustomMacro(MacroDisplayItem? item)
    {
        if (item is null || !item.IsCustom || string.IsNullOrWhiteSpace(item.CustomId)) return;
        string label = item.Label ?? "";
        string template = item.Macro.Template ?? "";
        _settings.CustomMacros?.RemoveAll(m => m.Id == item.CustomId);
        Macros.Remove(item);
        SaveSettingsNow();
        // Put the removed macro back in the editor so the add row is not left empty.
        NewCustomMacroLabel = label;
        NewCustomMacroTemplate = template;
        Status = $"Removed custom macro → {label}";
    }

    void ResetCustomMacroEditor()
    {
        NewCustomMacroLabel = "CQ DX";
        NewCustomMacroTemplate = "CQ DX {mycall} {mygrid}";
    }

    /// <summary>Rebuild FreeText from standard WSJT-X-style templates for the current DX/phase.</summary>
    void ResetTxMacros()
    {
        _manualTxOverride = false;
        string? next = _seq.NextTxMessage(_settings);
        if (!string.IsNullOrWhiteSpace(next))
        {
            FreeText = next;
            PhaseLabel = _seq.Phase.ToString();
            Status = $"TX macros reset → {FreeText}";
            return;
        }

        if (!string.IsNullOrWhiteSpace(DxCall))
        {
            FreeText = Ft8MessageBuilder.Build("{dxcall} {mycall} {mygrid}", _settings, DxCall, Report);
            Status = $"TX macros reset → {FreeText}";
            return;
        }

        FreeText = BuildCqMessage();
        Status = $"TX macros reset → {FreeText}";
    }

    /// <summary>Operator typed a callsign — load it into macros / sequencer (Tx1 grid call).</summary>
    void ApplyManualDxCall()
    {
        string call = (DxCall ?? "").Trim().ToUpperInvariant();
        string grid = (DxGrid ?? "").Trim().ToUpperInvariant();
        DxCall = call;
        DxGrid = grid;

        if (string.IsNullOrWhiteSpace(call))
        {
            Status = "Enter a DX callsign for macros";
            return;
        }

        _holdCq = false;
        _manualTxOverride = false;
        _qsoLogPrompted = false;
        _signedOff = false;
        _qsoStartUtc = DateTime.UtcNow;
        _seq.StartWorking(call, grid, Report, forceRestart: true);
        PhaseLabel = _seq.Phase.ToString();
        FreeText = _seq.NextTxMessage(_settings) ??
                   Ft8MessageBuilder.Build("{dxcall} {mycall} {mygrid}", _settings, call, Report);
        InvalidateTxAudioCache();
        PrimeTxAudioCache(FreeText);
        RefreshMacroPreviews();
        Status = $"Manual DX → {call}  ({FreeText})";
    }

    void InvalidateTxAudioCache()
    {
        _txAudioCache = null;
        _txAudioCacheKey = null;
    }

    string TxAudioCacheKey(string message) =>
        $"{Mode}|{TxHz}|{message.Trim().ToUpperInvariant()}";

    void PrimeTxAudioCache(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string key = TxAudioCacheKey(message);
        if (_txAudioCache is not null && _txAudioCacheKey == key) return;

        try
        {
            if (IsWsprMode)
            {
                if (!TryParseWsprMessage(message, out string call, out string grid, out int dbm))
                {
                    call = MyCall;
                    string g = (MyGrid ?? "FN42").Trim().ToUpperInvariant();
                    grid = g.Length > 4 ? g[..4] : g;
                    dbm = WsprEncoder.SnapPower(_settings.WsprPowerDbm);
                }
                _txAudioCache = WsprToneGenerator.Generate(call, grid, dbm, TxHz, drive01: 1.0);
            }
            else
            {
                double seconds = Mode.Equals("FT4", StringComparison.OrdinalIgnoreCase)
                    ? Ft4ChannelEncoder.TxDurationSec
                    : 12.64;
                string? encoderExe = Mode.Equals("FT4", StringComparison.OrdinalIgnoreCase)
                    ? Ft8CodePaths.FindFt4Code() ?? Ft8CodePaths.FindFt8Code()
                    : Ft8CodePaths.FindFt8Code();
                _txAudioCache = Ft8ToneGenerator.Generate(
                    message.Trim(), TxHz, seconds, drive01: 1.0, mode: Mode, codeExeHint: encoderExe);
            }
            _txAudioCacheKey = key;
        }
        catch
        {
            InvalidateTxAudioCache();
        }
    }

    async Task ToggleTuneAsync()
    {
        if (IsTuning)
        {
            await StopTuneAsync("Tune stopped.");
            return;
        }

        if (IsTransmitting) return;

        IsTuning = true;
        IsTransmitting = true;
        _tuneCts?.Cancel();
        _tuneCts?.Dispose();
        _tuneCts = new CancellationTokenSource();
        var ct = _tuneCts.Token;

        try
        {
            float drive = (float)Math.Clamp(TxDrivePercent / 100.0, 0, 1);
            // Up to 60s continuous carrier at Tx Hz for SWR / ALC.
            float[] audio = Ft8ToneGenerator.GenerateConstantTone(TxHz, seconds: 60, drive01: 1.0);

            int outIdx = OutputDevices.Count == 0 ? -1 : SelectedOutputIndex;
            string? outNamePref = string.IsNullOrWhiteSpace(_settings.OutputDeviceName)
                ? (outIdx >= 0 && outIdx < OutputDevices.Count ? OutputDevices[outIdx] : null)
                : _settings.OutputDeviceName;

            await EnsureDigiModeAsync();
            float playGain = drive;
            _playback.PlayMono(
                audio,
                AudioCaptureService.SampleRate,
                outIdx,
                volume01: playGain,
                preferredName: outNamePref,
                preferredId: _settings.OutputDeviceId);
            await Task.Delay(80, ct);
            if (!_playback.IsPlaying)
                throw new InvalidOperationException("Tune audio did not start — check Out device.");

            await _cat.SetPttAsync(true, CatPttEnabled);
            Status = $"TUNE {TxHz} Hz — max 60s (Tune or Halt to stop)";

            await Task.Delay(TimeSpan.FromSeconds(60), ct);
            await StopTuneAsync("Tune ended (60s).");
        }
        catch (OperationCanceledException)
        {
            // Stopped by user (Tune toggle / Halt).
        }
        catch (Exception ex)
        {
            Status = $"Tune failed: {ex.Message}";
            await StopTuneAsync(null);
        }
    }

    async Task StopTuneAsync(string? status)
    {
        try { _tuneCts?.Cancel(); } catch { /* ignore */ }
        try { _tuneCts?.Dispose(); } catch { /* ignore */ }
        _tuneCts = null;

        _playback.Stop();
        try { await _cat.SetPttAsync(false, CatPttEnabled); } catch { /* ignore */ }

        bool wasTuning = IsTuning;
        IsTuning = false;
        IsTransmitting = false;
        if (status is not null)
            Status = status;
        else if (wasTuning && string.IsNullOrWhiteSpace(Status))
            Status = "Tune stopped.";
        CommandManager.InvalidateRequerySuggested();
    }

    async Task TransmitMessageAsync(string message)
    {
        if (_txWatchdog.Tripped) return;
        if (IsDxFoxMode)
        {
            await TransmitFoxAsync();
            return;
        }
        if (IsTransmitting || IsTuning) return;
        IsTransmitting = true;
        _qsoStartUtc ??= DateTime.UtcNow;
        bool promptLogAfterTx = false;
        try
        {
            message = (message ?? "").Trim();
            if (message.StartsWith('→'))
                message = message.TrimStart('→', ' ').Trim();

            _seq.RecordTransmitted(message);
            NoteWatchdogTxMessage(message);

            // Show the outbound call in Band/RX activity at the TX frequency.
            PushLocalTxDecode(message);

            bool wspr = IsWsprMode;
            double seconds = wspr
                ? WsprEncoder.SignalDurationSec + WsprEncoder.LeadInSec
                : Mode.Equals("FT4", StringComparison.OrdinalIgnoreCase)
                    ? Ft4ChannelEncoder.TxDurationSec
                    : 12.64;

            // Cap TX to the remainder of this period so audio/PTT never spill
            // a full cycle into the next sequence.
            _timing.Tick(DateTime.UtcNow);
            int startSlot = _timing.SlotIndex;
            double remaining = Math.Max(0, _timing.SlotSeconds - _timing.SecondsIntoSlot - 0.05);
            double holdSec = Math.Min(seconds + 0.2, remaining);
            double minHold = wspr ? WsprEncoder.SignalDurationSec * 0.95 : 1.0;
            if (holdSec < minHold)
            {
                Status = "TX skipped — too late in this period (armed for next)";
                AppendTxLog($"TX SKIP late into={_timing.SecondsIntoSlot:0.00}s remain={remaining:0.00}s");
                return;
            }

            float drive = (float)Math.Clamp(TxDrivePercent / 100.0, 0, 1);
            string? encoderExe = wspr
                ? null
                : Mode.Equals("FT4", StringComparison.OrdinalIgnoreCase)
                    ? Ft8CodePaths.FindFt4Code() ?? Ft8CodePaths.FindFt8Code()
                    : Ft8CodePaths.FindFt8Code();
            string cacheKey = TxAudioCacheKey(message);
            float[] audio;
            try
            {
                if (_txAudioCache is not null && _txAudioCacheKey == cacheKey)
                {
                    audio = _txAudioCache;
                }
                else if (wspr)
                {
                    if (!TryParseWsprMessage(message, out string call, out string grid, out int dbm))
                    {
                        call = MyCall;
                        string g = (MyGrid ?? "FN42").Trim().ToUpperInvariant();
                        grid = g.Length > 4 ? g[..4] : g;
                        dbm = WsprEncoder.SnapPower(_settings.WsprPowerDbm);
                        message = WsprEncoder.FormatMessage(call, grid, dbm);
                    }
                    audio = WsprToneGenerator.Generate(call, grid, dbm, TxHz, drive01: 1.0);
                    _txAudioCache = audio;
                    _txAudioCacheKey = cacheKey;
                }
                else
                {
                    // Real FT8/FT4 channel symbols via WSJT-X ft8code/ft4code.
                    audio = Ft8ToneGenerator.Generate(
                        message, TxHz, seconds, drive01: 1.0, mode: Mode, codeExeHint: encoderExe);
                    _txAudioCache = audio;
                    _txAudioCacheKey = cacheKey;
                }
            }
            catch (Exception ex)
            {
                Status = $"TX encode failed: {ex.Message}";
                return;
            }

            int outIdx = OutputDevices.Count == 0 ? -1 : SelectedOutputIndex;
            string? outNamePref = string.IsNullOrWhiteSpace(_settings.OutputDeviceName)
                ? (outIdx >= 0 && outIdx < OutputDevices.Count ? OutputDevices[outIdx] : null)
                : _settings.OutputDeviceName;
            string encName = wspr
                ? "wspr-enc"
                : Mode.Equals("FT4", StringComparison.OrdinalIgnoreCase) &&
                  Ft8CodePaths.FindFt4Code() is null
                    ? "ft8code+ft4"
                    : string.IsNullOrEmpty(encoderExe) ? "?" : Path.GetFileName(encoderExe);
            float peak = 0;
            for (int i = 0; i < audio.Length; i += 32)
            {
                float a = Math.Abs(audio[i]);
                if (a > peak) peak = a;
            }

            // Do not re-push Drive to CAT here: it would overwrite a radio/HRD level set by hand.
            ApplyDriveToAlcMeter();

            // USB digi radios (FT-710 etc.) need DATA-U / PKTUSB — plain USB often keys RF with no USB audio.
            string digiMode = await EnsureDigiModeAsync();

            // Start USB audio first so the codec stream is running, then key PTT.
            // Use Drive exactly so a level set for clean ALC holds on the next TX.
            float playGain = drive;
            _playback.PlayMono(
                audio,
                AudioCaptureService.SampleRate,
                outIdx,
                volume01: playGain,
                preferredName: outNamePref,
                preferredId: _settings.OutputDeviceId);
            await Task.Delay(80);
            if (!_playback.IsPlaying)
                throw new InvalidOperationException(
                    $"Audio did not start on '{_playback.ActiveDeviceName ?? outNamePref ?? "?"}'. Check Out device.");

            await _cat.SetPttAsync(true, CatPttEnabled);

            // Never adopt a fallback speaker as the saved TX output.
            if (!string.IsNullOrWhiteSpace(_playback.ActiveDeviceName) &&
                (string.IsNullOrWhiteSpace(_settings.OutputDeviceName) ||
                 _playback.ActiveDeviceName.Equals(_settings.OutputDeviceName, StringComparison.OrdinalIgnoreCase) ||
                 _playback.ActiveDeviceName.Contains(_settings.OutputDeviceName, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.OutputDeviceName = _playback.ActiveDeviceName;
                int match = OutputDevices.ToList().FindIndex(n =>
                    n.Equals(_playback.ActiveDeviceName, StringComparison.OrdinalIgnoreCase));
                if (match >= 0)
                    _settings.OutputDeviceIndex = match;
            }

            string txWarn = wspr
                ? (TxHz is < 1400 or > 1600
                    ? $"  ⚠ Tx {TxHz} Hz is outside typical WSPR audio (use ~1400–1600)"
                    : "")
                : IsDxFoxMode
                    ? (TxHz is < 300 or > 900
                        ? $"  ⚠ Fox Tx {TxHz} Hz should sit in 300–900"
                        : "")
                    : IsDxHoundMode
                        ? (TxHz < 1000 && _seq.Phase is not QsoPhase.SentRogerReport
                            ? $"  ⚠ Hound call Tx {TxHz} Hz should be 1000–4000"
                            : "")
                        : (TxHz is < 500 or > 2500
                            ? $"  ⚠ Tx {TxHz} Hz is outside typical FT8 activity (use ~1000–2000)"
                            : "");
            Status =
                $"TX: {message} @ {TxHz} Hz → {_playback.ActiveDeviceName}  " +
                $"mode {digiMode}  drive {_settings.TxDrivePercent}% peak {peak * playGain:0.00}  [{encName}]{txWarn}";
            AppendTxLog(
                $"TX ok msg='{message}' txHz={TxHz} out='{_playback.ActiveDeviceName}' mode={digiMode} " +
                $"drive={_settings.TxDrivePercent}% peak={peak * playGain:0.00} enc={encName} hold={holdSec:0.00}s");

            await HoldTxUntilAsync(holdSec, startSlot);
            if (!wspr && !IsDxFoxMode && IsSeventyThreeSignOff(message))
            {
                _signedOff = true;
                EndQsoAfterSeventyThree();
            }
            if (!wspr && IsDxHoundMode &&
                _seq.Phase is QsoPhase.SendingSeventyThree &&
                IsSeventyThreeMessage(message))
                RestoreHoundCallFrequency();
            // After our 73/RR73, offer the log if the exchange completed and the dialog never opened.
            if (!wspr &&
                QsoLogPrompt.ShouldOfferAfterOurFarewellTx(_qsoLogPrompted, DxCall, message))
                promptLogAfterTx = true;
        }
        catch (Exception ex)
        {
            Status = $"TX failed: {ex.Message}";
            AppendTxLog($"TX FAIL: {ex.Message}");
        }
        finally
        {
            _playback.Stop();
            await _cat.SetPttAsync(false, CatPttEnabled);
            IsTransmitting = false;
            // Keep DRV meter showing the slider so it still feels adjustable when idle.
            ApplyDriveToAlcMeter();
            if (promptLogAfterTx)
                PromptLogQso("73 sent — review QSO");
        }
    }

    /// <summary>
    /// Keep PTT/audio for at most <paramref name="holdSec"/>, but unkey immediately if Halt
    /// is pressed or the FT8/FT4 period rolls into the next sequence.
    /// </summary>
    async Task HoldTxUntilAsync(double holdSec, int startSlotIndex)
    {
        var endUtc = DateTime.UtcNow.AddSeconds(Math.Max(0.05, holdSec));
        while (IsTransmitting && DateTime.UtcNow < endUtc)
        {
            _timing.Tick(DateTime.UtcNow);
            if (_timing.SlotIndex != startSlotIndex)
                break;
            double remainMs = (endUtc - DateTime.UtcNow).TotalMilliseconds;
            if (remainMs <= 0) break;
            await Task.Delay((int)Math.Min(40, remainMs));
        }
    }

    static bool IsSeventyThreeSignOff(string message)
    {
        var parts = message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 &&
               (parts[^1].Equals("73", StringComparison.OrdinalIgnoreCase) ||
                parts[^1].Equals("RR73", StringComparison.OrdinalIgnoreCase));
    }

    void EndQsoAfterSeventyThree()
    {
        _holdCq = false;
        _deferTxUntilDecode = false;
        _seq.MarkComplete();
        EnableTx = false;
        PhaseLabel = _seq.Phase.ToString();
        Status = "73 sent — QSO ended, TX stopped";
    }

    static bool IsSeventyThreeMessage(string message)
    {
        var parts = message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        string last = parts[^1].Trim().ToUpperInvariant();
        return last is "73" or "RR73";
    }

    /// <summary>
    /// Keep the radio in DATA-U / PKTUSB / DIGU. Plain USB/LSB breaks USB-audio digi on many rigs
    /// and is what band/VFO changes often fall back to.
    /// </summary>
    async Task<string> EnsureDigiModeAsync()
    {
        if (!_cat.IsConnected)
            return LooksDigiMode(HamlibMode) ? HamlibMode : "DATA-U";

        _lastDigiModeForceUtc = DateTime.UtcNow;
        var digiFirst = new List<string>();
        if (LooksDigiMode(HamlibMode))
            digiFirst.Add(HamlibMode.Trim());
        digiFirst.AddRange(["DATA-U", "PKTUSB", "DIGU", "USB-D", "DATA-USB", "USB-DATA"]);

        foreach (var mode in digiFirst.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                await _cat.SetModeAsync(mode);
                HamlibMode = mode;
                return mode;
            }
            catch
            {
                // try next label — HRD/rig naming varies
            }
        }

        return LooksDigiMode(HamlibMode) ? HamlibMode : "DATA-U";
    }

    static void AppendTxLog(string line)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SignalDx");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "tx-log.txt"),
                $"{DateTime.UtcNow:HH:mm:ss.fff}Z {line}{Environment.NewLine}");
        }
        catch
        {
            // ignore
        }
    }

    void TickTxWatchdog(DateTime utcNow)
    {
        int minute = (int)(utcNow.Ticks / TimeSpan.TicksPerMinute);
        if (_watchdogUtcMinute < 0)
            _watchdogUtcMinute = minute;
        else if (minute != _watchdogUtcMinute)
        {
            _watchdogUtcMinute = minute;
            DateTime? lastTxEnd = _lastTxEndUtc == DateTime.MinValue ? null : _lastTxEndUtc;
            _txWatchdog.OnUtcMinute(IsWsprMode, Mode, utcNow, lastTxEnd, IsTransmitting || IsTuning);
            RefreshWatchdogUi();
        }

        if (_watchdogUtcSecond == utcNow.Second)
            return;
        _watchdogUtcSecond = utcNow.Second;
        if (_txWatchdog.ShouldTrip(IsWsprMode, IsTransmitting || IsTuning))
            TripTxWatchdog();
    }

    void NoteWatchdogTxMessage(string? message)
    {
        string text = (message ?? "").Trim();
        if (text.Length == 0) return;
        // JTDX resets when a different message starts transmitting (CQ repeats do not reset).
        if (_txWatchdog.IsActive(IsWsprMode) &&
            !string.Equals(text, _lastWatchdogTxMessage, StringComparison.Ordinal))
            ResetTxWatchdog();
        _lastWatchdogTxMessage = text;
    }

    void ResetTxWatchdog()
    {
        bool wasTripped = _txWatchdog.Tripped;
        _txWatchdog.Reset();
        RefreshWatchdogUi();
        if (wasTripped)
            PushWsjtxStatus();
    }

    void RefreshWatchdogUi()
    {
        WatchdogLabelVisible = _txWatchdog.IsActive(IsWsprMode);
        WatchdogLabel = _txWatchdog.Label(IsWsprMode);
        WatchdogTripped = _txWatchdog.Tripped;
    }

    void TripTxWatchdog()
    {
        if (_txWatchdog.Tripped) return;
        _txWatchdog.Trip();
        // JTDX waits until the current over ends, then turns Enable TX off so the next period cannot key.
        if (_settings.EnableTx)
        {
            _settings.EnableTx = false;
            Raise(nameof(EnableTx));
        }
        _deferTxUntilDecode = false;
        RefreshWatchdogUi();
        ShowStatus(TxWatchdog.ExpiredStatus);
        PushWsjtxStatus();
    }

    async Task HaltTxAsync()
    {
        if (IsTuning)
        {
            await StopTuneAsync("Tune halted.");
            return;
        }

        _playback.Stop();
        await _cat.SetPttAsync(false, CatPttEnabled);
        IsTransmitting = false;
        Status = "TX halted.";
    }

    async Task LookupQrzAsync(string? callsign, bool openBrowser)
    {
        string call = QrzLookupClient.NormalizeCall(callsign);
        if (string.IsNullOrEmpty(call))
        {
            QrzInfoText = "";
            return;
        }

        if (openBrowser)
            OpenQrzInBrowser(call);

        int seq = ++_qrzLookupSeq;
        QrzInfoText = $"QRZ… {call}";
        var (ok, info, msg) = await _qrzLookup.LookupAsync(call, QrzUsername, QrzPassword);
        if (seq != _qrzLookupSeq) return;

        if (ok && info is not null)
        {
            QrzInfoText = info.Summary;
            if (QrzFillGrid && string.IsNullOrWhiteSpace(DxGrid) && !string.IsNullOrWhiteSpace(info.Grid))
                DxGrid = info.Grid!;
            Status = $"QRZ: {info.Summary}";
        }
        else
        {
            QrzInfoText = string.IsNullOrWhiteSpace(msg) ? $"QRZ: {call}" : msg;
            if (msg.Contains("username/password", StringComparison.OrdinalIgnoreCase))
                Status = "Set QRZ username/password in Settings → External Connections for call lookup";
        }
    }

    static void OpenQrzInBrowser(string? callsign)
    {
        OpenExternalUrl(QrzLookupClient.BrowserUrl(callsign ?? ""));
    }

    void OpenHowtoGuide()
    {
        // Prefer bundled PDF, then markdown, then GitHub.
        if (TryOpenBundledDoc("SignalDx-HOWTO.pdf") ||
            TryOpenBundledDoc("HOWTO.md"))
        {
            Status = "Opened how-to guide";
            return;
        }

        OpenExternalUrl(AppInfo.HowtoUrl);
        Status = "Opened how-to guide online";
    }

    void OpenReadme()
    {
        if (TryOpenBundledDoc("README.md"))
        {
            Status = "Opened README";
            return;
        }

        OpenExternalUrl(AppInfo.ReadmeUrl);
        Status = "Opened README online";
    }

    static bool TryOpenBundledDoc(string fileName)
    {
        string? path = FindBundledDoc(fileName);
        if (path is null) return false;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    static string? FindBundledDoc(string fileName)
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Docs", fileName),
            Path.Combine(baseDir, fileName),
            // Dev / repo layout when running from bin\...
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "docs", fileName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", fileName)),
        ];
        foreach (string c in candidates)
        {
            try
            {
                if (File.Exists(c)) return c;
            }
            catch
            {
                // ignore
            }
        }
        return null;
    }

    static void OpenExternalUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // ignore
        }
    }

    async Task CheckForUpdatesAfterStartupDelayAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            if (_disposed || !CheckForUpdatesOnStartup) return;
            await CheckForUpdatesAsync(userInitiated: false);
        }
        catch
        {
            // Silent on startup — never interrupt operating.
        }
    }

    async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (IsCheckingForUpdates || IsDownloadingUpdate) return;
        IsCheckingForUpdates = true;
        if (userInitiated)
            UpdateStatusText = "Checking GitHub Releases…";

        try
        {
            var result = await _updater.CheckLatestAsync(AppInfo.Version);
            if (!result.Ok)
            {
                if (userInitiated)
                {
                    UpdateStatusText = result.Message;
                    Status = result.Message;
                }
                return;
            }

            if (result.UpdateAvailable && result.Release is not null)
            {
                _availableUpdate = result.Release;
                string ver = UpdateCheckService.FormatVersion(result.Release.Version);
                UpdateBadgeText = $"Update {ver}";
                UpdateStatusText = result.Message;
                UpdateReleaseNotes = string.IsNullOrWhiteSpace(result.Release.ReleaseNotes)
                    ? $"Signal DX {ver} is ready to install."
                    : result.Release.ReleaseNotes.Trim();
                UpdateAvailable = true;
                Status = $"Update available: Signal DX {ver} (click Update or Settings → About)";
            }
            else
            {
                _availableUpdate = null;
                UpdateAvailable = false;
                UpdateBadgeText = "";
                UpdateReleaseNotes = "";
                UpdateStatusText = result.Message;
                if (userInitiated)
                    Status = result.Message;
            }
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    async Task InstallUpdateAsync()
    {
        if (_availableUpdate is null || IsDownloadingUpdate) return;

        if (IsTransmitting || IsTuning)
        {
            Status = "Finish or Halt TX before installing an update.";
            MessageBox.Show(
                "Signal DX is currently transmitting. Wait for the transmission to finish or click Halt TX before updating.",
                "Update Signal DX",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var release = _availableUpdate;
        string ver = UpdateCheckService.FormatVersion(release.Version);

        if (string.IsNullOrWhiteSpace(release.InstallerUrl))
        {
            OpenExternalUrl(string.IsNullOrWhiteSpace(release.HtmlUrl) ? AppInfo.ReleasesUrl : release.HtmlUrl);
            Status = $"Opened Signal DX {ver} release page in browser.";
            return;
        }

        string sizeNote = release.InstallerSizeBytes > 0
            ? $" ({release.InstallerSizeBytes / (1024.0 * 1024.0):0.1} MB)"
            : "";
        string notesPreview = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? ""
            : "\n\n" + (release.ReleaseNotes.Length > 500
                ? release.ReleaseNotes[..500].TrimEnd() + "…"
                : release.ReleaseNotes.Trim());

        var confirm = MessageBox.Show(
            $"Download and install Signal DX {ver}{sizeNote}?\n\n" +
            $"Current version: {AppInfo.Version}\n" +
            "Signal DX will verify the download, launch the Windows Setup installer (UAC prompt), " +
            "and close cleanly with CAT PTT off so your settings and logs are preserved." +
            notesPreview,
            $"Update to Signal DX {ver}",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);

        if (confirm != MessageBoxResult.Yes)
            return;

        IsDownloadingUpdate = true;
        UpdateDownloadProgress = 0;
        UpdateStatusText = $"Downloading Signal DX {ver}…";
        Status = UpdateStatusText;

        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;

        try
        {
            var progress = new Progress<double>(p =>
            {
                double pct = Math.Clamp(p * 100.0, 0.0, 100.0);
                UpdateDownloadProgress = pct;
                UpdateStatusText = $"Downloading Signal DX {ver}… {pct:0}%";
            });

            string installerPath = await _updater.DownloadInstallerAsync(release, progress, ct);
            UpdateStatusText = $"Verified {Path.GetFileName(installerPath)} — launching installer…";
            Status = UpdateStatusText;

            try
            {
                Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                UpdateStatusText = "Update canceled at Windows UAC prompt.";
                Status = UpdateStatusText;
                return;
            }

            // Close cleanly so MainViewModel.Dispose() unkeys CAT PTT and flushes settings.
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                Application.Current?.MainWindow?.Close();
            });
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "Update download canceled.";
            Status = UpdateStatusText;
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Update failed: {ex.Message}";
            Status = UpdateStatusText;
            var fallback = MessageBox.Show(
                $"Could not complete the automatic update:\n\n{ex.Message}\n\nOpen the GitHub Releases page in your browser instead?",
                "Update Signal DX",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (fallback == MessageBoxResult.Yes)
                OpenExternalUrl(string.IsNullOrWhiteSpace(release.HtmlUrl) ? AppInfo.ReleasesUrl : release.HtmlUrl);
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    void OfferLogQsoIfNeeded(string reason)
    {
        if (!QsoLogPrompt.ShouldOffer(_qsoLogPrompted, DxCall) &&
            !QsoLogPrompt.ShouldOffer(_qsoLogPrompted, _seq.DxCall))
            return;
        if (string.IsNullOrWhiteSpace(DxCall) && !string.IsNullOrWhiteSpace(_seq.DxCall))
            DxCall = _seq.DxCall;
        PromptLogQso(reason);
    }

    void PromptLogQso(string reason, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(DxCall)) return;
        // Claim immediately so a reciprocal 73 cannot queue a second dialog.
        // PromptLogQsoAsync releases the claim if the dialog never opens.
        if (!force)
        {
            if (_qsoLogPrompted || _logPromptOpen) return;
            _qsoLogPrompted = true;
        }

        // Defer so an in-progress TX arm/key from the same decode can start before the modal.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            _ = PromptLogQsoAsync(reason, force);
            return;
        }

        dispatcher.BeginInvoke(
            new Action(() => _ = PromptLogQsoAsync(reason, force)),
            DispatcherPriority.ApplicationIdle);
    }

    async Task PromptLogQsoAsync(string reason, bool force = false)
    {
        if (_logPromptOpen) return;
        if (string.IsNullOrWhiteSpace(DxCall))
        {
            // Dialog never opened — allow the completing 73 exchange to offer it again.
            if (!force)
                _qsoLogPrompted = false;
            return;
        }
        if (!force && !_qsoLogPrompted)
            _qsoLogPrompted = true;
        _logPromptOpen = true;
        bool dialogOpened = false;
        try
        {
            var entry = BuildQsoDraft();
            var owner = Application.Current.MainWindow;
            var win = new LogQsoWindow(entry)
            {
                Owner = owner,
                Title = $"Log QSO — {entry.DxCall}"
            };
            Status = reason;
            dialogOpened = true;
            bool? ok = win.ShowDialog();
            if (ok == true)
                await CommitQsoAsync(win.Entry);
            else
            {
                Status = $"Skipped log for {entry.DxCall}";
                FinishQsoSession();
            }
        }
        finally
        {
            _logPromptOpen = false;
            if (!force && !dialogOpened)
                _qsoLogPrompted = false;
        }
    }

    QsoEntry BuildQsoDraft()
    {
        string dxCall = DxCall.Trim().ToUpperInvariant();
        // Prefer CALL3 / known grid for this call — never keep a previous station's square.
        string dxGrid = (CallGridDatabase.PreferredGrid(dxCall, DxGrid) ?? DxGrid ?? "")
            .Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(dxGrid) &&
            !string.Equals(dxGrid, DxGrid, StringComparison.OrdinalIgnoreCase))
            DxGrid = dxGrid;

        string comment = "";
        if (Maidenhead.DistanceMiles(MyGrid, dxGrid) is double mi)
            comment = $"Distance: {Math.Round(mi)} mi";

        bool seqIsThisDx = _seq.DxCall.Equals(dxCall, StringComparison.OrdinalIgnoreCase);

        return new QsoEntry
        {
            UtcStart = _qsoStartUtc ?? DateTime.UtcNow.AddSeconds(-30),
            UtcEnd = DateTime.UtcNow,
            Mode = Mode,
            Band = Band,
            DialMhz = DialMhz,
            MyCall = MyCall,
            MyGrid = MyGrid,
            DxCall = dxCall,
            DxGrid = dxGrid,
            SentRst = seqIsThisDx ? _seq.SentReport : "",
            RcvdRst = seqIsThisDx ? _seq.RcvdReport : "",
            Comment = comment
        };
    }

    bool CanLogManualQso() => !string.IsNullOrWhiteSpace(ResolveManualLogCall());

    /// <summary>
    /// Callsign for RX Frequency → Add QSO: prefer DX Call, then sequencer, then selected /
    /// recent ToMe decode in the RX pane (covers auto-log miss after a completed call).
    /// </summary>
    string? ResolveManualLogCall()
    {
        if (!string.IsNullOrWhiteSpace(DxCall))
            return DxCall.Trim();
        if (!string.IsNullOrWhiteSpace(_seq.DxCall))
            return _seq.DxCall.Trim();

        if (SelectedRxDecode is not null)
        {
            var (call, _, _) = Ft8MessageBuilder.Parse(SelectedRxDecode.Message);
            if (!string.IsNullOrWhiteSpace(call)) return call;
            if (!string.IsNullOrWhiteSpace(SelectedRxDecode.DxCall))
                return SelectedRxDecode.DxCall.Trim();
        }

        foreach (var hit in RxActivity)
        {
            if (!hit.IsToMe) continue;
            var (call, _, _) = Ft8MessageBuilder.Parse(hit.Message);
            if (!string.IsNullOrWhiteSpace(call) &&
                !call.Equals(MyCall, StringComparison.OrdinalIgnoreCase))
                return call;
            if (!string.IsNullOrWhiteSpace(hit.DxCall) &&
                !hit.DxCall.Equals(MyCall, StringComparison.OrdinalIgnoreCase))
                return hit.DxCall.Trim();
        }

        return null;
    }

    void EnsureManualLogFields()
    {
        string? call = ResolveManualLogCall();
        if (string.IsNullOrWhiteSpace(call)) return;
        if (string.IsNullOrWhiteSpace(DxCall))
            DxCall = call; // setter fills CALL3 grid when available

        if (string.IsNullOrWhiteSpace(DxGrid))
        {
            string? fromDecode = null;
            if (SelectedRxDecode is not null)
            {
                var (_, grid, _) = Ft8MessageBuilder.Parse(SelectedRxDecode.Message);
                fromDecode = !string.IsNullOrWhiteSpace(grid) ? grid : SelectedRxDecode.DxGrid;
            }

            if (string.IsNullOrWhiteSpace(fromDecode) &&
                !string.IsNullOrWhiteSpace(_seq.DxGrid) &&
                _seq.DxCall.Equals(DxCall, StringComparison.OrdinalIgnoreCase))
                fromDecode = _seq.DxGrid;

            string? preferred = CallGridDatabase.PreferredGrid(DxCall, fromDecode);
            if (!string.IsNullOrWhiteSpace(preferred))
                DxGrid = preferred!;
            else if (!string.IsNullOrWhiteSpace(fromDecode))
                DxGrid = fromDecode!;
        }

        if (_qsoStartUtc is null)
            _qsoStartUtc = DateTime.UtcNow.AddMinutes(-2);
    }

    async Task LogSelectedQsoAsync()
    {
        EnsureManualLogFields();
        if (string.IsNullOrWhiteSpace(DxCall))
        {
            Status = "Add QSO needs a DX call — select an RX decode or type DX Call first.";
            return;
        }

        // Manual Add QSO — always show the review dialog even if auto-log already ran/skipped.
        PromptLogQso("Add QSO (manual)", force: true);
        await Task.CompletedTask;
    }

    async Task CommitQsoAsync(QsoEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.DxCall)) return;
        entry.DxCall = entry.DxCall.Trim().ToUpperInvariant();
        entry.DxGrid = entry.DxGrid?.Trim().ToUpperInvariant() ?? "";
        entry.MyCall = entry.MyCall?.Trim().ToUpperInvariant() ?? MyCall;
        entry.MyGrid = entry.MyGrid?.Trim().ToUpperInvariant() ?? MyGrid;
        entry.UtcEnd ??= DateTime.UtcNow;

        _logStore.Add(entry);
        Log.Insert(0, entry);
        _workedCalls.Add(entry.DxCall);
        RefreshWorkedFlagsInActivity();
        var lotw = await _external.PublishAsync(entry, _settings);
        FinishQsoSession();
        if (lotw.Attempted && !lotw.Ok)
        {
            await OfferLotwResendAsync(entry, lotw.Message);
            return;
        }

        Status = $"Logged {entry.DxCall}";
    }

    async Task OfferLotwResendAsync(QsoEntry entry, string reason)
    {
        string detail = string.IsNullOrWhiteSpace(reason) ? "LoTW did not confirm the upload." : reason.Trim();
        while (true)
        {
            Status = $"Logged {entry.DxCall} — LoTW not sent";
            var answer = MessageBox.Show(
                $"LoTW did not upload {entry.DxCall}.\n\n{detail}\n\n" +
                "The QSO is saved in Signal DX. Resend it to LoTW now?",
                "LoTW upload",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
                return;

            Status = $"Resending {entry.DxCall} to LoTW…";
            var (ok, msg) = await _external.UploadLotwAsync(entry, _settings, forceResend: true);
            if (ok)
            {
                Status = $"Logged {entry.DxCall} — LoTW resent";
                return;
            }

            detail = string.IsNullOrWhiteSpace(msg) ? "LoTW did not confirm the upload." : msg.Trim();
        }
    }

    void RefreshWorkedFlagsInActivity()
    {
        foreach (var hit in Activity)
            hit.IsPreviouslyWorked = _workedCalls.Contains(hit.DxCall);
        foreach (var hit in RxActivity)
            hit.IsPreviouslyWorked = _workedCalls.Contains(hit.DxCall);
    }

    void FinishQsoSession()
    {
        _qsoStartUtc = null;
        // Keep _qsoLogPrompted set so a reciprocal 73 does not reopen the dialog.
        // Cleared only when a new QSO / CQ / DX selection starts.
        if (_seq.Phase is QsoPhase.Complete or QsoPhase.Sent73 or QsoPhase.SendingSeventyThree)
        {
            _seq.Reset();
            PhaseLabel = "Idle";
        }
    }

    string _backupStatusText = "";

    public string BackupStatusText
    {
        get => _backupStatusText;
        set => SetField(ref _backupStatusText, value);
    }

    public string BackupDataFolder => SettingsBackupService.DataDir;

    void BackupSettings()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "Signal DX backup (*.zip)|*.zip",
            FileName = $"SignalDx-backup-{DateTime.Now:yyyy-MM-dd}.zip",
            AddExtension = true,
            DefaultExt = "zip"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            SaveSettingsNow();
            var result = SettingsBackupService.CreateBackup(dlg.FileName, AppInfo.Version);
            BackupStatusText = $"Backed up {result.FileCount} file(s) → {result.Path}";
            Status = BackupStatusText;
        }
        catch (Exception ex)
        {
            BackupStatusText = $"Backup failed: {ex.Message}";
            Status = BackupStatusText;
        }
    }

    void RestoreSettings()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Signal DX backup (*.zip)|*.zip|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() != true) return;

        var confirm = MessageBox.Show(
            "Restore settings, logbook, wanted list and worked calls from this backup?\n\n" +
            "Your current ones are replaced when Signal DX restarts.\n\n" + dlg.FileName,
            "Restore Signal DX backup",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;

        int count;
        try
        {
            count = SettingsBackupService.StageRestore(dlg.FileName);
        }
        catch (Exception ex)
        {
            BackupStatusText = $"Restore failed: {ex.Message}";
            Status = BackupStatusText;
            MessageBox.Show(BackupStatusText, "Restore Signal DX backup", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        BackupStatusText = $"Backup ready ({count} file(s)) — restart Signal DX to apply it.";
        Status = BackupStatusText;

        var restart = MessageBox.Show(
            "Backup loaded. Signal DX must restart to apply it.\n\nRestart now?",
            "Restore Signal DX backup",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (restart == MessageBoxResult.Yes)
            RestartApp();
    }

    void RestartApp()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;

        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 4 >nul & start \"\" \"{exe}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var app = Application.Current;
            if (app is null) return;
            foreach (var w in app.Windows.OfType<Window>().Where(w => w != app.MainWindow).ToList())
                w.Close();
            app.MainWindow?.Close();
        });
    }

    readonly List<QsoEntry> _exportSelection = [];

    public void SetExportSelection(IEnumerable<QsoEntry> entries)
    {
        _exportSelection.Clear();
        _exportSelection.AddRange(entries);
    }

    void ExportSelected(bool asAdif)
    {
        if (_exportSelection.Count == 0)
        {
            Status = "Select one or more QSOs in Settings → External Connections first.";
            return;
        }

        string ext = asAdif ? "adi" : "txt";
        string dir = ExportPaths.Ensure(_settings.ExportFolder);
        string path = Path.Combine(dir, $"signal-dx-selected-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}");

        var ordered = _exportSelection.OrderBy(e => e.UtcStart).ToList();
        if (asAdif)
            AdifExporter.WriteAll(path, ordered);
        else
            TxtExporter.WriteAll(path, ordered);
        Status = $"Exported {ordered.Count} QSO(s) → {path}";
    }

    void BrowseExportFolder()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose the output folder for exported QSOs",
            InitialDirectory = ExportPaths.Ensure(_settings.ExportFolder)
        };
        if (dlg.ShowDialog() != true) return;
        ExportFolder = dlg.FolderName;
    }

    void OpenExportFolder()
    {
        string dir = ExportPaths.Ensure(_settings.ExportFolder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
    }

    void BrowseAdifPath()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "ADIF (*.adi)|*.adi|All files (*.*)|*.*",
            FileName = string.IsNullOrWhiteSpace(AdifPath) ? AdifExporter.DefaultPath : AdifPath,
            AddExtension = true,
            DefaultExt = "adi",
            OverwritePrompt = false,
            Title = "Choose the ADIF file to append QSOs to (new or existing)"
        };
        if (dlg.ShowDialog() != true) return;
        AdifPath = dlg.FileName;
    }

    void ExportAdif()
    {
        string dir = ExportPaths.Ensure(_settings.ExportFolder);
        string path = Path.Combine(dir, $"signal-dx-full-log-{DateTime.Now:yyyyMMdd-HHmmss}.adi");
        AdifExporter.WriteAll(path, Log);
        Status = $"Exported {Log.Count} QSO(s) as ADIF → {path}";
    }

    async Task SaveSettingsAsync()
    {
        PersistSettingsSafe();
        _external.Configure(_settings);
        if (_settings.CatBackend != CatBackend.None)
            await ConnectCatAsync();
        SettingsSaveNeeded = false;
        Status = "Settings saved.";
    }

    static string FormatSnr(double snr)
    {
        int v = (int)Math.Round(snr);
        return v >= 0 ? $"+{v:00}" : $"{v:00}";
    }

    public void SaveSettingsNow() => PersistSettingsSafe();

    /// <summary>
    /// Write settings without persisting Enable TX armed — restart must never auto-key.
    /// In-memory EnableTx for the current session is preserved.
    /// </summary>
    void PersistSettingsSafe()
    {
        bool armed = _settings.EnableTx;
        _settings.EnableTx = false;
        try
        {
            _settingsStore.Save(_settings);
        }
        finally
        {
            _settings.EnableTx = armed;
        }
    }

    public void CaptureWindowPlacement(double left, double top, double width, double height, bool maximized)
    {
        _settings.WindowLeft = left;
        _settings.WindowTop = top;
        _settings.WindowWidth = width;
        _settings.WindowHeight = height;
        _settings.WindowMaximized = maximized;
    }

    public bool TryGetWindowPlacement(
        out double left, out double top, out double width, out double height, out bool maximized)
    {
        left = _settings.WindowLeft ?? double.NaN;
        top = _settings.WindowTop ?? double.NaN;
        width = _settings.WindowWidth;
        height = _settings.WindowHeight;
        maximized = _settings.WindowMaximized;
        return width >= 400 && height >= 300;
    }

    public void CapturePaneLayout(
        double waterfall, double activity, double log,
        double band, double rx, double macros)
    {
        _settings.LayoutWaterfallShare = waterfall;
        _settings.LayoutActivityShare = activity;
        _settings.LayoutLogShare = log;
        _settings.LayoutBandShare = band;
        _settings.LayoutRxShare = rx;
        _settings.LayoutMacroShare = macros;
    }

    public bool TryGetPaneLayout(
        out double waterfall, out double activity, out double log,
        out double band, out double rx, out double macros)
    {
        waterfall = _settings.LayoutWaterfallShare;
        activity = _settings.LayoutActivityShare;
        log = _settings.LayoutLogShare;
        band = _settings.LayoutBandShare;
        rx = _settings.LayoutRxShare;
        macros = _settings.LayoutMacroShare;

        // Log pane removed — accept old 3-share or new 2-share vertical layouts.
        bool verticalOk =
            waterfall > 0.02 && activity > 0.02 &&
            (log <= 0.001
                ? Math.Abs(waterfall + activity - 1.0) < 0.25
                : log > 0.02 && Math.Abs(waterfall + activity + log - 1.0) < 0.25);

        return verticalOk &&
               band > 0.02 && rx > 0.02 && macros > 0.02 &&
               Math.Abs(band + rx + macros - 1.0) < 0.25;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _settings.EnableTx = false;
        _isTransmitting = false;
        _isTuning = false;
        try { _tuneCts?.Cancel(); } catch { /* ignore */ }
        try { _tuneCts?.Dispose(); } catch { /* ignore */ }
        _tuneCts = null;
        try { _updateCts?.Cancel(); } catch { /* ignore */ }
        try { _updateCts?.Dispose(); } catch { /* ignore */ }
        _updateCts = null;
        _clock.Stop();
        _spectrumTimer.Stop();
        _heartbeat.Stop();
        _settingsPersistTimer.Stop();
        _dialPushTimer.Stop();
        RememberAudioHzForMode(IsWsprMode);
        // Always flush markers / mode memory — Closing may be skipped on force-kill rebuilds.
        try { SaveSettingsNow(); } catch { /* ignore */ }
        _playback.Stop();
        _jtdx.Dispose();
        _wsprd.Dispose();
        _capture.Dispose();
        _playback.Dispose();
        _callAlert.Dispose();
        _wantedAlert.Dispose();
        _external.Dispose();
        // Wait briefly so CAT PTT-off completes before the process exits (prevents latched TX in HRD/rigctld).
        try { Task.Run(async () => await _cat.DisposeAsync().ConfigureAwait(false)).Wait(2000); }
        catch { /* best-effort shutdown unkey */ }
    }
}
