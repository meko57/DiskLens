using System.Diagnostics;
using DiskLens.App.Interop;

namespace DiskLens.App.Services;

/// <summary>
/// Drops shared pages (EXE/DLL images and mapped sections) from the working set right before a scan starts.
/// </summary>
/// <remarks>
/// <para>Starting the window touches about 45 MB of image pages (WinForms, GDI+, DirectWrite, the shell for icons, the
/// runtime and the JIT) and about 15 MB of mapped sections (font caches, NLS/ICU data, the system's shared GUI sections)
/// that a scan mostly never touches again; Windows only takes them back under memory pressure, so they sat in the working
/// set for the whole scan. <c>VirtualUnlock</c> on pages that are not locked removes them from the working set without
/// touching their contents: these pages belong to file-backed or shared sections, so they stay in memory (other
/// processes' working sets or the standby list) and a page the UI does need again comes back with a soft fault, not a
/// disk read.</para>
/// <para>Private memory (the GC heap, native heaps, the store) is never trimmed: those pages are dirty, and taking them
/// out would only move them to the modified list or the compression store.</para>
/// <para>It runs before the scan threads start, so it never contends with their page faults for the working-set lock
/// (about 5 ms on the UI thread). Trimming while a scan was running took up to 0.7 s and stalled the UI thread.</para>
/// </remarks>
internal static unsafe class WorkingSetTrim
{
    /// <summary>Disabled with <c>--no-trim</c> (A/B measurements).</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>Removes committed image and mapped pages from the working set. Returns the working set before and after (bytes).</summary>
    public static (long Before, long After, double Ms) TrimSharedPages()
    {
        long t0 = Stopwatch.GetTimestamp();
        long before = ProcessMemory.Query().WorkingSet;
        if (!Enabled) return (before, before, 0);
        nuint size = (nuint)sizeof(ProcessMemory.MEMORY_BASIC_INFORMATION);
        ProcessMemory.MEMORY_BASIC_INFORMATION m;
        nuint p = 0;
        for (int guard = 0; guard < 1_000_000 && ProcessMemory.VirtualQuery((void*)p, &m, size) != 0; guard++)
        {
            if (m.State == ProcessMemory.MEM_COMMIT && (m.Type == ProcessMemory.MEM_IMAGE || m.Type == ProcessMemory.MEM_MAPPED))
                ProcessMemory.VirtualUnlock((void*)m.BaseAddress, m.RegionSize);
            nuint next = (nuint)m.BaseAddress + m.RegionSize;
            if (next <= p) break;
            p = next;
        }
        long after = ProcessMemory.Query().WorkingSet;
        return (before, after, Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }
}
