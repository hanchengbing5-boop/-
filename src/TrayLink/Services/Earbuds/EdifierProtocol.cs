namespace TrayLink.Services.Earbuds;

/// <summary>
/// Edifier (漫步者 W820NB / NeoBuds / Lolli / Stax Spirit) SPP protocol.
/// Frame: AA(req)/BB(rsp) | LEN | CMD | DATA... | CRC16_BE(sum + 0x2019)
/// Reference: edifier-proto open-source specification.
/// </summary>
internal sealed class EdifierProtocol : IEarbudsProtocol
{
    public string BrandId => "edifier";
    public string DisplayName => "漫步者 Edifier";
    public bool SupportsAncByDefault => true;
    public bool SupportsLowLatencyByDefault => true;
    public Guid[] CandidateUuids => [EarbudsProtocolRegistry.UuidSpp];

    public bool MatchesName(string name) =>
        name.Contains("edifier", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("neobuds", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("lollipods", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("lolli ", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("w820nb", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("w830nb", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("漫步者", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        // Query Game Mode (0x08) and Battery (0xD0)
        yield return BuildEdifierFrame(0x08, []);
        yield return BuildEdifierFrame(0xD0, []);
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        // CMD 0xC1: [mode, ambientVol] — 0x02=ANC, 0x03=Ambient, 0x01=Normal/Off
        byte wire = mode switch { 1 => 0x02, 2 => 0x03, _ => 0x01 };
        yield return BuildEdifierFrame(0xC1, [wire, 0x03]);
    }

    public byte[] BuildSetLowLatency(bool enabled, ProtocolSessionContext ctx) =>
        BuildEdifierFrame(0x09, [enabled ? (byte)0x01 : (byte)0x00]);

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx)
    {
        var s = current;
        while (buf.Count >= 5)
        {
            int idx = -1;
            for (int k = 0; k < buf.Count; k++)
            {
                if (buf[k] is 0xBB or 0xCC) { idx = k; break; }
            }
            if (idx < 0) { buf.Clear(); break; }
            if (idx > 0) buf.RemoveRange(0, idx);
            if (buf.Count < 5) break;

            int len = buf[1];
            int total = 2 + len + 2; // INIT + LEN + (CMD+DATA) + CRC(2)
            if (len < 1 || total > 256) { buf.RemoveAt(0); continue; }
            if (buf.Count < total) break;

            byte cmd = buf[2];
            int dataLen = len - 1;
            if (cmd == 0xC1 && dataLen >= 1)
            {
                byte? anc = buf[3] switch { 0x02 => 1, 0x03 => 2, 0x01 => 0, _ => null };
                if (anc.HasValue) s = s with { AncMode = anc, SupportsAnc = true };
            }
            else if ((cmd == 0x08 || cmd == 0x09) && dataLen >= 1)
            {
                s = s with { LowLatency = buf[3] != 0, SupportsLowLatency = true };
            }
            else if (cmd == 0xD0 && dataLen >= 1 && buf[3] <= 100)
            {
                s = s with { LeftBattery = buf[3] };
            }
            buf.RemoveRange(0, total);
        }
        return s;
    }

    private static byte[] BuildEdifierFrame(byte cmd, byte[] data)
    {
        byte[] pkt = new byte[3 + data.Length + 2];
        pkt[0] = 0xAA;
        pkt[1] = (byte)(1 + data.Length);
        pkt[2] = cmd;
        data.CopyTo(pkt, 3);
        int sum = 0x2019;
        for (int i = 0; i < 3 + data.Length; i++) sum += pkt[i];
        pkt[3 + data.Length] = (byte)((sum >> 8) & 0xFF);
        pkt[4 + data.Length] = (byte)(sum & 0xFF);
        return pkt;
    }
}
