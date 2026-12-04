using System.Windows;
using System.Windows.Controls;
using ScannerMaster.Core;

namespace ScannerMaster.App.Views;

/// <summary>
/// Asks where and how to write a found trunked system to a scanner's SD card: the card, the system type
/// (the scanner can't be told it from a sweep), and the names of the new favorites list and system.
/// </summary>
public sealed class WriteSystemDialog : Window
{
    private readonly ComboBox _card = new() { MinWidth = 300 };
    private readonly ComboBox _type = new() { MinWidth = 300, IsEditable = true };
    private readonly TextBox _list = new() { MinWidth = 300 };
    private readonly TextBox _system = new() { MinWidth = 300 };

    public WriteSystemDialog(IReadOnlyList<ScannerCard> cards, string systemType, string listName, string systemName, string summary)
    {
        Title = "Write system to scanner card";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = Application.Current?.MainWindow;
        if (Owner is not null)
        {
            Background = Owner.Background;
            Foreground = Owner.Foreground;
        }

        foreach (var c in cards) _card.Items.Add(c);
        _card.SelectedIndex = 0;
        _card.SelectionChanged += (_, _) => FillTypes(systemType);
        FillTypes(systemType);
        _list.Text = listName;
        _system.Text = systemName;
        AutomationName(_card, "Card");
        AutomationName(_type, "System type");
        AutomationName(_list, "Favorites list name");
        AutomationName(_system, "System name");

        var grid = new Grid { Margin = new Thickness(14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var row = 0;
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
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var intro = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, Margin = new Thickness(0, 0, 0, 8) };
        Grid.SetColumnSpan(intro, 2);
        grid.Children.Add(intro);
        row++;
        Add("Card", _card);
        Add("System type", _type);
        Add("New favorites list", _list);
        Add("System name", _system);

        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var note = new TextBlock
        {
            Text = "A sweep can't tell the system type: P25 if the scanner heard it as digital, Motorola for an analog 800/900 MHz system. " +
                   "The system is written with ID Search on and no talkgroups, so the scanner finds them itself. The card is backed up first.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 460, Opacity = 0.8, Margin = new Thickness(0, 8, 0, 0),
        };
        Grid.SetRow(note, row);
        Grid.SetColumnSpan(note, 2);
        grid.Children.Add(note);
        row++;

        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "Write", MinWidth = 80, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        ok.Click += (_, _) =>
        {
            if (Card is null || SystemType.Length == 0 || ListName.Length == 0 || SystemName.Length == 0) return;
            DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        Grid.SetRow(buttons, row);
        Grid.SetColumnSpan(buttons, 2);
        grid.Children.Add(buttons);
        Content = grid;
    }

    private static void AutomationName(UIElement e, string name) => System.Windows.Automation.AutomationProperties.SetName(e, name);

    private void FillTypes(string preferred)
    {
        var keep = _type.Text is { Length: > 0 } t ? t : preferred;
        _type.Items.Clear();
        IEnumerable<string> onCard = [];
        try
        {
            if (_card.SelectedItem is ScannerCard c) onCard = c.TrunkTypesOnCard();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        foreach (var x in ScannerCard.CommonTrunkTypes.Concat(onCard).Distinct()) _type.Items.Add(x);
        _type.Text = keep;
    }

    public ScannerCard? Card => _card.SelectedItem as ScannerCard;
    public string SystemType => _type.Text.Trim();
    public string ListName => _list.Text.Trim();
    public string SystemName => _system.Text.Trim();
}
