namespace TrayLink.Services.Earbuds;

/// <summary>
/// Sony WF / WH / LinkBuds MDR protocol (v1 &amp; v2) over RFCOMM.
/// Frame: 3E | escaped(type | seq | len_be4 | payload | checksum) | 3C
/// Reference: SonyHeadphonesClient open-source MDR specification.
/// </summary>
internal sealed class SonyMdrProtocol : IEarbudsProtocol
{
    private static readonly Guid UuidSonyV1 = Guid.Parse("96cc203e-5068-46ad-b32d-e316f5e069ba");
    private static readonly Guid UuidSonyV2 = Guid.Parse("956c7b26-d49a-4ba8-b03f-b17d393cb6e2");

    public string BrandId => "sony";
    public string DisplayName => "索尼 Sony";
    public bool SupportsAncByDefault => true;
    public bool SupportsLowLatencyByDefault => false;
    public Guid[] CandidateUuids => [UuidSonyV2, UuidSonyV1, EarbudsProtocolRegistry.UuidSpp];

    public bool MatchesName(string name) =>
        name.Contains("wh-1000", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("wf-1000", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("wh-ch", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("wf-c", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("linkbuds", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("sony", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        // MDR v1 (type 0x0C): BATTERY_GET (0x10, 0x01=left/right) & NCASM_GET (0x66, 0x02)
        yield return BuildMdrFrame(0x0C, 0, [0x10, 0x01]);
        yield return BuildMdrFrame(0x0C, 1, [0x66, 0x02]);
        // MDR v2 (type 0x0E): BATTERY_GET (0x22, 0x01) & NCASM_GET (0x66, 0x17)
        yield return BuildMdrFrame(0x0E, 0, [0x22, 0x01]);
        yield return BuildMdrFrame(0x0E, 1, [0x66, 0x17]);
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        byte seq = (byte)(ctx.Sequence++ & 0x01);
        if (ctx.SonyUseV2 || ctx.ConnectedUuid == UuidSonyV2)
        {
            // MDR v2 NCASM_SET_PARAM (0x68, 0x17): [onOff, mode, asmLevel, voice]
            byte[] payload = mode switch
            {
                1 => [0x68, 0x17, 0x01, 0x00, 0x00, 0x00], // ANC On
                2 => [0x68, 0x17, 0x01, 0x01, 0x14, 0x00], // Ambient Sound (level 20)
                _ => [0x68, 0x17, 0x00, 0x00, 0x00, 0x00], // Off
            };
            yield return BuildMdrFrame(0x0E, seq, payload);
        }
        else
        {
            // MDR v1 NCASM_SET_PARAM (0x68, 0x02): [ncAsmEffect, ncAsmType, ncValue, asmType, asmId, asmAmount]
            byte[] payload = mode switch
            {
                1 => [0x68, 0x02, 0x01, 0x11, 0x02, 0x01, 0x00, 0x00], // ANC On
                2 => [0x68, 0x02, 0x01, 0x11, 0x00, 0x01, 0x00, 0x14], // Ambient Sound (level 20)
                _ => [0x68, 0x02, 0x00, 0x11, 0x00, 0x01, 0x00, 0x00], // Off
            };
            yield return BuildMdrFrame(0x0C, seq, payload);
        }
    }

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx)
    {
        var s = current;
        while (buf.Count >= 9)
        {
            int start = buf.IndexOf(0x3E);
            if (start < 0) { buf.Clear(); break; }
            if (start > 0) buf.RemoveRange(0, start);
            int end = buf.IndexOf(0x3C, 1);
            if (end < 0) break;

            var raw = Unescape(buf, 1, end - 1);
            buf.RemoveRange(0, end + 1);
            if (raw.Length < 7) continue;

            byte type = raw[0];
            if (type == 0x0E) ctx.SonyUseV2 = true;
            int payloadLen = (raw[2] << 24) | (raw[3] << 16) | (raw[4] << 8) | raw[5];
            if (payloadLen <= 0 || 6 + payloadLen >= raw.Length) continue;

            byte cmd = raw[6];
            if ((cmd == 0x11 || cmd == 0x23) && payloadLen >= 4) // Battery Ret/Ntfy
            {
                byte inquiry = raw[7];
                if (inquiry == 0x00 && raw[8] <= 100) // Single head unit
                    s = s with { LeftBattery = raw[8], RightBattery = null };
                else if (inquiry == 0x01 && payloadLen >= 6) // Left + Right
                {
                    int? lv = raw[8] <= 100 ? raw[8] : s.LeftBattery;
                    int? rv = raw[10] <= 100 ? raw[10] : s.RightBattery;
                    s = s with { LeftBattery = lv, RightBattery = rv };
                }
            }
            else if ((cmd == 0x67 || cmd == 0x69) && payloadLen >= 5) // NCASM Ret/Ntfy
            {
                byte onOff = raw[8];
                if (onOff == 0x00)
                {
                    s = s with { AncMode = 0, SupportsAnc = true };
                }
                else
                {
                    byte ncOrAsm = type == 0x0E ? raw[9] : (raw.Length > 10 ? raw[10] : (byte)0);
                    byte mode = type == 0x0E ? (ncOrAsm == 0x00 ? (byte)1 : (byte)2)
                        : (ncOrAsm >= 0x01 ? (byte)1 : (byte)2);
                    s = s with { AncMode = mode, SupportsAnc = true };
                }
            }
        }
        return s;
    }

    private static byte[] BuildMdrFrame(byte dataType, byte seq, byte[] payload)
    {
        var inner = new byte[6 + payload.Length + 1];
        inner[0] = dataType;
        inner[1] = seq;
        inner[2] = (byte)((payload.Length >> 24) & 0xFF);
        inner[3] = (byte)((payload.Length >> 16) & 0xFF);
        inner[4] = (byte)((payload.Length >> 8) & 0xFF);
        inner[5] = (byte)(payload.Length & 0xFF);
        payload.CopyTo(inner, 6);
        int sum = 0;
        for (int i = 0; i < inner.Length - 1; i++) sum += inner[i];
        inner[^1] = (byte)(sum & 0xFF);

        var framed = new List<byte>(inner.Length + 6) { 0x3E };
        foreach (byte b in inner)
        {
            if (b is 0x3C or 0x3D or 0x3E) { framed.Add(0x3D); framed.Add((byte)(b & 0xEF)); }
            else framed.Add(b);
        }
        framed.Add(0x3C);
        return framed.ToArray();
    }

    private static byte[] Unescape(List<byte> src, int offset, int count)
    {
        var res = new List<byte>(count);
        for (int i = 0; i < count; i++)
        {
            byte b = src[offset + i];
            if (b == 0x3D && i + 1 < count)
            {
                i++;
                res.Add((byte)(src[offset + i] | 0x10));
            }
            else res.Add(b);
        }
        return res.ToArray();
    }
}
