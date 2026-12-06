namespace TrayLink.Core.Models;

internal sealed record MouseState(int? Dpi, IReadOnlyList<int> DpiStages, int? PollingRate, int? Battery,
    int? SystemSpeed = null, bool? Acceleration = null, IReadOnlyList<int>? PollingRates = null, bool CanWriteDpi = false,
    bool Offline = false, int? MinDpi = null, int? MaxDpi = null, int DpiStep = 50, int ActiveStage = -1,
    bool Charging = false);
