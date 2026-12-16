using System.Text.Json.Serialization;

namespace VhdxRescue;

// ---------- Rohfunde des Scans (Journal, *.hits.jsonl) ----------

/// <summary>Ein Datenlauf. Lcn = -1 bedeutet "sparse" (keine Cluster belegt).</summary>
public sealed class Extent
{
    public long Vcn { get; set; }
    public long Lcn { get; set; }
    public long Clusters { get; set; }
}

/// <summary>Ein gefundener MFT-Eintrag (FILE-Record).</summary>
public sealed class MftHit
{
    public long Offset { get; set; }          // Byte-Offset auf dem Datenträger
    public int RecSize { get; set; }          // 1024 oder 4096
    public long RecNo { get; set; }
    public int Seq { get; set; }
    public int Flags { get; set; }            // Bit 0 = in Benutzung, Bit 1 = Verzeichnis
    public long BaseRecNo { get; set; }       // != 0: Erweiterungs-Record
    public int BaseSeq { get; set; }
    public string? Name { get; set; }
    public long ParentRecNo { get; set; }
    public int ParentSeq { get; set; }
    public long NameRealSize { get; set; }
    public long Created { get; set; }         // FILETIME
    public long Modified { get; set; }        // FILETIME
    public bool HasVcn0 { get; set; }         // $DATA-Anfang (VCN 0) in diesem Record
    public long DataAlloc { get; set; }
    public long DataReal { get; set; }
    public List<Extent> Extents { get; set; } = new();

    [JsonIgnore] public long IndexAllocLcn { get; set; } = -1;
    [JsonIgnore] public string? VolumeLabel { get; set; }
    [JsonIgnore] public bool InUse => (Flags & 1) != 0;
    [JsonIgnore] public bool IsDir => (Flags & 2) != 0;
    [JsonIgnore] public long MftBase => Offset - RecNo * RecSize;
}

/// <summary>Ein Verzeichniseintrag mit relevantem Dateinamen.</summary>
public sealed class IndexHit
{
    public long DirOffset { get; set; } = -1;   // Offset des Verzeichnis-Records, -1 bei INDX-Block
    public long BlockOffset { get; set; } = -1; // Offset des INDX-Blocks, -1 bei $INDEX_ROOT
    public long ParentRecNo { get; set; }
    public int ParentSeq { get; set; }
    public long ChildRecNo { get; set; }
    public int ChildSeq { get; set; }
    public string Name { get; set; } = "";
    public long AllocSize { get; set; }
    public long RealSize { get; set; }
    public long Modified { get; set; }
}

/// <summary>Ein NTFS-Bootsektor.</summary>
public sealed class BootHit
{
    public long Offset { get; set; }
    public int BytesPerSector { get; set; }
    public long SectorsPerCluster { get; set; }
    public long TotalSectors { get; set; }
    public long MftLcn { get; set; }
    public long MirrLcn { get; set; }
    public int RecSize { get; set; }
}

/// <summary>Eine Zeile des Journals.</summary>
public sealed class JournalLine
{
    public string T { get; set; } = "";       // start | pos | file | ext | idx | boot | vhdx | end
    public long Pos { get; set; }
    public string? Source { get; set; }
    public MftHit? Mft { get; set; }
    public IndexHit? Idx { get; set; }
    public BootHit? Boot { get; set; }
}

// ---------- Ergebnisdatei (*.result.json), Grundlage für restore ----------

public sealed class Geometry
{
    public long VolumeStart { get; set; }
    public long ClusterSize { get; set; }
    public long MftBase { get; set; } = -1;   // Datenträger-Offset von MFT-Record 0, -1 = unbekannt
    public int RecSize { get; set; } = 1024;
    public bool Confirmed { get; set; }
    public string Source { get; set; } = "";
}

/// <summary>Kopieranweisung: Length Bytes ab DiskOffset gehören an FileOffset. DiskOffset -1 = Nullen.</summary>
public sealed class CopyExtent
{
    public long FileOffset { get; set; }
    public long DiskOffset { get; set; }
    public long Length { get; set; }
}

public sealed class Candidate
{
    public int Id { get; set; }
    public string Method { get; set; } = "";   // MFT | MFT+Signatur | Signatur | Fragmentkette
    public string? Name { get; set; }
    public string? Path { get; set; }
    public bool UnderVmRoot { get; set; }
    public long FileSize { get; set; }
    public long StartOffset { get; set; } = -1;
    public int Score { get; set; } = -1;        // 0..100, -1 = nicht prüfbar
    public string ScoreBasis { get; set; } = "";
    public int MftCoveragePercent { get; set; } = -1;
    public List<CopyExtent> Extents { get; set; } = new();

    // VHDX-Angaben (falls auswertbar)
    public bool VhdxValid { get; set; }
    public string? VhdxType { get; set; }
    public long VirtualSize { get; set; }
    public long BlockSize { get; set; }
    public long DataBlocks { get; set; }
    public long PresentBlocks { get; set; }
    public bool LogReplayNeeded { get; set; }
    public string? Creator { get; set; }
    public List<string> GuestVolumes { get; set; } = new();
    public int ProbesOk { get; set; }
    public int ProbesFailed { get; set; }
    public int ProbesSkipped { get; set; }
    public int TestedBlocks { get; set; }
    public long FirstMismatchFileOffset { get; set; } = -1;

    public List<string> Notes { get; set; } = new();
}

public sealed class ScanResult
{
    public string Tool { get; set; } = "VhdxRescue";
    public string Version { get; set; } = "";
    public string Source { get; set; } = "";
    public long SourceLength { get; set; }
    public bool ScanComplete { get; set; }
    public long ScannedUntil { get; set; }
    public string CreatedUtc { get; set; } = "";
    public List<Geometry> HostGeometries { get; set; } = new();
    public List<Candidate> Candidates { get; set; } = new();
    public List<string> DirectoryEntries { get; set; } = new();
    public int RejectedSignatures { get; set; }
    public int UnassignedFragmentChains { get; set; }
}
