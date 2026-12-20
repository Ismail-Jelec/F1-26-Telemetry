using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using F126Telemetry;
using Screen = System.Windows.Forms.Screen;

namespace F126Overlay;

/// <summary>The customisation panel: sidebar navigation, live preview, sub-tabs and live-applied settings.</summary>
public sealed partial class ControlWindow : Window
{
    private static readonly (string Value, string Label)[] FontChoices =
    [
        ("Segoe UI", "Segoe UI"), ("Bahnschrift", "Bahnschrift"), ("Arial", "Arial"),
        ("Verdana", "Verdana"), ("Trebuchet MS", "Trebuchet"), ("Consolas", "Consolas"),
    ];

    private readonly TelemetryHub _hub;
    private readonly Settings _settings;
    private readonly UdpListener _listener;
    private CancellationTokenSource? _demoCts;
    private readonly CancellationToken _ct;
    private readonly string? _startupError;

    private readonly OverlayWindow _lapLog;
    private readonly OverlayWindow _inputs;
    private readonly OverlayWindow _limits;
    private readonly OverlayWindow _tyres;
    private readonly OverlayWindow _fps;
    private readonly FpsMonitor _fpsMonitor = new();
    private double _fpsRetryAt;

    private readonly Border _root;
    private readonly ScaleTransform _rootScale = new(0.96, 0.96);
    private readonly Grid _pageHost = new();
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _pageTitle = new();
    private readonly TextBlock _pageSubtitle = new();
    private readonly List<(NavItem Item, Func<UIElement> Build, string Title, string Subtitle)> _pages = [];
    private int _currentPage;
    private readonly Dictionary<string, int> _subTab = new() { ["laplog"] = 0, ["inputs"] = 0, ["limits"] = 0, ["tyres"] = 0, ["fps"] = 0 };
    private readonly List<OverlayView> _previews = [];

    private readonly Ellipse _liveDot = new() { Width = 8, Height = 8 };
    private readonly SolidColorBrush _liveDotBrush = new(Theme.Muted);
    private readonly TextBlock _liveText = new();
    private readonly TextBlock _packetsText = new();
    private bool? _wasLive;

    private readonly Border _toast;
    private readonly TextBlock _toastText = new();
    private readonly TranslateTransform _toastMove = new(0, 20);

    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    // Redraw tick for overlays and previews. A plain timer, not CompositionTarget.Rendering: that one makes
    // WPF render on every refresh of your monitor (165 times a second) for as long as the app runs.
    private readonly DispatcherTimer _frameTimer = new(DispatcherPriority.Render);
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _statusTicks;
    private StackPanel _navPanel = null!;
    private bool _demoRunning;
    private bool _closing;

    public ControlWindow(TelemetryHub hub, Settings settings, UdpListener listener, string? startupError, CancellationToken ct)
    {
        _hub = hub;
        _settings = settings;
        _listener = listener;
        _ct = ct;
        _startupError = startupError;

        Title = "F1 26 Overlay Studio";
        Width = 880; Height = 720;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = Theme.Font;
        try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/app.ico")); }
        catch { /* icon is cosmetic */ }

        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _settings.Save(); };

        // Overlays
        var area = SystemParameters.WorkArea;
        _lapLog = new OverlayWindow("Lap time log", new LapLogView(hub, settings.LapLog), settings.LapLog,
            new Point(area.Right - 300, area.Top + 120), RequestSave);
        _inputs = new OverlayWindow("Inputs", new InputsView(hub, settings.Inputs), settings.Inputs,
            new Point(area.Left + area.Width / 2 - 140, area.Bottom - 130), RequestSave);
        _limits = new OverlayWindow("Track limits", new TrackLimitsView(hub, settings.TrackLimits), settings.TrackLimits,
            new Point(area.Left + 40, area.Top + 120), RequestSave);
        _tyres = new OverlayWindow("Tyre strategy", new TyreStrategyView(hub, settings.Tyres), settings.Tyres,
            new Point(area.Right - 330, area.Bottom - 520), RequestSave);
        _fps = new OverlayWindow("FPS", new FpsView(hub, settings.Fps, _fpsMonitor), settings.Fps,
            new Point(area.Left + 40, area.Top + 40), RequestSave);

        // Window shell
        _root = new Border
        {
            // No drop shadow: a blur the size of the whole window had to be redrawn (and copied back
            // from the graphics card) every time anything in the panel changed.
            CornerRadius = new CornerRadius(16),
            Background = Theme.B(Theme.WindowBg),
            BorderBrush = Theme.B(Theme.Line),
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _rootScale,
            Opacity = 0,
        };
        Content = _root;

        var overlayGrid = new Grid();
        _root.Child = overlayGrid;

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        overlayGrid.Children.Add(layout);

        layout.Children.Add(BuildSidebar());
        var main = BuildMain(out _scroll);
        Grid.SetColumn(main, 1);
        layout.Children.Add(main);

        // Toast
        _toastText.Foreground = Brushes.White;
        _toastText.FontSize = 13;
        _toastText.FontWeight = FontWeights.SemiBold;
        _toast = new Border
        {
            Background = Theme.B(Theme.CardHover), BorderBrush = Theme.B(Theme.Line), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 10, 16, 10),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(220, 0, 0, 22), Child = _toastText, Opacity = 0, IsHitTestVisible = false,
            RenderTransform = _toastMove,
        };
        overlayGrid.Children.Add(_toast);

        _pages.Add((null!, BuildLapLogPage, "Lap time log", "Personal best, session best and your latest laps"));
        _pages.Add((null!, BuildInputsPage, "Inputs", "Gear, speed and a live throttle / brake trace"));
        _pages.Add((null!, BuildTrackLimitsPage, "Track limits", "Corner-cutting warnings, invalid laps and penalties"));
        _pages.Add((null!, BuildTyresPage, "Tyre strategy", "Best tyre for the weather, wear and laps left"));
        _pages.Add((null!, BuildFpsPage, "FPS counter", "Your game's real frame rate, measured with Intel PresentMon"));
        _pages.Add((null!, BuildWheelPage, "Wheel buttons", "Toggle overlays from your wheel while you drive"));
        _pages.Add((null!, BuildThemesPage, "Themes", "One-click looks and rounded corners for all overlays"));
        _pages.Add((null!, BuildSmoothnessPage, "Smoothness", "Find out why the game stutters: records every hitch and checks your PC"));
        _pages.Add((null!, BuildGeneralPage, "General", "Locking, lap logging, demo data and reset"));
        BuildNav();

        Loaded += (_, _) =>
        {
            Anim.To(_root, OpacityProperty, 1, 280);
            Anim.To(_rootScale, ScaleTransform.ScaleXProperty, 1, 380, new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut });
            Anim.To(_rootScale, ScaleTransform.ScaleYProperty, 1, 380, new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut });

            // Restore the chosen display, even if overlay coordinates were saved elsewhere.
            var targetDisplay = Screen.AllScreens.FirstOrDefault(m => m.DeviceName == _settings.MonitorDeviceName);
            if (targetDisplay != null)
                foreach (var overlay in new[] { _lapLog, _inputs, _limits, _tyres, _fps })
                    if (!OverlayOnMonitor(overlay, targetDisplay)) overlay.MoveToMonitor(targetDisplay);

            PlaceNewOverlaysOnGameScreen();

            if (_settings.LapLog.Enabled) _lapLog.FadeIn();
            if (_settings.Inputs.Enabled) _inputs.FadeIn();
            if (_settings.TrackLimits.Enabled) _limits.FadeIn();
            if (_settings.Tyres.Enabled) _tyres.FadeIn();
            if (_settings.Fps.Enabled) _fps.FadeIn();
            _lapLog.SetLocked(_settings.Locked);
            _inputs.SetLocked(_settings.Locked);
            _limits.SetLocked(_settings.Locked);
            _tyres.SetLocked(_settings.Locked);
            _fps.SetLocked(_settings.Locked);
            SelectPage(0);
        };
        Closing += OnClosing;

        hub.ButtonsPressed += flags => Dispatcher.BeginInvoke(new Action(() => OnWheelButtons(flags)));

        _frameTimer.Interval = FrameInterval;
        _frameTimer.Tick += OnFrame;
        _frameTimer.Start();
        _statusTimer.Tick += (_, _) => UpdateStatus();
        _statusTimer.Start();
        UpdateStatus();
    }

    // ───────────────────────────── shell ─────────────────────────────

    private UIElement BuildSidebar()
    {
        var side = new Border
        {
            Background = Theme.B(Theme.Sidebar),
            CornerRadius = new CornerRadius(16, 0, 0, 16),
            Padding = new Thickness(16, 20, 16, 16),
        };
        var dock = new DockPanel();
        side.Child = dock;

        // Brand (also a drag handle)
        var brand = new StackPanel { Margin = new Thickness(6, 0, 0, 28), Background = Brushes.Transparent };
        brand.Children.Add(new Border { Width = 34, Height = 4, CornerRadius = new CornerRadius(2), Background = Theme.B(Theme.Accent), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) });
        brand.Children.Add(new TextBlock { Text = "F1 26", FontSize = 26, FontWeight = FontWeights.Black, Foreground = Theme.B(Theme.TextColor) });
        brand.Children.Add(new TextBlock { Text = "OVERLAY STUDIO", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Theme.B(Theme.Muted), Margin = new Thickness(1, -2, 0, 0) });
        brand.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        DockPanel.SetDock(brand, Dock.Top);
        dock.Children.Add(brand);

        // Status pill at the bottom
        var status = new Border { CornerRadius = new CornerRadius(12), Background = Theme.B(Theme.Card), Padding = new Thickness(12, 10, 12, 10) };
        var sp = new StackPanel();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        _liveDot.Fill = _liveDotBrush;
        _liveDot.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(_liveDot);
        _liveText.Margin = new Thickness(8, 0, 0, 0);
        _liveText.FontWeight = FontWeights.SemiBold;
        _liveText.FontSize = 13;
        _liveText.Foreground = Theme.B(Theme.TextColor);
        _liveText.TextWrapping = TextWrapping.Wrap;
        row.Children.Add(_liveText);
        sp.Children.Add(row);
        _packetsText.FontSize = 11;
        _packetsText.Foreground = Theme.B(Theme.Muted);
        _packetsText.Margin = new Thickness(16, 3, 0, 0);
        sp.Children.Add(_packetsText);
        status.Child = sp;
        DockPanel.SetDock(status, Dock.Bottom);
        dock.Children.Add(status);

        _navPanel = new StackPanel();
        dock.Children.Add(_navPanel);
        return side;
    }

    private void BuildNav()
    {
        string[] icons = ["\uE823", "\uE7FC", "\uE7BA", "\uE9CA", "\uEC4A", "\uE765", "\uE790", "\uE9D9", "\uE713"];
        for (int i = 0; i < _pages.Count; i++)
        {
            int index = i;
            var item = new NavItem(icons[i], _pages[i].Title);
            item.Click += () => SelectPage(index);
            _navPanel.Children.Add(item);
            _pages[i] = (item, _pages[i].Build, _pages[i].Title, _pages[i].Subtitle);
        }
    }

    private UIElement BuildMain(out ScrollViewer scroll)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(84) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top bar: page title + window buttons. The empty area drags the window.
        var top = new Grid { Background = Brushes.Transparent, Margin = new Thickness(28, 0, 14, 0) };
        top.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed && !e.Handled) DragMove(); };
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        _pageTitle.FontSize = 24; _pageTitle.FontWeight = FontWeights.Bold; _pageTitle.Foreground = Theme.B(Theme.TextColor);
        _pageSubtitle.FontSize = 13; _pageSubtitle.Foreground = Theme.B(Theme.Muted);
        titles.Children.Add(_pageTitle);
        titles.Children.Add(_pageSubtitle);
        top.Children.Add(titles);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(WindowButton("", Theme.C("#FF2A2A35"), () => WindowState = WindowState.Minimized));
        buttons.Children.Add(WindowButton("", Theme.Accent, Close));
        top.Children.Add(buttons);
        grid.Children.Add(top);

        scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Padding = new Thickness(28, 4, 28, 24),
            Content = _pageHost,
        };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        return grid;
    }

    private static Border WindowButton(string glyph, Color hover, Action click)
    {
        var bg = new SolidColorBrush(Colors.Transparent);
        var b = new Border
        {
            Width = 34, Height = 30, CornerRadius = new CornerRadius(8), Background = bg, Cursor = Cursors.Hand,
            Margin = new Thickness(4, 0, 0, 0),
            Child = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11,
                Foreground = Theme.B(Theme.TextColor), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        b.MouseEnter += (_, _) => Anim.ColorTo(bg, hover, 120);
        b.MouseLeave += (_, _) => Anim.ColorTo(bg, Colors.Transparent, 180);
        // Mark the press as handled so the title bar doesn't start a window drag and eat the click.
        b.MouseLeftButtonDown += (_, e) => e.Handled = true;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    private void SelectPage(int index, bool animateTitle = true)
    {
        _learningKey = null; // leaving the page cancels a pending "press a button"
        _currentPage = index;
        for (int i = 0; i < _pages.Count; i++) _pages[i].Item.SetSelected(i == index);
        var page = _pages[index];
        _pageTitle.Text = page.Title;
        _pageSubtitle.Text = page.Subtitle;
        if (animateTitle)
        {
            Anim.EnterUp(_pageTitle, 0, 8);
            Anim.EnterUp(_pageSubtitle, 40, 8);
        }

        _previews.Clear();
        _pageHost.Children.Clear();
        var content = page.Build();
        _pageHost.Children.Add(content);
        _scroll.ScrollToTop();
        Stagger(content);
    }

    private static void Stagger(UIElement content)
    {
        if (content is not Panel panel) return;
        int n = 0;
        foreach (UIElement child in panel.Children) Anim.EnterUp(child, 40 + n++ * 50);
    }

    private void ShowToast(string message)
    {
        _toastText.Text = message;
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)), Anim.Out as EasingFunctionBase));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1700))));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2000))));
        _toast.BeginAnimation(OpacityProperty, fade);
        _toastMove.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(20, 0, Theme.Ms(300)) { EasingFunction = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut } });
    }

    // ───────────────────────────── overlay pages ─────────────────────────────

    /// <summary>Preview card on top, sub-tabs below; the selected tab's cards are swapped in with an animation.</summary>
    private UIElement OverlayPage(string key, OverlaySettings s, OverlayWindow w, OverlayView preview, string showLabel,
        (string Name, Func<UIElement[]> Cards)[] tabs)
    {
        var page = new StackPanel();
        _previews.Add(preview);

        // Live preview on a "track" background
        var stage = new Border
        {
            CornerRadius = new CornerRadius(12), MinHeight = 170, Padding = new Thickness(20), ClipToBounds = true,
            Background = new LinearGradientBrush(Theme.C("#FF2B3440"), Theme.C("#FF101318"), 65),
        };
        stage.Child = new Viewbox
        {
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, MaxHeight = 300,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = preview,
        };

        var head = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var headText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        headText.Children.Add(new TextBlock { Text = "Live preview", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Theme.B(Theme.TextColor) });
        headText.Children.Add(new TextBlock { Text = "Updates as you change settings. Use demo data if the game isn't running.", FontSize = 12, Foreground = Theme.B(Theme.Muted), TextWrapping = TextWrapping.Wrap });
        head.Children.Add(headText);
        var headRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!_demoRunning)
        {
            var demo = new PillButton("Run demo");
            demo.Margin = new Thickness(0, 0, 14, 0);
            demo.Click += () => { StartDemo(); demo.Visibility = Visibility.Collapsed; };
            headRight.Children.Add(demo);
        }
        headRight.Children.Add(new TextBlock { Text = showLabel, Foreground = Theme.B(Theme.TextColor), FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        headRight.Children.Add(Switch(s.Enabled, on => { s.Enabled = on; if (on) w.FadeIn(); else w.FadeOut(); RequestSave(); }));
        Grid.SetColumn(headRight, 1);
        head.Children.Add(headRight);

        var previewCard = CardRaw(new StackPanel { Children = { head, stage } });
        page.Children.Add(previewCard);

        // Sub-tabs
        var tabHost = new StackPanel();
        void ShowTab(int i)
        {
            _subTab[key] = i;
            tabHost.Children.Clear();
            foreach (var card in tabs[i].Cards()) tabHost.Children.Add(card);
            Stagger(tabHost);
        }
        var seg = new SegmentedTabs(tabs.Select(t => t.Name).ToArray(), _subTab[key]) { Margin = new Thickness(0, 0, 0, 14) };
        seg.Selected += ShowTab;
        page.Children.Add(seg);
        page.Children.Add(tabHost);
        ShowTab(_subTab[key]);
        return page;
    }

    // Every overlay page uses the same tabs in the same order:
    //   Content (what's shown + data settings) · Layout (size, position) · Style (look, fonts,
    //   transparency, outline) · Colours · Effects

    private UIElement BuildLapLogPage()
    {
        var s = _settings.LapLog;
        var w = _lapLog;
        void C() { w.ApplyAppearance(); RequestSave(); }

        return OverlayPage("laplog", s, w, new LapLogView(_hub, s), "Show in game",
        [
            ("Content", () =>
            [
                Card("Sections", "Turn parts of the log on or off",
                    RowInline("Title", null, Switch(s.ShowTitle, on => { s.ShowTitle = on; C(); })),
                    RowInline("Title text", null, TitleBox(s, C)),
                    RowInline("Personal best", "Your fastest valid lap this session", Switch(s.ShowPersonalBest, on => { s.ShowPersonalBest = on; C(); })),
                    RowInline("Session best", "Fastest valid lap of any car", Switch(s.ShowSessionBest, on => { s.ShowSessionBest = on; C(); })),
                    RowInline("Column headers", "LAP / TIME / PS. BEST / FUEL", Switch(s.ShowColumnHeaders, on => { s.ShowColumnHeaders = on; C(); }))),
                Card("Lap list", null,
                    RowStacked("Laps shown", MakeSlider(3, 20, 1, s.Rows, v => $"{v:0}", v => { s.Rows = (int)v; C(); })),
                    RowInline("Gap to personal best", "PS. BEST column", Switch(s.ShowDelta, on => { s.ShowDelta = on; C(); })),
                    RowInline("Fuel", "Fuel left at the end of each lap", Switch(s.ShowFuel, on => { s.ShowFuel = on; C(); })),
                    RowInline("Newest lap on top", "Off puts the newest lap at the bottom", Switch(s.NewestOnTop, on => { s.NewestOnTop = on; C(); })),
                    RowInline("Striped rows", "Alternate row shading", Switch(s.Stripes, on => { s.Stripes = on; C(); }))),
            ]),
            ("Layout", () =>
            [
                Card("Size", "Changes apply live",
                    RowStacked("Overall size", MakeSlider(0.5, 2.0, 0.05, s.Scale, Pct, v => { s.Scale = v; C(); })),
                    RowStacked("Width", MakeSlider(200, 420, 5, s.Width, Px, v => { s.Width = v; C(); })),
                    RowStacked("Row height", MakeSlider(18, 40, 1, s.RowHeight, Px, v => { s.RowHeight = v; C(); })),
                    RowStacked("Text size", MakeSlider(0.6, 1.8, 0.05, s.TextScale, Pct, v => { s.TextScale = v; C(); }))),
                PositionCard(w),
            ]),
            ("Style", () => StyleTab(s, C, (s.ShowAccentStripe, on => s.ShowAccentStripe = on), canCombine: true)),
            ("Colours", () =>
            [
                Card("Panel", null,
                    RowStacked("Background", Colour(s.BackgroundColor, c => { s.BackgroundColor = c; C(); })),
                    RowStacked("Accent (stripe, title in tile mode)", Colour(s.AccentColor, c => { s.AccentColor = c; C(); })),
                    RowStacked("Title bar & column header bar", Colour(s.TitleBarColor, c => { s.TitleBarColor = c; C(); })),
                    RowStacked("Row stripes", Colour(s.StripeColor, c => { s.StripeColor = c; C(); }))),
                Card("Best laps", null,
                    RowStacked("Personal best row", Colour(s.PersonalBestColor, c => { s.PersonalBestColor = c; C(); })),
                    RowStacked("Session best", Colour(s.SessionBestColor, c => { s.SessionBestColor = c; C(); }))),
                Card("Text", null,
                    RowStacked("Text", Colour(s.TextColor, c => { s.TextColor = c; C(); })),
                    RowStacked("Column headers", Colour(s.HeaderColor, c => { s.HeaderColor = c; C(); })),
                    RowStacked("Faster than PB", Colour(s.FasterColor, c => { s.FasterColor = c; C(); })),
                    RowStacked("Slower than PB", Colour(s.SlowerColor, c => { s.SlowerColor = c; C(); }))),
            ]),
            ("Effects", () =>
            [
                Card("Animations", "Small touches when something happens",
                    RowInline("New lap slides in", null, Switch(s.AnimateNewLap, on => { s.AnimateNewLap = on; C(); })),
                    RowInline("Flash new lap", "Purple for session best, green for PB", Switch(s.FlashNewLap, on => { s.FlashNewLap = on; C(); })),
                    RowInline("Glow when a best improves", "PB and session best light up briefly", Switch(s.GlowOnImprove, on => { s.GlowOnImprove = on; C(); }))),
            ]),
        ]);
    }

    private UIElement BuildInputsPage()
    {
        var s = _settings.Inputs;
        var w = _inputs;
        void C() { w.ApplyAppearance(); RequestSave(); }

        return OverlayPage("inputs", s, w, new InputsView(_hub, s), "Show in game",
        [
            ("Content", () =>
            [
                Card("Sections", null,
                    RowInline("Gear", null, Switch(s.ShowGear, on => { s.ShowGear = on; C(); })),
                    RowInline("Speed", null, Switch(s.ShowSpeed, on => { s.ShowSpeed = on; C(); })),
                    RowInline("Pedal bars", "Throttle and brake bars", Switch(s.ShowBars, on => { s.ShowBars = on; C(); })),
                    RowInline("Bar percentages", "Numbers above the bars", Switch(s.ShowBarValues, on => { s.ShowBarValues = on; C(); }))),
                Card("Trace", null,
                    RowInline("Show trace", "Scrolling throttle / brake graph", Switch(s.ShowTrace, on => { s.ShowTrace = on; C(); })),
                    RowStacked("Trace length", MakeSlider(2, 10, 0.5, s.TraceSeconds, v => $"{v:0.#} s", v => { s.TraceSeconds = v; C(); })),
                    RowInline("Fill under lines", null, Switch(s.FillTrace, on => { s.FillTrace = on; C(); })),
                    RowInline("Grid lines", "25 / 50 / 75 % guides", Switch(s.GridLines, on => { s.GridLines = on; C(); }))),
            ]),
            ("Layout", () =>
            [
                Card("Size", "Changes apply live",
                    RowStacked("Overall size", MakeSlider(0.5, 2.0, 0.05, s.Scale, Pct, v => { s.Scale = v; C(); })),
                    RowStacked("Height", MakeSlider(40, 140, 2, s.Height, Px, v => { s.Height = v; C(); })),
                    RowStacked("Trace width", MakeSlider(60, 400, 5, s.TraceWidth, Px, v => { s.TraceWidth = v; C(); })),
                    RowStacked("Line thickness", MakeSlider(0.5, 5, 0.1, s.LineThickness, v => $"{v:0.0}", v => { s.LineThickness = v; C(); }))),
                PositionCard(w),
            ]),
            ("Style", () => StyleTab(s, C, null, canCombine: true)),
            ("Colours", () =>
            [
                Card("Panel", null,
                    RowStacked("Background", Colour(s.BackgroundColor, c => { s.BackgroundColor = c; C(); })),
                    RowStacked("Trace background", Colour(s.TraceBackgroundColor, c => { s.TraceBackgroundColor = c; C(); }))),
                Card("Data", null,
                    RowStacked("Gear", Colour(s.GearColor, c => { s.GearColor = c; C(); })),
                    RowStacked("Speed (and tile outlines)", Colour(s.SpeedColor, c => { s.SpeedColor = c; C(); })),
                    RowStacked("Throttle", Colour(s.ThrottleColor, c => { s.ThrottleColor = c; C(); })),
                    RowStacked("Brake", Colour(s.BrakeColor, c => { s.BrakeColor = c; C(); }))),
            ]),
            ("Effects", () =>
            [
                Card("Motion", null,
                    RowInline("Smooth pedal bars", "Off shows the raw value every frame", Switch(s.SmoothBars, on => { s.SmoothBars = on; C(); }))),
            ]),
        ]);
    }

    private UIElement BuildTrackLimitsPage()
    {
        var s = _settings.TrackLimits;
        var w = _limits;
        void C() { w.ApplyAppearance(); RequestSave(); }

        return OverlayPage("limits", s, w, new TrackLimitsView(_hub, s), "Show in game",
        [
            ("Content", () =>
            [
                Card("Penalties", "A penalty every N warnings. With 3, the counter shows 2/3, then 3/6 after the first penalty, then 6/9, and so on.",
                    RowStacked("Warnings per penalty", MakeSlider(1, 10, 1, s.WarningLimit, v => $"{v:0}", v => { s.WarningLimit = (int)v; C(); }))),
                Card("Sections", null,
                    RowInline("Title", null, Switch(s.ShowTitle, on => { s.ShowTitle = on; C(); })),
                    RowInline("Title text", null, TextInput(s.TitleText, t => { s.TitleText = t; C(); })),
                    RowInline("Warning bars", "Progress towards the next penalty", Switch(s.ShowPips, on => { s.ShowPips = on; C(); })),
                    RowInline("Invalid laps", "Laps invalidated this session, including the current one", Switch(s.ShowInvalidLaps, on => { s.ShowInvalidLaps = on; C(); })),
                    RowInline("Total warnings", "All warnings, not only track limits", Switch(s.ShowTotalWarnings, on => { s.ShowTotalWarnings = on; C(); })),
                    RowInline("Penalties", "Time penalties in seconds", Switch(s.ShowPenalties, on => { s.ShowPenalties = on; C(); }))),
            ]),
            ("Layout", () =>
            [
                Card("Size", "Changes apply live",
                    RowStacked("Overall size", MakeSlider(0.5, 2.0, 0.05, s.Scale, Pct, v => { s.Scale = v; C(); })),
                    RowStacked("Width", MakeSlider(150, 360, 5, s.Width, Px, v => { s.Width = v; C(); })),
                    RowStacked("Text size", MakeSlider(0.6, 1.8, 0.05, s.TextScale, Pct, v => { s.TextScale = v; C(); }))),
                PositionCard(w),
            ]),
            ("Style", () => StyleTab(s, C, (s.ShowAccentStripe, on => s.ShowAccentStripe = on), canCombine: true)),
            ("Colours", () =>
            [
                Card("Panel", null,
                    RowStacked("Background", Colour(s.BackgroundColor, c => { s.BackgroundColor = c; C(); })),
                    RowStacked("Accent (stripe, title in tile mode)", Colour(s.AccentColor, c => { s.AccentColor = c; C(); })),
                    RowStacked("Text", Colour(s.TextColor, c => { s.TextColor = c; C(); }))),
                Card("Status", "The counter changes colour as you collect warnings",
                    RowStacked("Clean (0 warnings)", Colour(s.OkColor, c => { s.OkColor = c; C(); })),
                    RowStacked("Warning", Colour(s.WarnColor, c => { s.WarnColor = c; C(); })),
                    RowStacked("Last warning / penalty", Colour(s.DangerColor, c => { s.DangerColor = c; C(); }))),
            ]),
            ("Effects", () =>
            [
                Card("Animations", null,
                    RowInline("Flash on new warning", "The panel lights up in the status colour", Switch(s.FlashOnWarning, on => { s.FlashOnWarning = on; C(); }))),
            ]),
        ]);
    }

    private UIElement BuildTyresPage()
    {
        var s = _settings.Tyres;
        var w = _tyres;
        void C() { w.ApplyAppearance(); RequestSave(); }

        return OverlayPage("tyres", s, w, new TyreStrategyView(_hub, s), "Show in game",
        [
            ("Content", () =>
            [
                Card("Sections", "Turn parts of the panel on or off",
                    RowInline("Title", null, Switch(s.ShowTitle, on => { s.ShowTitle = on; C(); })),
                    RowInline("Title text", null, TextInput(s.TitleText, t => { s.TitleText = t; C(); })),
                    RowInline("Current tyre", "Compound, age, wear and laps left", Switch(s.ShowCurrent, on => { s.ShowCurrent = on; C(); })),
                    RowInline("Wear per wheel", "FL / FR / RL / RR", Switch(s.ShowWheels, on => { s.ShowWheels = on; C(); })),
                    RowInline("Weather now", null, Switch(s.ShowWeather, on => { s.ShowWeather = on; C(); })),
                    RowInline("Forecast", "Upcoming weather and rain chance", Switch(s.ShowForecast, on => { s.ShowForecast = on; C(); })),
                    RowInline("Optimal tyre now", null, Switch(s.ShowOptimalNow, on => { s.ShowOptimalNow = on; C(); }))),
                Card("Strategy", "'Laps left' counts down to the wear limit (many drivers pit around 60-75%). Optimal now: slicks when dry, inters in light rain, wets in heavy rain, looking 5 minutes ahead.",
                    RowStacked("Wear limit", MakeSlider(30, 95, 1, s.PitWearThreshold, v => $"{v:0}%", v => { s.PitWearThreshold = v; C(); })),
                    RowStacked("Forecast slots", MakeSlider(1, 8, 1, s.ForecastCount, v => $"{v:0}", v => { s.ForecastCount = (int)v; C(); }))),
            ]),
            ("Layout", () =>
            [
                Card("Size", "Changes apply live",
                    RowStacked("Overall size", MakeSlider(0.5, 2.0, 0.05, s.Scale, Pct, v => { s.Scale = v; C(); })),
                    RowStacked("Width", MakeSlider(230, 420, 5, s.Width, Px, v => { s.Width = v; C(); })),
                    RowStacked("Text size", MakeSlider(0.6, 1.8, 0.05, s.TextScale, Pct, v => { s.TextScale = v; C(); }))),
                PositionCard(w),
            ]),
            ("Style", () => StyleTab(s, C, (s.ShowAccentStripe, on => s.ShowAccentStripe = on), canCombine: true)),
            ("Colours", () =>
            [
                Card("Panel", null,
                    RowStacked("Background", Colour(s.BackgroundColor, c => { s.BackgroundColor = c; C(); })),
                    RowStacked("Accent (stripe, title in tile mode)", Colour(s.AccentColor, c => { s.AccentColor = c; C(); })),
                    RowStacked("Text", Colour(s.TextColor, c => { s.TextColor = c; C(); })),
                    RowStacked("Alerts (switch tyres, weather change)", Colour(s.AlertColor, c => { s.AlertColor = c; C(); }))),
                Card("Tyre compounds", null,
                    RowStacked("Soft", Colour(s.SoftColor, c => { s.SoftColor = c; C(); })),
                    RowStacked("Medium", Colour(s.MediumColor, c => { s.MediumColor = c; C(); })),
                    RowStacked("Hard", Colour(s.HardColor, c => { s.HardColor = c; C(); })),
                    RowStacked("Intermediate", Colour(s.InterColor, c => { s.InterColor = c; C(); })),
                    RowStacked("Wet", Colour(s.WetColor, c => { s.WetColor = c; C(); }))),
            ]),
            ("Effects", () =>
            [
                Card("Animations", null,
                    RowInline("Pulse when you should change tyres", "'Optimal now' glows when your tyre doesn't match the conditions", Switch(s.PulseOnChange, on => { s.PulseOnChange = on; C(); }))),
            ]),
        ]);
    }

    /// <summary>
    /// The Style tab, the same on every overlay: look (flat/tiles), fonts, transparency and outlines.
    /// </summary>
    private UIElement[] StyleTab(OverlaySettings s, Action C, (bool On, Action<bool> Set)? stripe, bool canCombine)
    {
        var look = new ChoiceChips(StyleChoices, s.Style);
        look.Changed += v => { s.Style = v; C(); };
        var lookRows = new List<UIElement>
        {
            RowStacked("Look", look),
            RowInline("Tile glow", "Soft glow around tiles (Dash tiles)", Switch(s.Glow, on => { s.Glow = on; C(); })),
        };
        if (canCombine)
            lookRows.Add(RowInline("Combine into one tile", "One tile around everything instead of one per section (Dash tiles)", Switch(s.CombineTiles, on => { s.CombineTiles = on; C(); })));
        lookRows.Add(RowStacked("Corner radius", MakeSlider(0, 30, 1, s.CornerRadius, Px, v => { s.CornerRadius = v; C(); })));
        if (stripe is { } st)
        {
            lookRows.Add(RowInline("Accent stripe", "Thin coloured line on top (Flat panel)", Switch(st.On, on => { st.Set(on); C(); })));
            lookRows.Add(RowStacked("Accent stripe opacity", MakeSlider(0, 1, 0.05, s.AccentOpacity, Pct, v => { s.AccentOpacity = v; C(); })));
        }

        var textFont = new ChoiceChips(FontChoices, s.FontFamily, previewFont: true);
        textFont.Changed += f => { s.FontFamily = f; C(); };
        var numberFont = new ChoiceChips(NumberFontChoices, s.NumberFont);
        numberFont.Changed += f => { s.NumberFont = f; C(); };

        return
        [
            Card("Look", "Flat panel is one clean box. Dash tiles splits it into glowing coloured tiles, like a wheel display.", lookRows.ToArray()),
            Card("Fonts", "Digital uses a 7-segment font for the big numbers; small text stays readable.",
                RowStacked("Text", textFont),
                RowStacked("Numbers", numberFont)),
            Card("Transparency", null,
                RowStacked("Overall opacity", MakeSlider(0.2, 1.0, 0.05, s.Opacity, Pct, v => { s.Opacity = v; C(); })),
                RowStacked("Background opacity", MakeSlider(0, 1.0, 0.05, s.BackgroundOpacity, Pct, v => { s.BackgroundOpacity = v; C(); }))),
            Card("Outline", "Keeps text and panels readable over bright scenery.",
                RowInline("Text outline", null, Switch(s.TextOutline, on => { s.TextOutline = on; C(); })),
                RowStacked("Text outline colour", Colour(s.TextOutlineColor, c => { s.TextOutlineColor = c; C(); })),
                RowStacked("Text outline thickness", MakeSlider(0.5, 4, 0.25, s.TextOutlineWidth, v => $"{v:0.##} px", v => { s.TextOutlineWidth = v; C(); })),
                RowInline("Panel / tile outline", null, Switch(s.PanelOutline, on => { s.PanelOutline = on; C(); })),
                RowStacked("Panel outline colour", Colour(s.PanelOutlineColor, c => { s.PanelOutlineColor = c; C(); })),
                RowStacked("Panel outline thickness", MakeSlider(0.5, 6, 0.5, s.PanelOutlineWidth, v => $"{v:0.#} px", v => { s.PanelOutlineWidth = v; C(); }))),
        ];
    }

    // ───────────────────────────── themes & general ─────────────────────────────

    private UIElement BuildThemesPage()
    {
        var page = new StackPanel();
        var grid = new WrapPanel();

        foreach (var theme in OverlayTheme.All)
        {
            var bg = new SolidColorBrush(Theme.Card);
            var scale = new ScaleTransform(1, 1);
            var sp = new StackPanel();

            // Mini mock of the lap log in the theme's colours
            var mock = new Border
            {
                Height = 86, CornerRadius = new CornerRadius(Math.Min(theme.Radius, 10)), Background = Theme.B(theme.Background),
                ClipToBounds = true, Margin = new Thickness(0, 0, 0, 12),
            };
            var mockStack = new StackPanel();
            mockStack.Children.Add(new Border { Height = 3, Background = Theme.B(theme.Accent) });
            mockStack.Children.Add(new Border { Height = 14, Background = Theme.B(theme.TitleBar) });
            mockStack.Children.Add(new Border { Height = 18, Background = Theme.B(theme.SessionBest) });
            for (int i = 0; i < 3; i++)
            {
                var r = new Grid { Height = 17, Background = Theme.B(i % 2 == 0 ? theme.Stripe : theme.Background) };
                r.Children.Add(new Border { Width = 26, Height = 4, CornerRadius = new CornerRadius(2), Background = Theme.B(theme.Text), Opacity = 0.8, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(8, 0, 0, 0) });
                r.Children.Add(new Border { Width = 22, Height = 4, CornerRadius = new CornerRadius(2), Background = Theme.B(i == 0 ? theme.Throttle : theme.Brake), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8, 0) });
                mockStack.Children.Add(r);
            }
            mock.Child = mockStack;
            sp.Children.Add(mock);

            sp.Children.Add(new TextBlock { Text = theme.Name, FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Theme.B(Theme.TextColor) });
            var dots = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            foreach (var hex in new[] { theme.Accent, theme.Header, theme.Gear, theme.Throttle, theme.Brake })
                dots.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = Theme.B(hex), Margin = new Thickness(0, 0, 5, 0) });
            dots.Children.Add(new TextBlock { Text = theme.Font + (theme.Style == "Tiles" ? " · tiles" : ""), FontSize = 11, Foreground = Theme.B(Theme.Muted), Margin = new Thickness(4, -2, 0, 0) });
            sp.Children.Add(dots);

            var card = new Border
            {
                Width = 196, Margin = new Thickness(0, 0, 14, 14), Padding = new Thickness(14), CornerRadius = new CornerRadius(14),
                Background = bg, BorderBrush = Theme.B(Theme.Line), BorderThickness = new Thickness(1), Cursor = Cursors.Hand,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = scale, Child = sp,
            };
            card.MouseEnter += (_, _) => { Anim.ColorTo(bg, Theme.CardHover, 150); Anim.To(scale, ScaleTransform.ScaleXProperty, 1.03, 150); Anim.To(scale, ScaleTransform.ScaleYProperty, 1.03, 150); };
            card.MouseLeave += (_, _) => { Anim.ColorTo(bg, Theme.Card, 200); Anim.To(scale, ScaleTransform.ScaleXProperty, 1, 200); Anim.To(scale, ScaleTransform.ScaleYProperty, 1, 200); };
            card.MouseLeftButtonUp += (_, _) =>
            {
                theme.ApplyTo(_settings);
                _lapLog.ApplyAppearance();
                _inputs.ApplyAppearance();
                _limits.ApplyAppearance();
                _tyres.ApplyAppearance();
                _fps.ApplyAppearance();
                RequestSave();
                ShowToast($"{theme.Name} applied");
                SelectPage(_currentPage, animateTitle: false); // keep the corner slider in sync
            };
            grid.Children.Add(card);
        }

        var allRadius = MakeSlider(0, 30, 1, _settings.LapLog.CornerRadius, Px, v =>
        {
            foreach (var o in AllOverlays) { o.Settings.CornerRadius = v; o.ApplyAppearance(); }
            RequestSave();
        });
        var allAccent = MakeSlider(0, 1, 0.05, _settings.LapLog.AccentOpacity, Pct, v =>
        {
            foreach (var o in AllOverlays) { o.Settings.AccentOpacity = v; o.ApplyAppearance(); }
            RequestSave();
        });
        var allStyle = new ChoiceChips(StyleChoices, _settings.LapLog.Style);
        allStyle.Changed += v => { foreach (var o in AllOverlays) { o.Settings.Style = v; o.ApplyAppearance(); } RequestSave(); };
        var allNumbers = new ChoiceChips(NumberFontChoices, _settings.LapLog.NumberFont);
        allNumbers.Changed += v => { foreach (var o in AllOverlays) { o.Settings.NumberFont = v; o.ApplyAppearance(); } RequestSave(); };
        page.Children.Add(Card("All overlays", "Changes every overlay at once (corner radius includes the boxes inside them). You can still fine-tune each overlay on its own page.",
            RowStacked("Look", allStyle),
            RowStacked("Number font", allNumbers),
            RowStacked("Corner radius", allRadius),
            RowStacked("Accent stripe opacity (the thin coloured line on top)", allAccent)));

        page.Children.Add(Card("Pick a theme", "Sets colours, font and corner radius on all overlays. You can still fine-tune everything afterwards.", grid));
        return page;
    }

    private UIElement BuildGeneralPage()
    {
        var page = new StackPanel();

        page.Children.Add(ConnectionCard());

        page.Children.Add(Card("Overlays", null,
            RowInline("Lock overlays", "Clicks go through to the game. Unlock to drag overlays (they get a dashed outline).",
                Switch(_settings.Locked, on => SetLocked(on)))));

        page.Children.Add(MonitorCard());

        page.Children.Add(Card("Performance",
            "Overlays are see-through windows, and Windows copies each one back from the graphics card on every redraw. " +
            "That costs the game a little time, so panels that aren't changing only redraw 10 times a second. " +
            "This sets the rate for moving parts (input trace, animations). Lower = smoother game.",
            RowStacked("Overlay refresh rate", MakeSlider(10, 60, 5, _settings.OverlayRefreshFps, v => $"{v:0} fps",
                v => { _settings.OverlayRefreshFps = (int)v; RequestSave(); }))));

        var dataButtons = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var folder = new PillButton("Open lap folder");
        folder.Click += () =>
        {
            Directory.CreateDirectory(Settings.LapLogDir);
            Process.Start(new ProcessStartInfo("explorer.exe", Settings.LapLogDir) { UseShellExecute = true });
        };
        var demo = new PillButton(_demoRunning ? "Demo running" : "Run demo data", primary: !_demoRunning);
        demo.Click += () => { StartDemo(); ((TextBlock)demo.Child).Text = "Demo running"; };
        dataButtons.Children.Add(demo);
        dataButtons.Children.Add(folder);

        page.Children.Add(Card("Data", null,
            RowInline("Save laps to CSV", "Applies after restarting the app", Switch(_settings.LogLaps, on => { _settings.LogLaps = on; RequestSave(); })),
            dataButtons));

        var reset = new PillButton("Reset all settings");
        reset.Click += () =>
        {
            bool lapOn = _settings.LapLog.Enabled, inOn = _settings.Inputs.Enabled, limOn = _settings.TrackLimits.Enabled, tyOn = _settings.Tyres.Enabled, fpsOn = _settings.Fps.Enabled;
            _settings.LapLog.ResetToDefaults();
            _settings.Inputs.ResetToDefaults();
            _settings.TrackLimits.ResetToDefaults();
            _settings.Tyres.ResetToDefaults();
            _settings.Fps.ResetToDefaults();
            _settings.Fps.Enabled = fpsOn; // keep the FPS counter as it was (it needs a one-time setup)
            _lapLog.ApplyAppearance(); _inputs.ApplyAppearance(); _limits.ApplyAppearance(); _tyres.ApplyAppearance(); _fps.ApplyAppearance();
            foreach (var o in AllOverlays) ResetOnGameScreen(o);
            if (!lapOn) _lapLog.FadeIn();
            if (!inOn) _inputs.FadeIn();
            if (!limOn) _limits.FadeIn();
            if (!tyOn) _tyres.FadeIn();
            _subTab["laplog"] = _subTab["inputs"] = _subTab["limits"] = _subTab["tyres"] = _subTab["fps"] = 0;
            RequestSave();
            ShowToast("Everything reset to default");
        };
        page.Children.Add(Card("Reset", "Puts colours, sizes and positions of all overlays back to default.", reset));
        return page;
    }

    // ───────────────────────────── building blocks ─────────────────────────────


    private Border MonitorCard()
    {
        var screens = Screen.AllScreens;
        var selector = new ComboBox
        {
            MinWidth = 280, Height = 36, Margin = new Thickness(0, 10, 0, 8),
            FontSize = 13, Padding = new Thickness(9, 5, 9, 5)
        };
        for (int i = 0; i < screens.Length; ++i)
        {
            var display = screens[i];
            selector.Items.Add($"Monitor {i + 1} — {display.Bounds.Width} × {display.Bounds.Height}" +
                (display.Primary ? " (primary)" : ""));
        }
        int selection = Array.FindIndex(screens, d => d.DeviceName == _settings.MonitorDeviceName);
        selector.SelectedIndex = selection >= 0 ? selection : Array.FindIndex(screens, d => d.Primary);
        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedIndex < 0 || selector.SelectedIndex >= screens.Length) return;
            var chosen = screens[selector.SelectedIndex];
            foreach (var overlay in new[] { _lapLog, _inputs, _limits, _tyres, _fps })
                overlay.MoveToMonitor(chosen);
            _settings.MonitorDeviceName = chosen.DeviceName;
            RequestSave();
            ShowToast($"Overlays moved to monitor {selector.SelectedIndex + 1}");
        };
        var hint = new TextBlock
        {
            Text = "Moves all overlays to this display. The choice is saved for next time. " +
                   "Use the resolution to identify your cockpit monitor.",
            Foreground = Theme.B(Theme.Muted), FontSize = 12, TextWrapping = TextWrapping.Wrap
        };
        return Card("Display / monitor", "Choose which screen shows your overlays.", selector, hint);
    }

    // ───────────────────────────── wheel buttons ─────────────────────────────

    private static readonly (string Key, string Title, string Description)[] WheelActions =
    [
        ("swap", "Switch track limits / tyre strategy", "Shows one and hides the other, so they can share a spot on screen"),
        ("limits", "Show / hide track limits", null!),
        ("tyres", "Show / hide tyre strategy", null!),
        ("laplog", "Show / hide lap time log", null!),
        ("inputs", "Show / hide inputs", null!),
        ("fps", "Show / hide FPS counter", null!),
        ("all", "Show / hide all overlays", "Hides everything; press again to bring back the ones that were on"),
    ];

    private string? _learningKey;
    private readonly Dictionary<string, TextBlock> _bindingLabels = [];
    private TextBlock? _lastButtonText;

    private void OnWheelButtons(uint flags)
    {
        uint lowest = flags & (~flags + 1);
        if (_lastButtonText != null)
        {
            _lastButtonText.Text = Names.Button(lowest);
            Anim.EnterUp(_lastButtonText, 0, 6);
        }

        if (_learningKey is string key)
        {
            // Each button does one thing: take it away from any other action first.
            foreach (var other in _settings.WheelButtons.Where(b => b.Value == lowest && b.Key != key).Select(b => b.Key).ToList())
                _settings.WheelButtons[other] = 0;
            _settings.WheelButtons[key] = lowest;
            _learningKey = null;
            RequestSave();
            RefreshBindingLabels();
            ShowToast($"Bound to {Names.Button(lowest)}");
            return;
        }

        foreach (var (actionKey, flag) in _settings.WheelButtons.ToList())
            if (flag != 0 && (flags & flag) != 0) RunWheelAction(actionKey);
    }

    /// <summary>True while "hide all" is active: overlays are hidden and waiting to be brought back.</summary>
    private bool AllHidden => _settings.RestoreAfterHideAll != null && !AllOverlays.Any(o => o.Settings.Enabled);

    private void RunWheelAction(string key)
    {
        var overlays = AllOverlays;
        int Index(OverlayWindow w) => Array.IndexOf(overlays, w);

        // While everything is hidden, the other buttons quietly change what comes back on the next
        // "show all" instead of popping single overlays up (which would also overwrite that memory).
        if (key != "all" && AllHidden)
        {
            var restore = _settings.RestoreAfterHideAll!;
            void Flip(OverlayWindow w) { int i = Index(w); if (!restore.Remove(i)) restore.Add(i); }
            void Set(OverlayWindow w, bool on) { int i = Index(w); restore.Remove(i); if (on) restore.Add(i); }
            switch (key)
            {
                case "swap":
                    bool tyresNext = restore.Contains(Index(_tyres));
                    Set(_tyres, !tyresNext);
                    Set(_limits, tyresNext);
                    ShowToast(tyresNext ? "Track limits will come back" : "Tyre strategy will come back");
                    break;
                case "limits": Flip(_limits); break;
                case "tyres": Flip(_tyres); break;
                case "laplog": Flip(_lapLog); break;
                case "inputs": Flip(_inputs); break;
                case "fps": Flip(_fps); break;
            }
            RequestSave();
            return;
        }

        switch (key)
        {
            case "swap":
                bool tyresShown = _settings.Tyres.Enabled;
                SetOverlayEnabled(_tyres, !tyresShown);
                SetOverlayEnabled(_limits, tyresShown);
                break;
            case "limits": SetOverlayEnabled(_limits, !_limits.Settings.Enabled); break;
            case "tyres": SetOverlayEnabled(_tyres, !_tyres.Settings.Enabled); break;
            case "laplog": SetOverlayEnabled(_lapLog, !_lapLog.Settings.Enabled); break;
            case "inputs": SetOverlayEnabled(_inputs, !_inputs.Settings.Enabled); break;
            case "fps": SetOverlayEnabled(_fps, !_fps.Settings.Enabled); break;
            case "all":
                var shown = Enumerable.Range(0, overlays.Length).Where(i => overlays[i].Settings.Enabled).ToList();
                if (shown.Count > 0)
                {
                    // Hide everything, remembering what was on so the next press brings back exactly that.
                    // If some were already hidden by an earlier "hide all" (and one was switched on in the
                    // app meanwhile), keep those in the memory too.
                    var remember = (_settings.RestoreAfterHideAll ?? []).Union(shown).ToList();
                    _settings.RestoreAfterHideAll = remember;
                    foreach (int i in shown) SetOverlayEnabled(overlays[i], false, refresh: false);
                }
                else
                {
                    var restore = _settings.RestoreAfterHideAll is { Count: > 0 } r ? r : Enumerable.Range(0, overlays.Length).ToList();
                    foreach (int i in restore.Where(i => i >= 0 && i < overlays.Length)) SetOverlayEnabled(overlays[i], true, refresh: false);
                    _settings.RestoreAfterHideAll = null;
                }
                RequestSave();
                RefreshOverlayPage();
                break;
        }
    }

    private void SetOverlayEnabled(OverlayWindow w, bool on, bool refresh = true)
    {
        if (w.Settings.Enabled == on) return;
        w.Settings.Enabled = on;
        if (on) w.FadeIn(); else w.FadeOut();
        RequestSave();
        if (refresh) RefreshOverlayPage();
    }

    /// <summary>Keeps the "Show in game" switch in sync when an overlay was toggled from the wheel.</summary>
    private void RefreshOverlayPage()
    {
        if (_currentPage <= 4 && WindowState != WindowState.Minimized) SelectPage(_currentPage, animateTitle: false);
    }

    private void RefreshBindingLabels()
    {
        foreach (var (key, label) in _bindingLabels)
        {
            label.BeginAnimation(OpacityProperty, null);
            label.Opacity = 1;
            uint flag = _settings.WheelButtons.TryGetValue(key, out var f) ? f : 0;
            label.Text = Names.Button(flag);
            label.Foreground = Theme.B(flag != 0 ? Theme.TextColor : Theme.Muted);
        }
    }

    private UIElement BuildWheelPage()
    {
        var page = new StackPanel();
        _bindingLabels.Clear();
        _learningKey = null;

        page.Children.Add(Card("Set it up once",
            "1. In F1 26, open the controls settings for your wheel and bind a button to \"UDP Action 1\" " +
            "(any of UDP Action 1–12 works, and normal buttons are reported too).\n" +
            "2. Here, click Bind next to an action and press that button on your wheel.\n" +
            "3. Telemetry has to be on: the button press reaches the app through the same UDP data."));

        _lastButtonText = new TextBlock { Text = "–", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = Theme.B(Theme.TextColor) };
        page.Children.Add(Card("Test", "Press a button on your wheel while the game is running; it shows up here.",
            RowInline("Last button pressed", null, _lastButtonText)));

        var rows = new List<UIElement>();
        foreach (var (key, title, description) in WheelActions)
        {
            uint flag = _settings.WheelButtons.TryGetValue(key, out var f) ? f : 0;
            var label = new TextBlock
            {
                Text = Names.Button(flag), FontSize = 13, FontWeight = FontWeights.SemiBold, MinWidth = 120,
                Foreground = Theme.B(flag != 0 ? Theme.TextColor : Theme.Muted), VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 0, 12, 6),
            };
            _bindingLabels[key] = label;

            var bind = new PillButton("Bind", primary: true);
            string actionKey = key;
            bind.Click += () =>
            {
                RefreshBindingLabels();
                if (_learningKey == actionKey) { _learningKey = null; return; }
                _learningKey = actionKey;
                label.Text = "Press a button…";
                label.Foreground = Theme.B(Theme.Accent);
                label.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0.35, Theme.Ms(600))
                    { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
            };
            var clear = new PillButton("Clear");
            clear.Click += () => { _settings.WheelButtons[actionKey] = 0; if (_learningKey == actionKey) _learningKey = null; RequestSave(); RefreshBindingLabels(); };

            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            controls.Children.Add(label);
            controls.Children.Add(bind);
            controls.Children.Add(clear);
            rows.Add(RowInline(title, description, controls));
        }
        page.Children.Add(Card("Actions", "Each button can do one thing. Binding a button that's already used moves it here.", rows.ToArray()));
        return page;
    }

    private OverlayWindow[] AllOverlays => [_lapLog, _inputs, _limits, _tyres, _fps];

    /// <summary>
    /// The screen you play on: the monitor picked in General, otherwise the screen where your
    /// positioned overlays already are, otherwise the main screen.
    /// </summary>
    private Screen GameScreen()
    {
        var chosen = Screen.AllScreens.FirstOrDefault(m => m.DeviceName == _settings.MonitorDeviceName);
        if (chosen != null) return chosen;
        var anchor = AllOverlays.FirstOrDefault(o => o.Settings.Position != null);
        if (anchor?.Settings.Position is { Length: 2 } p)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return Screen.FromPoint(new System.Drawing.Point((int)(p[0] * dpi.DpiScaleX) + 20, (int)(p[1] * dpi.DpiScaleY) + 20));
        }
        return Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    /// <summary>Default spot for each overlay on the game screen, in WPF units.</summary>
    private Point DefaultSpot(OverlayWindow o, Screen screen)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var wa = screen.WorkingArea;
        double left = wa.Left / dpi.DpiScaleX, top = wa.Top / dpi.DpiScaleY;
        double width = wa.Width / dpi.DpiScaleX, height = wa.Height / dpi.DpiScaleY;
        if (o == _lapLog) return new Point(left + width - 300, top + 120);
        if (o == _inputs) return new Point(left + width / 2 - 140, top + height - 130);
        if (o == _limits) return new Point(left + 40, top + 120);
        if (o == _fps) return new Point(left + width / 2 - 95, top + 20);
        return new Point(left + 40, top + Math.Max(320, height * 0.38)); // tyre strategy: left side, under track limits
    }

    private void ResetOnGameScreen(OverlayWindow o) => o.ResetPosition(DefaultSpot(o, GameScreen()), remember: true);

    /// <summary>Overlays you haven't placed yet (e.g. a newly added one) start on the same screen as the others.</summary>
    private void PlaceNewOverlaysOnGameScreen()
    {
        if (AllOverlays.All(o => o.Settings.Position == null) && _settings.MonitorDeviceName == null) return; // first run: defaults are fine
        foreach (var o in AllOverlays)
            if (o.Settings.Position == null) ResetOnGameScreen(o);
    }

    private static bool OverlayOnMonitor(OverlayWindow overlay, Screen target)
    {
        var dpi = VisualTreeHelper.GetDpi(overlay);
        var center = new System.Drawing.Point(
            (int)Math.Round((overlay.Left + Math.Max(overlay.ActualWidth, 1) / 2) * dpi.DpiScaleX),
            (int)Math.Round((overlay.Top + Math.Max(overlay.ActualHeight, 1) / 2) * dpi.DpiScaleY));
        return target.Bounds.Contains(center);
    }

    private static string Pct(double v) => $"{v * 100:0}%";
    private static string Px(double v) => $"{v:0} px";

    private void SetLocked(bool on)
    {
        _settings.Locked = on;
        _lapLog.SetLocked(on);
        _inputs.SetLocked(on);
        _limits.SetLocked(on);
        _tyres.SetLocked(on);
        _fps.SetLocked(on);
        RequestSave();
    }

    private void StartDemo(bool toast = true)
    {
        _demoCts?.Cancel();
        _demoRunning = true;
        _demoCts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var token = _demoCts.Token;
        int port = _listener.Port;
        Task.Run(() => DemoSender.Run(port, token));
        if (toast) ShowToast("Demo data running");
    }

    /// <summary>UDP port picker: quick presets, any custom port, applied instantly.</summary>
    private Border ConnectionCard()
    {
        var status = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        void ShowStatus(string? error)
        {
            if (error != null)
            {
                status.Text = error;
                status.Foreground = Theme.B("#FFFF6B5E");
            }
            else
            {
                status.Text = $"Listening on UDP {_listener.Port}.";
                status.Foreground = Theme.B(Theme.Live);
            }
            Anim.EnterUp(status, 0, 6);
        }

        var box = Ui.TextField(_listener.Port > 0 ? _listener.Port.ToString() : _settings.Port.ToString(), 110);
        box.FontFamily = new FontFamily("Cascadia Mono, Consolas");

        void Apply(string text)
        {
            if (!int.TryParse(text.Trim(), out int port)) { ShowStatus("Type a number, for example 20777."); return; }
            if (port == _listener.Port && _listener.IsListening) { ShowStatus(null); return; }

            int old = _listener.Port;
            var error = _listener.Start(port);
            if (error != null)
            {
                ShowStatus(error + (old > 0 && _listener.IsListening ? $" Still listening on {old}." : ""));
                return;
            }
            _settings.Port = port;
            box.Text = port.ToString();
            RequestSave();
            if (_demoRunning) StartDemo(toast: false);
            ShowStatus(null);
            UpdateStatus();
            ShowToast($"Now listening on UDP {port}");
        }

        var applyButton = new PillButton("Apply", primary: true) { Margin = new Thickness(8, 0, 0, 0) };
        applyButton.Click += () => Apply(box.Text);
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Apply(box.Text); };

        var custom = new StackPanel { Orientation = Orientation.Horizontal };
        custom.Children.Add(box);
        custom.Children.Add(applyButton);

        var presets = new WrapPanel();
        foreach (var (port, label) in new[] { (20777, "20777 · game default"), (20999, "20999 · via SimHub"), (20778, "20778"), (20888, "20888") })
        {
            var chip = new PillButton(label);
            chip.Click += () => { box.Text = port.ToString(); Apply(port.ToString()); };
            presets.Children.Add(chip);
        }

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "Quick pick", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.B(Theme.TextColor), Margin = new Thickness(0, 0, 0, 8) });
        stack.Children.Add(presets);
        stack.Children.Add(new TextBlock { Text = "Custom port", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.B(Theme.TextColor), Margin = new Thickness(0, 6, 0, 8) });
        stack.Children.Add(custom);
        stack.Children.Add(status);
        ShowStatus(_listener.IsListening ? null : _startupError);

        return Card("UDP port",
            "Must match where the data is sent: the game's UDP Port setting, or SimHub's forwarding target. " +
            "Play in Borderless or Windowed mode so overlays can draw over the game.",
            stack);
    }

    private static readonly (string Value, string Label)[] StyleChoices = [("Flat", "Flat panel"), ("Tiles", "Dash tiles")];
    private static readonly (string Value, string Label)[] NumberFontChoices =
        [("", "Same as text"), (OverlayView.DigitalFont, "Digital (7-segment)"), ("Bahnschrift", "Bahnschrift"), ("Consolas", "Consolas")];

    private static TextBox TextInput(string initial, Action<string> changed)
    {
        var box = Ui.TextField(initial, 170);
        box.TextChanged += (_, _) => changed(box.Text);
        return box;
    }

    private static TextBox TitleBox(LapLogSettings s, Action changed)
    {
        var box = Ui.TextField(s.TitleText, 170);
        box.TextChanged += (_, _) => { s.TitleText = box.Text; changed(); };
        return box;
    }

    private Border PositionCard(OverlayWindow w)
    {
        var reset = new PillButton("Reset position");
        reset.Click += () => ResetOnGameScreen(w);
        var unlock = new PillButton(_settings.Locked ? "Unlock to move" : "Lock in place", primary: _settings.Locked);
        unlock.Click += () =>
        {
            SetLocked(!_settings.Locked);
            ((TextBlock)unlock.Child).Text = _settings.Locked ? "Unlock to move" : "Lock in place";
            ShowToast(_settings.Locked ? "Overlays locked" : "Overlays unlocked: drag them into place");
        };
        var row = new WrapPanel();
        row.Children.Add(unlock);
        row.Children.Add(reset);
        return Card("Position", "Unlock, drag the overlay with your mouse, then lock it again.", row);
    }

    private static Border CardRaw(UIElement child)
    {
        var bg = new SolidColorBrush(Theme.Card);
        var card = new Border
        {
            CornerRadius = new CornerRadius(14), Background = bg, BorderBrush = Theme.B(Theme.Line), BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 18, 20, 18), Margin = new Thickness(0, 0, 0, 14), Child = child,
        };
        card.MouseEnter += (_, _) => Anim.ColorTo(bg, Theme.CardHover, 200);
        card.MouseLeave += (_, _) => Anim.ColorTo(bg, Theme.Card, 300);
        return card;
    }

    private static Border Card(string title, string? subtitle, params UIElement[] rows)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Theme.B(Theme.TextColor) });
        if (subtitle != null)
            sp.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = Theme.B(Theme.Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });

        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0) sp.Children.Add(new Border { Height = 1, Background = Theme.B(Theme.Line), Margin = new Thickness(0, 12, 0, 12) });
            else sp.Children.Add(new Border { Height = 14 });
            sp.Children.Add(rows[i]);
        }
        return CardRaw(sp);
    }

    private static UIElement RowInline(string label, string? description, UIElement control)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        text.Children.Add(new TextBlock { Text = label, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.B(Theme.TextColor) });
        if (description != null)
            text.Children.Add(new TextBlock { Text = description, FontSize = 12, Foreground = Theme.B(Theme.Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        grid.Children.Add(text);
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private static UIElement RowStacked(string label, UIElement control)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = label, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.B(Theme.TextColor), Margin = new Thickness(0, 0, 0, 8) });
        sp.Children.Add(control);
        return sp;
    }

    private static ToggleSwitch Switch(bool initial, Action<bool> changed)
    {
        var t = new ToggleSwitch(initial, Theme.Accent);
        t.Toggled += changed;
        return t;
    }

    private static FancySlider MakeSlider(double min, double max, double step, double value, Func<double, string> format, Action<double> changed)
    {
        var s = new FancySlider(min, max, step, value, format, Theme.Accent);
        s.ValueChanged += changed;
        return s;
    }

    private static ColorField Colour(string selected, Action<string> changed)
    {
        var f = new ColorField(selected);
        f.ColorChanged += changed;
        return f;
    }

    // ───────────────────────────── loop & lifecycle ─────────────────────────────

    private void RequestSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private readonly Dictionary<object, long> _lastDraw = [];

    /// <summary>True if <paramref name="key"/> hasn't been redrawn for <paramref name="intervalMs"/>.</summary>
    private bool Due(object key, double intervalMs, long now)
    {
        if (_lastDraw.TryGetValue(key, out long last) && now - last < intervalMs) return false;
        _lastDraw[key] = now;
        return true;
    }

    /// <summary>
    /// Redraws overlays only as often as needed. The overlays are see-through windows, and Windows has
    /// to copy each one back from the graphics card on every redraw, which costs the game frame time.
    /// Animating overlays redraw at the overlay refresh rate; static ones 10 times a second.
    /// </summary>
    private TimeSpan FrameInterval => TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(_settings.OverlayRefreshFps, 10, 60));

    private void OnFrame(object? sender, EventArgs e)
    {
        if (_frameTimer.Interval != FrameInterval) _frameTimer.Interval = FrameInterval; // refresh-rate slider moved
        long now = Environment.TickCount64;
        double fast = FrameInterval.TotalMilliseconds - 2;
        foreach (var o in AllOverlays)
            if (o.IsVisible && Due(o, o.View.NeedsFastRefresh ? fast : 100, now)) o.View.InvalidateVisual();

        // Previews in this panel: smooth while you're using it, once a second while you're in the game.
        if (WindowState != WindowState.Minimized && IsVisible && Due(_previews, IsActive ? 50 : 1000, now))
            foreach (var p in _previews) { p.InvalidateMeasure(); p.InvalidateVisual(); }
    }

    /// <summary>Starts PresentMon while the FPS counter is on (and set up), stops it when it's off.</summary>
    private void EnsureFpsMonitor()
    {
        bool want = (_settings.Fps.Enabled || _settings.StutterRecorder) && FpsMonitor.IsDownloaded && FpsMonitor.HasPermission;
        if (!want) { if (_fpsMonitor.IsRunning) _fpsMonitor.Stop(); return; }
        if (_fpsMonitor.IsRunning || Environment.TickCount64 < _fpsRetryAt) return;
        _fpsRetryAt = Environment.TickCount64 + 10_000; // don't hammer it if it keeps exiting
        _fpsMonitor.Start();
    }

    private UIElement BuildFpsPage()
    {
        var s = _settings.Fps;
        var w = _fps;
        void C() { w.ApplyAppearance(); RequestSave(); }

        return OverlayPage("fps", s, w, new FpsView(_hub, s, _fpsMonitor), "Show in game",
        [
            ("Setup", () => [FpsSetupCard(), FpsSourceCard(s, C)]),
            ("Content", () =>
            [
                Card("Sections", null,
                    RowInline("FPS number", "The big frame rate", Switch(s.ShowNumber, on => { s.ShowNumber = on; C(); })),
                    RowInline("\"FPS\" label", null, Switch(s.ShowLabel, on => { s.ShowLabel = on; C(); })),
                    RowInline("1% low", "Average of your slowest 1% of frames over the last 10 seconds: shows stutter", Switch(s.ShowLow, on => { s.ShowLow = on; C(); })),
                    RowInline("Frame time", "Milliseconds per frame", Switch(s.ShowFrameTime, on => { s.ShowFrameTime = on; C(); })),
                    RowInline("Rendered FPS", "The big number is frames that reach your screen. When the game renders clearly more than that, this shows it too, which means frames are being dropped.", Switch(s.ShowRendered, on => { s.ShowRendered = on; C(); })),
                    RowInline("Frame time graph", "Spikes are stutters", Switch(s.ShowGraph, on => { s.ShowGraph = on; C(); })),
                    RowInline("Status text", "\"waiting for game\" / \"setup needed\" when there's no reading", Switch(s.ShowStatus, on => { s.ShowStatus = on; C(); }))),
                Card("Colour thresholds", "The number turns green at or above 'good', yellow at or above 'OK', red below.",
                    RowStacked("Good from", MakeSlider(30, 360, 5, s.GoodFps, v => $"{v:0} fps", v => { s.GoodFps = v; C(); })),
                    RowStacked("OK from", MakeSlider(20, 240, 5, s.OkFps, v => $"{v:0} fps", v => { s.OkFps = v; C(); }))),
            ]),
            ("Layout", () =>
            [
                Card("Size", "Changes apply live",
                    RowStacked("Overall size", MakeSlider(0.5, 2.0, 0.05, s.Scale, Pct, v => { s.Scale = v; C(); })),
                    RowInline("Fit width to content", "The panel shrinks to what's switched on", Switch(s.AutoWidth, on => { s.AutoWidth = on; C(); })),
                    RowStacked("Width (when not fitting)", MakeSlider(80, 320, 5, s.Width, Px, v => { s.Width = v; C(); })),
                    RowStacked("Text size", MakeSlider(0.6, 2.0, 0.05, s.TextScale, Pct, v => { s.TextScale = v; C(); }))),
                PositionCard(w),
            ]),
            ("Style", () => StyleTab(s, C, (s.ShowAccentStripe, on => s.ShowAccentStripe = on), canCombine: false)),
            ("Colours", () =>
            [
                Card("Panel", null,
                    RowStacked("Background", Colour(s.BackgroundColor, c => { s.BackgroundColor = c; C(); })),
                    RowStacked("Accent stripe", Colour(s.AccentColor, c => { s.AccentColor = c; C(); })),
                    RowStacked("Text", Colour(s.TextColor, c => { s.TextColor = c; C(); }))),
                Card("Frame rate", null,
                    RowStacked("Good (and graph)", Colour(s.GoodColor, c => { s.GoodColor = c; C(); })),
                    RowStacked("OK", Colour(s.OkColor, c => { s.OkColor = c; C(); })),
                    RowStacked("Low", Colour(s.BadColor, c => { s.BadColor = c; C(); }))),
            ]),
        ]);
    }

    private Border FpsSetupCard()
    {
        var rows = new List<UIElement>();

        static UIElement Status(bool ok, string text) => new TextBlock
        {
            Text = (ok ? "✓  " : "•  ") + text, FontSize = 13, FontWeight = FontWeights.SemiBold,
            Foreground = Theme.B(ok ? Theme.Live : Theme.C("#FFFFA21A")), VerticalAlignment = VerticalAlignment.Center,
        };

        // 1. Download
        if (FpsMonitor.IsDownloaded)
            rows.Add(RowInline("1. PresentMon", "Intel's free, open-source frame-time tool", Status(true, "Downloaded")));
        else
        {
            var dl = new PillButton("Download", primary: true);
            dl.Click += async () =>
            {
                ((TextBlock)dl.Child).Text = "Downloading…";
                var err = await FpsMonitor.DownloadAsync();
                ShowToast(err ?? "PresentMon downloaded");
                SelectPage(_currentPage, animateTitle: false);
            };
            rows.Add(RowInline("1. PresentMon", "Intel's free, open-source frame-time tool (about 2 MB, from GitHub)", dl));
        }

        // 2. Permission
        if (FpsMonitor.HasPermission)
            rows.Add(RowInline("2. Permission", "Windows lets PresentMon read frame timings", Status(true, "Allowed")));
        else
        {
            var allow = new PillButton("Allow", primary: true);
            allow.Click += () =>
            {
                if (FpsMonitor.GrantPermission(out var err))
                    ShowToast("Done: sign out of Windows and back in once, then it works");
                else
                    ShowToast(err != null ? "Cancelled" : "Couldn't add the permission");
            };
            rows.Add(RowInline("2. Permission",
                "Windows only shares frame timings with admins or the \"Performance Log Users\" group. Allow adds you to that group " +
                "(you'll see an admin prompt). Then sign out of Windows and back in once.", allow));
        }

        // 3. Running
        bool running = _fpsMonitor.IsRunning;
        string? error = _fpsMonitor.LastError;
        rows.Add(RowInline("3. Measuring",
            running ? "Runs in the background while the FPS counter is shown" :
            !_settings.Fps.Enabled ? "Turn on \"Show in game\" above to start" :
            error ?? "Starts automatically once steps 1 and 2 are done",
            Status(running, running ? "Running" : "Not running")));

        return Card("Setup", "One-time setup. FPS can't come from the game's telemetry, so the app measures it the same way benchmark tools do.", rows.ToArray());
    }

    private Border FpsSourceCard(FpsSettings s, Action changed)
    {
        var box = TextInput(s.TargetApp, t => { s.TargetApp = t.Trim(); changed(); });
        var chips = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        var auto = new PillButton("Automatic");
        auto.Click += () => { box.Text = ""; };
        chips.Children.Add(auto);
        foreach (var app in _fpsMonitor.ActiveApps().Where(a => !a.StartsWith("F126", StringComparison.OrdinalIgnoreCase)).Take(6))
        {
            var chip = new PillButton(app);
            string name = app;
            chip.Click += () => { box.Text = name; };
            chips.Children.Add(chip);
        }
        var stack = new StackPanel();
        stack.Children.Add(RowInline("Game to measure", "Leave empty to measure whatever window has focus (your game while you drive).", box));
        stack.Children.Add(chips);

        var metric = new ChoiceChips([("Displayed", "Frames shown on screen"), ("Rendered", "Frames the game rendered")], s.Metric);
        metric.Changed += v => { s.Metric = v; changed(); };
        stack.Children.Add(new Border { Height = 1, Background = Theme.B(Theme.Line), Margin = new Thickness(0, 6, 0, 12) });
        stack.Children.Add(RowStacked("Big number shows", metric));

        _fpsLive = new TextBlock { FontSize = 12, Foreground = Theme.B(Theme.TextColor), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), FontFamily = new FontFamily("Cascadia Mono, Consolas") };
        stack.Children.Add(new Border { Height = 1, Background = Theme.B(Theme.Line), Margin = new Thickness(0, 12, 0, 12) });
        stack.Children.Add(new TextBlock { Text = "Live reading", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.B(Theme.TextColor) });
        stack.Children.Add(_fpsLive);
        UpdateFpsLive();
        return Card("Source", "Apps drawing frames right now are listed below; click one to lock the counter to it.", stack);
    }

    private TextBlock? _fpsLive;

    /// <summary>Plain-language readout of what the FPS counter measures right now (updated 4x a second).</summary>
    private void UpdateFpsLive()
    {
        if (_fpsLive == null || !_fpsLive.IsLoaded && _fpsLive.Parent == null) return;
        var app = (_fps.View as FpsView)?.MeasuredApp;
        if (!_fpsMonitor.IsRunning) { _fpsLive.Text = "PresentMon isn't running (finish Setup and turn on \"Show in game\")."; return; }
        if (app == null) { _fpsLive.Text = "No game picked yet: click into the game once, or choose an app above."; return; }
        var st = _fpsMonitor.Stats(app);
        if (st == null) { _fpsLive.Text = $"Measuring {app}: no frames in the last 2 seconds."; return; }

        string mode = st.PresentMode;
        string modeHelp =
            mode.Contains("Independent Flip", StringComparison.OrdinalIgnoreCase) ? "Frames go straight to the screen (best)." :
            mode.Contains("Composed", StringComparison.OrdinalIgnoreCase) ? "Windows merges the game with other windows before showing it. That adds delay and can drop frames; windows on top of the game (like overlays) often cause it." :
            mode.Length == 0 ? "" : "";
        _fpsLive.Text =
            $"Measuring      {app}\n" +
            $"Shown on screen {(st.HasDisplayData ? $"{st.DisplayedFps:0} fps" : "n/a")}\n" +
            $"Game rendered   {st.RenderedFps:0} fps\n" +
            $"1% low          {st.Low1:0} fps\n" +
            $"Present mode    {(mode.Length > 0 ? mode : "unknown")}\n" +
            $"Swap chains     {st.SwapChains}" +
            (modeHelp.Length > 0 ? $"\n\n{modeHelp}" : "");
    }

    private void UpdateStatus()
    {
        EnsureFpsMonitor();
        _statusTicks++;
        if (_statusTicks % 8 == 0) foreach (var o in AllOverlays) o.EnsureTopmost(); // every 2 s, only acts if needed
        // While you're in the game the panel only refreshes its text once a second.
        UpdateRecorder();
        if (!IsActive && _statusTicks % 4 != 0) return;
        if (_fpsLive != null && IsVisible && WindowState != WindowState.Minimized) UpdateFpsLive();
        bool live;
        string text;
        long packets;
        lock (_hub.Sync)
        {
            live = (DateTime.UtcNow - _hub.LastPacketUtc).TotalSeconds < 2;
            packets = _hub.PacketCount;
            text = _hub.WrongFormat is ushort fmt ? $"Set UDP format to 2026 (got {fmt})" : live ? "Live" : "Waiting for data";
        }
        _liveText.Text = text;
        string portText = _listener.IsListening ? $"UDP {_listener.Port}" : "Not listening";
        _packetsText.Text = live ? $"{packets:N0} packets · {portText}" : portText;

        if (_wasLive == live) return;
        _wasLive = live;
        // A steady dot. (It used to pulse forever, which kept the whole panel redrawing 165 times a second.)
        Anim.ColorTo(_liveDotBrush, live ? Theme.Live : Theme.C("#FFFFA21A"), 300);
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing) { ShutDownEverything(); return; }

        // Play a short exit animation first, then close for real.
        e.Cancel = true;
        _closing = true;
        _lapLog.FadeOut();
        _inputs.FadeOut();
        _limits.FadeOut();
        _tyres.FadeOut();
        _fps.FadeOut();
        var fade = new DoubleAnimation(0, Theme.Ms(180)) { EasingFunction = Anim.Out };
        fade.Completed += (_, _) => Dispatcher.BeginInvoke(new Action(Close));
        _root.BeginAnimation(OpacityProperty, fade);
        Anim.To(_rootScale, ScaleTransform.ScaleXProperty, 0.96, 180);
        Anim.To(_rootScale, ScaleTransform.ScaleYProperty, 0.96, 180);
    }

    /// <summary>Stops every timer, thread and helper process and closes every overlay window.</summary>
    private void ShutDownEverything()
    {
        _frameTimer.Stop();
        _statusTimer.Stop();
        _saveTimer.Stop();
        _demoCts?.Cancel();
        _listener.Stop();
        SaveSmoothnessReport();
        _recorderInstance?.Dispose();
        _fpsMonitor.Dispose(); // PresentMon and its Windows tracing session
        foreach (var o in AllOverlays) o.CloseForGood();
        _settings.Save();
    }
}
