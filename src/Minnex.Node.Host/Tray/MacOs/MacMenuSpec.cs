namespace Minnex.Node.Host.Tray.MacOs;

/// <summary>One entry of the neutral menu description that the macOS bridge turns into <c>NSMenuItem</c> objects.</summary>
/// <param name="Title">The text of the entry. Empty for a separator.</param>
/// <param name="Tag">The number that comes back when the user clicks the entry. 0 means the entry cannot be clicked.</param>
/// <param name="Enabled">False greys the entry out.</param>
/// <param name="State">1 shows a check mark (NSControlStateValueOn), 0 shows none.</param>
/// <param name="IsSeparator">True for a separator line.</param>
/// <param name="Children">The entries of a submenu, or null.</param>
internal sealed record MacMenuSpec(
    string Title,
    int Tag,
    bool Enabled,
    int State,
    bool IsSeparator = false,
    IReadOnlyList<MacMenuSpec>? Children = null)
{
    public static MacMenuSpec Separator { get; } = new(string.Empty, 0, false, 0, true);
}

/// <summary>Maps the number of a clicked menu entry back to the tray action id.</summary>
internal sealed class MacTagTable
{
    readonly Dictionary<int, string> _byTag = [];

    public int Count => _byTag.Count;

    /// <summary>Gives the action id the next free number (from 1) and returns the number.</summary>
    public int Assign(string actionId)
    {
        var tag = _byTag.Count + 1;
        _byTag[tag] = actionId;
        return tag;
    }

    public bool TryResolve(int tag, out string actionId)
    {
        if (_byTag.TryGetValue(tag, out var id))
        {
            actionId = id;
            return true;
        }

        actionId = string.Empty;
        return false;
    }
}

/// <summary>Maps a <see cref="TrayMenuSnapshot"/> to a <see cref="MacMenuSpec"/> tree.</summary>
internal static class MacMenuSpecBuilder
{
    public const int StateOff = 0;
    public const int StateOn = 1;

    /// <summary>The first entry is the status line. It is greyed out and cannot be clicked.</summary>
    public static IReadOnlyList<MacMenuSpec> Build(TrayMenuSnapshot snapshot, MacTagTable tags)
    {
        var result = new List<MacMenuSpec>
        {
            new(snapshot.StatusLine, 0, false, StateOff),
            MacMenuSpec.Separator,
        };

        string? previousKind = null;
        foreach (var item in snapshot.Items)
        {
            if (previousKind is not null && IsToggle(previousKind) != IsToggle(item.Kind))
                result.Add(MacMenuSpec.Separator);
            result.Add(Map(item, tags));
            previousKind = item.Kind;
        }

        return result;
    }

    static bool IsToggle(string kind) => string.Equals(kind, "toggle", StringComparison.OrdinalIgnoreCase);

    static MacMenuSpec Map(TrayMenuItem item, MacTagTable tags)
    {
        var tag = tags.Assign(item.Id);
        var state = item.Checked == true ? StateOn : StateOff;
        var isSubmenu = item.Children is { Count: > 0 } || string.Equals(item.Kind, "submenu", StringComparison.OrdinalIgnoreCase);
        if (!isSubmenu) return new MacMenuSpec(item.Label, tag, item.Enabled, state);

        var children = (item.Children ?? []).Select(child => Map(child, tags)).ToList();
        // The parent of a submenu only opens the submenu. Its own check mark would be a second signal for the same fact.
        return new MacMenuSpec(item.Label, tag, item.Enabled, StateOff, Children: children);
    }
}