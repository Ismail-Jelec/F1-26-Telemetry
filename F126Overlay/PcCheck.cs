using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Screen = System.Windows.Forms.Screen;

namespace F126Overlay;

/// <summary>
/// One-click check of the Windows/PC settings and background programs that most often make games
/// smooth one moment and stuttery the next. Read-only: it never changes anything.
/// </summary>
public static class PcCheck
{
    public enum Level { Ok, Warn, Info }
    public sealed record Item(Level Level, string Title, string Detail);

    // Programs that are known to cause periodic stutter while gaming (matched on the process name).
    private static readonly (string Match, string Name, string Why, Level Level)[] KnownApps =
    [
        ("wallpaper32", "Wallpaper Engine", "Animated wallpaper keeps rendering. Set it to pause when another app is fullscreen or focused.", Level.Warn),
        ("wallpaper64", "Wallpaper Engine", "Animated wallpaper keeps rendering. Set it to pause when another app is fullscreen or focused.", Level.Warn),
        ("GCC", "Gigabyte Control Center", "Known to cause regular hitches (it polls hardware). Close it, or uninstall it if you don't need it.", Level.Warn),
        ("RGBFusion", "Gigabyte RGB Fusion", "RGB tools poll the hardware and can cause small regular hitches. Close while racing.", Level.Warn),
        ("EasyTune", "Gigabyte EasyTune", "Hardware polling can cause regular hitches. Close while racing.", Level.Warn),
        ("iCUE", "Corsair iCUE", "Polls RAM/RGB hardware; a common cause of stutter every few seconds. Close it while racing.", Level.Warn),
        ("ArmouryCrate", "Asus Armoury Crate", "Hardware polling can cause regular hitches. Close while racing.", Level.Warn),
        ("LightingService", "Asus Aura lighting", "Hardware polling can cause regular hitches.", Level.Warn),
        ("SignalRgb", "SignalRGB", "Screen-reactive RGB grabs frames all the time. Close while racing.", Level.Warn),
        ("OpenRGB", "OpenRGB", "Hardware polling can cause regular hitches.", Level.Warn),
        ("NZXT CAM", "NZXT CAM", "Known to cause stutter with its monitoring/overlay.", Level.Warn),
        ("lghub", "Logitech G HUB", "Usually fine; if hitches line up with it, close it.", Level.Info),
        ("obs64", "OBS", "Recording or replay buffer costs GPU time. Close it if you're not recording.", Level.Warn),
        ("Discord", "Discord", "Its in-game overlay and hardware acceleration can cause hitches. Turn off the overlay.", Level.Info),
        ("SimHubWPF", "SimHub", "Dashboards on the rig screen render all the time. In SimHub, cap the dash refresh rate (e.g. 30 fps).", Level.Info),
        ("Pit House", "MOZA Pit House", "Usually fine; close its dashboard windows while racing.", Level.Info),
        ("chrome", "Chrome", "Video or animations playing on the second screen can make the game stutter (different refresh rates).", Level.Info),
        ("msedge", "Edge", "Video or animations playing on the second screen can make the game stutter (different refresh rates).", Level.Info),
        ("firefox", "Firefox", "Video or animations playing on the second screen can make the game stutter (different refresh rates).", Level.Info),
        ("opera", "Opera", "Video playing on the second screen can make the game stutter.", Level.Info),
        ("brave", "Brave", "Video playing on the second screen can make the game stutter.", Level.Info),
        ("OneDrive", "OneDrive", "Syncing in the background uses disk and CPU. Pause syncing while racing.", Level.Info),
        ("ms-teams", "Teams", "Uses CPU/GPU in the background.", Level.Info),
        ("XboxGameBar", "Xbox Game Bar", "Overlay and background recording.", Level.Warn),
    ];

    // Programs that are normal but worth naming when they're very busy right now.
    private static readonly (string Match, string Name)[] BusyOnly =
    [
        ("MsMpEng", "Windows Defender (virus scan)"),
        ("SearchIndexer", "Windows Search indexing"),
        ("TiWorker", "Windows Update"),
        ("MoUsoCoreWorker", "Windows Update"),
        ("TrustedInstaller", "Windows Update"),
        ("CompatTelRunner", "Windows telemetry"),
    ];

    public static async Task<List<Item>> RunAsync(string? gameMonitorDevice) => await Task.Run(() =>
    {
        var items = new List<Item>();
        void Try(Action a) { try { a(); } catch { /* skip that check */ } }

        Try(() => Monitors(items, gameMonitorDevice));
        Try(() => Memory(items));
        Try(() => PowerPlan(items));
        Try(() => GameMode(items));
        Try(() => GameDvr(items));
        Try(() => Hags(items));
        Try(() => MemoryIntegrity(items));
        Try(() => FreeRamAndDisk(items));
        Try(() => BackgroundApps(items));
        return items;
    });

    // ── Monitors ──

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);
    private const int ENUM_CURRENT_SETTINGS = -1;

    private static int RefreshRate(string device)
    {
        var dm = new DEVMODE { dmDeviceName = "", dmFormName = "", dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        return EnumDisplaySettings(device, ENUM_CURRENT_SETTINGS, ref dm) ? dm.dmDisplayFrequency : 0;
    }

    /// <summary>Highest refresh rate the monitor offers at its current resolution.</summary>
    private static int MaxRefreshRate(string device, int width, int height)
    {
        int best = 0;
        var dm = new DEVMODE { dmDeviceName = "", dmFormName = "", dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        for (int i = 0; i < 500 && EnumDisplaySettings(device, i, ref dm); i++)
            if (dm.dmPelsWidth == width && dm.dmPelsHeight == height) best = Math.Max(best, dm.dmDisplayFrequency);
        return best;
    }

    private static void Monitors(List<Item> items, string? gameDevice)
    {
        var screens = Screen.AllScreens;
        var game = screens.FirstOrDefault(s => s.DeviceName == gameDevice) ?? Screen.PrimaryScreen ?? screens[0];
        var rates = new List<string>();
        foreach (var s in screens)
        {
            int hz = RefreshRate(s.DeviceName);
            int max = MaxRefreshRate(s.DeviceName, s.Bounds.Width, s.Bounds.Height);
            bool isGame = s.DeviceName == game.DeviceName;
            rates.Add($"{s.Bounds.Width}x{s.Bounds.Height} @ {hz} Hz{(isGame ? " (game)" : "")}");
            if (max > hz + 5)
                items.Add(new Item(Level.Warn, $"{(isGame ? "Game monitor" : "Monitor")} not at its max refresh rate",
                    $"{s.Bounds.Width}x{s.Bounds.Height} runs at {hz} Hz but can do {max} Hz. Windows Settings > System > Display > Advanced display > Choose a refresh rate."));
        }
        items.Add(new Item(Level.Ok, "Monitors", string.Join(", ", rates)));
        if (screens.Length > 1)
        {
            var distinct = screens.Select(s => RefreshRate(s.DeviceName)).Distinct().Count();
            if (distinct > 1)
                items.Add(new Item(Level.Info, "Different refresh rates on your screens",
                    "That's fine on its own, but anything moving on the other screen (video, browser, animated dash, SimHub) can make a borderless game stutter. Keep the second screen static while racing to test it."));
        }
    }

    // ── RAM ──

    private static void Memory(List<Item> items)
    {
        string output = RunHidden("powershell.exe",
            "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_PhysicalMemory | ForEach-Object { '' + $_.ConfiguredClockSpeed + ';' + $_.Speed + ';' + $_.SMBIOSMemoryType + ';' + $_.Capacity }\"", 10_000);
        var sticks = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split(';')).Where(p => p.Length >= 4).ToArray();
        if (sticks.Length == 0) return;
        int configured = int.TryParse(sticks[0][0], out var c) ? c : 0;
        int rated = int.TryParse(sticks[0][1], out var r) ? r : 0;
        bool ddr5 = sticks[0][2] == "34";
        double gb = sticks.Sum(p => double.TryParse(p[3], out var b) ? b : 0) / 1073741824.0;
        string desc = $"{gb:0} GB {(ddr5 ? "DDR5" : "")} in {sticks.Length} sticks, running at {configured} MT/s";
        if (sticks.Length == 1 || sticks.Length == 3)
            items.Add(new Item(Level.Warn, "RAM in single/odd channel", desc + ". Two (or four) matching sticks give much better 1% lows."));
        if (ddr5 && configured > 0 && configured < 5600)
            items.Add(new Item(Level.Warn, "RAM is running slow: EXPO is probably off",
                $"{desc}. DDR5-6000 kits run at 4800 until EXPO is enabled in the BIOS (Gigabyte: Tweaker > Extreme Memory Profile (X.M.P.) > Profile 1). " +
                "On Ryzen 7000 this is the single biggest fix for stutter and 1% lows."));
        else if (configured > 0 && rated > configured + 200)
            items.Add(new Item(Level.Warn, "RAM is running below its rated speed", $"{desc}, rated {rated}. Turn on EXPO/XMP in the BIOS."));
        else
            items.Add(new Item(Level.Ok, "RAM", desc));
    }

    // ── Power plan ──

    private static void PowerPlan(List<Item> items)
    {
        string output = RunHidden("powercfg.exe", "/getactivescheme", 5000);
        int a = output.IndexOf('('), b = output.LastIndexOf(')');
        string name = a >= 0 && b > a ? output[(a + 1)..b] : output.Trim();
        if (name.Length == 0) return;
        bool saver = name.Contains("saver", StringComparison.OrdinalIgnoreCase) || name.Contains("spar", StringComparison.OrdinalIgnoreCase);
        items.Add(saver
            ? new Item(Level.Warn, "Power plan: " + name, "Power saver throttles the CPU. Use Balanced (best for Ryzen) or High performance.")
            : new Item(Level.Ok, "Power plan", name));
    }

    // ── Windows gaming settings ──

    private static object? Reg(RegistryKey root, string path, string value)
    {
        using var k = root.OpenSubKey(path);
        return k?.GetValue(value);
    }

    private static void GameMode(List<Item> items)
    {
        var v = Reg(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled");
        items.Add(v is int i && i == 0
            ? new Item(Level.Warn, "Game Mode is off", "Turn it on: Windows Settings > Gaming > Game Mode. It stops Windows Update and other background work from interrupting the game.")
            : new Item(Level.Ok, "Game Mode", "On"));
    }

    private static void GameDvr(List<Item> items)
    {
        var dvr = Reg(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled");
        var history = Reg(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "HistoricalCaptureEnabled");
        if (dvr is int d && d == 1 && history is int h && h == 1)
            items.Add(new Item(Level.Warn, "Xbox Game Bar is recording in the background",
                "It keeps recording the last minutes of gameplay, which costs GPU time. Windows Settings > Gaming > Captures > turn off \"Record what happened\"."));
        else
            items.Add(new Item(Level.Ok, "Background recording", "Off"));
    }

    private static void Hags(List<Item> items)
    {
        var v = Reg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode");
        string state = v is int i ? (i == 2 ? "On" : "Off") : "Default";
        items.Add(new Item(Level.Info, "Hardware-accelerated GPU scheduling: " + state,
            "Neither setting is always better. If the stutter stays, try the other one (Settings > System > Display > Graphics > Change default graphics settings; needs a restart) and compare the reports."));
    }

    private static void MemoryIntegrity(List<Item> items)
    {
        var v = Reg(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled");
        if (v is int i && i == 1)
            items.Add(new Item(Level.Info, "Memory integrity is on",
                "A Windows security feature that can cost a few % FPS in some games (Windows Security > Device security > Core isolation). It's a security trade-off: your call."));
    }

    private static void FreeRamAndDisk(List<Item> items)
    {
        double freeMb = SystemSampler.FreeMemoryMb();
        if (!double.IsNaN(freeMb))
            items.Add(freeMb < 6000
                ? new Item(Level.Warn, "Not much free RAM right now", $"{freeMb / 1024:0.0} GB free. Close browsers and other big programs before racing.")
                : new Item(Level.Ok, "Free RAM", $"{freeMb / 1024:0.0} GB"));

        var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
        double freePct = 100.0 * drive.AvailableFreeSpace / drive.TotalSize;
        if (freePct < 12)
            items.Add(new Item(Level.Warn, $"Drive {drive.Name} is almost full",
                $"{drive.AvailableFreeSpace / 1073741824.0:0} GB free ({freePct:0}%). A nearly full SSD gets slow, and the game's shader cache lives there."));
    }

    // ── Background programs ──

    private static void BackgroundApps(List<Item> items)
    {
        // Measure CPU per program over one second.
        var before = new Dictionary<int, (TimeSpan Cpu, string Name)>();
        foreach (var p in Process.GetProcesses())
            using (p) { try { before[p.Id] = (p.TotalProcessorTime, p.ProcessName); } catch { } }
        var sw = Stopwatch.StartNew();
        Thread.Sleep(1000);
        double elapsed = sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount;
        var cpu = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    running.Add(p.ProcessName);
                    if (p.Id is 0 or 4 || !before.TryGetValue(p.Id, out var b)) continue;
                    double pct = (p.TotalProcessorTime - b.Cpu).TotalMilliseconds / elapsed * 100;
                    cpu[p.ProcessName] = cpu.GetValueOrDefault(p.ProcessName) + pct;
                }
                catch { }
            }

        var found = new HashSet<string>();
        foreach (var (match, name, why, level) in KnownApps)
        {
            var hit = running.FirstOrDefault(r => r.Contains(match, StringComparison.OrdinalIgnoreCase));
            if (hit == null || !found.Add(name)) continue;
            double use = cpu.Where(kv => kv.Key.Contains(match, StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);
            items.Add(new Item(use >= 2 ? Level.Warn : level, $"Running: {name}", $"{why} (using {use:0.0}% CPU right now)"));
        }
        foreach (var (match, name) in BusyOnly)
        {
            double use = cpu.Where(kv => kv.Key.Equals(match, StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);
            if (use >= 3 && found.Add(name))
                items.Add(new Item(Level.Warn, $"Busy: {name}", $"Using {use:0}% CPU right now. Let it finish before racing."));
        }

        // Anything else that's busy right now (games excluded: they're supposed to be).
        string self = Process.GetCurrentProcess().ProcessName;
        var busy = cpu.Where(kv => kv.Value >= 4 && !kv.Key.Equals(self, StringComparison.OrdinalIgnoreCase)
                                   && !kv.Key.StartsWith("F1_", StringComparison.OrdinalIgnoreCase) && !kv.Key.Equals("Idle", StringComparison.OrdinalIgnoreCase)
                                   && !KnownApps.Any(k => kv.Key.Contains(k.Match, StringComparison.OrdinalIgnoreCase))
                                   && !BusyOnly.Any(k => kv.Key.Equals(k.Match, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(kv => kv.Value).Take(5).ToArray();
        if (busy.Length > 0)
            items.Add(new Item(Level.Info, "Other busy programs right now", string.Join(", ", busy.Select(kv => $"{kv.Key} {kv.Value:0}%"))));

        double own = cpu.GetValueOrDefault(self);
        items.Add(new Item(Level.Ok, "This app", $"{own:0.0}% CPU"));
    }

    private static string RunHidden(string exe, string args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            var read = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return ""; }
            return read.Result;
        }
        catch { return ""; }
    }
}
