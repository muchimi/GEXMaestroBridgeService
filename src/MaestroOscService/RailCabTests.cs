namespace GEXMaestroBridgeService;

public static class RailCabTests
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("FAIL: gex-rail " + label);
            checks++;
        }

        byte[] descriptor = RailCab.Descriptor();
        Check(Convert.ToHexString(descriptor) ==
            "050C0901A1010901150026FF007508950E81020901150026FF00750895099102C0",
            "matches the supplied unnumbered HID descriptor");
#if !MOCK_ONLY
        var sdkProfile = HidMaestroBackend.RailCabProfile("Mapped cab");
        Check(sdkProfile.Id == "gex-rail" && sdkProfile.Name == "Mapped cab" &&
            sdkProfile.IsDeployable && sdkProfile.VendorId == 0x05F3 && sdkProfile.ProductId == 0x00D2 &&
            sdkProfile.InputReportSize == 14 && sdkProfile.GetDescriptorBytes()!.SequenceEqual(descriptor),
            "builds a deployable HIDMaestro profile");
#endif

        var cab = new RailCab();
        byte[] input = [];
        void Capture(byte[] raw) => input = [.. raw];
        cab.Reset(Capture);
        Check(input.Length == 14 && input[0] == 128 && input[2] == 255 && input[13] == 0, "reset input report");
        cab.Axis("Headlights", 0.5f, Capture);
        cab.Axis("Throttle", 0.25f, Capture);
        cab.Button(44, true, Capture);
        Check(input[6] == 128 && input[1] == 64 && input[12] == 8 && input[13] == 0, "input report byte order");
        Check(cab.ReadButton(44) == 1 && cab.State().Buttons == 1L << 43, "button 44 preserved in state");
        try { cab.Axis("X", 0, _ => throw new InvalidOperationException()); }
        catch (InvalidOperationException) { }
        Check(cab.ReadAxis("X") == 128 / 255f, "failed submission preserves axis");

        cab.Receive(0, [0x86, 0x4F, 0xDB, 0x06, 0, 0, 0, 0, 0]);
        cab.Receive(0, [0, 0x85, 0, 0, 0, 0, 0, 1, 0, 0]);
        cab.Receive(0x86, [0x71]);
        Check(cab.Feedback() == new RailCabFeedback(0x06, 0xDB, 0x4F, true), "feedback order and speaker state");
        cab.Receive(0x86, [0, 0x79, 0x79]);
        Check(cab.Feedback() == new RailCabFeedback(0x79, 0x79, 0, true), "command supplied separately");

        using var backend = new MockBackend();
        var router = new CommandRouter(backend, 4, () => []);
        IReadOnlyList<OscMessage> Send(string address, params object[] args) => router.Handle(new(address, args), "test");
        const string id = "gex-1";
        const string feedback = CommandRouter.RailCabFeedbackCommand;
        Check(backend.Profiles().Any(profile => profile.Id == "gex-rail"), "listed in the profile catalog");
        Check(Send("/maestro_create", 1, id, "gex-rail").Single().Address == "/maestro_created", "created through OSC");
        var caps = backend.Capabilities(id);
        Check(caps.Name == "gex-rail" && caps.Axes.Length == 7 && caps.AddressableButtons == 44 && caps.HatCount == 0,
            "bridge controls advertised");
        Check(Send(feedback, id).Single().Arguments.SequenceEqual(new object[] { id, -1, -1, -1, -1 }), "unwritten feedback");
        Check(Send("/maestro_axis/gex-1/Slider", 1f).Count == 0 && backend.ReadAxis(id, "Slider") == 1,
            "axis routed through OSC");
        Check(Send("/maestro_button/gex-1/44", 1).Count == 0 && backend.ReadButton(id, 44) == 1,
            "upper button routed through OSC");
        Check(Send("/maestro_button/gex-1/45", 1).Single().Address == "/maestro_error" &&
            Send("/maestro_hat/gex-1/1", 1).Single().Address == "/maestro_error", "unavailable controls rejected");
        Check(Send("/maestro_reset", 2, id).Single().Address == "/maestro_ok" && backend.ReadButton(id, 44) == 0,
            "reset routed through OSC");
        Check(Send("/maestro_delete", 3, id).Single().Address == "/maestro_ok" && Send(feedback, id).Count == 0,
            "removed cab no longer replies");
        string request = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".rail-install");
        try
        {
            var catalog = new DefinitionCatalog(backend, 4);
            catalog.DefineAndActivate(new("gex-1", "profile", "mock-gamepad", "Existing controller"));
            Check(catalog.ApplyRailInstallRequest(request) is null && catalog.Definitions().Count == 1,
                "setup without the optional request leaves the catalog alone");
            File.WriteAllText(request, "");
            var installed = catalog.ApplyRailInstallRequest(request);
            Check(installed is { Id: "gex-2", Name: "gex-rail" } && !File.Exists(request),
                "setup uses a free slot and consumes its request");
            catalog.Rename("gex-2", "My cab");
            catalog.Deactivate("gex-2");
            File.WriteAllText(request, "");
            Check(catalog.ApplyRailInstallRequest(request) is { Id: "gex-2", Name: "My cab" } &&
                catalog.Definitions().Count == 2 && backend.Devices().Count == 2,
                "setup on upgrade reuses the saved cab and keeps its name");
            File.WriteAllText(request, "");
            Check(catalog.ApplyRailInstallRequest(request) is { Id: "gex-2" } && !File.Exists(request) &&
                catalog.Definitions().Count == 2, "repeated setup never duplicates the cab");
        }
        finally { File.Delete(request); }
        return checks;
    }
}
