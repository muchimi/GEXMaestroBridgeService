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



using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace GEXMaestroBridgeService;

/// <summary>
/// Handles the routing of OSC commands and a reply
/// </summary>
/// <param name="backend">the bridge backend interface to HIDMaestro's API</param>
/// <param name="maxDevices">max number of devices to support, default is 256</param>
/// <param name="systemInventory">a function that returns the current system inventory</param>
/// <param name="definitions">holds Maestro device definitions</param>
public sealed class CommandRouter(IMaestroBackend backend, int maxDevices,
    Func<IReadOnlyList<object>> systemInventory, DefinitionCatalog? definitions = null,
    Func<(double X, double Y)?>? readGaze = null, bool traceCommands = true, ILogger? logger = null)
{
    public const string RailCabFeedbackCommand = "/maestro_rail_feedback";
    public const string GazeCommand = "/maestro_tobii_gaze";
    private readonly DefinitionCatalog _definitions = definitions ?? new(backend, maxDevices);
    private sealed record Cached(string Fingerprint, long Created, OscMessage[] Replies);
    private readonly Dictionary<(string Sender, int Id), Cached> _cache = new();
    private readonly Dictionary<string, bool> _gamepadCache = new(StringComparer.Ordinal);
    private readonly object _dispatchLock = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string ToJson(object value) => JsonSerializer.Serialize(value, Json);

    public IReadOnlyList<OscMessage> Handle(OscMessage command, string sender)
    {
        lock (_dispatchLock)
            return HandleCommand(command, sender);
    }

    private static bool IsControlAddress(string address) =>
        address.StartsWith("/maestro_axis/", StringComparison.Ordinal) ||
        address.StartsWith("/maestro_button/", StringComparison.Ordinal) ||
        address.StartsWith("/maestro_hat/", StringComparison.Ordinal) ||
        address.StartsWith("/maestro_gamepad_axis/", StringComparison.Ordinal);

    internal byte[]? HandleLocalControls(IReadOnlyList<OscMessage> commands)
    {
        // A frame can carry one operation or a control write followed by its readback.
        if (commands.Count is < 1 or > 2) return null;
        var first = commands[0];
        if (first.Address == RailCabFeedbackCommand)
        {
            if (commands.Count != 1 || first.Arguments is not [string]) return null;
        }
        else if (!IsControlAddress(first.Address) || first.Arguments.Length > 1 ||
            (commands.Count == 2 && (first.Arguments.Length != 1 ||
                commands[1].Address != first.Address || commands[1].Arguments.Length != 0)))
            return null;

        lock (_dispatchLock)
        {
            foreach (var command in commands)
            {
                var replies = HandleCommand(command, "local HID pipe");
                if (replies.Count != 0) return [0, .. OscCodec.Encode(replies[0])];
            }
        }
        return [0];
    }

    private IReadOnlyList<OscMessage> HandleCommand(OscMessage command, string sender)
    {
        if (command.Address == RailCabFeedbackCommand)
        {
            if (command.Arguments is not [string deviceId]) return [];
            RailCabFeedback? feedback;
            try { feedback = backend.State(deviceId).RailCab; }
            catch (KeyNotFoundException) { return []; }
            if (feedback is null) return [];
            int speaker = feedback.SpeakerEnabled is bool enabled ? (enabled ? 1 : 0) : -1;
            return [new(RailCabFeedbackCommand, deviceId, feedback.Left, feedback.Middle, feedback.Right, speaker)];
        }
        // A gaze query reads the latest sample even when a client retries its request ID.
        if (command.Address == GazeCommand)
        {
            if (command.Arguments is not [int requestId] || requestId < 0)
                return [Error(-1, command.Address, "bad_arguments", "Expected one nonnegative OSC int32 request ID")];
            var gaze = readGaze?.Invoke();
            return [new("/maestro_tobii_gaze_result", requestId, gaze.HasValue, gaze?.X ?? 0.0, gaze?.Y ?? 0.0)];
        }
        if (Environment.UserInteractive && traceCommands)
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] Received command from {sender}: {command.Address} ({command.Arguments.Length} args) [{FormatArguments(command.Arguments)}]");
        if (IsControlAddress(command.Address))
            return HandleControl(command);
        int id = command.Arguments.FirstOrDefault() is int n && n >= 0 ? n : -1;
        if (id < 0) return [Error(-1, command.Address, "bad_arguments", "First argument must be a nonnegative OSC int32 request ID")];
        var key = (sender, id);
        long now = Stopwatch.GetTimestamp();
        // Bounded replay cache: 30 seconds or 2048 requests, whichever comes first.
        foreach (var expired in _cache.Where(p => Stopwatch.GetElapsedTime(p.Value.Created, now).TotalSeconds > 30).Select(p => p.Key).ToArray())
            _cache.Remove(expired);
        string fingerprint = Convert.ToHexString(SHA256.HashData(OscCodec.Encode(command)));
        if (_cache.TryGetValue(key, out var previous))
            return previous.Fingerprint == fingerprint ? previous.Replies
                : [Error(id, command.Address, "request_id_conflict", "Request ID was already used for a different command")];
        OscMessage[] replies;
#if !MOCK_ONLY
        // Dispatch is serialized. Include the diagnostic in the same replay cache
        // entry while preserving the original result and catalog recovery semantics.
        var hid = backend as HidMaestroBackend;
        if (hid is not null && command.Address is "/maestro_remove" or "/maestro_delete" or "/maestro_delete_all"
            or "/maestro_create" or "/maestro_create_custom" or "/maestro_create_gamepad" or "/maestro_activate"
            or "/maestro_recreate" or "/maestro_rename")
            hid.VetoProbe = new RemovalVeto();
#endif
        try { replies = Dispatch(command, id).ToArray(); }
        catch (Exception ex)
        {
            if (command.Address is "/maestro_create" or "/maestro_create_custom" or "/maestro_create_gamepad" or "/maestro_activate" or "/maestro_recreate" or "/maestro_rename")
                logger?.LogError(ex, "Failed {Command} for device {DeviceId}", command.Address, command.Arguments.ElementAtOrDefault(1));
            string code = ex switch {
                RetainedIdentityException => "identity_retained",
#if !MOCK_ONLY
                HIDMaestro.HMResourceInUseException held when held.OwnerProcessId == Environment.ProcessId &&
                    held.Resource.StartsWith("identity key '", StringComparison.Ordinal) => "identity_retained",
#endif
                ArgumentException => "bad_arguments", KeyNotFoundException => "not_found",
                InvalidOperationException => "invalid_operation", _ => "backend_error" };
            // Do not return stack traces over the network.
            replies = [Error(id, command.Address, code, ex.Message.Length > 1500 ? ex.Message[..1500] : ex.Message)];
        }
#if !MOCK_ONLY
        if (hid?.VetoProbe is { } probe)
        {
            hid.VetoProbe = null;
            bool failed = replies.Any(r => r.Address == "/maestro_error");
            if ((failed || probe.AttemptedRemoval) && probe.Read(failed, logger) is string blockers)
            {
                logger?.LogWarning("Windows vetoed removal during {Command}: {Blockers}", command.Address, blockers);
                replies = [.. RemovalVeto.Notifications(id, command.Address, blockers), .. replies];
            }
        }
#endif
        if (_cache.Count >= 2048) _cache.Remove(_cache.MinBy(p => p.Value.Created).Key);
        _cache[key] = new(fingerprint, now, replies);
        return replies;
    }

    private IEnumerable<OscMessage> Dispatch(OscMessage m, int id)
    {
        if (!m.Address.StartsWith("/maestro_", StringComparison.Ordinal))
            throw new ArgumentException("Every command address must start with /maestro_");
        switch (m.Address)
        {
            case "/maestro_ping":
                Count(m, 1);
                return [new("/maestro_pong", id, "MaestroOscService", 1,
                    typeof(CommandRouter).Assembly.GetName().Version?.ToString(3) ?? "unknown")];
            case "/maestro_profiles":
                return Page(m, id, backend.Profiles().Cast<object>().ToArray(), "/maestro_profile");
            case "/maestro_devices":
            {
                var devices = backend.Devices();
                if (Environment.UserInteractive)
                {
                    Console.WriteLine($"/maestro_devices returned {devices.Count} device(s):");
                    foreach (var d in devices)
                        Console.WriteLine($"  id={d.Id}, profileId={d.ProfileId}, name={d.Name}, transportIndex={d.TransportIndex}, controllable={d.Controllable}");
                }
                return Page(m, id, devices.Cast<object>().ToArray(), "/maestro_device");
            }
            case "/maestro_definitions":
            {
                var definitions = _definitions.Definitions();
                if (Environment.UserInteractive)
                {
                    Console.WriteLine($"/maestro_definitions returned {definitions.Count} definition(s):");
                    foreach (var d in definitions)
                        Console.WriteLine($"  id={d.Id}, kind={d.Kind}, profileId={d.ProfileId}, name={d.Name}, buttons={d.Buttons}, axes={d.Axes}, hats={d.Hats}, vid={d.VendorId}, pid={d.ProductId}, enabled={d.Enabled}");
                }
                return Page(m, id, definitions.Cast<object>().ToArray(), "/maestro_definition");
            }
            case "/maestro_system_devices":
                return Page(m, id, systemInventory(), "/maestro_system_device");
            case "/maestro_create":
                if (m.Arguments.Length != 3 && m.Arguments.Length != 4) throw new ArgumentException("Create arguments: requestId, deviceId, profileId [, displayName]");
                string deviceId = Text(m, 1), profileId = Text(m, 2);
                var createdProfile = _definitions.DefineAndActivate(
                    new(deviceId, "profile", profileId, m.Arguments.Length == 4 ? Text(m, 3) : backend.Profiles().FirstOrDefault(p => p.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase))?.Name ?? profileId));
                _gamepadCache[deviceId] = createdProfile.ProfileId.Equals("xbox-360-wireless", StringComparison.OrdinalIgnoreCase) ||
                    createdProfile.Type.Equals("gamepad", StringComparison.OrdinalIgnoreCase);
                return [new("/maestro_created", id, ToJson(createdProfile))];
            case "/maestro_create_custom":
                // params: requestId, deviceId, displayName, buttonCount, axisCount, hatCount [, vendorId, productId, overwrite, allowGamepad]
                if (m.Arguments.Length is < 6 or > 10)
                    throw new ArgumentException("Create custom arguments: requestId, deviceId, displayName, buttonCount, axisCount, hatCount [, vendorId, productId, overwrite, allowGamepad]");
                {
                    string customId = Text(m, 1);
                    string customName = Text(m, 2);
                    int buttonCount = Integer(m, 3);
                    int axisCount = Integer(m, 4);
                    int hatCount = Integer(m, 5);
                    int vendorId = m.Arguments.Length >= 7 ? Integer(m, 6) : 0x001;
                    int productId = m.Arguments.Length >= 8 ? Integer(m, 7) : 0x001;
                    bool overwrite = m.Arguments.Length >= 9 && Boolean(m, 8);
                    var definition = new DeviceDefinition(customId, "custom", "custom-" + customId, customName,
                        buttonCount, axisCount, hatCount, vendorId, productId);
                    var createdCustom = _definitions.DefineAndActivate(definition, overwrite);
                    _gamepadCache[customId] = false;
                    return [new("/maestro_created", id, ToJson(createdCustom))];
                }

            case "/maestro_create_gamepad":
                // params: requestId, deviceId, displayName [, overwrite]
                if (m.Arguments.Length != 3 && m.Arguments.Length != 4)
                    throw new ArgumentException("Create gamepad arguments: requestId, deviceId, displayName [, overwrite]");
                {
                    string gamepadId = Text(m, 1);
                    string displayName = Text(m, 2);
                    bool overwrite = m.Arguments.Length == 4 && Boolean(m, 3);
                    var definition = new DeviceDefinition(gamepadId, "gamepad", "xbox-360-wireless", displayName);
                    var createdGamepad = _definitions.DefineAndActivate(definition, overwrite);
                    _gamepadCache[gamepadId] = true;
                    return [new("/maestro_created", id, ToJson(createdGamepad))];
                }

            case "/maestro_recreate":
            case "/maestro_activate":
                Count(m, 2);
                {
                    string activateId = Text(m, 1);
                    bool recreate = m.Address == "/maestro_recreate";
                    if (recreate) _gamepadCache.Remove(activateId);
                    var activated = recreate ? _definitions.Recreate(activateId) : _definitions.Activate(activateId);
                    _gamepadCache[activateId] = activated.ProfileId.Equals("xbox-360-wireless", StringComparison.OrdinalIgnoreCase) ||
                        activated.Type.Equals("gamepad", StringComparison.OrdinalIgnoreCase);
                    return [new("/maestro_created", id, ToJson(activated))];
                }
            case "/maestro_remove":
                Count(m, 2);
                {
                    string removeId = Text(m, 1);
                    _definitions.Deactivate(removeId);
                    _gamepadCache.Remove(removeId);
                    return [new("/maestro_ok", id, m.Address, removeId)];
                }
            case "/maestro_delete_all":
                if (m.Arguments.Length == 1)
                {
                    _gamepadCache.Clear();
                    _definitions.DeleteAll();
                    return [new("/maestro_ok", id, m.Address)];
                }
                Count(m, 3);
                {
                    int vendorId = Integer(m, 1);
                    int productId = Integer(m, 2);
                    _gamepadCache.Clear();
                    _definitions.DeleteMatching(vendorId, productId);
                    return [new("/maestro_ok", id, m.Address, vendorId, productId)];
                }
            case "/maestro_rename":
                Count(m, 3);
                {
                    string renameId = Text(m, 1);
                    var renamed = _definitions.Rename(renameId, Text(m, 2));
                    _gamepadCache.Remove(renameId);
                    return [new("/maestro_renamed", id, ToJson(renamed))];
                }
            case "/maestro_delete":
                Count(m, 2);
                {
                    string deleteId = Text(m, 1);
                    _gamepadCache.Remove(deleteId);
                    if (!_definitions.Delete(deleteId))
                        throw new InvalidOperationException("Delete failed to remove the active device");
                    return [new("/maestro_ok", id, m.Address, deleteId)];
                }
            case "/maestro_capabilities":
                /// gets a profile info of the named device capability, or a list of all device capabilities if no name is provided
                Count(m, 2);
                {
                    var name = Text(m,1);
                    return [new("/maestro_capabilities_result", id, name, ToJson(backend.Capabilities(name)))];
                }
                
            case "/maestro_state":
                Count(m, 2);
                return [new("/maestro_state_result", id, Text(m, 1), ToJson(backend.State(Text(m, 1))))];
            case "/maestro_reset":
                Count(m, 2);
                {
                    string resetId = Text(m, 1);
                    backend.Reset(resetId);
                    return [new("/maestro_ok", id, m.Address, resetId)];
                }
            default: throw new ArgumentException("Unknown command: " + m.Address);
        }
        
    }

    // Control values always come first; selectors are carried in the OSC address.
    // No arguments means read. Replies use the same address and normalized value.
    private IReadOnlyList<OscMessage> HandleControl(OscMessage m)
    {
        try
        {
            string[] parts = m.Address.Split('/');
            if (parts.Length != 4 || parts[2].Length == 0 || parts[3].Length == 0 || m.Arguments.Length > 1)
                throw new ArgumentException("Control address must be /maestro_KIND/device/control with zero arguments to read or one value to write");
            string id = BackendValidation.DeviceId(parts[2]);
            string control = parts[3]; bool write = m.Arguments.Length == 1;
            bool isGamepad = IsGamepadDevice(id);
            object value;
            switch (parts[1])
            {
                case "maestro_axis":
                    if (isGamepad && TryMapGamepadAxisRole(control, out string role))
                    {
                        if (write) backend.GamepadAxis(id, role, Number(m, 0));
                        value = backend.ReadGamepadAxis(id, role);
                    }
                    else
                    {
                        if (write) backend.Axis(id, control, Number(m, 0));
                        value = backend.ReadAxis(id, control);
                    }
                    break;
                case "maestro_gamepad_axis":
                    if (write) backend.GamepadAxis(id, control, Number(m, 0));
                    value = backend.ReadGamepadAxis(id, control); break;
                case "maestro_button":
                    if (isGamepad && TryMapGamepadDpadDirection(control, out int direction))
                    {
                        if (write) backend.Hat(id, 1, ButtonValue(m.Arguments[0]) ? direction : 0);
                        value = backend.ReadHat(id, 1) == direction ? 1 : 0;
                        break;
                    }
                    object selector = ResolveButtonSelector(control, isGamepad);
                    if (write) backend.Button(id, selector, ButtonValue(m.Arguments[0]));
                    value = backend.ReadButton(id, selector); break;
                case "maestro_hat":
                    int index = ResolveHatIndex(control, isGamepad);
                    if (write)
                    {
                        float position = Number(m, 0);
                        if (position < 0 || position > 8 || position != MathF.Truncate(position))
                            throw new ArgumentException("Hat position must be an integer from 0 to 8");
                        backend.Hat(id, index, (int)position);
                    }
                    value = backend.ReadHat(id, index); break;
                default: throw new ArgumentException("Unknown control address");
            }
            if (write) return [];
            return [new OscMessage(m.Address, value)];
        }
        catch (Exception ex)
        {
            return [Error(-1, m.Address, ex is KeyNotFoundException ? "not_found" : ex is ArgumentException ? "bad_arguments" : "backend_error",
                ex.Message.Length > 1500 ? ex.Message[..1500] : ex.Message)];
        }
    }

    private bool IsGamepadDevice(string id)
    {
        if (_gamepadCache.TryGetValue(id, out bool cached)) return cached;
        var caps = backend.Capabilities(id);
        bool isGamepad = caps.Kind.Equals("gamepad", StringComparison.OrdinalIgnoreCase) ||
            caps.Type.Equals("gamepad", StringComparison.OrdinalIgnoreCase) ||
            caps.Id.Equals("xbox-360-wireless", StringComparison.OrdinalIgnoreCase);
        _gamepadCache[id] = isGamepad;
        return isGamepad;
    }

    private static bool TryMapGamepadAxisRole(string control, out string role)
    {
        role = control.ToUpperInvariant() switch
        {
            "LX" or "X" => "LX",
            "LY" or "Y" => "LY",
            "RX" => "RX",
            "RY" => "RY",
            "LT" or "Z" => "LT",
            "RT" or "RZ" => "RT",
            _ => ""
        };
        return role.Length != 0;
    }
    private static object ResolveButtonSelector(string control, bool isGamepad)
    {
        if (int.TryParse(control, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int number)) return number;
        if (!isGamepad) return control;
        return control.ToUpperInvariant() switch
        {
            "LB" or "L1" => 5,
            "RB" or "R1" => 6,
            "BACK" or "SELECT" => 7,
            "START" => 8,
            "GUIDE" or "XBOX" => 9,
            "LS" or "L3" => 10,
            "RS" or "R3" => 11,
            _ => control
        };
    }
    private static bool TryMapGamepadDpadDirection(string control, out int direction)
    {
        direction = control.ToUpperInvariant() switch
        {
            "DPAD_UP" or "DUP" or "UP" => 1,
            "DPAD_RIGHT" or "DRIGHT" or "RIGHT" => 3,
            "DPAD_DOWN" or "DDOWN" or "DOWN" => 5,
            "DPAD_LEFT" or "DLEFT" or "LEFT" => 7,
            _ => 0
        };
        return direction != 0;
    }
    private static int ResolveHatIndex(string control, bool isGamepad)
    {
        if (int.TryParse(control, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int index)) return index;
        if (isGamepad && (control.Equals("hat", StringComparison.OrdinalIgnoreCase) ||
            control.Equals("dpad", StringComparison.OrdinalIgnoreCase))) return 1;
        throw new ArgumentException("Hat selector must be an integer index");
    }
    private static bool ButtonValue(object? arg) => arg switch
    {
        bool b => b,
        int n => n != 0,
        long n => n != 0,
        float f when float.IsFinite(f) => f != 0,
        double d when double.IsFinite(d) => d != 0,
        _ => throw new ArgumentException("Button value must be finite numeric (0=released, nonzero=pressed) or OSC boolean")
    };

    private static IEnumerable<OscMessage> Page(OscMessage m, int id, IReadOnlyList<object> rows, string address)
    {
        if (m.Arguments.Length != 1 && m.Arguments.Length != 3)
            throw new ArgumentException("List arguments: requestId [, offset, limit]");
        int offset = m.Arguments.Length == 3 ? Integer(m, 1) : 0;
        int limit = m.Arguments.Length == 3 ? Integer(m, 2) : 100;
        if (offset < 0 || limit is < 1 or > 200) throw new ArgumentException("Offset must be >=0; limit must be 1..200");
        int take = Math.Min(limit, Math.Max(0, rows.Count - offset));
        var replies = new List<OscMessage>();
        for (int i = 0; i < take; i++) replies.Add(new(address, id, offset + i, ToJson(rows[offset + i])));
        replies.Add(new("/maestro_done", id, m.Address, rows.Count, offset, take));
        return replies;
    }
    private static void Count(OscMessage m, int count)
    {
        if (m.Arguments.Length != count) throw new ArgumentException($"{m.Address} expects {count} arguments including requestId");
    }
    private static string Text(OscMessage m, int i) => m.Arguments[i] is string s && s.Length is > 0 and <= 256
        ? s : throw new ArgumentException($"Argument {i} must be a nonempty string of at most 256 characters");
    private static int Integer(OscMessage m, int i) => m.Arguments[i] is int n ? n : throw new ArgumentException($"Argument {i} must be OSC int32");
    private static float Number(OscMessage m, int i) => m.Arguments[i] switch
    {
        float f when float.IsFinite(f) => f,
        double d when double.IsFinite(d) && d >= -float.MaxValue && d <= float.MaxValue => (float)d,
        int n => n,
        _ => throw new ArgumentException($"Argument {i} must be a finite OSC float, double or int32")
    };
    private static bool Boolean(OscMessage m, int i) => m.Arguments[i] switch
    {
        bool b => b,
        int n => n != 0,
        long n => n != 0,
        float f when float.IsFinite(f) => f != 0,
        double d when double.IsFinite(d) => d != 0,
        _ => throw new ArgumentException($"Argument {i} must be OSC boolean or numeric")
    };

    public static OscMessage Error(int id, string address, string code, string message) => new("/maestro_error", id, address.Length > 512 ? address[..512] : address, code, message.Length > 1500 ? message[..1500] : message);

    private static string FormatArguments(object?[] args) => string.Join(", ", args.Select(a => a switch
    {
        null => "null",
        string s => '"' + s + '"',
        _ => Convert.ToString(a, System.Globalization.CultureInfo.InvariantCulture) ?? a.ToString() ?? ""
    }));
}
