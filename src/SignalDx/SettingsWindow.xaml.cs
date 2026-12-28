using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using SignalDx.Models;
using SignalDx.ViewModels;

namespace SignalDx;

public partial class SettingsWindow : Window
{
    /// <summary>Settings fields the operator can edit. Live radio, clock, and decode updates are excluded.</summary>
    static readonly HashSet<string> SettingsEdits =
    [
        nameof(MainViewModel.SelectedInputDevice),
        nameof(MainViewModel.SelectedOutputDevice),
        nameof(MainViewModel.SelectedInputIndex),
        nameof(MainViewModel.SelectedOutputIndex),
        nameof(MainViewModel.SelectedCatBackend),
        nameof(MainViewModel.CatBaud),
        nameof(MainViewModel.SelectedHamlibModelIndex),
        nameof(MainViewModel.HamlibModelId),
        nameof(MainViewModel.HamlibDeviceDisplay),
        nameof(MainViewModel.HamlibDevice),
        nameof(MainViewModel.CatHost),
        nameof(MainViewModel.CatPort),
        nameof(MainViewModel.CatComPort),
        nameof(MainViewModel.HrdPort),
        nameof(MainViewModel.HamlibRigctldPath),
        nameof(MainViewModel.HamlibMode),
        nameof(MainViewModel.HamlibAutoStart),
        nameof(MainViewModel.CatPttEnabled),
        nameof(MainViewModel.CatFollowDial),
        nameof(MainViewModel.UdpLogEnabled),
        nameof(MainViewModel.UdpLogHost),
        nameof(MainViewModel.UdpLogPort),
        nameof(MainViewModel.UdpStatusDecodeEnabled),
        nameof(MainViewModel.UdpReplyEnabled),
        nameof(MainViewModel.UdpReplyHost),
        nameof(MainViewModel.UdpReplyPort),
        nameof(MainViewModel.UdpCompanionEnabled),
        nameof(MainViewModel.UdpCompanionHost),
        nameof(MainViewModel.UdpCompanionPort),
        nameof(MainViewModel.PskReporterEnabled),
        nameof(MainViewModel.PskReporterAntenna),
        nameof(MainViewModel.WsprUploadSpots),
        nameof(MainViewModel.ExportFolder),
        nameof(MainViewModel.AdifAppendEnabled),
        nameof(MainViewModel.AdifPath),
        nameof(MainViewModel.ClubLogEnabled),
        nameof(MainViewModel.ClubLogApiToken),
        nameof(MainViewModel.QrzEnabled),
        nameof(MainViewModel.QrzApiKey),
        nameof(MainViewModel.QrzLookupOnSelect),
        nameof(MainViewModel.QrzFillGrid),
        nameof(MainViewModel.QrzUsername),
        nameof(MainViewModel.QrzPassword),
        nameof(MainViewModel.LotwEnabled),
        nameof(MainViewModel.LotwTqslPath),
        nameof(MainViewModel.LotwStationLocation),
        nameof(MainViewModel.JtdxJt9Path),
        nameof(MainViewModel.JtdxDecodeDepth),
        nameof(MainViewModel.TxWatchdogMinutes),
        nameof(MainViewModel.DxExpeditionMode),
        nameof(MainViewModel.HoundTxFrequencyControl),
        nameof(MainViewModel.FoxStreamCount),
        nameof(MainViewModel.SelectedUiTheme),
        nameof(MainViewModel.SelectedWaterfallPalette),
        nameof(MainViewModel.LockTxToRx),
        nameof(MainViewModel.WaterfallCallSigns),
        nameof(MainViewModel.CallAlertEnabled),
        nameof(MainViewModel.CallAlertSoundPath),
        nameof(MainViewModel.WantedAlertEnabled),
        nameof(MainViewModel.WantedAlertCqOnly),
        nameof(MainViewModel.WantedAlertSoundPath),
        nameof(MainViewModel.BlockContinentNa),
        nameof(MainViewModel.BlockContinentSa),
        nameof(MainViewModel.BlockContinentEu),
        nameof(MainViewModel.BlockContinentAf),
        nameof(MainViewModel.BlockContinentAs),
        nameof(MainViewModel.BlockContinentOc),
        nameof(MainViewModel.BlockContinentAn),
        nameof(MainViewModel.CheckForUpdatesOnStartup),
    ];

    readonly MainViewModel _viewModel;
    Dictionary<string, string> _baseline = new(StringComparer.Ordinal);
    string _wantedBaseline = "";
    string _blockedBaseline = "";

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        ExportQsoList.SelectionChanged += (_, _) =>
            viewModel.SetExportSelection(ExportQsoList.SelectedItems.Cast<QsoEntry>());
        Loaded += (_, _) =>
        {
            // Combo boxes finish writing their current selection after Loaded.
            Dispatcher.BeginInvoke(AttachEditWatch, DispatcherPriority.ContextIdle);
        };
        Closed += (_, _) => DetachEditWatch();
    }

    void AttachEditWatch()
    {
        DetachEditWatch();
        CaptureBaseline();
        _viewModel.SetSettingsSaveNeeded(false);
        _viewModel.PropertyChanged += ViewModel_OnPropertyChanged;
        _viewModel.WantedItems.CollectionChanged += SettingsList_OnChanged;
        _viewModel.BlockedItems.CollectionChanged += SettingsList_OnChanged;
    }

    void DetachEditWatch()
    {
        _viewModel.PropertyChanged -= ViewModel_OnPropertyChanged;
        _viewModel.WantedItems.CollectionChanged -= SettingsList_OnChanged;
        _viewModel.BlockedItems.CollectionChanged -= SettingsList_OnChanged;
    }

    void SettingsList_OnChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        RefreshSaveNeeded();

    void ViewModel_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SettingsSaveNeeded))
        {
            if (!_viewModel.SettingsSaveNeeded)
                CaptureBaseline();
            return;
        }

        if (e.PropertyName is null || !SettingsEdits.Contains(e.PropertyName))
            return;
        RefreshSaveNeeded();
    }

    void RefreshSaveNeeded() =>
        _viewModel.SetSettingsSaveNeeded(HasUnsavedChanges());

    bool HasUnsavedChanges()
    {
        if (!string.Equals(WantedKey(), _wantedBaseline, StringComparison.Ordinal) ||
            !string.Equals(BlockedKey(), _blockedBaseline, StringComparison.Ordinal))
            return true;

        foreach (string name in SettingsEdits)
        {
            if (!_baseline.TryGetValue(name, out string? before))
                continue;
            if (!string.Equals(ReadSetting(name), before, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    void CaptureBaseline()
    {
        _baseline = SettingsEdits.ToDictionary(name => name, ReadSetting, StringComparer.Ordinal);
        _wantedBaseline = WantedKey();
        _blockedBaseline = BlockedKey();
    }

    string ReadSetting(string name)
    {
        object? value = typeof(MainViewModel).GetProperty(name)?.GetValue(_viewModel);
        return value?.ToString() ?? "";
    }

    string WantedKey() =>
        string.Join('\n', _viewModel.WantedItems.Select(item => item.Display));

    string BlockedKey() =>
        string.Join('\n', _viewModel.BlockedItems);

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
