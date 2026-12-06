using TrayLink.Core.Config;
using TrayLink.Core.Interfaces;
using TrayLink.Core.Models;
using TrayLink.Drivers;

namespace TrayLink.Services;

internal sealed class MouseControlService(AppConfigService config, SynchronizationContext ui) : IDisposable
{
    private readonly Dictionary<string, Hardware> hardware = new(StringComparer.Ordinal);
    private readonly HashSet<string> unsupported = new(StringComparer.Ordinal);
    private Task<bool>? activeCycle;
    private global::System.Threading.Timer? refresh;
    private bool disposed;
    public SystemMouseSpeedProvider System { get; } = new(() => config.Current.SpeedPresets);
    public IReadOnlyList<int> Presets => config.Current.SpeedPresets;
    public bool WritesEnabled => config.Current.HardwareWrites;
    public void EnableHardwareWrites()
    {
        if (!config.Current.HardwareWrites)
            config.Save(config.Current with { HardwareWrites = true });
    }
    public event Action? Changed;

    private sealed class Hardware(CancellationTokenSource lifetime, IMouseControlProvider provider)
    {
        public CancellationTokenSource Lifetime { get; } = lifetime;
        public IMouseControlProvider Provider { get; } = provider;
        public MouseState? State { get; set; }
        public bool Loading { get; set; }
    }

    public void Watch(IEnumerable<DeviceInfo> devices)
    {
        if (disposed) return;
        var mice = devices.Where(device => device.Kind == DeviceKind.Mouse && device.UsbInstance is not null)
            .ToDictionary(device => device.Id, StringComparer.Ordinal);
        foreach (string id in hardware.Keys.Except(mice.Keys).ToArray()) Remove(id);
        unsupported.RemoveWhere(id => !mice.ContainsKey(id));
        foreach (var mouse in mice.Values)
        {
            if (hardware.ContainsKey(mouse.Id) || unsupported.Contains(mouse.Id)) continue;
            var token = new CancellationTokenSource();
            var provider = (IMouseControlProvider?)GenericHidRuleDriver.TryCreate(mouse, () => WritesEnabled, token.Token);
            if (provider is null && CompXMouseDriver.Supports(mouse))
                provider = new CompXMouseDriver(mouse, () => WritesEnabled, token.Token);
            if (provider is null && RapooMouseDriver.Supports(mouse))
                provider = new RapooMouseDriver(mouse, () => WritesEnabled, token.Token, () => ui.Post(_ =>
                {
                    if (!disposed && hardware.TryGetValue(mouse.Id, out var existing) &&
                        existing.Provider is RapooMouseDriver rapoo && rapoo.LatestState is { } latest)
                    {
                        existing.State = latest;
                        Changed?.Invoke();
                    }
                }, null));
            if (provider is null && LogitechHidPlusPlusDriver.Supports(mouse))
                provider = new LogitechHidPlusPlusDriver(mouse, () => WritesEnabled, token.Token);
            if (provider is null)
            {
                unsupported.Add(mouse.Id);
                token.Dispose();
                continue;
            }
            var item = new Hardware(token, provider);
            hardware[mouse.Id] = item;
            _ = RefreshAsync(mouse.Id, item);
        }
        if (hardware.Count > 0)
            refresh ??= new global::System.Threading.Timer(_ => ui.Post(_ => Refresh(), null), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
        else
        {
            refresh?.Dispose();
            refresh = null;
        }
    }

    public MouseState? State(DeviceInfo device) => hardware.GetValueOrDefault(device.Id)?.State;
    public bool Loading(DeviceInfo device) => hardware.GetValueOrDefault(device.Id)?.Loading == true;
    public IMouseControlProvider? Provider(DeviceInfo device) => hardware.GetValueOrDefault(device.Id)?.Provider;

    public void Refresh()
    {
        if (disposed) return;
        foreach (var (id, item) in hardware.ToArray()) _ = RefreshAsync(id, item);
    }

    public void Refresh(DeviceInfo device)
    {
        if (disposed || !hardware.TryGetValue(device.Id, out var item)) return;
        _ = RefreshAsync(device.Id, item);
    }

    private async Task RefreshAsync(string id, Hardware item)
    {
        if (item.Loading) return;
        item.Loading = true;
        try
        {
            var result = await item.Provider.GetStateAsync();
            if (!disposed && hardware.GetValueOrDefault(id) == item && (result is not null || item.State is null))
                item.State = result;
        }
        finally
        {
            item.Loading = false;
            if (!disposed && hardware.GetValueOrDefault(id) == item) Changed?.Invoke();
        }
    }

    public DeviceInfo Annotate(DeviceInfo device)
    {
        var state = State(device);
        return state is null ? device : device with
        {
            Battery = state.Offline ? null : state.Battery ?? device.Battery,
            Charging = !state.Offline && state.Charging,
            Dpi = state.Dpi,
            Offline = state.Offline
        };
    }

    public async Task<bool> StepAsync(DeviceInfo device, int direction)
    {
        if (direction == 0 || activeCycle is { IsCompleted: false }) return false;
        activeCycle = StepCoreAsync(device, direction);
        return await activeCycle;
    }

    private async Task<bool> StepCoreAsync(DeviceInfo device, int direction)
    {
        if (hardware.GetValueOrDefault(device.Id) is { State: { Dpi: int dpi } state } item &&
            WritesEnabled && state.CanWriteDpi)
        {
            if (state.MinDpi is int minDpi && state.MaxDpi is int maxDpi)
            {
                int targetDpi = Math.Clamp(dpi + (direction > 0 ? state.DpiStep : -state.DpiStep), minDpi, maxDpi);
                if (targetDpi == dpi) return false;
                bool ok = await item.Provider.SetDpiAsync(targetDpi);
                await RefreshAsync(device.Id, item);
                return ok;
            }
            if (state.DpiStages.Count > 1)
            {
                var ordered = state.DpiStages.Order().ToArray();
                int idx = Enumerable.Range(0, ordered.Length).MinBy(i => Math.Abs(ordered[i] - dpi));
                int next = Math.Clamp(idx + (direction > 0 ? 1 : -1), 0, ordered.Length - 1);
                if (next == idx) return false;
                bool success = await item.Provider.SetDpiAsync(ordered[next]);
                await RefreshAsync(device.Id, item);
                return success;
            }
        }
        var system = System.ReadState();
        if (system.SystemSpeed is not int speed) return false;
        int target = Math.Clamp(speed + (direction > 0 ? 1 : -1), 1, 20);
        return target != speed && System.SetSpeed(target);
    }

    public async Task<bool> CycleAsync(DeviceInfo device)
    {
        if (activeCycle is { IsCompleted: false }) return false;
        activeCycle = CycleCoreAsync(device);
        return await activeCycle;
    }

    private async Task<bool> CycleCoreAsync(DeviceInfo device)
    {
        if (hardware.GetValueOrDefault(device.Id) is { State: { Dpi: int dpi } state } item)
        {
            if (!WritesEnabled || !state.CanWriteDpi || state.DpiStages.Count == 0) return false;
            bool success = state.ActiveStage >= 0 && state.DpiStages.Count > 1
                ? await item.Provider.SetDpiStageAsync((state.ActiveStage + 1) % state.DpiStages.Count)
                : await item.Provider.SetDpiAsync(Next(QuickDpi(state), dpi));
            await RefreshAsync(device.Id, item);
            return success;
        }
        var system = await System.GetStateAsync();
        return system?.SystemSpeed is int speed && System.SetSpeed(Next(Presets, speed));
    }

    public async Task<bool> UpdateHardwareAsync(DeviceInfo device, Func<IMouseControlProvider, Task<bool>> change)
    {
        if (!WritesEnabled || !hardware.TryGetValue(device.Id, out var item)) return false;
        bool result = await change(item.Provider);
        await RefreshAsync(device.Id, item);
        return result;
    }

    public static IReadOnlyList<int> QuickDpi(MouseState state)
    {
        var stages = state.DpiStages;
        if (stages.Count <= 5) return stages;
        return new[] { 800, 1600, 3200 }.Select(target => stages.MinBy(value => Math.Abs(value - target))).Distinct().Order().ToArray();
    }

    private static int Next(IReadOnlyList<int> values, int current) =>
        values.Order().FirstOrDefault(value => value > current, values.Min());

    private void Remove(string id)
    {
        if (!hardware.Remove(id, out var item)) return;
        item.Lifetime.Cancel();
        (item.Provider as IDisposable)?.Dispose();
        item.Lifetime.Dispose();
    }

    public void Dispose()
    {
        disposed = true;
        refresh?.Dispose();
        foreach (string id in hardware.Keys.ToArray()) Remove(id);
    }
}
