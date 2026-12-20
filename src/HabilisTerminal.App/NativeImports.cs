using System.Runtime.InteropServices;

// Every native library this assembly imports comes with Windows. Without this the runtime first looks for each one in
// the app's folder, a disk access on the calling thread (one suspect for the LoadLibraryEx stalls in the performance
// reports), and would load a file planted there.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
