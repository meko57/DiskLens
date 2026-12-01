using System.Runtime.CompilerServices;

// Performance: no zero-init of locals/stackalloc. This assembly has no P/Invoke (native memory goes
// through System.Runtime.InteropServices.NativeMemory), so DisableRuntimeMarshalling is not needed.
[module: SkipLocalsInit]
