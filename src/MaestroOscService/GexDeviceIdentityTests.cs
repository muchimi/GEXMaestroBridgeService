using System.Text.Json;

namespace GEXMaestroBridgeService;

public static class GexDeviceIdentityTests
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool pass, string name) { if (!pass) throw new Exception("FAIL: " + name); checks++; }
        string[] ids = Enumerable.Range(1, 16).Select(n => $"gex-{n}").ToArray();
        string[] keys = ids.Select(id => GexDeviceIdentity.KeyFor(id, custom: true)).ToArray();
        string[] tokens = keys.Select(GexDeviceIdentity.InstanceToken).ToArray();
        string[] prefixes = keys.Select(GexDeviceIdentity.ParentIdPrefix).ToArray();
        Check(keys.Distinct().Count() == 16, "sixteen distinct durable GEX identities");
        Check(tokens.SequenceEqual(tokens.Order(StringComparer.Ordinal)), "GEX instance tokens follow numeric device order");
        Check(prefixes.SequenceEqual(prefixes.Order(StringComparer.Ordinal)), "GEX HID parent prefixes follow numeric device order");
        Check(tokens.Select(t => t[..5]).SequenceEqual(Enumerable.Range(0x10, 16).Select(n => $"HM_{n:X2}")),
            "each GEX ID has its own ordered token range");
        Check(GexDeviceIdentity.InstanceToken("GEX:gex-1") == "HM_6CA18125804D3151", "SDK identity hash golden vector");
        for (int i = 0; i < ids.Length; i++)
        {
            Check(GexDeviceIdentity.KeyFor(ids[i]) == keys[i], "layout/profile changes retain GEX identity");
            Check(GexDeviceIdentity.KeyFor(ids[i], true) == keys[i], "repeated creates retain GEX identity");
        }
        Check(GexDeviceIdentity.KeyFor("another-client", true) == "GEX:another-client", "other custom identities unchanged");
        Check(GexDeviceIdentity.KeyFor("gex-gp-1") == "MaestroOscService:gex-gp-1", "gamepad identity namespace unchanged");
        const string nodeFailure = "DeviceNodeCreator.CreateDeviceNode failed for profile 'gex-gex-1' at index 0.";
        var nodeKeys = new List<string>();
        string newKey = GexDeviceIdentity.CreateWithIdentity("gex-1", true, false, key =>
        {
            nodeKeys.Add(key);
            if (nodeKeys.Count == 1) throw new InvalidOperationException(nodeFailure);
            return key;
        }, (_, _) => false, "gex-gex-1");
        Check(nodeKeys.Count == 2 && nodeKeys[0] == "GEX:ordered-joystick:v1:01:142" &&
            newKey != nodeKeys[0] && GexDeviceIdentity.InstanceToken(newKey).StartsWith("HM_10"),
            "0.1.11 device-node failure retries with a different instance in the same slot range");
        foreach (string failure in new[] { nodeFailure, nodeFailure.Replace("gex-gex-1", "other"), "Driver unavailable" })
        {
            int attempts = 0;
            try
            {
                GexDeviceIdentity.CreateWithIdentity<string>("gex-1", true, false,
                    key => { attempts++; throw new InvalidOperationException(failure); }, (_, _) => false, "gex-gex-1");
                throw new Exception("unexpected registration success");
            }
            catch (InvalidOperationException error)
            {
                Check(failure == nodeFailure ? attempts == 2 && error.InnerException?.Message == failure
                    : attempts == 1 && error.Message == failure, "bounded registration recovery for " + failure);
            }
        }
        int mixedAttempts = 0;
        GexDeviceIdentity.CreateWithIdentity("gex-1", true, false, key => ++mixedAttempts switch
        {
            1 => throw new InvalidOperationException("retained"),
            2 => throw new InvalidOperationException(nodeFailure),
            _ => key
        }, (e, _) => e.Message == "retained", "gex-gex-1");
        Check(mixedAttempts == 3, "registration retry also works after a retained lease");
        foreach (string id in new[] { "gex-1", "gex-17", "gex-256", "gex-gp-1", "gex-rail", "cab" })
        {
            var tried = new List<string>();
            string recovered = GexDeviceIdentity.CreateWithIdentity<string>(id, false, id == "cab", key =>
            {
                tried.Add(key);
                if (tried.Count < 3) throw new InvalidOperationException(key);
                return key;
            }, (error, key) => error.Message == key);
            Check(tried.Distinct().Count() == 3 && tried[0] == GexDeviceIdentity.KeyFor(id),
                "retained keys are replaced for " + id);
            if (GexDeviceIdentity.JoystickNumber(id) is int n)
            {
                int length = n <= 16 ? 5 : 6;
                Check(GexDeviceIdentity.InstanceToken(recovered)[..length] == GexDeviceIdentity.InstanceToken(tried[0])[..length],
                    "replacement retains joystick sort range for " + id);
            }
        }
        foreach (string id in new[] { "other-client", "gex-1" })
        {
            int calls = 0;
            try
            {
                GexDeviceIdentity.CreateWithIdentity<string>(id, true, false,
                    key => { calls++; throw new InvalidOperationException(key); }, (_, _) => id == "other-client");
            }
            catch (InvalidOperationException) { }
            Check(calls == 1, "unmanaged IDs and unrelated failures never rotate keys");
        }
        Check(GexDeviceIdentity.JoystickNumber("gex-0") is null && GexDeviceIdentity.JoystickNumber("gex-257") is null &&
              GexDeviceIdentity.JoystickNumber("gex-01") is null, "only canonical joystick IDs 1..256 are ordered");

#if !MOCK_ONLY
        // Compare with the shipped SDK without creating, installing or opening devices.
        Type sdkIdentity = typeof(HIDMaestro.HMContext).Assembly.GetType("HIDMaestro.Internal.DeviceIdentity", throwOnError: true)!;
        var forKey = sdkIdentity.GetMethod("ForKey", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        foreach (string key in keys.Concat(Enumerable.Range(1, 4).Select(n => GexDeviceIdentity.KeyFor($"gex-gp-{n}"))))
        {
            object identity = forKey.Invoke(null, [key, 0])!;
            Check((string)sdkIdentity.GetProperty("Token")!.GetValue(identity)! == GexDeviceIdentity.InstanceToken(key),
                "ordered token agrees with installed HIDMaestro SDK");
            Check((string)sdkIdentity.GetProperty("ParentIdPrefix")!.GetValue(identity)! == GexDeviceIdentity.ParentIdPrefix(key),
                "ordered HID prefix agrees with installed HIDMaestro SDK");
            string tokenHash = GexDeviceIdentity.InstanceToken(key)[3..];
            Check((Guid)sdkIdentity.GetProperty("ContainerId")!.GetValue(identity)! ==
                  Guid.Parse($"48494430-4d41-4553-{tokenHash[..4]}-{tokenHash[4..]}"),
                "Gremlin HID/XUSB container correlation agrees with the installed SDK");
        }
#endif

        string directory = Path.Combine(Path.GetTempPath(), "gex-identity-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, "devices.json");
            var definitions = ids.Reverse().Select(id => new DeviceDefinition(id, "custom", "custom-" + id, "gex-1", 128, 8, 4)).ToArray();
            File.WriteAllText(file, JsonSerializer.Serialize(definitions));
            using var backend = new MockBackend();
            var catalog = new DefinitionCatalog(backend, 16, file);
            catalog.Restore();
            Check(catalog.Definitions().Select(d => d.Id).SequenceEqual(ids), "definition inventory orders 2 before 10");
            Check(backend.Devices().OrderBy(d => d.TransportIndex).Select(d => d.Id).SequenceEqual(ids),
                "saved controllers are physically created in numeric GEX order");
            Check(backend.Devices().All(d => d.Name == d.Id), "old generated GEX names are repaired to their service IDs");
            using var saved = JsonDocument.Parse(File.ReadAllText(file));
            Check(saved.RootElement.EnumerateArray().Select(row => row.GetProperty("name").GetString()).SequenceEqual(ids),
                "corrected generated names and numeric order are persisted");
            Check(backend.Devices().Select(d => d.InstanceToken).SequenceEqual(tokens), "OSC inventory exposes instance tokens");
            Check(backend.Devices().Select(d => d.FailoverVjoyId).SequenceEqual(Enumerable.Range(1, 16).Select(n => (int?)n)),
                "OSC inventory ties each GEX identity to the matching vJoy ID");
            var old = backend.Devices().Single(d => d.Id == "gex-2");
            catalog.Rename("gex-2", "Pilot controls");
            var renamed = backend.Devices().Single(d => d.Id == "gex-2");
            Check(renamed.InstanceToken == old.InstanceToken && renamed.IdentityKey == old.IdentityKey,
                "display-name changes retain the ordered instance identity");
            Check(backend.Devices().Select(d => d.TransportIndex).Distinct().Count() == 16,
                "mock recreation retains distinct transport indexes");
            bool rejected = false;
            try { catalog.Rename("gex-2", "gex-3"); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected && backend.Devices().Single(d => d.Id == "gex-2").Name == "Pilot controls",
                "a generated label cannot contradict its service identity");
            string gamepadFile = Path.Combine(directory, "gamepads.json");
            File.WriteAllText(gamepadFile, JsonSerializer.Serialize(new[] {
                new DeviceDefinition("gex-gp-2", "gamepad", "xbox-360-wireless", "gex-gp-1"),
                new DeviceDefinition("gex-gp-1", "gamepad", "xbox-360-wireless", "gex-gp-1"),
            }));
            using var gamepads = new MockBackend();
            var gamepadCatalog = new DefinitionCatalog(gamepads, 4, gamepadFile);
            gamepadCatalog.Restore();
            Check(gamepads.Devices().All(d => d.Name == d.Id), "duplicated generated gamepad labels follow their own service IDs");
            var padBefore = gamepads.Devices().Single(d => d.Id == "gex-gp-2");
            gamepadCatalog.Rename("gex-gp-2", "Copilot controls");
            var padAfter = gamepads.Devices().Single(d => d.Id == "gex-gp-2");
            Check(padAfter.Name == "Copilot controls" && padAfter.InstanceToken == padBefore.InstanceToken,
                "custom gamepad labels retain their Windows identity");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        return checks + GexProductIdentityTests.Run() + GexCapacityTests.Run();
    }
}
