using System.Text;

namespace Tjalve.Minnex.Storage;

/// <summary>
/// Path rules of one platform family, independent of the OS that runs the code: Windows paths ("win32") or POSIX
/// paths (every other platform). The contract fixtures give Windows, macOS and Linux paths to every implementation,
/// so these rules follow the Node.js path module that the reference implementation uses.
/// </summary>
internal sealed class PlatformPath
{
    public static readonly PlatformPath Win32 = new(windows: true);
    public static readonly PlatformPath Posix = new(windows: false);

    PlatformPath(bool windows) => IsWindows = windows;

    public bool IsWindows { get; }

    public char Separator => IsWindows ? '\\' : '/';

    public static PlatformPath For(string platform) => platform == "win32" ? Win32 : Posix;

    public bool IsSeparator(char c) => c == '/' || (IsWindows && c == '\\');

    /// <summary>
    /// Absolute in the sense of the storage contract. On Windows a drive with a separator ("C:\") or a UNC path
    /// ("\\server"); a path rooted without a drive ("\foo") or a drive-relative path ("D:foo") is not absolute.
    /// </summary>
    public bool IsAbsolute(string value)
    {
        if (IsWindows)
        {
            if (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && IsSeparator(value[2])) return true;
            return value.Length >= 3 && IsSeparator(value[0]) && IsSeparator(value[1]) && !IsSeparator(value[2]);
        }

        return value.StartsWith('/');
    }

    /// <summary>The root of a path as path.parse gives it: "C:\", "\\server\share\", "\", "C:", "/" or "".</summary>
    public string Root(string value) => ParseRoot(value).Text;

    (string Text, int Length, bool Absolute) ParseRoot(string value)
    {
        if (!IsWindows)
        {
            return value.StartsWith('/') ? ("/", 1, true) : ("", 0, false);
        }

        var length = value.Length;
        if (length == 0) return ("", 0, false);
        if (IsSeparator(value[0]))
        {
            if (length >= 2 && IsSeparator(value[1]))
            {
                // A UNC root: \\server\share, also \\?\UNC and other device roots.
                var j = 2;
                while (j < length && IsSeparator(value[j])) j++;
                var serverStart = j;
                while (j < length && !IsSeparator(value[j])) j++;
                var server = value[serverStart..j];
                if (server.Length > 0 && j < length)
                {
                    while (j < length && IsSeparator(value[j])) j++;
                    var shareStart = j;
                    while (j < length && !IsSeparator(value[j])) j++;
                    var share = value[shareStart..j];
                    if (share.Length > 0)
                    {
                        var more = j < length;
                        return ($@"\\{server}\{share}" + (more ? @"\" : ""), more ? j + 1 : j, true);
                    }
                }

                return ($@"\\{server}" + (server.Length > 0 ? @"\" : ""), Math.Min(j + 1, length), true);
            }

            return (@"\", 1, true);
        }

        if (length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':')
        {
            return length >= 3 && IsSeparator(value[2]) ? (value[..2] + @"\", 3, true) : (value[..2], 2, false);
        }

        return ("", 0, false);
    }

    /// <summary>path.normalize: one separator between segments, "." and ".." resolved, a trailing separator kept.</summary>
    public string Normalize(string value)
    {
        if (value.Length == 0) return ".";
        var (root, rootLength, absolute) = ParseRoot(value);
        var tail = value[rootLength..];
        var parts = new List<string>();
        foreach (var part in tail.Split(IsWindows ? ['\\', '/'] : ['/']))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
                else if (!absolute) parts.Add("..");
                continue;
            }

            parts.Add(part);
        }

        var joined = string.Join(Separator, parts);
        if (joined.Length == 0)
        {
            return root.Length > 0 ? root : ".";
        }

        var trailing = tail.Length > 0 && IsSeparator(tail[^1]);
        return root + joined + (trailing ? Separator.ToString() : "");
    }

    /// <summary>path.join: the parts joined with the separator, then normalized.</summary>
    public string Join(params string[] parts)
    {
        var builder = new StringBuilder();
        foreach (var part in parts)
        {
            if (part.Length == 0) continue;
            if (builder.Length > 0) builder.Append(Separator);
            builder.Append(part);
        }

        return builder.Length == 0 ? "." : Normalize(builder.ToString());
    }

    /// <summary>Normalized, with no trailing separator after the root.</summary>
    public string Clean(string value)
    {
        var output = Normalize(value);
        var root = Root(output);
        while (output.Length > root.Length && IsSeparator(output[^1]))
        {
            output = output[..^1];
        }

        return output;
    }

    /// <summary>The segments of the cleaned path: "C:\Users\ada" is ["C:", "Users", "ada"], "\\nas\home\x" is ["nas", "home", "x"].</summary>
    public string[] Segments(string value) =>
        Clean(value).Split(IsWindows ? ['\\', '/'] : ['/'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Whether <paramref name="child"/> is <paramref name="parent"/> or below it, compared without case.</summary>
    public bool IsInside(string child, string parent)
    {
        var c = Segments(child);
        var r = Segments(parent);
        if (r.Length == 0 || r.Length > c.Length) return false;
        for (var i = 0; i < r.Length; i++)
        {
            if (!string.Equals(r[i].ToLowerInvariant(), c[i].ToLowerInvariant(), StringComparison.Ordinal)) return false;
        }

        return true;
    }

    /// <summary>path.dirname: the folder that holds a path; the root for the root itself.</summary>
    public string Dirname(string value)
    {
        var (root, rootLength, _) = ParseRoot(value);
        var end = value.Length;
        while (end > rootLength && IsSeparator(value[end - 1])) end--;
        if (end <= rootLength) return root.Length > 0 ? root : ".";
        var i = end - 1;
        while (i >= rootLength && !IsSeparator(value[i])) i--;
        if (i < rootLength) return root.Length > 0 ? root : ".";
        while (i > rootLength && IsSeparator(value[i - 1])) i--;
        return i <= rootLength ? (root.Length > 0 ? root : ".") : value[..i];
    }

    /// <summary>path.basename: the last segment.</summary>
    public string Basename(string value)
    {
        var (_, rootLength, _) = ParseRoot(value);
        var end = value.Length;
        while (end > rootLength && IsSeparator(value[end - 1])) end--;
        var i = end - 1;
        while (i >= rootLength && !IsSeparator(value[i])) i--;
        return value[(i + 1)..end];
    }
}
