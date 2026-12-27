namespace TrayLink.Services.Earbuds;

/// <summary>
/// Pluggable RFCOMM / SPP earbuds control protocol.
/// All protocols share the same dual-transport engine (BlueCaster Hi-Fi RFCOMM + Windows native RFCOMM).
/// </summary>
internal interface IEarbudsProtocol
{
    string BrandId { get; }
    string DisplayName { get; }
    bool SupportsAncByDefault { get; }
    bool SupportsLowLatencyByDefault { get; }
    Guid[] CandidateUuids { get; }

    bool MatchesName(string deviceName);
    IEnumerable<byte[]> BuildInitialQueries();
    IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx); // 0=Off, 1=ANC, 2=Transparency
    byte[]? BuildSetLowLatency(bool enabled, ProtocolSessionContext ctx) => null;
    MoondropBudsState ParseIncoming(List<byte> buffer, MoondropBudsState current, ProtocolSessionContext ctx);
}

internal sealed class ProtocolSessionContext
{
    public byte Sequence;
    public byte MoondropAncFeature;
    public bool RoseselsaUseAbMate;
    public bool SonyUseV2;
    public Guid ConnectedUuid;

    public static ProtocolSessionContext Create(Guid uuid) => new()
    {
        Sequence = 0,
        MoondropAncFeature = 32,
        RoseselsaUseAbMate = false,
        SonyUseV2 = false,
        ConnectedUuid = uuid
    };
}

internal static class EarbudsProtocolRegistry
{
    internal static readonly Guid UuidSpp = Guid.Parse("00001101-0000-1000-8000-00805f9b34fb");

    public static IReadOnlyList<IEarbudsProtocol> All { get; } =
    [
        new AppleAirPodsProtocol(),
        new HuaweiFreeBudsProtocol(),
        new OppoHeyTapProtocol(),
        new VivoTwsProtocol(),
        new SamsungBudsProtocol(),
        new SonyMdrProtocol(),
        new EdifierProtocol(),
        new MoondropGaiaProtocol(),
        new FiilAbMateProtocol(),
        new SoundcoreRoseProtocol(),
    ];

    public static IEarbudsProtocol? Match(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return null;
        return All.FirstOrDefault(p => p.MatchesName(deviceName));
    }
}
