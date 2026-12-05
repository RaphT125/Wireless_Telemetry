using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Telemetry.Contracts;

namespace Telemetry.Client;

public record LapRow(LapDto? Lap, string Label);

public partial class MainWindow : Window
{
    private readonly ClientApi api;
    private readonly List<string> checkedChannels = [];
    private static readonly string[] DefaultChannels = ["GPS_SPEED", "RPM", "THROTTLE", "F_BP", "R_BP"];
    private List<SignalInfo> signals = [];
    private ChannelWindow? channelWindow;
    private SessionDto? selected;
    private double[] gpsSeconds = [];
    private double[] gpsLat = [];
    private double[] gpsLon = [];
    private double[] rawLat = [];
    private double[] rawLon = [];
    private List<LapOffsetDto> lapOffsets = [];
    private int lapFrom;
    private int lapTo;
    private double[] accSeconds = [];
    private double[] accLat = [];
    private double[] accInline = [];
    private int accFrom;
    private int accTo;
    private readonly DispatcherTimer playTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch playClock = new();
    private bool playing;
    private double playFrom;
    private double? startSeconds;
    private double viewFrom;
    private double viewTo;
    private readonly DispatcherTimer healthTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool pinging;
    private bool connected;
    private string? liveDevice;
    private int healthTicks;
    private bool suppressSelection;

    public MainWindow(string baseUrl, IReadOnlyList<string>? hosting = null)
    {
        api = new ClientApi(baseUrl);
        Theme.Set(false);
        InitializeComponent();
        ComparePageView.Init(api);
        if (hosting is { Count: > 0 })
        {
            HostText.Text = "Others can connect to:\n" + string.Join("\n", hosting);
            HostText.Visibility = Visibility.Visible;
        }
        Graphs.CursorMoved += seconds => ShowAt(seconds, false);
        TrackLines.Hovered += i => HoverMap(i);
        TrackWorld.Hovered += i => HoverMap(i);
        Graphs.StartChosen += seconds =>
        {
            startSeconds = seconds;
            if (playing)
            {
                playFrom = Math.Clamp(seconds, viewFrom, viewTo);
                playClock.Restart();
            }
        };
        playTimer.Tick += PlayTick;
        ComparePageView.PlayingChanged += on => PlayButton.Content = on ? "Pause" : "Play";
        ComparePageView.PlayTimeChanged += t => PlayTime.Text = $"{t:0.00} s";
        healthTimer.Tick += async (_, _) => await CheckHealth();
        Graphs.ExportRequested += OpenExport;
        Loaded += async (_, _) => await LoadSessions();
    }

    private async Task LoadAcc()
    {
        if (selected is null)
            return;

        var acc = Zeroing.Apply(await api.GetData(selected.SessionID, ["LATERAL_ACC", "INLINE_ACC"]));
        var latAcc = acc?.Signals.FirstOrDefault(s => s.Signal == "LATERAL_ACC");
        var inAcc = acc?.Signals.FirstOrDefault(s => s.Signal == "INLINE_ACC");
        var m = Math.Min(latAcc?.Values.Length ?? 0, inAcc?.Values.Length ?? 0);
        accSeconds = (latAcc?.TimesMs ?? [])[..m].Select(t => t / 1000).ToArray();
        accLat = (latAcc?.Values ?? [])[..m];
        accInline = (inAcc?.Values ?? [])[..m];
    }

    private async void Zero_Changed(object sender, RoutedEventArgs e)
    {
        Zeroing.Enabled = ZeroButton.IsChecked == true;
        if (selected is null)
            return;

        await LoadAcc();
        UpdateGForceData();
        await RefreshGraphs();
    }

    private void EditSession_Click(object sender, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is not SessionDto session)
            return;

        var window = new SessionEditWindow(api, session) { Owner = this };
        if (window.ShowDialog() == true && window.Updated is not null)
            ReplaceSession(window.Updated, window.Updated.TrackID != session.TrackID);
    }

    private async void DeleteSession_Click(object sender, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is not SessionDto session)
            return;

        var minutes = (session.TimeEnd - session.TimeStart).TotalMinutes;
        var answer = MessageBox.Show(this,
            $"Permanently delete '{session.SName}' and all {minutes:0.0} min of its data from {session.Device}?\n\nThis can't be undone.",
            "Delete session", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;

        if (!await api.DeleteSession(session.SessionID))
        {
            MessageBox.Show(this, "Couldn't delete that session.", "Delete session", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        SessionList.SelectedItem = null;
        SessionList.ItemsSource = (SessionList.ItemsSource as IEnumerable<SessionDto> ?? []).Where(s => s.SessionID != session.SessionID).ToList();
    }

    private void ApplyAlignment()
    {
        gpsLat = (double[])rawLat.Clone();
        gpsLon = (double[])rawLon.Clone();
        if (selected is null || AlignButton.IsChecked != true || lapOffsets.Count == 0)
            return;

        var spans = lapOffsets
            .Select(o => (From: (o.TimeStart - selected.TimeStart).TotalSeconds, To: (o.TimeEnd - selected.TimeStart).TotalSeconds, o.DLat, o.DLon))
            .OrderBy(s => s.From)
            .ToList();

        for (var i = 0; i < gpsLat.Length && i < gpsSeconds.Length; i++)
        {
            var t = gpsSeconds[i];
            var k = spans.FindIndex(s => t >= s.From && t <= s.To);
            var span = k >= 0 ? spans[k] : t < spans[0].From ? spans[0] : spans[^1];
            gpsLat[i] += span.DLat;
            gpsLon[i] += span.DLon;
        }
    }

    private void Align_Changed(object sender, RoutedEventArgs e)
    {
        ApplyAlignment();
        if (gpsLat.Length == 0 || lapTo > gpsLat.Length)
            return;

        TrackLines.Show(gpsLat[lapFrom..lapTo], gpsLon[lapFrom..lapTo]);
        TrackWorld.Show(gpsLat[lapFrom..lapTo], gpsLon[lapFrom..lapTo]);
    }

    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (selected is null)
            return;

        if (selected.TrackID is not Guid trackId)
        {
            ModeText.Text = "Assign a track to this session first (Edit, then Track)";
            return;
        }

        var track = await api.GetTrack(trackId);
        await OpenCompare(trackId, selected.SessionID, track is null ? "" : $"{track.Venue} / {track.Name}");
    }

    private async Task OpenCompare(Guid trackId, Guid? sessionId, string label)
    {
        StopPlay();
        MenuButton.IsChecked = false;
        ShowCompare(true);
        ModeText.Text = $"Compare: {label}";
        if (signals.Count == 0)
            signals = await api.ListSignals();
        await ComparePageView.Open(trackId, sessionId, signals, checkedChannels.ToList());
    }

    private void ShowCompare(bool on) => ShowPage(on ? ComparePageView : null);

    private void ShowPage(UIElement? page)
    {
        if (page != LivePageView)
            _ = LivePageView.Stop();
        if (page != ComparePageView)
            ComparePageView.StopPlay();

        ComparePageView.Visibility = page == ComparePageView ? Visibility.Visible : Visibility.Collapsed;
        LivePageView.Visibility = page == LivePageView ? Visibility.Visible : Visibility.Collapsed;
        GraphsPanel.Visibility = page is null ? Visibility.Visible : Visibility.Collapsed;
        SidePanel.Visibility = page is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UncheckOtherNav(object keep)
    {
        foreach (var button in new[] { SessionsButton, TracksButton, CompareNavButton, UnassignedNavButton })
        {
            if (button != keep)
                button.IsChecked = false;
        }
    }

    private void SessionsButton_Checked(object sender, RoutedEventArgs e) => UncheckOtherNav(sender);

    private async void TracksButton_Checked(object sender, RoutedEventArgs e)
    {
        UncheckOtherNav(sender);
        TrackList.ItemsSource = await TrackItem.LoadAll(api);
    }

    private async void CompareNavButton_Checked(object sender, RoutedEventArgs e)
    {
        UncheckOtherNav(sender);
        CompareTrackList.ItemsSource = await TrackItem.LoadAll(api);
    }

    private async void UnassignedNavButton_Checked(object sender, RoutedEventArgs e)
    {
        UncheckOtherNav(sender);
        await LoadUnassigned();
    }

    private async Task LoadUnassigned()
    {
        UnassignedText.Text = "Looking for runs with no session...";
        var runs = await api.ListUnassigned();
        if (runs is null)
        {
            UnassignedList.ItemsSource = null;
            UnassignedText.Text = "Couldn't load unassigned runs. The server returned an error or isn't running the latest API.";
            return;
        }
        UnassignedList.ItemsSource = runs.Select(r => new UnassignedRow(r)).ToList();
        UnassignedText.Text = runs.Count == 0
            ? "No unassigned runs"
            : $"{runs.Count} run(s) with no session";
    }

    private async void MakeSession_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UnassignedRow row)
            return;

        var run = row.Run;
        var name = $"{run.TimeStart.ToLocalTime():yyyy-MM-dd HH:mm} ({run.Device})";
        try
        {
            await api.CreateSession(new CreateSessionRequest(name, null, run.Device, run.TimeStart, run.TimeEnd, null));
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            UnassignedText.Text = "Couldn't create the session. Is the server connected?";
            return;
        }

        await RefreshSessions();
        await LoadUnassigned();
    }

    private async void DeleteRun_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UnassignedRow row)
            return;

        var run = row.Run;
        var answer = MessageBox.Show(this,
            $"Permanently delete {row.Detail} of data from {run.Device}, starting {run.TimeStart.ToLocalTime():yyyy-MM-dd HH:mm:ss}?\n\nThis can't be undone.",
            "Delete data", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;

        if (!await api.DeleteDataRange(run.Device, run.TimeStart, run.TimeEnd))
        {
            UnassignedText.Text = "Couldn't delete that run.";
            return;
        }

        await LoadUnassigned();
    }

    private async void CompareTrackList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CompareTrackList.SelectedItem is not TrackItem item)
            return;

        SessionList.SelectedItem = null;
        TrackList.SelectedItem = null;
        await OpenCompare(item.Id, null, item.Label);
    }

    private async void DeleteTrack_Click(object sender, RoutedEventArgs e)
    {
        if (TrackList.SelectedItem is not TrackItem item)
            return;

        var used = (SessionList.ItemsSource as IEnumerable<SessionDto> ?? []).Count(s => s.TrackID == item.Id);
        var answer = MessageBox.Show(this,
            $"Permanently delete track '{item.Label}'?" + (used > 0 ? $"\n\n{used} session(s) use it and will have no track afterwards." : "") + "\n\nThis can't be undone.",
            "Delete track", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;

        if (!await api.DeleteTrack(item.Id))
        {
            MessageBox.Show(this, "Couldn't delete that track.", "Delete track", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        TrackList.SelectedItem = null;
        TrackLines.SetTrack(null);
        ModeText.Text = "";
        if (selected?.TrackID == item.Id)
            SessionList.SelectedItem = null;
        TrackList.ItemsSource = await TrackItem.LoadAll(api);
        await RefreshSessions();
    }

    private async void TrackList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TrackList.SelectedItem is not TrackItem item)
            return;

        var track = await api.GetTrack(item.Id);
        if (track is null)
            return;

        SessionList.SelectedItem = null;
        CompareTrackList.SelectedItem = null;
        ShowCompare(false);
        MenuButton.IsChecked = false;
        gpsSeconds = [];
        accSeconds = [];
        TrackLines.SetTrack(track);
        TrackLines.Show([], []);
        TrackWorld.Show([], []);
        GCircle.Show([], []);
        MapTabs.SelectedIndex = 0;
        ModeText.Text = $"Track: {item.Label}";
    }

    private void GenerateTrack_Click(object sender, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is not SessionDto session)
            return;

        var loaded = selected?.SessionID == session.SessionID;
        var window = new GenerateTrackWindow(api, session, loaded ? rawLat : [], loaded ? rawLon : []) { Owner = this };
        if (window.ShowDialog() == true && window.Updated is not null)
            ReplaceSession(window.Updated, true);
    }

    private void ReplaceSession(SessionDto updated, bool reload)
    {
        var sessions = (SessionList.ItemsSource as IEnumerable<SessionDto> ?? []).ToList();
        var index = sessions.FindIndex(s => s.SessionID == updated.SessionID);
        if (index < 0)
            return;

        sessions[index] = updated;
        suppressSelection = !reload;
        SessionList.ItemsSource = sessions;
        SessionList.SelectedIndex = index;
        suppressSelection = false;

        if (!reload && selected?.SessionID == updated.SessionID)
        {
            selected = updated;
            ModeText.Text = selected.SName;
        }
    }

    private async void Live_Click(object sender, RoutedEventArgs e)
    {
        if (liveDevice is null)
            return;

        StopPlay();
        SessionList.SelectedItem = null;
        TrackList.SelectedItem = null;
        CompareTrackList.SelectedItem = null;
        MenuButton.IsChecked = false;
        gpsSeconds = [];
        accSeconds = [];
        ShowPage(LivePageView);
        ModeText.Text = $"Live: {liveDevice}";
        await LivePageView.Start(api, liveDevice, checkedChannels.Count > 0 ? checkedChannels.ToList() : DefaultChannels.ToList());
    }

    private void Dark_Changed(object sender, RoutedEventArgs e) => Theme.Set(DarkButton.IsChecked == true);

    private async Task LoadSessions()
    {
        await CheckHealth();
        healthTimer.Start();
    }

    private async Task CheckHealth()
    {
        if (pinging)
            return;

        pinging = true;
        bool ok;
        try
        {
            ok = await api.Health();
        }
        catch (TaskCanceledException)
        {
            ok = false;
        }
        pinging = false;

        var wasConnected = connected;
        connected = ok;
        StatusDot.Fill = ok ? Brushes.LimeGreen : Brushes.Red;
        StatusText.Text = ok ? "Connected" : "Can't reach the server. Is WireGuard connected?";

        var live = ok ? await api.LiveStatus() : null;
        var carOn = live?.Connected == true;
        if (carOn)
            liveDevice = live!.Device;
        LiveButton.IsEnabled = carOn;
        LiveDot.Fill = carOn ? Brushes.LimeGreen : Brushes.Gray;

        if (ok && !wasConnected && SessionList.Items.Count == 0)
            SessionList.ItemsSource = await api.ListSessions();
        else if (ok && ++healthTicks % 6 == 0)
            await RefreshSessions();
    }

    private async Task RefreshSessions()
    {
        var fresh = (await api.ListSessions()).ToList();
        var current = (SessionList.ItemsSource as IEnumerable<SessionDto> ?? []).ToList();
        if (fresh.Count == 0 && current.Count > 0)
            return;
        if (fresh.Count == current.Count && fresh.Zip(current).All(p => p.First == p.Second))
            return;

        var keep = SessionList.SelectedItem as SessionDto;
        suppressSelection = true;
        SessionList.ItemsSource = fresh;
        SessionList.SelectedItem = keep is null ? null : fresh.FirstOrDefault(s => s.SessionID == keep.SessionID);
        suppressSelection = false;
    }

    private async void Detect_Click(object sender, RoutedEventArgs e)
    {
        DetectButton.IsEnabled = false;
        DetectButton.Content = "Detecting...";
        var created = await api.DetectSessions();
        await RefreshSessions();
        DetectButton.Content = created switch
        {
            null => "Detect sessions (failed)",
            0 => "Detect sessions (none new)",
            _ => $"Detect sessions ({created} new)"
        };
        DetectButton.IsEnabled = true;
    }

    private async void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressSelection)
            return;

        StopPlay();
        MenuButton.IsChecked = false;
        startSeconds = null;
        Graphs.SetStart(null);
        selected = SessionList.SelectedItem as SessionDto;
        ExportButton.IsEnabled = selected is not null;
        EditButton.IsEnabled = selected is not null;
        TrackButton.IsEnabled = selected is not null;
        CompareButton.IsEnabled = selected is not null;
        ModeText.Text = selected?.SName ?? "";
        checkedChannels.Clear();
        LapList.ItemsSource = null;
        Graphs.Show(new SessionData(Guid.Empty, []));
        TrackLines.SetTrack(null);

        if (selected is null)
            return;

        ShowCompare(false);
        TrackList.SelectedItem = null;
        CompareTrackList.SelectedItem = null;

        signals = await api.ListSignals();
        foreach (var name in DefaultChannels.Where(d => signals.Any(s => s.Signal == d)))
            checkedChannels.Add(name);
        channelWindow?.Refresh(signals);
        await RefreshGraphs();

        viewFrom = 0;
        viewTo = (selected.TimeEnd - selected.TimeStart).TotalSeconds;

        var gps = await api.GetData(selected.SessionID, ["GPS_LAT", "GPS_LONG"]);
        var latSeries = gps?.Signals.FirstOrDefault(s => s.Signal == "GPS_LAT");
        var lonSeries = gps?.Signals.FirstOrDefault(s => s.Signal == "GPS_LONG");
        var lat = latSeries?.Values ?? [];
        var lon = lonSeries?.Values ?? [];
        var n = Math.Min(lat.Length, lon.Length);
        List<LapOffsetDto> offsets = selected.TrackID is null ? [] : await api.TrackOffsets(selected.SessionID) ?? [];
        var track = selected.TrackID is Guid trackId ? await api.GetTrack(trackId) : null;

        gpsSeconds = (latSeries?.TimesMs ?? [])[..n].Select(t => t / 1000).ToArray();
        rawLat = lat[..n];
        rawLon = lon[..n];
        lapFrom = 0;
        lapTo = n;
        lapOffsets = offsets;
        AlignButton.IsEnabled = lapOffsets.Count > 0;
        ApplyAlignment();

        TrackLines.SetTrack(track);
        TrackLines.Show(gpsLat, gpsLon);
        TrackWorld.Show(gpsLat, gpsLon);

        await LoadAcc();
        accFrom = 0;
        accTo = accSeconds.Length;
        UpdateGForceData();

        var laps = await api.ListLaps(selected.SessionID) ?? [];
        var rows = new List<LapRow> { new(null, "Whole session") };
        rows.AddRange(laps.Select(l => new LapRow(l, $"Lap {l.Number}   {l.LapTimeMs / 1000:0.000} s")));
        LapList.ItemsSource = rows;
    }

    private void LapList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (selected is null || LapList.SelectedItem is not LapRow row || gpsSeconds.Length == 0)
            return;

        if (row.Lap is null)
        {
            lapFrom = 0;
            lapTo = gpsSeconds.Length;
            accFrom = 0;
            accTo = accSeconds.Length;
            viewFrom = 0;
            viewTo = (selected.TimeEnd - selected.TimeStart).TotalSeconds;
            Graphs.ZoomTo(gpsSeconds[0], gpsSeconds[^1]);
        }
        else
        {
            var from = (row.Lap.TimeStart - selected.TimeStart).TotalSeconds;
            var to = (row.Lap.TimeEnd - selected.TimeStart).TotalSeconds;
            lapFrom = IndexAt(from);
            lapTo = Math.Max(IndexAt(to) + 1, lapFrom + 1);
            accFrom = AccIndexAt(from);
            accTo = Math.Max(AccIndexAt(to) + 1, accFrom + 1);
            viewFrom = from;
            viewTo = to;
            Graphs.ZoomTo(from, to);
        }

        StopPlay();
        startSeconds = viewFrom;
        Graphs.SetStart(viewFrom);

        TrackLines.Show(gpsLat[lapFrom..lapTo], gpsLon[lapFrom..lapTo]);
        TrackWorld.Show(gpsLat[lapFrom..lapTo], gpsLon[lapFrom..lapTo]);
        UpdateGForceData();
    }

    private void UpdateGForceData()
    {
        if (accSeconds.Length == 0)
            return;

        GCircle.Show(accLat[accFrom..accTo], accInline[accFrom..accTo]);
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (ComparePageView.Visibility == Visibility.Visible)
        {
            if (ComparePageView.Playing)
                ComparePageView.StopPlay();
            else
                ComparePageView.StartPlay();
            return;
        }

        if (playing)
        {
            StopPlay();
            return;
        }

        if (selected is null)
            return;

        playFrom = Math.Clamp(startSeconds ?? viewFrom, viewFrom, viewTo);
        playClock.Restart();
        playing = true;
        Graphs.HoverEnabled = false;
        PlayButton.Content = "Pause";
        playTimer.Start();
    }

    private void PlayTick(object? sender, EventArgs e)
    {
        var t = playFrom + playClock.Elapsed.TotalSeconds;
        if (t >= viewTo)
        {
            t = viewTo;
            StopPlay();
        }

        Graphs.FollowX(t);
        Graphs.SetCursor(t);
        ShowAt(t, false);
        PlayTime.Text = $"{t - viewFrom:0.00} s";
    }

    private void StopPlay()
    {
        playTimer.Stop();
        playing = false;
        Graphs.HoverEnabled = true;
        PlayButton.Content = "Play";
    }

    private void HoverMap(int localIndex)
    {
        if (playing)
            return;

        var i = lapFrom + localIndex;
        if (i < 0 || i >= gpsSeconds.Length)
            return;

        Graphs.SetCursor(gpsSeconds[i]);
        ShowAt(gpsSeconds[i], true);
    }

    private int AccIndexAt(double seconds)
    {
        var i = Array.BinarySearch(accSeconds, seconds);
        if (i < 0)
            i = ~i;
        return Math.Clamp(i, 0, Math.Max(accSeconds.Length - 1, 0));
    }

    private int IndexAt(double seconds)
    {
        var i = Array.BinarySearch(gpsSeconds, seconds);
        if (i < 0)
            i = ~i;
        return Math.Clamp(i, 0, gpsSeconds.Length - 1);
    }

    private void ShowAt(double seconds, bool fromMap)
    {
        if (gpsSeconds.Length > 0 && lapTo > lapFrom && lapTo <= gpsLat.Length)
        {
            var i = Math.Clamp(IndexAt(seconds), lapFrom, lapTo - 1);
            TrackLines.ShowPosition(i - lapFrom, !fromMap);
            TrackWorld.ShowPosition(gpsLat[i], gpsLon[i], !fromMap);
        }

        if (accSeconds.Length > 0 && accTo > accFrom)
        {
            var a = Math.Clamp(AccIndexAt(seconds), accFrom, accTo - 1);
            GCircle.ShowAt(a - accFrom);
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var range = Graphs.VisibleRange ?? (viewFrom, viewTo);
        OpenExport(range.From, range.To);
    }

    private void OpenExport(double from, double to)
    {
        if (selected is null)
            return;

        var duration = (selected.TimeEnd - selected.TimeStart).TotalSeconds;
        from = Math.Clamp(from, 0, duration);
        to = Math.Clamp(to, 0, duration);
        new ExportWindow(api, selected, signals, checkedChannels, from, to) { Owner = this }.ShowDialog();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (channelWindow is null || !channelWindow.IsLoaded)
        {
            channelWindow = new ChannelWindow(checkedChannels) { Owner = this };
            channelWindow.Changed += async () => await RefreshGraphs();
            channelWindow.Closed += (_, _) => channelWindow = null;
            channelWindow.Refresh(signals);
            channelWindow.Show();
        }
        else
        {
            channelWindow.Activate();
        }
    }

    private async Task RefreshGraphs()
    {
        if (selected is null || checkedChannels.Count == 0)
        {
            Graphs.Show(new SessionData(Guid.Empty, []));
            return;
        }

        var data = Zeroing.Apply(await api.GetData(selected.SessionID, checkedChannels.ToArray()));
        if (data is not null)
            Graphs.Show(data with { Signals = data.Signals.OrderBy(s => checkedChannels.IndexOf(s.Signal)).ToArray() });
    }
}

public class UnassignedRow(UnassignedRun run)
{
    public UnassignedRun Run { get; } = run;
    public string Title => $"{Run.Device}   {Run.TimeStart.ToLocalTime():yyyy-MM-dd HH:mm}";
    public string Detail
    {
        get
        {
            var length = Run.TimeEnd - Run.TimeStart;
            var duration = length.TotalMinutes >= 1 ? $"{length.TotalMinutes:0.#} min" : $"{length.TotalSeconds:0} s";
            return $"{duration}, moved {Run.MovedM:0} m";
        }
    }
}
