using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScannerMaster.Core;
using ScannerMaster.Core.RadioReference;
using ScannerMaster.Sdr;

namespace ScannerMaster.App.ViewModels;

/// <summary>The Signal finder's RadioReference lookups: names and tones for found signals, and real systems for found trunked ones.</summary>
public sealed partial class SignalFinderViewModel
{
    private RadioReferenceCache? _rrCache;
    private RadioReferenceCache RrCache => _rrCache ??= new RadioReferenceCache(RadioReferenceCache.DefaultPath);

    /// <summary>RadioReference matches of the possible trunked systems, by their first control channel.</summary>
    private readonly Dictionary<long, SystemMatch> _systemMatches = [];

    private CancellationTokenSource? _lookupCts;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(LookUpCommand), nameof(LookUpSelectedCommand), nameof(StopLookUpCommand), nameof(RadioReferenceAccountCommand))]
    private bool _isLookingUp;

    /// <summary>Ignore the cached lookups and ask RadioReference again.</summary>
    [ObservableProperty] private bool _lookUpRefresh;

    /// <summary>Some signal has been looked up, so the RadioReference column is shown.</summary>
    [ObservableProperty] private bool _hasLookups;

    /// <summary>"Signed in as ..., El Paso County" or what's missing.</summary>
    [ObservableProperty] private string _radioReferenceStatus = "";

    private SystemMatch? MatchOf(TrunkedSystem sys) => sys.ControlHz.Count > 0 ? _systemMatches.GetValueOrDefault(sys.ControlHz[0]) : null;

    private RadioReferenceLogin Login()
    {
        var s = _app.RadioReference;
        return new RadioReferenceLogin(s.Username, Secret.Unprotect(s.ProtectedPassword), Secret.Unprotect(s.ProtectedAppKey));
    }

    private int? HomeZip =>
        _app.RadioReference.Zip is { Length: 5 } z && int.TryParse(z, NumberStyles.None, CultureInfo.InvariantCulture, out var zip) ? zip : null;

    /// <summary>The login, key and ZIP code are all set.</summary>
    private bool RadioReferenceReady => Login().IsComplete && HomeZip is not null;

    private void UpdateRadioReferenceStatus()
    {
        var s = _app.RadioReference;
        var login = Login();
        RadioReferenceStatus =
            s.Username.Length == 0 ? "Not set up: press Account… (needs a RadioReference Premium subscription)."
            : !login.IsComplete ? (s.ProtectedPassword.Length > 0 && login.Password.Length == 0
                ? "The saved password can't be read on this Windows account: enter it again under Account…"
                : "Enter the password and API key under Account….")
            : HomeZip is null ? $"{s.Username}: enter your ZIP code under Account…"
            : $"{s.Username}, ZIP {s.Zip}" + (s.SearchState ? ", county then state" : ", county only");
    }

    private bool NotLookingUp() => !IsLookingUp;

    [RelayCommand(CanExecute = nameof(NotLookingUp))]
    private void RadioReferenceAccount()
    {
        var s = _app.RadioReference;
        var login = Login();
        var dialog = new Views.RadioReferenceDialog(s, login.Password, login.AppKey);
        if (dialog.ShowDialog() != true) return;
        try
        {
            s.Username = dialog.Username;
            s.ProtectedPassword = Secret.Protect(dialog.Password);
            s.ProtectedAppKey = Secret.Protect(dialog.AppKey);
        }
        catch (InvalidOperationException ex)
        {
            Status = $"Account not saved: {ex.Message}";
            return;
        }
        if (s.Zip != dialog.Zip) _systemMatches.Clear();
        s.Zip = dialog.Zip;
        s.SearchState = dialog.SearchState;
        s.WriteTalkgroups = dialog.WriteTalkgroups;
        s.SkipEncrypted = dialog.SkipEncrypted;
        _app.Save();
        UpdateRadioReferenceStatus();
        Status = RadioReferenceReady ? "RadioReference account saved. Select signals and press Look up." : RadioReferenceStatus;
    }

    /// <summary>
    /// Looks the selected signals (or every one shown, with none or one selected) up in RadioReference: fills in names
    /// and tones the user hasn't set, and matches the possible trunked systems among them to real systems and sites.
    /// </summary>
    [RelayCommand(CanExecute = nameof(NotLookingUp))]
    private Task LookUp(System.Collections.IList? selected) => RunLookUpAsync(selected, onlySelected: false);

    /// <summary>Looks up just the selected signals, even one (the grid's right-click menu).</summary>
    [RelayCommand(CanExecute = nameof(NotLookingUp))]
    private Task LookUpSelected(System.Collections.IList? selected) => RunLookUpAsync(selected, onlySelected: true);

    private async Task RunLookUpAsync(System.Collections.IList? selected, bool onlySelected)
    {
        if (!RadioReferenceReady)
        {
            RadioReferenceAccount();
            if (!RadioReferenceReady) return;
        }
        var chosen = Rows(selected).Where(r => !r.IsGhost).ToList();
        var shown = Candidates.Where(r => !r.IsGhost).ToList();
        // One selected row is usually just the current row, so the button looks up everything shown;
        // the right-click menu's "Look up selected" is for one signal.
        var rows = onlySelected || chosen.Count > 1 ? chosen : shown;
        if (onlySelected && chosen.Count == 0)
        {
            Status = Rows(selected).Count > 0
                ? "The selected signals aren't in this sweep (greyed out), so there's nothing to look up for them."
                : "Select the signals to look up first.";
            return;
        }
        if (rows == shown && rows.Count > 20 && System.Windows.MessageBox.Show(
                $"Look up all {rows.Count:N0} signals shown in RadioReference?" + "\n\n" +
                "To look up just some, select them (or right-click one) and choose Look up selected.",
                "Look up in RadioReference", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes) return;
        if (rows.Count == 0)
        {
            Status = "Nothing to look up yet: run a sweep or open a saved one.";
            return;
        }

        _lookupCts = new CancellationTokenSource();
        var ct = _lookupCts.Token;
        IsLookingUp = true;
        var listed = 0;
        var done = 0;
        var systemsMatched = new List<string>();
        try
        {
            using var client = new RadioReferenceClient(Login());
            var lookup = new RadioReferenceLookup(client, RrCache) { Refresh = LookUpRefresh };
            Status = "Finding your county in RadioReference...";
            var place = await lookup.PlaceAsync(HomeZip!.Value, ct);

            foreach (var r in rows)
            {
                ct.ThrowIfCancellationRequested();
                Status = $"Looking up {++done} of {rows.Count} in {place}: {r.Frequency} MHz";
                var m = await lookup.LookUpAsync(r.ChannelHz, r.Tone, place, _app.RadioReference.SearchState, ct);
                Apply(r, m);
                if (m is not null) listed++;
                HasLookups = true;
            }

            // The possible trunked systems among them.
            var hz = rows.Select(r => r.ChannelHz).ToHashSet();
            var progress = new InlineProgress(p => Status = $"Matching trunked systems: {p}");
            foreach (var sys in _systems.Where(s => s.ControlHz.Concat(s.VoiceHz).Any(hz.Contains)).ToList())
            {
                ct.ThrowIfCancellationRequested();
                var m = await lookup.MatchSystemAsync(sys.ControlHz, sys.VoiceHz, place, _app.RadioReference.SearchState, progress, ct);
                if (m is null)
                {
                    _systemMatches.Remove(sys.ControlHz[0]);
                    continue;
                }
                _systemMatches[sys.ControlHz[0]] = m;
                systemsMatched.Add($"{sys.Name} is {m.System.Name} ({m.SiteName})");
                // Trunked site frequencies aren't conventional listings: say whose they are.
                foreach (var r in SystemRows(sys).Where(r => r.Reference is "" or NotListed))
                    if (m.SiteHz.Contains(r.ChannelHz))
                        r.Reference = $"{m.System.Name}, {m.SiteName}" + (m.ControlHz.Contains(r.ChannelHz) ? " (control)" : "");
            }

            Status = $"Looked up {rows.Count} signal{(rows.Count == 1 ? "" : "s")} in {place}: {listed} listed, {rows.Count - listed} not." +
                     (systemsMatched.Count > 0 ? " " + string.Join("; ", systemsMatched) + "." : "") +
                     (listed > 0 ? " Names and tones you hadn't changed were filled in." : "");
        }
        catch (OperationCanceledException)
        {
            Status = $"Lookup stopped after {done} of {rows.Count}.";
        }
        catch (RadioReferenceException ex)
        {
            Status = ex.IsLoginProblem ? $"{ex.Message} Check your account under Account…." : $"Lookup stopped: {ex.Message}";
            AppLog.Warn($"Signal finder: RadioReference lookup failed ({ex.Code}): {ex.Message}");
        }
        finally
        {
            RrCache.Save();
            IsLookingUp = false;
            _lookupCts.Dispose();
            _lookupCts = null;
            ApplyFilter();
        }
    }

    private const string NotListed = "Not listed";

    /// <summary>
    /// Reports progress straight away on the calling (UI) thread. Progress&lt;T&gt; posts its reports, so a late one could
    /// overwrite the final status.
    /// </summary>
    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        private readonly System.Windows.Threading.Dispatcher _ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;

        public void Report(string value)
        {
            if (_ui.CheckAccess()) report(value);
            else _ui.Invoke(() => report(value));
        }
    }

    /// <summary>Shows what RadioReference has, and fills in the name and tone unless the user set them.</summary>
    private static void Apply(CandidateRow r, FrequencyMatch? m)
    {
        if (m is null)
        {
            if (r.Reference.Length == 0 || r.Reference == NotListed) r.Reference = NotListed;
            return;
        }
        r.Reference = m.Summary;
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name == r.Info.SuggestedName) r.Name = m.Name;
        if (r.Tone.Length == 0 && m.Tone.Length > 0) r.Tone = m.Tone;
    }

    [RelayCommand(CanExecute = nameof(IsLookingUp))]
    private void StopLookUp() => _lookupCts?.Cancel();

    /// <summary>Matches one system (for Write system to card). Returns the match, or null and a note saying why not.</summary>
    private async Task<(SystemMatch? Match, string Note)> MatchOneSystemAsync(TrunkedSystem sys)
    {
        try
        {
            using var client = new RadioReferenceClient(Login());
            var lookup = new RadioReferenceLookup(client, RrCache);
            var place = await lookup.PlaceAsync(HomeZip!.Value);
            var m = await lookup.MatchSystemAsync(sys.ControlHz, sys.VoiceHz, place, _app.RadioReference.SearchState,
                new InlineProgress(p => Status = $"Matching {sys.Name}: {p}"));
            if (m is null) return (null, $" RadioReference has no system in {place} with this control channel.");
            _systemMatches[sys.ControlHz[0]] = m;
            ApplyFilter();
            return (m, "");
        }
        catch (RadioReferenceException ex)
        {
            AppLog.Warn($"Signal finder: RadioReference system match failed ({ex.Code}): {ex.Message}");
            return (null, $" Not matched in RadioReference: {ex.Message}");
        }
        finally
        {
            RrCache.Save();
        }
    }

    /// <summary>A system's talkgroups for the card (encrypted ones left out or set to avoid). Null and a note if they can't be had.</summary>
    private async Task<(IReadOnlyList<TrunkTalkgroup>? Talkgroups, string Note)> TalkgroupsForCardAsync(int sid)
    {
        try
        {
            using var client = new RadioReferenceClient(Login());
            var lookup = new RadioReferenceLookup(client, RrCache);
            var all = await lookup.TalkgroupsAsync(sid);
            var skip = _app.RadioReference.SkipEncrypted;
            var tgs = all.Where(t => !(skip && t.Encrypted))
                .Select(t => new TrunkTalkgroup(t.Category, t.Name, t.Decimal, t.AudioType, t.FunctionTag, Avoid: t.Encrypted))
                .ToList();
            var encrypted = all.Count(t => t.Encrypted);
            var what = encrypted == 1 ? "1 encrypted talkgroup was" : $"{encrypted} encrypted talkgroups were";
            var note = encrypted == 0 ? "" : skip ? $" {what} left out." : $" {what} set to avoid.";
            return (tgs, note);
        }
        catch (RadioReferenceException ex)
        {
            AppLog.Warn($"Signal finder: RadioReference talkgroups failed ({ex.Code}): {ex.Message}");
            return (null, $" Talkgroups not written: {ex.Message}");
        }
        finally
        {
            RrCache.Save();
        }
    }
}
