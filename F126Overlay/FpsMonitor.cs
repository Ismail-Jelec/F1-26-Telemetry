using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace F126Overlay;

/// <summary>
/// Real frame rate from Intel PresentMon (open source, MIT). PresentMon reads the frames your GPU presents
/// through Windows event tracing, which works for any game and any GPU vendor.
/// Windows only allows that for administrators or members of the "Performance Log Users" group.
/// </summary>
public sealed class FpsMonitor : IDisposable
{
    private const string PerformanceLogUsersSid = "S-1-5-32-559";
    private const double WindowSeconds = 10;
    /// <summary>Name of the Windows event-tracing session PresentMon opens for us.</summary>
    public const string SessionName = "F126Overlay";

    public static string ToolDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "F126Overlay", "tools");
    public static string ExePath => Path.Combine(ToolDir, "PresentMon.exe");

    private readonly object _sync = new();
    /// <summary>One presented frame: when it arrived, time since the previous present, time since the
    /// previous frame that actually reached the screen (NaN if this one never did), and its swap chain.</summary>
    private readonly record struct Frame(long Tick, double PresentMs, double DisplayMs, string SwapChain, string PresentMode);

    /// <summary>One frame as PresentMon reported it, for the stutter recorder.</summary>
    public readonly record struct FrameSample(long Tick, double PresentMs, double DisplayMs, double GpuBusyMs, double CpuBusyMs, string PresentMode, string SwapChain);

    /// <summary>Raised on PresentMon's reader thread for every frame of every app (keep handlers quick).</summary>
    public event Action<string, FrameSample>? FrameArrived;

    private readonly Dictionary<string, Queue<Frame>> _frames = new(StringComparer.OrdinalIgnoreCase);
    // Stats are recalculated at most 5 times a second; overlays ask far more often than that.
    private readonly Dictionary<(string App, bool Displayed), (long At, FpsStats? Stats)> _cache = [];
    private const int CacheMs = 200;
    private Process? _process;
    private string? _lastError;

    public bool IsRunning => _process is { HasExited: false };
    public string? LastError { get { lock (_sync) return _lastError; } }

    public static bool IsDownloaded => File.Exists(ExePath);

    /// <summary>True when Windows lets PresentMon read frame events (admin, or in Performance Log Users).</summary>
    public static bool HasPermission
    {
        get
        {
            try
            {
                var principal = new WindowsPrincipal(WindowsIdentity.GetCurrent());
                return principal.IsInRole(WindowsBuiltInRole.Administrator)
                    || principal.IsInRole(new SecurityIdentifier(PerformanceLogUsersSid));
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// Adds the current user to "Performance Log Users" (shows a Windows admin prompt).
    /// Takes effect after signing out and in again.
    /// </summary>
    public static bool GrantPermission(out string? error)
    {
        error = null;
        try
        {
            string sid = WindowsIdentity.GetCurrent().User!.Value;
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -WindowStyle Hidden -Command \"Add-LocalGroupMember -SID '{PerformanceLogUsersSid}' -Member '{sid}' -ErrorAction SilentlyContinue\"")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var p = Process.Start(psi);
            p?.WaitForExit(30_000);
            return p?.ExitCode == 0;
        }
        catch (Exception ex)
        {
            error = ex.Message; // e.g. the admin prompt was cancelled
            return false;
        }
    }

    /// <summary>Downloads the PresentMon console app from its GitHub releases.</summary>
    public static async Task<string?> DownloadAsync()
    {
        try
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("F126Overlay");
            var json = await http.GetStringAsync("https://api.github.com/repos/GameTechDev/PresentMon/releases?per_page=30");
            using var doc = JsonDocument.Parse(json);

            string? url = null;
            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (release.GetProperty("prerelease").GetBoolean()) continue;
                foreach (var asset in release.GetProperty("assets").EnumerateArray())
                {
                    string name = asset.GetProperty("name").GetString() ?? "";
                    // The console app is "PresentMon-<version>-x64.exe" (not the capture app installer).
                    if (name.StartsWith("PresentMon-", StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith("-x64.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        url = asset.GetProperty("browser_download_url").GetString();
                        break;
                    }
                }
                if (url != null) break;
            }
            if (url == null) return "Couldn't find the PresentMon console app in its GitHub releases.";

            Directory.CreateDirectory(ToolDir);
            var bytes = await http.GetByteArrayAsync(url);
            await File.WriteAllBytesAsync(ExePath, bytes);
            return null;
        }
        catch (Exception ex)
        {
            return $"Download failed: {ex.Message}";
        }
    }

    public string? Start()
    {
        if (IsRunning) return null;
        if (!IsDownloaded) return "PresentMon isn't downloaded yet.";
        try
        {
            var psi = new ProcessStartInfo(ExePath, $"--output_stdout --stop_existing_session --session_name {SessionName}")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.Start();
            // If this app dies or is force-closed, Windows kills PresentMon with it.
            ChildProcessJob.Add(p);
            // The game always wins the CPU over the frame counter.
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* exited already */ }
            _process = p;
            lock (_sync) { _lastError = null; _cache.Clear(); }

            _ = Task.Run(() => ReadOutput(p));
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) lock (_sync) _lastError = e.Data.Trim(); };
            p.BeginErrorReadLine();
            return null;
        }
        catch (Exception ex)
        {
            return $"Couldn't start PresentMon: {ex.Message}";
        }
    }

    /// <summary>
    /// Stops PresentMon AND its event-tracing session. Killing PresentMon alone leaves the session running
    /// inside Windows (it keeps tracing every frame of every app until you reboot), which costs the game frame time.
    /// </summary>
    public void Stop()
    {
        var p = _process;
        _process = null;
        if (p != null)
        {
            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(2000); } } catch { /* already gone */ }
            p.Dispose();
            StopTraceSession();
        }
        lock (_sync) { _frames.Clear(); _cache.Clear(); }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Clean up after an earlier run that was force-closed (crash, installer, Task Manager):
    /// stray PresentMon processes of ours and the tracing session they left behind.
    /// </summary>
    public static void CleanUpLeftovers()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("PresentMon"))
                using (p)
                {
                    try
                    {
                        if (string.Equals(p.MainModule?.FileName, ExePath, StringComparison.OrdinalIgnoreCase))
                        { p.Kill(); p.WaitForExit(2000); }
                    }
                    catch { /* not ours or no access */ }
                }
        }
        catch { /* ignore */ }
        if (IsDownloaded && HasPermission) StopTraceSession();
    }

    /// <summary>Ends our tracing session in Windows ("logman stop F126Overlay -ets"). Harmless if it isn't running.</summary>
    public static void StopTraceSession()
    {
        try
        {
            var psi = new ProcessStartInfo("logman.exe", $"stop {SessionName} -ets")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { /* logman missing or no permission */ }
    }

    private void ReadOutput(Process p)
    {
        int appCol = -1, presentCol = -1, displayCol = -1, swapCol = -1, modeCol = -1, gpuCol = -1, cpuCol = -1;
        string? line;
        static int Find(string[] cols, params string[] names)
        {
            foreach (var name in names)
            {
                // Some versions add units to the name, e.g. "GPUBusy(ms)".
                int i = Array.FindIndex(cols, c =>
                {
                    var t = c.Trim();
                    return t.Equals(name, StringComparison.OrdinalIgnoreCase) || t.StartsWith(name + "(", StringComparison.OrdinalIgnoreCase);
                });
                if (i >= 0) return i;
            }
            return -1;
        }
        static double Parse(string s) =>
            double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0 ? v : double.NaN;

        try
        {
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                var cols = line.Split(',');
                if (appCol < 0)
                {
                    // Header row: column names differ between PresentMon versions.
                    appCol = Find(cols, "Application");
                    presentCol = Find(cols, "MsBetweenPresents", "FrameTime", "MsBetweenAppStart", "MsBetweenSimulationStart");
                    displayCol = Find(cols, "MsBetweenDisplayChange", "DisplayedTime");
                    swapCol = Find(cols, "SwapChainAddress");
                    modeCol = Find(cols, "PresentMode");
                    gpuCol = Find(cols, "GPUBusy", "MsGPUActive", "msGPUActive", "GPUTime");
                    cpuCol = Find(cols, "CPUBusy");
                    if (appCol < 0 || (presentCol < 0 && displayCol < 0))
                    {
                        // Not the header (e.g. a status message): keep it as the last error and keep looking.
                        lock (_sync) _lastError = line.Trim();
                        appCol = -1;
                    }
                    continue;
                }
                int need = Math.Max(appCol, Math.Max(presentCol, Math.Max(displayCol, swapCol)));
                if (cols.Length <= need) continue;

                double present = presentCol >= 0 ? Parse(cols[presentCol]) : double.NaN;
                double display = displayCol >= 0 ? Parse(cols[displayCol]) : double.NaN;
                if (double.IsNaN(present) && double.IsNaN(display)) continue;
                string swap = swapCol >= 0 ? cols[swapCol] : "";
                string mode = modeCol >= 0 && modeCol < cols.Length ? cols[modeCol] : "";
                double gpu = gpuCol >= 0 && gpuCol < cols.Length ? Parse(cols[gpuCol]) : double.NaN;
                double cpu = cpuCol >= 0 && cpuCol < cols.Length ? Parse(cols[cpuCol]) : double.NaN;

                long now = Environment.TickCount64;
                lock (_sync)
                {
                    if (!_frames.TryGetValue(cols[appCol], out var q)) _frames[cols[appCol]] = q = new Queue<Frame>();
                    q.Enqueue(new Frame(now, present, display, swap, mode));
                    while (q.Count > 0 && now - q.Peek().Tick > WindowSeconds * 1000) q.Dequeue();
                    if (_frames.Count > 64) // apps that stopped presenting: drop them
                        foreach (var key in _frames.Where(kv => kv.Value.Count == 0 || now - kv.Value.Last().Tick > WindowSeconds * 1000).Select(kv => kv.Key).ToList())
                            _frames.Remove(key);
                }
                FrameArrived?.Invoke(cols[appCol], new FrameSample(now, present, display, gpu, cpu, mode, swap));
            }
        }
        catch { /* process ended */ }
    }

    /// <summary>Adds made-up frames (for screenshots / previews without a game running).</summary>
    public void AddFakeFrames(string app, IEnumerable<double> frameMs)
    {
        long now = Environment.TickCount64;
        var list = frameMs.ToList();
        lock (_sync)
        {
            if (!_frames.TryGetValue(app, out var q)) _frames[app] = q = new Queue<Frame>();
            long t = now - (long)list.Sum();
            foreach (var ms in list) { t += (long)ms; q.Enqueue(new Frame(Math.Min(t, now), ms, ms, "", "Hardware: Independent Flip")); }
            _cache.Clear();
        }
    }

    /// <summary>Process names (with .exe) currently presenting frames, busiest first.</summary>
    public string[] ActiveApps()
    {
        long now = Environment.TickCount64;
        lock (_sync)
            return _frames.Where(kv => kv.Value.Count > 0 && now - kv.Value.Last().Tick < 2000)
                .OrderByDescending(kv => kv.Value.Count).Select(kv => kv.Key).ToArray();
    }

    /// <summary>Live readings for one app (its busiest swap chain only, so a second UI/launcher chain can't skew it).</summary>
    public sealed record FpsStats(
        double DisplayedFps, double RenderedFps, double Low1, double FrameMs, double[] Recent,
        bool HasDisplayData, string PresentMode, int SwapChains);

    /// <summary>
    /// Displayed FPS = frames that reached the screen; rendered FPS = frames the game presented.
    /// 1% low and the frame-time graph follow <paramref name="displayed"/> (true) or rendered (false).
    /// </summary>
    public FpsStats? Stats(string app, bool displayed = true)
    {
        long now = Environment.TickCount64;
        lock (_sync)
        {
            if (_cache.TryGetValue((app, displayed), out var hit) && now - hit.At < CacheMs) return hit.Stats;
            var result = Compute(app, displayed, now);
            if (_cache.Count > 32) _cache.Clear();
            _cache[(app, displayed)] = (now, result);
            return result;
        }
    }

    private FpsStats? Compute(string app, bool displayed, long now)
    {
        {
            if (!_frames.TryGetValue(app, out var q) || q.Count == 0 || now - q.Last().Tick > 2000) return null;
            var groups = q.Where(f => now - f.Tick <= 2000).GroupBy(f => f.SwapChain).ToArray();
            if (groups.Length == 0) return null;
            var mainChain = groups.OrderByDescending(g => g.Count()).First().Key;
            var main = q.Where(f => f.SwapChain == mainChain).ToArray();

            static double Fps(IEnumerable<double> ms) { var a = ms.Where(m => !double.IsNaN(m)).ToArray(); return a.Length > 0 ? 1000.0 / a.Average() : double.NaN; }
            var lastSecond = main.Where(f => now - f.Tick <= 1000).ToArray();
            double rendered = Fps(lastSecond.Select(f => f.PresentMs));
            bool hasDisplay = lastSecond.Any(f => !double.IsNaN(f.DisplayMs));
            double shown = hasDisplay ? Fps(lastSecond.Select(f => f.DisplayMs)) : rendered;
            if (double.IsNaN(rendered)) rendered = shown;
            if (double.IsNaN(shown)) return null;

            bool useDisplay = displayed && hasDisplay;
            var times = main.Select(f => useDisplay ? f.DisplayMs : f.PresentMs).Where(m => !double.IsNaN(m)).ToArray();
            if (times.Length == 0) return null;
            var sorted = times.OrderByDescending(m => m).ToArray();
            double low = 1000.0 / sorted.Take(Math.Max(1, sorted.Length / 100)).Average();
            double avgMs = 1000.0 / (useDisplay ? shown : rendered);
            var recent = times.Skip(Math.Max(0, times.Length - 240)).ToArray();
            string mode = lastSecond.GroupBy(f => f.PresentMode).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? "";
            return new FpsStats(shown, rendered, low, avgMs, recent, hasDisplay, mode, groups.Length);
        }
    }

    // Which app to show in "auto" mode: whatever has focus (the overlays never take focus).
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    public static string? ForegroundExe()
    {
        try
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
            if (pid == 0) return null;
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName + ".exe";
        }
        catch { return null; }
    }
}
