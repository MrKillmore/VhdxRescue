using System.Text;

namespace VhdxRescue;

internal static class Crc32C
{
    private static readonly uint[] Table = MakeTable();

    private static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x82F63B78u : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        return ~c;
    }
}

/// <summary>
/// Kopfstrukturen einer VHDX-Datei (nach MS-VHDX): Dateikennung, Header, Regionstabelle, Metadaten, BAT.
/// Offset ist die Position des Dateianfangs auf dem Datenträger.
/// </summary>
public sealed class VhdxInfo
{
    public const long MiB = 1024 * 1024;
    public const uint SigVhdx = 0x78646876; // "vhdx"
    public const uint SigFile = 0x656C6966; // "file"
    private const uint SigHead = 0x64616568; // "head"
    private const uint SigRegi = 0x69676572; // "regi"

    private static readonly Guid GuidBat = new("2DC27766-F623-4200-9D64-115E9BFD4A08");
    private static readonly Guid GuidMeta = new("8B7CA206-4790-4B9A-B8FE-575F050F886E");
    private static readonly Guid GuidFileParams = new("CAA16737-FA36-4D43-B3B6-33F0AA44E76B");
    private static readonly Guid GuidVirtSize = new("2FA54224-CD1B-4876-B211-5DBED83BF4B8");
    private static readonly Guid GuidLogSector = new("8141BF1D-A96F-4709-BA47-F233A8FAAB5F");

    public long Offset;
    public string Creator = "";
    public int ValidHeaders;
    public bool LogPending;
    public bool RegionOk, MetaOk, BatOk;
    public long LogOffset, LogLength, BatOffset, BatLength, MetaOffset, MetaLength;
    public long BlockSize, VirtualSize;
    public int LogicalSector = 512;
    public bool Fixed, HasParent;
    public ulong[] Bat = Array.Empty<ulong>();
    public long ChunkRatio = 1, DataBlocks, PresentBlocks, BadEntries, EstFileSize;
    public string? Error;

    /// <summary>Dateioffset → Datenträgeroffset. null = Datei liegt zusammenhängend ab Offset.</summary>
    public Func<long, long>? FileToDisk;

    public bool Usable => ValidHeaders > 0 && RegionOk && MetaOk && BatOk;

    public string TypeName => HasParent ? "differenzierend" : Fixed ? "fest" : "dynamisch";

    private static bool CrcOk(ReadOnlySpan<byte> s)
    {
        byte[] t = s.ToArray();
        uint stored = Le.U32(t, 4);
        t[4] = t[5] = t[6] = t[7] = 0;
        return Crc32C.Compute(t) == stored;
    }

    public static VhdxInfo Parse(DiskReader disk, long off)
    {
        var v = new VhdxInfo { Offset = off };
        byte[]? head = disk.ReadAt(off, 0x50000);
        if (head == null) { v.Error = "Kopfbereich (320 KiB) nicht lesbar"; return v; }
        if (!head.AsSpan(0, 8).SequenceEqual("vhdxfile"u8)) { v.Error = "Dateikennung fehlt"; return v; }

        string creator = Encoding.Unicode.GetString(head, 8, 512);
        int z = creator.IndexOf('\0');
        v.Creator = z >= 0 ? creator.Substring(0, z) : creator;

        // Header 1 und 2: der gültige mit der höheren Sequenznummer zählt
        long bestSeq = -1;
        foreach (int ho in new[] { 0x10000, 0x20000 })
        {
            ReadOnlySpan<byte> h = head.AsSpan(ho, 4096);
            if (Le.U32(h, 0) != SigHead || !CrcOk(h)) continue;
            v.ValidHeaders++;
            long seq = (long)Le.U64(h, 8);
            if (seq > bestSeq)
            {
                bestSeq = seq;
                v.LogPending = !Le.IsZero(h.Slice(48, 16)); // LogGuid != 0: Log muss eingespielt werden
                v.LogLength = Le.U32(h, 68);
                v.LogOffset = Le.I64(h, 72);
            }
        }

        // Regionstabelle 1 und 2
        foreach (int ro in new[] { 0x30000, 0x40000 })
        {
            ReadOnlySpan<byte> r = head.AsSpan(ro, 0x10000);
            if (Le.U32(r, 0) != SigRegi || !CrcOk(r)) continue;
            uint count = Le.U32(r, 8);
            if (count > 2047) continue;
            long bo = 0, bl = 0, mo = 0, ml = 0;
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> e = r.Slice(16 + i * 32, 32);
                var g = new Guid(e.Slice(0, 16));
                if (g == GuidBat) { bo = Le.I64(e, 16); bl = Le.U32(e, 24); }
                else if (g == GuidMeta) { mo = Le.I64(e, 16); ml = Le.U32(e, 24); }
            }
            if (bo >= MiB && mo >= MiB && bl > 0 && ml > 0)
            {
                v.BatOffset = bo; v.BatLength = bl; v.MetaOffset = mo; v.MetaLength = ml;
                v.RegionOk = true;
                break;
            }
        }
        if (v.ValidHeaders == 0) { v.Error = "kein gültiger Header (CRC)"; return v; }
        if (!v.RegionOk) { v.Error = "Regionstabelle ungültig (CRC)"; return v; }

        // Metadatenregion
        int metaLen = (int)Math.Min(v.MetaLength, 2 * MiB);
        byte[]? meta = metaLen >= 0x10000 ? disk.ReadAt(off + v.MetaOffset, metaLen) : null;
        if (meta == null || !meta.AsSpan(0, 8).SequenceEqual("metadata"u8))
        {
            v.Error = "Metadatenregion nicht an erwarteter Stelle (Dateianfang fragmentiert?)";
            return v;
        }
        int entries = Le.U16(meta, 10);
        for (int i = 0; i < entries && 32 + (i + 1) * 32 <= 0x10000; i++)
        {
            ReadOnlySpan<byte> e = meta.AsSpan(32 + i * 32, 32);
            var g = new Guid(e.Slice(0, 16));
            long io = Le.U32(e, 16), il = Le.U32(e, 20);
            if (io < 0x10000 || io + il > meta.Length) continue;
            ReadOnlySpan<byte> d = meta.AsSpan((int)io, (int)il);
            if (g == GuidFileParams && il >= 8)
            {
                v.BlockSize = Le.U32(d, 0);
                uint f = Le.U32(d, 4);
                v.Fixed = (f & 1) != 0;
                v.HasParent = (f & 2) != 0;
            }
            else if (g == GuidVirtSize && il >= 8) v.VirtualSize = Le.I64(d, 0);
            else if (g == GuidLogSector && il >= 4) v.LogicalSector = (int)Le.U32(d, 0);
        }
        v.MetaOk = v.BlockSize >= MiB && v.BlockSize <= 256 * MiB && (v.BlockSize & (v.BlockSize - 1)) == 0 &&
                   v.VirtualSize > 0 && (v.LogicalSector == 512 || v.LogicalSector == 4096);
        if (!v.MetaOk) { v.Error = "Metadaten unplausibel"; return v; }

        // BAT
        v.DataBlocks = (v.VirtualSize + v.BlockSize - 1) / v.BlockSize;
        v.ChunkRatio = 8388608L * v.LogicalSector / v.BlockSize;
        long batEntries = v.HasParent
            ? (v.DataBlocks + v.ChunkRatio - 1) / v.ChunkRatio * (v.ChunkRatio + 1)
            : v.DataBlocks + (v.DataBlocks - 1) / v.ChunkRatio;
        if (batEntries <= 0 || batEntries * 8 > v.BatLength || v.BatLength > 512 * MiB)
        {
            v.Error = "BAT-Größe passt nicht zur virtuellen Plattengröße";
            return v;
        }
        byte[]? raw = disk.ReadAt(off + v.BatOffset, (int)(batEntries * 8));
        if (raw == null) { v.Error = "BAT nicht lesbar"; return v; }
        v.Bat = new ulong[batEntries];
        for (int i = 0; i < batEntries; i++) v.Bat[i] = Le.U64(raw, i * 8);

        long maxEnd = Math.Max(v.BatOffset + v.BatLength, Math.Max(v.MetaOffset + v.MetaLength, v.LogOffset + v.LogLength));
        var seen = new HashSet<ulong>();
        for (long b = 0; b < v.DataBlocks; b++)
        {
            ulong e = v.Bat[b + b / v.ChunkRatio];
            int state = (int)(e & 7);
            if (state != 6 && state != 7) continue; // nur vorhandene Nutzdatenblöcke
            ulong mb = e >> 20;
            if (mb == 0 || mb > 64UL * 1024 * 1024 || !seen.Add(mb)) { v.BadEntries++; continue; }
            v.PresentBlocks++;
            long end = (long)mb * MiB + v.BlockSize;
            if (end > maxEnd) maxEnd = end;
        }
        v.EstFileSize = maxEnd;
        v.BatOk = v.BadEntries * 100 <= v.PresentBlocks;
        if (!v.BatOk) v.Error = $"BAT unplausibel ({v.BadEntries} ungültige Einträge; Dateianfang fragmentiert?)";
        return v;
    }

    /// <summary>
    /// Virtueller Plattenoffset → Datenträgeroffset. Rückgabe -1: Block nicht belegt oder nicht zuordenbar.
    /// </summary>
    public long MapVirtual(long virt, out long fileOffset, out long block)
    {
        fileOffset = -1;
        block = BlockSize > 0 ? virt / BlockSize : -1;
        if (virt < 0 || block < 0 || block >= DataBlocks) return -1;
        ulong e = Bat[block + block / ChunkRatio];
        if ((e & 7) != 6) return -1;
        fileOffset = (long)(e >> 20) * MiB + virt % BlockSize;
        return FileToDisk != null ? FileToDisk(fileOffset) : Offset + fileOffset;
    }
}
