using System.Security.AccessControl;
using System.Security.Principal;

namespace GEXMaestroBridgeService;

internal static class LocalHidTests
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool pass, string name)
        {
            if (!pass) throw new Exception("FAIL: " + name);
            checks++;
        }

        using var sink = new Recorder();
        Check(LocalHidProtocol.Dispatch([1, 0x02, 0x04, 0x05], sink) &&
            sink.Modifiers == 0x02 && sink.Keys.SequenceEqual(new byte[] { 4, 5 }), "HID keyboard held state");
        Check(LocalHidProtocol.Dispatch([1, 0], sink) && sink.Keys.Length == 0 && sink.Modifiers == 0, "HID keyboard release");
        Check(LocalHidProtocol.Dispatch([2, 0x09, 0x01, 0x80, 0xfe, 0x7f, 0xff, 1], sink) &&
            sink.Pointer == (9, -32767, 32766, -1, 1), "HID mouse signed motion, scroll and held buttons");
        Check(LocalHidProtocol.Dispatch([3], sink) && sink.Releases == 1, "HID release opcode");
        Check(LocalHidProtocol.Dispatch([4, 0xFF, 0x7F, 8, 0], sink) && sink.Coordinates == (32767, 8), "HID absolute pointer");
        Check(LocalHidProtocol.Dispatch([5, 0xE9, 0, 0x23, 2], sink) &&
            sink.ConsumerKeys.SequenceEqual(new ushort[] { 0xE9, 0x223 }), "HID consumer held state");
        foreach (byte[] bad in new byte[][] { [], [1], [1, 0, 4, 4], [1, 0, 0xe0], [2, 0x20, 0, 0, 0, 0, 0, 0], [2, 0], [3, 0], [4], [4, 0, 128, 0, 0], [5, 0, 0], new byte[35] })
            Check(!LocalHidProtocol.Dispatch(bad, sink), "reject invalid HID report");
        Check(sink.ReportCount == 6, "invalid HID reports never reach devices");

        var pipeAcl = new RawSecurityDescriptor(LocalHidPipe.PipeAcl).DiscretionaryAcl!;
        var principals = pipeAcl.Cast<CommonAce>().ToArray();
        var interactive = principals.Single(ace =>
            ace.SecurityIdentifier.IsWellKnown(WellKnownSidType.InteractiveSid));
        Check(principals.Length == 3 && (interactive.AccessMask & 0x0004) == 0,
            "interactive clients can authenticate but cannot create a pipe instance");

        string firstPath = @"C:\Program Files\GremlinEx\VersionA\GremlinEx.exe";
        string secondPath = @"C:\Program Files\GremlinEx\VersionB\GremlinEx.exe";
        var first = LocalHidOptions.ParseInstalledClient(firstPath, new[] { new string('1', 64), "standard" });
        var second = LocalHidOptions.ParseInstalledClient(secondPath, new[] { new string('2', 64), "standard" });
        Check(first is not null && second is not null && !first.RequiresAdministrator && !second.RequiresAdministrator &&
            first.Path != second.Path && first.Digest[0] == 0x11 && second.Digest[0] == 0x22,
            "side-by-side packaged builds keep distinct fingerprints and run as standard users");
        var replacement = LocalHidOptions.ParseInstalledClient(firstPath, new[] { new string('3', 64), "standard" });
        Check(replacement?.Digest[0] == 0x33 && second?.Digest[0] == 0x22, "reinstall changes only the matching path");
        Check(LocalHidOptions.ParseInstalledClient(firstPath, new[] { new string('1', 64), "administrator" })?.RequiresAdministrator == true,
            "registrations for writable installs require an administrator");
        Check(LocalHidOptions.ParseInstalledClient(firstPath, new[] { "invalid", "standard" }) is null,
            "reject malformed executable fingerprints");
        var debug = new LocalHidOptions { DebugClientPath = @"C:\Python\python.exe", DebugClientSha256 = new string('1', 64) };
        Check(debug.Validate().Single().RequiresAdministrator, "an explicitly pinned Python debugger requires an administrator");

#if !MOCK_ONLY
        var keyboard = LocalHidDevices.KeyboardProfile();
        var mouse = LocalHidDevices.MouseProfile();
        Check(keyboard.Id == "gex-kbd" && keyboard.Type == "keyboard" && keyboard.IsDeployable &&
            mouse.Id == "gex-mouse" && mouse.Type == "mouse" && mouse.IsDeployable &&
            keyboard.ProductId != mouse.ProductId, "deployable typed and distinct HID descriptors");
        Check(LocalHidDevices.AbsoluteMouseReport(32767, 258).SequenceEqual(new byte[] { 2, 0, 255, 127, 2, 1 }),
            "absolute pointer frame includes report ID and exact descriptor length");
#endif
        using var backend = new MockBackend();
        var router = new CommandRouter(backend, 1, () => []);
        foreach (var address in new[] { "/maestro_keyboard", "/maestro_mouse", "/maestro_hid_release" })
            Check(router.Handle(new OscMessage(address, 7), "127.0.0.1").Single().Address == "/maestro_error",
                "no keyboard or mouse protocol on OSC");
        return checks;
    }

    private sealed class Recorder : ILocalHidSession
    {
        public byte Modifiers;
        public byte[] Keys = [];
        public (byte Buttons, short X, short Y, sbyte Wheel, sbyte Pan) Pointer;
        public (ushort X, ushort Y) Coordinates;
        public ushort[] ConsumerKeys = [];
        public int Releases;
        public int ReportCount;

        public void Keyboard(byte modifiers, ReadOnlySpan<byte> keys)
        {
            Modifiers = modifiers;
            Keys = keys.ToArray();
            ReportCount++;
        }

        public void Mouse(byte buttons, short x, short y, sbyte wheel, sbyte pan)
        {
            Pointer = (buttons, x, y, wheel, pan);
            ReportCount++;
        }

        public void Position(ushort x, ushort y)
        {
            Coordinates = (x, y);
            ReportCount++;
        }

        public void Consumer(ReadOnlySpan<ushort> usages)
        {
            ConsumerKeys = usages.ToArray();
            ReportCount++;
        }

        public void Release()
        {
            Releases++;
            ReportCount++;
        }

        public void Dispose() { }
    }
}
