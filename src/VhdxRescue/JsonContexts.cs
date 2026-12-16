using System.Text.Json.Serialization;

namespace VhdxRescue;

/// <summary>Source-generierte JSON-Metadaten (trimmbar, ohne Reflection): Journal-Zeilen.</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JournalLine))]
internal sealed partial class JournalJsonContext : JsonSerializerContext { }

/// <summary>Source-generierte JSON-Metadaten: Ergebnisdatei.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ScanResult))]
internal sealed partial class ResultJsonContext : JsonSerializerContext { }
