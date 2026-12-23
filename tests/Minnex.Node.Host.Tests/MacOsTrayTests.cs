using System.Reflection;
using Minnex.Node.Host.Tray;
using Minnex.Node.Host.Tray.MacOs;
using Xunit;

namespace Minnex.Node.Host.Tests;

public sealed class MacOsTrayTests
{
    sealed class FakeBridge : IMacOsBridge
    {
        public bool WindowServer = true;
        public bool Pumping = true;
        public bool ThrowOnCreate;
        public bool NullItem;
        public readonly List<string> Calls = [];
        public int CreatedPngLength;
        public bool PngSignatureOk;
        public IReadOnlyList<MacMenuSpec>? LastSpec;
        public int Items, Removed;
        Action<int>? _click;

        public bool HasWindowServer() { Calls.Add("window-server"); return WindowServer; }
        public bool EnsureMainLoopPumping(TimeSpan timeout) { Calls.Add("pumping"); return Pumping; }
        public object? CreateStatusItem(byte[] iconPng, Action<int> onMenuClick)
        {
            Calls.Add("create");
            if (ThrowOnCreate) throw new InvalidOperationException("boom");
            if (NullItem) return null;
            CreatedPngLength = iconPng.Length;
            PngSignatureOk = iconPng.AsSpan(0, 8).SequenceEqual(MacObjcNames.PngSignature);
            _click = onMenuClick;
            Items++;
            return new object();
        }
        public void SetMenu(object statusItem, IReadOnlyList<MacMenuSpec> menu) { Calls.Add("menu"); LastSpec = menu; }
        public void RemoveStatusItem(object statusItem) { Calls.Add("remove"); Removed++; }
        public void Click(int tag) => _click!(tag);
    }

    sealed class FakeHost : IMacOsTrayHost
    {
        public TrayMenuSnapshot Menu = Sample("Minnex Node: Idle");
        public readonly List<string> Activated = [];
        public TaskCompletionSource<bool> Seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ThrowOnActivate;
        public TrayMenuSnapshot BuildMenu() => Menu;
        public Task ActivateAsync(string actionId)
        {
            Activated.Add(actionId);
            Seen.TrySetResult(true);
            return ThrowOnActivate ? Task.FromException(new InvalidOperationException("nope")) : Task.CompletedTask;
        }
        public event Action<TrayMenuSnapshot>? MenuChanged;
        public void Raise(TrayMenuSnapshot s) => MenuChanged?.Invoke(s);
        public bool HasSubscribers => MenuChanged is not null;
    }

    static TrayMenuSnapshot Sample(string status) => new(status, "idle",
    [
        new TrayMenuItem("pair", "Pair", "action"),
        new TrayMenuItem("pause", "Pause", "submenu", Checked: true, Children:
        [
            new TrayMenuItem("pause-1h", "1 hour", "radio", Checked: true),
            new TrayMenuItem("resume", "Resume", "action", Enabled: false),
        ]),
        new TrayMenuItem("toggle-autostart", "Autostart", "toggle", Checked: true),
    ]);

    static readonly MacOsTrayEnvironment Mac = new(true, null, null);

    static MacOsStatusItemTray Make(FakeBridge bridge, bool allow = true, MacOsTrayEnvironment? env = null) =>
        new(allow, env ?? Mac, bridge);

    [Fact]
    public void Menu_spec_maps_status_line_kinds_state_enabled_and_children()
    {
        var tags = new MacTagTable();
        var spec = MacMenuSpecBuilder.Build(Sample("Status"), tags);

        Assert.Equal("Status", spec[0].Title);
        Assert.False(spec[0].Enabled);
        Assert.Equal(0, spec[0].Tag);
        Assert.True(spec[1].IsSeparator);
        Assert.Equal("Pair", spec[2].Title);
        Assert.Equal(1, spec[2].Tag);
        var pause = spec[3];
        Assert.NotNull(pause.Children);
        Assert.Equal(MacMenuSpecBuilder.StateOff, pause.State);
        Assert.Equal(MacMenuSpecBuilder.StateOn, pause.Children![0].State);
        Assert.False(pause.Children[1].Enabled);
        Assert.True(spec[4].IsSeparator); // before the toggles
        Assert.Equal(MacMenuSpecBuilder.StateOn, spec[5].State);
        Assert.True(tags.TryResolve(spec[5].Tag, out var id));
        Assert.Equal("toggle-autostart", id);
        Assert.True(tags.TryResolve(pause.Children[1].Tag, out var child));
        Assert.Equal("resume", child);
        Assert.False(tags.TryResolve(999, out _));
    }

    [Fact]
    public void Objc_names_use_the_expected_encodings()
    {
        Assert.Equal("v@:@", MacObjcNames.MenuActionTypeEncoding);
        Assert.Equal("menuAction:", MacObjcNames.MenuActionSelector);
        Assert.Equal("MinnexNodeTrayTarget", MacObjcNames.TargetClass);
        Assert.Equal(1, MacObjcNames.ActivationPolicyAccessory);
        Assert.Equal(-1.0, MacObjcNames.VariableStatusItemLength);
    }

    [Theory]
    [InlineData(true, true, null, null, true)]
    [InlineData(false, true, null, null, false)]
    [InlineData(true, false, null, null, false)]
    [InlineData(true, true, "1.2.3.4 1 5.6.7.8 22", null, false)]
    [InlineData(true, true, null, "/dev/ttys001", false)]
    public void Availability_gate(bool isMac, bool allow, string? conn, string? tty, bool expected)
    {
        var result = MacOsAvailability.Decide(allow, new MacOsTrayEnvironment(isMac, conn, tty));
        Assert.Equal(expected, result.CanTry);
    }

    [Fact]
    public void Start_refresh_stop_and_start_again_drive_the_bridge()
    {
        var bridge = new FakeBridge();
        var host = new FakeHost();
        using var tray = Make(bridge);

        var started = tray.Start(host);
        Assert.True(started.Active);
        Assert.Equal("macos-nsstatusitem", started.Backend);
        Assert.Empty(started.Warnings);
        Assert.True(tray.IsActive);
        Assert.True(bridge.PngSignatureOk);
        Assert.True(bridge.CreatedPngLength > 8);
        Assert.Equal("Minnex Node: Idle", bridge.LastSpec![0].Title);

        host.Raise(Sample("Minnex Node: Running"));
        Assert.Equal("Minnex Node: Running", bridge.LastSpec![0].Title);
        Assert.Equal("Minnex Node: Running", tray.LastMenu!.StatusLine);
        tray.RefreshMenu(Sample("Again"));
        Assert.Equal("Again", bridge.LastSpec![0].Title);

        tray.Stop();
        Assert.False(tray.IsActive);
        Assert.Equal(1, bridge.Removed);
        Assert.False(host.HasSubscribers);
        tray.RefreshMenu(Sample("After stop"));
        Assert.Equal("Again", bridge.LastSpec![0].Title);

        Assert.True(tray.Start(host).Active);
        Assert.Equal(2, bridge.Items);
        tray.Stop();
        tray.Stop();
        Assert.Equal(2, bridge.Removed);
    }

    [Fact]
    public async Task Menu_click_reaches_the_controller_action_and_swallows_errors()
    {
        var bridge = new FakeBridge();
        var host = new FakeHost();
        using var tray = Make(bridge);
        tray.Start(host);
        var pair = bridge.LastSpec!.First(s => s.Title == "Pair").Tag;

        bridge.Click(pair);
        await host.Seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["pair"], host.Activated);

        host.ThrowOnActivate = true;
        host.Seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Click(pair);
        await host.Seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        bridge.Click(12345); // unknown tag is ignored
        Assert.Equal(2, host.Activated.Count);
    }

    [Fact]
    public void Non_macos_is_inactive_without_calling_the_bridge()
    {
        var bridge = new FakeBridge();
        using var tray = Make(bridge, env: new MacOsTrayEnvironment(false, null, null));
        var result = tray.Start(new FakeHost());
        Assert.False(result.Active);
        Assert.Equal("macos-headless-noop", result.Backend);
        Assert.Empty(result.Warnings);
        Assert.NotNull(result.Reason);
        Assert.Empty(bridge.Calls);
    }

    [Fact]
    public void Disallowed_adapter_and_remote_sessions_stay_inactive()
    {
        var bridge = new FakeBridge();
        using var off = Make(bridge, allow: false);
        Assert.False(off.Start(new FakeHost()).Active);
        using var ssh = Make(bridge, env: new MacOsTrayEnvironment(true, "x", null));
        Assert.False(ssh.Start(new FakeHost()).Active);
        Assert.Empty(bridge.Calls);
    }

    [Fact]
    public void No_window_server_or_no_pumping_main_loop_is_inactive_with_zero_warnings()
    {
        var noWindow = new FakeBridge { WindowServer = false };
        using var a = Make(noWindow);
        var ra = a.Start(new FakeHost());
        Assert.False(ra.Active);
        Assert.Empty(ra.Warnings);
        Assert.DoesNotContain("create", noWindow.Calls);

        var noLoop = new FakeBridge { Pumping = false };
        using var b = Make(noLoop);
        var started = DateTime.UtcNow;
        var rb = b.Start(new FakeHost());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        Assert.False(rb.Active);
        Assert.Equal("macos-headless-noop", rb.Backend);
        Assert.Empty(rb.Warnings);
        Assert.DoesNotContain("create", noLoop.Calls);

        var noApp = new FakeBridge { NullItem = true };
        using var c = Make(noApp);
        Assert.False(c.Start(new FakeHost()).Active);
    }

    [Fact]
    public void Bridge_that_throws_gives_inactive_without_exception()
    {
        var bridge = new FakeBridge { ThrowOnCreate = true };
        using var tray = Make(bridge);
        var result = tray.Start(new FakeHost());
        Assert.False(result.Active);
        Assert.Empty(result.Warnings);
        Assert.False(tray.IsActive);
        tray.Stop();
    }

    [Fact]
    public void Native_objc_msgSend_has_pointer_pair_overload_and_no_double_send_overloads()
    {
        var sendMethods = typeof(MacOsNative)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == nameof(MacOsNative.Send))
            .ToArray();

        Assert.Contains(sendMethods, m =>
            m.GetParameters().Select(p => p.ParameterType).SequenceEqual([typeof(IntPtr), typeof(IntPtr), typeof(IntPtr), typeof(IntPtr)]));

        Assert.DoesNotContain(sendMethods, m =>
            m.GetParameters().Any(p => p.ParameterType == typeof(double)));
    }

    [Fact]
    public void Default_adapter_off_macos_is_inactive()
    {
        if (OperatingSystem.IsMacOS()) return;
        using var tray = new MacOsStatusItemTray(true);
        Assert.False(tray.Start(new FakeHost()).Active);
        Assert.False(MacOsMainLoop.IsPumping);
        MacOsMainLoop.Run(); // returns at once outside macOS
        MacOsMainLoop.Stop();
    }
}