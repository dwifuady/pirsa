using System.Globalization;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media.Imaging;
using Pirsa.Services;

namespace Pirsa.Models;

/// <summary>
/// One configured M3U/M3U8 playlist URL in <see cref="LiveTvStore"/>.
/// </summary>
public sealed partial class M3uPlaylistEntry : ObservableObject
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    [JsonPropertyName("name")]
    public partial string Name { get; set; } = "";

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [ObservableProperty]
    [JsonPropertyName("enabled")]
    public partial bool IsEnabled { get; set; } = true;

    [JsonPropertyName("addedAt")]
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

    [ObservableProperty]
    [property: JsonIgnore]
    public partial int? LoadedChannelCount { get; set; }

    [ObservableProperty]
    [property: JsonIgnore]
    public partial string? LoadError { get; set; }

    [JsonIgnore]
    public string SourceKey => $"m3u:{Id}";

    [JsonIgnore]
    public string Host =>
        Uri.TryCreate(Url, UriKind.Absolute, out var uri) ? uri.Host : Url;

    [JsonIgnore]
    public string DisplayName =>
        string.IsNullOrWhiteSpace(Name) ? M3uParser.InferPlaylistName(Url) : Name.Trim();

    [JsonIgnore]
    public string DetailLine
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(LoadError))
            {
                return $"{Host} · {LoadError}";
            }

            if (LoadedChannelCount is { } count)
            {
                var label = count == 1 ? "1 channel" : $"{count} channels";
                return $"{Host} · {label}";
            }

            return Host;
        }
    }

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(DisplayName));

    partial void OnLoadedChannelCountChanged(int? value) => OnPropertyChanged(nameof(DetailLine));

    partial void OnLoadErrorChanged(string? value) => OnPropertyChanged(nameof(DetailLine));
}

/// <summary>
/// Identifies one Stremio addon catalog included in or hidden from Live TV.
/// </summary>
public sealed class LiveCatalogRef
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    public bool Matches(string manifestUrl, string type, string id) =>
        AddonRegistry.UrlEquals(Url, manifestUrl) &&
        Type.Equals(type, StringComparison.OrdinalIgnoreCase) &&
        Id.Equals(id, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Direct stream payload for channels that already carry a playable URL (M3U),
/// bypassing Stremio addon stream discovery.
/// </summary>
public sealed record DirectStreamInfo(
    string Url,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? SourceName = null);

/// <summary>
/// A unified live channel shown on the Live TV page and in the player's
/// channel switcher, regardless of whether it came from an M3U playlist or a
/// Stremio addon catalog.
/// </summary>
public sealed partial class LiveChannelItem : ObservableObject
{
    private BitmapImage? _logoImage;
    private bool _logoLoaded;

    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? LogoUrl { get; init; }

    public string Group { get; init; } = "";

    public required string SourceName { get; init; }

    public required string SourceKey { get; init; }

    public string? Description { get; init; }

    public bool IsM3u { get; init; }

    public string? StreamUrl { get; init; }

    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public MetaItem? Meta { get; init; }

    public int ChannelNumber { get; init; }

    public bool ShowSourceInSubtitle { get; init; }

    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    public string ChannelNumberText =>
        ChannelNumber > 0 ? ChannelNumber.ToString(CultureInfo.InvariantCulture) : "";

    public bool HasChannelNumber => ChannelNumber > 0;

    public bool HasLogo => !string.IsNullOrWhiteSpace(LogoUrl);

    public bool HasNoLogo => !HasLogo;

    public BitmapImage? LogoImage
    {
        get
        {
            if (!_logoLoaded)
            {
                _logoLoaded = true;
                _logoImage = ImageLoader.Load(LogoUrl, 200);
            }

            return _logoImage;
        }
    }

    public string SubtitleLine
    {
        get
        {
            var hasGroup = !string.IsNullOrWhiteSpace(Group);
            if (hasGroup && ShowSourceInSubtitle)
            {
                return $"{Group} · {SourceName}";
            }

            if (hasGroup)
            {
                return Group;
            }

            return ShowSourceInSubtitle ? SourceName : "";
        }
    }

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(SubtitleLine);

    public string PlayerSubtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Group))
            {
                parts.Add(Group);
            }

            if (!string.IsNullOrWhiteSpace(SourceName) &&
                !SourceName.Equals(Group, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(SourceName);
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>Creates a view copy carrying its 1-based position and subtitle style.</summary>
    public LiveChannelItem WithPresentation(int channelNumber, bool showSourceInSubtitle) => new()
    {
        Id = Id,
        Name = Name,
        LogoUrl = LogoUrl,
        Group = Group,
        SourceName = SourceName,
        SourceKey = SourceKey,
        Description = Description,
        IsM3u = IsM3u,
        StreamUrl = StreamUrl,
        Headers = Headers,
        Meta = Meta,
        ChannelNumber = channelNumber,
        ShowSourceInSubtitle = showSourceInSubtitle,
    };

    public static LiveChannelItem FromMeta(
        MetaItem meta,
        string sourceKey,
        string sourceName,
        string? fallbackGroup = null)
    {
        var group = !string.IsNullOrWhiteSpace(fallbackGroup)
            ? fallbackGroup.Trim()
            : meta.GenreList.FirstOrDefault() ?? "";

        var artwork = !string.IsNullOrWhiteSpace(meta.Logo)
            ? meta.Logo
            : !string.IsNullOrWhiteSpace(meta.Poster)
                ? ImageLoader.UpgradePoster(meta.Poster)
                : meta.Background;

        return new LiveChannelItem
        {
            Id = $"{sourceKey}|{meta.Type}|{meta.Id}",
            Name = string.IsNullOrWhiteSpace(meta.Name) ? meta.Id : meta.Name.Trim(),
            LogoUrl = artwork,
            Group = group,
            SourceName = sourceName,
            SourceKey = sourceKey,
            Description = meta.Description,
            IsM3u = false,
            Meta = meta,
        };
    }

    public override string ToString() =>
        HasChannelNumber ? $"{ChannelNumberText} · {Name}" : Name;
}
