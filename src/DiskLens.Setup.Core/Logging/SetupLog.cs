using System.Globalization;
using System.Text;

namespace DiskLens.Setup.Core.Logging;

/// <summary>
/// Append-only setup log (default <c>%TEMP%\DiskLensSetup.log</c>). When the file is larger than
/// <see cref="RotateBytes"/> at open it is renamed to <c>*.1.log</c> (one generation kept). A null path keeps the
/// lines in memory only (tests). Logging never throws.
/// Every line is written with its own open-append-close, because the uninstaller and its relocated copy (or a
/// second setup instance) write the same file: a long-lived stream would overwrite the other process's lines.
/// </summary>
public sealed class SetupLog : IDisposable
{
    public const long RotateBytes = 512 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly object _gate = new();
    private readonly List<string> _memory = [];
    private bool _enabled;

    public SetupLog(string? path)
    {
        Path = path;
        if (path == null) return;
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var info = new FileInfo(path);
            if (info.Exists && info.Length > RotateBytes)
            {
                string rotated = System.IO.Path.ChangeExtension(path, ".1" + System.IO.Path.GetExtension(path));
                File.Move(path, rotated, overwrite: true);
            }
            _enabled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _enabled = false; // logging is best effort
        }
    }

    /// <summary>The log file (null for an in-memory log).</summary>
    public string? Path { get; }

    /// <summary>Lines written by this instance (always kept; used by tests and the error page).</summary>
    public IReadOnlyList<string> Lines
    {
        get { lock (_gate) return [.. _memory]; }
    }

    public void Info(string message) => Write("INFO ", message);

    public void Warn(string message) => Write("WARN ", message);

    public void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : message + " | " + ex.GetType().Name + ": " + ex.Message);

    private void Write(string level, string message)
    {
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " [" +
                      Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "] " + level + " " + message;
        lock (_gate)
        {
            _memory.Add(line);
            if (!_enabled || Path == null) return;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var fs = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    // A new log starts with a UTF-8 BOM so Notepad / Windows PowerShell show Turkish paths correctly.
                    if (fs.Length == 0) fs.Write(Encoding.UTF8.Preamble);
                    fs.Write(Utf8NoBom.GetBytes(line + "\r\n"));
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(20);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate) _enabled = false;
    }
}
