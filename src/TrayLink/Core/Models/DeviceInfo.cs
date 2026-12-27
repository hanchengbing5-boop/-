namespace TrayLink.Core.Models;

public enum DeviceKind { Hub, Mouse, Audio, Keyboard, Gamepad, Bluetooth, Usb, Storage, PhoneAudio }
public enum ConnectionType { None, Wireless24G, Bluetooth, Usb, Analog }
public enum Slot { Hub, Mouse, Audio35mm, KeyboardGamepad, BluetoothOther, UsbStorageOther }

public sealed record AudioJackInfo(string Location, uint Color, string Connector = "3.5mm");
public sealed record DeviceInfo(string Id, string Name, DeviceKind Kind, ConnectionType Connection,
    string? Manufacturer = null, ushort? Vid = null, ushort? Pid = null, string? UsbInstance = null,
    int? Battery = null, AudioJackInfo? Jack = null, string? Endpoint = null,
    int? Volume = null, bool Muted = false, bool DefaultOutput = false, bool CanEject = false,
    string? Driver = null, int? Dpi = null, string? Container = null, string? HardwareName = null, bool Offline = false, bool Charging = false,
    string? CodecInfo = null, string? ExtraBattery = null)
{
    public string ConnectionLabel => Connection switch
    {
        ConnectionType.Wireless24G => "2.4G",
        ConnectionType.Bluetooth => string.IsNullOrWhiteSpace(CodecInfo) ? "蓝牙" : CodecInfo,
        ConnectionType.Usb => "USB",
        ConnectionType.Analog => Jack?.Connector ?? "模拟音频",
        _ => ""
    };

    public Slot Slot => Kind switch
    {
        DeviceKind.Mouse => Slot.Mouse,
        DeviceKind.Audio or DeviceKind.PhoneAudio => Slot.Audio35mm,
        DeviceKind.Keyboard or DeviceKind.Gamepad => Slot.KeyboardGamepad,
        DeviceKind.Hub => Slot.Hub,
        _ => Connection == ConnectionType.Bluetooth ? Slot.BluetoothOther : Slot.UsbStorageOther
    };

    public string StableUsbKey
    {
        get
        {
            if (UsbInstance is not null && Vid is ushort vid && Pid is ushort pid)
            {
                int slash = UsbInstance.LastIndexOf('\\');
                string suffix = slash >= 0 && slash < UsbInstance.Length - 1 ? UsbInstance[(slash + 1)..] : "";
                if (suffix.Length > 0 && !suffix.Contains('&'))
                    return $"usb-sn:{vid:X4}:{pid:X4}:{suffix}";
                return $"usb-vp:{vid:X4}:{pid:X4}";
            }
            return UsbInstance ?? Id;
        }
    }

    public string StableAliasKey => UsbInstance is not null && Vid.HasValue && Pid.HasValue
        ? $"{StableUsbKey}:{Kind}"
        : Id;

    public string Details => string.Join(" · ", new[]
    {
        Name, Kind == DeviceKind.PhoneAudio ? "接收中" : ConnectionLabel, Offline ? "已休眠" : null, Jack?.Location,
        !Offline && !string.IsNullOrWhiteSpace(ExtraBattery) ? ExtraBattery
            : !Offline && Battery is int battery ? (Charging ? $"{battery}% ⚡充电中" : $"{battery}%") : null,
        !Offline && Dpi is int dpi ? $"{dpi} DPI" : null,
        Muted ? "已静音" : Volume is int volume ? $"音量 {volume}%" : null
    }.Where(value => !string.IsNullOrWhiteSpace(value)));
}
