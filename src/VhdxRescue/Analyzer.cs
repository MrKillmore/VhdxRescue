namespace VhdxRescue;

/// <summary>
/// Durchlauf 2: wertet die Rohfunde aus. Zwei Wege führen zu einem Kandidaten:
///   MFT       – alter MFT-Eintrag mit Datenläufen (exakte Lage aller Fragmente),
///   Signatur  – VHDX-Dateikennung auf dem Datenträger, Annahme: Datei liegt zusammenhängend.
/// Die Aussicht wird über Prüfpunkte im Gast-Dateisystem geschätzt (siehe GuestProbe).
/// </summary>
public sealed class Analyzer
{
    private static readonly long[] ClusterSizes =
        { 4096, 8192, 16384, 32768, 65536, 2048, 1024, 512, 131072, 262144, 524288, 1048576, 2097152 };

    private readonly DiskReader _disk;
    private readonly JournalData _d;
    private readonly Log _log;
    private readonly Dictionary<long, VhdxInfo> _vhdx = new();
    private readonly Dictionary<(long, long, int), string> _pathCache = new();
    private List<Geometry> _geoms = new();

    public Analyzer(DiskReader disk, JournalData data, Log log)
    {
        _disk = disk; _d = data; _log = log;
    }

    public ScanResult Run()
    {
        var res = new ScanResult
        {
            Version = Program.Version,
            Source = _disk.Path,
            SourceLength = _disk.Length,
            ScanComplete = _d.Complete,
            ScannedUntil = _d.LastPos,
            CreatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
        };

        _log.Info("Auswertung: Host-Geometrie bestimmen ...");
        _geoms = FindGeometries();
        Geometry? voted = VoteGeometry();
        if (voted != null && !_geoms.Any(g => g.VolumeStart == voted.VolumeStart && g.ClusterSize == voted.ClusterSize))
            _geoms.Add(voted);
        res.HostGeometries = _geoms;

        _log.Info($"Auswertung: {_d.Vhdx.Count} VHDX-Signatur(en) prüfen ...");
        foreach (long off in _d.Vhdx.OrderBy(x => x)) _vhdx[off] = VhdxInfo.Parse(_disk, off);

        var cands = new List<Candidate>();
        var linked = new HashSet<long>();
        BuildMftCandidates(cands, linked, res);
        BuildSignatureCandidates(cands, linked, res);
        NoteOverlaps(cands);

        int id = 1;
        foreach (var c in cands) c.Id = id++;
        res.Candidates = cands;
        res.DirectoryEntries = DescribeIndexEntries();
        return res;
    }

    // ---------------------------------------------------------------- Geometrie des Host-Volumes

    private List<Geometry> FindGeometries()
    {
        var res = new List<Geometry>();
        foreach (var b in _d.Boots)
        {
            long volBytes = b.TotalSectors * b.BytesPerSector;
            if (volBytes < _disk.Length / 8) continue; // kleine Volumes sind Gast-Dateisysteme in VHDX-Dateien
            long cs = b.BytesPerSector * b.SectorsPerCluster;
            foreach (long vs in new[] { b.Offset, b.Offset - volBytes })
            {
                if (vs < 0 || res.Any(g => g.VolumeStart == vs && g.ClusterSize == cs)) continue;
                long mftBase = vs + b.MftLcn * cs;
                byte[]? buf = _disk.ReadAt(mftBase, b.RecSize);
                MftHit? r = buf == null ? null : Ntfs.ParseRecord(buf, mftBase, null);
                bool ok = r != null && r.RecNo == 0;
                res.Add(new Geometry
                {
                    VolumeStart = vs, ClusterSize = cs, MftBase = mftBase, RecSize = b.RecSize, Confirmed = ok,
                    Source = (vs == b.Offset ? "Bootsektor" : "Backup-Bootsektor") + $" bei 0x{b.Offset:X}" +
                             (ok ? ", $MFT bestätigt" : ", $MFT dort nicht gefunden")
                });
            }
        }
        return res.OrderByDescending(g => g.Confirmed).ToList();
    }

    /// <summary>Leitet Volume-Start und Clustergröße aus MFT-Datenläufen und VHDX-Signaturen ab.</summary>
    private Geometry? VoteGeometry()
    {
        var votes = new Dictionary<(long, long), int>();
        foreach (var f in _d.Files)
        {
            if (!Ntfs.IsDiskName(f.Name) || f.Extents.Count == 0 || f.Extents[0].Vcn != 0 || f.Extents[0].Lcn < 0) continue;
            foreach (long h in _d.Vhdx)
            {
                foreach (long cs in ClusterSizes)
                {
                    long vs = h - f.Extents[0].Lcn * cs;
                    if (vs < 0 || vs % 512 != 0) continue;
                    votes[(vs, cs)] = votes.GetValueOrDefault((vs, cs)) + 1;
                }
            }
        }
        if (votes.Count == 0) return null;
        int best = votes.Values.Max();
        var top = votes.Where(kv => kv.Value == best).Select(kv => kv.Key).ToList();
        if (top.Count > 1) top = top.Where(k => k.Item2 == 4096).ToList(); // Standard-Clustergröße bevorzugen
        if (top.Count != 1) return null;
        return new Geometry
        {
            VolumeStart = top[0].Item1, ClusterSize = top[0].Item2, Confirmed = best >= 2,
            Source = $"abgeleitet aus {best} Übereinstimmung(en) MFT-Datenlauf/VHDX-Signatur"
        };
    }

    // ---------------------------------------------------------------- Pfade

    private string ResolveDirPath(long mftBase, int recSize, long recNo, int seq)
    {
        var key = (mftBase, recNo, seq);
        if (_pathCache.TryGetValue(key, out string? cached)) return cached;
        var parts = new List<string>();
        long no = recNo;
        int sq = seq;
        for (int depth = 0; depth < 40 && no != 5; depth++)
        {
            long off = mftBase + no * recSize;
            byte[]? buf = _disk.ReadAt(off, recSize);
            MftHit? r = buf == null ? null : Ntfs.ParseRecord(buf, off, null);
            if (r == null || r.RecNo != no || r.Seq != sq || r.Name == null || !r.IsDir)
            {
                parts.Add($"<verloren #{no}>");
                break;
            }
            parts.Add(r.Name);
            no = r.ParentRecNo;
            sq = r.ParentSeq;
        }
        parts.Reverse();
        string path = "\\" + string.Join("\\", parts);
        _pathCache[key] = path;
        return path;
    }

    private static string Join(string dir, string name) => dir.EndsWith('\\') ? dir + name : dir + "\\" + name;

    private static bool IsUnderVmRoot(string path) =>
        path.StartsWith("\\VMS\\", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("\\VM\\", StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- Weg 1: MFT

    private static (long Covered, long End, int Gaps) Coverage(List<Extent> xs)
    {
        long next = 0, covered = 0;
        int gaps = 0;
        foreach (var x in xs)
        {
            if (x.Vcn > next) { gaps++; next = x.Vcn; }
            long end = x.Vcn + x.Clusters;
            if (end > next) { covered += end - next; next = end; }
        }
        return (covered, next, gaps);
    }

    private static long MapExtents(List<CopyExtent> xs, long fileOffset)
    {
        foreach (var x in xs)
            if (fileOffset >= x.FileOffset && fileOffset < x.FileOffset + x.Length)
                return x.DiskOffset < 0 ? -1 : x.DiskOffset + (fileOffset - x.FileOffset);
        return -1;
    }

    private void BuildMftCandidates(List<Candidate> cands, HashSet<long> linked, ScanResult res)
    {
        var extByKey = new Dictionary<(long, long, int), List<MftHit>>();
        foreach (var e in _d.Exts)
        {
            var k = (e.MftBase, e.BaseRecNo, e.BaseSeq);
            if (!extByKey.TryGetValue(k, out var list)) extByKey[k] = list = new List<MftHit>();
            list.Add(e);
        }
        var usedKeys = new HashSet<(long, long, int)>();

        foreach (var f in _d.Files.Where(x => x.Name != null).OrderBy(x => x.Offset))
        {
            var key = (f.MftBase, f.RecNo, (int)f.Seq);
            var runs = new List<Extent>(f.Extents);
            if (extByKey.TryGetValue(key, out var extRecs))
            {
                usedKeys.Add(key);
                foreach (var e in extRecs) runs.AddRange(e.Extents);
            }
            runs = runs.OrderBy(x => x.Vcn).ToList();

            var c = new Candidate { Method = "MFT", Name = f.Name };
            c.Path = Join(ResolveDirPath(f.MftBase, f.RecSize, f.ParentRecNo, f.ParentSeq), f.Name!);
            c.UnderVmRoot = IsUnderVmRoot(c.Path);
            c.Notes.Add($"MFT-Eintrag #{f.RecNo} bei 0x{f.Offset:X}, geändert {Fmt.Time(f.Modified)} UTC" +
                        (extRecs != null ? $", {extRecs.Count} Erweiterungs-Record(s)" : ""));
            if (!f.InUse) c.Notes.Add("MFT-Eintrag ist als gelöscht markiert (Datei wurde vor der Formatierung gelöscht)");
            cands.Add(c);

            if (runs.Count == 0)
            {
                c.Score = 0;
                c.ScoreBasis = "keine Datenläufe im MFT-Eintrag (Inhalt resident oder leer)";
                c.FileSize = f.NameRealSize;
                continue;
            }

            // Passende Geometrie: MFT-Lage stimmt, oder der erste Cluster trägt die VHDX-Kennung
            long lcn0 = runs[0].Vcn == 0 && runs[0].Lcn >= 0 ? runs[0].Lcn : -1;
            Geometry? g = _geoms.FirstOrDefault(x => x.MftBase >= 0 && x.MftBase == f.MftBase);
            if (g == null && lcn0 >= 0)
                g = _geoms.FirstOrDefault(x => _vhdx.ContainsKey(x.VolumeStart + lcn0 * x.ClusterSize));
            if (g == null) g = _geoms.FirstOrDefault(x => x.Confirmed);

            var cov = Coverage(runs);
            long expected = cov.End;
            if (g != null && f.HasVcn0 && f.DataAlloc > 0) expected = Math.Max(expected, f.DataAlloc / g.ClusterSize);
            c.MftCoveragePercent = expected > 0 ? (int)(cov.Covered * 100 / expected) : 0;
            if (cov.Gaps > 0 || cov.Covered < expected)
                c.Notes.Add($"Datenläufe unvollständig: {cov.Covered} von {expected} Clustern bekannt" +
                            (f.HasVcn0 ? "" : ", Dateianfang (VCN 0) fehlt"));

            if (g == null)
            {
                c.Score = -1;
                c.ScoreBasis = "Datenläufe bekannt, aber Lage des alten Volumes nicht bestimmbar";
                c.FileSize = f.HasVcn0 ? f.DataReal : f.NameRealSize;
                continue;
            }

            long cs = g.ClusterSize;
            c.FileSize = f.HasVcn0 && f.DataReal > 0 ? f.DataReal : cov.End * cs;
            foreach (var x in runs)
            {
                long fo = x.Vcn * cs;
                if (fo >= c.FileSize) break;
                c.Extents.Add(new CopyExtent
                {
                    FileOffset = fo,
                    DiskOffset = x.Lcn < 0 ? -1 : g.VolumeStart + x.Lcn * cs,
                    Length = Math.Min(x.Clusters * cs, c.FileSize - fo)
                });
            }
            c.StartOffset = lcn0 >= 0 ? g.VolumeStart + lcn0 * cs : -1;
            c.Score = c.MftCoveragePercent;
            c.ScoreBasis = $"MFT-Datenläufe decken {c.MftCoveragePercent} % der Datei ab";

            if (!Ntfs.IsDiskName(f.Name) || c.StartOffset < 0) continue;

            // Gegenprobe: am ersten Cluster muss die VHDX-Kennung stehen; danach Prüfpunkte im Gast
            if (!_vhdx.TryGetValue(c.StartOffset, out VhdxInfo? v))
                v = VhdxInfo.Parse(_disk, c.StartOffset);
            linked.Add(c.StartOffset);
            if (v.Error == "Dateikennung fehlt" || v.Error == "Kopfbereich (320 KiB) nicht lesbar")
            {
                c.Score = Math.Min(c.Score, 25);
                c.ScoreBasis += "; am berechneten Dateianfang steht aber keine VHDX-Kennung";
                continue;
            }
            c.Method = "MFT+Signatur";
            var extents = c.Extents;
            v.FileToDisk = fo => MapExtents(extents, fo);
            ApplyVhdx(c, v, viaMft: true);
        }

        // Erweiterungs-Records ohne Basis-Eintrag: Teilstücke einer Datei, deren Haupteintrag überschrieben ist
        foreach (var kv in extByKey)
        {
            if (usedKeys.Contains(kv.Key)) continue;
            Geometry? g = _geoms.FirstOrDefault(x => x.MftBase >= 0 && x.MftBase == kv.Key.Item1);
            if (g == null) { res.UnassignedFragmentChains++; continue; }

            var runs = kv.Value.SelectMany(e => e.Extents).OrderBy(x => x.Vcn).ToList();
            var cov = Coverage(runs);
            long cs = g.ClusterSize;
            if (cov.Covered * cs < 64 * VhdxInfo.MiB) continue; // nur große Dateien sind hier interessant
            var names = _d.Index.Where(i => i.ChildRecNo == kv.Key.Item2 && i.ChildSeq == kv.Key.Item3)
                .Select(i => i.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var c = new Candidate
            {
                Method = "Fragmentkette",
                Name = names.Count == 1 ? names[0] : null,
                FileSize = cov.End * cs,
                MftCoveragePercent = cov.End > 0 ? (int)(cov.Covered * 100 / cov.End) : 0
            };
            c.Score = c.MftCoveragePercent;
            c.ScoreBasis = $"nur Erweiterungs-Records von MFT-Eintrag #{kv.Key.Item2}; {c.MftCoveragePercent} % der Cluster bekannt";
            c.Notes.Add("Basis-Eintrag fehlt: Dateigröße und Lücken sind geschätzt, Ergebnis nach dem Restore prüfen");
            foreach (var x in runs)
                c.Extents.Add(new CopyExtent
                {
                    FileOffset = x.Vcn * cs,
                    DiskOffset = x.Lcn < 0 ? -1 : g.VolumeStart + x.Lcn * cs,
                    Length = x.Clusters * cs
                });
            cands.Add(c);
        }
    }

    // ---------------------------------------------------------------- Weg 2: Signatur

    private void BuildSignatureCandidates(List<Candidate> cands, HashSet<long> linked, ScanResult res)
    {
        foreach (var kv in _vhdx.OrderBy(k => k.Key))
        {
            if (linked.Contains(kv.Key)) continue;
            VhdxInfo v = kv.Value;
            if (!v.Usable)
            {
                res.RejectedSignatures++;
                _log.Info($"VHDX-Signatur bei 0x{v.Offset:X} verworfen: {v.Error ?? "Struktur unvollständig"}");
                continue;
            }
            var c = new Candidate
            {
                Method = "Signatur",
                StartOffset = v.Offset,
                FileSize = Math.Min(v.EstFileSize, _disk.Length - v.Offset)
            };
            c.Extents.Add(new CopyExtent { FileOffset = 0, DiskOffset = v.Offset, Length = c.FileSize });
            c.Notes.Add("Annahme: Datei liegt zusammenhängend ab der Signatur; Dateigröße aus der BAT geschätzt");
            if (c.FileSize < v.EstFileSize) c.Notes.Add("Datei würde über das Datenträgerende hinausreichen, also sicher fragmentiert");
            ApplyVhdx(c, v, viaMft: false);
            cands.Add(c);
        }
    }

    private void ApplyVhdx(Candidate c, VhdxInfo v, bool viaMft)
    {
        c.Creator = v.Creator;
        c.VhdxValid = v.Usable;
        if (!v.Usable)
        {
            c.Notes.Add($"VHDX-Kopf nicht vollständig auswertbar: {v.Error ?? "unbekannt"}");
            return;
        }
        c.VhdxType = v.TypeName;
        c.VirtualSize = v.VirtualSize;
        c.BlockSize = v.BlockSize;
        c.DataBlocks = v.DataBlocks;
        c.PresentBlocks = v.PresentBlocks;
        c.LogReplayNeeded = v.LogPending;
        if (v.LogPending) c.Notes.Add("VHDX-Log nicht leer: beim ersten Einhängen wird ein Log-Replay ausgeführt (normal nach hartem Abbruch)");
        if (v.HasParent) c.Notes.Add("Differenzierende Platte (Checkpoint): ohne die Eltern-VHDX nicht nutzbar");

        _log.Info($"Prüfe Gast-Strukturen der VHDX bei 0x{v.Offset:X} ({v.TypeName}, {Fmt.Size(v.VirtualSize)}) ...");
        ProbeStats s = new GuestProbe(_disk, v).Run();
        c.GuestVolumes = s.Volumes;
        c.ProbesOk = s.Ok;
        c.ProbesFailed = s.Fail;
        c.ProbesSkipped = s.Skipped;
        c.TestedBlocks = s.TestedBlocks;
        c.FirstMismatchFileOffset = s.FirstFailFileOffset;
        c.Notes.AddRange(s.Notes);

        int ps = s.Score();
        string basis = ps < 0
            ? "Gast-Dateisystem nicht prüfbar"
            : $"{ps} % der {s.TestedBlocks} geprüften Datenblöcke liegen an der erwarteten Stelle ({s.Ok} Prüfpunkte ok, {s.Fail} falsch)";
        if (viaMft)
        {
            if (ps >= 0) c.Score = Math.Min(c.Score, ps);
            c.ScoreBasis += "; " + basis;
        }
        else
        {
            c.Score = ps;
            c.ScoreBasis = basis;
        }
        if (s.FirstFailFileOffset >= 0)
            c.Notes.Add($"Erste Abweichung bei Dateioffset {Fmt.Size(s.FirstFailFileOffset)}" +
                        (viaMft ? "" : ": spätestens dort ist die Datei fragmentiert"));
    }

    private static void NoteOverlaps(List<Candidate> cands)
    {
        var sig = cands.Where(c => c.Method == "Signatur").OrderBy(c => c.StartOffset).ToList();
        for (int i = 0; i < sig.Count; i++)
        {
            for (int j = i + 1; j < sig.Count; j++)
            {
                if (sig[j].StartOffset >= sig[i].StartOffset + sig[i].FileSize) break;
                sig[i].Notes.Add($"Innerhalb des angenommenen Bereichs beginnt bei 0x{sig[j].StartOffset:X} eine weitere VHDX: " +
                                 "diese Datei ist dort unterbrochen oder enthält eine verschachtelte VHDX");
            }
        }
    }

    // ---------------------------------------------------------------- Verzeichniseinträge

    /// <summary>Liste der VM-Dateien, die laut alten Verzeichniseinträgen existiert haben (Name, Größe).</summary>
    private List<string> DescribeIndexEntries()
    {
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Geometry? host = _geoms.FirstOrDefault(g => g.Confirmed && g.MftBase >= 0);
        foreach (var e in _d.Index)
        {
            string dir = "?";
            if (e.DirOffset >= 0)
            {
                byte[]? buf = _disk.ReadAt(e.DirOffset, 4096) ?? _disk.ReadAt(e.DirOffset, 1024);
                MftHit? r = buf == null ? null : Ntfs.ParseRecord(buf, e.DirOffset, null);
                if (r != null && r.Name != null)
                    dir = r.RecNo == 5 ? "\\" : Join(ResolveDirPath(r.MftBase, r.RecSize, r.ParentRecNo, r.ParentSeq), r.Name);
            }
            else if (host != null)
            {
                dir = ResolveDirPath(host.MftBase, host.RecSize, e.ParentRecNo, e.ParentSeq);
            }
            string line = $"{Join(dir, e.Name)}  ({Fmt.Size(e.RealSize)}, geändert {Fmt.Time(e.Modified)} UTC, MFT #{e.ChildRecNo})";
            if (seen.Add(line)) lines.Add(line);
            if (lines.Count >= 500) break;
        }
        lines.Sort(StringComparer.OrdinalIgnoreCase);
        return lines;
    }
}
