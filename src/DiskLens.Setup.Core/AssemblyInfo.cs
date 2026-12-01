using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[module: SkipLocalsInit]
[assembly: DisableRuntimeMarshalling]
// Every P/Invoke in the setup resolves its DLL from System32 only (setups typically run from Downloads).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
