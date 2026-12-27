using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using TrayLink.Core.Models;

namespace TrayLink.Core.Config;

public enum MiddleClickAction { None, CycleMouse, ToggleMute }

internal sealed record AppConfig
{
    public bool AlwaysShowHub { get; init; } = true;
    public Slot[] DisabledSlots { get; init; } = [];
    public bool HardwareWrites { get; init; }
    public int[] SpeedPresets { get; init; } = [5, 10, 17];
    public MiddleClickAction MouseMiddle { get; init; } = MiddleClickAction.CycleMouse;
    public MiddleClickAction AudioMiddle { get; init; } = MiddleClickAction.ToggleMute;
    public bool FloatingBar { get; init; }
    public string? LastPhoneAudioDeviceId { get; init; }
    public bool AutoConnectPhoneAudio { get; init; }
    public bool AutoReconnectPhoneAudio { get; init; } = true;
    public bool FallbackAnalogAudio { get; init; }
    public bool FloatingLocked { get; init; }
    public double? FloatingX { get; init; }
    public double? FloatingY { get; init; }
    public bool ShowConnectPopup { get; init; } = true;
}

internal sealed class AppConfigService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "TrayLink";
    private readonly string path = Path.Combine(UserDeviceRuleStore.AppData, "settings.json");
    public AppConfig Current { get; private set; }
    public AppConfigService() => Current = Load();
    public event Action? Changed;

    public void Save(AppConfig config)
    {
        UserDeviceRuleStore.Write(path, config);
        Current = config;
        Changed?.Invoke();
    }

    public static bool StartupEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string value && value.Length > 0;
        }
    }

    public static void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled) key.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(RunName, throwOnMissingValue: false);
    }

    private AppConfig Load()
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), UserDeviceRuleStore.Json) is { } config)
            {
                var speeds = (config.SpeedPresets ?? []).Where(value => value is >= 1 and <= 20).Distinct().Take(4).ToArray();
                return config with
                {
                    SpeedPresets = speeds.Length >= 3 ? speeds : [5, 10, 17],
                    DisabledSlots = (config.DisabledSlots ?? []).Where(slot => slot != Slot.Hub).Distinct().ToArray()
                };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning($"读取设置失败：{ex.Message}");
        }
        return new AppConfig();
    }
}
