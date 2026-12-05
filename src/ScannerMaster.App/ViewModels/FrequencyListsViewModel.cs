using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ScannerMaster.Core;
using Uniden.Protocol;

namespace ScannerMaster.App.ViewModels;

/// <summary>A frequency list kept by the app, stored as lists\&lt;name&gt;.smclist.json.</summary>
public sealed partial class SavedList : ObservableObject
{
    public SavedList(FrequencyList list, string path)
    {
        List = list;
        Path = path;
        _name = list.Name;
    }

    public FrequencyList List { get; }
    public string Path { get; set; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private bool _isDirty;

    public string Summary =>
        $"{List.Entries.Count(e => e.Kind == EntryKind.Conventional)} frequencies, {List.Entries.Count(e => e.Kind == EntryKind.Talkgroup)} talkgroups";

    public void RefreshSummary() => OnPropertyChanged(nameof(Summary));

    public override string ToString() => Name;
}

/// <summary>
/// The "Frequency lists" tab: the app's own lists (edit, import/export CSV and JSON), reading a
/// favorites list live from a connected scanner, and the scanner's microSD card (back up, restore,
/// import lists, write a list).
/// </summary>
public sealed partial class FrequencyListsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly string _folder = System.IO.Path.Combine(AppPaths.DataFolder, "lists");

    public FrequencyListsViewModel(MainViewModel main)
    {
        _main = main;
        LoadSavedLists();
    }

    /// <summary>Accessible name of the tab.</summary>
    public override string ToString() => "Frequency lists";

    [ObservableProperty] private string _status = "";

    // ------------------------------------------------------------------ my lists

    public ObservableCollection<SavedList> Lists { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DeleteListCommand), nameof(DuplicateListCommand), nameof(ExportListCommand),
        nameof(SaveListCommand), nameof(AddEntryCommand), nameof(WriteToCardCommand))]
    private SavedList? _selectedList;

    public ObservableCollection<FrequencyEntry> Entries { get; } = [];

    public IReadOnlyList<string> Modulations { get; } = ["AUTO", "NFM", "FM", "WFM", "AM", "FMB"];
    public IReadOnlyList<EntryKind> Kinds { get; } = [EntryKind.Conventional, EntryKind.Talkgroup];

    partial void OnSelectedListChanging(SavedList? value)
    {
        if (SelectedList is { IsDirty: true } old) Save(old);
    }

    partial void OnSelectedListChanged(SavedList? value)
    {
        Entries.CollectionChanged -= OnEntriesChanged;
        Entries.Clear();
        if (value is not null)
            foreach (var e in value.List.Entries) Entries.Add(e);
        Entries.CollectionChanged += OnEntriesChanged;
        ListName = value?.Name ?? "";
    }

    private void OnEntriesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (SelectedList is not { } s) return;
        s.List.Entries = Entries.ToList();
        MarkDirty();
    }

    /// <summary>Called by the view when a grid cell edit is committed. The change is saved a moment later.</summary>
    public void MarkDirty()
    {
        if (SelectedList is not { } s) return;
        s.IsDirty = true;
        s.RefreshSummary();
        _autoSave ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1.5),
            System.Windows.Threading.DispatcherPriority.Background, (_, _) =>
            {
                _autoSave?.Stop();
                SaveAll();
            }, System.Windows.Threading.Dispatcher.CurrentDispatcher);
        _autoSave.Stop();
        _autoSave.Start();
    }

    private System.Windows.Threading.DispatcherTimer? _autoSave;

    [ObservableProperty] private string _listName = "";

    partial void OnListNameChanged(string value)
    {
        if (SelectedList is not { } s || string.IsNullOrWhiteSpace(value) || value == s.Name) return;
        s.Name = s.List.Name = value.Trim();
        MarkDirty();
    }

    private void LoadSavedLists()
    {
        Directory.CreateDirectory(_folder);
        foreach (var path in Directory.EnumerateFiles(_folder, "*" + FrequencyList.JsonExtension).Order())
        {
            try { Lists.Add(new SavedList(FrequencyList.LoadJson(path), path)); }
            catch (Exception ex)
            {
                // Keep the unreadable file, and use the copy from the save before it if there is one.
                AppLog.Warn($"Could not load list {path}: {ex.Message}");
                var backup = AtomicFile.BackupPath(path);
                FrequencyList? earlier = null;
                try { if (File.Exists(backup)) earlier = FrequencyList.LoadJson(backup); }
                catch (Exception bex) { AppLog.Warn($"Could not load {backup}: {bex.Message}"); }
                var aside = AtomicFile.SetAside(path);
                if (earlier is not null)
                {
                    var item = new SavedList(earlier, path);
                    Save(item);
                    Lists.Add(item);
                }
                Status = $"The list file {System.IO.Path.GetFileName(path)} couldn't be read" +
                         (earlier is not null ? "; its copy from the save before was used" : "") +
                         (aside is not null ? $". The unreadable file was kept as {System.IO.Path.GetFileName(aside)}." : ".");
            }
        }
        SelectedList = Lists.FirstOrDefault();
    }

    private SavedList AddList(FrequencyList list)
    {
        var item = new SavedList(list, UniquePath(list.Name));
        Save(item);
        Lists.Add(item);
        SelectedList = item;
        return item;
    }

    /// <summary>
    /// Appends entries to a list (or to a new list called <paramref name="newListName"/> when
    /// <paramref name="target"/> is null), saves it and selects it. Used by the Signal finder.
    /// </summary>
    public SavedList AddEntries(SavedList? target, string newListName, IEnumerable<FrequencyEntry> entries)
    {
        target ??= AddList(new FrequencyList { Name = newListName, Source = "Found with the Signal finder" });
        if (SelectedList != target) SelectedList = target;
        foreach (var e in entries) Entries.Add(e);
        Save(target);
        target.RefreshSummary();
        return target;
    }

    /// <summary>Every conventional frequency in the saved lists, sorted (for "already known" checks).</summary>
    public long[] KnownFrequencies()
    {
        var all = Lists.SelectMany(l => l == SelectedList ? Entries.AsEnumerable() : l.List.Entries)
            .Where(e => e.Kind == EntryKind.Conventional && e.FrequencyHz is not null)
            .Select(e => e.FrequencyHz!.Value)
            .ToArray();
        Array.Sort(all);
        return all;
    }

    /// <summary>The conventional channels in every list, with their names, by frequency (one per frequency).</summary>
    public IReadOnlyList<ScannerMaster.Sdr.NamedChannel> KnownChannels() =>
        Lists.SelectMany(l => l == SelectedList ? Entries.AsEnumerable() : l.List.Entries)
            .Where(e => e.Kind == EntryKind.Conventional && e.FrequencyHz is not null)
            .GroupBy(e => e.FrequencyHz!.Value)
            .Select(g => new ScannerMaster.Sdr.NamedChannel(g.Key, g.First().Name))
            .OrderBy(c => c.Hz)
            .ToList();

    private string UniquePath(string name)
    {
        var safe = string.Concat(name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        if (safe.Length == 0) safe = "list";
        var path = System.IO.Path.Combine(_folder, safe + FrequencyList.JsonExtension);
        for (var i = 2; File.Exists(path); i++) path = System.IO.Path.Combine(_folder, $"{safe} ({i}){FrequencyList.JsonExtension}");
        return path;
    }

    private void Save(SavedList item)
    {
        try
        {
            item.List.Entries = item == SelectedList ? Entries.ToList() : item.List.Entries;
            item.List.SaveJson(item.Path);
            item.IsDirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Could not save '{item.Name}': {ex.Message}";
        }
    }

    /// <summary>Saves any unsaved changes (called when the app closes).</summary>
    public void SaveAll()
    {
        foreach (var l in Lists.Where(l => l.IsDirty)) Save(l);
    }

    private bool HasSelection() => SelectedList is not null;

    [RelayCommand]
    private void NewList()
    {
        var n = 1;
        while (Lists.Any(l => l.Name == $"New list {n}")) n++;
        AddList(new FrequencyList { Name = $"New list {n}", Source = "Created in Scanner Master Control" });
        Status = "New list created. Add frequencies in the grid; changes are saved automatically.";
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void SaveList()
    {
        if (SelectedList is { } s)
        {
            Save(s);
            Status = $"Saved '{s.Name}'.";
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void DuplicateList()
    {
        if (SelectedList is not { } s) return;
        var copy = new FrequencyList
        {
            Name = s.Name + " (copy)",
            Description = s.List.Description,
            Source = s.List.Source,
            Entries = Entries.Select(e => e.Clone()).ToList(),
        };
        AddList(copy);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void DeleteList()
    {
        if (SelectedList is not { } s) return;
        if (MessageBox.Show($"Delete the list '{s.Name}'?\n\nIt is moved to the Recycle Bin.", "Delete list",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            if (File.Exists(s.Path))
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(s.Path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            Status = $"Could not delete: {ex.Message}";
            return;
        }
        s.IsDirty = false;
        var index = Lists.IndexOf(s);
        Lists.Remove(s);
        SelectedList = Lists.Count == 0 ? null : Lists[Math.Min(index, Lists.Count - 1)];
        Status = $"Deleted '{s.Name}' (in the Recycle Bin).";
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void AddEntry()
    {
        var last = Entries.LastOrDefault();
        Entries.Add(new FrequencyEntry
        {
            System = last?.System ?? "",
            Department = last?.Department ?? "",
            Name = "New channel",
            Modulation = last?.Modulation ?? "AUTO",
        });
    }

    [RelayCommand]
    private void RemoveEntries(System.Collections.IList? selected)
    {
        var rows = selected?.OfType<FrequencyEntry>().ToList() ?? [];
        if (rows.Count == 0)
        {
            Status = "Select the channels to remove first (Ctrl+click or Shift+click for several).";
            return;
        }
        var what = rows.Count == 1 ? $"'{rows[0].Name}'" : $"these {rows.Count} channels";
        if (MessageBox.Show($"Remove {what} from the list?", "Remove channels",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        foreach (var e in rows) Entries.Remove(e);
        Status = rows.Count == 1 ? $"Removed {what}." : $"Removed {rows.Count} channels.";
    }

    [RelayCommand]
    private void ImportFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import frequency list",
            Filter = "Frequency lists (*.csv;*.smclist.json)|*.csv;*.json|CSV (*.csv)|*.csv|Scanner Master Control list (*.smclist.json)|*.json",
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;
        var messages = new List<string>();
        foreach (var file in dlg.FileNames)
        {
            try
            {
                FrequencyList list;
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    list = FrequencyList.LoadJson(file);
                }
                else
                {
                    list = FrequencyList.LoadCsv(file, out var warnings);
                    messages.AddRange(warnings.Take(5).Select(w => $"{Path.GetFileName(file)}: {w}"));
                    if (warnings.Count > 5) messages.Add($"{Path.GetFileName(file)}: … and {warnings.Count - 5} more skipped rows");
                }
                AddList(list);
                messages.Insert(0, $"Imported '{list.Name}': {list.Entries.Count} channels.");
            }
            catch (Exception ex) when (ex is IOException or FormatException or System.Text.Json.JsonException)
            {
                messages.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }
        Status = string.Join("  ", messages.Take(3));
        if (messages.Count > 1)
            MessageBox.Show(string.Join("\n", messages), "Import", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ExportList()
    {
        if (SelectedList is not { } s) return;
        Save(s);
        var dlg = new SaveFileDialog
        {
            Title = "Export frequency list",
            Filter = "CSV (*.csv)|*.csv|Scanner Master Control list (*.smclist.json)|*.smclist.json|CHIRP CSV, for other radios (*.csv)|*.csv",
            FileName = Path.GetFileNameWithoutExtension(UniquePath(s.Name)),
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            if (dlg.FilterIndex == 3)
            {
                var (written, skipped) = s.List.SaveChirpCsv(dlg.FileName);
                Status = $"Exported {written} channels of '{s.Name}' for CHIRP to {dlg.FileName}" +
                         (skipped > 0 ? $" ({skipped} talkgroups left out: CHIRP has no trunking)." : ".") +
                         " In CHIRP, open it and copy the channels into your radio's memories.";
                return;
            }
            if (dlg.FilterIndex == 2 || dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) s.List.SaveJson(dlg.FileName);
            else s.List.SaveCsv(dlg.FileName);
            Status = $"Exported '{s.Name}' to {dlg.FileName}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Export failed: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------ from a connected scanner

    public ObservableCollection<ScannerViewModel> ConnectedScanners { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(LoadScannerListsCommand))]
    private ScannerViewModel? _sourceScanner;

    public ObservableCollection<ScannerElement> ScannerFavorites { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ReadFromScannerCommand))]
    private ScannerElement? _sourceFavorites;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ReadFromScannerCommand), nameof(LoadScannerListsCommand))]
    private bool _isReading;

    [RelayCommand]
    private void RefreshScanners()
    {
        var current = SourceScanner;
        ConnectedScanners.Clear();
        foreach (var s in _main.Scanners.Where(s => s.IsConnected)) ConnectedScanners.Add(s);
        SourceScanner = ConnectedScanners.Contains(current!) ? current : ConnectedScanners.FirstOrDefault();
        if (ConnectedScanners.Count == 0) Status = "No scanner is connected. Connect one in its tab first.";
    }

    private bool CanLoadScannerLists() => SourceScanner is not null && !IsReading;

    [RelayCommand(CanExecute = nameof(CanLoadScannerLists))]
    private async Task LoadScannerListsAsync()
    {
        if (SourceScanner is not { } s) return;
        IsReading = true;
        try
        {
            var fl = await s.GetFavoritesListsAsync();
            ScannerFavorites.Clear();
            // Skip pseudo-lists: Full Database (no index) and "Search with Scan" (index 0xFE000000).
            foreach (var item in fl.Items.Where(i => i.Index is < 0xF0000000)) ScannerFavorites.Add(item);
            SourceFavorites = ScannerFavorites.FirstOrDefault();
            Status = $"{ScannerFavorites.Count} favorites lists on {s.Name}.";
        }
        catch (Exception ex)
        {
            Status = $"Could not read favorites lists: {ex.Message}";
        }
        finally
        {
            IsReading = false;
        }
    }

    private bool CanReadFromScanner() => SourceScanner is not null && SourceFavorites is not null && !IsReading;

    [RelayCommand(CanExecute = nameof(CanReadFromScanner))]
    private async Task ReadFromScannerAsync()
    {
        if (SourceScanner is not { } s || SourceFavorites is not { } fl) return;
        IsReading = true;
        try
        {
            var progress = new Progress<string>(p => Status = $"Reading {fl.Name}: {p}…");
            var list = await s.ReadFavoritesListAsync(fl, progress);
            AddList(list);
            Status = $"Read '{list.Name}' from {s.Name}: {list.Entries.Count} channels.";
        }
        catch (Exception ex)
        {
            Status = $"Reading failed: {ex.Message}";
        }
        finally
        {
            IsReading = false;
        }
    }

    // ------------------------------------------------------------------ SD card

    public ObservableCollection<ScannerCard> Cards { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(BackupCardCommand), nameof(RestoreCardCommand), nameof(ImportFromCardCommand),
        nameof(WriteToCardCommand), nameof(OpenCardBackupsCommand))]
    private ScannerCard? _selectedCard;

    public ObservableCollection<CardFavoritesList> CardLists { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ImportFromCardCommand))]
    private CardFavoritesList? _selectedCardList;

    partial void OnSelectedCardChanged(ScannerCard? value)
    {
        CardLists.Clear();
        if (value is null) return;
        try
        {
            foreach (var l in value.ReadFavoritesLists()) CardLists.Add(l);
            SelectedCardList = CardLists.FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Could not read the card: {ex.Message}";
        }
    }

    [RelayCommand]
    private void FindCards()
    {
        Cards.Clear();
        foreach (var c in ScannerCard.FindAll()) Cards.Add(c);
        SelectedCard = Cards.FirstOrDefault();
        Status = Cards.Count == 0
            ? "No scanner card found. Set the scanner's USB mode to Mass Storage (or put its microSD card in a card reader), then try again."
            : $"Found {Cards.Count} scanner card{(Cards.Count == 1 ? "" : "s")}: {string.Join(", ", Cards)}. {CardLists.Count} favorites lists.";
    }

    private bool HasCard() => SelectedCard is not null;

    /// <summary>A backup, restore or write is running (in the background: a card over USB can take a while).</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(BackupCardCommand), nameof(RestoreCardCommand), nameof(WriteToCardCommand))]
    private bool _cardBusy;

    private bool CanUseCard() => SelectedCard is not null && !CardBusy;

    [RelayCommand(CanExecute = nameof(CanUseCard))]
    private async Task BackupCard()
    {
        if (SelectedCard is not { } card) return;
        var dlg = new SaveFileDialog
        {
            Title = "Back up scanner card",
            Filter = "Card backup (*.zip)|*.zip",
            FileName = Path.GetFileName(ScannerCard.DefaultBackupPath()),
            InitialDirectory = Path.GetDirectoryName(ScannerCard.DefaultBackupPath()),
        };
        Directory.CreateDirectory(dlg.InitialDirectory!);
        if (dlg.ShowDialog() != true) return;
        CardBusy = true;
        Status = $"Backing up {card.Root}…";
        try
        {
            var file = dlg.FileName;
            await Task.Run(() => card.Backup(file));
            Status = $"Backed up favorites lists and settings to {dlg.FileName}.";
            AppLog.Info($"Card {card.Root} backed up to {dlg.FileName}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Backup failed: {ex.Message}";
        }
        finally
        {
            CardBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseCard))]
    private async Task RestoreCard()
    {
        if (SelectedCard is not { } card) return;
        var dlg = new OpenFileDialog
        {
            Title = "Restore scanner card from backup",
            Filter = "Card backup (*.zip)|*.zip",
            InitialDirectory = Path.GetDirectoryName(ScannerCard.DefaultBackupPath()),
        };
        if (dlg.ShowDialog() != true) return;
        if (MessageBox.Show(
                $"Restore the favorites lists and settings on {card.Root} from:\n{dlg.FileName}\n\n" +
                "All favorites lists on the card are replaced by the ones in the backup (lists added since are removed), " +
                "and the scanner settings (profile.cfg) are restored. The database and recordings are not touched.\n\n" +
                "The card is backed up automatically first.",
                "Restore scanner card", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        CardBusy = true;
        Status = $"Restoring {card.Root} (backing it up first)…";
        try
        {
            var file = dlg.FileName;
            var safety = await Task.Run(() => card.Restore(file));
            OnSelectedCardChanged(card);
            Status = $"Restored. The previous contents were saved to {safety}. Eject the card / switch the scanner out of Mass Storage mode.";
            AppLog.Info($"Card {card.Root} restored from {dlg.FileName} (safety backup {safety})");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Status = $"Restore failed: {ex.Message}";
        }
        finally
        {
            CardBusy = false;
        }
    }

    private bool CanImportFromCard() => SelectedCard is not null && SelectedCardList is not null && !CardBusy;

    [RelayCommand(CanExecute = nameof(CanImportFromCard))]
    private void ImportFromCard()
    {
        if (SelectedCard is not { } card || SelectedCardList is not { } fav) return;
        try
        {
            var list = card.ReadFavoritesList(fav);
            AddList(list);
            Status = $"Imported '{list.Name}' from the card: {list.Entries.Count} channels.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Import failed: {ex.Message}";
        }
    }

    private bool CanWriteToCard() => SelectedCard is not null && SelectedList is not null && !CardBusy;

    [RelayCommand(CanExecute = nameof(CanWriteToCard))]
    private async Task WriteToCard()
    {
        if (SelectedCard is not { } card || SelectedList is not { } s) return;
        Save(s);
        var conventional = s.List.Entries.Count(e => e.Kind == EntryKind.Conventional && e.FrequencyHz is not null);
        var talkgroups = s.List.Entries.Count(e => e.Kind == EntryKind.Talkgroup);
        if (conventional == 0)
        {
            Status = "This list has no conventional frequencies. Only conventional channels can be written to the card.";
            return;
        }
        if (MessageBox.Show(
                $"Add '{s.Name}' to the scanner card {card.Root} as a new favorites list?\n\n" +
                $"{conventional} conventional channels will be written" +
                (talkgroups > 0 ? $"; {talkgroups} talkgroups will be skipped (trunked systems need sites)." : ".") + "\n\n" +
                "The file layout is copied from a conventional list already on the card. The card is backed up automatically first. " +
                "Afterwards, switch the scanner out of Mass Storage mode; it loads the new list on restart.",
                "Write to scanner card", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        CardBusy = true;
        Status = $"Writing '{s.Name}' to {card.Root} (backing the card up first)…";
        try
        {
            var list = s.List;
            var (file, backup, written) = await Task.Run(() => card.WriteConventionalList(list));
            OnSelectedCardChanged(card);
            Status = $"Wrote {written} channels as {file}. Backup: {backup}";
            AppLog.Info($"Wrote list '{s.Name}' to card {card.Root} as {file} ({written} channels); backup {backup}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Status = $"Not written: {ex.Message}";
        }
        finally
        {
            CardBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasCard))]
    private void OpenCardBackups()
    {
        var dir = Path.GetDirectoryName(ScannerCard.DefaultBackupPath())!;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }
}
