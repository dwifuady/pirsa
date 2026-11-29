using System.Text.Json.Serialization;

namespace Pirsa.Services;

/// <summary>
/// Source-generated System.Text.Json metadata for local persistence stores
/// (default naming, indented output). Avoids reflection-based metadata
/// discovery and per-save <c>JsonSerializerOptions</c> allocation.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<WatchProgressEntry>))]
[JsonSerializable(typeof(List<WatchlistEntry>))]
[JsonSerializable(typeof(List<SearchHistoryEntry>))]
[JsonSerializable(typeof(List<SubtitleChoiceEntry>))]
[JsonSerializable(typeof(List<SubtitleOffsetEntry>))]
[JsonSerializable(typeof(AppSettings.SettingsRecord))]
internal sealed partial class StoreJsonContext : JsonSerializerContext;

/// <summary>
/// Source-generated System.Text.Json metadata for <see cref="LiveTvStore"/>
/// (camelCase, omit nulls, indented).
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LiveTvStore.LiveTvRecord))]
internal sealed partial class LiveTvJsonContext : JsonSerializerContext;
