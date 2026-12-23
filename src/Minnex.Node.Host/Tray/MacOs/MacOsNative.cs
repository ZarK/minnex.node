using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Minnex.Node.Host.Tray.MacOs;

/// <summary>Raw calls into the Objective-C runtime and the system frameworks. Only the macOS bridge uses it.</summary>
[SupportedOSPlatform("macos")]
internal static class MacOsNative
{
    const string ObjC = "/usr/lib/libobjc.A.dylib";
    const string System_ = "/usr/lib/libSystem.B.dylib";
    const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    const string AppKitPath = "/System/Library/Frameworks/AppKit.framework/AppKit";
    const string FoundationPath = "/System/Library/Frameworks/Foundation.framework/Foundation";

    [DllImport(ObjC)] public static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] public static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] public static extern IntPtr objc_allocateClassPair(IntPtr superclass, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extraBytes);
    [DllImport(ObjC)] public static extern void objc_registerClassPair(IntPtr cls);
    [DllImport(ObjC)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool class_addMethod(IntPtr cls, IntPtr selector, IntPtr implementation, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr a, IntPtr b);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr a, IntPtr b, IntPtr c);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr SendDouble(IntPtr receiver, IntPtr selector, double a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr SendSize(IntPtr receiver, IntPtr selector, double a, double b);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern nint SendInt(IntPtr receiver, IntPtr selector);

    /// <summary>
    /// <c>+[NSEvent otherEventWithType:location:modifierFlags:timestamp:windowNumber:context:subtype:data1:data2:]</c>.
    /// The NSPoint (two doubles) goes in two floating-point registers on arm64 and x86-64, like two double arguments.
    /// </summary>
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    public static extern IntPtr SendOtherEvent(IntPtr receiver, IntPtr selector, nuint type, double x, double y, nuint modifierFlags,
        double timestamp, nint windowNumber, IntPtr context, short subtype, nint data1, nint data2);

    [DllImport(ObjC)] public static extern IntPtr objc_autoreleasePoolPush();
    [DllImport(ObjC)] public static extern void objc_autoreleasePoolPop(IntPtr pool);

    [DllImport(System_)] public static extern int pthread_main_np();
    [DllImport(System_)] public static extern void dispatch_async_f(IntPtr queue, IntPtr context, IntPtr work);

    [DllImport(CoreFoundation)] public static extern void CFRunLoopRun();
    [DllImport(CoreFoundation)] public static extern IntPtr CFRunLoopGetMain();
    [DllImport(CoreFoundation)] public static extern void CFRunLoopStop(IntPtr runLoop);
    [DllImport(CoreFoundation)] public static extern void CFRelease(IntPtr value);

    [DllImport(CoreGraphics)] public static extern IntPtr CGSessionCopyCurrentDictionary();

    static readonly Lazy<IntPtr> MainQueueValue = new(() =>
        NativeLibrary.GetExport(NativeLibrary.Load(System_), "_dispatch_main_q"));

    /// <summary>The main dispatch queue. The C macro for it is the address of this exported variable.</summary>
    public static IntPtr MainQueue => MainQueueValue.Value;

    /// <summary>Loads the frameworks so that their classes exist in the Objective-C runtime.</summary>
    public static void LoadFrameworks()
    {
        NativeLibrary.Load(FoundationPath);
        NativeLibrary.Load(AppKitPath);
    }

    public static IntPtr Class(string name) => objc_getClass(name);
    public static IntPtr Sel(string name) => sel_registerName(name);

    /// <summary>Makes an NSString. The caller does not own it (autoreleased).</summary>
    public static IntPtr NSString(string value)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(value);
        try { return Send(Class("NSString"), Sel("stringWithUTF8String:"), utf8); }
        finally { Marshal.FreeCoTaskMem(utf8); }
    }

    public static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero) Send(obj, Sel("release"));
    }

    // Work that moves to the main queue. The context is a GCHandle to the item.
    delegate void DispatchFunction(IntPtr context);
    static readonly DispatchFunction WorkCallback = RunWork;
    static readonly IntPtr WorkPointer = Marshal.GetFunctionPointerForDelegate(WorkCallback);

    sealed class MainWork(Action action)
    {
        public readonly ManualResetEventSlim Done = new();
        public Exception? Error;
        public void Run()
        {
            try { action(); }
            catch (Exception e) { Error = e; }
            finally { Done.Set(); }
        }
    }

    static void RunWork(IntPtr context)
    {
        var handle = GCHandle.FromIntPtr(context);
        var work = (MainWork)handle.Target!;
        handle.Free();
        // A dispatch block on the main queue has no autorelease pool of its own under CFRunLoopRun.
        var pool = objc_autoreleasePoolPush();
        try { work.Run(); }
        finally { objc_autoreleasePoolPop(pool); }
    }

    const nuint EventTypeApplicationDefined = 15;
    static readonly object ApplicationGate = new();
    static bool s_applicationLaunched;

    /// <summary>
    /// Returns <c>NSApp</c>. The first call makes the application an accessory (no Dock icon). When
    /// <paramref name="finishLaunching"/> is true, the first such call also sends <c>finishLaunching</c>. Later calls
    /// do neither again, so a second tray start does not launch the application twice.
    /// Call it on the main thread.
    /// </summary>
    public static IntPtr EnsureApplication(bool finishLaunching)
    {
        LoadFrameworks();
        var application = Send(Class("NSApplication"), Sel("sharedApplication"));
        if (application == IntPtr.Zero) return IntPtr.Zero;
        lock (ApplicationGate)
        {
            if (s_applicationLaunched) return application;
            s_applicationLaunched = true;
        }

        Send(application, Sel("setActivationPolicy:"), (IntPtr)MacObjcNames.ActivationPolicyAccessory);
        if (finishLaunching) Send(application, Sel("finishLaunching"));
        return application;
    }

    /// <summary>Posts an empty application-defined event so that <c>[NSApp run]</c> wakes up and sees a stop request.</summary>
    public static void PostWakeEvent(IntPtr application)
    {
        var pool = objc_autoreleasePoolPush();
        try
        {
            var nsEvent = SendOtherEvent(Class("NSEvent"), Sel("otherEventWithType:location:modifierFlags:timestamp:windowNumber:context:subtype:data1:data2:"),
                EventTypeApplicationDefined, 0, 0, 0, 0, 0, IntPtr.Zero, 0, 0, 0);
            if (nsEvent != IntPtr.Zero) Send(application, Sel("postEvent:atStart:"), nsEvent, (IntPtr)1);
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    public static bool IsMainThread => pthread_main_np() == 1;

    /// <summary>Queues <paramref name="action"/> on the main queue without waiting.</summary>
    public static void PostToMain(Action action)
    {
        var handle = GCHandle.Alloc(new MainWork(action));
        dispatch_async_f(MainQueue, GCHandle.ToIntPtr(handle), WorkPointer);
    }

    /// <summary>Runs <paramref name="action"/> on the main thread and waits for it. Throws <see cref="TimeoutException"/> when the main loop does not run it in time.</summary>
    public static void RunOnMain(Action action, TimeSpan timeout)
    {
        if (IsMainThread)
        {
            action();
            return;
        }

        var work = new MainWork(action);
        var handle = GCHandle.Alloc(work);
        dispatch_async_f(MainQueue, GCHandle.ToIntPtr(handle), WorkPointer);
        if (!work.Done.Wait(timeout)) throw new TimeoutException("The main run loop did not run the menu-bar work in time.");
        if (work.Error is { } error) throw new InvalidOperationException("The menu-bar work failed.", error);
    }
}