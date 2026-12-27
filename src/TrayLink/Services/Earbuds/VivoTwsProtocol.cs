namespace TrayLink.Services.Earbuds;

/// <summary>
/// vivo TWS / iQOO TWS protocol over GAIA v3/v4 (Vendor 0x001B / 0x000A).
/// Reference: HyperEars VivoTwsProtocol (verified on vivo TWS Air3 Pro &amp; TWS 3e).
/// </summary>
internal sealed class VivoTwsProtocol : IEarbudsProtocol
{
    private static readonly Guid UuidGaia = Guid.Parse("00001107-d102-11e1-9b23-00025b00a5a5");
    private const ushort VendorVivo = 0x001B;
    private const ushort VendorGaia = 0x000A;

    public string BrandId => "vivo";
    public string DisplayName => "vivo / iQOO TWS";
    public bool SupportsAncByDefault => true;
    public bool SupportsLowLatencyByDefault => false;
    public Guid[] CandidateUuids => [UuidGaia, EarbudsProtocolRegistry.UuidSpp];

    public bool MatchesName(string name) =>
        name.Contains("vivo tws", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("iqoo tws", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("iqoo buds", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        // Handshake (v4, 0x000A, 0x0300)
        yield return BuildGaia(4, VendorGaia, 0x0300, []);
        // Query battery (v4, 0x001B, 0x0207)
        yield return BuildGaia(4, VendorVivo, 0x0207, []);
        // Query ANC (v3 & v4, 0x001B, 0x0230)
        yield return BuildGaia(3, VendorVivo, 0x0230, []);
        yield return BuildGaia(4, VendorVivo, 0x0230, [0x00]);
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        // vivo wireValue: 0=ANC, 1=Off, 2=Transparency
        byte wire = mode switch { 1 => 0x00, 2 => 0x02, _ => 0x01 };
        // Send Air3 Pro v3 (mode, 04, 00) and family v4 (mode, 03, 01)
        yield return BuildGaia(3, VendorVivo, 0x0130, [wire, 0x04, 0x00]);
        yield return BuildGaia(4, VendorVivo, 0x0130, [wire, 0x03, 0x01]);
    }

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx)
    {
        var s = current;
        while (buf.Count >= 8)
        {
            int idx = buf.IndexOf(0xFF);
            if (idx < 0) { buf.Clear(); break; }
            if (idx > 0) buf.RemoveRange(0, idx);
            if (buf.Count < 8) break;

            byte ver = buf[1];
            if (ver is not (0x03 or 0x04)) { buf.RemoveAt(0); continue; }
            int len = buf[3];
            int extra = (buf[2] & 0x01) != 0 ? 1 : 0;
            int total = 8 + len + extra;
            if (buf.Count < total) break;

            ushort vendor = (ushort)((buf[4] << 8) | buf[5]);
            ushort cmd = (ushort)((buf[6] << 8) | buf[7]);
            if (vendor == VendorVivo && len >= 2 && buf[8] == 0x00)
            {
                if (cmd == 0x8207 && len >= 5) // REPORT_BATTERY
                {
                    int? lv = buf[9] <= 100 ? buf[9] : s.LeftBattery;
                    int? rv = buf[10] <= 100 ? buf[10] : s.RightBattery;
                    int? cv = buf[11] <= 100 ? buf[11] : s.CaseBattery;
                    s = s with { LeftBattery = lv, RightBattery = rv, CaseBattery = cv };
                }
                else if ((cmd == 0x8230 || cmd == 0x8130) && len >= 2) // NOISE_MODE
                {
                    byte? anc = buf[9] switch { 0x00 => 1, 0x01 => 0, 0x02 => 2, _ => null };
                    if (anc.HasValue) s = s with { AncMode = anc, SupportsAnc = true };
                }
            }
            buf.RemoveRange(0, total);
        }
        return s;
    }

    private static byte[] BuildGaia(byte version, ushort vendor, ushort cmd, byte[] payload)
    {
        byte[] pkt = new byte[8 + payload.Length];
        pkt[0] = 0xFF;
        pkt[1] = version;
        pkt[2] = 0x00;
        pkt[3] = (byte)payload.Length;
        pkt[4] = (byte)(vendor >> 8);
        pkt[5] = (byte)(vendor & 0xFF);
        pkt[6] = (byte)(cmd >> 8);
        pkt[7] = (byte)(cmd & 0xFF);
        payload.CopyTo(pkt, 8);
        return pkt;
    }
}
