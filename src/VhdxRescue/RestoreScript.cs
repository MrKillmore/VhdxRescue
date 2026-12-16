using System.Text;

namespace VhdxRescue;

/// <summary>
/// Schreibt neben das Ergebnis eine Batch-Datei mit einem restore-Aufruf je Kandidat, damit nicht
/// jede Datei einzeln von Hand zurückgeholt werden muss.
/// </summary>
public static class RestoreScript
{
    public const string FileName = "vhdxscan.restore.cmd";

    public static string Write(ScanResult res, string outDir)
    {
        var items = res.Candidates
            .Where(c => c.Extents.Count > 0)
            .OrderByDescending(c => c.UnderVmRoot).ThenByDescending(c => c.Score).ThenBy(c => c.Id)
            .Select(c => (C: c, Rel: RelativeTarget(c)))
            .ToList();

        // Gleiche Zielpfade (z. B. mehrfach gefundene Kopien einer Datei) bekommen die Kandidaten-Nr. im Namen
        var dup = items.GroupBy(i => i.Rel, StringComparer.OrdinalIgnoreCase)
                       .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        long totalBytes = items.Where(i => i.C.Score != 0)
                               .Sum(i => i.C.Extents.Where(x => x.DiskOffset >= 0).Sum(x => x.Length));

        var sb = new StringBuilder();
        void L(string s = "") => sb.Append(s).Append("\r\n");

        L("@echo off");
        L("chcp 65001 >nul");
        L($"rem Automatisch erzeugt von VhdxRescue {Program.Version} am {DateTime.Now:yyyy-MM-dd HH:mm}. Wird bei jedem scan/analyze neu geschrieben.");
        L("rem");
        L("rem VOR DEM START ANPASSEN: TARGET muss auf einem ANDEREN Datenträger als die Quelle liegen");
        L($"rem und ausreichend Platz haben (laut Plan ca. {Fmt.Size(totalBytes)} für alle aktiven Einträge).");
        L("rem Nicht gewünschte Einträge mit 'rem ' davor abschalten. Bereits vorhandene Zieldateien werden nicht");
        L("rem überschrieben; eine abgebrochene, unvollständige Zieldatei vor einem neuen Lauf löschen.");
        L("rem Fehlgeschlagene Restores werden in restore-fehler.txt im --out-Ordner notiert.");
        L();
        L($"set \"TOOL={Esc(Environment.ProcessPath ?? "VhdxRescue.exe")}\"");
        L($"set \"SRC={Esc(res.Source)}\"");
        L($"set \"OUT={Esc(Path.GetFullPath(outDir))}\"");
        L("set \"TARGET=F:\\restore\"");
        L();
        L("echo Quelle: %SRC%");
        L("echo Ziel  : %TARGET%");
        L("echo Das Ziel muss auf einem anderen Datentraeger liegen als die Quelle. Abbruch mit Strg+C.");
        L("pause");
        L();

        foreach (var (c, rel) in items)
        {
            string file = rel;
            if (dup.Contains(rel))
            {
                string dir = Path.GetDirectoryName(rel) ?? "";
                file = Path.Combine(dir, Path.GetFileNameWithoutExtension(rel) + $"_id{c.Id}" + Path.GetExtension(rel));
            }
            string target = "%TARGET%\\" + Esc(file);
            string dirOnly = Path.GetDirectoryName(target) ?? "%TARGET%";
            string pct = c.Score < 0 ? "?" : $"{c.Score}";
            string off = c.Score == 0 ? "rem " : "";

            L($"rem #{c.Id}  Aussicht {pct} %  {c.Method}  {Fmt.Size(c.FileSize)}  {Esc(c.Path ?? c.Name ?? $"(ohne Namen, Start 0x{c.StartOffset:X})")}");
            if (c.Score == 0) L("rem   Aussicht 0 % - deshalb abgeschaltet; zum Erzwingen das 'rem' entfernen");
            L($"{off}if not exist \"{dirOnly}\" mkdir \"{dirOnly}\"");
            L($"{off}\"%TOOL%\" restore \"%SRC%\" --id {c.Id} --target \"{target}\" --out \"%OUT%\"");
            L($"{off}if errorlevel 1 echo #{c.Id} Exitcode %errorlevel% >> \"%OUT%\\restore-fehler.txt\"");
            L();
        }

        L("echo Fertig. Ergebnis jeder gefundenen VHDX vor Gebrauch schreibgeschuetzt pruefen (Mount-VHD -ReadOnly).");
        L("pause");

        string path = Path.Combine(outDir, FileName);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    // Prozentzeichen müssen in Batch-Dateien verdoppelt werden (außer den eigenen %VARIABLEN%)
    private static string Esc(string s) => s.Replace("%", "%%");

    private static string RelativeTarget(Candidate c)
    {
        if (c.Path == null && c.Name == null)
            return "ohne-Namen\\" + $"signatur_id{c.Id}_0x{c.StartOffset:X}.vhdx";

        var parts = (c.Path ?? c.Name!).Split('\\', StringSplitOptions.RemoveEmptyEntries).Select(Clean);
        return string.Join('\\', parts);
    }

    private static string Clean(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
            sb.Append(ch < 32 || "<>:\"/\\|?*".IndexOf(ch) >= 0 ? '_' : ch);
        string r = sb.ToString().Trim().TrimEnd('.');
        return r.Length == 0 ? "_" : r;
    }
}
