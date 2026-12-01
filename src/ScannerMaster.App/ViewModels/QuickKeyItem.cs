namespace ScannerMaster.App.ViewModels;

/// <summary>One assigned favorites quick key and whether its list is switched on.</summary>
public sealed record QuickKeyItem(int Number, bool IsOn)
{
    public string Label => Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
