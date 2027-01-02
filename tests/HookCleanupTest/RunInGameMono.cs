// Runs a .NET program inside the Mono runtime of the game (Cities_Data\Mono\mono.dll) without starting the game: the same compiler
// and the same Harmony detours as in the city. The calls into the Unity engine are missing there (they throw).
// Build: csc /platform:x64 RunInGameMono.cs      Use: RunInGameMono <Cities_Data folder> <program.exe> [arguments]
using System;
using System.IO;
using System.Runtime.InteropServices;

internal static class RunInGameMono
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string f);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr h, string n);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetDirs(string lib, string etc);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetPath(string p);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Init(string name, string version);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Open(IntPtr domain, string file);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Exec(IntPtr domain, IntPtr assembly, int argc, string[] argv);
    static IntPtr mono;
    static T Get<T>(string n) where T : class { IntPtr p = GetProcAddress(mono, n); if (p == IntPtr.Zero) throw new Exception("missing " + n); return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T; }

    static int Main(string[] a)
    {
        string data = Path.GetFullPath(a[0]), exe = Path.GetFullPath(a[1]);
        mono = LoadLibrary(Path.Combine(data, @"Mono\mono.dll"));
        if (mono == IntPtr.Zero) throw new Exception("mono.dll not loaded: " + Marshal.GetLastWin32Error());
        Directory.SetCurrentDirectory(Path.GetDirectoryName(exe));
        Get<SetDirs>("mono_set_dirs")(Path.Combine(data, "Managed"), Path.Combine(data, @"Mono\etc"));
        Get<SetPath>("mono_set_assemblies_path")(Path.GetDirectoryName(exe) + ";" + Path.Combine(data, "Managed"));
        IntPtr domain = Get<Init>("mono_jit_init_version")("test", "v2.0.50727");
        IntPtr assembly = Get<Open>("mono_domain_assembly_open")(domain, exe);
        if (domain == IntPtr.Zero || assembly == IntPtr.Zero) throw new Exception("program not loaded");
        string[] argv = new string[a.Length - 1];
        argv[0] = exe; Array.Copy(a, 2, argv, 1, a.Length - 2);
        int r = Get<Exec>("mono_jit_exec")(domain, assembly, argv.Length, argv);
        Console.Out.Flush();
        Environment.Exit(r);
        return r;
    }
}
