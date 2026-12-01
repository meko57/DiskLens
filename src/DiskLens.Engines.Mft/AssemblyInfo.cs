using System.Runtime.CompilerServices;

// Hot parse loops use stackalloc / large structs; zero-init is unnecessary (every read is bounds-checked
// against data that was actually written).
[module: SkipLocalsInit]
