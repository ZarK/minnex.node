namespace Minnex.Node.Host.Tray.MacOs;

/// <summary>
/// AppKit needs the main thread. A host that wants the macOS menu-bar item runs its work on a worker thread
/// and calls <see cref="Run"/> on the main thread. The tray shows the item only when this loop really runs.
/// </summary>
public static class MacOsMainLoop
{
    static readonly object Gate = new();
    static ManualResetEventSlim s_pumped = new();
    static volatile bool s_pumping;
    static bool s_probePosted;
    // NSApp while [NSApp run] runs on the main thread, otherwise zero.
    static IntPtr s_runningApplication;

    /// <summary>True after the main run loop has handled work. False before <see cref="Run"/> and after it ended.</summary>
    public static bool IsPumping => s_pumping;

    /// <summary>
    /// Runs the main run loop on the calling thread until <see cref="Stop"/> is called. It does nothing outside macOS.
    /// Call it on the main thread, while the host runs on another thread.
    /// </summary>
    public static void Run()
    {
        if (!OperatingSystem.IsMacOS()) return;
        RunNative();
    }

    /// <summary>Ends <see cref="Run"/>. It is safe to call from any thread and more than once.</summary>
    public static void Stop()
    {
        if (!OperatingSystem.IsMacOS()) return;
        StopNative();
    }

    /// <summary>Waits until the main loop handles a probe. Returns false when it does not within <paramref name="timeout"/>.</summary>
    internal static bool EnsurePumping(TimeSpan timeout)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        return EnsurePumpingNative(timeout);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    static void RunNative()
    {
        if (!MacOsNative.IsMainThread) throw new InvalidOperationException("MacOsMainLoop.Run must run on the main thread.");
        PostProbe();
        try
        {
            // CFRunLoopRun does not pump NSEvents, so a click on the menu-bar item would never open its NSMenu.
            // With a window server session, run AppKit's own loop. Without one (headless), CFRunLoopRun is enough.
            var application = HasWindowServerSession() ? MacOsNative.EnsureApplication(finishLaunching: false) : IntPtr.Zero;
            if (application != IntPtr.Zero)
            {
                Volatile.Write(ref s_runningApplication, application);
                try { MacOsNative.Send(application, MacOsNative.Sel("run")); }
                finally { Volatile.Write(ref s_runningApplication, IntPtr.Zero); }
            }
            else
            {
                MacOsNative.CFRunLoopRun();
            }
        }
        finally { MarkStopped(); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    static bool HasWindowServerSession()
    {
        var session = MacOsNative.CGSessionCopyCurrentDictionary();
        if (session == IntPtr.Zero) return false;
        MacOsNative.CFRelease(session);
        return true;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    static void StopNative()
    {
        var application = Volatile.Read(ref s_runningApplication);
        if (application != IntPtr.Zero)
        {
            // [NSApp stop:] takes effect only after the loop handles an event, so post an empty one after it.
            MacOsNative.PostToMain(() =>
            {
                MacOsNative.Send(application, MacOsNative.Sel("stop:"), IntPtr.Zero);
                MacOsNative.PostWakeEvent(application);
            });
        }

        var loop = MacOsNative.CFRunLoopGetMain();
        MacOsNative.CFRunLoopStop(loop);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    static bool EnsurePumpingNative(TimeSpan timeout)
    {
        if (s_pumping) return true;
        // On the main thread nothing can pump while this call waits.
        if (MacOsNative.IsMainThread) return false;
        PostProbe();
        ManualResetEventSlim signal;
        lock (Gate) signal = s_pumped;
        return signal.Wait(timeout) && s_pumping;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    static void PostProbe()
    {
        lock (Gate)
        {
            if (s_probePosted) return;
            s_probePosted = true;
        }

        MacOsNative.PostToMain(() =>
        {
            s_pumping = true;
            lock (Gate) s_pumped.Set();
        });
    }

    static void MarkStopped()
    {
        lock (Gate)
        {
            s_pumping = false;
            s_probePosted = false;
            s_pumped = new ManualResetEventSlim();
        }
    }
}