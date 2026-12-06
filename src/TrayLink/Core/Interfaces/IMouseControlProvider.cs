using TrayLink.Core.Models;

namespace TrayLink.Core.Interfaces;

internal interface IMouseControlProvider
{
    bool SupportsHardwareDpi { get; }
    Task<MouseState?> GetStateAsync();
    Task<bool> SetDpiAsync(int dpi);
    Task<bool> SetDpiStageAsync(int stageIndex);
    Task<bool> SetPollingRateAsync(int hz);
}
