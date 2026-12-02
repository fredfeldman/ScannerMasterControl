using System.Windows.Controls;
using ScannerMaster.App.ViewModels;

namespace ScannerMaster.App.Views;

public partial class FrequencyListsView : UserControl
{
    public FrequencyListsView() => InitializeComponent();

    /// <summary>Grid edits change entry objects in place; flag the list as modified so it is saved.</summary>
    private void OnCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction == DataGridEditAction.Commit && DataContext is FrequencyListsViewModel vm)
            Dispatcher.BeginInvoke(vm.MarkDirty);
    }
}
