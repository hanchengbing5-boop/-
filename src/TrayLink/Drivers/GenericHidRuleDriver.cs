using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using TrayLink.Core.Config;
using TrayLink.Core.Interfaces;
using TrayLink.Core.Models;
using TrayLink.Native;

namespace TrayLink.Drivers;

internal sealed class GenericHidRuleDriver : IMouseControlProvider
{
    private sealed record RuleFile(Rule[] Rules);
    private sealed record Command(string Report, string ResponsePrefix, int? ValueOffset);
    private sealed record Rule(bool Enabled, bool AllowWrites, string Vid, string Pid, string UsagePage, string Usage,
        Command Query, Command? WriteDpi, Command? WritePollingRate,
        int? DpiOffset, int? BatteryOffset, int? PollingRateOffset, bool LittleEndian,
        int[]? DpiStages, int[]? PollingRates);

    private sealed record Operation(byte[] Report, byte[] Prefix, int? ValueOffset)
    {
        public static Operation? Parse(Command? command, bool setter = false)
        {
            if (command is null || string.IsNullOrWhiteSpace(command.Report) || string.IsNullOrWhiteSpace(command.ResponsePrefix)) return null;
            byte[] data = Convert.FromHexString(command.Report.Replace(" ", ""));
            byte[] prefix = Convert.FromHexString(command.ResponsePrefix.Replace(" ", ""));
            if (data.Length is < 2 or > 256 || prefix.Length is < 2 or > 256 ||
                setter && (command.ValueOffset is not int offset || offset < 1 || offset > data.Length - 2)) return null;
            return new Operation(data, prefix, command.ValueOffset);
        }
    }

    private readonly DeviceInfo device;
    private readonly HidIdentity identity;
    private readonly Rule rule;
    private readonly Operation query;
    private readonly Operation? writeDpi, writePollingRate;
    private readonly Func<bool> writesEnabled;
    private readonly CancellationToken lifetime;
    private readonly SemaphoreSlim gate = new(1);
    private volatile MouseState? state;

    private GenericHidRuleDriver(DeviceInfo device, HidIdentity identity, Rule rule, Operation query,
        Operation? writeDpi, Operation? writePollingRate, Func<bool> writesEnabled, CancellationToken lifetime)
    {
        this.device = device;
        this.identity = identity;
        this.rule = rule;
        this.query = query;
        this.writeDpi = writeDpi;
        this.writePollingRate = writePollingRate;
        this.writesEnabled = writesEnabled;
        this.lifetime = lifetime;
    }

    public static GenericHidRuleDriver? TryCreate(DeviceInfo device, Func<bool> writesEnabled, CancellationToken token)
    {
        string path = Path.Combine(UserDeviceRuleStore.AppData, "hid_rules.json");
        if (!File.Exists(path)) return null;
        try
        {
            var configured = JsonSerializer.Deserialize<RuleFile>(File.ReadAllText(path), UserDeviceRuleStore.Json);
            foreach (var rule in configured?.Rules ?? [])
            {
                if (rule is null || !rule.Enabled || !Hex(rule.Vid, out ushort vid) || !Hex(rule.Pid, out ushort pid) ||
                    !Hex(rule.UsagePage, out ushort page) || !Hex(rule.Usage, out ushort usage)) continue;
                var identity = new HidIdentity(vid, pid, page, usage);
                if (!identity.Matches(device) || Operation.Parse(rule.Query) is not { } query) continue;
                var dpi = rule.DpiOffset.HasValue ? Operation.Parse(rule.WriteDpi, setter: true) : null;
                var rate = rule.PollingRateOffset.HasValue ? Operation.Parse(rule.WritePollingRate, setter: true) : null;
                return new GenericHidRuleDriver(device, identity, rule, query, dpi, rate, writesEnabled, token);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            Trace.TraceWarning($"读取自定义 HID 规则失败：{ex.Message}");
        }
        return null;
    }

    public bool SupportsHardwareDpi => state?.Dpi is > 0;

    public async Task<MouseState?> GetStateAsync()
    {
        var report = await ExchangeAsync(query);
        if (report is null) return state = null;
        int? dpi = ReadValue(report, rule.DpiOffset);
        int? rate = ReadValue(report, rule.PollingRateOffset);
        int? battery = rule.BatteryOffset is int offset && offset >= 1 && offset < report.Length &&
            report[offset] <= 100 ? report[offset] : null;
        return state = new MouseState(dpi is > 0 ? dpi : null, Choices(rule.DpiStages), rate is > 0 ? rate : null, battery,
            PollingRates: writePollingRate is null ? [] : Choices(rule.PollingRates),
            CanWriteDpi: dpi is > 0 && writeDpi is not null && rule.AllowWrites && writesEnabled());
    }

    public async Task<bool> SetDpiAsync(int dpi) => state?.DpiStages.Contains(dpi) == true &&
        await ApplyAsync(writeDpi, dpi, rule.DpiOffset);

    public Task<bool> SetDpiStageAsync(int stageIndex)
    {
        var values = state?.DpiStages;
        return values is not null && stageIndex >= 0 && stageIndex < values.Count
            ? SetDpiAsync(values[stageIndex]) : Task.FromResult(false);
    }

    public async Task<bool> SetPollingRateAsync(int hz) => state?.PollingRates?.Contains(hz) == true &&
        await ApplyAsync(writePollingRate, hz, rule.PollingRateOffset);

    private Task<bool> ApplyAsync(Operation? command, int value, int? readOffset)
    {
        if (command?.ValueOffset is not int offset || !rule.AllowWrites || !writesEnabled() ||
            value is <= 0 or > ushort.MaxValue) return Task.FromResult(false);

        var bytes = (byte[])command.Report.Clone();
        if (rule.LittleEndian) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), (ushort)value);
        else BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset), (ushort)value);

        return RunAsync(false, async () =>
        {
            if (!writesEnabled() || await ExchangeCoreAsync(command with { Report = bytes }) is null) return false;
            var reply = await ExchangeCoreAsync(query);
            return reply is not null && ReadValue(reply, readOffset) == value;
        });
    }

    private Task<byte[]?> ExchangeAsync(Operation operation) => RunAsync<byte[]?>(null, () => ExchangeCoreAsync(operation));

    private async Task<byte[]?> ExchangeCoreAsync(Operation operation)
    {
        using var hid = HidTransport.Open(device, identity, operation.Prefix[0], operation.Report[0]);
        return hid is null ? null : await hid.ExchangeAsync(operation.Report,
            data => data.AsSpan().StartsWith(operation.Prefix), lifetime).ConfigureAwait(false);
    }

    private Task<T> RunAsync<T>(T fallback, Func<Task<T>> action) => Task.Run(async () =>
    {
        try
        {
            await gate.WaitAsync(lifetime).ConfigureAwait(false);
            try { return await action().ConfigureAwait(false); }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceInformation($"自定义 HID {identity.Vid:X4}:{identity.Pid:X4} 请求失败：{ex.Message}");
            return fallback;
        }
    });

    private int? ReadValue(byte[] data, int? offset)
    {
        if (offset is not int index || index < 1 || index > data.Length - 2) return null;
        return rule.LittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(index))
            : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index));
    }

    private static int[] Choices(int[]? choices) => (choices ?? []).Where(value => value is > 0 and <= ushort.MaxValue)
        .Distinct().Order().ToArray();
    private static bool Hex(string value, out ushort result) => ushort.TryParse(value, NumberStyles.HexNumber,
        CultureInfo.InvariantCulture, out result);
}
