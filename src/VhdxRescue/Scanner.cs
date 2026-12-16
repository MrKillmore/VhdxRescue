using System.Diagnostics;

namespace VhdxRescue;

/// <summary>
/// Durchlauf 1: liest den Datenträger einmal sequenziell und sucht an jeder 512-Byte-Grenze nach
/// FILE-Records, INDX-Blöcken, NTFS-Bootsektoren und der VHDX-Dateikennung.
/// </summary>
public sealed class Scanner
{
    private const int Chunk = 16 * 1024 * 1024;
    private const int Look = 8192;          // Vorgriff, damit Strukturen an der Chunk-Grenze vollständig sind
    private const long MaxExtRecords = 2_000_000;

    private readonly DiskReader _disk;
    private readonly Journal _journal;
    private readonly Log _log;
    private volatile bool _stop;

    public long FileRecords, RelevantFiles, ExtRecords, IndexEntries, VhdxSignatures, BootSectors, UnreadableBytes;

    public Scanner(DiskReader disk, Journal journal, Log log)
    {
        _disk = disk; _journal = journal; _log = log;
    }

    /// <summary>Rückgabe true, wenn der Datenträger bis zum Ende gelesen wurde.</summary>
    public bool Run(long start)
    {
        var buf = new byte[Chunk + Look];
        var idx = new List<IndexHit>();
        long pos = start - start % Chunk;
        long begin = pos;
        var sw = Stopwatch.StartNew();
        long lastUi = -10_000, lastPos = 0, lastLog = 0;

        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; _stop = true; };
        Console.CancelKeyPress += onCancel;
        _journal.Start(_disk.Path, pos);
        _log.Info($"Scan ab {Fmt.Size(pos)} von {Fmt.Size(_disk.Length)} (Abbruch mit Strg+C, Fortsetzen mit --resume)");

        try
        {
            while (pos < _disk.Length && !_stop)
            {
                int want = (int)Math.Min(Chunk + Look, _disk.Length - pos);
                ReadChunk(pos, buf, want);
                int limit = Math.Min(want, Chunk);
                ReadOnlySpan<byte> s = buf.AsSpan(0, want);

                for (int i = 0; i < limit && i + 512 <= want; i += 512)
                {
                    uint sig = Le.U32(s, i);
                    if (sig == Ntfs.SigFile)
                    {
                        HandleFileRecord(s.Slice(i), pos + i, idx);
                    }
                    else if (sig == Ntfs.SigIndx)
                    {
                        idx.Clear();
                        Ntfs.ParseIndexBlock(s.Slice(i), pos + i, idx);
                        FlushIndex(idx, pos + i);
                    }
                    else if (sig == VhdxInfo.SigVhdx)
                    {
                        if (Le.U32(s, i + 4) == VhdxInfo.SigFile)
                        {
                            VhdxSignatures++;
                            _journal.AddVhdx(pos + i);
                            _log.Info($"VHDX-Signatur bei 0x{pos + i:X} ({Fmt.Size(pos + i)})");
                        }
                    }
                    else if (s[i + 510] == 0x55 && s[i + 511] == 0xAA && s[i + 3] == (byte)'N')
                    {
                        BootHit? b = Ntfs.ParseBoot(s.Slice(i, 512), pos + i);
                        if (b != null)
                        {
                            BootSectors++;
                            _journal.AddBoot(b);
                            _log.FileOnly($"NTFS-Bootsektor bei 0x{b.Offset:X}, Volume {Fmt.Size(b.TotalSectors * b.BytesPerSector)}");
                        }
                    }
                }

                pos += limit;

                long now = sw.ElapsedMilliseconds;
                if (now - lastUi >= 1000)
                {
                    double secs = Math.Max(0.001, sw.Elapsed.TotalSeconds);
                    double rate = (pos - begin) / secs;
                    string eta = "--:--:--";
                    if (rate > 0)
                    {
                        var t = TimeSpan.FromSeconds((_disk.Length - pos) / rate);
                        eta = $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}";
                    }
                    string line = $"{100.0 * pos / _disk.Length,6:F2} %  {Fmt.Size(pos)} / {Fmt.Size(_disk.Length)}  " +
                                  $"{rate / 1048576.0,5:F0} MB/s  Rest {eta}  |  VM-Dateien (MFT) {RelevantFiles}  " +
                                  $"VHDX-Signaturen {VhdxSignatures}";
                    _log.Progress(line);
                    lastUi = now;
                    if (now - lastPos >= 15_000) { _journal.Position(pos); lastPos = now; }
                    if (now - lastLog >= 300_000) { _log.FileOnly(line.Trim()); lastLog = now; }
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }

        bool complete = pos >= _disk.Length;
        if (complete) _journal.End(pos); else _journal.Position(pos);
        _log.Info(complete
            ? $"Scan vollständig in {(int)sw.Elapsed.TotalHours:D2}:{sw.Elapsed.Minutes:D2}:{sw.Elapsed.Seconds:D2}."
            : $"Scan bei {Fmt.Size(pos)} unterbrochen. Fortsetzen mit --resume.");
        _log.Info($"FILE-Records gesehen: {FileRecords}, VM-Dateien: {RelevantFiles}, Erweiterungs-Records: {ExtRecords}, " +
                  $"Verzeichniseinträge: {IndexEntries}, VHDX-Signaturen: {VhdxSignatures}, NTFS-Bootsektoren: {BootSectors}");
        if (UnreadableBytes > 0) _log.Info($"WARNUNG: {Fmt.Size(UnreadableBytes)} waren nicht lesbar und wurden übersprungen.");
        return complete;
    }

    private void HandleFileRecord(ReadOnlySpan<byte> s, long offset, List<IndexHit> idx)
    {
        idx.Clear();
        MftHit? h = Ntfs.ParseRecord(s, offset, idx);
        if (h == null) return;
        FileRecords++;
        FlushIndex(idx, offset);

        if (h.BaseRecNo != 0)
        {
            // Erweiterungs-Record: trägt weitere Datenläufe einer stark fragmentierten Datei
            if (h.Extents.Count > 0 && ExtRecords < MaxExtRecords)
            {
                ExtRecords++;
                _journal.AddExt(h);
            }
            return;
        }
        if (Ntfs.IsRelevantName(h.Name))
        {
            RelevantFiles++;
            _journal.AddFile(h);
            _log.Info($"MFT-Eintrag #{h.RecNo} \"{h.Name}\" bei 0x{offset:X}, {Fmt.Size(h.HasVcn0 ? h.DataReal : h.NameRealSize)}, " +
                      $"{h.Extents.Count} Datenläufe{(h.InUse ? "" : ", gelöscht")}");
        }
    }

    private void FlushIndex(List<IndexHit> idx, long pos)
    {
        foreach (var e in idx)
        {
            IndexEntries++;
            _journal.AddIndex(e, pos);
        }
        idx.Clear();
    }

    /// <summary>Liest einen Chunk; bei Lesefehlern stückweise, nicht lesbare Teile bleiben genullt.</summary>
    private void ReadChunk(long pos, byte[] buf, int want)
    {
        int n = 0;
        try
        {
            n = _disk.Read(pos, buf.AsSpan(0, want));
            if (n == want) return;
        }
        catch (IOException) { n = 0; }

        Array.Clear(buf, 0, want);
        const int Piece = 65536;
        long bad = 0;
        for (int o = 0; o < want; o += Piece)
        {
            int len = Math.Min(Piece, want - o);
            try
            {
                int got = _disk.Read(pos + o, buf.AsSpan(o, len));
                if (got < len) { Array.Clear(buf, o + got, len - got); bad += len - got; }
            }
            catch (IOException)
            {
                Array.Clear(buf, o, len);
                bad += len;
            }
        }
        if (bad > 0)
        {
            UnreadableBytes += Math.Min(bad, Math.Min(want, Chunk));
            _log.FileOnly($"Lesefehler im Bereich 0x{pos:X}..0x{pos + want:X}: {Fmt.Size(bad)} nicht lesbar");
        }
    }
}
