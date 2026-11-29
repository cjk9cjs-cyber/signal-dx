using System.Windows;
using SignalDx.Models;
using SignalDx.ViewModels;

namespace SignalDx;

public partial class SettingsWindow : Window
{
    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        ExportQsoList.SelectionChanged += (_, _) =>
            viewModel.SetExportSelection(ExportQsoList.SelectedItems.Cast<QsoEntry>());
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
