using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace GEXMaestroBridgeService;

internal sealed record LocalHidClient(string Path, byte[] Digest, bool RequiresAdministrator);

internal sealed class LocalHidOptions
{
    internal const string InstalledClientKey = @"SOFTWARE\EMCS\GremlinEx\MaestroHidClients";

    public string ClientPath { get; set; } = "";
    public string ClientSha256 { get; set; } = "";
    public string DebugClientPath { get; set; } = "";
    public string DebugClientSha256 { get; set; } = "";
    public bool EnableControllerTraffic { get; set; }

    public IReadOnlyList<LocalHidClient> Validate()
    {
        var clients = new List<LocalHidClient>(2);
        if (ClientPath.Length != 0 || ClientSha256.Length != 0)
            clients.Add(ValidateClient(ClientPath, ClientSha256, "GremlinEx.exe", requiresAdministrator: false));
        if (DebugClientPath.Length != 0 || DebugClientSha256.Length != 0)
            clients.Add(ValidateClient(DebugClientPath, DebugClientSha256, "python.exe", requiresAdministrator: true));
        return clients;
    }

    internal static LocalHidClient? ReadInstalledClient(string path)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(InstalledClientKey);
        return ParseInstalledClient(path, key?.GetValue(path));
    }

    internal static LocalHidClient? ParseInstalledClient(string path, object? value)
    {
        if (value is not string[] { Length: 2 } entry || entry[1] is not ("standard" or "administrator"))
            return null;
        try
        {
            return ValidateClient(path, entry[0], "GremlinEx.exe", entry[1] == "administrator");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return null;
        }
    }

    private static LocalHidClient ValidateClient(string path, string digest, string fileName, bool requiresAdministrator)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !Path.GetFileName(path).Equals(fileName, StringComparison.OrdinalIgnoreCase) || digest.Length != 64)
            throw new ArgumentException($"LocalHid requires an absolute local {fileName} path and a SHA-256 digest.");
        return new LocalHidClient(Path.GetFullPath(path), Convert.FromHexString(digest), requiresAdministrator);
    }
}

internal sealed class LocalHidPipe(IReadOnlyList<LocalHidClient> clients, ILogger<LocalHidPipe> logger,
    Func<ILocalHidSession>? createSession, TaskCompletionSource<CommandRouter>? localRouter, bool mock)
    : BackgroundService
{
    internal const string PipeName = "GEXMaestroBridge.LocalHid.v2";
    internal const string PipeAcl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x12019b;;;IU)";
    private const byte ControllerRequest = 6;
    private const int ControllerFrameLimit = 4096;
    private static readonly byte[] Ready = [LocalHidProtocol.Version];
    private static readonly byte[] Ok = [0];
    private static readonly byte[] Error = [1];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            string name = mock ? $"{PipeName}.mock.{Environment.ProcessId}" : PipeName;
            using var pipe = mock
                ? new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Message,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly)
                : CreatePipe();
            logger.LogInformation("Local HID pipe listening at {PipeName}", name);
            while (!stoppingToken.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(stoppingToken);
                try
                {
                    if (mock || IsTrustedClient(pipe.SafePipeHandle))
                        await ServeAsync(pipe, stoppingToken);
                }
                catch (IOException ex)
                {
                    logger.LogDebug(ex, "Local HID client disconnected");
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
                {
                    logger.LogWarning(ex, "Local HID report failed");
                }
                finally
                {
                    pipe.Disconnect();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
        {
            logger.LogError(ex, "Local HID pipe stopped");
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        pipe.ReadMode = PipeTransmissionMode.Message;
        await pipe.WriteAsync(Ready, token);
        logger.LogInformation("Local HID handshake accepted (protocol {Protocol})", LocalHidProtocol.Version);
        ILocalHidSession? devices = null;
        var buffer = new byte[localRouter is null ? LocalHidProtocol.MaxReportLength : ControllerFrameLimit];
        try
        {
            while (true)
            {
                int count = await pipe.ReadAsync(buffer, token);
                if (count == 0) return;
                byte[]? reply = null;
                if (pipe.IsMessageComplete)
                {
                    if (buffer[0] == ControllerRequest && localRouter is not null)
                        reply = await DispatchControllerAsync(buffer.AsMemory(1, count - 1), token);
                    else if (createSession is not null && count <= LocalHidProtocol.MaxReportLength &&
                        LocalHidProtocol.Dispatch(buffer.AsSpan(0, count), devices ??= createSession()))
                        reply = Ok;
                }
                await pipe.WriteAsync(reply ?? Error, token);
                if (reply is null) return;
            }
        }
        finally { devices?.Dispose(); }
    }

    private async Task<byte[]?> DispatchControllerAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        IReadOnlyList<OscMessage> commands;
        try { commands = OscCodec.Decode(payload.ToArray()); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException) { return null; }
        var router = await localRouter!.Task.WaitAsync(token);
        return router.HandleLocalControls(commands);
    }

    private bool IsTrustedClient(SafePipeHandle pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe, out uint pid) || pid == 0 ||
            !GetNamedPipeClientSessionId(pipe, out uint session) || session == 0)
            return false;
        try
        {
            using var process = Process.GetProcessById(checked((int)pid));
            if (process.MainModule?.FileName is not string image || process.SessionId != session)
                return false;
            string path = Path.GetFullPath(image);
            // Look up the installed fingerprint on each connection so upgrades and uninstalls take effect.
            var client = LocalHidOptions.ReadInstalledClient(path) ??
                clients.FirstOrDefault(candidate => string.Equals(candidate.Path, path, StringComparison.OrdinalIgnoreCase));
            if (client is null || (client.RequiresAdministrator && !IsAdministrator(process)))
                return false;
            using var executable = File.OpenRead(client.Path);
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(executable), client.Digest) && !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsAdministrator(Process process)
    {
        const uint tokenQueryAndDuplicate = 0x0008 | 0x0002;
        if (!OpenProcessToken(process.SafeHandle, tokenQueryAndDuplicate, out var token))
            return false;
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static NamedPipeServerStream CreatePipe()
    {
        // Interactive users may connect for authentication, but cannot create pipe instances.
        // Windows rejects remote connections even when they have valid credentials.
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(PipeAcl, 1, out nint descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            const uint duplexOverlappedFirstInstance = 3 | 0x40000000 | 0x00080000;
            const uint messageModeLocalOnly = 4 | 2 | 8;
            var handle = CreateNamedPipe(@"\\.\pipe\" + PipeName, duplexOverlappedFirstInstance,
                messageModeLocalOnly, 1, 4096, 4096, 0, ref attributes);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            try { return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Size;
        public nint Descriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBuffer, uint inBuffer, uint timeout, ref SecurityAttributes attributes);

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision,
        out nint descriptor, out uint size);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
}
