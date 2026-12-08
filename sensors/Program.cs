using System.Globalization;
using System.Text;
using LibreHardwareMonitor.Hardware;
using Btop4winSensors;

// btop4win-sensors: publishes LibreHardwareMonitor readings to a shared-memory block that btop4win reads unelevated.
//
//   btop4win-sensors [--interval <ms>] [--log <file>] [--for <s>] [--all]   publish until stopped or for <s> seconds;
//                                                                   --all also exports sensors the board config hides
//                                                                   (needs admin; meant for a logon task)
//   btop4win-sensors --once                             one cycle, values printed to stdout (needs admin)
//   btop4win-sensors --dump [--report]                  print the current block (no admin)
//
// Exit codes: 0 ok, 1 error, 2 block not found / stale, 3 another publisher is running.

var opts = Options.Parse(args);
// WinExe has no console of its own (so the logon task shows no window); reuse the caller's for the interactive modes.
if (opts is null || opts.Dump || opts.Once) ConsoleAttach.ToParent();
if (opts is null)
{
    Console.Error.WriteLine("usage: btop4win-sensors [--interval <ms>] [--log <file>] [--for <s>] [--all] | --once [--all] | --dump [--report]");
    return 1;
}

if (opts.Dump) return Dump(opts.Report);

if (opts.Once)
{
    using var reader = new SensorReader(opts.All);
    reader.Update();
    Console.Write(reader.Values());
    return 0;
}

return Publish(opts);

static int Publish(Options opts)
{
    using var log = new Log(opts.LogPath);
    using var single = new Mutex(true, @"Global\btop4win-sensors-publisher", out bool owner);
    if (!owner)
    {
        log.Write("another publisher is already running; exiting");
        return 3;
    }

    using var stop = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();
    using var timer = opts.ForSeconds > 0 ? new Timer(_ => stop.Set(), null, opts.ForSeconds * 1000, Timeout.Infinite) : null;

    try
    {
        using var block = SharedBlock.Create();
        using var reader = new SensorReader(opts.All);
        log.Write($"started pid={Environment.ProcessId} interval={opts.IntervalMs}ms lhm={typeof(Computer).Assembly.GetName().Version} pawnio={reader.PawnIoVersion ?? "not installed"}");

        var reportEvery = TimeSpan.FromMinutes(10);
        DateTime nextReport = DateTime.MinValue;
        int failures = 0;
        while (!stop.IsSet)
        {
            var started = DateTime.UtcNow;
            try
            {
                reader.Update();
                string? report = null;
                if (started >= nextReport) { report = reader.Report(); nextReport = started + reportEvery; }
                block.Publish(reader.Values(), report, opts.IntervalMs);
                failures = 0;
            }
            catch (Exception e)
            {
                if (failures++ < 5) log.Write("update failed: " + e);
            }
            int wait = opts.IntervalMs - (int)(DateTime.UtcNow - started).TotalMilliseconds;
            stop.Wait(Math.Max(50, wait));
        }
        log.Write("stopped");
        return 0;
    }
    catch (Exception e)
    {
        log.Write("fatal: " + e);
        return 1;
    }
}

static int Dump(bool withReport)
{
    using var block = SharedBlock.OpenRead();
    if (block is null)
    {
        Console.Error.WriteLine($"{SharedBlock.Name} not found (is the publisher running?)");
        return 2;
    }
    var snap = block.Read();
    if (snap is null)
    {
        Console.Error.WriteLine("could not read a consistent snapshot");
        return 1;
    }
    var s = snap.Value;
    var age = DateTime.UtcNow - s.UpdatedUtc;
    Console.WriteLine($"# layout v{s.Version} seq={s.Sequence} updated={s.UpdatedUtc:O} age={age.TotalMilliseconds:0}ms interval={s.IntervalMs}ms publisher={s.PublisherPid}");
    Console.Write(s.Values);
    if (withReport) { Console.WriteLine("# --- report ---"); Console.Write(s.Report); }
    return age.TotalMilliseconds > Math.Max(5000, s.IntervalMs * 5) ? 2 : 0;
}

sealed record Options(int IntervalMs, string? LogPath, bool Once, bool Dump, bool Report, int ForSeconds, bool All)
{
    public static Options? Parse(string[] a)
    {
        int interval = 1000, forSeconds = 0; string? log = null; bool once = false, dump = false, report = false, all = false;
        for (int i = 0; i < a.Length; i++)
        {
            switch (a[i])
            {
                case "--interval" when i + 1 < a.Length && int.TryParse(a[i + 1], out interval) && interval >= 100: i++; break;
                case "--log" when i + 1 < a.Length: log = a[++i]; break;
                case "--for" when i + 1 < a.Length && int.TryParse(a[i + 1], out forSeconds) && forSeconds > 0: i++; break;
                case "--once": once = true; break;
                case "--dump": dump = true; break;
                case "--report": report = true; break;
                case "--all": all = true; break;
                default: return null;
            }
        }
        return new Options(interval, log, once, dump, report, forSeconds, all);
    }
}

sealed class SensorReader : IDisposable
{
    private readonly bool _includeHidden;

    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMotherboardEnabled = true,
        IsMemoryEnabled = true,
        IsControllerEnabled = false,
        IsNetworkEnabled = false,
        IsStorageEnabled = false,
        IsPsuEnabled = false,
        IsBatteryEnabled = false,
    };

    public SensorReader(bool includeHidden)
    {
        _includeHidden = includeHidden;
        _computer.Open();
    }

    public string? PawnIoVersion =>
        LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled ? LibreHardwareMonitor.PawnIo.PawnIo.Version?.ToString() : null;

    public void Update()
    {
        foreach (var h in _computer.Hardware) UpdateTree(h);
        static void UpdateTree(IHardware h) { h.Update(); foreach (var s in h.SubHardware) UpdateTree(s); }
    }

    public string Values()
    {
        var sb = new StringBuilder(16 * 1024);
        foreach (var h in _computer.Hardware) Append(sb, h);
        return sb.ToString();

        void Append(StringBuilder sb, IHardware h)
        {
            sb.Append("Hardware\t").Append(Clean(h.Name)).Append('\t').Append(h.HardwareType).Append('\t').Append(h.Identifier).Append('\n');
            foreach (var s in h.Sensors)
            {
                if (s.IsDefaultHidden && !_includeHidden) continue;
                sb.Append(Clean(s.Name)).Append('\t').Append(s.SensorType).Append('\t');
                if (s.Value is float v && float.IsFinite(v)) sb.Append(v.ToString("0.###", CultureInfo.InvariantCulture));
                sb.Append('\t').Append(s.Identifier).Append('\n');
            }
            foreach (var sub in h.SubHardware) Append(sb, sub);
        }

        static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    }

    public string Report() => _computer.GetReport();

    public void Dispose() => _computer.Close();
}

static class ConsoleAttach
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int pid);

    public static void ToParent()
    {
        // Only when stdout is not already redirected (a pipe or file works without attaching).
        if (!Console.IsOutputRedirected && AttachConsole(-1))
        {
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
            Console.WriteLine();
        }
    }
}

sealed class Log : IDisposable
{
    private readonly StreamWriter? _w;

    public Log(string? path)
    {
        path ??= Path.Combine(AppContext.BaseDirectory, "btop4win-sensors.log");
        try
        {
            var fi = new FileInfo(path);
            bool append = !fi.Exists || fi.Length < 1024 * 1024;
            _w = new StreamWriter(path, append, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch { _w = null; }
    }

    public void Write(string msg) => _w?.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}");

    public void Dispose() => _w?.Dispose();
}
