using System.Runtime.InteropServices;

// Native libraries load only from the system's own folders (System32 on Windows), never from the application's
// folder or the current directory, so a planted library of the same name cannot be loaded in their place. On a Mac
// and Linux, libraries are named by their system path or found by the system's loader as before.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
