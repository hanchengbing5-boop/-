namespace TrayLink.Services.Earbuds;

/// <summary>
/// Samsung Galaxy Buds (+ / Live / Pro / 2 / 2 Pro / FE / 3 / 3 Pro) SPP protocol.
/// Frame: FD | hdr(LE2: len10 | reqFlag) | msgId | payload... | CRC16-CCITT(LE2) | DD
/// Reference: GalaxyBudsClient open-source specification.
/// </summary>
internal sealed class SamsungBudsProtocol : IEarbudsProtocol
{
    private static readonly Guid UuidBudsPro = Guid.Parse("2e73a4ad-332d-41fc-90e2-16bef06523f2");
    private static readonly Guid UuidBuds2 = Guid.Parse("a23d00bc-217c-123b-9c00-fc44577136ee");
    private static readonly Guid UuidBuds2Pro = Guid.Parse("63331358-23c1-11e5-b696-feff819cdc9f");

    public string BrandId => "samsung";
    public string DisplayName => "三星 Galaxy Buds";
    public bool SupportsAncByDefault => true;
    public bool SupportsLowLatencyByDefault => false;
    public Guid[] CandidateUuids => [UuidBuds2Pro, UuidBuds2, UuidBudsPro, EarbudsProtocolRegistry.UuidSpp];

    public bool MatchesName(string name) =>
        name.Contains("galaxy buds", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("samsung buds", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<byte[]> BuildInitialQueries()
    {
        // Buds proactively push EXTENDED_STATUS_UPDATED (0x61) upon RFCOMM connect;
        // also request status via MSG_ID 0x61 if needed.
        yield return BuildFrame(0x61, []);
    }

    public IEnumerable<byte[]> BuildSetAnc(byte mode, ProtocolSessionContext ctx)
    {
        // MSG_ID 0x78 (SET_NOISE_CONTROLS): 0=Off, 1=ANC, 2=Ambient
        byte wire = mode switch { 1 => 0x01, 2 => 0x02, _ => 0x00 };
        yield return BuildFrame(0x78, [wire]);
    }

    public MoondropBudsState ParseIncoming(List<byte> buf, MoondropBudsState current, ProtocolSessionContext ctx)
    {
        var s = current;
        while (buf.Count >= 7)
        {
            int idx = buf.IndexOf(0xFD);
            if (idx < 0) { buf.Clear(); break; }
            if (idx > 0) buf.RemoveRange(0, idx);
            if (buf.Count < 7) break;

            ushort hdr = (ushort)(buf[1] | (buf[2] << 8));
            int size = hdr & 0x03FF; // msgId + payload + crc(2)
            int total = 3 + size + 1; // FD + hdr(2) + size + DD
            if (size < 3 || total > 512) { buf.RemoveAt(0); continue; }
            if (buf.Count < total) break;
            if (buf[total - 1] != 0xDD) { buf.RemoveAt(0); continue; }

            byte msgId = buf[3];
            int payloadLen = size - 3; // excluding msgId(1) and crc(2)
            if ((msgId == 0x61 || msgId == 0x60) && payloadLen >= 6)
            {
                // Extended/Standard status: [rev, leftBat, rightBat, ..., caseBat]
                int? lv = buf[5] <= 100 ? buf[5] : s.LeftBattery;
                int? rv = buf[6] <= 100 ? buf[6] : s.RightBattery;
                int? cv = payloadLen >= 11 && buf[10] <= 100 ? buf[10] : s.CaseBattery;
                s = s with { LeftBattery = lv, RightBattery = rv, CaseBattery = cv };
            }
            else if ((msgId == 0x77 || msgId == 0x78) && payloadLen >= 1)
            {
                // NOISE_CONTROLS_UPDATE (0x77) / response (0x78): 0=Off, 1=ANC, 2=Ambient
                byte m = buf[4];
                if (m <= 2) s = s with { AncMode = m, SupportsAnc = true };
            }
            buf.RemoveRange(0, total);
        }
        return s;
    }

    private static byte[] BuildFrame(byte msgId, byte[] payload)
    {
        int size = 1 + payload.Length + 2; // msgId + payload + crc16
        ushort hdr = (ushort)(size & 0x03FF); // request frame
        byte[] frame = new byte[3 + size + 1];
        frame[0] = 0xFD;
        frame[1] = (byte)(hdr & 0xFF);
        frame[2] = (byte)((hdr >> 8) & 0xFF);
        frame[3] = msgId;
        payload.CopyTo(frame, 4);
        ushort crc = Crc16Ccitt(frame, 3, 1 + payload.Length);
        frame[4 + payload.Length] = (byte)(crc & 0xFF);
        frame[5 + payload.Length] = (byte)((crc >> 8) & 0xFF);
        frame[6 + payload.Length] = 0xDD;
        return frame;
    }

    private static ushort Crc16Ccitt(byte[] data, int offset, int length)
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
