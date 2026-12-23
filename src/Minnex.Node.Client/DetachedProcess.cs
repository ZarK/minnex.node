using System.Collections;
using System.Runtime.InteropServices;

namespace Minnex.Node.Client;

/// <summary>
/// A service started with <c>posix_spawn</c> in a new session (<c>POSIX_SPAWN_SETSID</c>) on macOS and Linux: it leaves
/// the caller's process group and terminal, so Ctrl+C or a closed terminal of the caller does not stop it. Standard
/// input is <c>/dev/null</c>; standard output and error go to an output file that the caller made, or to
/// <c>/dev/null</c> without one. No other file of the caller stays open in it (macOS: <c>POSIX_SPAWN_CLOEXEC_DEFAULT</c>;
/// .NET opens its own files close-on-exec), and every signal has its default action and is unblocked (.NET ignores
/// SIGPIPE, which a child would otherwise inherit). It gets the environment of this process as .NET sees it.
/// The process stays a child of the caller, so the launcher sees an early exit and its exit code; a background thread
/// collects the exit status later, so it never stays a zombie.
/// </summary>
internal sealed class DetachedProcess
{
    public int Pid { get; }

    readonly object _gate = new();
    int? _exit;
    bool _reaped;

    DetachedProcess(int pid) => Pid = pid;

    static DetachedProcess()
    {
        // "libc" names libSystem on macOS and libc.so.6 on glibc; the plain name may only be a linker script on Linux.
        NativeLibrary.SetDllImportResolver(typeof(DetachedProcess).Assembly, (name, assembly, path) =>
        {
            if (name != Libc) return IntPtr.Zero;
            var file = OperatingSystem.IsMacOS() ? "/usr/lib/libSystem.B.dylib" : "libc.so.6";
            return NativeLibrary.TryLoad(file, out var handle) ? handle : IntPtr.Zero;
        });
    }

    /// <summary>The exit code (128 + signal for a signal), or null while it runs or when the code is unknown.</summary>
    public int? ExitCode { get { lock (_gate) return _exit; } }

    /// <summary>True when the process has ended. Collects its status without waiting.</summary>
    public bool HasExited
    {
        get
        {
            lock (_gate)
            {
                if (_reaped) return true;
                var r = waitpid(Pid, out var status, WNOHANG);
                if (r == 0) return false;
                // Interrupted: not known yet. The next call or ReapInBackground waits again.
                if (r == -1 && Marshal.GetLastPInvokeError() == EINTR) return false;
                _reaped = true;
                if (r == Pid) _exit = Decode(status);
                return true;
            }
        }
    }

    /// <summary>Collects the exit status on a background thread when the process ends, unless it is already collected.</summary>
    public void ReapInBackground()
    {
        lock (_gate) if (_reaped) return;
        var thread = new Thread(() =>
        {
            int r, status;
            do r = waitpid(Pid, out status, 0); while (r == -1 && Marshal.GetLastPInvokeError() == EINTR);
            lock (_gate)
            {
                _reaped = true;
                if (r == Pid) _exit = Decode(status);
            }
        })
        { IsBackground = true, Name = $"minnex-reap-{Pid}" };
        thread.Start();
    }

    static int Decode(int status)
    {
        var signal = status & 0x7f;
        return signal == 0 ? (status >> 8) & 0xff : 128 + signal;
    }

    /// <summary>
    /// Starts <paramref name="command"/> with <paramref name="args"/> in <paramref name="workingDirectory"/>. Standard output
    /// and error are appended to <paramref name="outputFile"/> when given (an existing file, not a link: it is opened
    /// with O_NOFOLLOW), else they go to <c>/dev/null</c>.
    /// </summary>
    public static DetachedProcess Start(string command, IReadOnlyList<string> args, string workingDirectory, string? outputFile = null)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DetachedProcess is for macOS and Linux.");
        var mac = OperatingSystem.IsMacOS();
        // posix_spawn_file_actions_t and posix_spawnattr_t are a pointer on macOS and a struct on glibc (80 and 336 bytes);
        // sigset_t is 4 bytes on macOS and 128 on glibc. The buffers are larger than all of them.
        var actions = Marshal.AllocHGlobal(1024);
        var attr = Marshal.AllocHGlobal(1024);
        var defaults = Marshal.AllocHGlobal(256);
        var mask = Marshal.AllocHGlobal(256);
        var strings = new List<IntPtr>();
        IntPtr Utf8(string s)
        {
            var p = Marshal.StringToCoTaskMemUTF8(s);
            strings.Add(p);
            return p;
        }
        var actionsReady = false;
        var attrReady = false;
        try
        {
            Check(posix_spawn_file_actions_init(actions), "posix_spawn_file_actions_init");
            actionsReady = true;
            Check(posix_spawn_file_actions_addopen(actions, 0, "/dev/null", O_RDONLY, 0), "addopen 0");
            if (outputFile is null) Check(posix_spawn_file_actions_addopen(actions, 1, "/dev/null", O_WRONLY, 0), "addopen 1");
            else Check(posix_spawn_file_actions_addopen(actions, 1, outputFile, O_WRONLY | (mac ? MAC_O_APPEND | MAC_O_NOFOLLOW : LINUX_O_APPEND | LINUX_O_NOFOLLOW), 0), "addopen 1");
            Check(posix_spawn_file_actions_adddup2(actions, 1, 2), "adddup2 2");
            Check(AddChdir(actions, workingDirectory), "addchdir");

            Check(posix_spawnattr_init(attr), "posix_spawnattr_init");
            attrReady = true;
            Check(sigfillset(defaults), "sigfillset");
            sigdelset(defaults, SIGKILL);
            sigdelset(defaults, mac ? 17 : 19); // SIGSTOP
            Check(sigemptyset(mask), "sigemptyset");
            Check(posix_spawnattr_setsigdefault(attr, defaults), "setsigdefault");
            Check(posix_spawnattr_setsigmask(attr, mask), "setsigmask");
            var flags = POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK | (mac ? MAC_SETSID | MAC_CLOEXEC_DEFAULT : LINUX_SETSID);
            Check(posix_spawnattr_setflags(attr, (short)flags), "setflags");

            var argv = new IntPtr[args.Count + 2];
            argv[0] = Utf8(command);
            for (var i = 0; i < args.Count; i++) argv[i + 1] = Utf8(args[i]);
            var env = new List<IntPtr>();
            foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
                env.Add(Utf8($"{e.Key}={e.Value}"));
            env.Add(IntPtr.Zero);

            var rc = posix_spawn(out var pid, command, actions, attr, argv, env.ToArray());
            if (rc != 0) throw new IOException($"posix_spawn of {command} failed: {Marshal.GetPInvokeErrorMessage(rc)} ({rc}).");
            return new DetachedProcess(pid);
        }
        finally
        {
            if (actionsReady) posix_spawn_file_actions_destroy(actions);
            if (attrReady) posix_spawnattr_destroy(attr);
            Marshal.FreeHGlobal(actions);
            Marshal.FreeHGlobal(attr);
            Marshal.FreeHGlobal(defaults);
            Marshal.FreeHGlobal(mask);
            foreach (var p in strings) Marshal.FreeCoTaskMem(p);
        }
    }

    static int AddChdir(IntPtr actions, string folder)
    {
        // The POSIX.1-2024 name where the libc has it; else the _np name of glibc 2.29 and later and macOS 10.15 and later.
        try { return posix_spawn_file_actions_addchdir(actions, folder); }
        catch (EntryPointNotFoundException) { return posix_spawn_file_actions_addchdir_np(actions, folder); }
    }

    static void Check(int rc, string what)
    {
        if (rc != 0) throw new IOException($"{what} failed: {Marshal.GetPInvokeErrorMessage(rc)} ({rc}).");
    }

    const int WNOHANG = 1;
    const int EINTR = 4;
    const int SIGKILL = 9;
    const int O_RDONLY = 0;
    const int O_WRONLY = 1;
    const int MAC_O_APPEND = 0x0008;
    const int MAC_O_NOFOLLOW = 0x0100;
    const int LINUX_O_APPEND = 0x0400;
    const int LINUX_O_NOFOLLOW = 0x20000;
    const int POSIX_SPAWN_SETSIGDEF = 0x04;
    const int POSIX_SPAWN_SETSIGMASK = 0x08;
    const int MAC_SETSID = 0x0400;
    const int MAC_CLOEXEC_DEFAULT = 0x4000;
    const int LINUX_SETSID = 0x80;
    const string Libc = "libc";

    [DllImport(Libc, SetLastError = true)] static extern int waitpid(int pid, out int status, int options);
    [DllImport(Libc)] static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr fileActions, IntPtr attr, IntPtr[] argv, IntPtr[] envp);
    [DllImport(Libc)] static extern int posix_spawn_file_actions_init(IntPtr actions);
    [DllImport(Libc)] static extern int posix_spawn_file_actions_destroy(IntPtr actions);
    [DllImport(Libc)] static extern int posix_spawn_file_actions_addopen(IntPtr actions, int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int oflag, int mode);
    [DllImport(Libc)] static extern int posix_spawn_file_actions_adddup2(IntPtr actions, int fd, int newFd);
    [DllImport(Libc)] static extern int posix_spawn_file_actions_addchdir(IntPtr actions, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Libc)] static extern int posix_spawn_file_actions_addchdir_np(IntPtr actions, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Libc)] static extern int posix_spawnattr_init(IntPtr attr);
    [DllImport(Libc)] static extern int posix_spawnattr_destroy(IntPtr attr);
    [DllImport(Libc)] static extern int posix_spawnattr_setflags(IntPtr attr, short flags);
    [DllImport(Libc)] static extern int posix_spawnattr_setsigdefault(IntPtr attr, IntPtr set);
    [DllImport(Libc)] static extern int posix_spawnattr_setsigmask(IntPtr attr, IntPtr set);
    [DllImport(Libc)] static extern int sigfillset(IntPtr set);
    [DllImport(Libc)] static extern int sigemptyset(IntPtr set);
    [DllImport(Libc)] static extern int sigdelset(IntPtr set, int signal);
}
