using System.Windows;
using System.Windows.Controls;
using ScannerMaster.App.ViewModels;

namespace ScannerMaster.App.Views;

public partial class UploadsView : UserControl
{
    public UploadsView() => InitializeComponent();

    // PasswordBox.Password can't be bound, so the key is copied in and out by hand.
    private void OnKeyLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox { DataContext: UploadTargetRow row } box && box.Password != row.ApiKey) box.Password = row.ApiKey;
    }

    private void OnKeyChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox { DataContext: UploadTargetRow row } box) row.ApiKey = box.Password;
    }
}
