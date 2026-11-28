namespace Pirsa.Models;

/// <summary>
/// Everything the player needs to open the right stream: the media type, the
/// Stremio video id (movie id, or series:id:season:episode), display labels,
/// and the artwork to show while sources load.
/// </summary>
public sealed record PlaybackRequest(
    string Type,
    string VideoId,
    string Title,
    string Subtitle,
    MetaItem Meta,
    string? EpisodeTitle = null,
    int Season = 0,
    int Episode = 0)
{
    /// <summary>
    /// True when the navigation itself is a play intent (Continue watching), so
    /// the player starts the remembered source even when the autoplay setting
    /// is off.
    /// </summary>
    public bool AutoPlay { get; init; }

    /// <summary>
    /// True when opened from the Live TV page (whether M3U, native tv/channel
    /// catalog, or a custom addon catalog manually included in Live TV).
    /// </summary>
    public bool IsLiveChannel { get; init; }

    /// <summary>
    /// Set for M3U channels so the player plays the stream URL directly without
    /// querying Stremio stream addons.
    /// </summary>
    public DirectStreamInfo? DirectStream { get; init; }

    /// <summary>
    /// Active channel list for Up/Down channel switching and the in-player
    /// Channels flyout.
    /// </summary>
    public IReadOnlyList<LiveChannelItem>? LiveChannels { get; init; }

    /// <summary>0-based index of the playing channel inside <see cref="LiveChannels"/>.</summary>
    public int LiveChannelIndex { get; init; } = -1;

    /// <summary>Heading shown in the in-player Channels selector (e.g. playlist or catalog name).</summary>
    public string? LiveListTitle { get; init; }

    public static PlaybackRequest ForLiveChannel(
        LiveChannelItem channel,
        IReadOnlyList<LiveChannelItem>? channelList = null,
        int index = -1,
        string? listTitle = null)
    {
        var meta = channel.Meta ?? new MetaItem
        {
            Id = channel.Id,
            Type = "tv",
            Name = channel.Name,
            Poster = channel.LogoUrl,
            Logo = channel.LogoUrl,
            Description = channel.Description,
            Genres = string.IsNullOrWhiteSpace(channel.Group) ? null : [channel.Group],
        };

        var type = string.IsNullOrWhiteSpace(meta.Type) ? "tv" : meta.Type;
        var videoId = string.IsNullOrWhiteSpace(meta.Id) ? channel.Id : meta.Id;

        return new PlaybackRequest(
            type,
            videoId,
            channel.Name,
            channel.PlayerSubtitle,
            meta)
        {
            AutoPlay = true,
            IsLiveChannel = true,
            DirectStream = channel.IsM3u && !string.IsNullOrWhiteSpace(channel.StreamUrl)
                ? new DirectStreamInfo(channel.StreamUrl, channel.Headers, channel.SourceName)
                : null,
            LiveChannels = channelList,
            LiveChannelIndex = index,
            LiveListTitle = string.IsNullOrWhiteSpace(listTitle) ? channel.SourceName : listTitle,
        };
    }

    public static PlaybackRequest ForMeta(MetaItem meta, MetaVideo? episode = null)
    {
        if (!string.IsNullOrWhiteSpace(meta.Type) &&
            (meta.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ||
             meta.Type.Equals("tv", StringComparison.OrdinalIgnoreCase)))
        {
            var selected = episode
                ?? meta.Videos?.FirstOrDefault(v => v.Season > 0 && v.EpisodeNumber > 0)
                ?? meta.Videos?.FirstOrDefault();

            if (selected is not null)
            {
                return ForEpisode(meta, selected);
            }
        }

        return new PlaybackRequest(
            string.IsNullOrWhiteSpace(meta.Type) ? "movie" : meta.Type,
            meta.Id,
            meta.Name,
            meta.HeroMetaLine,
            meta);
    }

    public static PlaybackRequest ForEpisode(MetaItem series, MetaVideo episode) =>
        new(
            string.IsNullOrWhiteSpace(series.Type) ? "series" : series.Type,
            $"{series.Id}:{episode.Season}:{episode.EpisodeNumber}",
            series.Name,
            $"S{episode.Season:00}E{episode.EpisodeNumber:00} · {episode.Title}",
            series,
            episode.Title,
            episode.Season,
            episode.EpisodeNumber);
}
