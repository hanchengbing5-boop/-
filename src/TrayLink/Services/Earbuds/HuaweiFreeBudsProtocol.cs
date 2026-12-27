namespace TrayLink.Services.Earbuds;

/// <summary>
/// Huawei FreeBuds / Honor Earbuds MBB protocol over RFCOMM SPP.
/// Frame: 5A | len(BE2) | 00 | svc | cmd | TLVs... | CRC16-XMODEM(BE2)
/// Reference: OpenFreebuds / LibreBuds open-source MBB specification.
/// </summary>
internal sealed class HuaweiFreeBudsProtocol : IEarbudsProtocol
{
    private static readonly Guid UuidHuawei = Guid.Parse("96010000-0000-1000-8000-00805f9b34fb");

    public string BrandId => "huawei";
    public string DisplayName => "华为 / 荣耀";
    public bool SupportsAncByDefault => true;
    public bool SupportsLowLatencyByDefault => false;
    public Guid[] CandidateUuids => [EarbudsProtocolRegistry.UuidSpp, UuidHuawei];

    public bool MatchesName(string name) =>
        name.Contains("freebuds", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("freeclip", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("freelace", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("huawei", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("honor earbuds", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("honor choice", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("华为", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("荣耀", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        // 01 08: Query battery (L/R/Case)
        yield return BuildMbbFrame(0x01, 0x08, []);
        // 2B 2A: Query current ANC mode
        yield return BuildMbbFrame(0x2B, 0x2A, [0x01, 0x00]);
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        // 2B 04: Set ANC mode. TLV type=0x01, len=0x02, value=[mode, subLevel]
        // mode: 0=Off, 1=ANC, 2=Awareness/Transparency
        byte mbbMode = mode switch { 1 => 0x01, 2 => 0x02, _ => 0x00 };
        byte subLevel = mode == 1 ? (byte)0xFF : (byte)0x00;
        yield return BuildMbbFrame(0x2B, 0x04, [0x01, 0x02, mbbMode, subLevel]);
    }

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx)
    {
        var s = current;
        while (buf.Count >= 8)
        {
            int idx = buf.IndexOf(0x5A);
            if (idx < 0) { buf.Clear(); break; }
            if (idx > 0) buf.RemoveRange(0, idx);
            if (buf.Count < 8) break;

            int bodyLen = (buf[1] << 8) | buf[2];
            int total = 3 + bodyLen + 2; // 5A + len(2) + body(bodyLen) + crc(2)
            if (bodyLen < 3 || total > 512) { buf.RemoveAt(0); continue; }
            if (buf.Count < total) break;

            if (buf[3] != 0x00) { buf.RemoveAt(0); continue; }
            byte svc = buf[4];
            byte cmd = buf[5];
            int tlvStart = 6;
            int tlvEnd = 3 + bodyLen;

            if (svc == 0x01 && (cmd == 0x08 || cmd == 0x27))
            {
                s = ParseBatteryTlvs(buf, tlvStart, tlvEnd, s);
            }
            else if (svc == 0x2B && (cmd == 0x2A || cmd == 0x04 || cmd == 0x03))
            {
                s = ParseAncTlvs(buf, tlvStart, tlvEnd, s);
            }
            buf.RemoveRange(0, total);
        }
        return s;
    }

    private static MoondropBudsState ParseBatteryTlvs(List<byte> buf, int start, int end, MoondropBudsState s)
    {
        int i = start;
        while (i + 2 <= end)
        {
            byte t = buf[i], l = buf[i + 1];
            if (i + 2 + l > end) break;
            if (t == 0x02 && l >= 3) // [left, right, case]
            {
                int? lv = buf[i + 2] <= 100 ? buf[i + 2] : s.LeftBattery;
                int? rv = buf[i + 3] <= 100 ? buf[i + 3] : s.RightBattery;
                int? cv = buf[i + 4] <= 100 ? buf[i + 4] : s.CaseBattery;
                s = s with { LeftBattery = lv, RightBattery = rv, CaseBattery = cv };
            }
            else if (t == 0x01 && l == 1 && buf[i + 2] <= 100 && s.LeftBattery is null && s.RightBattery is null)
            {
                s = s with { LeftBattery = buf[i + 2] };
            }
            i += 2 + l;
        }
        return s;
    }

    private static MoondropBudsState ParseAncTlvs(List<byte> buf, int start, int end, MoondropBudsState s)
    {
        int i = start;
        while (i + 2 <= end)
        {
            byte t = buf[i], l = buf[i + 1];
            if (i + 2 + l > end) break;
            if (t == 0x01 && l >= 1)
            {
                byte m = buf[i + 2];
                if (m <= 2) s = s with { AncMode = m, SupportsAnc = true };
            }
            i += 2 + l;
        }
        return s;
    }

    private static byte[] BuildMbbFrame(byte svc, byte cmd, byte[] tlvs)
    {
        int bodyLen = 3 + tlvs.Length; // 00 + svc + cmd + tlvs
        byte[] frame = new byte[3 + bodyLen + 2];
        frame[0] = 0x5A;
        frame[1] = (byte)((bodyLen >> 8) & 0xFF);
        frame[2] = (byte)(bodyLen & 0xFF);
        frame[3] = 0x00;
        frame[4] = svc;
        frame[5] = cmd;
        tlvs.CopyTo(frame, 6);
        ushort crc = Crc16Xmodem(frame, 0, 3 + bodyLen);
        frame[3 + bodyLen] = (byte)((crc >> 8) & 0xFF);
        frame[3 + bodyLen + 1] = (byte)(crc & 0xFF);
        return frame;
    }

    private static ushort Crc16Xmodem(byte[] data, int offset, int length)
    {
        ushort crc = 0x0000;
        for (int i = offset; i < offset + length; i++)
        {
            crc ^= (ushort)(data[i] << 8);
            for (int b = 0; b < 8; b++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
        return crc;
    }
}
