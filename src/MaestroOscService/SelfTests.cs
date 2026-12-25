/*
 
 Gremlin Ex and the Gremlin Ex Bridge Service for HIDMaestro is (C) EMCS 2026 under GPL 3.0


 HIDMaestro is under a MIT Open Source license and (C) 2026 HIDMaestro Contributors
 Project details: (https://github.com/hifihedgehog/HIDMaestro) and https://hidmaestro.org/

 Please note that GremlinEx does not distribute HIDMaestro components or any of its dependencies. 
 You must obtain the HIDMaestro SDK and distributables from the HIDMaestro project.
 

 This program is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.

 This program is distributed in the hope that it will be useful,
 but WITHOUT ANY WARRANTY; without even the implied warranty of
 MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 GNU General Public License for more details.

 You should have received a copy of the GNU General Public License
 along with this program.  If not, see <http://www.gnu.org/licenses/>.
 
  
 */

using System.Buffers.Binary;

namespace GEXMaestroBridgeService;

public static class SelfTests
{
    public static void Run()
    {
        int checks = PortSettingsTests.Run() + GexDeviceIdentityTests.Run() + LocalHidTests.Run() + RailCabTests.Run();
        void Check(bool pass, string name) { if (!pass) throw new Exception("FAIL: " + name); checks++; }
        var veto = new RemovalVeto();
        veto.Track("gex-1", "HM_100F4FCFCD928C65");
        const string sample = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event"><EventData>
            <Data Name="ProcessId">4321</Data><Data Name="ProcessName">\Device\Volume\sim.exe</Data>
            <Data Name="CommandLine">private arguments</Data>
            <Data Name="DeviceInstance">ROOT\HIDCLASS\HM_100F4FCFCD928C65</Data>
            </EventData></Event>
            """;
        Check(veto.Describe(sample) == @"gex-1 — \Device\Volume\sim.exe (PID 4321)", "veto includes full image path and PID without arguments");
        Check(veto.Describe(sample.Replace("CD928C65", "CD928C66")) is null, "ignore unrelated removal");
        string many = string.Join("\n", Enumerable.Range(1, 128).Select(i => $"gex-{i} — C:\\{new string('界', 200)}.exe (PID {i})"));
        var notices = RemovalVeto.Notifications(5, "/maestro_delete_all", many).ToArray();
        Check(notices.Length > 1 && string.Join("\n", notices.Select(n => OscCodec.Decode(OscCodec.Encode(n)).Single().Arguments[2]))
            == many, "large veto lists preserve complete Unicode paths across datagrams");
        Check(veto.Describe(sample.Replace("DeviceInstance", "VetoingDevices")
            .Replace(@"ROOT\HIDCLASS\HM_100F4FCFCD928C65", @"HID\HIDCLASS\1&amp;100f4fcf&amp;0&amp;0000"))
            == @"gex-1 — \Device\Volume\sim.exe (PID 4321)", "match vetoing HID child");
        void Reject(byte[] data, string name)
        {
            try { OscCodec.Decode(data); throw new Exception("FAIL: accepted " + name); }
            catch (FormatException) { checks++; }
        }
        byte[] golden = Convert.FromHexString("2F7800002C69667300000000000000013F00000061000000");
        byte[] encoded = OscCodec.Encode(new("/x", 1, 0.5f, "a"));
        Check(encoded.SequenceEqual(golden), "OSC independent golden vector");
        var decoded = OscCodec.Decode(golden).Single();
        Check(decoded.Address == "/x" && decoded.Arguments.SequenceEqual(new object[] { 1, 0.5f, "a" }), "decode golden vector");
        var extended = new OscMessage("/maestro_ping", 7, true, false, null, 123L, 0.25d, "pad");
        Check(OscCodec.Decode(OscCodec.Encode(extended)).Single().Arguments.SequenceEqual(extended.Arguments), "extended types");
        byte[] bundle = Bundle(encoded);
        Check(OscCodec.Decode(bundle).Single().Address == "/x", "immediate bundle");
        Reject(bundle.Concat(new byte[4]).ToArray(), "truncated bundle element");
        byte[] future = (byte[])bundle.Clone(); future[15] = 2; Reject(future, "unsupported timetag");
        Reject(encoded[..^1], "unaligned packet");
        Reject(Convert.FromHexString("2F7800012C000000"), "nonzero string padding");
        Reject(Convert.FromHexString("2F7800002C62000000000000"), "unsupported blob");
        Reject(Convert.FromHexString("2F7800002C690000"), "missing argument payload");
        byte[] nested = encoded; for (int i = 0; i < 10; i++) nested = Bundle(nested); Reject(nested, "nesting limit");
        using var backend = new MockBackend();
        var router = new CommandRouter(backend, 1, () => []);
        (double X, double Y)? gaze = (960, 540);
        var gazeRouter = new CommandRouter(backend, 1, () => [], readGaze: () => gaze);
        var gazeRequest = new OscMessage(CommandRouter.GazeCommand, 42);
        var gazeReply = gazeRouter.Handle(gazeRequest, "client").Single();
        Check(gazeReply.Address == "/maestro_tobii_gaze_result" &&
            gazeReply.Arguments.SequenceEqual(new object[] { 42, true, 960.0, 540.0 }), "gaze returns screen coordinates");
        gaze = null;
        Check(gazeRouter.Handle(gazeRequest, "client").Single().Arguments.SequenceEqual(new object[] { 42, false, 0.0, 0.0 }),
            "repeated gaze request reports lost tracking without replaying the last sample");
        int id = 0;
        OscMessage Call(string address, params object?[] args) => router.Handle(new(address, new object?[] { ++id }.Concat(args).ToArray()), "client").Single();
        IReadOnlyList<OscMessage> ControlReplies(string address, params object?[] args) => router.Handle(new(address, args), "client");
        OscMessage Control(string address, params object?[] args) => ControlReplies(address, args).Single();
        bool WriteNoReply(string address, params object?[] args) => ControlReplies(address, args).Count == 0;
        bool Value(string address, object expected, params object?[] args)
        {
            if (args.Length > 0 && !WriteNoReply(address, args)) return false;
            var reply = Control(address);
            return reply.Address == address && Equals(reply.Arguments.Single(), expected);
        }
        var pong = OscCodec.Decode(OscCodec.Encode(Call("/maestro_ping"))).Single();
        Check(pong.Address == "/maestro_pong" && pong.Arguments.Length == 4 &&
            pong.Arguments.Take(3).SequenceEqual(new object[] { id, "MaestroOscService", 1 }),
            "ping preserves request ID, service name and protocol version");
        Check(pong.Arguments[3] is string serviceVersion &&
            serviceVersion == typeof(CommandRouter).Assembly.GetName().Version!.ToString(3),
            "ping returns the running service version as an OSC string");
        Check(Call("/maestro_create", "pad", "mock-gamepad", "Named pad").Address == "/maestro_created", "named console create");
        Check(backend.Devices().Single().Name == "Named pad", "console name");
        Check(Call("/maestro_create", "pad", "mock-gamepad", "Named pad").Address == "/maestro_created", "idempotent create");
        Check(Call("/maestro_create", "pad2", "mock-gamepad").Address == "/maestro_error", "device limit");
        Check(Value("/maestro_button/pad/A", 1, -2.5f), "nonzero float button press");
        Check(Value("/maestro_button/pad/A", 1), "same-address button read");
        Check(Value("/maestro_button/pad/A", 0, 0f), "zero float releases");
        Check(Value("/maestro_axis/pad/X", 0.75f, 0.75f), "value-first axis");
        Check(Value("/maestro_hat/pad/1", 8, 8f), "hat accepts integral numeric position 8");
        Check(Value("/maestro_hat/pad/1", 8), "same-address hat read");
        Check(Value("/maestro_button/pad/32", 1, true), "boolean button press");
        Check(backend.State("pad").Buttons == 2147483648L && backend.State("pad").Axes["X"] == 0.75f && backend.State("pad").Hat == 8,
            "independent retained state");
        Check(Value("/maestro_gamepad_axis/pad/LT", 0.25f, 0.25f), "console trigger role");
        Check(Value("/maestro_gamepad_axis/pad/LT", 0.25f), "console trigger read");
        foreach (var message in new[] {
            new OscMessage("/maestro_axis/pad/X", float.NaN), new OscMessage("/maestro_axis/pad/X", 2f),
            new OscMessage("/maestro_axis/pad/Bogus", 0.5f), new OscMessage("/maestro_button/pad/33", 1),
            new OscMessage("/maestro_hat/pad/2", 1), new OscMessage("/maestro_hat/pad/1", 9),
            new OscMessage("/maestro_hat/pad/1", -1), new OscMessage("/maestro_hat/pad/1", 1.5f),
            new OscMessage("/maestro_button/pad/1", float.NaN), new OscMessage("/maestro_axis/pad/X", 0.5f, 9)
        }) Check(router.Handle(message, "client").Single().Address == "/maestro_error", "reject invalid control " + message.Address);
        Check(Call("/other_axis", "pad", "X", 0f).Address == "/maestro_error", "prefix enforcement");
        var arityError = Call("/maestro_reset");
        Check(arityError.Address == "/maestro_error", "arity");
        Check(Equals(arityError.Arguments[0], id) && Equals(arityError.Arguments[1], "/maestro_reset"), "management error includes request id and command name");
        var replay = new OscMessage("/maestro_reset", 10000, "pad");
        var first = router.Handle(replay, "client"); WriteNoReply("/maestro_button/pad/1", 1);
        Check(router.Handle(replay, "client").SequenceEqual(first) && backend.ReadButton("pad", 1) == 1, "management replay does not reapply reset");
        Check(router.Handle(new("/maestro_remove", 10000, "pad"), "client").Single().Arguments[2]?.ToString() == "request_id_conflict", "request collision");
        Check(Call("/maestro_rename", "pad", "Renamed pad").Address == "/maestro_renamed", "rename console");
        Check(backend.Devices().Single().Name == "Renamed pad" && backend.ReadButton("pad", 1) == 0, "rename recreates neutral with same ID");
        Call("/maestro_delete", "pad");
        Check(backend.Devices().Count == 0, "delete active device");
        Check(Call("/maestro_create_gamepad", "xpad", "Xbox Wireless").Address == "/maestro_created", "gamepad create");
        Check(Value("/maestro_axis/xpad/X", 0.66f, 0.66f), "gamepad axis X write/read");
        Check(Value("/maestro_gamepad_axis/xpad/LX", 0.66f), "gamepad role LX reads mapped X value");
        Check(Value("/maestro_axis/xpad/LT", 0.4f, 0.4f), "gamepad axis LT write/read");
        Check(Value("/maestro_axis/xpad/Z", 0.4f), "gamepad axis Z reads mapped LT value");
        Check(Value("/maestro_button/xpad/LB", 1, 1), "gamepad shoulder alias write");
        Check(Value("/maestro_button/xpad/LB", 1), "gamepad shoulder alias read");
        Check(Value("/maestro_button/xpad/DPAD_UP", 1, 1), "gamepad dpad up as button write/read");
        Check(Value("/maestro_hat/xpad/dpad", 1), "gamepad dpad up mapped to hat north");
        Check(Value("/maestro_button/xpad/DPAD_UP", 0, 0), "gamepad dpad up release");
        Check(Value("/maestro_hat/xpad/dpad", 0), "gamepad dpad release maps hat neutral");
        Check(Value("/maestro_hat/xpad/dpad", 7, 7), "gamepad hat set west");
        Check(Value("/maestro_button/xpad/LEFT", 1), "gamepad left alias reads from hat");
        Call("/maestro_delete", "xpad");
        Check(backend.Devices().Count == 0, "delete gamepad device");
        Check(Call("/maestro_create_custom", "hotas", "Custom HOTAS", 128, 8, 4).Address == "/maestro_created", "custom create");
        Check(Value("/maestro_button/hotas/128", 1, 0.1f), "button 128");
        Check(Value("/maestro_axis/hotas/Dial", 1f, 1f), "eighth axis");
        Check(Value("/maestro_hat/hotas/4", 8, 8), "fourth hat");
        var full = backend.State("hotas");
        Check(full.PressedButtons!.SequenceEqual(new[] { 128 }) && full.Hats!.SequenceEqual(new[] { 0, 0, 0, 8 }) && full.Axes["Dial"] == 1f, "maximum control counts");
        Check(Value("/maestro_axis/hotas/X", 0.5f), "custom neutral axis query");
        Check(Value("/maestro_hat/hotas/4", 0, 0), "hat center");
        Check(Control("/maestro_button/hotas/129", 1).Address == "/maestro_error", "custom button bounds");
        Check(Control("/maestro_hat/hotas/5", 1).Address == "/maestro_error", "custom hat bounds");
        var raw = new CustomJoystick(128, 8, 4);
        raw.Button(128, true, _ => { }); raw.Axis("Dial", 1f, _ => { }); raw.Hat(4, 8, _ => { });
        byte[] frame = raw.Report();
        Check(frame.Length == 36 && frame[15] == 0x80 && frame[30] == 0xFF && frame[31] == 0x7F && frame[32] == 255 && frame[35] == 7,
            "raw report offsets");
        foreach (int count in new[] { 2, 3, 4 })
        {
            var joystick = new CustomJoystick(0, 0, count);
            byte[] field = [0x09,0x39, 0xA1,0x02, 0x09,0x39, 0x81,0x42, 0xC0];
            byte[] fields = [0x95,0x01, .. Enumerable.Repeat(field, count).SelectMany(x => x)];
            Check(joystick.Descriptor().AsSpan().IndexOf(fields) >= 0, $"distinct HID collections for {count} hats");
        }
        var pair = new CustomJoystick(9, 2, 2);
        pair.Hat(1, 1, r => Check(r[6] == 0 && r[7] == 255, "hat 1 alone"));
        pair.Hat(2, 3, r => Check(r[6] == 0 && r[7] == 2, "both hats held independently"));
        pair.Hat(1, 0, r => Check(r[6] == 255 && r[7] == 2, "release hat 1 while holding hat 2"));
        pair.Hat(2, 0, r => Check(r[6] == 255 && r[7] == 255, "both hats centered"));
        bool rollback = false;
        try { raw.Button(1, true, _ => throw new InvalidOperationException("SDK failure")); } catch (InvalidOperationException) { rollback = true; }
        Check(rollback && raw.Report()[0] == 0, "failed SDK submit rolls back state");
        Check(HidAxisDefaults.Neutral(raw.Descriptor(), 0x0130) == 0.5f, "descriptor signed axis default");
        Call("/maestro_remove", "hotas");
        Check(router.Handle(new("/maestro_definitions", ++id), "client").Any(r => r.Address == "/maestro_definition"), "inactive definitions listed");
        Check(Call("/maestro_rename", "hotas", "Inactive renamed").Address == "/maestro_renamed", "rename inactive");
        Check(Call("/maestro_activate", "hotas").Address == "/maestro_created", "reactivate custom");
        Check(backend.Devices().Single().Name == "Inactive renamed", "reactivated name");
        var identity = backend.Devices().Single().IdentityKey;
        backend.Button("hotas", 1, true);
        var rebuild = new OscMessage("/maestro_recreate", ++id, "hotas");
        Check(router.Handle(rebuild, "client").Single().Address == "/maestro_created" &&
            backend.ReadButton("hotas", 1) == 0 && backend.Devices().Single().IdentityKey == identity,
            "recreate resets input and reuses the identity at capacity");
        backend.Button("hotas", 1, true);
        router.Handle(rebuild, "client");
        Check(backend.ReadButton("hotas", 1) == 1, "duplicate recreate request cannot remove the replacement");
        Check(Call("/maestro_recreate", "absent").Address == "/maestro_error" && backend.Devices().Count == 1,
            "unknown recreate does not touch a live controller");
        Call("/maestro_delete", "hotas");
        Check(Call("/maestro_activate", "hotas").Address == "/maestro_error", "delete erases definition");
        string tempDir = Path.Combine(Path.GetTempPath(), "maestro-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var before = new MockBackend();
            var store = new DefinitionCatalog(before, 8, Path.Combine(tempDir, "devices.json"));
            store.DefineAndActivate(new("persist", "custom", "custom-persist", "Persistent", 128, 8, 4));
            store.DefineAndActivate(new("inactive", "profile", "mock-gamepad", "mock-gamepad")); store.Deactivate("inactive");
            using var after = new MockBackend();
            var restored = new DefinitionCatalog(after, 8, Path.Combine(tempDir, "devices.json")); restored.Restore();
            Check(restored.Definitions().Count == 2 && after.Devices().Single().Id == "persist", "disk restore enabled state");
            Check(after.Capabilities("persist").HatCount == 4 && after.State("persist").PressedButtons!.Length == 0, "restored layout is neutral");
            store.DefineAndActivate(new("gex-1", "custom", "custom-gex-1", "First", 32, 4, 1));
            using var partial = new MockBackend();
            partial.CreateCustom("gex-1", "Conflict", 16, 2, 0, 1, 1);
            string file = Path.Combine(tempDir, "devices.json");
            string saved = File.ReadAllText(file);
            var recovery = new DefinitionCatalog(partial, 8, file);
            var failures = new List<string>();
            recovery.Restore((device, _) => failures.Add(device.Id));
            Check(failures.SequenceEqual(["gex-1"]) && partial.Devices().Any(d => d.Id == "persist"),
                "failed activation does not prevent subsequent restores");
            Check(recovery.Definitions().Single(d => d.Id == "gex-1").Enabled && File.ReadAllText(file) == saved,
                "activation failure preserves enabled definitions");
            var recoveringRouter = new CommandRouter(partial, 8, () => [], recovery);
            Check(recoveringRouter.Handle(new OscMessage("/maestro_ping", 1), "test").Single().Address == "/maestro_pong",
                "bridge answers ping after partial restore");
            partial.Remove("gex-1");
            Check(recovery.Activate("gex-1").Name == "First", "saved device can be retried without restarting");
            var firstJoystick = partial.Devices().Single(d => d.Id == "gex-1");
            recovery.DeleteMatching(GexDeviceIdentity.VendorId, GexDeviceIdentity.JoystickPidBase + 1);
            Check(recovery.Definitions().Count == 2 && partial.Devices().Single().Id == "persist",
                "filtered deletion preserves unrelated active and inactive definitions");
            partial.CreateCustom("extra", "Unlisted", 1, 1, 0, 5, 6);
            Check(recoveringRouter.Handle(new OscMessage("/maestro_delete_all", 2), "test").Single().Address == "/maestro_ok" &&
                partial.Devices().Count == 0 && recovery.Definitions().Count == 0, "delete all clears unlisted and inactive devices");
            using var empty = new MockBackend();
            var reloaded = new DefinitionCatalog(empty, 8, file);
            reloaded.Restore();
            Check(reloaded.Definitions().Count == 0 && empty.Devices().Count == 0, "deleted devices stay deleted on restart");
            var replacement = reloaded.DefineAndActivate(new("gex-1", "custom", "custom-gex-1", "First", 64, 6, 0));
            Check(replacement.IdentityKey == firstJoystick.IdentityKey && empty.Capabilities("gex-1").AddressableButtons == 64,
                "same key can be reused with a new layout");
        }
        finally { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
        Console.WriteLine($"PASS: {checks} protocol/router/report checks (mock backend; no HID hardware tested)");
    }
    private static byte[] Bundle(byte[] element)
    {
        byte[] result = new byte[20 + element.Length]; "#bundle\0"u8.CopyTo(result); result[15] = 1;
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(16), element.Length); element.CopyTo(result, 20); return result;
    }
}
