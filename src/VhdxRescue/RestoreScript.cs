using System.Text;
using System.Text.RegularExpressions;

namespace VhdxRescue;

/// <summary>
/// Schreibt neben das Ergebnis eine Batch-Datei mit einem restore-Aufruf je Kandidat, damit nicht
/// jede Datei einzeln von Hand zurückgeholt werden muss.
///
/// Dabei: identische Mehrfachfunde werden zusammengefasst; .vmcx/.vmgs/.vmrs werden über die GUID im
/// Dateinamen zu einer VM gruppiert; VHDX landen bei der VM, deren .vmcx ihren Dateinamen nennt
/// (Heuristik, braucht Lesezugriff auf die Quelle). Namenlose VHDX bekommen nur Hinweise im Kommentar.
/// </summary>
public static class RestoreScript
{
    public const string FileName = "vhdxscan.restore.cmd";

    private const int MaxVmcxRead = 1 << 20;
    private static readonly Regex GuidRx = new(@"^[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}$", RegexOptions.CultureInvariant);
    // Nicht gierig: in der .vmcx hängen Namen ohne Trennzeichen aneinander ("SRV01.vhdx1454-...avhdx")
    private static readonly Regex DiskRx = new(@"[^\x00-\x1F\\/:""<>|*?]+?\.(?:avhdx|vhdx)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PrintableRx = new(@"[\x20-\x7e]{3,}", RegexOptions.CultureInvariant);
    private static readonly Regex GuidLikeRx = new(@"^[0-9a-fA-F\-{}]{30,}$", RegexOptions.CultureInvariant);
    private static readonly Regex RootRx = new(@"[A-Za-z]:\\[\x20-\x7e]{2,}", RegexOptions.CultureInvariant);

    private sealed class Vm
    {
        public string Guid = "";
        public string? Friendly;   // aus dem Pfad ("...\<VM>\Virtual Machines\")
        public string? VmName;     // aus der .vmcx im "Virtual Machines Cache"
        public string? VmRoot;     // ursprünglicher VM-Ordner laut dieser .vmcx
        public List<Candidate> Files = new();
        public HashSet<string> Disks = new(StringComparer.OrdinalIgnoreCase);
        public bool Unreadable, Invalid;
        public string Folder => (Friendly ?? VmName) is { } n ? $"{Clean(n)}_{Guid[..8]}" : $"VM_{Guid}";
    }

    private sealed class Entry
    {
        public Candidate C = null!;
        public string Rel = "";
        public List<string> Notes = new();
        public bool BadContent;
        public bool Off => C.Score == 0 || BadContent;
    }

    /// <param name="disk">Optional. Ohne Quelle wird nur nach Dateinamen gruppiert, die .vmcx werden nicht gelesen.</param>
    public static string Write(ScanResult res, string outDir, DiskReader? disk = null)
    {
        // 1. Identische Mehrfachfunde (gleicher Pfad, gleiche Größe, gleicher Kopierplan) zusammenfassen
        var merged = new Dictionary<int, List<int>>();
        var kept = new List<Candidate>();
        foreach (var g in res.Candidates.Where(c => c.Extents.Count > 0).GroupBy(Signature))
        {
            var ordered = g.OrderByDescending(c => c.Score).ThenBy(c => c.Id).ToList();
            kept.Add(ordered[0]);
            if (ordered.Count > 1) merged[ordered[0].Id] = ordered.Skip(1).Select(c => c.Id).ToList();
        }
        int mergedCount = merged.Values.Sum(l => l.Count);

        // 2. VM-Gruppen über die GUID der Konfigurationsdateien
        var vms = new Dictionary<string, Vm>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in kept.Where(IsVmConfig))
        {
            string guid = Path.GetFileNameWithoutExtension(c.Name!).ToUpperInvariant();
            if (!vms.TryGetValue(guid, out var vm)) vms[guid] = vm = new Vm { Guid = guid };
            vm.Files.Add(c);
            vm.Friendly ??= FriendlyName(c.Path);
        }

        // 3. .vmcx von der Quelle lesen (nur mit Quelle): Inhalt prüfen, Platten und VM-Namen suchen
        int vmcxOk = 0, vmcxBad = 0, vmcxUnread = 0;
        bool sizeMismatch = disk != null && disk.Length != res.SourceLength;
        var vmcxState = new Dictionary<int, string>();
        if (disk != null && !sizeMismatch)
        {
            foreach (var c in kept.Where(c => Ext(c.Name).Equals(".vmcx", StringComparison.OrdinalIgnoreCase)))
            {
                Vm? vm = IsVmConfig(c) ? vms[Path.GetFileNameWithoutExtension(c.Name!).ToUpperInvariant()] : null;
                byte[]? data = ReadStart(disk, c);
                if (data == null) { vmcxUnread++; vmcxState[c.Id] = "nicht lesbar"; if (vm != null) vm.Unreadable = true; continue; }
                if (!HasVmcxMagic(data)) { vmcxBad++; vmcxState[c.Id] = "ungültig"; if (vm != null) vm.Invalid = true; continue; }
                vmcxOk++; vmcxState[c.Id] = "ok";
                if (vm == null) continue;
                foreach (string d in DiskNamesIn(data)) vm.Disks.Add(d);
                var (name, root) = CacheInfoIn(data);
                if (name != null) { vm.VmName ??= name; vm.VmRoot ??= root; }
            }
        }

        // 4. Zielpfade bestimmen
        var entries = new List<Entry>();
        foreach (var c in kept)
        {
            var e = new Entry { C = c };
            if (IsVmConfig(c))
            {
                var vm = vms[Path.GetFileNameWithoutExtension(c.Name!).ToUpperInvariant()];
                e.Rel = $"{vm.Folder}\\Virtual Machines\\{Clean(c.Name!)}";
                e.Notes.Add($"gehört zur VM {vm.Guid}");
            }
            else if (IsDiskName(c.Name))
            {
                var owners = vms.Values.Where(v => Refers(v.Disks, c.Name!)).ToList();
                if (owners.Count == 1)
                {
                    e.Rel = $"{owners[0].Folder}\\Virtual Hard Disks\\{Clean(c.Name!)}";
                    e.Notes.Add($"laut .vmcx gehört die Platte zur VM {owners[0].Guid}");
                }
                else
                {
                    e.Rel = RelativeTarget(c);
                    if (owners.Count > 1)
                        e.Notes.Add("Dateiname wird von mehreren VMs genannt (" + string.Join(", ", owners.Select(o => o.Guid)) + ") - bitte von Hand zuordnen");
                }
            }
            else e.Rel = RelativeTarget(c);

            if (vmcxState.TryGetValue(c.Id, out var state) && state != "ok")
            {
                e.BadContent = state == "ungültig";
                e.Notes.Add(state == "ungültig"
                    ? "ACHTUNG: An der Fundstelle steht keine gültige .vmcx (Kennung fehlt) - die Daten sind vermutlich überschrieben"
                    : "ACHTUNG: .vmcx an der Fundstelle nicht lesbar");
            }
            if (merged.TryGetValue(c.Id, out var m))
                e.Notes.Add("identische Mehrfachfunde zusammengefasst: " + string.Join(", ", m.Select(i => "#" + i)));
            entries.Add(e);
        }

        // 5. Hinweise für namenlose VHDX: gleiche virtuelle Größe und Gast-Aufbau wie eine benannte
        var named = kept.Where(c => c.Name != null && c.VhdxValid && c.GuestVolumes.Count > 0).ToList();
        foreach (var e in entries.Where(x => x.C.Name == null && x.C.VhdxValid && x.C.GuestVolumes.Count > 0))
        {
            var like = named.Where(n => n.VirtualSize == e.C.VirtualSize &&
                                        n.GuestVolumes.SequenceEqual(e.C.GuestVolumes)).Take(3).ToList();
            foreach (var n in like)
                e.Notes.Add($"Hinweis: gleiche virtuelle Größe und Gast-Aufbau wie #{n.Id} ({n.Name}) - nur ein Indiz, keine Zuordnung");
        }

        // 6. Gleiche Zielpfade unterscheidbar machen
        var dup = entries.GroupBy(e => e.Rel, StringComparer.OrdinalIgnoreCase)
                         .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries.Where(e => dup.Contains(e.Rel)))
            e.Rel = Path.Combine(Path.GetDirectoryName(e.Rel) ?? "",
                                 Path.GetFileNameWithoutExtension(e.Rel) + $"_id{e.C.Id}" + Path.GetExtension(e.Rel));

        entries = entries.OrderBy(e => e.Rel, StringComparer.OrdinalIgnoreCase).ToList();
        long totalBytes = entries.Where(e => !e.Off)
                                 .Sum(e => e.C.Extents.Where(x => x.DiskOffset >= 0).Sum(x => x.Length));

        // 7. Schreiben
        var sb = new StringBuilder();
        void L(string s = "") => sb.Append(s).Append("\r\n");

        L("@echo off");
        L("chcp 65001 >nul");
        L($"rem Automatisch erzeugt von VhdxRescue {Program.Version} am {DateTime.Now:yyyy-MM-dd HH:mm}. Wird bei jedem scan/analyze/script neu geschrieben.");
        L("rem");
        L("rem VOR DEM START ANPASSEN: TARGET muss auf einem ANDEREN Datenträger als die Quelle liegen");
        L($"rem und ausreichend Platz haben (laut Plan ca. {Fmt.Size(totalBytes)} für alle aktiven Einträge).");
        L("rem Nicht gewünschte Einträge mit 'rem ' davor abschalten. Bereits vorhandene Zieldateien werden nicht");
        L("rem überschrieben; eine abgebrochene, unvollständige Zieldatei vor einem neuen Lauf löschen.");
        L("rem Fehlgeschlagene Restores werden in restore-fehler.txt im --out-Ordner notiert.");
        L("rem");
        L($"rem {entries.Count} Einträge ({entries.Count(e => e.Off)} abgeschaltet), {mergedCount} identische Mehrfachfunde zusammengefasst, {vms.Count} VM(s) über .vmcx/.vmgs/.vmrs erkannt:");
        L(disk == null ? "rem .vmcx-Prüfung: nicht möglich - keine Quelle angegeben (script <Quelle> --out ...)"
          : sizeMismatch ? $"rem .vmcx-Prüfung: ÜBERSPRUNGEN - die Quelle ist {Fmt.Size(disk.Length)} groß, der Scan stammt von {Fmt.Size(res.SourceLength)}: falscher Datenträger?"
          : $"rem .vmcx-Prüfung an der Fundstelle (Kennung 14 20 28 01): {vmcxOk} gültig, {vmcxBad} ungültig, {vmcxUnread} nicht lesbar");
        foreach (var vm in vms.Values.OrderBy(v => v.Folder, StringComparer.OrdinalIgnoreCase))
        {
            string disks = vm.Disks.Count > 0 ? string.Join(", ", vm.Disks)
                : disk == null ? "(.vmcx nicht gelesen - keine Quelle angegeben)"
                : sizeMismatch ? "(.vmcx nicht gelesen - Quelle passt nicht zum Scan)"
                : vm.Invalid ? "(.vmcx-Inhalt an der Fundstelle ungültig - überschrieben?)"
                : vm.Unreadable ? "(.vmcx nicht lesbar)"
                : vm.VmName != null ? "(nur Cache-.vmcx: Name, aber keine Platten)"
                : "(keine Platte in .vmcx gefunden)";
            string where = vm.VmRoot != null ? $"; ursprünglich {vm.VmRoot}" : "";
            L($"rem   {vm.Folder}: {vm.Files.Count} Datei(en){where}; Platten laut .vmcx: {disks}");
        }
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

        foreach (var e in entries)
        {
            var c = e.C;
            string target = "%TARGET%\\" + Esc(e.Rel);
            string dirOnly = Path.GetDirectoryName(target) ?? "%TARGET%";
            string pct = c.Score < 0 ? "?" : $"{c.Score}";
            string off = e.Off ? "rem " : "";

            L($"rem #{c.Id}  Aussicht {pct} %  {c.Method}  {Fmt.Size(c.FileSize)}  {c.Path ?? c.Name ?? $"(ohne Namen, Start 0x{c.StartOffset:X})"}");
            foreach (string n in e.Notes) L("rem   " + n);
            if (c.Score == 0) L("rem   Aussicht 0 % - deshalb abgeschaltet; zum Erzwingen das 'rem' entfernen");
            else if (e.BadContent) L("rem   Inhalt ungültig (keine .vmcx-Kennung) - deshalb abgeschaltet; zum Erzwingen das 'rem' entfernen");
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

    // ---------------------------------------------------------------- Hilfen

    private static string Signature(Candidate c) =>
        c.Path == null
            ? "#" + c.Id
            : c.Path.ToLowerInvariant() + "|" + c.FileSize + "|" +
              string.Join(';', c.Extents.Select(x => $"{x.FileOffset}:{x.DiskOffset}:{x.Length}"));

    private static string Ext(string? name) => name == null ? "" : Path.GetExtension(name);

    private static bool IsVmConfig(Candidate c)
    {
        if (c.Name == null) return false;
        // Host-Metadaten von Hyper-V (z. B. "Resource Types", data.vmcx) sind keine VM
        if (c.Path != null && c.Path.Contains("\\Resource Types\\", StringComparison.OrdinalIgnoreCase)) return false;
        string e = Ext(c.Name);
        return (e.Equals(".vmcx", StringComparison.OrdinalIgnoreCase) ||
                e.Equals(".vmgs", StringComparison.OrdinalIgnoreCase) ||
                e.Equals(".vmrs", StringComparison.OrdinalIgnoreCase)) &&
               GuidRx.IsMatch(Path.GetFileNameWithoutExtension(c.Name));
    }

    private static bool IsDiskName(string? name) =>
        Ext(name).Equals(".vhdx", StringComparison.OrdinalIgnoreCase) ||
        Ext(name).Equals(".avhdx", StringComparison.OrdinalIgnoreCase);

    /// <summary>Ordner oberhalb von "Virtual Machines", sofern der Pfad nicht verwaist ist.</summary>
    private static string? FriendlyName(string? path)
    {
        if (path == null) return null;
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int i = Array.FindIndex(parts, p => p.Equals("Virtual Machines", StringComparison.OrdinalIgnoreCase));
        return i >= 1 && !parts[i - 1].StartsWith('<') ? parts[i - 1] : null;
    }

    /// <summary>Alle bisher gesehenen .vmcx beginnen mit 14 20 28 01.</summary>
    internal static bool HasVmcxMagic(byte[] b) => b.Length >= 4 && b[0] == 0x14 && b[1] == 0x20 && b[2] == 0x28 && b[3] == 0x01;

    private static byte[]? ReadStart(DiskReader disk, Candidate c)
    {
        long size = Math.Min(c.FileSize, MaxVmcxRead);
        if (size <= 0) return null;
        var buf = new byte[size];
        foreach (var x in c.Extents)
        {
            if (x.DiskOffset < 0 || x.FileOffset >= size) continue;
            int n = (int)Math.Min(x.Length, size - x.FileOffset);
            var tmp = new byte[n];
            if (!disk.ReadExact(x.DiskOffset, tmp, n)) return null;
            Buffer.BlockCopy(tmp, 0, buf, (int)x.FileOffset, n);
        }
        return buf;
    }

    /// <summary>Dateinamen von Platten im Rohinhalt einer .vmcx (UTF-16 in beiden Ausrichtungen sowie 8 Bit).</summary>
    internal static IEnumerable<string> DiskNamesIn(byte[] b)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var texts = new List<string> { Encoding.Unicode.GetString(b), Encoding.Latin1.GetString(b) };
        if (b.Length > 1) texts.Add(Encoding.Unicode.GetString(b, 1, b.Length - 1));
        foreach (string t in texts)
            foreach (Match m in DiskRx.Matches(t)) found.Add(m.Value);
        return found;
    }

    /// <summary>
    /// Die kleinen .vmcx aus "Virtual Machines Cache" enthalten keine Platten, aber hinter der Zeichenfolge
    /// "Virtual Machines Cache" den VM-Namen und weiter hinten den ursprünglichen VM-Ordner (UTF-16).
    /// </summary>
    internal static (string? Name, string? Root) CacheInfoIn(byte[] b)
    {
        const string Marker = "Virtual Machines Cache";
        string? name = null, root = null;
        for (int off = 0; off < 2 && name == null; off++)
        {
            string s = Encoding.Unicode.GetString(b, off, b.Length - off - ((b.Length - off) % 2));
            int i = s.IndexOf(Marker, StringComparison.Ordinal);
            if (i < 0) continue;
            foreach (Match m in PrintableRx.Matches(s, i + Marker.Length))
            {
                if (m.Index - i > 400) break;
                if (GuidLikeRx.IsMatch(m.Value) || m.Value.StartsWith("Microsoft", StringComparison.Ordinal)) continue;
                name = m.Value;
                break;
            }
        }
        if (name == null) return (null, null);
        for (int off = 0; off < 2 && root == null; off++)
        {
            string s = Encoding.Unicode.GetString(b, off, b.Length - off - ((b.Length - off) % 2));
            var m = RootRx.Match(s);
            if (m.Success) root = m.Value;
        }
        return (name, root);
    }

    /// <summary>
    /// Nennt eine der gefundenen Zeichenfolgen diesen Dateinamen? Toleriert Vorsatzmüll vor dem Namen und
    /// vorne abgeschnittene Namen (z. B. nur der GUID-Teil eines Checkpoint-.avhdx, mindestens 20 Zeichen).
    /// </summary>
    internal static bool Refers(HashSet<string> refs, string name) =>
        refs.Any(r => r.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                      (name.Length >= 6 && r.EndsWith(name, StringComparison.OrdinalIgnoreCase) &&
                       !char.IsLetterOrDigit(r[r.Length - name.Length - 1])) ||
                      (r.Length >= 20 && name.Length > r.Length && name.EndsWith(r, StringComparison.OrdinalIgnoreCase)));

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
