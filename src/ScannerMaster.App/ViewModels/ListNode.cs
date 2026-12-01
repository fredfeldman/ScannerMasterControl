using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Uniden.Protocol;

namespace ScannerMaster.App.ViewModels;

/// <summary>
/// One node in the favorites tree (FL → SYS → DEPT → TGID/CFREQ, plus a Sites group under trunked
/// systems). Children load from the scanner (GLT) the first time the node is expanded.
/// </summary>
public sealed partial class ListNode : ObservableObject
{
    private readonly Func<ListNode, Task<IReadOnlyList<ListNode>>>? _loadChildren;
    private bool _loaded;

    public ListNode(string label, string detail, ScannerElement? element, string? kind,
        Func<ListNode, Task<IReadOnlyList<ListNode>>>? loadChildren)
    {
        Label = label;
        Detail = detail;
        Element = element;
        Kind = kind;
        _loadChildren = loadChildren;
        if (loadChildren is not null) Children.Add(new ListNode("Loading…", "", null, null, null));
    }

    public string Label { get; }

    /// <summary>Secondary text: type, TGID, frequency, service, quick key…</summary>
    public string Detail { get; }

    public ScannerElement? Element { get; }

    /// <summary>GLT tag of the element (FL, SYS, DEPT, SITE, TGID, CFREQ), or null for group nodes.</summary>
    public string? Kind { get; }

    /// <summary>Set on SYS nodes so DEPT children know whether to list TGIDs or CFREQs.</summary>
    public bool IsTrunked { get; init; }

    /// <summary>Avoided (or, for FL, not monitored): shown dimmed.</summary>
    public bool IsInactive => Element?.Avoid == true || (Kind == "FL" && Element?["Monitor"] == "Off");

    public ObservableCollection<ListNode> Children { get; } = [];

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private string? _error;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && !_loaded) _ = LoadAsync();
    }

    /// <summary>Accessible name (UI Automation, screen readers).</summary>
    public override string ToString() => string.IsNullOrEmpty(Detail) ? Label : $"{Label} ({Detail})";

    public async Task LoadAsync()
    {
        if (_loadChildren is null) return;
        _loaded = true;
        try
        {
            var children = await _loadChildren(this);
            Children.Clear();
            foreach (var c in children) Children.Add(c);
            if (Children.Count == 0) Children.Add(new ListNode("(empty)", "", null, null, null));
            Error = null;
        }
        catch (Exception ex)
        {
            _loaded = false; // allow retry by collapsing and expanding again
            Children.Clear();
            Children.Add(new ListNode($"Could not load: {ex.Message}", "", null, null, null));
            Error = ex.Message;
        }
    }
}
