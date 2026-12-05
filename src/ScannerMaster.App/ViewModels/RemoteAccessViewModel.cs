using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using ScannerMaster.Core;
using ScannerMaster.Remote;

namespace ScannerMaster.App.ViewModels;

/// <summary>
/// The "Web remote access" panel: turns the embedded web server on/off, shows the address,
/// access code and a QR code (address + code, so a phone signs in by scanning).
/// </summary>
public sealed partial class RemoteAccessViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppSettings _app;
    private readonly IRemoteBackend _backend;
    private RemoteServer? _server;
    private bool _busy;

    public RemoteAccessViewModel(AppSettings app, IRemoteBackend backend)
    {
        _app = app;
        _backend = backend;
        _port = app.Remote.Port;
        _accessCode = app.Remote.AccessCode;
        _listenCode = app.Remote.ListenCode;
        _enabled = app.Remote.Enabled;
        if (_enabled) _ = StartAsync();
        else Status = "Off. Turn on to control your scanners from a phone, tablet or another PC on this network.";
    }

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private int _port;
    [ObservableProperty] private string _accessCode;
    [ObservableProperty] private string _listenCode;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _url = "";
    [ObservableProperty] private string _otherUrls = "";
    [ObservableProperty] private ImageSource? _qrCode;
    [ObservableProperty] private bool _isRunning;

    partial void OnEnabledChanged(bool value)
    {
        _app.Remote.Enabled = value;
        _app.Save();
        _ = value ? StartAsync() : StopAsync();
    }

    partial void OnPortChanged(int value)
    {
        if (value == _app.Remote.Port) return;   // unchanged, or put back after a bad entry: no restart needed
        if (value is < 1024 or > 65535)
        {
            Status = $"The port must be between 1024 and 65535; still using {_app.Remote.Port}.";
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Port = _app.Remote.Port);
            return;
        }
        _app.Remote.Port = value;
        _app.Save();
        if (Enabled) _ = RestartAsync();
    }

    [RelayCommand]
    private async Task NewCodeAsync()
    {
        if (MessageBox.Show("Make a new access code?\n\nEvery phone and browser signed in now is signed out and needs the new code " +
                "(listen-only sessions too).", "New access code",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        AccessCode = RemoteAuth.NewAccessCode();
        _app.Remote.AccessCode = AccessCode;
        _app.Save();
        _server?.Auth.SetAccessCode(AccessCode); // signs out every browser
        UpdateLinks();
        AppLog.Info("Remote access code changed; all web sessions signed out");
        await Task.CompletedTask;
    }

    /// <summary>Makes a listen-only code (watch and hear, no control) and signs out browsers using the old one.</summary>
    [RelayCommand]
    private void NewListenCode() => SetListenCode(RemoteAuth.NewAccessCode());

    [RelayCommand]
    private void ClearListenCode() => SetListenCode("");

    private void SetListenCode(string code)
    {
        ListenCode = code;
        _app.Remote.ListenCode = code;
        _app.Save();
        _server?.Auth.SetListenCode(code);
        AppLog.Info(code.Length == 0 ? "Remote listen-only code removed" : "Remote listen-only code changed");
    }

    [RelayCommand]
    private void OpenInBrowser()
    {
        if (_server is null) return;
        Process.Start(new ProcessStartInfo($"http://localhost:{_server.Port}/#code={Uri.EscapeDataString(AccessCode)}") { UseShellExecute = true });
    }

    [RelayCommand]
    private void CopyLink()
    {
        if (string.IsNullOrEmpty(Url)) return;
        try
        {
            Clipboard.SetText(Url);
            Status = $"Copied {Url} to the clipboard.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Status = "Couldn't copy: another program is using the clipboard. Try again.";
        }
    }

    private async Task RestartAsync()
    {
        await StopAsync();
        await StartAsync();
    }

    private async Task StartAsync()
    {
        if (_busy || _server is not null) return;
        _busy = true;
        try
        {
            var server = new RemoteServer(_backend, AccessCode, Port, listenCode: ListenCode);
            server.Log += m => AppLog.Info(m);
            await server.StartAsync();
            _server = server;
            IsRunning = true;
            UpdateLinks();
        }
        catch (Exception ex)
        {
            Status = $"Could not start: {ex.Message}";
            AppLog.Error("Remote access failed to start", ex);
            IsRunning = false;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task StopAsync()
    {
        var server = _server;
        _server = null;
        IsRunning = false;
        Url = OtherUrls = "";
        QrCode = null;
        Status = "Off.";
        if (server is not null) await server.DisposeAsync();
    }

    private void UpdateLinks()
    {
        if (_server is null) return;
        var urls = _server.LocalUrls();
        Url = urls.FirstOrDefault() ?? $"http://localhost:{_server.Port}/";
        OtherUrls = urls.Count > 1 ? "Also: " + string.Join("  ", urls.Skip(1)) : "";
        QrCode = MakeQr($"{Url}#code={Uri.EscapeDataString(AccessCode)}");
        Status = "On. Scan the QR code with a phone, or open the address and enter the access code. " +
                 "Windows may ask to allow the app through the firewall: allow it on private networks.";
    }

    private static ImageSource? MakeQr(string text)
    {
        try
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(8, [0, 0, 0], [255, 255, 255], drawQuietZones: true);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(png);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"QR code failed: {ex.Message}");
            return null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
