using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace DeskLink;

public partial class MainWindow
{
    private sealed record LogChoice(Guid Id, string Alias);
    private sealed record LogLine(LogEntry Entry)
    {
        public string Time => Entry.At.ToString("MM-dd HH:mm:ss");
        public string Level => Ui.L(Entry.Level.ToString());
        public string Source => Ui.L(Entry.SourceKey);
        public string Color => Entry.Level switch
        {
            Severity.Debug => "#637489", Severity.Info => "#1766CB", Severity.Warn => "#A9590C", _ => "#BE2626"
        };
        public string Content => Ui.L($"Event{Entry.Code}") +
            (Entry.Peer == 0 ? "" : $"  ·  {Entry.Peer:X8}") +
            (Entry.Value == 0 ? "" : $"  ·  {Entry.Value}" + (Entry.Code is EventCode.Passed or EventCode.TestFailed or EventCode.TestCancelled or >= EventCode.TestTimeout and <= EventCode.TestUnreachable ? " ms" : "")) +
            (Entry.Repeats > 1 ? "  × " + Entry.Repeats : "");
        public override string ToString() => $"{Entry.At:yyyy-MM-dd HH:mm:ss zzz}\t{Level}\t{Source}\t{Content}";
    }
    private LogLine[] entries = [];
    private (Guid Id, DateTime From, DateTime To, int Days) scope;
    private bool loadingChoices, loadingLogs;
    private long shownRevision = -1;
    private int generation;
    private Guid LogId => LogServer.SelectedItem is LogChoice { Id: var id } && id != Guid.Empty ? id : data.ActiveId;

    private void LogsClick(object sender, RoutedEventArgs e) => Navigate(LogsPage);
    private void SetCalendarLanguage() =>
        CustomRange.Language = System.Windows.Markup.XmlLanguage.GetLanguage(Ui.English ? "en-US" : "zh-CN");
    private void LogScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loadingChoices && IsLoaded) RefreshLogs(true);
    }
    private void RefreshLogs(bool force)
    {
        if (LogsPage.Visibility != Visibility.Visible) { generation++; shownRevision = -1; return; }
        var choices = data.Profiles.Select(p => new LogChoice(p.Id, p.DisplayAlias)).Prepend(new(Guid.Empty,
            Ui.L("FollowServer") + (data.Alias.Length == 0 ? "" : " · " + data.Alias))).ToArray();
        if (LogServer.ItemsSource is not LogChoice[] old || !old.SequenceEqual(choices))
        {
            var selectedId = (LogServer.SelectedItem as LogChoice)?.Id;
            loadingChoices = true;
            LogServer.ItemsSource = choices;
            LogServer.SelectedItem = choices.FirstOrDefault(x => x.Id == selectedId) ?? choices[0];
            loadingChoices = false;
        }
        CustomRange.Visibility = Periods.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
        var today = DateTime.Today;
        var from = Periods.SelectedIndex switch
        {
            1 => today.AddDays(-6), 2 => today.AddDays(-29), 3 => today.AddDays(1 - data.Retention),
            4 => FromDate.SelectedDate ?? today, _ => today
        };
        var to = Periods.SelectedIndex == 4 ? ToDate.SelectedDate ?? today : today;
        var next = (LogId, from, to, data.Retention);
        ClearServer.IsEnabled = LogId != Guid.Empty;
        if (force || scope != next)
        {
            generation++;
            loadingLogs = false;
            scope = next;
            entries = [];
            shownRevision = -1;
            Filter();
        }
        if (scope.Id == Guid.Empty) { LogCount.Text = Ui.L("ChooseServer"); return; }
        if (from > to) { LogCount.Text = Ui.L("DateError"); return; }
        if (loadingLogs || shownRevision == data.LogRevision) return;
        _ = ReadLogs(generation, data.LogRevision);
    }

    private async Task ReadLogs(int ticket, long revision)
    {
        loadingLogs = true;
        try
        {
            var request = new LogQuery(scope.From, scope.To);
            var recent = new List<LogLine>();
            // Read only the new prefix on refresh. Clear, deletion, retention or a
            // changed date interval invalidate the whole snapshot.
            var anchor = entries.LastOrDefault()?.Entry;
            bool reached = false;
            while (request != null)
            {
                var reply = await Send(new("logs", ProfileId: scope.Id, Logs: request));
                if (ticket != generation || exiting) return;
                var page = reply.LogPage ?? throw new IOException();
                foreach (var row in page.Entries)
                {
                    if (row == anchor) { reached = true; break; }
                    recent.Add(new(row));
                }
                if (reached) break;
                request = page.Next;
            }
            shownRevision = revision;
            if (reached && recent.Count == 0) return;
            recent.Reverse();
            entries = reached ? [..entries, ..recent] : recent.ToArray();
            Filter();
        }
        catch (Exception error)
        {
            if (ticket == generation && !exiting) LogCount.Text = Ui.Error(error);
        }
        finally { if (ticket == generation) loadingLogs = false; }
    }

    private void FilterChanged(object sender, RoutedEventArgs e) { if (IsLoaded) Filter(); }
    private void Filter()
    {
        var query = SearchLogs.Text.Trim();
        int level = Levels.SelectedIndex - 1;
        var matching = entries.Where(x => (level < 0 || (int)x.Entry.Level == level) &&
            (query.Length == 0 || x.ToString().Contains(query, StringComparison.CurrentCultureIgnoreCase))).ToArray();
        var selected = LogGrid.SelectedItems.Cast<LogLine>().ToArray();
        LogGrid.ItemsSource = matching;
        foreach (var row in matching.Intersect(selected)) LogGrid.SelectedItems.Add(row);
        if (ScrollLogs.IsChecked == true && matching.Length > 0) LogGrid.ScrollIntoView(matching[^1]);
        LogCount.Text = Ui.L("LogCount", matching.Length, data.Retention) + (data.LogError ? " · " + Ui.L("LogError") : "");
    }
    private void CopyLogClick(object sender, RoutedEventArgs e)
    {
        if (LogGrid.SelectedItems.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, LogGrid.SelectedItems.Cast<LogLine>().Select(x => x.ToString())));
            ShowNotice(Ui.L("LogCopied"));
        }
        catch (Exception) { ShowNotice(Ui.L("ClipboardBusy"), true); }
    }
    private void OpenLogsClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(LogsPath.Text) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) { ShowNotice(Ui.Error(error), true); }
    }
    private async void ClearLogClick(object sender, RoutedEventArgs e)
    {
        bool all = sender == ClearAll;
        Guid id = all ? Guid.Empty : LogId;
        string message = all ? Ui.L("ConfirmAll") : Ui.L("ConfirmLogs", data.Profiles.Single(p => p.Id == id).DisplayAlias);
        if (MessageBox.Show(this, message, Ui.L("ClearLogs"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Run(async () =>
        {
            await Send(new(all ? "clear-all-logs" : "clear-logs", ProfileId: id));
            generation++;
            entries = [];
            LogGrid.ItemsSource = null;
            Refresh(true);
            ShowNotice(Ui.L("Cleared"));
        });
    }
}
