using CommunityToolkit.Mvvm.ComponentModel;
using TrayLink.Core.Models;

namespace TrayLink.UI;

internal sealed class TrayViewModel : ObservableObject
{
    private readonly Dictionary<Slot, string> preferred = [];
    private IReadOnlyList<DeviceInfo> devices = [];
    public IReadOnlyList<DeviceInfo> Devices => devices;
    public IReadOnlyDictionary<Slot, DeviceInfo> Selected { get; private set; } = new Dictionary<Slot, DeviceInfo>();

    public void Update(IReadOnlyList<DeviceInfo> current)
    {
        if (devices.SequenceEqual(current)) return;
        SetProperty(ref devices, current, nameof(Devices));
        RebuildSelection();
    }

    public void Select(DeviceInfo device)
    {
        preferred[device.Slot] = device.Id;
        RebuildSelection();
    }

    private void RebuildSelection()
    {
        Selected = devices.GroupBy(device => device.Slot).ToDictionary(group => group.Key,
            group => group.FirstOrDefault(device => preferred.TryGetValue(group.Key, out var id) && device.Id == id)
                ?? group.OrderByDescending(device => device.DefaultOutput).First());
        OnPropertyChanged(nameof(Selected));
    }
}
