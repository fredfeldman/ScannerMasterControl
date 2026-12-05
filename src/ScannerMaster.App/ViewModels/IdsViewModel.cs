using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ScannerMaster.Core;
using Uniden.Session;

namespace ScannerMaster.App.ViewModels;

/// <summary>
/// The "Talkgroups &amp; units" tab: names for talkgroup and unit IDs (shown on the display mirror, in the call logs
/// and in the web remote), and the ones to raise an alert for when heard. Edits are saved to ids.json a moment later.
/// </summary>
public sealed partial class IdsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly AppSettings _app;
    private readonly IdBook _book;
    private readonly string _file;
    private readonly AlertNotifier _notifier;
    private readonly DispatcherTimer _save;
    private readonly Dictionary<string, DateTime> _lastNotified = [];
    private bool _loading;

    public IdsViewModel(MainViewModel main, AppSettings app, AlertNotifier notifier, IdBook? book = null, string? file = null)
    {
        _main = main;
        _app = app;
        _notifier = notifier;
        _book = book ?? IdBook.Default;
        _file = file ?? AppPaths.IdBookFile;
        _alertSound = app.Ids.AlertSound;
        _repeatMinutes = Math.Clamp(app.Ids.RepeatMinutes, 0, 1440);
        _save = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Save(), Dispatcher.CurrentDispatcher);
        _save.Stop();

        _loading = true;
        foreach (var e in _book.Entries) Add(e.Clone());
        _loading = false;
        Entries.CollectionChanged += OnEntriesChanged;
        View = CollectionViewSource.GetDefaultView(Entries);
        View.Filter = o => o is IdEntry e && Shows(e);
        UpdateSummary();
        _notifier.Want(nameof(IdsViewModel), Entries.Any(e => e.Alert));
    }

    /// <summary>Accessible name of the tab.</summary>
    public override string ToString() => "Talkgroups & units";

    public ObservableCollection<IdEntry> Entries { get; } = [];

    /// <summary>The entries as shown (filtered).</summary>
    public ICollectionView View { get; }

    public static IReadOnlyList<IdKind> AllKinds { get; } = [IdKind.Talkgroup, IdKind.Unit];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    private IdEntry? _selected;

    [ObservableProperty] private string _filter = "";

    partial void OnFilterChanged(string value) => View.Refresh();

    private bool Shows(IdEntry e)
    {
        var f = Filter.Trim();
        return f.Length == 0 ||
               e.Id.Contains(f, StringComparison.OrdinalIgnoreCase) || e.Name.Contains(f, StringComparison.OrdinalIgnoreCase) ||
               e.System.Contains(f, StringComparison.OrdinalIgnoreCase) || e.Notes.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _status = "";

    /// <summary>Play the Windows sound with each alert.</summary>
    [ObservableProperty] private bool _alertSound;

    /// <summary>The same ID alerts again only after this many minutes (it is always added to the alert list).</summary>
    [ObservableProperty] private int _repeatMinutes;

    partial void OnAlertSoundChanged(bool value)
    {
        _app.Ids.AlertSound = value;
        _app.Save();
    }

    partial void OnRepeatMinutesChanged(int value)
    {
        _app.Ids.RepeatMinutes = Math.Clamp(value, 0, 1440);
        _app.Save();
    }

    /// <summary>Every alert, newest first.</summary>
    public ObservableCollection<string> AlertLog { get; } = [];

    // ------------------------------------------------------------------ editing

    private void Add(IdEntry e)
    {
        e.PropertyChanged += OnEntryChanged;
        Entries.Add(e);
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Rows the grid adds (its blank last row) arrive here too.
        if (e.NewItems is not null)
            foreach (IdEntry n in e.NewItems)
            {
                n.PropertyChanged -= OnEntryChanged;
                n.PropertyChanged += OnEntryChanged;
            }
        if (e.OldItems is not null)
            foreach (IdEntry o in e.OldItems) o.PropertyChanged -= OnEntryChanged;
        MarkDirty();
    }

    private void OnEntryChanged(object? sender, PropertyChangedEventArgs e) => MarkDirty();

    private void MarkDirty()
    {
        if (_loading) return;
        // Lookups use the new entries at once; the file is written a moment later.
        _book.Replace(Entries);
        _notifier.Want(nameof(IdsViewModel), Entries.Any(x => x.Alert));
        UpdateSummary();
        _save.Stop();
        _save.Start();
    }

    private void UpdateSummary()
    {
        var tg = Entries.Count(e => e.Kind == IdKind.Talkgroup && e.Id.Length > 0);
        var units = Entries.Count(e => e.Kind == IdKind.Unit && e.Id.Length > 0);
        var alerts = Entries.Count(e => e.Alert && e.Id.Length > 0);
        Summary = $"{tg} talkgroups, {units} units, {alerts} with alerts";
    }

    /// <summary>Writes ids.json now, if anything changed.</summary>
    public void Save()
    {
        if (!_save.IsEnabled) return;
        _save.Stop();
        try
        {
            _book.Replace(Entries);
            _book.Save(_file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Couldn't save {Path.GetFileName(_file)}: {ex.Message}";
            AppLog.Error("Couldn't save talkgroup and unit names", ex);
        }
    }

    [RelayCommand]
    private void AddTalkgroup() => AddNew(IdKind.Talkgroup);

    [RelayCommand]
    private void AddUnit() => AddNew(IdKind.Unit);

    private void AddNew(IdKind kind)
    {
        Filter = "";
        var e = new IdEntry { Kind = kind };
        Add(e);
        Selected = e;
    }

    /// <summary>Adds (or finds) an entry for an ID heard in a call, e.g. from a call log's menu, and shows it.</summary>
    public void AddFromCall(IdKind kind, string id, string? system, bool alert)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var e = Entries.FirstOrDefault(x => x.Kind == kind && !x.IsRange && x.Matches(kind, id, system));
        if (e is null)
        {
            e = new IdEntry { Kind = kind, Id = id };
            Add(e);
        }
        if (alert) e.Alert = true;
        Filter = "";
        Selected = e;
        _main.SelectedTab = this;
        Status = alert
            ? $"{kind} {id} will raise an alert when heard. Type a name for it in the list."
            : $"Type a name for {kind.ToString().ToLowerInvariant()} {id} in the list.";
    }

    private bool CanDelete() => Selected is not null;

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private void Delete()
    {
        if (Selected is not { } e) return;
        var what = $"{e.Kind.ToString().ToLowerInvariant()} {e.Id}{(e.Name.Length > 0 ? $" ({e.Name})" : "")}";
        if (MessageBox.Show($"Delete {what}?{(e.Alert ? " Its alert goes with it." : "")}", "Delete ID",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Entries.Remove(e);
        Status = $"Deleted {what}.";
    }

    [RelayCommand]
    private void Import()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import talkgroup or unit names",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var read = IdBook.LoadCsv(dlg.FileName, out var warnings);
            int added = 0, updated = 0;
            foreach (var n in read)
            {
                var old = Entries.FirstOrDefault(e => e.Key == n.Key);
                if (old is null)
                {
                    Add(n);
                    added++;
                    continue;
                }
                if (n.Name.Length > 0) old.Name = n.Name;
                if (n.Notes.Length > 0) old.Notes = n.Notes;
                old.Alert |= n.Alert;
                updated++;
            }
            Status = $"Imported {Path.GetFileName(dlg.FileName)}: {added} added, {updated} updated." +
                     (warnings.Count > 0 ? $" {warnings.Count} row(s) skipped or changed: {string.Join(" ", warnings.Take(3))}" : "");
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
        {
            Status = $"Import failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Export()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export talkgroup and unit names",
            Filter = "CSV files (*.csv)|*.csv",
            FileName = "talkgroups-and-units.csv",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var rows = Entries.Where(e => e.Id.Length > 0).ToList();
            using (var w = new StreamWriter(dlg.FileName, false, new System.Text.UTF8Encoding(true)))
                IdBook.WriteCsv(w, rows);
            Status = $"Exported {rows.Count} entries to {dlg.FileName}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearAlerts() => AlertLog.Clear();

    // ------------------------------------------------------------------ alerts

    /// <summary>A watched talkgroup or unit was heard on <paramref name="scanner"/>.</summary>
    public void Heard(string scanner, CallRecord call, IReadOnlyList<IdEntry> hits)
    {
        if (hits.Count == 0) return;
        var now = DateTime.UtcNow;
        var what = string.Join(", ", hits.Select(Describe));
        var where = string.Join(" · ", new[] { call.Channel, call.System }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var line = $"{call.Start.ToLocalTime():HH:mm:ss}  {scanner}: {what}{(where.Length > 0 ? $"  ({where})" : "")}";
        AlertLog.Insert(0, line);
        while (AlertLog.Count > 500) AlertLog.RemoveAt(AlertLog.Count - 1);

        var repeat = TimeSpan.FromMinutes(Math.Max(0, RepeatMinutes));
        var fresh = hits.Where(h => !_lastNotified.TryGetValue(h.Key, out var last) || now - last >= repeat).ToList();
        if (fresh.Count == 0) return;
        foreach (var h in fresh) _lastNotified[h.Key] = now;
        var title = fresh.Count == 1 ? $"Heard {Describe(fresh[0])}" : $"Heard {fresh.Count} watched IDs";
        var text = $"{scanner}{(where.Length > 0 ? $": {where}" : "")}" + (fresh.Count > 1 ? $". {string.Join(", ", fresh.Select(Describe))}" : "");
        _notifier.Show(title, text, AlertSound, ShowAlertsTab);

        string Describe(IdEntry h)
        {
            var id = h.Kind == IdKind.Talkgroup ? call.TalkgroupId : call.UnitId;
            var kind = h.Kind == IdKind.Talkgroup ? "talkgroup" : "unit";
            return h.Name.Length > 0 ? $"{h.Name} ({kind} {id})" : $"{kind} {id}";
        }
    }

    private void ShowAlertsTab()
    {
        if (Application.Current?.MainWindow is { } w)
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
        }
        _main.SelectedTab = this;
    }

    public void Dispose()
    {
        Save();
        _notifier.Want(nameof(IdsViewModel), false);
    }
}
