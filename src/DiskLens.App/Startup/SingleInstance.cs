using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using DiskLens.App.Interop;
using Microsoft.Win32.SafeHandles;

namespace DiskLens.App.Startup;

/// <summary>
/// Per-user single instance over the named pipe <c>DiskLens-&lt;user SID&gt;</c>. The primary instance owns the
/// first pipe instance (FILE_FLAG_FIRST_PIPE_INSTANCE); a second process forwards its argv and exits.
/// The pipe DACL grants the user SID (and SYSTEM) and carries a Medium mandatory label so a medium-integrity
/// client can still reach an elevated (high-integrity) primary.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private const string Magic = "DL1";
    private const int ErrorAccessDenied = 5;
    private const int ErrorPipeBusy = 231;

    private readonly string _pipeName;
    private SafePipeHandle? _firstInstance;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _resumeListening;

    private SingleInstance(string pipeName, SafePipeHandle first)
    {
        _pipeName = pipeName;
        _firstInstance = first;
    }

    /// <summary>Raised on a background thread with the forwarded argv (already normalized by the sender).</summary>
    public event Action<string[]>? ArgumentsReceived;

    public static string PipeName
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return "DiskLens-" + (id.User?.Value ?? "unknown");
        }
    }

    /// <summary>SDDL of the pipe: user + SYSTEM full access, Medium mandatory label with no-write-up.</summary>
    public static string BuildSddl(string userSid) => "D:P(A;;GA;;;" + userSid + ")(A;;GA;;;SY)S:(ML;;NW;;;ME)";

    /// <summary>
    /// Tries to become the primary instance. Returns null when another instance owns the pipe (or the pipe could
    /// not be created). With <paramref name="waitForPrevious"/> (elevated restart) it retries for up to 5 s while
    /// the previous instance shuts down.
    /// </summary>
    public static SingleInstance? TryCreatePrimary(bool waitForPrevious, string? pipeName = null)
    {
        string name = pipeName ?? PipeName;
        long deadline = Environment.TickCount64 + (waitForPrevious ? 5000 : 0);
        while (true)
        {
            var h = CreateInstance(name, first: true, out int error);
            if (h != null) return new SingleInstance(name, h);
            if (error != ErrorAccessDenied || Environment.TickCount64 >= deadline) return null;
            Thread.Sleep(100);
        }
    }

    /// <summary>Largest forwarded command line the primary reads (a 32K-character path in UTF-8 plus the switches).</summary>
    internal const int MaxPayloadBytes = 128 * 1024;

    /// <summary>
    /// Sends argv to the primary instance (and lets it take the foreground). False if no primary answered, or if the
    /// pipe's server is not a process of this user: the pipe name is predictable and any local account can create it
    /// first, so an impostor must neither receive the paths nor make this launch exit. The client also allows only
    /// <see cref="TokenImpersonationLevel.Identification"/>: the server can never act with this user's (or this
    /// elevated instance's) token.
    /// </summary>
    public static bool TryForward(IReadOnlyList<string> args, int timeoutMs = 2000, string? pipeName = null)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.Out, PipeOptions.None, TokenImpersonationLevel.Identification);
            client.Connect(timeoutMs);
            if (Kernel32Ex.GetNamedPipeServerProcessId(client.SafePipeHandle.DangerousGetHandle(), out uint pid) == 0 || !IsTrustedServer(pid))
                return false;
            User32.AllowSetForegroundWindow(pid);
            byte[] payload = Encode(args);
            client.Write(payload, 0, payload.Length);
            client.Flush();
            client.WaitForPipeDrain();
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when process <paramref name="pid"/> runs as the current user (its token's user SID; an elevated instance
    /// of the same user has the same SID). When its token cannot be read, the process must at least be this executable.
    /// </summary>
    internal static bool IsTrustedServer(uint pid)
    {
        nint process = Kernel32Ex.OpenProcess(Kernel32Ex.PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if (process == 0) return false;
        try
        {
            if (AdvApi32Ex.OpenProcessToken(process, AdvApi32Ex.TOKEN_QUERY, out nint token) != 0)
            {
                try
                {
                    var user = TokenUser(token);
                    if (user != null)
                    {
                        using var me = WindowsIdentity.GetCurrent();
                        return me.User != null && user.Equals(me.User);
                    }
                }
                finally
                {
                    Kernel32Ex.CloseHandle(token);
                }
            }
            string? image = ImagePath(process);
            string? mine = Environment.ProcessPath;
            return image != null && mine != null && string.Equals(Path.GetFullPath(image), Path.GetFullPath(mine), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Kernel32Ex.CloseHandle(process);
        }
    }

    private static unsafe SecurityIdentifier? TokenUser(nint token)
    {
        const int TokenUserClass = 1;
        byte* buffer = stackalloc byte[256];
        if (AdvApi32Ex.GetTokenInformation(token, TokenUserClass, buffer, 256, out uint length) == 0 || length < (uint)sizeof(nint)) return null;
        nint sid = *(nint*)buffer; // TOKEN_USER.User.Sid
        return sid == 0 ? null : new SecurityIdentifier(sid);
    }

    private static unsafe string? ImagePath(nint process)
    {
        char* buffer = stackalloc char[1024];
        uint size = 1024;
        return Kernel32Ex.QueryFullProcessImageName(process, 0, buffer, ref size) != 0 && size > 0 ? new string(buffer, 0, (int)size) : null;
    }

    /// <summary>Starts accepting forwarded command lines.</summary>
    public void Start()
    {
        if (_loop != null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(() => ListenAsync(ct), ct);
    }

    /// <summary>
    /// Releases the pipe so another process (the elevated restart) can become primary. Call <see cref="TryReacquire"/>
    /// if that process could not be started.
    /// </summary>
    public void Release()
    {
        // Listening resumes on TryReacquire only if it was running: before MainForm.OnShown nobody has subscribed to
        // ArgumentsReceived yet, so starting early would silently drop forwarded command lines.
        if (_loop != null) _resumeListening = true;
        _cts?.Cancel();
        try { _loop?.Wait(1000); } catch (AggregateException) { }
        _loop = null;
        _cts?.Dispose();
        _cts = null;
        _firstInstance?.Dispose();
        _firstInstance = null;
    }

    public bool TryReacquire()
    {
        if (_firstInstance != null || _loop != null) return true;
        var h = CreateInstance(_pipeName, first: true, out _);
        if (h == null) return false;
        _firstInstance = h;
        if (_resumeListening)
        {
            _resumeListening = false;
            Start();
        }
        return true;
    }

    public void Dispose() => Release();

    internal static byte[] Encode(IReadOnlyList<string> args)
    {
        var sb = new StringBuilder(Magic);
        foreach (string a in args) sb.Append('\0').Append(a);
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    internal static string[]? Decode(ReadOnlySpan<byte> data)
    {
        string s = Encoding.UTF8.GetString(data);
        string[] parts = s.Split('\0');
        if (parts.Length == 0 || !string.Equals(parts[0], Magic, StringComparison.Ordinal)) return null;
        return parts[1..];
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        SafePipeHandle? next = Interlocked.Exchange(ref _firstInstance, null);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                next ??= CreateInstance(_pipeName, first: false, out _);
                if (next == null)
                {
                    try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                    continue;
                }
                using var server = new NamedPipeServerStream(PipeDirection.In, isAsync: true, isConnected: false, next);
                next = null;
                try
                {
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    // Create the next instance BEFORE this one is closed: if the last instance of the pipe closes, the
                    // name disappears and a newly started process would become a second primary (FIRST_PIPE_INSTANCE
                    // succeeds), and a client connecting in that gap would find no pipe.
                    next = CreateInstance(_pipeName, first: false, out _);
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(5000);
                    byte[]? payload = await ReadPayloadAsync(server, readCts.Token).ConfigureAwait(false);
                    string[]? args = payload == null ? null : Decode(payload);
                    if (args != null) ArgumentsReceived?.Invoke(args);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
        finally
        {
            next?.Dispose(); // Release() must leave no pipe instance behind (the elevated restart becomes primary)
        }
    }

    /// <summary>Reads one forwarded command line; null when it is larger than <see cref="MaxPayloadBytes"/> (dropped).</summary>
    internal static async Task<byte[]?> ReadPayloadAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        while (true)
        {
            int n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0) return ms.ToArray();
            if (ms.Length + n > MaxPayloadBytes) return null;
            ms.Write(buffer, 0, n);
        }
    }

    private static unsafe SafePipeHandle? CreateInstance(string name, bool first, out int error)
    {
        error = 0;
        string sid;
        using (var id = WindowsIdentity.GetCurrent()) sid = id.User?.Value ?? "";
        nint sd = 0;
        if (sid.Length > 0 && AdvApi32Ex.ConvertStringSecurityDescriptorToSecurityDescriptor(BuildSddl(sid), 1, out sd, 0) == 0)
            sd = 0;
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = (uint)sizeof(SECURITY_ATTRIBUTES), lpSecurityDescriptor = (void*)sd };
            uint openMode = Kernel32Ex.PIPE_ACCESS_INBOUND | Kernel32Ex.FILE_FLAG_OVERLAPPED |
                            (first ? Kernel32Ex.FILE_FLAG_FIRST_PIPE_INSTANCE : 0);
            uint pipeMode = Kernel32Ex.PIPE_TYPE_BYTE | Kernel32Ex.PIPE_READMODE_BYTE | Kernel32Ex.PIPE_WAIT | Kernel32Ex.PIPE_REJECT_REMOTE_CLIENTS;
            nint h = Kernel32Ex.CreateNamedPipe(@"\\.\pipe\" + name, openMode, pipeMode, Kernel32Ex.PIPE_UNLIMITED_INSTANCES,
                4096, 64 * 1024, 0, sd != 0 ? &sa : null);
            if (h == -1 || h == 0)
            {
                error = Marshal.GetLastPInvokeError();
                return null;
            }
            return new SafePipeHandle(h, ownsHandle: true);
        }
        finally
        {
            if (sd != 0) Kernel32Ex.LocalFree(sd);
        }
    }

    /// <summary>Exposed for diagnostics/tests: whether a pipe busy error means "an instance exists".</summary>
    internal static bool IsInstanceExistsError(int error) => error is ErrorAccessDenied or ErrorPipeBusy;
}
