using System.Windows.Controls;

namespace ScannerMaster.App.Views;

public partial class SignalFinderView : UserControl
{
    public SignalFinderView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is ViewModels.SignalFinderViewModel vm) vm.FindInputError = () => InputCheck.FirstError(this);
        };
    }
}
