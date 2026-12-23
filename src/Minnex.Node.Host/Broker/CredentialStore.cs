using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Minnex.Node.Host.Broker;

/// <summary>
/// Where Node keeps the API keys of backends: the OS credential store, never settings.json (node-api.md, Backends).
/// Each key is named <c>minnex-node/&lt;8 hex of the data folder&gt;/&lt;backend id&gt;</c>, so a test Node with its own data
/// folder never reads or replaces the keys of the user's Node.
/// </summary>
public interface ICredentialStore
{
    /// <summary>What the store is, for the status and errors: "Windows Credential Manager", "macOS keychain", ...</summary>
    string Name { get; }

    void Set(string name, string secret);

    string? Get(string name);

    void Delete(string name);
}

public sealed class CredentialStoreException(string message) : Exception(message);

public static class CredentialStores
{
    /// <summary>The store of this OS.</summary>
    public static ICredentialStore ForThisMachine() =>
        OperatingSystem.IsWindows() ? new WindowsCredentialStore()
        : OperatingSystem.IsMacOS() ? new MacKeychainStore()
        : new SecretToolStore();

    public static string KeyName(string dataDir, string backendId)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDir))))[..8];
        return $"minnex-node/{hash}/{backendId}";
    }
}

/// <summary>Keys in memory only, for tests.</summary>
public sealed class MemoryCredentialStore : ICredentialStore
{
    readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);

    public string Name => "memory";

    public void Set(string name, string secret)
    {
        lock (_keys) _keys[name] = secret;
    }

    public string? Get(string name)
    {
        lock (_keys) return _keys.GetValueOrDefault(name);
    }

    public void Delete(string name)
    {
        lock (_keys) _keys.Remove(name);
    }
}

/// <summary>The Windows Credential Manager: generic credentials of the current user (CredWriteW, CredReadW, CredDeleteW).</summary>
public sealed class WindowsCredentialStore : ICredentialStore
{
    const int CredTypeGeneric = 1;
    const int CredPersistLocalMachine = 2;
    const int ErrorNotFound = 1168;

    public string Name => "Windows Credential Manager";

    public void Set(string name, string secret)
    {
        var blob = Encoding.UTF8.GetBytes(secret);
        var pinned = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var credential = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = name,
                CredentialBlobSize = blob.Length,
                CredentialBlob = pinned.AddrOfPinnedObject(),
                // Local machine: the key stays on this computer and does not roam with the profile.
                Persist = CredPersistLocalMachine,
                UserName = "minnex-node",
            };
            if (!CredWrite(ref credential, 0))
                throw new CredentialStoreException($"The Windows Credential Manager did not store the key (error {Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
            pinned.Free();
        }
    }

    public string? Get(string name)
    {
        if (!CredRead(name, CredTypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorNotFound ? null : throw new CredentialStoreException($"The Windows Credential Manager did not read the key (error {error}).");
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0) return "";
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            var secret = Encoding.UTF8.GetString(bytes);
            CryptographicOperations.ZeroMemory(bytes);
            return secret;
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void Delete(string name)
    {
        if (!CredDelete(name, CredTypeGeneric, 0) && Marshal.GetLastWin32Error() is var error && error != ErrorNotFound)
            throw new CredentialStoreException($"The Windows Credential Manager did not remove the key (error {error}).");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    static extern void CredFree(IntPtr buffer);
}

/// <summary>
/// The macOS login keychain through <c>security</c>. The key goes to <c>security</c> on its standard input, never
/// on its command line, so other processes cannot read it from the process list.
/// </summary>
public sealed class MacKeychainStore : ICredentialStore
{
    public string Name => "macOS keychain";

    // The command goes to "security -i" on its standard input, so the key is on no command line. A failed command
    // prints to standard error; security -i itself still exits 0.
    public void Set(string name, string secret)
    {
        var (code, _, error) = ExecWithError("/usr/bin/security", ["-i"], $"add-generic-password -U -a minnex-node -s {Quote(name)} -w {Quote(secret)}" + (char)10);
        if (code != 0 || error.Trim().Length > 0) throw new CredentialStoreException($"The macOS keychain did not store the key: {error.Trim()}");
    }

    static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public string? Get(string name)
    {
        var (code, output) = Exec(["find-generic-password", "-a", "minnex-node", "-s", name, "-w"], null);
        return code == 0 ? output.TrimEnd('\n') : code == 44 ? null : throw new CredentialStoreException($"The macOS keychain did not read the key (security exit {code}).");
    }

    public void Delete(string name)
    {
        var (code, _) = Exec(["delete-generic-password", "-a", "minnex-node", "-s", name], null);
        if (code is not (0 or 44)) throw new CredentialStoreException($"The macOS keychain did not remove the key (security exit {code}).");
    }

    internal static (int Code, string Output) Exec(string program, string[] args, string? input)
    {
        var (code, output, _) = ExecWithError(program, args, input);
        return (code, output);
    }

    internal static (int Code, string Output, string Error) ExecWithError(string program, string[] args, string? input)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new CredentialStoreException($"{program} did not start.");
        if (input is not null) process.StandardInput.Write(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error);
    }

    static (int Code, string Output) Exec(string[] args, string? input) => Exec("/usr/bin/security", args, input);
}

/// <summary>The Secret Service of the Linux desktop (GNOME Keyring, KWallet) through <c>secret-tool</c>; the key goes on standard input.</summary>
public sealed class SecretToolStore : ICredentialStore
{
    public string Name => "Secret Service (secret-tool)";

    public void Set(string name, string secret)
    {
        var (code, _) = Exec(["store", "--label", name, "service", "minnex-node", "key", name], secret);
        if (code != 0) throw new CredentialStoreException($"secret-tool did not store the key (exit {code}). Install libsecret-tools and a Secret Service.");
    }

    public string? Get(string name)
    {
        var (code, output) = Exec(["lookup", "service", "minnex-node", "key", name], null);
        return code == 0 ? output.TrimEnd('\n') : null;
    }

    public void Delete(string name) => Exec(["clear", "service", "minnex-node", "key", name], null);

    static (int Code, string Output) Exec(string[] args, string? input)
    {
        try
        {
            return MacKeychainStore.Exec("secret-tool", args, input);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new CredentialStoreException("secret-tool is not installed, so Minnex Node cannot keep API keys. Install libsecret-tools.");
        }
    }
}
