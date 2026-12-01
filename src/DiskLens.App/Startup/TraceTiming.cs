using System.Diagnostics;
using System.Text.Json;

namespace DiskLens.App.Startup;

/// <summary>
/// <c>--trace-timing file.json</c>: records process start, Main entry, first paint, scan start/complete and the first
/// idle after completion (milliseconds since process start) for like-for-like startup/scan comparisons.
/// </summary>
internal static class TraceTiming
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static DateTime _processStartUtc;
    private static double _baseOffsetMs; // process start → Clock start
    private static double _main = -1, _firstPaint = -1, _shown = -1, _scanStart = -1, _scanComplete = -1, _idle = -1;
    private static int _firstPaintMarked;

    public static string? OutputFile { get; set; }
    public static bool Enabled => OutputFile != null;

    public static double FirstPaintMs => _firstPaint;

    /// <summary>Records Main entry. The process start time is resolved lazily (only when tracing).</summary>
    public static void MarkMain() => _main = Clock.Elapsed.TotalMilliseconds;

    private static void ResolveProcessStart()
    {
        if (_processStartUtc != default) return;
        try
        {
            using var p = Process.GetCurrentProcess();
            _processStartUtc = p.StartTime.ToUniversalTime();
            _baseOffsetMs = Math.Max(0, (DateTime.UtcNow - _processStartUtc).TotalMilliseconds - Clock.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            _processStartUtc = DateTime.UtcNow;
            _baseOffsetMs = 0;
        }
    }

    /// <summary>Milliseconds since the Stopwatch started (first touch of this class, at Main entry).</summary>
    private static double Now => Clock.Elapsed.TotalMilliseconds;

    /// <summary>Milliseconds on the same clock as the marks (process start offset is added when writing).</summary>
    public static double NowMs => Now;

    /// <summary>Idempotent; called from the first OnPaint of the main window's controls.</summary>
    public static void MarkFirstPaint()
    {
        if (Volatile.Read(ref _firstPaintMarked) != 0) return;
        if (Interlocked.Exchange(ref _firstPaintMarked, 1) == 0) _firstPaint = Now;
    }

    public static void MarkShown() { if (_shown < 0) _shown = Now; }
    public static void MarkScanStart() { _scanStart = Now; _scanComplete = -1; _idle = -1; }
    public static void MarkScanComplete() { if (_scanComplete < 0) _scanComplete = Now; }
    public static void MarkIdle() { if (_idle < 0) _idle = Now; }

    private static readonly List<(string Name, double AtMs, double DurationMs)> Marks = [];

    /// <summary>Records a named UI-thread span (diagnostics: where a UI stall came from). No-op unless tracing.</summary>
    public static void Span(string name, double startMs)
    {
        if (OutputFile == null) return;
        lock (Marks) if (Marks.Count < 400) Marks.Add((name, startMs, Now - startMs));
    }

    /// <summary>Records a named span with an explicit duration (a phase of a slow paint). No-op unless tracing.</summary>
    public static void Span(string name, double startMs, double durationMs)
    {
        if (OutputFile == null) return;
        lock (Marks) if (Marks.Count < 400) Marks.Add((name, startMs, durationMs));
    }

    /// <summary>Writes the JSON file (no-op when tracing is off).</summary>
    public static void Write(string? path, string? engine, long items, long nodes, double scanElapsedMs, string phase, double maxUiStallMs = -1,
        IReadOnlyList<(double AtMs, double StallMs)>? stalls = null, IReadOnlyList<KeyValuePair<string, double>>? extra = null)
    {
        if (OutputFile == null) return;
        ResolveProcessStart();
        try
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(OutputFile));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var fs = new FileStream(OutputFile, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true });
            w.WriteStartObject();
            w.WriteString("processStartUtc", _processStartUtc);
            Num(w, "mainMs", _main);
            Num(w, "firstPaintMs", _firstPaint);
            Num(w, "shownMs", _shown);
            Num(w, "scanStartMs", _scanStart);
            Num(w, "scanCompleteMs", _scanComplete);
            Num(w, "idleMs", _idle);
            Num(w, "scanElapsedMs", scanElapsedMs);
            Num(w, "maxUiStallMs", maxUiStallMs);
            w.WriteString("phase", phase);
            if (path != null) w.WriteString("path", path);
            if (engine != null) w.WriteString("engine", engine);
            w.WriteNumber("items", items);
            w.WriteNumber("nodes", nodes);
            w.WriteBoolean("elevated", Environment.IsPrivilegedProcess);
            var (ws, peakWs, priv) = Interop.ProcessMemory.Query();
            w.WriteNumber("workingSetBytes", ws);
            w.WriteNumber("peakWorkingSetBytes", peakWs);
            w.WriteNumber("privateBytes", priv);
            w.WriteNumber("gcPauseMs", Math.Round(GC.GetTotalPauseDuration().TotalMilliseconds, 1));
            w.WriteNumber("gcGen0", GC.CollectionCount(0));
            w.WriteNumber("gcGen1", GC.CollectionCount(1));
            w.WriteNumber("gcGen2", GC.CollectionCount(2));
            if (extra != null)
                foreach (var (name, value) in extra)
                    w.WriteNumber(name, Math.Round(value + (name.EndsWith("AtMs", StringComparison.Ordinal) ? _baseOffsetMs : 0), 2));
            w.WriteStartArray("spans");
            lock (Marks)
                foreach (var (name, at, dur) in Marks)
                {
                    if (dur < 2) continue;
                    w.WriteStartArray();
                    w.WriteStringValue(name);
                    w.WriteNumberValue(Math.Round(at + _baseOffsetMs, 1));
                    w.WriteNumberValue(Math.Round(dur, 1));
                    w.WriteEndArray();
                }
            w.WriteEndArray();
            w.WriteStartArray("uiStallsOver30Ms");
            if (stalls != null)
                foreach (var (at, ms) in stalls)
                {
                    w.WriteStartArray();
                    w.WriteNumberValue(Math.Round(at + _baseOffsetMs, 1));
                    w.WriteNumberValue(Math.Round(ms, 1));
                    w.WriteEndArray();
                }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Num(Utf8JsonWriter w, string name, double v)
    {
        if (v < 0) w.WriteNull(name);
        else w.WriteNumber(name, Math.Round(v + (IsMark(name) ? _baseOffsetMs : 0), 1));
    }

    private static bool IsMark(string name) => name is "mainMs" or "firstPaintMs" or "shownMs" or "scanStartMs" or "scanCompleteMs" or "idleMs";
}
