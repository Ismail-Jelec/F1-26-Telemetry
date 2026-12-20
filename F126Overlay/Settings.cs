using System.Text.Json;

namespace F126Overlay;

/// <summary>Settings shared by every overlay.</summary>
public abstract class OverlaySettings
{
    public bool Enabled { get; set; } = true;
    public double Scale { get; set; } = 1.0;
    public double Opacity { get; set; } = 1.0;
    public double BackgroundOpacity { get; set; } = 0.9;
    public string BackgroundColor { get; set; } = "#141419";
    public double CornerRadius { get; set; } = 0;
    public double AccentOpacity { get; set; } = 1.0;
    /// <summary>"Flat" (one panel) or "Tiles" (dash-style glowing tiles).</summary>
    public string Style { get; set; } = "Flat";
    /// <summary>Font for numbers; empty = same as the text font, "Digital" = 7-segment.</summary>
    public string NumberFont { get; set; } = "";
    public bool Glow { get; set; } = true;
    /// <summary>Tile mode: one tile around everything instead of one per section.</summary>
    public bool CombineTiles { get; set; }

    public bool TextOutline { get; set; }
    public string TextOutlineColor { get; set; } = "#000000";
    public double TextOutlineWidth { get; set; } = 1.5;
    public bool PanelOutline { get; set; }
    public string PanelOutlineColor { get; set; } = "#000000";
    public double PanelOutlineWidth { get; set; } = 2;
    public string FontFamily { get; set; } = "Segoe UI";
    public double[]? Position { get; set; }
}

public sealed class LapLogSettings : OverlaySettings
{
    // Layout
    public double Width { get; set; } = 260;
    public double RowHeight { get; set; } = 26;
    public double TextScale { get; set; } = 1.0;
    public int Rows { get; set; } = 8;

    // Content
    public bool ShowAccentStripe { get; set; } = true;
    public bool ShowTitle { get; set; } = true;
    public string TitleText { get; set; } = "LAPTIME LOG";
    public bool ShowPersonalBest { get; set; } = true;
    public bool ShowSessionBest { get; set; } = true;
    public bool ShowColumnHeaders { get; set; } = true;
    public bool ShowDelta { get; set; } = true;
    public bool ShowFuel { get; set; } = true;
    public bool Stripes { get; set; } = true;
    public bool NewestOnTop { get; set; } = true;

    // Colours
    public string AccentColor { get; set; } = "#E10600";
    public string TitleBarColor { get; set; } = "#0B0B0F";
    public string StripeColor { get; set; } = "#22222A";
    public string PersonalBestColor { get; set; } = "#141419";
    public string SessionBestColor { get; set; } = "#9B00B8";
    public string HeaderColor { get; set; } = "#E8C33A";
    public string TextColor { get; set; } = "#FFFFFF";
    public string FasterColor { get; set; } = "#2BD34F";
    public string SlowerColor { get; set; } = "#FF4A4A";

    // Effects
    public bool AnimateNewLap { get; set; } = true;
    public bool FlashNewLap { get; set; } = true;
    public bool GlowOnImprove { get; set; } = true;
}

public sealed class InputsSettings : OverlaySettings
{
    public InputsSettings() { CornerRadius = 8; }

    // Layout
    public double Height { get; set; } = 64;
    public double TraceWidth { get; set; } = 168;
    public double LineThickness { get; set; } = 1.7;
    public double TraceSeconds { get; set; } = 5;

    // Content
    public bool ShowGear { get; set; } = true;
    public bool ShowSpeed { get; set; } = true;
    public bool ShowTrace { get; set; } = true;
    public bool ShowBars { get; set; } = true;
    public bool ShowBarValues { get; set; } = true;
    public bool FillTrace { get; set; } = true;
    public bool GridLines { get; set; }

    // Colours
    public string GearColor { get; set; } = "#FFA21A";
    public string SpeedColor { get; set; } = "#FFFFFF";
    public string ThrottleColor { get; set; } = "#2BD34F";
    public string BrakeColor { get; set; } = "#FF2E2E";
    public string TraceBackgroundColor { get; set; } = "#000000";

    // Effects
    public bool SmoothBars { get; set; } = true;
}

public sealed class TrackLimitsSettings : OverlaySettings
{
    public TrackLimitsSettings() { CornerRadius = 8; }

    // Layout
    public double Width { get; set; } = 210;
    public double TextScale { get; set; } = 1.0;
    public int WarningLimit { get; set; } = 3;

    // Content
    public bool ShowAccentStripe { get; set; } = true;
    public bool ShowTitle { get; set; } = true;
    public string TitleText { get; set; } = "TRACK LIMITS";
    public bool ShowPips { get; set; } = true;
    public bool ShowInvalidLaps { get; set; } = true;
    public bool ShowTotalWarnings { get; set; } = true;
    public bool ShowPenalties { get; set; } = true;

    // Colours
    public string AccentColor { get; set; } = "#E10600";
    public string TextColor { get; set; } = "#FFFFFF";
    public string OkColor { get; set; } = "#2BD34F";
    public string WarnColor { get; set; } = "#FFD400";
    public string DangerColor { get; set; } = "#FF2E2E";

    // Effects
    public bool FlashOnWarning { get; set; } = true;
}

public sealed class TyreStrategySettings : OverlaySettings
{
    public TyreStrategySettings() { CornerRadius = 8; }

    // Layout
    public double Width { get; set; } = 290;
    public double TextScale { get; set; } = 1.0;

    // Strategy
    public double PitWearThreshold { get; set; } = 70;
    public int ForecastCount { get; set; } = 4;

    // Content
    public bool ShowAccentStripe { get; set; } = true;
    public bool ShowTitle { get; set; } = true;
    public string TitleText { get; set; } = "TYRE STRATEGY";
    public bool ShowCurrent { get; set; } = true;
    public bool ShowWheels { get; set; } = true;
    public bool ShowWeather { get; set; } = true;
    public bool ShowForecast { get; set; } = true;
    public bool ShowOptimalNow { get; set; } = true;

    // Colours
    public string AccentColor { get; set; } = "#E10600";
    public string TextColor { get; set; } = "#FFFFFF";
    public string SoftColor { get; set; } = "#FF2E2E";
    public string MediumColor { get; set; } = "#FFD400";
    public string HardColor { get; set; } = "#F2F2F2";
    public string InterColor { get; set; } = "#2BD34F";
    public string WetColor { get; set; } = "#2F7BFF";
    public string AlertColor { get; set; } = "#FF8700";

    // Effects
    public bool PulseOnChange { get; set; } = true;
}

public sealed class FpsSettings : OverlaySettings
{
    public FpsSettings() { CornerRadius = 8; Enabled = false; }

    // Layout
    public double Width { get; set; } = 190;
    public bool AutoWidth { get; set; } = true;
    public double TextScale { get; set; } = 1.0;

    // Source
    /// <summary>Process to measure, e.g. "F1_25.exe". Empty = whatever window has focus.</summary>
    public string TargetApp { get; set; } = "";
    public double GoodFps { get; set; } = 120;
    public double OkFps { get; set; } = 60;

    // Content
    public bool ShowAccentStripe { get; set; } = true;
    public bool ShowNumber { get; set; } = true;
    public bool ShowLabel { get; set; } = true;
    public bool ShowStatus { get; set; } = true;
    public bool ShowLow { get; set; } = true;
    public bool ShowFrameTime { get; set; } = true;
    /// <summary>Also show the rendered FPS when it's clearly higher than what reaches the screen.</summary>
    public bool ShowRendered { get; set; } = true;
    /// <summary>"Displayed" = frames that reached the screen, "Rendered" = frames the game presented.</summary>
    public string Metric { get; set; } = "Displayed";
    public bool ShowGraph { get; set; } = true;

    // Colours
    public string AccentColor { get; set; } = "#E10600";
    public string TextColor { get; set; } = "#FFFFFF";
    public string GoodColor { get; set; } = "#2BD34F";
    public string OkColor { get; set; } = "#FFD400";
    public string BadColor { get; set; } = "#FF2E2E";
}

/// <summary>User settings, saved as JSON in %AppData%\F126Overlay\settings.json.</summary>
public sealed class Settings
{
    public int Port { get; set; } = 20999;
    /// <summary>Max redraws per second for animating overlays (static ones redraw 10 times a second).</summary>
    public int OverlayRefreshFps { get; set; } = 30;
    public bool Locked { get; set; }
    // Windows monitor device name, for example \\.\DISPLAY2.
    public string? MonitorDeviceName { get; set; }
    public bool LogLaps { get; set; } = true;
    public LapLogSettings LapLog { get; set; } = new();
    public InputsSettings Inputs { get; set; } = new();
    public TrackLimitsSettings TrackLimits { get; set; } = new();
    public TyreStrategySettings Tyres { get; set; } = new();
    public FpsSettings Fps { get; set; } = new();
    /// <summary>Records every stutter while the game runs (needs the FPS counter's PresentMon setup).</summary>
    public bool StutterRecorder { get; set; }

    /// <summary>Wheel/controller button flag per action key (0 = not bound). Default: UDP Action 1 switches limits/tyres.</summary>
    public Dictionary<string, uint> WheelButtons { get; set; } = new() { ["swap"] = 0x00100000, ["all"] = 0x00200000 };

    /// <summary>Overlays (by index) that "hide all" turned off, so the next press restores them.</summary>
    public List<int>? RestoreAfterHideAll { get; set; }

    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "F126Overlay");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
                s.LapLog ??= new();
                s.Inputs ??= new();
                s.TrackLimits ??= new();
                s.Tyres ??= new();
                s.Fps ??= new();
                s.WheelButtons ??= new();
                // Default: UDP Action 2 hides/shows all overlays, unless that button is already used for something.
                if (!s.WheelButtons.ContainsKey("all") && !s.WheelButtons.ContainsValue(0x00200000))
                    s.WheelButtons["all"] = 0x00200000;
                return s;
            }
        }
        catch { /* corrupt or old file: start fresh */ }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* not fatal */ }
    }

    public static string SmoothnessDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "F126Telemetry", "smoothness");

    public static string LapLogDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "F126Telemetry", "laps");
}

public static class SettingsExtensions
{
    /// <summary>Copies every writable property from a fresh default instance into an existing one.</summary>
    public static void ResetToDefaults<T>(this T target) where T : new()
    {
        var defaults = new T();
        foreach (var p in typeof(T).GetProperties())
            if (p.CanWrite && p.CanRead) p.SetValue(target, p.GetValue(defaults));
    }
}

/// <summary>Ready-made colour themes applied to both overlays.</summary>
public sealed record OverlayTheme(
    string Name, string Background, string Accent, string TitleBar, string Stripe, string PersonalBest,
    string SessionBest, string Header, string Text, string Gear, string Throttle, string Brake, string Font, double Radius,
    string Style = "Flat", string NumberFont = "")
{
    public static readonly OverlayTheme[] All =
    [
        new("Classic F1", "#141419", "#E10600", "#0B0B0F", "#22222A", "#141419", "#9B00B8", "#E8C33A", "#FFFFFF", "#FFA21A", "#2BD34F", "#FF2E2E", "Segoe UI", 0),
        new("Midnight", "#0D1117", "#2F7BFF", "#090C10", "#161B22", "#0D1117", "#6C5CE7", "#58A6FF", "#E6EDF3", "#58A6FF", "#3FB950", "#F85149", "Segoe UI", 10),
        new("Neon", "#0A0A12", "#FF3D9A", "#07070D", "#15152A", "#0A0A12", "#9B00B8", "#00D2BE", "#FFFFFF", "#00D2BE", "#39FF14", "#FF3D9A", "Bahnschrift", 6),
        new("Stealth", "#000000", "#FFFFFF", "#000000", "#111114", "#000000", "#6C5CE7", "#9A9AA4", "#FFFFFF", "#FFFFFF", "#D0D0D0", "#FF4A4A", "Bahnschrift", 0),
        new("Papaya", "#121212", "#FF8700", "#0A0A0A", "#1E1E1E", "#121212", "#9B00B8", "#FF8700", "#FFFFFF", "#FF8700", "#47C7FC", "#FF2E2E", "Bahnschrift", 4),
        new("Dash", "#07080A", "#19E3B1", "#07080A", "#14161A", "#07080A", "#B400FF", "#19E3B1", "#EAF2F0", "#F2F2F2", "#2BD34F", "#FF3B3B", "Bahnschrift", 8, "Tiles", "Digital"),
        new("Racing Green", "#0B1A14", "#00A86B", "#06110D", "#12271E", "#0B1A14", "#9B00B8", "#C9A227", "#F2F2F2", "#C9A227", "#2BD34F", "#FF4A4A", "Segoe UI", 8),
    ];

    public void ApplyTo(Settings s)
    {
        foreach (OverlaySettings o in new OverlaySettings[] { s.LapLog, s.Inputs, s.TrackLimits, s.Tyres, s.Fps })
        {
            o.BackgroundColor = Background;
            o.FontFamily = Font;
            o.CornerRadius = Radius;
            o.Style = Style;
            o.NumberFont = NumberFont;
        }
        var l = s.LapLog;
        l.AccentColor = Accent; l.TitleBarColor = TitleBar; l.StripeColor = Stripe; l.PersonalBestColor = PersonalBest;
        l.SessionBestColor = SessionBest; l.HeaderColor = Header; l.TextColor = Text;
        var i = s.Inputs;
        i.GearColor = Gear; i.SpeedColor = Text; i.ThrottleColor = Throttle; i.BrakeColor = Brake;
        var t = s.TrackLimits;
        t.AccentColor = Accent; t.TextColor = Text; t.OkColor = Throttle; t.DangerColor = Brake;
        s.Tyres.AccentColor = Accent; s.Tyres.TextColor = Text;
        s.Fps.AccentColor = Accent; s.Fps.TextColor = Text; s.Fps.GoodColor = Throttle; s.Fps.BadColor = Brake;
    }
}
