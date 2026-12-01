using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using ScannerMaster.App.ViewModels;

namespace ScannerMaster.App.Views;

public partial class ScannerView : UserControl
{
    private ScannerViewModel? _vm;

    public ScannerView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null) _vm.ConsoleLines.CollectionChanged -= OnConsoleChanged;
        _vm = e.NewValue as ScannerViewModel;
        if (_vm is not null) _vm.ConsoleLines.CollectionChanged += OnConsoleChanged;
    }

    /// <summary>Keep the console scrolled to the newest line.</summary>
    private void OnConsoleChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && ConsoleList.Items.Count > 0)
            ConsoleList.ScrollIntoView(ConsoleList.Items[^1]);
    }
}
