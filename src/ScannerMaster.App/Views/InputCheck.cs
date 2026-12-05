using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScannerMaster.App.Views;

/// <summary>
/// Finds a box whose text couldn't be turned into its setting (WPF keeps the old value and only draws a red border),
/// so an action can refuse to run on the old value and say which box is wrong.
/// </summary>
public static class InputCheck
{
    public static string? FirstError(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            if (d is FrameworkElement { IsVisible: true } fe && Validation.GetHasError(fe))
            {
                var name = AutomationProperties.GetName(fe);
                var text = (fe as TextBox)?.Text.Trim();
                return $"{(string.IsNullOrEmpty(name) ? "A box" : name)}: can't read \"{text}\". Enter a plain number (no units), or press Esc in the box to undo.";
            }
            if (d is Visual or System.Windows.Media.Media3D.Visual3D)
                for (var i = VisualTreeHelper.GetChildrenCount(d) - 1; i >= 0; i--) stack.Push(VisualTreeHelper.GetChild(d, i));
        }
        return null;
    }
}
