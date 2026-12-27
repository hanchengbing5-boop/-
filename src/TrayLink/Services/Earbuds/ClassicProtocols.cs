using System.Diagnostics;

namespace TrayLink.Services.Earbuds;

/// <summary>
/// Moondrop (水月雨 Space Travel, Robin, Golden Ages) over Qualcomm GAIA v3/v4 (Vendor 0x001D).
/// </summary>
internal sealed class MoondropGaiaProtocol : IEarbudsProtocol
{
    private static readonly Guid UuidGaia = Guid.Parse("00001107-d102-11e1-9b23-00025b00a5a5");
    private const ushort VendorMoondrop = 0x001D;

    public string BrandId => "moondrop";
    public string DisplayName => "水月雨 Moondrop";
    public bool SupportsAncByDefault => false;
    public bool SupportsLowLatencyByDefault => false;
    public Guid[] CandidateUuids => [UuidGaia, EarbudsProtocolRegistry.UuidSpp];

    public bool MatchesName(string name) =>
        name.Contains("moondrop", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("space travel", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("水月雨", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        yield return BuildGaia(32, 3, []); // read ANC (feature 32)
        yield return BuildGaia(13, 1, []); // read battery (feature 13)
        yield return BuildGaia(8, 3, []);  // fallback older ANC (feature 8)
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        if (ctx.MoondropAncFeature == 32)
        {
            byte wire = mode switch { 0 => 0x00, 1 => 0x04, 2 => 0x02, _ => 0x00 };
            yield return BuildGaia(32, 4, [wire]);
            yield return BuildGaia(32, 3, []);
        }
        else
        {
            byte mask = mode switch { 0 => 0x01, 1 => 0x02, 2 => 0x04, _ => 0x01 };
            yield return BuildGaia(8, 4, [mask]);
        }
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
            ushort cmdWord = (ushort)((buf[6] << 8) | buf[7]);
            byte feature = (byte)((cmdWord >> 9) & 0x7F);
            byte type = (byte)((cmdWord >> 7) & 0x03);
            byte cmd = (byte)(cmdWord & 0x7F);

            if (vendor == VendorMoondrop && type == 2 && len > 0)
            {
                if (feature == 32 && cmd == 3)
                {
                    ctx.MoondropAncFeature = 32;
                    byte? mode = buf[8] switch { 0x00 => 0, 0x01 or 0x03 or 0x04 => 1, 0x02 => 2, _ => null };
                    if (mode.HasValue) s = s with { AncMode = mode, SupportsAnc = true };
                }
                else if (feature == 8 && cmd == 3 && !s.SupportsAnc)
                {
                    ctx.MoondropAncFeature = 8;
                    byte? mode = buf[8] switch { 0x00 => 0, 0x01 => 1, 0x02 => 2, _ => null };
                    if (mode.HasValue) s = s with { AncMode = mode, SupportsAnc = true };
                }
                else if (feature == 13 && cmd == 1 && len >= 2)
                {
                    for (int i = 0; i + 1 < len; i += 2)
                    {
                        byte id = buf[8 + i], pct = buf[9 + i];
                        int? val = pct <= 100 ? pct : null;
                        if (id == 1) s = s with { LeftBattery = val };
                        else if (id == 2) s = s with { RightBattery = val };
                        else if (id == 3) s = s with { CaseBattery = val };
                    }
                }
            }
            buf.RemoveRange(0, total);
        }
        return s;
    }

    private static byte[] BuildGaia(byte feature, byte cmd, byte[] payload)
    {
        ushort cmdWord = (ushort)(((feature & 0x7F) << 9) | (cmd & 0x7F));
        byte[] pkt = new byte[8 + payload.Length];
        pkt[0] = 0xFF;
        pkt[1] = 0x04;
        pkt[2] = 0x00;
        pkt[3] = (byte)payload.Length;
        pkt[4] = (byte)(VendorMoondrop >> 8);
        pkt[5] = (byte)(VendorMoondrop & 0xFF);
        pkt[6] = (byte)(cmdWord >> 8);
        pkt[7] = (byte)(cmdWord & 0xFF);
        payload.CopyTo(pkt, 8);
        return pkt;
    }
}

/// <summary>
/// FIIL (Key Max, CC, T series) &amp; Bluetrum ABMate chipset earbuds (QCY / Baseus / oraimo / UGREEN).
/// Verified against official FIIL+ DEX (com.bluetrum.devicemanager.cmd.Command).
/// </summary>
internal sealed class FiilAbMateProtocol : IEarbudsProtocol
{
    private static readonly Guid UuidFiil = Guid.Parse("d52b47bc-2dea-42c4-b26d-20252fceeeb3");

    public string BrandId => "fiil";
    public string DisplayName => "FIIL / 中科蓝讯 ABMate";
    public bool SupportsAncByDefault => true;
    public bool SupportsLowLatencyByDefault => true;
    public Guid[] CandidateUuids => [UuidFiil, EarbudsProtocolRegistry.UuidSpp];

    public bool MatchesName(string name) =>
        name.Contains("fiil", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("spacebuds", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("oraimo", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("qcy", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("baseus", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("ugreen", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        // CMD_DEVICE_INFO (0x27): TLV Power(0x01), ANC(0x0C), WorkMode(0x08)
        yield return BuildAbMate(0, 0x27, [0x01, 0x00, 0x0C, 0x00, 0x08, 0x00]);
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        // CMD_ANC_MODE (0x2C): 0=Off, 1=ANC, 2=Transparency
        yield return BuildAbMate(ctx.Sequence++, 0x2C, [mode]);
    }

    public byte[] BuildSetLowLatency(bool enabled, ProtocolSessionContext ctx) =>
        BuildAbMate(ctx.Sequence++, 0x25, [enabled ? (byte)1 : (byte)0]);

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx) =>
        ParseAbMate(buf, current, out _);

    internal static byte[] BuildAbMate(byte seq, byte cmd, byte[] payload)
    {
        byte[] pkt = new byte[5 + payload.Length];
        pkt[0] = (byte)(seq & 0x0F);
        pkt[1] = cmd;
        pkt[2] = 0x01; // REQUEST
        pkt[3] = 0x00;
        pkt[4] = (byte)payload.Length;
        payload.CopyTo(pkt, 5);
        return pkt;
    }

    internal static MoondropBudsState ParseAbMate(List<byte> buf, MoondropBudsState s, out bool validFrame)
    {
        validFrame = false;
        while (buf.Count >= 5)
        {
            byte cmd = buf[1];
            byte type = buf[2];
            int len = buf[4];
            if (type is not (0x01 or 0x02 or 0x03) || len > 240)
            {
                buf.RemoveAt(0);
                continue;
            }
            if (buf.Count < 5 + len) break;

            byte[] payload = buf.GetRange(5, len).ToArray();
            buf.RemoveRange(0, 5 + len);
            if (type is 0x02 or 0x03) validFrame = true;

            if ((cmd == 0x27 && type == 0x02) || (cmd == 0x28 && type == 0x03))
            {
                int i = 0;
                while (i + 2 <= payload.Length)
                {
                    byte id = payload[i];
                    int tLen = payload[i + 1];
                    if (i + 2 + tLen > payload.Length) break;

                    if (id == 0x01 && tLen >= 1)
                    {
                        int v0 = payload[i + 2] & 0x7F;
                        if (tLen == 1)
                        {
                            if (v0 <= 100) s = s with { LeftBattery = v0, RightBattery = null, CaseBattery = null };
                        }
                        else
                        {
                            int v1 = payload[i + 3] & 0x7F;
                            int? l = v0 <= 100 ? v0 : null;
                            int? r = v1 <= 100 ? v1 : null;
                            int? c = tLen >= 3 && (payload[i + 4] & 0x7F) <= 100 ? (payload[i + 4] & 0x7F) : s.CaseBattery;
                            s = s with { LeftBattery = l, RightBattery = r, CaseBattery = c };
                        }
                    }
                    else if (id == 0x0C && tLen >= 1 && payload[i + 2] <= 2)
                    {
                        s = s with { AncMode = payload[i + 2], SupportsAnc = true };
                    }
                    else if (id == 0x08 && tLen >= 1)
                    {
                        s = s with { LowLatency = payload[i + 2] != 0, SupportsLowLatency = true };
                    }
                    i += 2 + tLen;
                }
            }
        }
        return s;
    }
}

/// <summary>
/// ROSESELSA (弱水时砂 CAMBRIAN / BudsFeel / Ceramics / Earfree) &amp; Anker Soundcore.
/// Supports:
/// 1) RoseBudsFeel FF 00 ... AA / DD 00 ... AA (verified on ROSESELSA CAMBRIAN / BudsFeel MK2)
/// 2) Soundcore / Earfree i5 08 EE 00 00 00 ... / 09 FF ...
/// </summary>
internal sealed class SoundcoreRoseProtocol : IEarbudsProtocol
{
    private static readonly Guid UuidSoundcore = Guid.Parse("0cf12d31-fac3-4553-bd80-d6832e7b3931");

    private static readonly byte[] RoseStatusPayload =
    [
        0xFA, 0x01,
        0x07, 0x08, 0x09, 0x0C, 0x0D, 0x0E, 0x12,
        0x2A, 0x2B, 0x2C, 0x2D, 0x2E, 0x2F,
        0x31, 0x32, 0x33, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x3B, 0x3C, 0x3D,
        0x3F, 0x45, 0x46, 0x49
    ];

    public string BrandId => "soundcore_rose";
    public string DisplayName => "弱水时砂 / 声阔 Soundcore";
    public bool SupportsAncByDefault => true;
    public bool SupportsLowLatencyByDefault => false;
    public Guid[] CandidateUuids => [UuidSoundcore, EarbudsProtocolRegistry.UuidSpp];

    public bool MatchesName(string name) =>
        name.Contains("roseselsa", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("cambrian", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("ceramics", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("earfree", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("budsfeel", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("弱水", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("soundcore", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("liberty ", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("space q", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("space one", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        // 1) RoseBudsFeel / CAMBRIAN full status query: FF 00 1E ... <chk> AA
        yield return BuildRoseFrame(0x00, 0x1E, RoseStatusPayload);
        // 2) Soundcore / Earfree i5 state & ANC query
        yield return BuildSoundcore(0x01, 0x01, []);
        yield return BuildSoundcore(0x06, 0x01, []);
        yield return BuildSoundcore(0x06, 0x02, []);
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        // 1) RoseBudsFeel / CAMBRIAN exact command: FF 00 02 09 <roseMode> <chk> AA
        //    roseMode: 1=ANC, 2=Off, 3=Transparency
        byte roseMode = mode switch { 1 => 0x01, 2 => 0x03, _ => 0x02 };
        yield return BuildRoseFrame(0x00, 0x02, [0x09, roseMode]);
        // Also send compact 6-byte variant without trailing AA in case firmware omits terminator
        yield return BuildRoseFrameNoTerm(0x00, 0x02, [0x09, roseMode]);

        // 2) Soundcore 06 81 (if not Rose FF/DD)
        if (!ctx.RoseselsaUseAbMate)
        {
            byte scMode = mode switch { 1 => 0x00, 2 => 0x01, _ => 0x02 };
            yield return BuildSoundcore(0x06, 0x81, [scMode, 0x00, 0x00, 0x00]);
        }
    }

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx)
    {
        var s = current;
        if (buf.Count > 0)
            Trace.TraceInformation($"ROSESELSA/Soundcore RX({buf.Count}B): {BitConverter.ToString(buf.ToArray())}");

        // 1) RoseBudsFeel / CAMBRIAN response: DD <seq> <payloadLen> <payload...> <chk> AA
        if (buf.Contains(0xDD))
        {
            ctx.RoseselsaUseAbMate = true; // Mark as Rose FF/DD family
            while (buf.Count >= 5)
            {
                int idx = buf.IndexOf(0xDD);
                if (idx < 0) { buf.Clear(); break; }
                if (idx > 0) buf.RemoveRange(0, idx);
                if (buf.Count < 5) break;

                int payLen = buf[2];
                int minEnd = 3 + payLen + 1; // index of AA (or end if no AA)
                if (payLen > 240) { buf.RemoveAt(0); continue; }
                if (buf.Count < minEnd) break;

                int frameLen = (minEnd < buf.Count && buf[minEnd] == 0xAA) ? minEnd + 1 : minEnd;
                byte[] payload = buf.GetRange(3, Math.Min(payLen, buf.Count - 3)).ToArray();
                buf.RemoveRange(0, Math.Min(frameLen, buf.Count));
                s = ParseRosePayload(payload, s);
            }
            return s;
        }

        // 2) Soundcore 09 FF ...
        if (buf.Count >= 2 && buf[0] == 0x09 && buf[1] == 0xFF)
        {
            while (buf.Count >= 10)
            {
                int idx = -1;
                for (int k = 0; k + 1 < buf.Count; k++)
                {
                    if (buf[k] == 0x09 && buf[k + 1] == 0xFF) { idx = k; break; }
                }
                if (idx < 0) { buf.Clear(); break; }
                if (idx > 0) buf.RemoveRange(0, idx);
                if (buf.Count < 10) break;

                int totalLen = buf[7] | (buf[8] << 8);
                if (totalLen < 10 || totalLen > 512) { buf.RemoveAt(0); continue; }
                if (buf.Count < totalLen) break;

                byte group = buf[5];
                byte cmd = buf[6];
                int bodyLen = totalLen - 10;
                if (group == 0x06 && (cmd == 0x01 || cmd == 0x81) && bodyLen >= 1)
                {
                    byte? anc = buf[9] switch { 0x00 => 1, 0x01 => 2, 0x02 => 0, _ => null };
                    if (anc.HasValue) s = s with { AncMode = anc, SupportsAnc = true };
                }
                buf.RemoveRange(0, totalLen);
            }
            return s;
        }

        return s;
    }

    private static MoondropBudsState ParseRosePayload(byte[] payload, MoondropBudsState s)
    {
        // Direct field: [0x09, mode] or [0x0C, left, right, case]
        if (payload.Length == 2 && payload[0] == 0x09)
        {
            byte? anc = payload[1] switch { 1 or 5 or 6 => 1, 2 => 0, 3 => 2, _ => null };
            if (anc.HasValue) s = s with { AncMode = anc, SupportsAnc = true };
            return s;
        }
        if (payload.Length == 4 && payload[0] == 0x0C)
        {
            int l = payload[1] & 0x7F, r = payload[2] & 0x7F, c = payload[3] & 0x7F;
            return s with
            {
                LeftBattery = l <= 100 ? l : s.LeftBattery,
                RightBattery = r <= 100 ? r : s.RightBattery,
                CaseBattery = c <= 100 ? c : s.CaseBattery
            };
        }

        // Aggregate LTV block: [len, type, val...]
        int i = 0;
        while (i + 2 < payload.Length)
        {
            int len = payload[i];
            int end = i + len + 1;
            if (len < 2 || end > payload.Length) { i++; continue; }
            byte type = payload[i + 1];
            if (type == 0x09 && i + 2 < end)
            {
                byte? anc = payload[i + 2] switch { 1 or 5 or 6 => 1, 2 => 0, 3 => 2, _ => null };
                if (anc.HasValue) s = s with { AncMode = anc, SupportsAnc = true };
            }
            else if (type == 0x0C && len >= 4)
            {
                int l = payload[i + 2] & 0x7F, r = payload[i + 3] & 0x7F, c = payload[i + 4] & 0x7F;
                s = s with
                {
                    LeftBattery = l <= 100 ? l : s.LeftBattery,
                    RightBattery = r <= 100 ? r : s.RightBattery,
                    CaseBattery = c <= 100 ? c : s.CaseBattery
                };
            }
            i = end;
        }
        return s;
    }

    private static byte[] BuildRoseFrame(byte seq, byte cmd, byte[] payload)
    {
        byte[] pkt = new byte[3 + payload.Length + 2];
        pkt[0] = 0xFF;
        pkt[1] = seq;
        pkt[2] = cmd;
        payload.CopyTo(pkt, 3);
        int sum = 0;
        for (int i = 0; i < 3 + payload.Length; i++) sum += pkt[i];
        pkt[3 + payload.Length] = (byte)(sum & 0xFF);
        pkt[4 + payload.Length] = 0xAA;
        return pkt;
    }

    private static byte[] BuildRoseFrameNoTerm(byte seq, byte cmd, byte[] payload)
    {
        byte[] pkt = new byte[3 + payload.Length + 1];
        pkt[0] = 0xFF;
        pkt[1] = seq;
        pkt[2] = cmd;
        payload.CopyTo(pkt, 3);
        int sum = 0;
        for (int i = 0; i < 3 + payload.Length; i++) sum += pkt[i];
        pkt[3 + payload.Length] = (byte)(sum & 0xFF);
        return pkt;
    }

    private static byte[] BuildSoundcore(byte group, byte cmd, byte[] body)
    {
        int totalLen = 10 + body.Length;
        byte[] pkt = new byte[totalLen];
        pkt[0] = 0x08;
        pkt[1] = 0xEE;
        pkt[2] = 0x00;
        pkt[3] = 0x00;
        pkt[4] = 0x00;
        pkt[5] = group;
        pkt[6] = cmd;
        pkt[7] = (byte)(totalLen & 0xFF);
        pkt[8] = (byte)((totalLen >> 8) & 0xFF);
        body.CopyTo(pkt, 9);
        int sum = 0;
        for (int i = 0; i < totalLen - 1; i++) sum += pkt[i];
        pkt[totalLen - 1] = (byte)(sum & 0xFF);
        return pkt;
    }
}
