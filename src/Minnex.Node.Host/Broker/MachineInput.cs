using System.Runtime.InteropServices;

namespace Minnex.Node.Host.Broker;

/// <summary>
/// How long the person has not used the keyboard or mouse, for the idle lane (scheduler note, 3.2). Windows reads
/// it with GetLastInputInfo. On macOS and Linux Node does not read it yet, so idle work waits there (null).
/// </summary>
public static class MachineInput
{
    public static TimeSpan? IdleFor()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return null;
        var now = unchecked((uint)Environment.TickCount);
        return TimeSpan.FromMilliseconds(unchecked(now - info.Time));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    static extern bool GetLastInputInfo(ref LastInputInfo info);
}
