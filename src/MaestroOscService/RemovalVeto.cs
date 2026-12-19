using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace GEXMaestroBridgeService;

// A command can dispose several controllers and retry with different SDK keys.
internal sealed class RemovalVeto
{
    private readonly DateTime _start = DateTime.UtcNow;
    private readonly Dictionary<string, string> _targets = new(StringComparer.OrdinalIgnoreCase);
    public bool AttemptedRemoval { get; private set; }

    internal static IEnumerable<OscMessage> Notifications(int requestId, string address, string blockers)
    {
        // Leave room for OSC headers, address and padding. Keep complete paths together.
        const int limit = OscCodec.MaxPacketBytes - 256;
        var batch = new StringBuilder();
        int bytes = 0;
        foreach (string line in blockers.Split('\n'))
        {
            int size = Encoding.UTF8.GetByteCount(line) + 1;
            if (size > limit) continue;
            if (bytes + size > limit)
            {
                yield return new("/maestro_veto", requestId, address, batch.ToString());
                batch.Clear();
                bytes = 0;
            }
            if (bytes > 0) batch.Append('\n');
            batch.Append(line);
            bytes += size;
        }
        if (bytes > 0) yield return new("/maestro_veto", requestId, address, batch.ToString());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string device, StringBuilder target, int size);

    // Resolve on the bridge host. Looking up a PID later can identify a different process.
    private static string ImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Unknown process";
        if (!path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return path;
        var target = new StringBuilder(1024);
        foreach (string drive in Environment.GetLogicalDrives())
        {
            target.Clear();
            if (QueryDosDevice(drive[..2], target, target.Capacity) == 0) continue;
            if (path.StartsWith(target.ToString() + @"\", StringComparison.OrdinalIgnoreCase))
                return drive[..2] + path[target.Length..];
        }
        return path;
    }

    public void Track(string id, string token, bool removing = true)
    {
        _targets[token] = id;
        AttemptedRemoval |= removing;
    }

    internal string? Describe(string xml)
    {
        var data = XElement.Parse(xml).Elements().First(e => e.Name.LocalName == "EventData")
            .Elements().ToDictionary(e => (string)e.Attribute("Name")!, e => e.Value);
        var paths = (data.GetValueOrDefault("DeviceInstance") + "\n" + data.GetValueOrDefault("VetoingDevices"))
            .Split(['\r', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string path in paths)
        {
            string[] parts = path.Split('\\');
            if (parts.Length != 3 || !parts[1].Equals("HIDCLASS", StringComparison.OrdinalIgnoreCase)) continue;
            string? id = null;
            if (parts[0].Equals("ROOT", StringComparison.OrdinalIgnoreCase))
                _targets.TryGetValue(parts[2], out id);
            else if (parts[0].Equals("HID", StringComparison.OrdinalIgnoreCase))
            {
                // HID children carry only the first 32 bits of the parent hash.
                var matches = _targets.Where(t => parts[2].StartsWith(
                    $"1&{Convert.ToUInt32(t.Key.Substring(3, 8), 16):x}&0&", StringComparison.OrdinalIgnoreCase))
                    .Select(t => t.Value).Distinct().Take(2).ToArray();
                if (matches.Length == 1) id = matches[0];
            }
            if (id is null) continue;
            string name = ImagePath(data.GetValueOrDefault("ProcessName"));
            return uint.TryParse(data.GetValueOrDefault("ProcessId"), out uint pid) && pid > 0
                ? $"{id} — {name} (PID {pid})" : $"{id} — {name}";
        }
        return null;
    }

    public string? Read(bool failed, ILogger? logger)
    {
        if (_targets.Count == 0) return null;
        try
        {
            // Read structured fields, never the localized message or command line.
            string query = $"*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP'] and EventID=225 and TimeCreated[@SystemTime >= '{_start:O}']]]";
            for (int attempt = 0; ; attempt++)
            {
                using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, query) { ReverseDirection = true });
                var hits = new HashSet<string>();
                for (int i = 0; i < 128; i++)
                {
                    using var record = reader.ReadEvent();
                    if (record is null) break;
                    if (Describe(record.ToXml()) is string hit) hits.Add(hit);
                }
                if (hits.Count > 0) return string.Join("\n", hits);
                // Dispose can return normally even when the removal was vetoed.
                if (attempt == (failed ? 2 : 1)) break;
                Thread.Sleep(75);
            }
        }
        catch (Exception error)
        {
            logger?.LogWarning(error, "Could not check Windows removal veto events");
        }
        return null;
    }
}
