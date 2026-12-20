using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using F126Telemetry;

namespace F126Overlay;

/// <summary>What most likely caused one stutter.</summary>
public enum StutterCause { GpuLoad, GameCpu, BackgroundApp, DisplayModeSwitch, LateOnScreen, LowMemory, Waiting }

/// <summary>One stutter: a frame (or a burst of frames within 0.3 s) that took far longer than normal.</summary>
public sealed record StutterEvent(
    DateTime Time, double FrameMs, double NormalMs, int Frames, StutterCause Cause, string Detail,
    string Track, string Session, int Lap, float LapDistance, string Weather, bool InSession, string PresentMode);

/// <summary>
/// Samples the whole PC once a second (total CPU, free memory, which programs are busy), on a low-priority thread,
/// so a stutter can be matched with what else was going on.
/// </summary>
public sealed class SystemSampler : IDisposable
{
    public sealed record Sample(long Tick, double CpuPercent, double FreeMemoryMb, (string Name, double CpuPercent)[] Busiest);

    [StructLayout(LayoutKind.Sequential)] private struct FILETIME { public uint Low, High; public ulong Value => ((ulong)High << 32) | Low; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    public static double FreeMemoryMb()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? m.ullAvailPhys / 1048576.0 : double.NaN;
    }

    private readonly object _sync = new();
    private Sample? _latest;
    private Thread? _thread;
    private volatile bool _stop;

    public Sample? Latest { get { lock (_sync) return _latest; } }

    public void Start()
    {
        if (_thread != null) return;
        _stop = false;
        _thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "System sampler" };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(1500);
        _thread = null;
    }

    public void Dispose() => Stop();

    private void Loop()
    {
        GetSystemTimes(out var i0, out var k0, out var u0);
        var cpu0 = new Dictionary<int, (TimeSpan Cpu, string Name)>();
        long t0 = Environment.TickCount64;
        int self = Environment.ProcessId;
        int round = 0;
        while (!_stop)
        {
            Thread.Sleep(1000);
            if (_stop) break;
            long now = Environment.TickCount64;

            GetSystemTimes(out var i1, out var k1, out var u1);
            double busy = (k1.Value - k0.Value) + (u1.Value - u0.Value);
            double idle = i1.Value - i0.Value;
            double cpu = busy > 0 ? Math.Clamp((busy - idle) / busy * 100, 0, 100) : 0;
            i0 = i1; k0 = k1; u0 = u1;

            // Per-program CPU every 2 seconds (listing every process costs a little, so not every second).
            (string, double)[]? busiest = null;
            if (round++ % 2 == 0)
            {
                var cpu1 = new Dictionary<int, (TimeSpan Cpu, string Name)>();
                double elapsedMs = Math.Max(1, now - t0) * Environment.ProcessorCount;
                var list = new List<(string, double)>();
                foreach (var p in Process.GetProcesses())
                {
                    using (p)
                    {
                        if (p.Id == 0 || p.Id == 4) continue; // idle, System
                        try
                        {
                            var t = p.TotalProcessorTime;
                            string name = p.Id == self ? "F126Overlay (this app)" : p.ProcessName;
                            cpu1[p.Id] = (t, name);
                            if (cpu0.TryGetValue(p.Id, out var before))
                            {
                                double pct = (t - before.Cpu).TotalMilliseconds / elapsedMs * 100;
                                if (pct >= 1) list.Add((name, pct));
                            }
                        }
                        catch { /* protected process */ }
                    }
                }
                cpu0 = cpu1;
                t0 = now;
                busiest = list.OrderByDescending(x => x.Item2).Take(6).ToArray();
            }

            lock (_sync)
                _latest = new Sample(now, cpu, FreeMemoryMb(), busiest ?? _latest?.Busiest ?? []);
        }
    }
}

/// <summary>
/// Watches the game's frames (from PresentMon) and records every stutter with its most likely cause and
/// what was happening in the game at that moment. Everything here is cheap: a few numbers per frame.
/// </summary>
public sealed class StutterRecorder : IDisposable
{
    private readonly FpsMonitor _monitor;
    private readonly TelemetryHub _hub;
    private readonly SystemSampler _sampler = new();
    private readonly object _sync = new();
    private bool _running;

    // Set from the UI thread.
    public volatile string? Target;      // e.g. F1_25.exe
    public volatile bool GameFocused = true;

    // Normal frame time: median of the last 240 frames, refreshed every 30 frames.
    private readonly double[] _ring = new double[240];
    private int _ringCount, _ringHead, _sinceMedian;
    private double _median = double.NaN;

    // Main swap chain of the game (a launcher/overlay chain inside the same process is ignored).
    private string _mainChain = "";
    private readonly Dictionary<string, int> _chainCounts = [];
    private long _chainWindowStart;

    private string _lastMode = "";
    private long _modeChangedAt = -1_000_000; // "long ago" (long.MinValue overflowed in the subtraction)
    private readonly List<(DateTime Time, string From, string To)> _modeChanges = [];
    private readonly Dictionary<string, long> _modeFrames = [];

    // Interval between frames reaching the screen (= the refresh rate when FPS is above it).
    private readonly double[] _displayRing = new double[240];
    private int _displayCount, _displayHead;
    private double _displayMedian = double.NaN;

    // Burst merging: frames within 300 ms of each other count as one stutter.
    private StutterEvent? _open;
    private long _openTick;

    private readonly List<StutterEvent> _events = [];
    private const int MaxEvents = 5000;

    // Totals.
    private readonly int[] _histogram = new int[2001]; // frame time in 0.1 ms steps, up to 200 ms
    private long _frames, _framesOutOfFocus;
    private double _totalMs;
    private long _secondStart;
    private bool _secondHadStutter, _secondInSession;
    private int _secondsTotal, _secondsSmooth;
    private readonly Dictionary<string, (int Seconds, int Stutters)> _perTrack = [];
    private DateTime? _startedAt;
    private int _version;

    public StutterRecorder(FpsMonitor monitor, TelemetryHub hub)
    {
        _monitor = monitor;
        _hub = hub;
    }

    public bool IsRunning => _running;
    public int Version { get { lock (_sync) return _version; } }
    public SystemSampler.Sample? LatestSystem => _sampler.Latest;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _sampler.Start();
        _monitor.FrameArrived += OnFrame;
        lock (_sync) _startedAt ??= DateTime.Now;
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _monitor.FrameArrived -= OnFrame;
        _sampler.Stop();
        lock (_sync) { CloseOpen(); }
    }

    public void Dispose() => Stop();

    public void Clear()
    {
        lock (_sync)
        {
            _events.Clear(); _modeChanges.Clear(); _perTrack.Clear(); _modeFrames.Clear();
            Array.Clear(_histogram);
            _frames = _framesOutOfFocus = 0; _totalMs = 0;
            _secondsTotal = _secondsSmooth = 0;
            _open = null;
            _startedAt = _running ? DateTime.Now : null;
            _version++;
        }
    }

    private void OnFrame(string app, FpsMonitor.FrameSample f)
    {
        try
        {
            string? target = Target;
            if (target == null || !app.Equals(target, StringComparison.OrdinalIgnoreCase)) return;
            lock (_sync) HandleFrame(f);
        }
        catch { /* never break PresentMon's reader */ }
    }

    private void HandleFrame(FpsMonitor.FrameSample f)
    {
        // Pick the busiest swap chain once a second.
        _chainCounts[f.SwapChain] = _chainCounts.GetValueOrDefault(f.SwapChain) + 1;
        if (f.Tick - _chainWindowStart >= 1000)
        {
            _mainChain = _chainCounts.OrderByDescending(kv => kv.Value).First().Key;
            _chainCounts.Clear();
            _chainWindowStart = f.Tick;
        }
        if (_mainChain.Length > 0 && f.SwapChain != _mainChain) return;

        double ms = !double.IsNaN(f.PresentMs) ? f.PresentMs : f.DisplayMs;
        if (double.IsNaN(ms) || ms <= 0 || ms > 5000) return;

        // Display mode switches (e.g. Independent Flip -> Composed) are a classic stutter source.
        if (f.PresentMode.Length > 0 && f.PresentMode != _lastMode)
        {
            if (_lastMode.Length > 0)
            {
                _modeChangedAt = f.Tick;
                if (_modeChanges.Count < 500) _modeChanges.Add((DateTime.Now, _lastMode, f.PresentMode));
                _version++;
            }
            _lastMode = f.PresentMode;
        }

        // Alt-tabbed: the game slows down on purpose, so don't judge those frames.
        if (!GameFocused) { _framesOutOfFocus++; return; }

        bool inSession;
        lock (_hub.Sync) inSession = (DateTime.UtcNow - _hub.LastPacketUtc).TotalSeconds < 1.5;

        // One-second windows: how much of the time was smooth.
        if (f.Tick - _secondStart >= 1000)
        {
            if (_secondStart != 0)
            {
                _secondsTotal++;
                if (!_secondHadStutter) _secondsSmooth++;
                if (_secondInSession)
                {
                    string track = CurrentTrack();
                    var pt = _perTrack.GetValueOrDefault(track);
                    _perTrack[track] = (pt.Seconds + 1, pt.Stutters);
                }
            }
            _secondStart = f.Tick;
            _secondHadStutter = false;
            _secondInSession = inSession;
        }

        _frames++;
        _totalMs += ms;
        _histogram[Math.Min(_histogram.Length - 1, (int)(ms * 10))]++;
        if (inSession && f.PresentMode.Length > 0) _modeFrames[f.PresentMode] = _modeFrames.GetValueOrDefault(f.PresentMode) + 1;
        if (!double.IsNaN(f.DisplayMs) && f.DisplayMs > 0 && f.DisplayMs < 1000)
        {
            _displayRing[_displayHead] = f.DisplayMs;
            _displayHead = (_displayHead + 1) % _displayRing.Length;
            if (_displayCount < _displayRing.Length) _displayCount++;
        }

        // Median of recent frames = "normal" for this moment.
        _ring[_ringHead] = ms;
        _ringHead = (_ringHead + 1) % _ring.Length;
        if (_ringCount < _ring.Length) _ringCount++;
        if (++_sinceMedian >= 30 || double.IsNaN(_median))
        {
            _sinceMedian = 0;
            var copy = _ring.Take(_ringCount).ToArray();
            Array.Sort(copy);
            _median = copy[copy.Length / 2];
            if (_displayCount >= 30)
            {
                var d = _displayRing.Take(_displayCount).ToArray();
                Array.Sort(d);
                _displayMedian = d[d.Length / 2];
            }
        }
        if (_ringCount < 60) return; // need a baseline first

        // "Normal" is what you can see: never shorter than one screen refresh. (At 330 fps on a 165 Hz screen,
        // frames of 6-12 ms are the screen's rhythm, not stutters.)
        double normal = !double.IsNaN(_displayMedian) ? Math.Max(_median, _displayMedian) : _median;
        double threshold = Math.Max(12, Math.Max(normal * 2.0, normal + 6));
        bool lateOnScreen = !double.IsNaN(f.DisplayMs) && f.DisplayMs > Math.Max(threshold, 2.5 * _median) && ms < threshold;
        if (ms < threshold && !lateOnScreen)
        {
            if (_open != null && f.Tick - _openTick > 300) CloseOpen();
            return;
        }

        double worst = lateOnScreen ? f.DisplayMs : ms;
        _secondHadStutter = true;

        if (_open != null && f.Tick - _openTick <= 300)
        {
            // Part of the same burst: keep the worst frame's verdict.
            if (worst > _open.FrameMs) _open = Classify(f, worst, lateOnScreen, inSession) with { Frames = _open.Frames + 1 };
            else _open = _open with { Frames = _open.Frames + 1 };
            _openTick = f.Tick;
            return;
        }
        CloseOpen();
        _open = Classify(f, worst, lateOnScreen, inSession);
        _openTick = f.Tick;
    }

    private void CloseOpen()
    {
        if (_open == null) return;
        if (_events.Count >= MaxEvents) _events.RemoveAt(0);
        _events.Add(_open);
        if (_open.InSession)
        {
            var pt = _perTrack.GetValueOrDefault(_open.Track);
            _perTrack[_open.Track] = (pt.Seconds, pt.Stutters + 1);
        }
        _open = null;
        _version++;
    }

    private string CurrentTrack()
    {
        lock (_hub.Sync) return _hub.Session is { } s ? Names.Track(s.TrackId) : "Unknown track";
    }

    private StutterEvent Classify(FpsMonitor.FrameSample f, double worstMs, bool lateOnScreen, bool inSession)
    {
        var sys = _sampler.Latest;
        string target = Target ?? "";
        string targetName = Path.GetFileNameWithoutExtension(target);

        // Another program clearly busy at the time? (Not the game, not Windows' own compositor.)
        var others = (sys?.Busiest ?? [])
            .Where(b => !b.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var hog = others.FirstOrDefault(b => b.CpuPercent >= 8 && !b.Name.Equals("dwm", StringComparison.OrdinalIgnoreCase));

        StutterCause cause;
        string detail;
        if (f.Tick - _modeChangedAt < 1000)
        { cause = StutterCause.DisplayModeSwitch; detail = $"display mode changed to {Short(f.PresentMode)}"; }
        else if (lateOnScreen)
        { cause = StutterCause.LateOnScreen; detail = $"frame ready in {f.PresentMs:0.0} ms but shown after {f.DisplayMs:0.0} ms"; }
        else if (!double.IsNaN(f.GpuBusyMs) && f.GpuBusyMs >= 0.75 * worstMs)
        { cause = StutterCause.GpuLoad; detail = $"GPU busy {f.GpuBusyMs:0.0} ms"; }
        else if (hog.Name != null)
        { cause = StutterCause.BackgroundApp; detail = $"{hog.Name} used {hog.CpuPercent:0}% CPU"; }
        else if (sys != null && sys.CpuPercent >= 90)
        { cause = StutterCause.BackgroundApp; detail = $"CPU at {sys.CpuPercent:0}% overall"; }
        else if (!double.IsNaN(f.CpuBusyMs) && f.CpuBusyMs >= 0.75 * worstMs)
        { cause = StutterCause.GameCpu; detail = $"game CPU work {f.CpuBusyMs:0.0} ms"; }
        else if (sys != null && sys.FreeMemoryMb < 1500)
        { cause = StutterCause.LowMemory; detail = $"only {sys.FreeMemoryMb / 1024:0.0} GB RAM free"; }
        else
        {
            cause = StutterCause.Waiting;
            detail = !double.IsNaN(f.GpuBusyMs) ? $"GPU busy only {f.GpuBusyMs:0.0} ms" : "no CPU/GPU split from PresentMon";
        }
        if (sys != null && cause != StutterCause.BackgroundApp) detail += $", CPU {sys.CpuPercent:0}%";

        string track = "", session = "", weather = "";
        int lap = 0; float dist = -1;
        lock (_hub.Sync)
        {
            if (_hub.Session is { } s) { track = Names.Track(s.TrackId); session = Names.Session(s.SessionType); weather = Names.Weather(s.Weather); }
            if (_hub.Lap is { } l) { lap = l.CurrentLapNum; dist = l.LapDistance; }
        }
        double normalMs = !double.IsNaN(_displayMedian) ? Math.Max(_median, _displayMedian) : _median;
        return new StutterEvent(DateTime.Now, worstMs, normalMs, 1, cause, detail, track, session, lap, dist, weather, inSession, f.PresentMode);
    }

    private static string Short(string mode) => mode.Replace("Hardware: ", "").Replace("Composed: ", "Composed ");

    // ───────────────────────────── reading results ─────────────────────────────

    public sealed record Summary(
        TimeSpan Recorded, double AvgFps, double Low1Fps, double SmoothPercent, int Stutters, int BigStutters,
        (StutterCause Cause, int Count)[] Causes, StutterEvent[] Recent, int ModeSwitches, string[] Findings);

    public Summary GetSummary()
    {
        lock (_sync)
        {
            var inGame = _events.Where(e => e.InSession).ToArray();
            var causes = inGame.GroupBy(e => e.Cause).Select(g => (g.Key, g.Count())).OrderByDescending(x => x.Item2).ToArray();
            return new Summary(
                _startedAt is { } t ? DateTime.Now - t : TimeSpan.Zero,
                _frames > 0 ? 1000.0 * _frames / _totalMs : 0,
                Low1(),
                _secondsTotal > 0 ? 100.0 * _secondsSmooth / _secondsTotal : 100,
                inGame.Length, inGame.Count(e => e.FrameMs >= 33),
                causes, _events.TakeLast(12).Reverse().ToArray(), _modeChanges.Count, Findings());
        }
    }

    /// <summary>Whole-session problems that matter more than single stutters (call inside the lock).</summary>
    private string[] Findings()
    {
        var list = new List<string>();
        long modeTotal = _modeFrames.Values.Sum();
        if (modeTotal > 500)
        {
            long composed = _modeFrames.Where(kv => kv.Key.Contains("Composed", StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);
            double share = 100.0 * composed / modeTotal;
            if (share >= 20)
                list.Add($"The game ran in \"Composed\" mode {share:0}% of the time instead of \"Independent Flip\". Windows mixes every frame with the other windows " +
                         "before showing it: uneven frame pacing and extra delay. Usually caused by a window or overlay on top of the game " +
                         "(this app's overlays, Discord/Steam/Adrenalin/Xbox overlays, OBS), or the game not being truly fullscreen. " +
                         "Test: hide all overlays with your wheel button and watch Present mode on the FPS counter page.");
        }
        if (_frames > 500 && !double.IsNaN(_displayMedian) && _displayMedian > 0)
        {
            double avgFps = 1000.0 * _frames / _totalMs;
            double screenHz = 1000.0 / _displayMedian;
            if (avgFps > screenHz * 1.2)
                list.Add($"FPS isn't capped: the game renders about {avgFps:0} fps but the screen only shows about {screenHz:0}. " +
                         $"The extra frames are thrown away, frame pacing gets uneven and FreeSync can't work. Cap it a few fps under your refresh rate " +
                         "(162 for 165 Hz) in the game, or with Radeon Chill / Frame Rate Target Control in Adrenalin.");
        }
        return list.ToArray();
    }

    private double Low1()
    {
        if (_frames == 0) return 0;
        // Average of the slowest 1% of frames.
        long want = Math.Max(1, _frames / 100), taken = 0;
        double sum = 0;
        for (int i = _histogram.Length - 1; i >= 0 && taken < want; i--)
        {
            long n = Math.Min(_histogram[i], want - taken);
            sum += n * (i / 10.0 + 0.05);
            taken += n;
        }
        return taken > 0 ? 1000.0 / (sum / taken) : 0;
    }

    public static string Explain(StutterCause c) => c switch
    {
        StutterCause.GpuLoad => "The graphics card needed too long for that frame. Typical in rain/spray, at the start with all cars close together, or with heavy effects.",
        StutterCause.GameCpu => "The game's own CPU work took too long (AI cars, physics, loading the next part of the track, building shaders).",
        StutterCause.BackgroundApp => "Another program was using a lot of CPU at that moment.",
        StutterCause.DisplayModeSwitch => "Windows changed how it shows the game (e.g. from Independent Flip to Composed). Something popped up over the game: a notification, the volume pop-up, an overlay (Discord, Steam, Xbox Game Bar, Adrenalin) or another window.",
        StutterCause.LateOnScreen => "The frame was ready in time but reached the screen late: a sync or compositing problem, not a performance one.",
        StutterCause.LowMemory => "Windows was nearly out of free RAM, so it had to move data around.",
        StutterCause.Waiting => "Neither the CPU nor the GPU was busy: the game was waiting on something else, usually loading data from the SSD, or a driver/Windows hiccup.",
        _ => "",
    };

    public static string Fix(StutterCause c) => c switch
    {
        StutterCause.GpuLoad => "Lower Weather Effects, Particles, Shadows and Crowd first, or use FSR Performance. If it only happens in rain, that's the setting to drop.",
        StutterCause.GameCpu => "Lower Crowd, Ground Cover, Mirrors and Car/Helmet detail. Stutters that only happen on the first lap of a new track are shaders being built: they go away by lap 2. After a GPU driver update, the first session on each track stutters once.",
        StutterCause.BackgroundApp => "Close the programs listed below while racing, or set them to pause during games.",
        StutterCause.DisplayModeSwitch => "Turn on Do Not Disturb in Windows while racing, turn off overlays you don't use (Discord, Xbox Game Bar, Steam, Adrenalin metrics), and keep other windows off the game screen.",
        StutterCause.LateOnScreen => "Check: FreeSync on (in Adrenalin AND on the monitor), V-Sync off in game, FPS cap 162, game in borderless/fullscreen on the 165 Hz screen. Avoid playing video on the second screen.",
        StutterCause.LowMemory => "Close browsers and other big programs before racing.",
        StutterCause.Waiting => "If it happens at the same corner every lap, it's the game streaming that part of the track: nothing on your PC to fix, lower Ground Cover/Crowd can help. Otherwise update the AMD chipset and GPU drivers.",
        _ => "",
    };

    public static string Name(StutterCause c) => c switch
    {
        StutterCause.GpuLoad => "Graphics card overloaded",
        StutterCause.GameCpu => "Game CPU spike",
        StutterCause.BackgroundApp => "Background program",
        StutterCause.DisplayModeSwitch => "Display mode switch",
        StutterCause.LateOnScreen => "Late on screen (sync)",
        StutterCause.LowMemory => "Low memory",
        StutterCause.Waiting => "Waiting (loading / driver)",
        _ => c.ToString(),
    };

    /// <summary>Full plain-text report, to read or paste to someone (or Claude) for help.</summary>
    public string BuildReport(IReadOnlyList<PcCheck.Item>? pcCheck)
    {
        var sb = new StringBuilder();
        var sum = GetSummary();
        StutterEvent[] all;
        (DateTime, string, string)[] modes;
        (string Track, int Seconds, int Stutters)[] tracks;
        lock (_sync)
        {
            all = _events.ToArray();
            modes = _modeChanges.ToArray();
            tracks = _perTrack.Select(kv => (kv.Key, kv.Value.Seconds, kv.Value.Stutters)).OrderByDescending(t => t.Seconds).ToArray();
        }
        var inGame = all.Where(e => e.InSession).ToArray();

        sb.AppendLine("F1 26 Overlay Studio - smoothness report");
        sb.AppendLine($"Made {DateTime.Now:yyyy-MM-dd HH:mm}, recorded {sum.Recorded:h\\:mm\\:ss}, game {Target ?? "?"}");
        sb.AppendLine();
        sb.AppendLine($"Average {sum.AvgFps:0} fps, 1% low {sum.Low1Fps:0} fps, smooth {sum.SmoothPercent:0}% of the time");
        double minutes = Math.Max(1.0 / 60, tracks.Sum(t => t.Seconds) / 60.0);
        sb.AppendLine($"Stutters while driving: {inGame.Length} ({inGame.Length / minutes:0.0} per minute), {sum.BigStutters} big ones (33 ms or more)");
        sb.AppendLine($"Stutters in menus/loading (ignored): {all.Length - inGame.Length}");
        sb.AppendLine($"Display mode switches: {modes.Length}");
        sb.AppendLine();

        if (sum.Findings.Length > 0)
        {
            sb.AppendLine("BIGGEST PROBLEMS:");
            foreach (var f in sum.Findings) sb.AppendLine("  * " + f);
            sb.AppendLine();
        }
        lock (_sync)
        {
            long total = _modeFrames.Values.Sum();
            if (total > 0)
                sb.AppendLine("Display mode while driving: " + string.Join(", ",
                    _modeFrames.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {100.0 * kv.Value / total:0}%")));
        }
        sb.AppendLine();

        if (inGame.Length > 0)
        {
            var top = sum.Causes[0];
            sb.AppendLine($"MOST LIKELY CAUSE: {Name(top.Cause)} ({100.0 * top.Count / inGame.Length:0}% of stutters)");
            sb.AppendLine($"  {Explain(top.Cause)}");
            sb.AppendLine($"  Fix: {Fix(top.Cause)}");
            sb.AppendLine();
            sb.AppendLine("All causes:");
            foreach (var (c, n) in sum.Causes)
                sb.AppendLine($"  {Name(c),-28} {n,5}  ({100.0 * n / inGame.Length:0}%)");
            sb.AppendLine();

            var hogs = inGame.Where(e => e.Cause == StutterCause.BackgroundApp)
                .Select(e => e.Detail.Split(" used ")[0]).GroupBy(n => n).OrderByDescending(g => g.Count()).Take(6).ToArray();
            if (hogs.Length > 0)
            {
                sb.AppendLine("Programs busy during stutters:");
                foreach (var g in hogs) sb.AppendLine($"  {g.Key,-28} {g.Count(),5}x");
                sb.AppendLine();
            }

            // Same spot on several different laps = the game streaming that part of the track.
            var spots = inGame.Where(e => e.LapDistance >= 0 && e.Lap > 0)
                .GroupBy(e => (e.Track, Bin: (int)(e.LapDistance / 100)))
                .Select(g => (g.Key.Track, g.Key.Bin, Laps: g.Select(e => e.Lap).Distinct().Count(), Count: g.Count()))
                .Where(x => x.Laps >= 3).OrderByDescending(x => x.Laps).Take(8).ToArray();
            if (spots.Length > 0)
            {
                sb.AppendLine("Same spot on several laps (the game itself, at that part of the track):");
                foreach (var s in spots) sb.AppendLine($"  {s.Track}: {s.Bin * 100}-{s.Bin * 100 + 100} m into the lap, on {s.Laps} different laps");
                sb.AppendLine();
            }

            // First lap vs later laps: shader building.
            var byLap = inGame.Where(e => e.Lap > 0).GroupBy(e => e.Lap <= 1).ToDictionary(g => g.Key, g => g.Count());
            if (byLap.TryGetValue(true, out int first) && first > 0)
                sb.AppendLine($"Stutters on lap 1: {first}, on later laps: {byLap.GetValueOrDefault(false)}");

            var rain = inGame.Count(e => e.Weather.Contains("rain", StringComparison.OrdinalIgnoreCase) || e.Weather.Contains("storm", StringComparison.OrdinalIgnoreCase));
            if (rain > 0) sb.AppendLine($"Stutters in rain: {rain} of {inGame.Length}");
            sb.AppendLine();
        }
        else sb.AppendLine("No stutters recorded while driving yet.\n");

        if (tracks.Length > 0)
        {
            sb.AppendLine("Per track:");
            foreach (var t in tracks)
                sb.AppendLine($"  {t.Track,-22} {t.Seconds / 60.0,6:0.0} min  {t.Stutters,5} stutters  ({(t.Seconds > 0 ? t.Stutters / (t.Seconds / 60.0) : 0):0.0}/min)");
            sb.AppendLine();
        }

        if (modes.Length > 0)
        {
            sb.AppendLine("Display mode switches (last 10):");
            foreach (var m in modes.TakeLast(10)) sb.AppendLine($"  {m.Item1:HH:mm:ss}  {m.Item2} -> {m.Item3}");
            sb.AppendLine();
        }

        if (inGame.Length > 0)
        {
            sb.AppendLine("Last 30 stutters while driving:");
            foreach (var e in inGame.TakeLast(30).Reverse()) sb.AppendLine("  " + Line(e));
            sb.AppendLine();
        }

        if (pcCheck is { Count: > 0 })
        {
            sb.AppendLine("PC check:");
            foreach (var i in pcCheck) sb.AppendLine($"  [{(i.Level == PcCheck.Level.Ok ? "ok" : i.Level == PcCheck.Level.Warn ? "!!" : "i ")}] {i.Title}: {i.Detail}");
        }
        return sb.ToString();
    }

    public static string Line(StutterEvent e)
    {
        string where = e.InSession
            ? $"{e.Track} lap {e.Lap}{(e.LapDistance >= 0 ? $" @{e.LapDistance:0}m" : "")}"
            : "menu/loading";
        return $"{e.Time:HH:mm:ss}  {e.FrameMs,5:0} ms (normal {e.NormalMs:0.0}){(e.Frames > 1 ? $" x{e.Frames}" : "")}  {Name(e.Cause)}: {e.Detail}  [{where}]";
    }
}
