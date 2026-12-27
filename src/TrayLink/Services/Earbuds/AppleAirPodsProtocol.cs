namespace TrayLink.Services.Earbuds;

/// <summary>
/// Apple AirPods / Beats AAP (Apple Accessory Protocol) over RFCOMM/L2CAP.
/// Reference: LibrePods / MagicPods / kAirPods open-source AAP specification.
/// </summary>
internal sealed class AppleAirPodsProtocol : IEarbudsProtocol
{
    private static readonly Guid UuidAap = Guid.Parse("74ec2172-0bad-4d01-8f77-997b2be0722a");

    public string BrandId => "apple";
    public string DisplayName => "Apple AirPods / Beats";
    public bool SupportsAncByDefault => true;
    public bool SupportsLowLatencyByDefault => false;
    public Guid[] CandidateUuids => [UuidAap, EarbudsProtocolRegistry.UuidSpp];

    public bool MatchesName(string name) =>
        name.Contains("airpods", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("beats studio", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("beats fit", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("beats solo", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("powerbeats", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        // AAP Handshake
        yield return [0x00, 0x00, 0x04, 0x00, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        // Request battery & listening mode notifications
        yield return [0x04, 0x00, 0x04, 0x00, 0x0F, 0x00, 0xFF, 0xFF, 0xFF, 0xFF];
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        // AAP Listening Mode: 0x01=Off, 0x02=ANC, 0x03=Transparency
        byte aapMode = mode switch { 1 => 0x02, 2 => 0x03, _ => 0x01 };
        yield return [0x04, 0x00, 0x04, 0x00, 0x09, 0x00, 0x0D, aapMode, 0x00, 0x00, 0x00];
    }

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx)
    {
        var s = current;
        while (buf.Count >= 6)
        {
            int idx = -1;
            for (int k = 0; k + 3 < buf.Count; k++)
            {
                if (buf[k] == 0x04 && buf[k + 1] == 0x00 && buf[k + 2] == 0x04 && buf[k + 3] == 0x00)
                {
                    idx = k;
                    break;
                }
            }
            if (idx < 0) { buf.Clear(); break; }
            if (idx > 0) buf.RemoveRange(0, idx);
            if (buf.Count < 8) break;

            byte op = buf[4];
            if (op == 0x04 && buf.Count >= 7) // Battery notification
            {
                int count = buf[6];
                int needed = 7 + count * 5;
                if (buf.Count < needed) break;
                for (int i = 0; i < count; i++)
                {
                    int off = 7 + i * 5;
                    byte comp = buf[off];
                    byte pct = buf[off + 2];
                    int? val = pct <= 100 ? pct : null;
                    if (comp == 0x04) s = s with { LeftBattery = val };
                    else if (comp == 0x02) s = s with { RightBattery = val };
                    else if (comp == 0x08) s = s with { CaseBattery = val };
                    else if (comp == 0x01 && s.LeftBattery is null) s = s with { LeftBattery = val };
                }
                buf.RemoveRange(0, needed);
            }
            else if (op == 0x09 && buf.Count >= 11) // Control / Listening mode notification
            {
                if (buf[6] == 0x0D)
                {
                    byte? anc = buf[7] switch { 0x01 => 0, 0x02 or 0x04 => 1, 0x03 => 2, _ => null };
                    if (anc.HasValue) s = s with { AncMode = anc, SupportsAnc = true };
                }
                buf.RemoveRange(0, 11);
            }
            else
            {
                buf.RemoveRange(0, 4);
            }
        }
        return s;
    }
}
