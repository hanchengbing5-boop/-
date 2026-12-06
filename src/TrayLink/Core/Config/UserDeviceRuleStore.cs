using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using TrayLink.Core.Models;

namespace TrayLink.Core.Config;

internal sealed record UserDeviceRule(string Name, DeviceKind? Kind = null);

internal sealed class UserDeviceRuleStore
{
    internal static readonly string AppData = Environment.GetEnvironmentVariable("TRAYLINK_DATA_DIR") is { Length: > 0 } isolated
        ? Path.GetFullPath(isolated) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrayLink");
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private readonly string path = Path.Combine(AppData, "user_devices.json");
    private Dictionary<string, UserDeviceRule> rules;
    public UserDeviceRuleStore() => rules = Load();
    public UserDeviceRule? Find(string id) => rules.GetValueOrDefault(id);

    public UserDeviceRule? FindAny(params string?[] ids)
    {
        foreach (string? id in ids)
        {
            if (!string.IsNullOrEmpty(id) && rules.TryGetValue(id, out var rule)) return rule;
        }
        return null;
    }

    public void Save(string id, UserDeviceRule? rule, string? legacyId = null)
    {
        var next = new Dictionary<string, UserDeviceRule>(rules, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(legacyId) && !StringComparer.OrdinalIgnoreCase.Equals(legacyId, id))
            next.Remove(legacyId);
        if (rule is null) next.Remove(id);
        else next[id] = rule;
        Write(path, next);
        rules = next;
    }

    internal static void Write<T>(string file, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temporary = file + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, file, overwrite: true);
    }

    private Dictionary<string, UserDeviceRule> Load()
    {
        try
        {
            if (File.Exists(path))
            {
                var result = JsonSerializer.Deserialize<Dictionary<string, UserDeviceRule>>(File.ReadAllText(path), Json);
                var loaded = new Dictionary<string, UserDeviceRule>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in result ?? [])
                {
                    if (pair.Value is not { Name.Length: > 0 } value || value.Kind == DeviceKind.Hub) continue;
                    string key = NormalizeLegacyKey(pair.Key);
                    loaded[key] = value;
                }
                return loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Trace.TraceWarning($"无法加载设备标记：{ex.Message}");
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeLegacyKey(string key)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            key, @"^usb:USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})\\([^:\\]+):([A-Za-z]+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) return key;
        string vid = match.Groups[1].Value.ToUpperInvariant();
        string pid = match.Groups[2].Value.ToUpperInvariant();
        string suffix = match.Groups[3].Value;
        string kind = match.Groups[4].Value;
        return suffix.Contains('&') ? $"usb-vp:{vid}:{pid}:{kind}" : $"usb-sn:{vid}:{pid}:{suffix}:{kind}";
    }
}
