using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VhdxRescue;

/// <summary>Protokoll: Konsole plus Logdatei.</summary>
public sealed class Log : IDisposable
{
    private readonly StreamWriter _w;
    private bool _progressOpen;

    public Log(string path)
    {
        _w = new StreamWriter(path, append: true, Encoding.UTF8) { AutoFlush = true };
        _w.WriteLine();
        _w.WriteLine($"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} VhdxRescue {Program.Version} =====");
    }

    public void Info(string text)
    {
        if (_progressOpen) { Console.WriteLine(); _progressOpen = false; }
        Console.WriteLine(text);
        _w.WriteLine($"{DateTime.Now:HH:mm:ss} {text}");
    }

    /// <summary>Nur in die Logdatei (z. B. regelmäßiger Fortschritt).</summary>
    public void FileOnly(string text) => _w.WriteLine($"{DateTime.Now:HH:mm:ss} {text}");

    /// <summary>Fortschrittszeile, überschreibt sich selbst auf der Konsole.</summary>
    public void Progress(string text)
    {
        Console.Write("\r" + text + "   ");
        _progressOpen = true;
    }

    public void Dispose() => _w.Dispose();
}

/// <summary>Alles, was aus dem Journal geladen wurde.</summary>
public sealed class JournalData
{
    public string Source = "";
    public List<MftHit> Files = new();
    public List<MftHit> Exts = new();
    public List<IndexHit> Index = new();
    public List<BootHit> Boots = new();
    public List<long> Vhdx = new();
    public long LastPos;
    public bool Complete;
}

/// <summary>
/// Rohfunde des Scans, eine JSON-Zeile je Fund, sofort geschrieben. Damit lässt sich ein
/// abgebrochener Scan fortsetzen und die Auswertung ohne erneuten Scan wiederholen.
/// </summary>
public sealed class Journal : IDisposable
{
    private static readonly JsonSerializerOptions Opt = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly StreamWriter _w;

    public Journal(string path)
    {
        _w = new StreamWriter(path, append: true, new UTF8Encoding(false));
    }

    private void Write(JournalLine l) => _w.WriteLine(JsonSerializer.Serialize(l, Opt));

    public void Start(string source, long pos) { Write(new JournalLine { T = "start", Source = source, Pos = pos }); _w.Flush(); }
    public void Position(long pos) { Write(new JournalLine { T = "pos", Pos = pos }); _w.Flush(); }
    public void End(long pos) { Write(new JournalLine { T = "end", Pos = pos }); _w.Flush(); }
    public void AddFile(MftHit h) { Write(new JournalLine { T = "file", Pos = h.Offset, Mft = h }); _w.Flush(); }
    public void AddExt(MftHit h) => Write(new JournalLine { T = "ext", Pos = h.Offset, Mft = h }); // häufig: gepuffert
    public void AddIndex(IndexHit h, long pos) { Write(new JournalLine { T = "idx", Pos = pos, Idx = h }); _w.Flush(); }
    public void AddBoot(BootHit h) { Write(new JournalLine { T = "boot", Pos = h.Offset, Boot = h }); _w.Flush(); }
    public void AddVhdx(long pos) { Write(new JournalLine { T = "vhdx", Pos = pos }); _w.Flush(); }

    public void Dispose() => _w.Dispose();

    public static JournalData Load(string path)
    {
        var d = new JournalData();
        var seen = new HashSet<string>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = r.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            JournalLine? l;
            try { l = JsonSerializer.Deserialize<JournalLine>(line, Opt); }
            catch (JsonException) { continue; } // abgeschnittene letzte Zeile nach einem Absturz
            if (l == null) continue;
            switch (l.T)
            {
                case "start":
                    if (l.Source != null) d.Source = l.Source;
                    break;
                case "pos":
                    if (l.Pos > d.LastPos) d.LastPos = l.Pos;
                    break;
                case "end":
                    d.Complete = true;
                    if (l.Pos > d.LastPos) d.LastPos = l.Pos;
                    break;
                case "file":
                    if (l.Mft != null && seen.Add("f" + l.Mft.Offset)) d.Files.Add(l.Mft);
                    break;
                case "ext":
                    if (l.Mft != null && seen.Add("e" + l.Mft.Offset)) d.Exts.Add(l.Mft);
                    break;
                case "idx":
                    if (l.Idx != null && seen.Add($"i{l.Idx.DirOffset}/{l.Idx.BlockOffset}/{l.Idx.ChildRecNo}/{l.Idx.Name}")) d.Index.Add(l.Idx);
                    break;
                case "boot":
                    if (l.Boot != null && seen.Add("b" + l.Boot.Offset)) d.Boots.Add(l.Boot);
                    break;
                case "vhdx":
                    if (seen.Add("v" + l.Pos)) d.Vhdx.Add(l.Pos);
                    break;
            }
        }
        return d;
    }
}
