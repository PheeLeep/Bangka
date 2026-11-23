using System.Collections.ObjectModel;
using System.Text;
using bangka.Objects;
using bangka.Services;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace bangka.Tui;

/// <summary>
/// lazydocker-style dashboard for one Bangka host (phase 1: read-only).
/// Left: services, snapshots, host health. Right: logs / status / unit / env for
/// the selected service. All SSH work runs off the UI thread; status is polled
/// with one batched call every few seconds.
/// </summary>
public sealed class BangkaTui : IDisposable
{
    private enum Pane { Logs, Status, Unit, Env }

    private const int LogLines = 200;
    private const int MaxLogLines = 2000;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    private readonly SshSession _session;
    private readonly RemoteInspector _inspector;
    private readonly string _host;
    private readonly SemaphoreSlim _sshLock = new(1, 1);

    private IApplication _app = null!;
    private ListView _servicesView = null!, _snapshotsView = null!;
    private Label _hostLabel = null!;
    private FrameView _detailFrame = null!;
    private TextView _detail = null!;

    private readonly ObservableCollection<string> _serviceRows = [];
    private readonly ObservableCollection<string> _snapshotRows = [];
    private IReadOnlyList<ServiceInfo> _services = [];
    private string? _selected;
    private Pane _pane = Pane.Logs;
    private bool _follow;
    private CancellationTokenSource? _followCts;
    private readonly StringBuilder _logBuffer = new();
    private int _logLineCount;
    private volatile bool _closing;

    public BangkaTui(SshSession session, string host)
    {
        _session = session;
        _host = host;
        _inspector = new RemoteInspector(session);
    }

    public int Run()
    {
        using IApplication app = Application.Create();
        _app = app;
        app.Init();

        var win = new Window { Title = $"bangka — {_host}   (q quit)" };

        var servicesFrame = new FrameView { Title = "Services", X = 0, Y = 0, Width = Dim.Percent(35), Height = Dim.Percent(55) };
        _servicesView = new ListView { Width = Dim.Fill(), Height = Dim.Fill(), CanFocus = true };
        _servicesView.SetSource(_serviceRows);
        _servicesView.ValueChanged += (_, _) => OnServiceSelected();
        servicesFrame.Add(_servicesView);

        var snapshotsFrame = new FrameView { Title = "Snapshots", X = 0, Y = Pos.Bottom(servicesFrame), Width = Dim.Percent(35), Height = Dim.Fill(5) };
        _snapshotsView = new ListView { Width = Dim.Fill(), Height = Dim.Fill(), CanFocus = true };
        _snapshotsView.SetSource(_snapshotRows);
        snapshotsFrame.Add(_snapshotsView);

        var hostFrame = new FrameView { Title = "Host", X = 0, Y = Pos.Bottom(snapshotsFrame), Width = Dim.Percent(35), Height = Dim.Fill() };
        _hostLabel = new Label { Text = "loading…", Width = Dim.Fill(), Height = Dim.Fill() };
        hostFrame.Add(_hostLabel);

        _detailFrame = new FrameView { Title = "Logs", X = Pos.Right(servicesFrame), Y = 0, Width = Dim.Fill(), Height = Dim.Fill() };
        _detail = new TextView { Width = Dim.Fill(), Height = Dim.Fill(), ReadOnly = true, WordWrap = false };
        _detailFrame.Add(_detail);

        var statusBar = new StatusBar([
            new Shortcut(Key.D1, "Logs", () => SetPane(Pane.Logs)),
            new Shortcut(Key.D2, "Status", () => SetPane(Pane.Status)),
            new Shortcut(Key.D3, "Unit", () => SetPane(Pane.Unit)),
            new Shortcut(Key.D4, "Env", () => SetPane(Pane.Env)),
            new Shortcut(Key.F, "Follow", ToggleFollow),
            new Shortcut(Key.R, "Refresh", () => { RefreshServices(); LoadDetail(); }),
            new Shortcut(Key.Q, "Quit", () => app.RequestStop()),
        ]);

        win.Add(servicesFrame, snapshotsFrame, hostFrame, _detailFrame, statusBar);
        // The detail pane sits above the status bar.
        _detailFrame.Height = Dim.Fill(1);
        hostFrame.Height = Dim.Fill(1);

        RefreshServices();
        app.AddTimeout(PollInterval, () =>
        {
            if (_closing) return false;
            RefreshServices();
            return true;
        });

        app.Run(win);
        _closing = true;
        StopFollow();
        win.Dispose();
        return 0;
    }

    // ── Background SSH helpers ──────────────────────────────────────────────

    /// <summary>Runs an SSH query off the UI thread (serialised), then applies the result on the UI thread.</summary>
    private void Background<T>(Func<T> query, Action<T> apply)
    {
        Task.Run(async () =>
        {
            T result;
            await _sshLock.WaitAsync();
            try { result = query(); }
            catch (Exception ex)
            {
                if (!_closing) _app.Invoke(() => _hostLabel.Text = $"error: {ex.Message}");
                return;
            }
            finally { _sshLock.Release(); }
            if (!_closing) _app.Invoke(() => apply(result));
        });
    }

    private void RefreshServices()
    {
        Background(() => (_inspector.ListServices(), _inspector.GetHost()), r =>
        {
            var (services, host) = r;
            _services = services;
            var keep = _selected;

            _serviceRows.Clear();
            foreach (var s in services) _serviceRows.Add(FormatServiceRow(s));

            var idx = services.ToList().FindIndex(s => s.Name == keep);
            if (idx < 0 && services.Count > 0) idx = 0;
            if (idx >= 0 && _servicesView.SelectedItem != idx) _servicesView.SelectedItem = idx;
            else UpdateSnapshots();

            _hostLabel.Text = FormatHost(host);
            if (_selected == null && services.Count > 0) OnServiceSelected();
            if (services.Count == 0) _detail.Text = "No services deployed yet. Use `bangka deploy`.";
        });
    }

    private void OnServiceSelected()
    {
        var idx = _servicesView.SelectedItem;
        if (idx is not int i || i < 0 || i >= _services.Count) return;
        var name = _services[i].Name;
        UpdateSnapshots();
        if (name == _selected) return;
        _selected = name;
        LoadDetail();
    }

    private void UpdateSnapshots()
    {
        _snapshotRows.Clear();
        var svc = _services.FirstOrDefault(s => s.Name == _selected) ??
                  (_servicesView.SelectedItem is int i && i >= 0 && i < _services.Count ? _services[i] : null);
        if (svc == null) return;
        if (svc.Snapshots.Count == 0) _snapshotRows.Add("(none)");
        foreach (var s in svc.Snapshots) _snapshotRows.Add(FormatSnapshot(s));
    }

    private void SetPane(Pane pane)
    {
        _pane = pane;
        LoadDetail();
    }

    private void LoadDetail()
    {
        StopFollow();
        var name = _selected;
        _detailFrame.Title = _pane switch
        {
            Pane.Logs => $"Logs: {name}{(_follow ? " (following)" : "")}",
            Pane.Status => $"Status: {name}",
            Pane.Unit => $"Unit: {name}",
            _ => $"Env: {name} (values hidden)",
        };
        if (name == null) return;

        if (_pane == Pane.Logs && _follow)
        {
            StartFollow(name);
            return;
        }

        _detail.Text = "loading…";
        Background(() => _pane switch
        {
            Pane.Logs => _inspector.GetLogs(name, LogLines),
            Pane.Status => _inspector.GetStatusText(name),
            Pane.Unit => _inspector.GetUnitFile(name),
            _ => _inspector.GetMaskedEnv(name),
        }, text =>
        {
            if (name != _selected) return; // selection moved on meanwhile
            _detail.Text = string.IsNullOrWhiteSpace(text) ? "(empty)" : text;
            if (_pane == Pane.Logs) _detail.MoveEnd();
        });
    }

    // ── Live log following ──────────────────────────────────────────────────

    private void ToggleFollow()
    {
        _follow = !_follow;
        _pane = Pane.Logs;
        LoadDetail();
    }

    private void StartFollow(string name)
    {
        _logBuffer.Clear();
        _logLineCount = 0;
        _detail.Text = "";
        var cts = _followCts = new CancellationTokenSource();

        // Streams on its own SSH channel, so it doesn't hold the query lock.
        Task.Run(() =>
        {
            try
            {
                _inspector.FollowLogs(name, LogLines, line =>
                {
                    if (cts.IsCancellationRequested || _closing) return;
                    _app.Invoke(() => AppendLog(line, cts));
                }, cts.Token);
            }
            catch (Exception ex) when (!cts.IsCancellationRequested && !_closing)
            {
                _app.Invoke(() => _detail.Text += $"\n[follow stopped: {ex.Message}]");
            }
            catch { /* cancelled */ }
        });

        // Flush appended lines to the view a few times per second instead of per line.
        _app.AddTimeout(TimeSpan.FromMilliseconds(250), () =>
        {
            if (cts.IsCancellationRequested || _closing) return false;
            if (_logDirty)
            {
                _logDirty = false;
                _detail.Text = _logBuffer.ToString();
                _detail.MoveEnd();
            }
            return true;
        });
    }

    private bool _logDirty;

    private void AppendLog(string line, CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested) return;
        _logBuffer.Append(line.TrimEnd('\r', '\n')).Append('\n');
        _logDirty = true;
        if (++_logLineCount > MaxLogLines)
        {
            // Drop the oldest quarter to bound memory on long sessions.
            var text = _logBuffer.ToString();
            var cut = 0;
            for (int k = 0; k < MaxLogLines / 4 && cut >= 0; k++) cut = text.IndexOf('\n', cut) + 1;
            _logBuffer.Clear().Append(text[cut..]);
            _logLineCount -= MaxLogLines / 4;
        }
    }

    private void StopFollow()
    {
        _followCts?.Cancel();
        _followCts = null;
    }

    // ── Formatting ──────────────────────────────────────────────────────────

    private static string FormatServiceRow(ServiceInfo s)
    {
        var dot = s.Active switch { "active" => "●", "activating" or "reloading" => "◐", "failed" => "✗", _ => "○" };
        return $"{dot} {s.Name,-18} {Trunc(s.Version, 10),-10} {s.Active}";
    }

    private static string FormatSnapshot(string stamp) =>
        DateTime.TryParseExact(stamp, bangka_lib.Constants.SnapshotStampFormat, null,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? $"{stamp}  ({Ago(DateTime.UtcNow - t.ToUniversalTime())} ago)"
            : stamp;

    private static string FormatHost(HostInfo h)
    {
        var memPct = h.MemTotal > 0 ? 100 - (int)(h.MemAvailable * 100 / h.MemTotal) : 0;
        var diskPct = h.DiskTotal > 0 ? 100 - (int)(h.DiskFree * 100 / h.DiskTotal) : 0;
        return $"{h.Hostname}\n" +
               $"mem  {memPct,3}%  of {RemoteInspector.FormatBytes(h.MemTotal)}\n" +
               $"disk {diskPct,3}%  ({RemoteInspector.FormatBytes(h.DiskFree)} free)\n" +
               $"load {h.Load}";
    }

    private static string Ago(TimeSpan d) =>
        d.TotalDays >= 1 ? $"{(int)d.TotalDays}d" : d.TotalHours >= 1 ? $"{(int)d.TotalHours}h" : $"{Math.Max(0, (int)d.TotalMinutes)}m";

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    public void Dispose()
    {
        _closing = true;
        StopFollow();
        _sshLock.Dispose();
    }
}
