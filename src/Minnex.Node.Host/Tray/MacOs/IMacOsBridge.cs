namespace Minnex.Node.Host.Tray.MacOs;

/// <summary>
/// The AppKit calls the tray needs, in neutral form. The real implementation runs each call on the main thread.
/// A fake implementation records the calls for tests.
/// </summary>
internal interface IMacOsBridge
{
    /// <summary>True when a window server session exists, so that a menu bar can show.</summary>
    bool HasWindowServer();

    /// <summary>
    /// Waits until the main run loop handles work. Returns false when it does not within <paramref name="timeout"/>.
    /// </summary>
    bool EnsureMainLoopPumping(TimeSpan timeout);

    /// <summary>
    /// Makes the application an accessory (no Dock icon), adds the item to the menu bar and sets its icon.
    /// Returns an opaque handle, or null when the application object cannot be made.
    /// </summary>
    /// <param name="iconPng">The PNG bytes of the template icon.</param>
    /// <param name="onMenuClick">Called with the tag of each clicked menu entry.</param>
    object? CreateStatusItem(byte[] iconPng, Action<int> onMenuClick);

    /// <summary>Replaces the menu of the item.</summary>
    void SetMenu(object statusItem, IReadOnlyList<MacMenuSpec> menu);

    /// <summary>Removes the item from the menu bar and releases it.</summary>
    void RemoveStatusItem(object statusItem);
}

/// <summary>The names and type encodings of the Objective-C runtime that the tray uses.</summary>
internal static class MacObjcNames
{
    public const string TargetClass = "MinnexNodeTrayTarget";
    public const string MenuActionSelector = "menuAction:";
    /// <summary>void return, self, selector, one object argument.</summary>
    public const string MenuActionTypeEncoding = "v@:@";

    public const long ActivationPolicyAccessory = 1;
    public const double VariableStatusItemLength = -1.0;
    public const double IconPointSize = 18.0;
    public const int IconPixelSize = 32;
    public static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
}