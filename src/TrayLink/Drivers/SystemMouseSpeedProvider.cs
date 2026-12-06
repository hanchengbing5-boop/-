using System.Runtime.InteropServices;
using TrayLink.Core.Interfaces;
using TrayLink.Core.Models;

namespace TrayLink.Drivers;

internal sealed class SystemMouseSpeedProvider(Func<IReadOnlyList<int>> presets) : IMouseControlProvider
{
    public bool SupportsHardwareDpi => false;

    public MouseState ReadState()
    {
        bool readSpeed = GetSpeed(0x0070, 0, out int speed, 0);
        int[] mouse = new int[3];
        bool readMouse = Mouse(0x0003, 0, mouse, 0);
        return new MouseState(null, [], null, null,
            readSpeed ? speed : null, readMouse ? mouse[2] != 0 : null);
    }

    public Task<MouseState?> GetStateAsync() => Task.FromResult<MouseState?>(ReadState());

    public bool SetSpeed(int speed) => speed is >= 1 and <= 20 && SetSpeedNative(0x0071, 0, speed, 3);
    public bool SetAcceleration(bool enabled)
    {
        int[] values = new int[3];
        if (!Mouse(0x0003, 0, values, 0)) return false;
        if (enabled && values[0] == 0) values[0] = 6;
        if (enabled && values[1] == 0) values[1] = 10;
        values[2] = enabled ? 1 : 0;
        return Mouse(0x0004, 0, values, 3);
    }

    public Task<bool> SetDpiAsync(int dpi) => Task.FromResult(false);
    public Task<bool> SetDpiStageAsync(int stageIndex)
    {
        var stages = presets();
        return Task.FromResult(stageIndex >= 0 && stageIndex < stages.Count && SetSpeed(stages[stageIndex]));
    }

    public Task<bool> SetPollingRateAsync(int hz) => Task.FromResult(false);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool GetSpeed(uint action, uint parameter, out int value, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SetSpeedNative(uint action, uint parameter, nint value, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool Mouse(uint action, uint parameter, [In, Out] int[] values, uint flags);
}
