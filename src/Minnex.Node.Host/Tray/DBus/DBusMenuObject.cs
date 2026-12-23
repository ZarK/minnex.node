namespace Minnex.Node.Host.Tray.DBus;

/// <summary>
/// The <c>com.canonical.dbusmenu</c> object (version 3) that shows a <see cref="TrayMenuSnapshot"/>.
/// Item id 0 is the root, id 1 is the disabled status line, and every <see cref="TrayMenuItem.Id"/> keeps the same number across refreshes.
/// </summary>
public sealed class DBusMenuObject(string path, Action<string> activate) : DBusExportedObject(path)
{
    public const string MenuInterface = "com.canonical.dbusmenu";

    sealed class Node(int id)
    {
        public int Id { get; } = id;
        public List<KeyValuePair<string, DBusVariant>> Props { get; } = [];
        public List<Node> Children { get; } = [];
    }

    readonly object _gate = new();
    readonly Dictionary<string, int> _ids = [];
    readonly Dictionary<int, Node> _nodes = [];
    readonly Dictionary<int, string> _actions = [];
    int _nextId = 1;
    uint _revision;

    protected override string InterfaceName => MenuInterface;

    public uint Revision
    {
        get { lock (_gate) return _revision; }
    }

    /// <summary>The number of an item key, or <c>null</c> when the menu has no such item.</summary>
    public int? IdOf(string itemId)
    {
        lock (_gate) return _ids.TryGetValue(itemId, out var id) ? id : null;
    }

    /// <summary>Replaces the menu and returns the new revision.</summary>
    public uint Update(TrayMenuSnapshot snapshot)
    {
        lock (_gate)
        {
            var root = new Node(0);
            root.Props.Add(new("children-display", DBusVariant.String("submenu")));
            var nodes = new Dictionary<int, Node> { [0] = root };
            var actions = new Dictionary<int, string>();

            var status = new Node(IdFor("\0status"));
            status.Props.Add(new("label", DBusVariant.String(Escape(snapshot.StatusLine))));
            status.Props.Add(new("enabled", DBusVariant.Bool(false)));
            root.Children.Add(status);
            nodes[status.Id] = status;

            var separator = new Node(IdFor("\0separator"));
            separator.Props.Add(new("type", DBusVariant.String("separator")));
            root.Children.Add(separator);
            nodes[separator.Id] = separator;

            for (var i = 0; i < snapshot.Items.Count; i++)
            {
                var item = snapshot.Items[i];
                if (item.Id == TrayController.ActionQuit && i > 0)
                {
                    var quitSep = new Node(IdFor("\0quit-separator"));
                    quitSep.Props.Add(new("type", DBusVariant.String("separator")));
                    root.Children.Add(quitSep);
                    nodes[quitSep.Id] = quitSep;
                }
                AddItem(root, item, nodes, actions, 0);
            }

            _nodes.Clear();
            foreach (var pair in nodes) _nodes[pair.Key] = pair.Value;
            _actions.Clear();
            foreach (var pair in actions) _actions[pair.Key] = pair.Value;
            return ++_revision;
        }
    }

    int IdFor(string key)
    {
        if (!_ids.TryGetValue(key, out var id)) _ids[key] = id = _nextId++;
        return id;
    }

    void AddItem(Node parent, TrayMenuItem item, Dictionary<int, Node> nodes, Dictionary<int, string> actions, int depth)
    {
        if (depth > 8) return;
        var node = new Node(IdFor(item.Id));
        node.Props.Add(new("label", DBusVariant.String(Escape(item.Label))));
        node.Props.Add(new("enabled", DBusVariant.Bool(item.Enabled)));
        node.Props.Add(new("visible", DBusVariant.Bool(true)));
        var children = item.Children is { Count: > 0 } c ? c : null;
        switch (item.Kind)
        {
            case "toggle":
                node.Props.Add(new("toggle-type", DBusVariant.String("checkmark")));
                node.Props.Add(new("toggle-state", DBusVariant.Int32(item.Checked == true ? 1 : 0)));
                break;
            case "radio":
                node.Props.Add(new("toggle-type", DBusVariant.String("radio")));
                node.Props.Add(new("toggle-state", DBusVariant.Int32(item.Checked == true ? 1 : 0)));
                break;
        }

        if (item.Kind == "submenu" || children is not null)
            node.Props.Add(new("children-display", DBusVariant.String("submenu")));
        else
            actions[node.Id] = item.Id;

        parent.Children.Add(node);
        nodes[node.Id] = node;
        if (children is not null)
            foreach (var child in children) AddItem(node, child, nodes, actions, depth + 1);
    }

    // dbusmenu treats an underscore as the mnemonic marker; a literal underscore is written twice.
    static string Escape(string label) => label.Replace("_", "__", StringComparison.Ordinal);

    static DBusDict PropsOf(Node node, IReadOnlyCollection<string> names)
    {
        var dict = new DBusDict();
        foreach (var p in node.Props)
            if (names.Count == 0 || names.Contains(p.Key)) dict.Add(p.Key, p.Value);
        return dict;
    }

    static object[] LayoutOf(Node node, int depth, IReadOnlyCollection<string> names)
    {
        var children = new List<object>();
        if (depth != 0)
            foreach (var child in node.Children)
                children.Add(new DBusVariant("(ia{sv}av)", LayoutOf(child, depth < 0 ? -1 : depth - 1, names)));
        return [node.Id, PropsOf(node, names), children];
    }

    static List<string> Strings(object value) => ((List<object>)value).Select(o => (string)o).ToList();

    protected override IReadOnlyDictionary<string, DBusVariant> GetProperties() => new Dictionary<string, DBusVariant>
    {
        ["Version"] = DBusVariant.UInt32(3),
        ["TextDirection"] = DBusVariant.String("ltr"),
        ["Status"] = DBusVariant.String("normal"),
        ["IconThemePath"] = new("as", new List<object>()),
    };

    protected override DBusResult? HandleMethod(string member, string signature, DBusReader args)
    {
        switch (member)
        {
            case "GetLayout" when signature == "iias":
            {
                var parent = args.ReadInt32();
                var depth = args.ReadInt32();
                var names = Strings(args.ReadValue("as"));
                lock (_gate)
                {
                    if (_revision == 0 || !_nodes.TryGetValue(parent, out var node)) return DBusResult.InvalidArgs($"No menu item {parent}.");
                    var layout = LayoutOf(node, depth, names);
                    return DBusResult.Ok("u(ia{sv}av)", w => { w.WriteUInt32(_revision); w.WriteValue("(ia{sv}av)", layout); });
                }
            }
            case "GetGroupProperties" when signature == "aias":
            {
                var ids = ((List<object>)args.ReadValue("ai")).Select(o => (int)o).ToList();
                var names = Strings(args.ReadValue("as"));
                lock (_gate)
                {
                    var list = new List<object>();
                    var wanted = ids.Count == 0 ? _nodes.Keys.Order().ToList() : ids;
                    foreach (var id in wanted)
                        if (_nodes.TryGetValue(id, out var node)) list.Add(new object[] { id, PropsOf(node, names) });
                    return DBusResult.Ok("a(ia{sv})", w => w.WriteValue("a(ia{sv})", list));
                }
            }
            case "GetProperty" when signature == "is":
            {
                var id = args.ReadInt32();
                var name = args.ReadString();
                lock (_gate)
                {
                    if (!_nodes.TryGetValue(id, out var node)) return DBusResult.InvalidArgs($"No menu item {id}.");
                    foreach (var p in node.Props)
                        if (p.Key == name) return DBusResult.Ok("v", w => w.WriteVariant(p.Value));
                    return DBusResult.InvalidArgs($"No property {name} on item {id}.");
                }
            }
            case "Event" when signature == "isvu":
            {
                var id = args.ReadInt32();
                var eventId = args.ReadString();
                if (!HandleEvent(id, eventId)) return DBusResult.InvalidArgs($"No menu item {id}.");
                return DBusResult.Empty;
            }
            case "EventGroup" when signature == "a(isvu)":
            {
                var events = (List<object>)args.ReadValue("a(isvu)");
                var errors = new List<object>();
                foreach (var e in events)
                {
                    var f = (object[])e;
                    if (!HandleEvent((int)f[0], (string)f[1])) errors.Add((int)f[0]);
                }

                return DBusResult.Ok("ai", w => w.WriteValue("ai", errors));
            }
            case "AboutToShow" when signature == "i":
                args.ReadInt32();
                return DBusResult.Ok("b", w => w.WriteBool(false));
            case "AboutToShowGroup" when signature == "ai":
            {
                args.ReadValue("ai");
                return DBusResult.Ok("aiai", w =>
                {
                    w.WriteValue("ai", new List<object>());
                    w.WriteValue("ai", new List<object>());
                });
            }
            default:
                return null;
        }
    }

    bool HandleEvent(int id, string eventId)
    {
        string? action = null;
        lock (_gate)
        {
            if (!_nodes.ContainsKey(id)) return false;
            if (eventId == "clicked") _actions.TryGetValue(id, out action);
        }

        if (action is not null) activate(action);
        return true;
    }

    protected override string InterfaceXml => """
 <interface name="com.canonical.dbusmenu">
  <property name="Version" type="u" access="read"/>
  <property name="TextDirection" type="s" access="read"/>
  <property name="Status" type="s" access="read"/>
  <property name="IconThemePath" type="as" access="read"/>
  <method name="GetLayout"><arg type="i" name="parentId" direction="in"/><arg type="i" name="recursionDepth" direction="in"/><arg type="as" name="propertyNames" direction="in"/><arg type="u" name="revision" direction="out"/><arg type="(ia{sv}av)" name="layout" direction="out"/></method>
  <method name="GetGroupProperties"><arg type="ai" name="ids" direction="in"/><arg type="as" name="propertyNames" direction="in"/><arg type="a(ia{sv})" name="properties" direction="out"/></method>
  <method name="GetProperty"><arg type="i" name="id" direction="in"/><arg type="s" name="name" direction="in"/><arg type="v" name="value" direction="out"/></method>
  <method name="Event"><arg type="i" name="id" direction="in"/><arg type="s" name="eventId" direction="in"/><arg type="v" name="data" direction="in"/><arg type="u" name="timestamp" direction="in"/></method>
  <method name="EventGroup"><arg type="a(isvu)" name="events" direction="in"/><arg type="ai" name="idErrors" direction="out"/></method>
  <method name="AboutToShow"><arg type="i" name="id" direction="in"/><arg type="b" name="needUpdate" direction="out"/></method>
  <method name="AboutToShowGroup"><arg type="ai" name="ids" direction="in"/><arg type="ai" name="updatesNeeded" direction="out"/><arg type="ai" name="idErrors" direction="out"/></method>
  <signal name="ItemsPropertiesUpdated"><arg type="a(ia{sv})" name="updatedProps"/><arg type="a(ias)" name="removedProps"/></signal>
  <signal name="LayoutUpdated"><arg type="u" name="revision"/><arg type="i" name="parent"/></signal>
  <signal name="ItemActivationRequested"><arg type="i" name="id"/><arg type="u" name="timestamp"/></signal>
 </interface>

""";
}