using System.Diagnostics;
using DiskLens.App.Localization;

namespace DiskLens.App.Controls;

/// <summary>
/// Ctrl+Shift+D debug overlay: a background thread posts a timestamp to the UI thread every 10 ms and records how
/// late it ran; the label shows the maximum UI-thread stall over the last 5 s (acceptance limit: 50 ms).
/// </summary>
internal sealed class HeartbeatOverlay : Label, Theming.IThemedControl
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 250 };
    private readonly Queue<(long At, double Stall)> _samples = new();
    private Thread? _pinger;
    private volatile bool _running;
    private double _last;

    public HeartbeatOverlay()
    {
        AutoSize = true;
        Visible = false;
        BackColor = Color.FromArgb(0xC0, 0x20, 0x20, 0x20);
        ForeColor = Color.White;
        Padding = new Padding(6, 3, 6, 3);
        _refresh.Tick += (_, _) => UpdateText();
    }

    /// <summary>Maximum stall in the last 5 s (ms).</summary>
    public double MaxStallMs { get; private set; }

    /// <summary>Maximum stall since the pinger started (reported by --trace-timing).</summary>
    public double MaxStallEverMs { get; private set; }

    /// <summary>Stalls above 30 ms: (milliseconds since process start, stall ms). Capped at 200 entries.</summary>
    public List<(double AtMs, double StallMs)> LongStalls { get; } = [];

    /// <summary>Pinger generation: a thread only runs while its generation is current.</summary>
    private int _generation;

    private int _alivePingers;

    /// <summary>Pinger threads currently alive (tests: never more than one).</summary>
    internal int AlivePingers => Volatile.Read(ref _alivePingers);

    /// <summary>Runs the pinger without showing the overlay (benchmark runs).</summary>
    public void StartSilent()
    {
        if (_running) return;
        if (!IsHandleCreated) CreateHandle(); // hidden controls get no handle otherwise; BeginInvoke needs one
        _running = true;
        // A quick off/on toggle used to leave the previous thread alive (it re-read _running after its sleep) next to a
        // new one. Each thread now exits as soon as its generation is no longer current.
        int gen = Interlocked.Increment(ref _generation);
        _pinger = new Thread(() => Ping(gen)) { IsBackground = true, Name = "DL-Heartbeat" };
        _pinger.Start();
    }

    /// <summary>The overlay keeps its own high-contrast colors in both themes.</summary>
    public void ApplyTheme(Theming.Palette palette) { }

    public void Toggle()
    {
        if (Visible) Stop();
        else Start();
    }

    public void Start()
    {
        Visible = true;
        BringToFront();
        _refresh.Start();
        StartSilent();
    }

    public void Stop()
    {
        _running = false;
        _refresh.Stop();
        Visible = false;
    }

    private void Ping(int gen)
    {
        Interlocked.Increment(ref _alivePingers);
        try { PingLoop(gen); }
        finally { Interlocked.Decrement(ref _alivePingers); }
    }

    private void PingLoop(int gen)
    {
        while (_running && Volatile.Read(ref _generation) == gen)
        {
            long sent = _clock.ElapsedTicks;
            try
            {
                if (!IsHandleCreated || IsDisposed) break;
                BeginInvoke(() => Record(sent));
            }
            catch (InvalidOperationException) { break; }
            Thread.Sleep(10);
        }
    }

    private void Record(long sentTicks)
    {
        double stall = (_clock.ElapsedTicks - sentTicks) * 1000.0 / Stopwatch.Frequency;
        long now = _clock.ElapsedMilliseconds;
        _last = stall;
        if (stall > MaxStallEverMs) MaxStallEverMs = stall;
        if (stall > 30 && LongStalls.Count < 200) LongStalls.Add((Startup.TraceTiming.NowMs, stall));
        _samples.Enqueue((now, stall));
        while (_samples.Count > 0 && now - _samples.Peek().At > 5000) _samples.Dequeue();
    }

    private void UpdateText()
    {
        double max = 0;
        foreach (var s in _samples) max = Math.Max(max, s.Stall);
        MaxStallMs = max;
        Text = Loc.F(S.HeartbeatLabel, Math.Round(max, 1), Math.Round(_last, 1));
        ForeColor = max > 50 ? Color.FromArgb(0xFF, 0x99, 0x99) : Color.White;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _running = false; _refresh.Dispose(); }
        base.Dispose(disposing);
    }
}
