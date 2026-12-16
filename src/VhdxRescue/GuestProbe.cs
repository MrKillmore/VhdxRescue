namespace VhdxRescue;

public sealed class ProbeStats
{
    public int Ok, Fail, Skipped;
    public HashSet<long> OkBlocks = new(), FailBlocks = new();
    public long FirstFailFileOffset = -1;
    public List<string> Volumes = new();
    public List<string> Notes = new();

    public int TestedBlocks => OkBlocks.Union(FailBlocks).Count();

    /// <summary>Anteil der geprüften Nutzdatenblöcke, die an der erwarteten Stelle liegen. -1 = nichts prüfbar.</summary>
    public int Score()
    {
        int good = OkBlocks.Count(b => !FailBlocks.Contains(b));
        int total = good + FailBlocks.Count;
        return total == 0 ? -1 : (int)Math.Floor(100.0 * good / total);
    }
}

/// <summary>
/// Prüft über die BAT, ob bekannte Strukturen des Gastsystems (Partitionstabelle, Bootsektoren,
/// MFT-Einträge, Verzeichnisindizes) dort auf dem Datenträger liegen, wo sie bei der angenommenen
/// Lage der VHDX-Datei liegen müssten. Rein lesend.
/// </summary>
public sealed class GuestProbe
{
    private const int MaxMftSamples = 3000;
    private static readonly Guid GptMsr = new("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");
    private static readonly Guid GptBasicData = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    private static readonly Guid GptEfi = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    private static readonly Guid GptWinRe = new("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");

    private readonly DiskReader _disk;
    private readonly VhdxInfo _v;
    private readonly ProbeStats _s = new();

    public GuestProbe(DiskReader disk, VhdxInfo v) { _disk = disk; _v = v; }

    private byte[]? Rd(long virt, int len, out long fileOffset, out long block)
    {
        long d = _v.MapVirtual(virt, out fileOffset, out block);
        if (d < 0) return null;
        if (virt % _v.BlockSize + len > _v.BlockSize) return null; // nicht über Blockgrenzen lesen
        return _disk.ReadAt(d, len);
    }

    /// <summary>test liefert 1 = passt, 0 = passt nicht, -1 = nicht entscheidbar.</summary>
    private bool? Check(long virt, int len, Func<byte[], int> test)
    {
        byte[]? b = Rd(virt, len, out long fo, out long block);
        if (b == null) { _s.Skipped++; return null; }
        int r = test(b);
        if (r < 0) { _s.Skipped++; return null; }
        if (r == 1)
        {
            _s.Ok++;
            _s.OkBlocks.Add(block);
            return true;
        }
        _s.Fail++;
        _s.FailBlocks.Add(block);
        if (_s.FirstFailFileOffset < 0 || fo < _s.FirstFailFileOffset) _s.FirstFailFileOffset = fo;
        return false;
    }

    private static int IsGptHeader(byte[] b) => b.AsSpan(0, 8).SequenceEqual("EFI PART"u8) ? 1 : 0;

    public ProbeStats Run()
    {
        int sec = _v.LogicalSector;
        byte[]? mbr = Rd(0, 512, out _, out _);
        if (mbr == null)
        {
            _s.Notes.Add("Sektor 0 der virtuellen Platte ist nicht belegt oder nicht lesbar (leere Platte?)");
            return _s;
        }
        if (Check(0, 512, b => b[510] == 0x55 && b[511] == 0xAA ? 1 : 0) != true)
        {
            _s.Notes.Add("Sektor 0 der virtuellen Platte enthält keine Partitionstabelle");
            return _s;
        }

        // (Start, Länge, Art): Art 1 = Bootsektor mit 55AA erwartet, 0 = unbekanntes Dateisystem
        var parts = new List<(long Start, long Length, int Kind)>();
        if (mbr[450] == 0xEE)
        {
            if (Check(sec, 512, IsGptHeader) == true)
            {
                byte[] h = Rd(sec, 512, out _, out _)!;
                long alt = Le.I64(h, 32), entLba = Le.I64(h, 72);
                int count = (int)Math.Min(Le.U32(h, 80), 128u);
                int esz = (int)Math.Min(Le.U32(h, 84), 4096u);
                if (esz >= 128 && esz <= 512 && entLba > 0)
                {
                    byte[]? ents = Rd(entLba * sec, count * esz, out _, out _);
                    for (int i = 0; ents != null && i < count; i++)
                    {
                        ReadOnlySpan<byte> e = ents.AsSpan(i * esz, esz);
                        var type = new Guid(e.Slice(0, 16));
                        if (type == Guid.Empty || type == GptMsr) continue;
                        long first = Le.I64(e, 32), last = Le.I64(e, 40);
                        if (first <= 0 || last < first) continue;
                        int kind = type == GptBasicData || type == GptEfi || type == GptWinRe ? 1 : 0;
                        parts.Add((first * sec, (last - first + 1) * sec, kind));
                    }
                }
                if (alt > 0) Check(alt * sec, 512, IsGptHeader); // Backup-GPT am Plattenende
            }
        }
        else
        {
            for (int i = 0; i < 4; i++)
            {
                int p = 446 + i * 16;
                byte type = mbr[p + 4];
                long start = Le.U32(mbr, p + 8), n = Le.U32(mbr, p + 12);
                if (type == 0 || start == 0 || n == 0) continue;
                int kind = type is 0x07 or 0x0B or 0x0C or 0x0E or 0x27 or 0xEF ? 1 : 0;
                parts.Add((start * sec, n * sec, kind));
            }
        }
        if (parts.Count == 0) _s.Notes.Add("keine Partitionen in der virtuellen Platte gefunden");

        foreach (var p in parts)
        {
            byte[]? bs = Rd(p.Start, 512, out _, out _);
            if (bs == null) { _s.Skipped++; continue; }
            // Der Partitionsanfang wird nur als positiver Beleg gewertet: eine unformatierte oder
            // unbekannt formatierte Partition ist kein Hinweis auf eine falsche Lage.
            bool sig55 = (bs[510] == 0x55 && bs[511] == 0xAA) || bs.AsSpan(3, 4).SequenceEqual("ReFS"u8);
            BootHit? ntfs = Ntfs.ParseBoot(bs, 0);
            Check(p.Start, 512, _ => sig55 ? 1 : -1);
            if (ntfs != null) ProbeNtfs(p.Start, p.Length, ntfs);
            else if (sig55) _s.Volumes.Add($"Partition {Fmt.Size(p.Length)} (FAT/ReFS/BitLocker o. Ä.)");
            else
            {
                // Linux: ext2/3/4-Superblock (Magic 0xEF53 bei Partitionsoffset 1024 + 56)
                bool ext = Check(p.Start + 1024, 512, b => b[56] == 0x53 && b[57] == 0xEF ? 1 : -1) == true;
                _s.Volumes.Add($"Partition {Fmt.Size(p.Length)} ({(ext ? "ext2/3/4" : "unbekanntes Dateisystem")})");
            }
        }
        return _s;
    }

    private static long Lookup(List<Extent> xs, long vcn)
    {
        foreach (var e in xs)
            if (vcn >= e.Vcn && vcn < e.Vcn + e.Clusters) return e.Lcn < 0 ? -1 : e.Lcn + (vcn - e.Vcn);
        return -1;
    }

    private void ProbeNtfs(long start, long partLength, BootHit bt)
    {
        long cs = bt.BytesPerSector * bt.SectorsPerCluster;
        int frs = bt.RecSize;

        // Backup-Bootsektor im letzten Sektor der Partition (nur als positiver Beleg gewertet)
        Check(start + bt.TotalSectors * bt.BytesPerSector, 512, b => Ntfs.ParseBoot(b, 0) != null ? 1 : -1);

        long mftVirt = start + bt.MftLcn * cs;
        MftHit? r0 = null;
        Check(mftVirt, frs, b =>
        {
            r0 = Ntfs.ParseRecord(b, 0, null);
            return r0 != null && r0.RecNo == 0 ? 1 : 0;
        });
        Check(start + bt.MirrLcn * cs, frs, b => Le.U32(b, 0) == Ntfs.SigFile ? 1 : 0);

        string label = "";
        byte[]? r3 = Rd(mftVirt + 3L * frs, frs, out _, out _);
        if (r3 != null) label = Ntfs.ParseRecord(r3, 0, null)?.VolumeLabel ?? "";
        _s.Volumes.Add($"NTFS \"{label}\" {Fmt.Size(partLength)}");

        if (r0 == null || r0.Extents.Count == 0) return;
        long mftBytes = r0.DataReal > 0 ? r0.DataReal : r0.Extents.Sum(e => e.Clusters) * cs;
        long records = mftBytes / frs;
        long step = Math.Max(1, records / MaxMftSamples);

        // Stichproben über die Gast-MFT: jeder Eintrag muss "FILE" und seine eigene Nummer tragen.
        for (long n = 16; n < records; n += step)
        {
            long byteInMft = n * frs;
            long lcn = Lookup(r0.Extents, byteInMft / cs);
            if (lcn < 0) continue;
            long expected = n;
            MftHit? rec = null;
            Check(start + lcn * cs + byteInMft % cs, frs, b =>
            {
                if (Le.IsZero(b)) return -1;                 // nie benutzter Eintrag
                uint sig = Le.U32(b, 0);
                if (sig == Ntfs.SigBaad) return -1;
                rec = Ntfs.ParseRecord(b, 0, null);
                if (rec != null) return rec.RecNo == expected ? 1 : 0;
                return sig == Ntfs.SigFile ? -1 : 0;         // FILE, aber unvollständig geschrieben
            });

            // Verzeichnisse mit ausgelagertem Index: dort muss ein INDX-Block liegen.
            if (rec != null && rec.InUse && rec.IsDir && rec.IndexAllocLcn >= 0)
            {
                Check(start + rec.IndexAllocLcn * cs, 512,
                    b => Le.IsZero(b) ? -1 : (Le.U32(b, 0) == Ntfs.SigIndx ? 1 : 0));
            }
        }
    }
}
