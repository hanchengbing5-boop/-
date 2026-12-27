namespace TrayLink.Services.Earbuds;

/// <summary>
/// OPPO Enco / OnePlus Buds / realme Buds (HeyTap / OPO) protocol over RFCOMM SPP.
/// Frame: AA | LEN | 00 00 | CAT | SUB | DATA...
/// Reference: QuickBuds / EncoDeck / buds-control open-source HeyTap specification.
/// </summary>
internal sealed class OppoHeyTapProtocol : IEarbudsProtocol
{
    public string BrandId => "oppo";
    public string DisplayName => "OPPO / 一加 / 真我";
    public bool SupportsAncByDefault => true;
    public bool SupportsLowLatencyByDefault => false;
    public Guid[] CandidateUuids => [EarbudsProtocolRegistry.UuidSpp];

    public bool MatchesName(string name) =>
        name.Contains("oppo enco", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("enco ", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("oneplus buds", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("oneplus nord buds", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("realme buds", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("一加", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("真我", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        // Query battery (Service 0x06, Sub 0x01, Cmd 0x25)
        yield return [0xAA, 0x07, 0x00, 0x00, 0x06, 0x01, 0x25, 0x00, 0x00];
        // Query ANC state (Service 0x04)
        yield return [0xAA, 0x09, 0x00, 0x00, 0x04, 0x82, 0x44, 0x02, 0x00, 0x00, 0xF2];
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        // HeyTap ANC mode: 0x01=ANC, 0x02=Transparency, 0x04=Off
        byte wire = mode switch { 1 => 0x01, 2 => 0x02, _ => 0x04 };
        yield return [0xAA, 0x0A, 0x00, 0x00, 0x04, 0x04, 0x42, 0x03, 0x00, 0x01, 0x01, wire];
    }

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx)
    {
        var s = current;
        while (buf.Count >= 6)
        {
            int idx = buf.IndexOf(0xAA);
            if (idx < 0) { buf.Clear(); break; }
            if (idx > 0) buf.RemoveRange(0, idx);
            if (buf.Count < 6) break;

            int len = buf[1];
            int total = 2 + len;
            if (len < 4 || total > 256) { buf.RemoveAt(0); continue; }
            if (buf.Count < total) break;

            byte cat = buf[4];
            byte sub = buf[5];
            if (cat == 0x06 && sub == 0x81 && total >= 15 && buf[6] == 0x25)
            {
                int count = buf[10];
                for (int i = 0; i < count; i++)
                {
                    int off = 11 + i * 2;
                    if (off + 1 >= total) break;
                    byte comp = buf[off];
                    byte pct = buf[off + 1];
                    int? val = pct <= 100 ? pct : null;
                    if (comp == 0x01) s = s with { LeftBattery = val };
                    else if (comp == 0x02) s = s with { RightBattery = val };
                    else if (comp == 0x03) s = s with { CaseBattery = val };
                }
            }
            else if (cat == 0x04 && total >= 12)
            {
                byte rawMode = buf[total - 1];
                byte? anc = rawMode switch { 0x01 => 1, 0x02 => 2, 0x04 => 0, _ => null };
                if (anc.HasValue) s = s with { AncMode = anc, SupportsAnc = true };
            }
            buf.RemoveRange(0, total);
        }
        return s;
    }
}
