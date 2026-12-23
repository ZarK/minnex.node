namespace Minnex.Node.Host.Tray.DBus;

/// <summary>The <c>org.kde.StatusNotifierItem</c> object: the tray icon, whose menu is a <c>com.canonical.dbusmenu</c> object.</summary>
public sealed class StatusNotifierItemObject : DBusExportedObject
{
    public const string ItemInterface = "org.kde.StatusNotifierItem";
    public static readonly int[] IconSizes = [22, 32, 48];

    readonly string _title;
    readonly string _menuPath;
    readonly List<object> _pixmaps;

    public StatusNotifierItemObject(string path, string title, string menuPath) : base(path)
    {
        _title = title;
        _menuPath = menuPath;
        _pixmaps = [];
        foreach (var size in IconSizes) _pixmaps.Add(new object[] { size, size, TrayIcon.RenderArgbBytes(size) });
    }

    protected override string InterfaceName => ItemInterface;

    protected override IReadOnlyDictionary<string, DBusVariant> GetProperties() => new Dictionary<string, DBusVariant>
    {
        ["Category"] = DBusVariant.String("ApplicationStatus"),
        ["Id"] = DBusVariant.String("minnex-node"),
        ["Title"] = DBusVariant.String(_title),
        ["Status"] = DBusVariant.String("Active"),
        ["WindowId"] = DBusVariant.Int32(0),
        ["IconName"] = DBusVariant.String(""),
        ["IconThemePath"] = DBusVariant.String(""),
        ["IconPixmap"] = new("a(iiay)", _pixmaps),
        ["OverlayIconName"] = DBusVariant.String(""),
        ["OverlayIconPixmap"] = new("a(iiay)", new List<object>()),
        ["AttentionIconName"] = DBusVariant.String(""),
        ["AttentionIconPixmap"] = new("a(iiay)", new List<object>()),
        ["AttentionMovieName"] = DBusVariant.String(""),
        ["ToolTip"] = new("(sa(iiay)ss)", new object[] { "", new List<object>(), _title, "" }),
        ["ItemIsMenu"] = DBusVariant.Bool(true),
        ["Menu"] = DBusVariant.ObjectPath(_menuPath),
    };

    // The click methods do nothing: ItemIsMenu is true, so the host shows the dbusmenu on every click.
    protected override DBusResult? HandleMethod(string member, string signature, DBusReader args) => member switch
    {
        "Activate" or "ContextMenu" or "SecondaryActivate" when signature == "ii" => DBusResult.Empty,
        "Scroll" when signature == "is" => DBusResult.Empty,
        _ => null,
    };

    protected override string InterfaceXml => """
 <interface name="org.kde.StatusNotifierItem">
  <property name="Category" type="s" access="read"/>
  <property name="Id" type="s" access="read"/>
  <property name="Title" type="s" access="read"/>
  <property name="Status" type="s" access="read"/>
  <property name="WindowId" type="i" access="read"/>
  <property name="IconName" type="s" access="read"/>
  <property name="IconThemePath" type="s" access="read"/>
  <property name="IconPixmap" type="a(iiay)" access="read"/>
  <property name="OverlayIconName" type="s" access="read"/>
  <property name="OverlayIconPixmap" type="a(iiay)" access="read"/>
  <property name="AttentionIconName" type="s" access="read"/>
  <property name="AttentionIconPixmap" type="a(iiay)" access="read"/>
  <property name="AttentionMovieName" type="s" access="read"/>
  <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
  <property name="ItemIsMenu" type="b" access="read"/>
  <property name="Menu" type="o" access="read"/>
  <method name="ContextMenu"><arg type="i" name="x" direction="in"/><arg type="i" name="y" direction="in"/></method>
  <method name="Activate"><arg type="i" name="x" direction="in"/><arg type="i" name="y" direction="in"/></method>
  <method name="SecondaryActivate"><arg type="i" name="x" direction="in"/><arg type="i" name="y" direction="in"/></method>
  <method name="Scroll"><arg type="i" name="delta" direction="in"/><arg type="s" name="orientation" direction="in"/></method>
  <signal name="NewTitle"/>
  <signal name="NewIcon"/>
  <signal name="NewAttentionIcon"/>
  <signal name="NewOverlayIcon"/>
  <signal name="NewToolTip"/>
  <signal name="NewStatus"><arg type="s" name="status"/></signal>
 </interface>

""";
}