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

using System.Text.Json;

namespace GEXMaestroBridgeService;

public sealed class RetainedIdentityException(
    string message = "HIDMaestro still holds a deleted device identity. Close apps using the devices and restart the bridge on the host.",
    Exception? inner = null) : InvalidOperationException(message, inner);

public sealed record DeviceDefinition(string Id, string Kind, string ProfileId, string Name,
    int Buttons = 0, int Axes = 0, int Hats = 0, int VendorId = 0x001, int ProductId = 0x001, bool Enabled = true);

// Configuration survives restarts; input state intentionally restarts neutral.
public sealed class DefinitionCatalog(IMaestroBackend backend, int maxDevices, string? path = null)
{
    private Dictionary<string, DeviceDefinition> _items = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public IReadOnlyList<DeviceDefinition> Definitions() => _items.Values
        .OrderBy(d => GexDeviceIdentity.SortOrder(d.Id)).ThenBy(d => d.Id, StringComparer.Ordinal).ToArray();

    public void Restore(Action<DeviceDefinition, InvalidOperationException>? onActivationFailure = null)
    {
        if (path is null || !File.Exists(path)) return;
        var rows = JsonSerializer.Deserialize<DeviceDefinition[]>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Device definitions file is empty");
        if (rows.Length > 256) throw new InvalidDataException("Too many saved definitions");
        var loaded = new Dictionary<string, DeviceDefinition>(StringComparer.Ordinal);
        foreach (var saved in rows.OrderBy(d => GexDeviceIdentity.SortOrder(d.Id)).ThenBy(d => d.Id, StringComparer.Ordinal))
        {
            var row = NormalizeDefinition(saved, loaded.Values.Concat(rows.Where(d => d.ProductId != 1)));
            Validate(row);
            if (!loaded.TryAdd(row.Id, row)) throw new InvalidDataException("Duplicate device definition: " + row.Id);
        }
        if (loaded.Values.Count(d => d.Enabled) > maxDevices) throw new InvalidDataException("Saved enabled devices exceed MaxDevices");
        _items = loaded;
        if (!rows.SequenceEqual(Definitions())) Save(loaded.Values);
        foreach (var row in Definitions().Where(d => d.Enabled))
        {
            try { ActivateBackend(row); }
            catch (InvalidOperationException error) when (onActivationFailure is not null)
            {
                // Keep the saved definition enabled for a manual retry or the next startup.
                onActivationFailure(row, error);
            }
        }
    }
    public DeviceInfo DefineAndActivate(DeviceDefinition definition, bool overwrite = false)
    {
        definition = NormalizeDefinition(definition, _items.Values);
        Validate(definition);
        if (_items.TryGetValue(definition.Id, out var old) && (old with { Enabled = true }) != (definition with { Enabled = true }))
            if (overwrite)
               Deactivate(definition.Id);
            else
                throw new InvalidOperationException("ID has another saved definition; delete it before changing its layout/profile");
        Limit(definition.Id);
        bool wasActive = backend.Devices().Any(d => d.Id == definition.Id);
        var info = ActivateBackend(definition);
        try { Save(_items.Values.Where(d => d.Id != definition.Id).Append(definition with { Enabled = true })); }
        catch { if (!wasActive) backend.Remove(definition.Id); throw; }
        return info;
    }
    internal DeviceInfo? ApplyRailInstallRequest(string request)
    {
        if (!File.Exists(request)) return null;
        var device = EnsureRailCab();
        File.Delete(request);
        return device;
    }

    private DeviceInfo EnsureRailCab()
    {
        var existing = Definitions().Where(row => row.Kind == "profile" &&
            row.ProfileId.Equals(RailCab.ProfileId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(row => row.Enabled).FirstOrDefault();
        if (existing is not null)
            return backend.Devices().FirstOrDefault(device => device.Id == existing.Id) ?? Activate(existing.Id);

        string? id = Enumerable.Range(1, GexDeviceIdentity.MaxDevices)
            .Select(number => $"gex-{number}").FirstOrDefault(candidate => !_items.ContainsKey(candidate));
        if (id is null) throw new InvalidOperationException("No free GEX joystick slot for the rail cab.");
        return DefineAndActivate(new(id, "profile", RailCab.ProfileId, RailCab.Name,
            VendorId: RailCab.VendorId, ProductId: RailCab.ProductId));
    }

    public DeviceInfo Activate(string id)
    {
        var d = Get(id); return DefineAndActivate(d with { Enabled = true });
    }

    public DeviceInfo Recreate(string id)
    {
        // Keep the saved definition intact even if Windows refuses the new controller.
        var definition = Get(id);
        Limit(id);
        if (backend.Devices().Any(device => device.Id == id)) backend.Remove(id);
        return definition.Enabled ? ActivateBackend(definition) : Activate(id);
    }
    public void Deactivate(string id)
    // deactivate a device definition; if it is active, remove it from the backend. If the backend removal fails, restore the prior state.
    {
        var d = Get(id);
        // Save first; on hardware failure retain the prior definition where possible.
        Save(_items.Values.Select(x => x.Id == id ? x with { Enabled = false } : x));
        try { if (backend.Devices().Any(x => x.Id == id)) backend.Remove(id); }
        catch { Save(_items.Values.Select(x => x.Id == id ? d : x)); throw; }
    }


    public void DeleteAll()
    {
        var previous = Definitions();
        Save(Array.Empty<DeviceDefinition>());
        try { backend.RemoveAll(); }
        // A restart must not restore devices the user just deleted.
        catch (RetainedIdentityException) { throw; }
        catch { Save(previous); throw; }
        finally { GexDeviceIdentity.ForgetAll(); }
    }

    public void DeleteMatching(int vendorId, int productId)
    {
        foreach (var d in Definitions().Where(d => d.VendorId == vendorId && d.ProductId == productId))
            if (!Delete(d.Id)) throw new InvalidOperationException("Could not delete " + d.Id);
    }

    public bool Delete(string id)
    {
        bool active = backend.Devices().Any(device => device.Id == id);
        if (_items.TryGetValue(id, out var saved))
        {
            Save(_items.Values.Where(x => x.Id != id));
            try { if (active) backend.Remove(id); }
            catch { Save(_items.Values.Append(saved)); return false; }
        }
        else if (active) backend.Remove(id);
        else throw new KeyNotFoundException("Unknown definition: " + id);
        GexDeviceIdentity.Forget(id);
        backend.VerifyDeleted(id);
        return true;
    }
    public DeviceDefinition Rename(string id, string name)
    {
        if (GexDeviceIdentity.DisplayName(id, name) != name)
            throw new ArgumentException("A generated GEX joystick name must match its service ID; custom names are supported.");
        var old = Get(id); var updated = old with { Name = name }; Validate(updated);
        if (old.Name == name) return old;
        bool active = backend.Devices().Any(d => d.Id == id);
        if (active)
        {
            backend.Remove(id);
            try { ActivateBackend(updated); }
            catch { ActivateBackend(old); throw; }
        }
        try { Save(_items.Values.Select(d => d.Id == id ? updated : d)); }
        catch
        {
            if (active) { backend.Remove(id); ActivateBackend(old); }
            throw;
        }
        return updated;
    }
    private DeviceDefinition Get(string id) => _items.TryGetValue(id, out var d) ? d : throw new KeyNotFoundException("Unknown definition: " + id);
    private void Limit(string id)
    {
        var devices = backend.Devices();
        if (devices.Count >= maxDevices && !devices.Any(d => d.Id == id)) throw new InvalidOperationException("Configured active device limit reached");
        if (!_items.ContainsKey(id) && _items.Count >= 256) throw new InvalidOperationException("Definition limit reached (256)");
    }
    private DeviceInfo ActivateBackend(DeviceDefinition d) => d.Kind switch
    {
        "custom" => backend.CreateCustom(d.Id, d.Name, d.Buttons, d.Axes, d.Hats, d.VendorId, d.ProductId),
        "gamepad" => backend.CreateGamepad(d.Id, d.Name),
        _ => backend.Create(d.Id, d.ProfileId, d.Name)
    };

    private static DeviceDefinition NormalizeDefinition(DeviceDefinition d, IEnumerable<DeviceDefinition> existing)
    {
        d = GexDeviceIdentity.Normalize(d);
        // Named custom IDs have no numeric GEX slot. Allocate once from a third
        // family and persist it; a rename, edit or restart must not reassign it.
        var rows = existing.ToArray();
        if (d.VendorId == GexDeviceIdentity.VendorId && d.ProductId is >= 0x4701 and <= 0x49FF &&
            rows.Any(row => row.Id != d.Id && row.VendorId == d.VendorId && row.ProductId == d.ProductId))
            throw new InvalidOperationException($"GEX product ID 0x{d.ProductId:X4} is already assigned to another device");
        if (d.Kind != "custom" || d.VendorId != GexDeviceIdentity.VendorId || d.ProductId != 1) return d;
        var prior = rows.FirstOrDefault(row => row.Id == d.Id && row.VendorId == d.VendorId &&
            row.ProductId is >= 0x4901 and <= 0x49FF);
        if (prior != null) return d with { ProductId = prior.ProductId };
        var occupied = rows.Where(row => row.Id != d.Id && row.VendorId == d.VendorId).Select(row => row.ProductId).ToHashSet();
        int pid = Enumerable.Range(0x4901, 255).FirstOrDefault(pid => !occupied.Contains(pid));
        if (pid == 0) throw new InvalidOperationException("GEX named custom product IDs are exhausted");
        return d with { ProductId = pid };
    }

    private static void Validate(DeviceDefinition d)
    {
        BackendValidation.DeviceId(d.Id);
        if (string.IsNullOrWhiteSpace(d.Name) || d.Name.Length > 128) throw new ArgumentException("Device name must have 1..128 characters");
        if (d.Kind == "custom")
        {
            CustomJoystick.Validate(d.Buttons, d.Axes, d.Hats);
            if (string.IsNullOrWhiteSpace(d.Name) || d.Name.Length > 128) throw new ArgumentException("Custom name must have 1..128 characters");
        }
        else if (d.Kind == "gamepad")
        {
            if (string.IsNullOrWhiteSpace(d.Name) || d.Name.Length > 128) throw new ArgumentException("Gamepad name must have 1..128 characters");
        }
        else if (d.Kind != "profile" || string.IsNullOrWhiteSpace(d.ProfileId)) throw new ArgumentException("Invalid definition kind/profile ID");
    }
    private void Save(IEnumerable<DeviceDefinition> rows)
    {
        var next = rows.ToDictionary(d => d.Id, StringComparer.Ordinal);
        if (path is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] data = JsonSerializer.SerializeToUtf8Bytes(next.Values
                    .OrderBy(d => GexDeviceIdentity.SortOrder(d.Id)).ThenBy(d => d.Id, StringComparer.Ordinal), Json);
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                { file.Write(data); file.Flush(flushToDisk: true); }
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        _items = next;
    }
}
