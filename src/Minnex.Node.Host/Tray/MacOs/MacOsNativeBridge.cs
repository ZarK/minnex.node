using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Minnex.Node.Host.Tray.MacOs;

/// <summary>The real bridge. Each call runs on the main thread through the main dispatch queue.</summary>
[SupportedOSPlatform("macos")]
internal sealed class MacOsNativeBridge : IMacOsBridge
{
    static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(2);

    // The native side keeps a pointer to this delegate, so a static field keeps it alive.
    delegate void MenuActionImplementation(IntPtr self, IntPtr selector, IntPtr sender);
    static readonly MenuActionImplementation MenuActionCallback = OnMenuAction;
    static readonly object ClickGate = new();
    static Action<int>? s_onMenuClick;
    static IntPtr s_targetClass;

    sealed class StatusItemHandle
    {
        public IntPtr StatusItem;
        public IntPtr Target;
        public IntPtr Menu;
    }

    public bool HasWindowServer()
    {
        var session = MacOsNative.CGSessionCopyCurrentDictionary();
        if (session == IntPtr.Zero) return false;
        MacOsNative.CFRelease(session);
        return true;
    }

    public bool EnsureMainLoopPumping(TimeSpan timeout) => MacOsMainLoop.EnsurePumping(timeout);

    public object? CreateStatusItem(byte[] iconPng, Action<int> onMenuClick)
    {
        StatusItemHandle? handle = null;
        MacOsNative.RunOnMain(() => handle = CreateOnMain(iconPng, onMenuClick), CallTimeout);
        return handle;
    }

    public void SetMenu(object statusItem, IReadOnlyList<MacMenuSpec> menu)
    {
        var handle = (StatusItemHandle)statusItem;
        MacOsNative.RunOnMain(() => SetMenuOnMain(handle, menu), CallTimeout);
    }

    public void RemoveStatusItem(object statusItem)
    {
        var handle = (StatusItemHandle)statusItem;
        MacOsNative.RunOnMain(() => RemoveOnMain(handle), CallTimeout);
    }

    static StatusItemHandle? CreateOnMain(byte[] iconPng, Action<int> onMenuClick)
    {
        // Once per process: a second start (tray.enabled toggled) must not send finishLaunching again.
        var application = MacOsNative.EnsureApplication(finishLaunching: true);
        if (application == IntPtr.Zero) return null;

        var targetClass = EnsureTargetClass();
        lock (ClickGate) s_onMenuClick = onMenuClick;
        var target = MacOsNative.Send(MacOsNative.Send(targetClass, MacOsNative.Sel("alloc")), MacOsNative.Sel("init"));

        var statusBar = MacOsNative.Send(MacOsNative.Class("NSStatusBar"), MacOsNative.Sel("systemStatusBar"));
        var statusItem = MacOsNative.SendDouble(statusBar, MacOsNative.Sel("statusItemWithLength:"), MacObjcNames.VariableStatusItemLength);
        if (statusItem == IntPtr.Zero)
        {
            MacOsNative.Release(target);
            return null;
        }

        MacOsNative.Send(statusItem, MacOsNative.Sel("retain"));
        SetIcon(statusItem, iconPng);
        return new StatusItemHandle { StatusItem = statusItem, Target = target };
    }

    static void SetIcon(IntPtr statusItem, byte[] iconPng)
    {
        var pinned = GCHandle.Alloc(iconPng, GCHandleType.Pinned);
        try
        {
            var data = MacOsNative.Send(MacOsNative.Class("NSData"), MacOsNative.Sel("dataWithBytes:length:"), pinned.AddrOfPinnedObject(), (IntPtr)iconPng.Length);
            var image = MacOsNative.Send(MacOsNative.Send(MacOsNative.Class("NSImage"), MacOsNative.Sel("alloc")), MacOsNative.Sel("initWithData:"), data);
            if (image == IntPtr.Zero) return;
            MacOsNative.Send(image, MacOsNative.Sel("setTemplate:"), (IntPtr)1);
            MacOsNative.SendSize(image, MacOsNative.Sel("setSize:"), MacObjcNames.IconPointSize, MacObjcNames.IconPointSize);
            var button = MacOsNative.Send(statusItem, MacOsNative.Sel("button"));
            if (button != IntPtr.Zero) MacOsNative.Send(button, MacOsNative.Sel("setImage:"), image);
            MacOsNative.Release(image);
        }
        finally
        {
            pinned.Free();
        }
    }

    static IntPtr EnsureTargetClass()
    {
        if (s_targetClass != IntPtr.Zero) return s_targetClass;
        var existing = MacOsNative.Class(MacObjcNames.TargetClass);
        if (existing != IntPtr.Zero) return s_targetClass = existing;

        var created = MacOsNative.objc_allocateClassPair(MacOsNative.Class("NSObject"), MacObjcNames.TargetClass, 0);
        if (created == IntPtr.Zero) throw new InvalidOperationException("The menu target class could not be made.");
        var implementation = Marshal.GetFunctionPointerForDelegate(MenuActionCallback);
        if (!MacOsNative.class_addMethod(created, MacOsNative.Sel(MacObjcNames.MenuActionSelector), implementation, MacObjcNames.MenuActionTypeEncoding))
            throw new InvalidOperationException("The menu action method could not be added.");
        MacOsNative.objc_registerClassPair(created);
        return s_targetClass = created;
    }

    static void OnMenuAction(IntPtr self, IntPtr selector, IntPtr sender)
    {
        var pool = MacOsNative.objc_autoreleasePoolPush();
        try
        {
            var tag = (int)MacOsNative.SendInt(sender, MacOsNative.Sel("tag"));
            Action<int>? callback;
            lock (ClickGate) callback = s_onMenuClick;
            callback?.Invoke(tag);
        }
        catch (Exception)
        {
            // An exception must not cross into the native caller.
        }
        finally
        {
            MacOsNative.objc_autoreleasePoolPop(pool);
        }
    }

    static void SetMenuOnMain(StatusItemHandle handle, IReadOnlyList<MacMenuSpec> specs)
    {
        var menu = BuildMenu(specs, handle.Target);
        MacOsNative.Send(handle.StatusItem, MacOsNative.Sel("setMenu:"), menu);
        MacOsNative.Release(handle.Menu);
        handle.Menu = menu;
    }

    /// <summary>Returns an owned NSMenu (retain count 1).</summary>
    static IntPtr BuildMenu(IReadOnlyList<MacMenuSpec> specs, IntPtr target)
    {
        var menu = MacOsNative.Send(MacOsNative.Send(MacOsNative.Class("NSMenu"), MacOsNative.Sel("alloc")), MacOsNative.Sel("initWithTitle:"), MacOsNative.NSString(string.Empty));
        MacOsNative.Send(menu, MacOsNative.Sel("setAutoenablesItems:"), (IntPtr)0);
        foreach (var spec in specs)
        {
            if (spec.IsSeparator)
            {
                MacOsNative.Send(menu, MacOsNative.Sel("addItem:"), MacOsNative.Send(MacOsNative.Class("NSMenuItem"), MacOsNative.Sel("separatorItem")));
                continue;
            }

            var clickable = spec.Tag != 0 && spec.Children is null;
            var action = clickable ? MacOsNative.Sel(MacObjcNames.MenuActionSelector) : IntPtr.Zero;
            var item = MacOsNative.Send(
                MacOsNative.Send(MacOsNative.Class("NSMenuItem"), MacOsNative.Sel("alloc")),
                MacOsNative.Sel("initWithTitle:action:keyEquivalent:"),
                MacOsNative.NSString(spec.Title), action, MacOsNative.NSString(string.Empty));
            MacOsNative.Send(item, MacOsNative.Sel("setTag:"), (IntPtr)spec.Tag);
            MacOsNative.Send(item, MacOsNative.Sel("setEnabled:"), (IntPtr)(spec.Enabled ? 1 : 0));
            MacOsNative.Send(item, MacOsNative.Sel("setState:"), (IntPtr)spec.State);
            if (clickable) MacOsNative.Send(item, MacOsNative.Sel("setTarget:"), target);
            if (spec.Children is { } children)
            {
                var submenu = BuildMenu(children, target);
                MacOsNative.Send(item, MacOsNative.Sel("setSubmenu:"), submenu);
                MacOsNative.Release(submenu);
            }

            MacOsNative.Send(menu, MacOsNative.Sel("addItem:"), item);
            MacOsNative.Release(item);
        }

        return menu;
    }

    static void RemoveOnMain(StatusItemHandle handle)
    {
        if (handle.StatusItem != IntPtr.Zero)
        {
            var statusBar = MacOsNative.Send(MacOsNative.Class("NSStatusBar"), MacOsNative.Sel("systemStatusBar"));
            MacOsNative.Send(statusBar, MacOsNative.Sel("removeStatusItem:"), handle.StatusItem);
            MacOsNative.Release(handle.StatusItem);
            handle.StatusItem = IntPtr.Zero;
        }

        MacOsNative.Release(handle.Menu);
        handle.Menu = IntPtr.Zero;
        MacOsNative.Release(handle.Target);
        handle.Target = IntPtr.Zero;
        lock (ClickGate) s_onMenuClick = null;
    }
}