using System.Text;

namespace VhdxRescue;

/// <summary>Parser für die NTFS-Strukturen auf dem Datenträger (Bootsektor, FILE-Record, INDX-Block).</summary>
public static class Ntfs
{
    public const uint SigFile = 0x454C4946; // "FILE"
    public const uint SigIndx = 0x58444E49; // "INDX"
    public const uint SigBaad = 0x44414142; // "BAAD"

    private static readonly string[] RelevantExt = { ".vhdx", ".avhdx", ".vhd", ".vhds", ".vmcx", ".vmrs", ".vmgs" };

    public static bool IsRelevantName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (string e in RelevantExt)
            if (name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool IsDiskName(string? name) =>
        name != null && (name.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) ||
                         name.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase));

    // ---------------------------------------------------------------- Bootsektor

    public static BootHit? ParseBoot(ReadOnlySpan<byte> s, long offset)
    {
        if (s.Length < 512 || s[510] != 0x55 || s[511] != 0xAA) return null;
        if (!s.Slice(3, 8).SequenceEqual("NTFS    "u8)) return null;
        int bps = Le.U16(s, 0x0B);
        if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096) return null;
        int spcRaw = s[0x0D];
        if (spcRaw == 0) return null;
        long spc = spcRaw <= 0x80 ? spcRaw : 1L << (256 - spcRaw);
        long total = Le.I64(s, 0x28), mft = Le.I64(s, 0x30), mirr = Le.I64(s, 0x38);
        if (total <= 0 || mft <= 0 || mirr <= 0) return null;
        long cs = bps * spc;
        int frsRaw = (sbyte)s[0x40];
        long recSize = frsRaw < 0 ? 1L << -frsRaw : frsRaw * cs;
        if (recSize != 1024 && recSize != 4096) return null;
        return new BootHit
        {
            Offset = offset, BytesPerSector = bps, SectorsPerCluster = spc, TotalSectors = total,
            MftLcn = mft, MirrLcn = mirr, RecSize = (int)recSize
        };
    }

    // ---------------------------------------------------------------- Fixups

    /// <summary>Wendet das Update Sequence Array an. false = Record unvollständig geschrieben oder kein gültiger Record.</summary>
    private static bool Fixup(Span<byte> rec, int size)
    {
        int usaOff = Le.U16(rec, 4), usaCnt = Le.U16(rec, 6);
        if (usaCnt != size / 512 + 1) return false;
        if (usaOff < 0x28 || usaOff + usaCnt * 2 > 510) return false;
        ushort usn = Le.U16(rec, usaOff);
        for (int i = 1; i < usaCnt; i++)
        {
            int pos = i * 512 - 2;
            if (Le.U16(rec, pos) != usn) return false;
            rec[pos] = rec[usaOff + i * 2];
            rec[pos + 1] = rec[usaOff + i * 2 + 1];
        }
        return true;
    }

    // ---------------------------------------------------------------- FILE-Record

    /// <summary>
    /// Parst einen MFT-Eintrag. indexOut erhält Verzeichniseinträge mit relevanten Dateinamen
    /// (aus $INDEX_ROOT), sofern angegeben.
    /// </summary>
    public static MftHit? ParseRecord(ReadOnlySpan<byte> src, long diskOffset, List<IndexHit>? indexOut)
    {
        if (src.Length < 1024 || Le.U32(src, 0) != SigFile) return null;
        uint sizeU = Le.U32(src, 0x1C);
        if (sizeU != 1024 && sizeU != 4096) return null;
        int size = (int)sizeU;
        if (src.Length < size) return null;

        Span<byte> full = stackalloc byte[4096];
        Span<byte> rec = full.Slice(0, size);
        src.Slice(0, size).CopyTo(rec);
        if (!Fixup(rec, size)) return null;

        int attrOff = Le.U16(rec, 0x14);
        uint usedU = Le.U32(rec, 0x18);
        if (usedU > (uint)size || attrOff < 0x2A || attrOff >= (int)usedU) return null;
        int used = (int)usedU;

        ulong baseRef = Le.U64(rec, 0x20);
        var hit = new MftHit
        {
            Offset = diskOffset,
            RecSize = size,
            RecNo = Le.U32(rec, 0x2C),
            Seq = Le.U16(rec, 0x10),
            Flags = Le.U16(rec, 0x16),
            BaseRecNo = (long)(baseRef & 0xFFFFFFFFFFFFUL),
            BaseSeq = (int)(baseRef >> 48)
        };

        int nameRank = -1;
        int pos = attrOff;
        while (pos + 16 <= used)
        {
            uint type = Le.U32(rec, pos);
            if (type == 0xFFFFFFFF) break;
            uint lenU = Le.U32(rec, pos + 4);
            if (lenU < 16 || lenU > (uint)(size - pos) || (lenU & 7) != 0) break;
            int len = (int)lenU;
            ReadOnlySpan<byte> attr = rec.Slice(pos, len);
            bool nonResident = attr[8] != 0;
            int attrNameLen = attr[9];

            if (!nonResident)
            {
                if (len >= 0x18)
                {
                    uint cLen = Le.U32(attr, 0x10);
                    int cOff = Le.U16(attr, 0x14);
                    if (cOff >= 0x18 && cOff <= len && cLen <= (uint)(len - cOff))
                    {
                        ReadOnlySpan<byte> c = attr.Slice(cOff, (int)cLen);
                        if (type == 0x10 && c.Length >= 16)
                        {
                            hit.Created = Le.I64(c, 0);
                            hit.Modified = Le.I64(c, 8);
                        }
                        else if (type == 0x30)
                        {
                            if (TryFileName(c, out string name, out long pRec, out int pSeq, out _, out long real, out _, out int ns))
                            {
                                int rank = ns == 2 ? 0 : 1; // reine DOS-Namen (8.3) nur als Notlösung
                                if (rank > nameRank)
                                {
                                    nameRank = rank;
                                    hit.Name = name;
                                    hit.ParentRecNo = pRec;
                                    hit.ParentSeq = pSeq;
                                    hit.NameRealSize = real;
                                }
                            }
                        }
                        else if (type == 0x60 && c.Length <= 512 && (c.Length & 1) == 0)
                        {
                            hit.VolumeLabel = Encoding.Unicode.GetString(c);
                        }
                        else if (type == 0x90 && indexOut != null && c.Length > 0x20)
                        {
                            ParseIndexNode(c.Slice(0x10), diskOffset, -1, indexOut);
                        }
                    }
                }
            }
            else if (len >= 0x40)
            {
                long startVcn = Le.I64(attr, 0x10);
                int runOff = Le.U16(attr, 0x20);
                if (runOff >= 0x40 && runOff < len && startVcn >= 0)
                {
                    if (type == 0x80 && attrNameLen == 0)
                    {
                        if (startVcn == 0)
                        {
                            hit.HasVcn0 = true;
                            hit.DataAlloc = Le.I64(attr, 0x28);
                            hit.DataReal = Le.I64(attr, 0x30);
                        }
                        ParseRuns(attr.Slice(runOff), startVcn, hit.Extents);
                    }
                    else if (type == 0xA0 && hit.IndexAllocLcn < 0)
                    {
                        var tmp = new List<Extent>();
                        ParseRuns(attr.Slice(runOff), startVcn, tmp);
                        foreach (var e in tmp)
                        {
                            if (e.Lcn >= 0) { hit.IndexAllocLcn = e.Lcn; break; }
                        }
                    }
                }
            }
            pos += len;
        }
        return hit;
    }

    /// <summary>Dekodiert eine Runlist. Rückgabe false, wenn die Liste beschädigt endet (bis dahin Gelesenes bleibt).</summary>
    public static bool ParseRuns(ReadOnlySpan<byte> rl, long startVcn, List<Extent> output)
    {
        long vcn = startVcn, lcn = 0;
        int p = 0;
        while (p < rl.Length)
        {
            byte h = rl[p++];
            if (h == 0) return true;
            int ls = h & 0x0F, os = h >> 4;
            if (ls == 0 || ls > 8 || os > 8 || p + ls + os > rl.Length) return false;
            long len = 0;
            for (int i = 0; i < ls; i++) len |= (long)rl[p + i] << (8 * i);
            p += ls;
            if (len <= 0) return false;
            if (os == 0)
            {
                output.Add(new Extent { Vcn = vcn, Lcn = -1, Clusters = len });
            }
            else
            {
                long delta = 0;
                for (int i = 0; i < os; i++) delta |= (long)rl[p + i] << (8 * i);
                if (os < 8 && (rl[p + os - 1] & 0x80) != 0) delta |= -1L << (8 * os); // Vorzeichen erweitern
                p += os;
                lcn += delta;
                if (lcn < 0) return false;
                output.Add(new Extent { Vcn = vcn, Lcn = lcn, Clusters = len });
            }
            vcn += len;
        }
        return true;
    }

    // ---------------------------------------------------------------- $FILE_NAME und Index

    public static bool TryFileName(ReadOnlySpan<byte> c, out string name, out long parentRec, out int parentSeq,
        out long alloc, out long real, out long modified, out int ns)
    {
        name = ""; parentRec = 0; parentSeq = 0; alloc = 0; real = 0; modified = 0; ns = 0;
        if (c.Length < 0x44) return false;
        int n = c[0x40];
        ns = c[0x41];
        if (n == 0 || 0x42 + n * 2 > c.Length) return false;
        ulong pr = Le.U64(c, 0);
        parentRec = (long)(pr & 0xFFFFFFFFFFFFUL);
        parentSeq = (int)(pr >> 48);
        modified = Le.I64(c, 0x10);
        alloc = Le.I64(c, 0x28);
        real = Le.I64(c, 0x30);
        name = Encoding.Unicode.GetString(c.Slice(0x42, n * 2));
        return true;
    }

    /// <summary>node beginnt beim Index-Node-Header (Offsets darin sind relativ zu diesem).</summary>
    public static void ParseIndexNode(ReadOnlySpan<byte> node, long dirOffset, long blockOffset, List<IndexHit> output)
    {
        if (node.Length < 16) return;
        uint first = Le.U32(node, 0), total = Le.U32(node, 4);
        if (first < 16 || total > (uint)node.Length || first >= total) return;
        int p = (int)first, end = (int)total;
        while (p + 16 <= end)
        {
            ulong fref = Le.U64(node, p);
            int elen = Le.U16(node, p + 8), klen = Le.U16(node, p + 10);
            uint flags = Le.U32(node, p + 12);
            if (elen < 16 || p + elen > end) break;
            if ((flags & 2) != 0) break; // letzter Eintrag, ohne Schlüssel
            if (klen >= 0x44 && 16 + klen <= elen &&
                TryFileName(node.Slice(p + 16, klen), out string name, out long pRec, out int pSeq,
                    out long alloc, out long real, out long modified, out int ns) &&
                ns != 2 && IsRelevantName(name))
            {
                output.Add(new IndexHit
                {
                    DirOffset = dirOffset, BlockOffset = blockOffset,
                    ParentRecNo = pRec, ParentSeq = pSeq,
                    ChildRecNo = (long)(fref & 0xFFFFFFFFFFFFUL), ChildSeq = (int)(fref >> 48),
                    Name = name, AllocSize = alloc, RealSize = real, Modified = modified
                });
            }
            p += elen;
        }
    }

    /// <summary>Parst einen 4096-Byte-INDX-Block ($INDEX_ALLOCATION).</summary>
    public static void ParseIndexBlock(ReadOnlySpan<byte> src, long diskOffset, List<IndexHit> output)
    {
        if (src.Length < 4096 || Le.U32(src, 0) != SigIndx) return;
        Span<byte> rec = stackalloc byte[4096];
        src.Slice(0, 4096).CopyTo(rec);
        if (!Fixup(rec, 4096)) return;
        ParseIndexNode(rec.Slice(0x18), -1, diskOffset, output);
    }
}
