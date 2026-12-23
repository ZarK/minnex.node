using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.NamedPipes;
using Microsoft.Win32.SafeHandles;

namespace Minnex.Node.Host.Transports;

/// <summary>
/// HTTP/1.1 on the named pipe <c>\\.\pipe\minnex-node-&lt;32 lowercase hex&gt;</c> (node-api.md, Transport).
/// <list type="bullet">
/// <item>Each start has a new name from 128 random bits, so another account cannot make the pipe first while Node is stopped.</item>
/// <item>Node creates the first instance of the name; when the name exists, the start fails and <see cref="NodeLauncher"/> tries a new name.</item>
/// <item>The access list denies the Network group (S-1-5-2) and then allows only the current account, and every instance
/// has <c>PIPE_REJECT_REMOTE_CLIENTS</c>. So a caller from another computer over SMB is refused, also as the same account.</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NamedPipeTransport(string pipeName) : INodeTransport
{
    public const string NamePrefix = "minnex-node-";

    /// <summary>The SID of the Network group: callers that signed in over the network.</summary>
    public static readonly SecurityIdentifier NetworkSid = new(WellKnownSidType.NetworkSid, null);

    public string Kind => "pipe";

    public string PipeName { get; } = pipeName;

    /// <summary>The pipe path for the app record and for clients.</summary>
    public string PipePath => $@"\\.\pipe\{PipeName}";

    /// <summary>A new pipe name: <c>minnex-node-</c> and 128 bits of the OS random number generator as 32 lowercase hex.</summary>
    public static string NewPipeName() => NamePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The access list of every pipe instance: deny the Network group, allow the current account, nothing inherited.</summary>
    public static PipeSecurity CreateSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The current account has no SID.");
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    public void Configure(WebApplicationBuilder builder)
    {
        var security = CreateSecurity().GetSecurityDescriptorBinaryForm();
        builder.WebHost.UseNamedPipes(pipes =>
        {
            pipes.CurrentUserOnly = true;
            pipes.CreateNamedPipeServerStream = context => CreateInstance(context, security);
        });
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenNamedPipe(PipeName, listen => listen.Protocols = HttpProtocols.Http1));
    }

    public void UseChecks(WebApplication app) { }

    public NodeEndpoint Started(WebApplication app) => new(Socket: PipePath);

    public void Stopped() { }

    const int PipeAccessDuplex = 0x3;
    const int PipeRejectRemoteClients = 0x8;
    const int PipeUnlimitedInstances = 255;
    const int ErrorAccessDenied = 5;
    const int ErrorPipeBusy = 231;

    /// <summary>
    /// Creates one instance with <c>CreateNamedPipeW</c>, because <see cref="NamedPipeServerStream"/> cannot set
    /// <c>PIPE_REJECT_REMOTE_CLIENTS</c>. The options of Kestrel (asynchronous, first instance) map to the same flags.
    /// </summary>
    static NamedPipeServerStream CreateInstance(CreateNamedPipeServerStreamContext context, byte[] securityDescriptor)
    {
        var pipePath = $@"\\.\pipe\{context.NamedPipeEndPoint.PipeName}";
        var options = (int)(context.PipeOptions & (PipeOptions.Asynchronous | PipeOptions.WriteThrough | PipeOptions.FirstPipeInstance));
        var handle = GCHandle.Alloc(securityDescriptor, GCHandleType.Pinned);
        SafePipeHandle pipe;
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = handle.AddrOfPinnedObject(),
                InheritHandle = 0,
            };
            pipe = CreateNamedPipeW(pipePath, PipeAccessDuplex | options, PipeRejectRemoteClients,
                PipeUnlimitedInstances, 0, 0, 0, ref attributes);
        }
        finally
        {
            handle.Free();
        }
        if (pipe.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            pipe.Dispose();
            // The first instance fails with access denied when another process made the name first (with any
            // instance limit), and with pipe busy when that process allowed only its own instances.
            if ((context.PipeOptions & PipeOptions.FirstPipeInstance) != 0 && error is ErrorAccessDenied or ErrorPipeBusy)
                throw new AddressInUseException($"The pipe {pipePath} exists.");
            throw new IOException($"Cannot make the pipe {pipePath}: {new Win32Exception(error).Message}", new Win32Exception(error));
        }
        return new NamedPipeServerStream(PipeDirection.InOut, isAsync: (context.PipeOptions & PipeOptions.Asynchronous) != 0,
            isConnected: false, pipe);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes
    {
        public int Length;
        public nint SecurityDescriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafePipeHandle CreateNamedPipeW(
        string name, int openMode, int pipeMode, int maxInstances, int outBufferSize, int inBufferSize,
        int defaultTimeout, ref SecurityAttributes securityAttributes);
}
