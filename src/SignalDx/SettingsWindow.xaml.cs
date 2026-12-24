using System.ComponentModel;
using System.Windows;
using SignalDx.Models;
using SignalDx.ViewModels;

namespace SignalDx;

public partial class SettingsWindow : Window
{
    static readonly HashSet<string> IgnoredEdits =
    [
        nameof(MainViewModel.SettingsSaveNeeded),
        nameof(MainViewModel.NewWantedValue),
        nameof(MainViewModel.NewBlockedValue),
        nameof(MainViewModel.HamlibModelFilter),
        nameof(MainViewModel.CatStatus),
        nameof(MainViewModel.DecoderStatusText),
        nameof(MainViewModel.BackupStatusText),
        nameof(MainViewModel.UpdateStatusText),
        nameof(MainViewModel.RigFreqText),
        nameof(MainViewModel.RigModeText),
        nameof(MainViewModel.RigPttText),
        nameof(MainViewModel.RigInfoText),
        nameof(MainViewModel.HamlibModelCountText),
    ];

    readonly MainViewModel _viewModel;

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        ExportQsoList.SelectionChanged += (_, _) =>
            viewModel.SetExportSelection(ExportQsoList.SelectedItems.Cast<QsoEntry>());
        Loaded += (_, _) =>
        {
            viewModel.PropertyChanged += ViewModel_OnPropertyChanged;
            viewModel.WantedItems.CollectionChanged += SettingsList_OnChanged;
            viewModel.BlockedItems.CollectionChanged += SettingsList_OnChanged;
        };
        Closed += (_, _) =>
        {
            viewModel.PropertyChanged -= ViewModel_OnPropertyChanged;
            viewModel.WantedItems.CollectionChanged -= SettingsList_OnChanged;
            viewModel.BlockedItems.CollectionChanged -= SettingsList_OnChanged;
        };
    }

    void SettingsList_OnChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        _viewModel.NoteSettingsEdited();

    void ViewModel_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || IgnoredEdits.Contains(e.PropertyName))
            return;
        if (e.PropertyName is nameof(MainViewModel.WantedItems) or nameof(MainViewModel.BlockedItems))
        {
            _viewModel.NoteSettingsEdited();
            return;
        }
        // Live radio and decode traffic keeps changing while Settings is open.
        if (e.PropertyName is nameof(MainViewModel.DxCall) or nameof(MainViewModel.DxGrid)
            or nameof(MainViewModel.FreeText) or nameof(MainViewModel.Status)
            or nameof(MainViewModel.EnableTx) or nameof(MainViewModel.UtcClockText)
            or nameof(MainViewModel.DialMhz) or nameof(MainViewModel.Band)
            or nameof(MainViewModel.Mode) or nameof(MainViewModel.TxHz) or nameof(MainViewModel.RxHz))
            return;
        _viewModel.NoteSettingsEdited();
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
