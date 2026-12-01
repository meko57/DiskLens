using DiskLens.Setup.Ui;

namespace DiskLens.Setup;

internal static class Program
{
    /// <summary>
    /// DLL-planting defence: setups usually run from Downloads, where an attacker may have dropped a DLL with a
    /// system name next to the exe. Four layers:
    /// 1. The setup is NativeAOT (no CoreCLR): the CoreCLR single-file host made the runtime probe its own
    ///    NATIVE_DLL_SEARCH_DIRECTORIES (the exe folder) by ABSOLUTE path before any user code, so a planted
    ///    kernel32.dll / BCrypt.dll was mapped (DllMain ran) no matter what Main did.
    /// 2. Every P/Invoke into a system module (kernel32, ntdll, bcrypt, advapi32, ole32, oleaut32, user32, shell32, ...)
    ///    is bound directly (DirectPInvoke in the .csproj): the NativeAOT lazy binder would also probe the exe folder
    ///    first for framework imports such as ntdll (Process) and BCrypt (hashing).
    /// 3. The exe is linked with /DEPENDENTLOADFLAG:0x800 (LOAD_LIBRARY_SEARCH_SYSTEM32): its static imports that are
    ///    not KnownDLLs (bcrypt.dll) are resolved from System32 only, before Main runs.
    /// 4. SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32) is the very first statement, so every later
    ///    LoadLibrary (comctl32, still bound lazily so it comes from the Common-Controls v6 side-by-side assembly, and
    ///    the DLLs system code loads) searches System32 only; the assembly-level DefaultDllImportSearchPaths(System32)
    ///    keeps the P/Invoke resolver itself off the exe folder.
    /// Verified by an Installer-category test that plants genuine System32 copies of ~100 DLLs next to the exe and
    /// checks the modules mapped during startup, a whole interactive install and an uninstall; build.ps1 also fails when
    /// the ILCompiler map lists any lazily bound module other than comctl32 with System32-only flags. Residual risk:
    /// code injected by other software, and api-ms-win-crt-* contracts (API sets, resolved by the loader, never
    /// searched on disk). The exe is not code-signed.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        TaskDialogNative.SetDefaultDllDirectories(TaskDialogNative.LOAD_LIBRARY_SEARCH_SYSTEM32);
        return (int)SetupApp.Run(args);
    }
}
