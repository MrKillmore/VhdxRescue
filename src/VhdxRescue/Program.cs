using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace VhdxRescue;

public sealed class Options
{
    private static readonly HashSet<string> FlagNames = new(StringComparer.OrdinalIgnoreCase) { "--resume", "--no-analyze" };
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);

    public string Command { get; }
    public List<string> Positional { get; } = new();

    public Options(string[] args)
    {
        Command = args[0].ToLowerInvariant();
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) { Positional.Add(a); continue; }
            if (FlagNames.Contains(a)) { _flags.Add(a); continue; }
            if (i + 1 >= args.Length) throw new ArgumentException($"Wert fehlt für {a}");
            _values[a] = args[++i];
        }
    }

    public string? Get(string key) => _values.TryGetValue(key, out string? v) ? v : null;
    public bool Flag(string key) => _flags.Contains(key);
    public string OutDir => Get("--out") ?? Directory.GetCurrentDirectory();
    public long Size => long.TryParse(Get("--size"), out long s) ? s : 0;
}

public static class Program
{
    public const string Version = "1.0.0";
    public const string Copyright = "Copyright © H.-W. Schmidt";
    private const string LogName = "vhdxscan.log";
    private const string HitsName = "vhdxscan.hits.jsonl";
    private const string ResultName = "vhdxscan.result.json";

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0) { Usage(); return 1; }
        try
        {
            var o = new Options(args);
            switch (o.Command)
            {
                case "scan": return Scan(o);
                case "analyze": return Analyze(o);
                case "list": return ListResult(o);
                case "script": return MakeScript(o);
                case "restore": return Restore(o);
                default: Usage(); return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("FEHLER: " + ex.Message);
            return 2;
        }
    }

    private static void Usage()
    {
        Console.WriteLine($"""
            VhdxRescue {Version} - sucht Hyper-V-Dateien (VHDX) auf einem zerstörten oder defekten NTFS-Datenträger.
            {Copyright}
            Die Quelle wird ausschließlich gelesen.

              VhdxRescue scan    <Quelle> [--out <Ordner>] [--resume] [--no-analyze] [--size <Bytes>]
              VhdxRescue analyze <Quelle> [--out <Ordner>]
              VhdxRescue list    [--out <Ordner>]
              VhdxRescue script  [<Quelle>] [--out <Ordner>]   (Restore-Batch aus vorhandenem Ergebnis neu schreiben)
              VhdxRescue restore <Quelle> --id <Nr> --target <Datei> [--out <Ordner>]

            Quelle:  \\.\PhysicalDriveN (als Administrator) oder eine Image-Datei
            --out:   Ordner für Log, Rohfunde und Ergebnis - NICHT auf dem Quelldatenträger

            Dateien im --out-Ordner:
              {LogName}          lesbares Protokoll
              {HitsName}   Rohfunde, während des Scans laufend geschrieben (für --resume und analyze)
              {ResultName}  ausgewertete Kandidaten mit Kopierplan (Grundlage für restore)
              {RestoreScript.FileName}  Batch-Datei mit einem restore-Aufruf je Kandidat (TARGET anpassen)
            """);
    }

    // ---------------------------------------------------------------- scan

    private static int Scan(Options o)
    {
        if (o.Positional.Count < 1) { Usage(); return 1; }
        Directory.CreateDirectory(o.OutDir);
        string hits = Path.Combine(o.OutDir, HitsName);
        using var log = new Log(Path.Combine(o.OutDir, LogName));
        using var disk = new DiskReader(o.Positional[0], o.Size);
        log.Info($"Quelle: {disk.Path}, {Fmt.Size(disk.Length)} ({disk.Length} Bytes), nur lesend geöffnet");

        long start = 0;
        if (File.Exists(hits))
        {
            if (!o.Flag("--resume"))
                throw new IOException($"{hits} existiert bereits. Mit --resume fortsetzen oder einen anderen --out-Ordner wählen.");
            JournalData old = Journal.Load(hits);
            start = old.Complete ? disk.Length : old.LastPos;
            log.Info(old.Complete ? "Der Scan war bereits vollständig." : $"Setze Scan bei {Fmt.Size(start)} fort.");
        }

        bool complete = true;
        if (start < disk.Length)
        {
            using var journal = new Journal(hits);
            complete = new Scanner(disk, journal, log).Run(start);
        }
        if (!o.Flag("--no-analyze")) RunAnalysis(disk, o.OutDir, log);
        return complete ? 0 : 3;
    }

    // ---------------------------------------------------------------- analyze

    private static int Analyze(Options o)
    {
        if (o.Positional.Count < 1) { Usage(); return 1; }
        using var log = new Log(Path.Combine(o.OutDir, LogName));
        using var disk = new DiskReader(o.Positional[0], o.Size);
        RunAnalysis(disk, o.OutDir, log);
        return 0;
    }

    private static void RunAnalysis(DiskReader disk, string outDir, Log log)
    {
        string hits = Path.Combine(outDir, HitsName);
        if (!File.Exists(hits)) throw new FileNotFoundException($"{hits} nicht gefunden. Zuerst 'scan' ausführen.");
        JournalData data = Journal.Load(hits);
        ScanResult res = new Analyzer(disk, data, log).Run();

        string resultPath = Path.Combine(outDir, ResultName);
        string tmp = resultPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(res, ResultJsonContext.Default.ScanResult), new UTF8Encoding(false));
        File.Move(tmp, resultPath, overwrite: true);

        PrintReport(res, log.Info);
        log.Info($"Ergebnisdatei: {resultPath}");
        log.Info($"Restore-Skript: {RestoreScript.Write(res, outDir, disk)} (TARGET darin anpassen, dann starten)");
    }

    // ---------------------------------------------------------------- list

    private static ScanResult LoadResult(string outDir)
    {
        string path = Path.Combine(outDir, ResultName);
        if (!File.Exists(path)) throw new FileNotFoundException($"{path} nicht gefunden. Zuerst 'scan' oder 'analyze' ausführen.");
        return JsonSerializer.Deserialize(File.ReadAllText(path), ResultJsonContext.Default.ScanResult)
               ?? throw new InvalidDataException($"{path} ist leer oder beschädigt.");
    }

    private static int ListResult(Options o)
    {
        PrintReport(LoadResult(o.OutDir), Console.WriteLine);
        return 0;
    }

    private static int MakeScript(Options o)
    {
        ScanResult res = LoadResult(o.OutDir);
        // Mit Quelle werden die .vmcx gelesen und die VHDX den VMs zugeordnet; ohne nur nach Dateinamen gruppiert.
        using DiskReader? disk = o.Positional.Count > 0 ? new DiskReader(o.Positional[0], o.Size) : null;
        if (disk == null) Console.WriteLine("Hinweis: ohne Quelle werden die .vmcx nicht gelesen, VHDX bleiben in ihrem Pfad.");
        Console.WriteLine("Restore-Skript: " + RestoreScript.Write(res, o.OutDir, disk));
        return 0;
    }

    private static void PrintReport(ScanResult res, Action<string> w)
    {
        w("");
        w("==================== ERGEBNIS ====================");
        w($"Quelle: {res.Source} ({Fmt.Size(res.SourceLength)})");
        w(res.ScanComplete
            ? "Scan: vollständig"
            : $"Scan: UNVOLLSTÄNDIG, nur bis {Fmt.Size(res.ScannedUntil)} gelesen - das Ergebnis ist vorläufig");
        if (res.HostGeometries.Count == 0)
            w("Altes Volume: Lage nicht bestimmt (für Signatur-Kandidaten nicht nötig)");
        foreach (var g in res.HostGeometries)
            w($"Volume: Start 0x{g.VolumeStart:X}, Cluster {g.ClusterSize} Bytes ({g.Source})");
        w("");

        if (res.Candidates.Count == 0) w("Keine Kandidaten gefunden.");
        foreach (var c in res.Candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Id))
        {
            string score = c.Score < 0 ? "  ? " : $"{c.Score,3} %";
            string name = c.Path ?? c.Name ?? $"(ohne Namen, Start 0x{c.StartOffset:X})";
            w($"#{c.Id,-3} Aussicht {score}  {c.Method,-13} {Fmt.Size(c.FileSize),11}  {name}");
            w($"     Grundlage: {c.ScoreBasis}");
            if (c.VhdxValid)
            {
                w($"     VHDX: {c.VhdxType}, virtuell {Fmt.Size(c.VirtualSize)}, {c.PresentBlocks} von {c.DataBlocks} Blöcken belegt " +
                  $"(Blockgröße {Fmt.Size(c.BlockSize)}), erstellt von \"{c.Creator}\"");
                foreach (string v in c.GuestVolumes) w($"     Gast: {v}");
            }
            foreach (string n in c.Notes) w($"     Hinweis: {n}");
            if (c.Extents.Count > 0) w($"     Kopierplan: {c.Extents.Count} Abschnitt(e) -> restore --id {c.Id}");
            w("");
        }

        if (res.RejectedSignatures > 0) w($"{res.RejectedSignatures} VHDX-Signatur(en) ohne auswertbare Struktur verworfen (Details im Log).");
        if (res.UnassignedFragmentChains > 0)
            w($"{res.UnassignedFragmentChains} Fragmentkette(n) ohne zuordenbare MFT ignoriert (in der Regel Dateien innerhalb der VMs).");
        if (res.DirectoryEntries.Count > 0)
        {
            w("");
            w("VM-Dateien laut alten Verzeichniseinträgen (zum Abgleich, was vorhanden sein müsste):");
            foreach (string l in res.DirectoryEntries) w("  " + l);
        }
        w("");
        w("Aussicht = Schätzung aus Stichproben, keine Garantie. Jede gerettete VHDX vor Gebrauch schreibgeschützt einhängen und prüfen.");
    }

    // ---------------------------------------------------------------- restore

    private static int Restore(Options o)
    {
        if (o.Positional.Count < 1 || o.Get("--id") == null || o.Get("--target") == null) { Usage(); return 1; }
        ScanResult res = LoadResult(o.OutDir);
        if (!int.TryParse(o.Get("--id"), out int id)) throw new ArgumentException("--id muss eine Zahl sein");
        Candidate c = res.Candidates.FirstOrDefault(x => x.Id == id)
                      ?? throw new ArgumentException($"Kandidat #{id} nicht in der Ergebnisdatei");
        if (c.Extents.Count == 0) throw new InvalidOperationException($"Kandidat #{id} hat keinen Kopierplan");
        string target = Path.GetFullPath(o.Get("--target")!);
        if (File.Exists(target)) throw new IOException($"{target} existiert bereits - es wird nichts überschrieben");

        using var log = new Log(Path.Combine(o.OutDir, LogName));
        using var disk = new DiskReader(o.Positional[0], o.Size);
        if (disk.Length != res.SourceLength)
            throw new IOException($"Quelle hat {disk.Length} Bytes, im Ergebnis stehen {res.SourceLength}: falscher Datenträger?");

        long total = c.Extents.Where(x => x.DiskOffset >= 0).Sum(x => x.Length);
        log.Info($"Restore #{id} ({c.Path ?? c.Name ?? "ohne Namen"}) nach {target}: {Fmt.Size(c.FileSize)}, davon {Fmt.Size(total)} zu kopieren");

        const int Chunk = 8 * 1024 * 1024;
        var buf = new byte[Chunk];
        long done = 0, bad = 0;
        var sw = Stopwatch.StartNew();
        long lastUi = -10_000;
        using (var dst = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20))
        {
            dst.SetLength(c.FileSize); // Lücken (sparse/unbekannt) bleiben Nullen
            foreach (var x in c.Extents)
            {
                if (x.DiskOffset < 0) continue;
                long left = x.Length, src = x.DiskOffset;
                dst.Position = x.FileOffset;
                while (left > 0)
                {
                    int n = (int)Math.Min(Chunk, left);
                    if (!disk.ReadExact(src, buf, n))
                    {
                        // Lesefehler: in 64-KiB-Stücken erneut versuchen, Unlesbares bleibt genullt
                        Array.Clear(buf, 0, n);
                        var piece = new byte[65536];
                        for (int p = 0; p < n; p += piece.Length)
                        {
                            int len = Math.Min(piece.Length, n - p);
                            if (disk.ReadExact(src + p, piece, len)) Buffer.BlockCopy(piece, 0, buf, p, len);
                            else bad += len;
                        }
                    }
                    dst.Write(buf, 0, n);
                    src += n; left -= n; done += n;

                    long now = sw.ElapsedMilliseconds;
                    if (now - lastUi >= 1000)
                    {
                        double rate = done / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                        log.Progress($"{100.0 * done / Math.Max(1, total),6:F2} %  {Fmt.Size(done)} / {Fmt.Size(total)}  {rate / 1048576.0,5:F0} MB/s");
                        lastUi = now;
                    }
                }
            }
            dst.Flush(true);
        }
        log.Info($"Restore #{id} abgeschlossen: {Fmt.Size(done)} kopiert" + (bad > 0 ? $", {Fmt.Size(bad)} nicht lesbar (genullt)" : ""));
        log.Info("Nächster Schritt: Datei auf einem anderen Host schreibgeschützt einhängen (Mount-VHD -ReadOnly) und prüfen.");
        return bad > 0 ? 4 : 0;
    }
}
