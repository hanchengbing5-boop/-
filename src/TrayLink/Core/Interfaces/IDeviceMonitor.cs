using TrayLink.Core.Models;

namespace TrayLink.Core.Interfaces;

internal interface IDeviceMonitor : IDisposable
{
    IReadOnlyList<DeviceInfo> Devices { get; }
    event Action? Changed;
    void Start();
}
