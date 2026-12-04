using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using ScannerMaster.Core.RadioReference;

namespace ScannerMaster.App.Views;

/// <summary>
/// The RadioReference account for lookups: the member's username and password, the program's API key, the home ZIP
/// code and the lookup options, with a Test button that signs in and finds the county.
/// </summary>
public sealed class RadioReferenceDialog : Window
{
    private readonly TextBox _user = new() { MinWidth = 260 };
    private readonly PasswordBox _password = new() { MinWidth = 260 };
    private readonly PasswordBox _key = new() { MinWidth = 260 };
    private readonly TextBox _zip = new() { MinWidth = 90, MaxLength = 5, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly CheckBox _state = new() { Content = "Also search the whole state when the county has nothing" };
    private readonly CheckBox _talkgroups = new() { Content = "Write the system's talkgroups to the card with a matched system" };
    private readonly CheckBox _skipEncrypted = new() { Content = "Leave encrypted talkgroups out (otherwise they're written set to avoid)" };
    private readonly TextBlock _result = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 470, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _test = new() { Content = "Test", MinWidth = 80, HorizontalAlignment = HorizontalAlignment.Left };

    public RadioReferenceDialog(RadioReferenceSettings s, string password, string appKey)
    {
        Title = "RadioReference account";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = Application.Current?.MainWindow;
        if (Owner is not null)
        {
            Background = Owner.Background;
            Foreground = Owner.Foreground;
        }

        _user.Text = s.Username;
        _password.Password = password;
        _key.Password = appKey;
        _zip.Text = s.Zip;
        _state.IsChecked = s.SearchState;
        _talkgroups.IsChecked = s.WriteTalkgroups;
        _skipEncrypted.IsChecked = s.SkipEncrypted;
        AutomationName(_user, "RadioReference username");
        AutomationName(_password, "RadioReference password");
        AutomationName(_key, "API key");
        AutomationName(_zip, "Home ZIP code");
        AutomationName(_test, "Test account");

        var grid = new Grid { Margin = new Thickness(14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var row = 0;
        void Span(UIElement e, Thickness margin)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (e is FrameworkElement fe) fe.Margin = margin;
            Grid.SetRow(e, row++);
            Grid.SetColumnSpan(e, 2);
            grid.Children.Add(e);
        }
        void Add(string label, UIElement control)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 10, 4) };
            Grid.SetRow(text, row);
            Grid.SetRow(control, row);
            Grid.SetColumn(control, 1);
            if (control is FrameworkElement fe) fe.Margin = new Thickness(0, 4, 0, 4);
            grid.Children.Add(text);
            grid.Children.Add(control);
            row++;
        }

        var intro = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 470 };
        intro.Inlines.Add("Looks found signals up in the RadioReference database. It needs a RadioReference Premium subscription; " +
                          "the API key comes from RadioReference for this program (apply at ");
        intro.Inlines.Add(LinkTo("radioreference.com/account/api/apply", "https://www.radioreference.com/account/api/apply"));
        intro.Inlines.Add(").");
        Span(intro, new Thickness(0, 0, 0, 8));
        Add("Username", _user);
        Add("Password", _password);
        Add("API key", _key);
        Add("Home ZIP code", _zip);
        Span(_state, new Thickness(0, 6, 0, 2));
        Span(_talkgroups, new Thickness(0, 2, 0, 2));
        Span(_skipEncrypted, new Thickness(18, 2, 0, 2));
        _skipEncrypted.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(CheckBox.IsChecked)) { Source = _talkgroups });
        Span(_test, new Thickness(0, 10, 0, 0));
        Span(_result, new Thickness(0, 4, 0, 0));
        Span(new TextBlock
        {
            Text = "The password and API key are stored encrypted for your Windows account. Lookups are kept for two weeks " +
                   "so the same signals aren't asked for again.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 470, Opacity = 0.8,
        }, new Thickness(0, 10, 0, 0));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "Save", MinWidth = 80, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        ok.Click += (_, _) =>
        {
            if (_zip.Text.Trim().Length > 0 && ZipCode is null)
            {
                _result.Text = "The ZIP code should be 5 digits.";
                return;
            }
            DialogResult = true;
        };
        _test.Click += async (_, _) => await TestAsync();
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        Span(buttons, new Thickness(0, 12, 0, 0));
        Content = grid;
    }

    private static void AutomationName(UIElement e, string name) => System.Windows.Automation.AutomationProperties.SetName(e, name);

    private static Hyperlink LinkTo(string text, string url)
    {
        var link = new Hyperlink(new Run(text)) { NavigateUri = new Uri(url) };
        link.RequestNavigate += (_, e) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // No browser: the address is on screen.
            }
        };
        return link;
    }

    public string Username => _user.Text.Trim();
    public string Password => _password.Password;
    public string AppKey => _key.Password.Trim();
    public string Zip => _zip.Text.Trim();
    public int? ZipCode => Zip.Length == 5 && int.TryParse(Zip, NumberStyles.None, CultureInfo.InvariantCulture, out var z) ? z : null;
    public bool SearchState => _state.IsChecked == true;
    public bool WriteTalkgroups => _talkgroups.IsChecked == true;
    public bool SkipEncrypted => _skipEncrypted.IsChecked == true;

    /// <summary>Signs in (getUserData) and looks the ZIP code up, showing what came back.</summary>
    private async Task TestAsync()
    {
        _test.IsEnabled = false;
        _result.Text = "Signing in...";
        try
        {
            using var client = new RadioReferenceClient(new RadioReferenceLogin(Username, Password, AppKey));
            var lookup = new RadioReferenceLookup(client, new RadioReferenceCache(null));
            var user = await lookup.CheckLoginAsync();
            var text = $"Signed in as {user.Username}; Premium subscription until {user.SubscriptionEnds}.";
            if (ZipCode is { } zip)
            {
                var place = await lookup.PlaceAsync(zip);
                text += $" ZIP {zip:00000} is {place}: {place.County.Systems.Count} trunked system{(place.County.Systems.Count == 1 ? "" : "s")} listed.";
            }
            else if (Zip.Length > 0) text += " The ZIP code should be 5 digits.";
            else text += " Enter your ZIP code so lookups search your county.";
            _result.Text = text;
        }
        catch (RadioReferenceException ex)
        {
            _result.Text = ex.IsLoginProblem ? $"{ex.Message} Check the username, password and API key." : ex.Message;
        }
        finally
        {
            _test.IsEnabled = true;
        }
    }
}
