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
/// Anker Soundcore &amp; ROSESELSA (弱水时砂 CAMBRIAN / Ceramics / Earfree).
/// Dual-mode: Soundcore 08 EE (0cf12d31) + RoseLink ABMate 0x30.
/// </summary>
internal sealed class SoundcoreRoseProtocol : IEarbudsProtocol
{
    private static readonly Guid UuidSoundcore = Guid.Parse("0cf12d31-fac3-4553-bd80-d6832e7b3931");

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
        name.Contains("弱水", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("soundcore", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("liberty ", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("space q", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("space one", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        yield return BuildSoundcore(0x01, 0x01, []); // Full state
        yield return BuildSoundcore(0x06, 0x01, []); // ANC state
        yield return FiilAbMateProtocol.BuildAbMate(0, 0x27, [0x01, 0x00, 0x0C, 0x00]); // ABMate fallback
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        if (ctx.RoseselsaUseAbMate)
        {
            yield return FiilAbMateProtocol.BuildAbMate(ctx.Sequence++, 0x30, [mode]);
        }
        else
        {
            // Soundcore 06 81: 0x00=ANC, 0x01=Transparency, 0x02=Normal(Off)
            byte scMode = mode switch { 1 => 0x00, 2 => 0x01, _ => 0x02 };
            yield return BuildSoundcore(0x06, 0x81, [scMode, 0x00, 0x00, 0x00]);
            yield return FiilAbMateProtocol.BuildAbMate(ctx.Sequence++, 0x30, [mode]);
        }
    }

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx)
    {
        var s = current;
        if (buf.Count >= 2 && buf[0] == 0x09 && buf[1] == 0xFF)
        {
            ctx.RoseselsaUseAbMate = false;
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

        s = FiilAbMateProtocol.ParseAbMate(buf, s, out bool valid);
        if (valid) ctx.RoseselsaUseAbMate = true;
        return s;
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
