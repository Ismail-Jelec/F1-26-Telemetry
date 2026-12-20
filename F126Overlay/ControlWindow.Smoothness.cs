using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace F126Overlay;

/// <summary>The "Smoothness" page: stutter recorder, cause breakdown and a PC check.</summary>
public sealed partial class ControlWindow
{
    private StutterRecorder? _recorderInstance;
    private StutterRecorder _recorder => _recorderInstance ??= new StutterRecorder(_fpsMonitor, _hub);

    private List<PcCheck.Item>? _pcItems;
    private bool _pcRunning;
    private string? _lastForeground;
    private string? _reportPath;
    private int _savedVersion = -1;
    private long _lastAutoSave;

    private TextBlock? _smStatus, _smVerdict, _smRecent;
    private StackPanel? _smCauses, _pcPanel;

    private static readonly Color Orange = Theme.C("#FFFFA21A");

    private int SmoothnessPageIndex => _pages.FindIndex(p => p.Title == "Smoothness");

    private static TextBlock T(string text, double size = 13, Color? color = null, bool bold = false, bool mono = false) => new()
    {
        Text = text, FontSize = size, Foreground = Theme.B(color ?? Theme.TextColor), TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        FontFamily = mono ? new FontFamily("Cascadia Mono, Consolas") : Theme.Font,
    };

    /// <summary>Called 4 times a second: starts/stops the recorder and tells it which game to watch.</summary>
    private void UpdateRecorder()
    {
        bool want = _settings.StutterRecorder && _fpsMonitor.IsRunning;
        if (want && !_recorder.IsRunning) _recorder.Start();
        else if (!want && _recorderInstance is { IsRunning: true }) _recorder.Stop();
        if (!_recorder.IsRunning) return;

        if (_statusTicks % 2 == 0)
        {
            string? fg = FpsMonitor.ForegroundExe();
            bool ours = fg == null || fg.StartsWith("F126", StringComparison.OrdinalIgnoreCase) || fg.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);
            string? target = !string.IsNullOrWhiteSpace(_settings.Fps.TargetApp) ? _settings.Fps.TargetApp.Trim() : null;
            if (target == null)
            {
                var active = _fpsMonitor.ActiveApps();
                if (!ours && active.Contains(fg!, StringComparer.OrdinalIgnoreCase)) _lastForeground = fg;
                target = _lastForeground ?? active.FirstOrDefault(a => a.StartsWith("F1", StringComparison.OrdinalIgnoreCase));
            }
            _recorder.Target = target;
            _recorder.GameFocused = target != null && fg != null && fg.Equals(target, StringComparison.OrdinalIgnoreCase);
        }

        // Keep a copy on disk, so a report survives a crash or a forgotten "Save".
        long now = Environment.TickCount64;
        if (now - _lastAutoSave > 60_000) { _lastAutoSave = now; SaveSmoothnessReport(); }

        if (_currentPage == SmoothnessPageIndex && IsVisible && WindowState != WindowState.Minimized && (IsActive || _statusTicks % 4 == 0))
            RefreshSmoothness();
    }

    private void SaveSmoothnessReport()
    {
        if (_recorderInstance == null) return;
        int version = _recorder.Version;
        var sum = _recorder.GetSummary();
        if (version == _savedVersion || sum.Recorded < TimeSpan.FromSeconds(30)) return;
        try
        {
            Directory.CreateDirectory(Settings.SmoothnessDir);
            _reportPath ??= Path.Combine(Settings.SmoothnessDir, $"report_{DateTime.Now:yyyy-MM-dd_HH-mm}.txt");
            File.WriteAllText(_reportPath, _recorder.BuildReport(_pcItems));
            _savedVersion = version;
        }
        catch { /* not fatal */ }
    }

    private UIElement BuildSmoothnessPage()
    {
        var page = new StackPanel();

        // ── Recorder ──
        var recRows = new List<UIElement>
        {
            RowInline("Record stutters",
                "Watches every frame the game draws and notes each hitch with its likely cause, the track, lap and spot. " +
                "Light on the PC: it uses the same measuring as the FPS counter.",
                Switch(_settings.StutterRecorder, on =>
                {
                    _settings.StutterRecorder = on;
                    RequestSave();
                    ShowToast(on ? "Stutter recorder on: go race" : "Stutter recorder off");
                })),
        };
        if (!FpsMonitor.IsDownloaded || !FpsMonitor.HasPermission)
        {
            var go = new PillButton("Open FPS setup", primary: true);
            go.Click += () => SelectPage(_pages.FindIndex(p => p.Title == "FPS counter"));
            recRows.Add(RowInline("Setup needed", "The recorder needs PresentMon. Finish steps 1 and 2 on the FPS counter page (the overlay itself can stay off).", go));
        }
        _smStatus = T("", 13, Theme.Muted);
        recRows.Add(_smStatus);

        var buttons = new WrapPanel();
        var copy = new PillButton("Copy report", primary: true);
        copy.Click += () =>
        {
            try { Clipboard.SetText(_recorder.BuildReport(_pcItems)); ShowToast("Report copied: paste it into a chat with Claude"); }
            catch { ShowToast("Couldn't copy, try again"); }
        };
        var save = new PillButton("Open saved reports");
        save.Click += () =>
        {
            _savedVersion = -1;
            SaveSmoothnessReport();
            Directory.CreateDirectory(Settings.SmoothnessDir);
            try { Process.Start(new ProcessStartInfo("explorer.exe", Settings.SmoothnessDir) { UseShellExecute = true }); } catch { }
        };
        var clear = new PillButton("Start over");
        clear.Click += () => { _recorder.Clear(); _reportPath = null; RefreshSmoothness(); ShowToast("Recording cleared"); };
        buttons.Children.Add(copy);
        buttons.Children.Add(save);
        buttons.Children.Add(clear);
        recRows.Add(buttons);
        page.Children.Add(Card("Stutter recorder",
            "Turn it on, race like normal (a whole race is best, smooth parts and bad parts). Then check here, or press Copy report and paste it to Claude.",
            recRows.ToArray()));

        // ── Causes ──
        _smVerdict = T("", 13);
        _smCauses = new StackPanel();
        page.Children.Add(Card("What's causing it", "Only stutters while driving count; menus and loading screens are ignored.", _smVerdict, _smCauses));

        // ── Latest ──
        _smRecent = T("", 11.5, mono: true);
        page.Children.Add(Card("Latest stutters", "Newest first: time, frame length (normal frame), likely cause, where you were.", _smRecent));

        // ── PC check ──
        _pcPanel = new StackPanel();
        var again = new PillButton("Check again");
        again.Click += () => RunPcCheck();
        var pcStack = new StackPanel();
        pcStack.Children.Add(_pcPanel);
        pcStack.Children.Add(new Border { Height = 10 });
        pcStack.Children.Add(again);
        page.Children.Add(Card("PC check", "Settings and background programs that often make games smooth one moment and stuttery the next. Nothing is changed.", pcStack));

        RefreshSmoothness();
        if (_pcItems == null) RunPcCheck(); else FillPcPanel();
        return page;
    }

    private async void RunPcCheck()
    {
        if (_pcRunning || _pcPanel == null) return;
        _pcRunning = true;
        _pcPanel.Children.Clear();
        _pcPanel.Children.Add(T("Checking…", 13, Theme.Muted));
        try { _pcItems = await PcCheck.RunAsync(_settings.MonitorDeviceName); }
        catch { _pcItems = []; }
        _pcRunning = false;
        FillPcPanel();
    }

    private void FillPcPanel()
    {
        if (_pcPanel == null || _pcItems == null) return;
        _pcPanel.Children.Clear();
        // Problems first.
        foreach (var item in _pcItems.OrderBy(i => i.Level == PcCheck.Level.Warn ? 0 : i.Level == PcCheck.Level.Info ? 1 : 2))
        {
            var (glyph, color) = item.Level switch
            {
                PcCheck.Level.Ok => ("✓", Theme.Live),
                PcCheck.Level.Warn => ("!", Orange),
                _ => ("i", Theme.Muted),
            };
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var icon = T(glyph, 14, color, bold: true);
            grid.Children.Add(icon);
            var text = new StackPanel();
            text.Children.Add(T(item.Title, 13.5, item.Level == PcCheck.Level.Warn ? Orange : Theme.TextColor, bold: true));
            text.Children.Add(T(item.Detail, 12, Theme.Muted));
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            _pcPanel.Children.Add(grid);
        }
    }

    private void RefreshSmoothness()
    {
        if (_smStatus == null || _smVerdict == null || _smCauses == null || _smRecent == null) return;

        string state =
            !_settings.StutterRecorder ? "Off." :
            !FpsMonitor.IsDownloaded || !FpsMonitor.HasPermission ? "Waiting for the FPS setup (PresentMon)." :
            !_recorder.IsRunning ? "Starting…" :
            _recorder.Target == null ? "Recording: waiting for the game (click into it once)." :
            !_recorder.GameFocused ? $"Recording {_recorder.Target} (paused while the game isn't focused)." :
            $"Recording {_recorder.Target}.";

        var sum = _recorderInstance?.GetSummary();
        if (sum == null || sum.Recorded == TimeSpan.Zero)
        {
            _smStatus.Text = state;
            _smVerdict.Text = "Nothing recorded yet.";
            _smCauses.Children.Clear();
            _smRecent.Text = "";
            return;
        }

        _smStatus.Text = $"{state}\n{sum.Recorded:h\\:mm\\:ss} recorded · avg {sum.AvgFps:0} fps · 1% low {sum.Low1Fps:0} fps · " +
                         $"smooth {sum.SmoothPercent:0}% of the time · {sum.Stutters} stutters while driving ({sum.BigStutters} big)";

        _smCauses.Children.Clear();
        if (sum.Findings.Length > 0)
        {
            _smCauses.Children.Add(new Border { Height = 12 });
            _smCauses.Children.Add(T("Biggest problems", 14, Orange, bold: true));
            foreach (var f in sum.Findings)
            {
                var t = T("•  " + f, 12.5, Theme.TextColor);
                t.Margin = new Thickness(0, 6, 0, 0);
                _smCauses.Children.Add(t);
            }
        }
        if (sum.Stutters == 0)
        {
            _smVerdict.Text = "No stutters while driving so far. Keep racing, and check again when it feels bad.";
        }
        else
        {
            var top = sum.Causes[0];
            _smVerdict.Inlines.Clear();
            _smVerdict.Text = "";
            _smVerdict.Inlines.Add(new System.Windows.Documents.Run($"Most likely: {StutterRecorder.Name(top.Cause)}") { FontWeight = FontWeights.Bold, FontSize = 15 });
            _smVerdict.Inlines.Add(new System.Windows.Documents.Run($"  ({100.0 * top.Count / sum.Stutters:0}% of stutters)\n") { Foreground = Theme.B(Theme.Muted) });
            _smVerdict.Inlines.Add(new System.Windows.Documents.Run(StutterRecorder.Explain(top.Cause) + "\n"));
            _smVerdict.Inlines.Add(new System.Windows.Documents.Run("Fix: " + StutterRecorder.Fix(top.Cause)) { Foreground = Theme.B(Theme.Live) });

            _smCauses.Children.Add(new Border { Height = 12 });
            _smCauses.Children.Add(T("All causes", 14, Theme.TextColor, bold: true));
            _smCauses.Children.Add(new Border { Height = 6 });
            foreach (var (cause, count) in sum.Causes)
            {
                double share = (double)count / sum.Stutters;
                var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
                row.Children.Add(T(StutterRecorder.Name(cause), 12.5));
                var barBack = new Border { Height = 8, CornerRadius = new CornerRadius(4), Background = Theme.B(Theme.Track), VerticalAlignment = VerticalAlignment.Center };
                var bar = new Border { Height = 8, CornerRadius = new CornerRadius(4), Background = Theme.B(cause == top.Cause ? Theme.Accent : Theme.Muted), HorizontalAlignment = HorizontalAlignment.Left, Width = Math.Max(4, 260 * share) };
                var barGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
                barGrid.Children.Add(barBack);
                barGrid.Children.Add(bar);
                Grid.SetColumn(barGrid, 1);
                row.Children.Add(barGrid);
                var n = T($"{count}  ({share * 100:0}%)", 12, Theme.Muted);
                n.TextAlignment = TextAlignment.Right;
                Grid.SetColumn(n, 2);
                row.Children.Add(n);
                _smCauses.Children.Add(row);
            }
            if (sum.ModeSwitches > 0)
                _smCauses.Children.Add(T($"Windows switched the game's display mode {sum.ModeSwitches} times (something popped up over it).", 12, Orange));
        }

        _smRecent.Text = sum.Recent.Length == 0 ? "None yet." : string.Join("\n", sum.Recent.Select(StutterRecorder.Line));
    }
}
