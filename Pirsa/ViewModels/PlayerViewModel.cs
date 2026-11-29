using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media.Imaging;
using Pirsa.Helpers;
using Pirsa.Models;
using Pirsa.Services;

namespace Pirsa.ViewModels;

/// <summary>
/// Discovers playable sources from the configured stream addons and keeps the
/// player's source picker in sync. Playback itself lives in the page (VLC).
/// </summary>
public partial class PlayerViewModel : ObservableObject
{
    private readonly AddonRegistry _registry;
    private readonly StreamDiscovery _streamDiscovery;
    private readonly WatchProgressStore _watchProgress;
    private readonly List<AddonStreamResult> _results = [];
    private readonly EventHandler _registryChangedHandler;
    private CancellationTokenSource? _loadCts;
    private Task _fillTask = Task.CompletedTask;
    private int _loadVersion;
    private IReadOnlyList<SourceTab> _sourceTabs = [];
    private List<LiveChannelItem> _allLiveChannels = [];
    private bool _suspendChannelFilter;

    private const int MaxSourceTabTitleLength = 22;
    private const string AllChannelGroupsLabel = "All categories";

    public PlayerViewModel(
        AddonRegistry registry,
        StreamDiscovery streamDiscovery,
        WatchProgressStore watchProgress)
    {
        _registry = registry;
        _streamDiscovery = streamDiscovery;
        _watchProgress = watchProgress;
        ErrorMessage = "";
        StatusText = "";
        SubtitleStatus = "";

        OffSubtitle = new SubtitleLanguageChoice(
            "Off",
            "",
            isOff: true,
            [],
            "No subtitles");
        SubtitleMenu.Add(OffSubtitle);

        // Reordering or disabling an addon re-ranks the open source list.
        _registryChangedHandler = (_, _) =>
        {
            if (Sources.Count > 0)
            {
                RebuildSources();
            }
        };
        _registry.Changed += _registryChangedHandler;
    }

    /// <summary>Stops listening to the shared addon list when the page goes away.</summary>
    public void Detach()
    {
        _registry.Changed -= _registryChangedHandler;
        _loadVersion++;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    public ObservableCollection<PlaybackSource> Sources { get; } = [];

    /// <summary>
    /// Picker tabs: "All" first, then one per addon that returned a source, in
    /// addon order. Replaced as a whole so the page rebuilds the bar once.
    /// </summary>
    public IReadOnlyList<SourceTab> SourceTabs => _sourceTabs;

    /// <summary>Rows for the selected tab.</summary>
    public ObservableCollection<PlaybackSource> VisibleSources { get; } = [];

    /// <summary>
    /// All + at least two addons. With one addon the "All" tab would just
    /// repeat it, so the picker hides the tab bar.
    /// </summary>
    public bool HasMultipleSourceTabs => _sourceTabs.Count > 2;

    /// <summary>Off + one entry per available language.</summary>
    public ObservableCollection<SubtitleLanguageChoice> SubtitleMenu { get; } = [];

    /// <summary>Seasons of the series currently playing, for the in-player list.</summary>
    public ObservableCollection<PlayerSeason> Seasons { get; } = [];

    /// <summary>Episodes of <see cref="SelectedSeason"/>.</summary>
    public ObservableCollection<PlayerEpisode> Episodes { get; } = [];

    /// <summary>Category/group options inside the in-player Channels flyout.</summary>
    public ObservableCollection<string> ChannelGroups { get; } = [];

    /// <summary>Filtered channels shown in the in-player Channels flyout.</summary>
    public ObservableCollection<LiveChannelItem> VisibleChannels { get; } = [];

    public IReadOnlyList<LiveChannelItem> AllLiveChannels => _allLiveChannels;

    public SubtitleLanguageChoice OffSubtitle { get; }

    [ObservableProperty]
    public partial PlaybackRequest? Request { get; set; }

    /// <summary>
    /// The source the user is on, or null before anything has been played. Also
    /// the one held across <see cref="RebuildSources"/> when late addon answers
    /// arrive under the picker.
    /// </summary>
    [ObservableProperty]
    public partial PlaybackSource? SelectedSource { get; set; }

    [ObservableProperty]
    public partial SourceTab? SelectedSourceTab { get; set; }

    partial void OnSelectedSourceTabChanged(SourceTab? value) => RefreshVisibleSources();

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingSubtitles { get; set; }

    [ObservableProperty]
    public partial string SubtitleStatus { get; set; }

    [ObservableProperty]
    public partial SubtitleVersionChoice? SelectedSubtitle { get; set; }

    /// <summary>
    /// The episode that follows the current one, when the player can find it.
    /// Drives the Up next card and episode auto-advance.
    /// </summary>
    [ObservableProperty]
    public partial MetaVideo? NextEpisode { get; set; }

    /// <summary>Season shown in the in-player episode list.</summary>
    [ObservableProperty]
    public partial PlayerSeason? SelectedSeason { get; set; }

    /// <summary>True once the series metadata exposed at least one season.</summary>
    [ObservableProperty]
    public partial bool CanBrowseEpisodes { get; set; }

    /// <summary>True when playing from a Live TV channel list with more than one channel.</summary>
    [ObservableProperty]
    public partial bool CanBrowseChannels { get; set; }

    /// <summary>Heading shown under "Channels" in the in-player channel picker.</summary>
    [ObservableProperty]
    public partial string ChannelListTitle { get; set; } = "";

    [ObservableProperty]
    public partial string? SelectedChannelGroup { get; set; }

    [ObservableProperty]
    public partial string ChannelFilterText { get; set; } = "";

    [ObservableProperty]
    public partial int CurrentLiveChannelIndex { get; set; } = -1;

    public bool IsLiveMode =>
        Request is { } request &&
        (request.IsLiveChannel ||
         (request.Episode == 0 &&
          (request.Type.Equals("tv", StringComparison.OrdinalIgnoreCase) ||
           request.Type.Equals("channel", StringComparison.OrdinalIgnoreCase))));

    public bool IsVodMode => !IsLiveMode;

    public bool IsDirectM3u => Request?.DirectStream is not null;

    public bool ShowSourcesButton => !IsDirectM3u;

    public bool HasChannelGroups => ChannelGroups.Count > 1;

    public LiveChannelItem? CurrentLiveChannel =>
        CurrentLiveChannelIndex >= 0 && CurrentLiveChannelIndex < _allLiveChannels.Count
            ? _allLiveChannels[CurrentLiveChannelIndex]
            : null;

    public string ChannelPositionBadge =>
        CanBrowseChannels && CurrentLiveChannelIndex >= 0
            ? $"{CurrentLiveChannelIndex + 1} / {_allLiveChannels.Count}"
            : "";

    public bool HasChannelPositionBadge => !string.IsNullOrWhiteSpace(ChannelPositionBadge);

    partial void OnSelectedChannelGroupChanged(string? value)
    {
        if (!_suspendChannelFilter)
        {
            RefreshVisibleChannels();
        }
    }

    partial void OnChannelFilterTextChanged(string value)
    {
        if (!_suspendChannelFilter)
        {
            RefreshVisibleChannels();
        }
    }

    partial void OnCurrentLiveChannelIndexChanged(int value)
    {
        OnPropertyChanged(nameof(CurrentLiveChannel));
        OnPropertyChanged(nameof(ChannelPositionBadge));
        OnPropertyChanged(nameof(HasChannelPositionBadge));
    }

    partial void OnCanBrowseChannelsChanged(bool value)
    {
        OnPropertyChanged(nameof(ChannelPositionBadge));
        OnPropertyChanged(nameof(HasChannelPositionBadge));
    }

    public bool HasNextEpisode => NextEpisode is not null;

    public string NextEpisodeTag => NextEpisode is null
        ? ""
        : $"S{NextEpisode.Season:00}E{NextEpisode.EpisodeNumber:00}";

    public string NextEpisodeLine => NextEpisode is null
        ? ""
        : $"{NextEpisodeTag} · {NextEpisode.Title}";

    public BitmapImage? NextEpisodeImage => NextEpisode?.ThumbnailImage;

    partial void OnNextEpisodeChanged(MetaVideo? value)
    {
        OnPropertyChanged(nameof(HasNextEpisode));
        OnPropertyChanged(nameof(NextEpisodeTag));
        OnPropertyChanged(nameof(NextEpisodeLine));
        OnPropertyChanged(nameof(NextEpisodeImage));
    }

    public bool HasSubtitles => SubtitleMenu.Count > 1;

    public string Title => Request?.Title ?? "";

    public string Subtitle => Request?.Subtitle ?? "";

    public BitmapImage? BackdropImage => Request?.Meta.BackgroundImage;

    public BitmapImage? PosterImage => Request?.Meta.PosterDetailImage;

    /// <summary>
    /// Artwork behind the startup / source-discovery overlay. The poster is the
    /// title's most recognisable art, so it leads; the backdrop is only a
    /// fallback for titles that have no poster.
    /// </summary>
    public BitmapImage? LoadingArtworkImage => PosterImage ?? BackdropImage;

    public BitmapImage? LogoImage => Request?.Meta.LogoImage;

    public bool HasLogo => Request?.Meta.HasLogo ?? false;

    public bool NoLogo => !HasLogo;

    // ------------------------------------------------------------- pause card

    private MetaItem? _displayMeta;

    /// <summary>
    /// The metadata behind the details card. Continue watching and catalog
    /// entries carry a stub (name, poster, type only), so the player resolves
    /// the full meta from a metadata addon and calls this; until then the
    /// request's own meta is used.
    /// </summary>
    private MetaItem? DisplayMeta => _displayMeta ?? Request?.Meta;

    public void SetDisplayMeta(MetaItem? meta)
    {
        _displayMeta = meta;
        RaiseInfoChanged();
    }

    private void RaiseInfoChanged()
    {
        _infoPlot = null;
        OnPropertyChanged(nameof(InfoTitle));
        OnPropertyChanged(nameof(InfoTypeLabel));
        OnPropertyChanged(nameof(InfoMetaLine));
        OnPropertyChanged(nameof(HasInfoMetaLine));
        OnPropertyChanged(nameof(InfoRatingText));
        OnPropertyChanged(nameof(HasInfoRating));
        OnPropertyChanged(nameof(InfoEpisodeLine));
        OnPropertyChanged(nameof(HasInfoEpisodeLine));
        OnPropertyChanged(nameof(InfoPlot));
        OnPropertyChanged(nameof(HasInfoPlot));
    }

    /// <summary>
    /// Metadata for the card that fades in when playback pauses. A series shows
    /// the episode's own synopsis; a movie shows its plot.
    /// </summary>
    public string InfoTitle => DisplayMeta?.Name ?? Title;

    public string InfoTypeLabel => DisplayMeta?.TypeLabel ?? "";

    public string InfoMetaLine => DisplayMeta?.HeroMetaLine ?? "";

    public bool HasInfoMetaLine => !string.IsNullOrWhiteSpace(InfoMetaLine);

    public string InfoRatingText => DisplayMeta?.RatingText ?? "";

    public bool HasInfoRating => DisplayMeta?.HasRating == true;

    /// <summary>"S01E02 · Episode title" for an episode, empty for a movie.</summary>
    public string InfoEpisodeLine =>
        string.IsNullOrWhiteSpace(Request?.EpisodeTitle) ? "" : Subtitle;

    public bool HasInfoEpisodeLine => !string.IsNullOrWhiteSpace(InfoEpisodeLine);

    public string InfoPlot => _infoPlot ??= BuildInfoPlot();

    public bool HasInfoPlot => !string.IsNullOrWhiteSpace(InfoPlot);

    private string? _infoPlot;

    private string BuildInfoPlot()
    {
        if (Request is not { } request)
        {
            return "";
        }

        if (request.Season > 0 && request.Episode > 0)
        {
            var episode = DisplayMeta?.Videos?.FirstOrDefault(video =>
                video.Season == request.Season && video.EpisodeNumber == request.Episode);

            if (episode is not null && !string.IsNullOrWhiteSpace(episode.DescriptionText))
            {
                return episode.DescriptionText.Trim();
            }
        }

        return DisplayMeta?.Description?.Trim() ?? "";
    }

    public int SourceCount => Sources.Count;

    public bool HasSources => Sources.Count > 0;

    public string SourcesLabel => SourceCount switch
    {
        0 => "Sources",
        1 => "1 source",
        _ => $"{SourceCount} sources",
    };

    /// <summary>
    /// The transport-bar source button: the quality actually playing, like a
    /// resolution picker in a web player, and a plain label before that.
    /// </summary>
    public string SourceButtonLabel => SelectedSource is { QualityLabel: var quality }
        && !string.Equals(quality, "Unknown", StringComparison.Ordinal)
            ? quality
            : "Sources";

    /// <summary>The picker heading: a choice to make, or the list to switch from.</summary>
    public string SourceFlyoutTitle => SelectedSource is null ? "Choose a source" : "Source";

    /// <summary>The picker subheading: how many streams, and from how many addons.</summary>
    public string SourceFlyoutDetail
    {
        get
        {
            if (SourceCount == 0)
            {
                return IsDiscovering ? "Finding sources…" : "No sources";
            }

            // A tab narrows the list, so say how much of the total it is.
            if (SelectedSourceTab is { Key: not null } tab)
            {
                return $"{tab.Count} of {SourceCount} streams";
            }

            var streams = SourceCount == 1 ? "1 stream" : $"{SourceCount} streams";
            var addons = Sources
                .Select(source => source.AddonName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            return addons > 1 ? $"{streams} · {addons} addons" : streams;
        }
    }

    partial void OnSelectedSourceChanged(PlaybackSource? value)
    {
        OnPropertyChanged(nameof(SourceButtonLabel));
        OnPropertyChanged(nameof(SourceFlyoutTitle));
    }

    /// <summary>
    /// True while addons are still answering for the current request.
    /// </summary>
    public bool IsDiscovering => !_fillTask.IsCompleted;

    /// <summary>
    /// Loads streams from the enabled addons in priority order and returns as
    /// soon as the first playable source arrives. The remaining addons keep
    /// filling the picker in the background, so one slow addon never delays
    /// playback.
    /// </summary>
    public async Task<bool> LoadAsync(PlaybackRequest request, CancellationToken cancellationToken = default)
    {
        Request = request;
        SelectedSource = null;
        Sources.Clear();
        ClearSourceTabs();
        _results.Clear();
        HasError = false;
        ErrorMessage = "";
        StatusText = "Finding sources…";
        IsLoading = true;
        RaiseSourceInfo();

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _loadCts.Token;
        var version = ++_loadVersion;

        try
        {
            await _registry.EnsureLoadedAsync(token);

            if (_registry.EnabledEntries.Count == 0)
            {
                HasError = true;
                ErrorMessage = "No addons are enabled. Turn one on in Settings → Addons.";
                StatusText = "No sources";
                IsLoading = false;
                return false;
            }

            // The details page warms this pass, so results are often already
            // waiting when Play is pressed.
            var session = _streamDiscovery.Start(request);
            var firstSource = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            _fillTask = FillAsync(session, firstSource, version, token);
            return await firstSource.Task.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            if (version == _loadVersion)
            {
                HasError = true;
                ErrorMessage = $"Couldn't find a source. {exception.Message}";
                StatusText = "No sources";
                IsLoading = false;
            }

            return false;
        }
    }

    /// <summary>Waits until every addon has answered for the current request.</summary>
    public Task WaitForSourcesAsync(CancellationToken cancellationToken = default) =>
        _fillTask.WaitAsync(cancellationToken);

    /// <summary>
    /// Seeds the player with a single direct M3U stream URL, skipping addon
    /// stream discovery completely.
    /// </summary>
    public PlaybackSource SetDirectSource(PlaybackRequest request, DirectStreamInfo direct)
    {
        _loadVersion++;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _fillTask = Task.CompletedTask;

        Request = request;
        _results.Clear();
        Sources.Clear();
        ClearSourceTabs();
        HasError = false;
        ErrorMessage = "";
        StatusText = "";
        IsLoading = false;

        var isHls = false;
        var format = "Live";
        if (Uri.TryCreate(direct.Url, UriKind.Absolute, out var uri))
        {
            var ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToUpperInvariant();
            isHls = ext is "M3U8" or "M3U";
            format = ext switch
            {
                "M3U8" or "M3U" => "HLS",
                "MPD" => "DASH",
                "TS" => "MPEG-TS",
                _ => "Live",
            };
        }

        var source = new PlaybackSource
        {
            Url = direct.Url,
            AddonName = string.IsNullOrWhiteSpace(direct.SourceName) ? "M3U" : direct.SourceName,
            QualityLabel = "Live",
            ProviderLine = request.Title,
            FormatLabel = format,
            IsHls = isHls,
            Headers = direct.Headers,
            IsCurrent = true,
        };

        Sources.Add(source);
        SelectedSource = source;
        RaiseSourceInfo();
        return source;
    }

    // --------------------------------------------------------- live channels

    /// <summary>Populates the in-player channel list for Up/Down zapping and the Channels flyout.</summary>
    public void SetLiveChannels(
        IReadOnlyList<LiveChannelItem>? channels,
        int currentIndex,
        string? title)
    {
        _allLiveChannels = channels is { Count: > 0 }
            ? channels.Select((item, idx) => item.WithPresentation(idx + 1, item.ShowSourceInSubtitle)).ToList()
            : [];

        CanBrowseChannels = _allLiveChannels.Count > 1;
        ChannelListTitle = string.IsNullOrWhiteSpace(title)
            ? (_allLiveChannels.Count > 0 ? $"{_allLiveChannels.Count} channels" : "")
            : $"{title} · {_allLiveChannels.Count} channels";

        _suspendChannelFilter = true;
        try
        {
            ChannelFilterText = "";
            ChannelGroups.Clear();

            var groups = _allLiveChannels
                .Select(c => c.Group.Trim())
                .Where(g => g.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            if (groups.Count > 1)
            {
                ChannelGroups.Add(AllChannelGroupsLabel);
                foreach (var group in groups)
                {
                    ChannelGroups.Add(group);
                }

                SelectedChannelGroup = AllChannelGroupsLabel;
            }
            else
            {
                SelectedChannelGroup = null;
            }
        }
        finally
        {
            _suspendChannelFilter = false;
        }

        OnPropertyChanged(nameof(HasChannelGroups));
        MarkCurrentChannel(currentIndex);
        RefreshVisibleChannels();
    }

    public void MarkCurrentChannel(int index)
    {
        CurrentLiveChannelIndex = index >= 0 && index < _allLiveChannels.Count ? index : -1;
        for (var i = 0; i < _allLiveChannels.Count; i++)
        {
            _allLiveChannels[i].IsCurrent = i == CurrentLiveChannelIndex;
        }
    }

    public void ClearLiveChannels()
    {
        _allLiveChannels = [];
        _suspendChannelFilter = true;
        try
        {
            ChannelGroups.Clear();
            VisibleChannels.Clear();
            SelectedChannelGroup = null;
            ChannelFilterText = "";
        }
        finally
        {
            _suspendChannelFilter = false;
        }

        ChannelListTitle = "";
        CanBrowseChannels = false;
        CurrentLiveChannelIndex = -1;
        OnPropertyChanged(nameof(HasChannelGroups));
    }

    public int IndexOfLiveChannel(LiveChannelItem channel)
    {
        var idx = _allLiveChannels.IndexOf(channel);
        if (idx >= 0)
        {
            return idx;
        }

        return _allLiveChannels.FindIndex(item =>
            item.Id.Equals(channel.Id, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshVisibleChannels()
    {
        var query = ChannelFilterText.Trim();
        var group = SelectedChannelGroup;
        var filterGroup = !string.IsNullOrWhiteSpace(group) &&
                          !group.Equals(AllChannelGroupsLabel, StringComparison.OrdinalIgnoreCase);

        VisibleChannels.Clear();
        foreach (var channel in _allLiveChannels)
        {
            if (filterGroup && !channel.Group.Equals(group, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (query.Length > 0 &&
                !channel.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !channel.Group.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !channel.SourceName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !channel.ChannelNumberText.Equals(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            VisibleChannels.Add(channel);
        }
    }

    // -------------------------------------------------------------- episodes

    /// <summary>
    /// Builds the in-player season and episode list from full series metadata.
    /// A Continue watching request carries only a stub meta, so the player
    /// resolves the series first and hands the result here.
    /// </summary>
    public async Task SetSeriesAsync(
        MetaItem series,
        PlaybackRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _watchProgress.EnsureLoadedAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            // The list still works without local watch markers.
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        BuildEpisodes(series, request);
    }

    /// <summary>Highlights the episode currently playing in every season list.</summary>
    public void MarkCurrentEpisode(int season, int episode)
    {
        foreach (var item in Seasons.SelectMany(entry => entry.Episodes))
        {
            item.IsCurrent = item.Season == season && item.EpisodeNumber == episode;
        }
    }

    /// <summary>Drops the episode list when playback is not a series episode.</summary>
    public void ClearSeries()
    {
        SelectedSeason = null;
        Seasons.Clear();
        Episodes.Clear();
        CanBrowseEpisodes = false;
    }

    private void BuildEpisodes(MetaItem series, PlaybackRequest request)
    {
        var entries = _watchProgress.GetEpisodeEntries(series.Id);

        var groups = series.Videos?
            .Where(video => video.EpisodeNumber > 0)
            .GroupBy(video => video.Season)
            .OrderBy(group => group.Key == 0 ? int.MaxValue : group.Key)
            .ThenBy(group => group.Key)
            .Select(group => new PlayerSeason(
                group.Key,
                group.OrderBy(video => video.EpisodeNumber)
                    .Select(video => new PlayerEpisode(
                        video,
                        entries.TryGetValue(
                            WatchProgressStore.EpisodeKey(video.Season, video.EpisodeNumber),
                            out var entry) ? entry : null))
                    .ToList()))
            .ToList() ?? [];

        SelectedSeason = null;
        Episodes.Clear();
        Seasons.Clear();

        foreach (var season in groups)
        {
            Seasons.Add(season);
        }

        CanBrowseEpisodes = Seasons.Count > 0;

        SelectedSeason = Seasons.FirstOrDefault(season => season.Number == request.Season)
            ?? Seasons.FirstOrDefault();

        MarkCurrentEpisode(request.Season, request.Episode);
    }

    private async Task FillAsync(
        StreamLoadSession session,
        TaskCompletionSource<bool> firstSource,
        int version,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var subscription = session.Subscribe();

            await foreach (var result in subscription.WithCancellation(cancellationToken))
            {
                if (version != _loadVersion)
                {
                    return;
                }

                ApplyResult(result);

                if (Sources.Count > 0)
                {
                    firstSource.TrySetResult(true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // A new request replaced this one; its own fill loop owns the UI.
        }
        catch (Exception exception)
        {
            if (version == _loadVersion)
            {
                HasError = true;
                ErrorMessage = $"Couldn't find a source. {exception.Message}";
            }
        }
        finally
        {
            if (version != _loadVersion)
            {
                firstSource.TrySetResult(false);
            }
            else
            {
                IsLoading = false;

                if (Sources.Count == 0)
                {
                    var failure = _results
                        .Where(result => !string.IsNullOrWhiteSpace(result.Error))
                        .Select(result => $"{result.AddonName}: {result.Error}")
                        .FirstOrDefault();

                    HasError = true;
                    ErrorMessage = failure is null
                        ? "No playable sources were returned for this title."
                        : $"Couldn't get sources. {failure}";
                    StatusText = "No sources";
                }
                else
                {
                    HasError = false;
                    ErrorMessage = "";
                    StatusText = SourcesLabel;
                }

                RaiseSourceInfo();
                firstSource.TrySetResult(Sources.Count > 0);
            }
        }
    }

    /// <summary>
    /// Merges one addon's answer into the picker: duplicate URLs keep the
    /// highest-priority addon's entry, and groups follow the user's addon order.
    /// </summary>
    private void ApplyResult(AddonStreamResult result)
    {
        _results.Add(result);
        RebuildSources();
    }

    private void RebuildSources()
    {
        var existing = Sources.ToDictionary(
            source => source.Url,
            StringComparer.OrdinalIgnoreCase);
        var winners = new Dictionary<string, PlaybackSource>(StringComparer.OrdinalIgnoreCase);

        foreach (var result in _results)
        {
            // A disabled or removed addon stops contributing immediately.
            if (_registry.GetEntry(result.ManifestUrl) is not { IsEnabled: true })
            {
                continue;
            }

            foreach (var stream in result.Streams)
            {
                var candidate = PlaybackSource.From(result.AddonName, result.ManifestUrl, stream);
                if (candidate is null)
                {
                    continue;
                }

                if (winners.TryGetValue(candidate.Url, out var current) &&
                    !IsBetter(candidate, current))
                {
                    continue;
                }

                if (existing.TryGetValue(candidate.Url, out var previous) &&
                    SameStream(previous, candidate))
                {
                    winners[candidate.Url] = previous;
                    continue;
                }

                // Keep the playing indicator when another addon takes the URL.
                if (existing.TryGetValue(candidate.Url, out var old))
                {
                    candidate.IsCurrent = old.IsCurrent;
                }

                winners[candidate.Url] = candidate;
            }
        }

        var ordered = winners.Values
            .OrderBy(source => _registry.GetRank(source.AddonUrl))
            .ThenByDescending(source => source.Score)
            .ThenBy(source => source.Size ?? long.MaxValue)
            .ToList();

        if (!Sources.SequenceEqual(ordered))
        {
            var selected = SelectedSource;
            Sources.Clear();
            foreach (var source in ordered)
            {
                Sources.Add(source);
            }

            // Nothing is playing yet on a fresh list; the picker stays on
            // "Choose a source" until the user (or autoplay) picks one.
            SelectedSource = selected is not null && ordered.Contains(selected)
                ? selected
                : null;

            RebuildSourceTabs(ordered);
        }

        RaiseSourceInfo();
    }

    /// <summary>
    /// Splits the ranked list into "All" plus one tab per addon, keeping the
    /// tab the user is looking at when a rebuild leaves it in place.
    /// </summary>
    private void RebuildSourceTabs(IReadOnlyList<PlaybackSource> ordered)
    {
        var selectedKey = SelectedSourceTab?.Key;

        var tabs = new List<SourceTab>
        {
            new() { Key = null, Title = "All", Sources = ordered },
        };

        tabs.AddRange(ordered
            .GroupBy(
                source => source.AddonUrl ?? source.AddonName,
                StringComparer.OrdinalIgnoreCase)
            .Select(group => new SourceTab
            {
                Key = group.Key,
                Title = TabTitleFor(group.First().AddonName),
                Sources = group.ToList(),
            }));

        _sourceTabs = tabs;
        OnPropertyChanged(nameof(SourceTabs));
        OnPropertyChanged(nameof(HasMultipleSourceTabs));

        SelectedSourceTab = tabs.FirstOrDefault(tab =>
            string.Equals(tab.Key, selectedKey, StringComparison.OrdinalIgnoreCase)) ?? tabs[0];
    }

    private void ClearSourceTabs()
    {
        _sourceTabs = [];
        SelectedSourceTab = null;
        OnPropertyChanged(nameof(SourceTabs));
        OnPropertyChanged(nameof(HasMultipleSourceTabs));
    }

    private void RefreshVisibleSources()
    {
        VisibleSources.Clear();

        if (SelectedSourceTab is { } tab)
        {
            foreach (var source in tab.Sources)
            {
                VisibleSources.Add(source);
            }
        }

        OnPropertyChanged(nameof(SourceFlyoutDetail));
    }

    /// <summary>Long addon names would make the tab bar scroll for no reason.</summary>
    private static string TabTitleFor(string addonName)
    {
        var name = addonName.Trim();
        return name.Length > MaxSourceTabTitleLength
            ? string.Concat(name.AsSpan(0, MaxSourceTabTitleLength - 1), "…")
            : name;
    }

    private bool IsBetter(PlaybackSource candidate, PlaybackSource existing)
    {
        var candidateRank = _registry.GetRank(candidate.AddonUrl);
        var existingRank = _registry.GetRank(existing.AddonUrl);

        if (candidateRank != existingRank)
        {
            return candidateRank < existingRank;
        }

        if (candidate.Score != existing.Score)
        {
            return candidate.Score > existing.Score;
        }

        return (candidate.Size ?? long.MaxValue) < (existing.Size ?? long.MaxValue);
    }

    private static bool SameStream(PlaybackSource left, PlaybackSource right) =>
        string.Equals(left.AddonUrl, right.AddonUrl, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.AddonName, right.AddonName, StringComparison.Ordinal) &&
        left.Score == right.Score &&
        left.QualityLabel == right.QualityLabel;

    /// <summary>
    /// Queries every configured addon for subtitle tracks and groups them by
    /// language while keeping every version. The picker shows languages first,
    /// then the individual release/file versions for the chosen language.
    /// The preferred language is pinned above the rest; every other language
    /// stays available alphabetically, because the picker is where a title
    /// gets overridden, not where the preference is set.
    /// </summary>
    public async Task LoadSubtitlesAsync(
        PlaybackRequest request,
        CancellationToken cancellationToken = default,
        string? preferredLanguage = null)
    {
        IsLoadingSubtitles = true;
        SubtitleStatus = "Loading subtitles…";
        OnPropertyChanged(nameof(HasSubtitles));

        try
        {
            await _registry.EnsureLoadedAsync(cancellationToken);

            var found = new List<(SubtitleItem Item, string AddonName)>();

            foreach (var entry in _registry.EnabledEntries)
            {
                try
                {
                    var tracks = await entry.Client.GetSubtitlesAsync(
                        request.Type,
                        request.VideoId,
                        cancellationToken);

                    foreach (var track in tracks.Where(track => track.HasUrl))
                    {
                        found.Add((track, entry.Name));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // One subtitle addon failing must not hide the others.
                }
            }

            var preferredCode = SubtitleLanguages.CanonicalCode(preferredLanguage);
            var languages = found
                .GroupBy(item => NormalizeLanguage(item.Item.Lang))
                .Select(group =>
                {
                    var name = SubtitleLanguages.DisplayName(group.Key);
                    var versions = group
                        .Select((entry, index) => SubtitleVersionChoice.Create(
                            name,
                            group.Key,
                            entry.Item,
                            entry.AddonName,
                            index + 1))
                        .ToList();

                    var detail = versions.Count == 1
                        ? $"1 version · {versions[0].AddonName}"
                        : $"{versions.Count} versions · {versions[0].AddonName}";

                    var isPreferred = preferredCode.Length > 0 &&
                                      SubtitleLanguages.SameLanguage(group.Key, preferredCode);

                    return new SubtitleLanguageChoice(
                        name,
                        group.Key,
                        isOff: false,
                        versions,
                        isPreferred ? $"Preferred · {detail}" : detail,
                        isPreferred: isPreferred);
                })
                .OrderByDescending(language => language.IsPreferred)
                .ThenBy(language => language.LanguageName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            // Embedded tracks belong to the stream, not to the addon query, so
            // they survive the language list being rebuilt.
            var embedded = SubtitleMenu.Where(language => language.IsEmbedded).ToList();
            var pinned = languages.FirstOrDefault(language => language.IsPreferred);

            SubtitleMenu.Clear();
            SubtitleMenu.Add(OffSubtitle);

            if (pinned is not null)
            {
                SubtitleMenu.Add(pinned);
            }

            foreach (var language in embedded)
            {
                SubtitleMenu.Add(language);
            }

            foreach (var language in languages)
            {
                if (!ReferenceEquals(language, pinned))
                {
                    SubtitleMenu.Add(language);
                }
            }

            SelectedSubtitle = null;
            OnPropertyChanged(nameof(HasSubtitles));
            SubtitleStatus = HasSubtitles ? "" : "No subtitles found";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
            SubtitleStatus = "Couldn't load subtitles";
        }
        finally
        {
            IsLoadingSubtitles = false;
        }
    }

    public void SelectSubtitle(SubtitleVersionChoice? version)
    {
        SelectedSubtitle = version;
    }

    /// <summary>
    /// Replaces the subtitle tracks embedded in the current stream with the
    /// ones the playback engine just parsed. They sit under Off and under the
    /// preferred language, before the rest of the addon languages, because they
    /// need no download and are usually the best match for the picture.
    /// </summary>
    public void SetEmbeddedSubtitles(IReadOnlyList<SubtitleLanguageChoice> tracks)
    {
        for (var i = SubtitleMenu.Count - 1; i >= 0; i--)
        {
            if (SubtitleMenu[i].IsEmbedded)
            {
                SubtitleMenu.RemoveAt(i);
            }
        }

        var index = SubtitleMenu.Count > 1 && SubtitleMenu[1].IsPreferred ? 2 : 1;
        foreach (var track in tracks)
        {
            SubtitleMenu.Insert(index++, track);
        }

        // "No subtitles found" only refers to the addon query, and an embedded
        // track makes the panel useful again.
        if (tracks.Count > 0 && SubtitleStatus == "No subtitles found")
        {
            SubtitleStatus = "";
        }

        OnPropertyChanged(nameof(HasSubtitles));
    }

    /// <summary>
    /// The best track for a preferred language, when this title has one. Used
    /// to turn subtitles on automatically for the configured language.
    /// </summary>
    public SubtitleVersionChoice? FindSubtitleForLanguage(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return null;
        }

        return SubtitleMenu
            .FirstOrDefault(language =>
                !language.IsOff &&
                SubtitleLanguages.SameLanguage(language.LanguageCode, languageCode))
            ?.Versions.FirstOrDefault();
    }

    private static string NormalizeLanguage(string? lang) =>
        string.IsNullOrWhiteSpace(lang) ? "unknown" : lang.Trim().ToLowerInvariant();

    private void RaiseSourceInfo()
    {
        OnPropertyChanged(nameof(SourceCount));
        OnPropertyChanged(nameof(HasSources));
        OnPropertyChanged(nameof(SourcesLabel));
        OnPropertyChanged(nameof(SourceFlyoutDetail));
    }

    partial void OnRequestChanged(PlaybackRequest? value)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(BackdropImage));
        OnPropertyChanged(nameof(PosterImage));
        OnPropertyChanged(nameof(LoadingArtworkImage));
        OnPropertyChanged(nameof(LogoImage));
        OnPropertyChanged(nameof(HasLogo));
        OnPropertyChanged(nameof(NoLogo));
        OnPropertyChanged(nameof(IsLiveMode));
        OnPropertyChanged(nameof(IsVodMode));
        OnPropertyChanged(nameof(IsDirectM3u));
        OnPropertyChanged(nameof(ShowSourcesButton));
        _displayMeta = null;
        RaiseInfoChanged();
    }

    partial void OnSelectedSeasonChanged(PlayerSeason? value)
    {
        Episodes.Clear();

        if (value is not null)
        {
            foreach (var episode in value.Episodes)
            {
                Episodes.Add(episode);
            }
        }
    }
}

/// <summary>
/// One row in the first subtitle step: Off or a language with all of its
/// available versions.
/// </summary>
public sealed class SubtitleLanguageChoice : ObservableObject
{
    public SubtitleLanguageChoice(
        string languageName,
        string languageCode,
        bool isOff,
        IReadOnlyList<SubtitleVersionChoice> versions,
        string detail,
        long embeddedTrackId = -1,
        bool isPreferred = false)
    {
        LanguageName = languageName;
        LanguageCode = languageCode;
        IsOff = isOff;
        Versions = versions;
        Detail = detail;
        EmbeddedTrackId = embeddedTrackId;
        IsPreferred = isPreferred;
    }

    public string LanguageName { get; }

    public string LanguageCode { get; }

    public bool IsOff { get; }

    /// <summary>
    /// The language configured in Settings → Playback. It is pinned at the top
    /// of the picker and labelled in <see cref="Detail"/>.
    /// </summary>
    public bool IsPreferred { get; }

    /// <summary>Playback engine track id when this row is embedded in the video itself.</summary>
    public long EmbeddedTrackId { get; }

    public bool IsEmbedded => EmbeddedTrackId >= 0;

    public IReadOnlyList<SubtitleVersionChoice> Versions { get; }

    public string Detail { get; }

    public int Count => Versions.Count;

    public bool HasVersions => Versions.Count > 1;

    public override string ToString() => LanguageName;
}

/// <summary>
/// One selectable subtitle file for a language. Release group, file name,
/// frame rate and encoding help identify the version that matches the video.
/// </summary>
public sealed class SubtitleVersionChoice : ObservableObject
{
    public required string LanguageName { get; init; }

    public required string LanguageCode { get; init; }

    public required string Url { get; init; }

    public required string AddonName { get; init; }

    public required string Label { get; init; }

    public required string Detail { get; init; }

    public string? FileName { get; init; }

    public string? ReleaseGroup { get; init; }

    public double? Fps { get; init; }

    public override string ToString() => Label;

    public static SubtitleVersionChoice Create(
        string languageName,
        string languageCode,
        SubtitleItem item,
        string addonName,
        int ordinal)
    {
        var fileName = string.IsNullOrWhiteSpace(item.FileName)
            ? null
            : Path.GetFileName(item.FileName);
        var fileBase = fileName is null ? null : Path.GetFileNameWithoutExtension(fileName);
        var group = string.IsNullOrWhiteSpace(item.ReleaseGroup) ? null : item.ReleaseGroup.Trim();

        var label = group
            ?? (string.IsNullOrWhiteSpace(item.Name) ? null : item.Name.Trim())
            ?? fileBase
            ?? $"Version {ordinal}";

        var detail = new List<string>();
        if (fileName is not null &&
            !fileName.Equals(label, StringComparison.OrdinalIgnoreCase))
        {
            detail.Add(fileName);
        }

        detail.Add(addonName);

        if (item.FpsMilli is > 0)
        {
            detail.Add($"{item.FpsMilli.Value / 1000.0:0.###} fps");
        }

        if (!string.IsNullOrWhiteSpace(item.Encoding))
        {
            detail.Add(item.Encoding.Trim());
        }

        return new SubtitleVersionChoice
        {
            LanguageName = languageName,
            LanguageCode = languageCode,
            Url = item.Url!,
            AddonName = addonName,
            Label = label,
            Detail = string.Join(" · ", detail),
            FileName = fileName,
            ReleaseGroup = group,
            Fps = item.FpsMilli is > 0 ? item.FpsMilli.Value / 1000.0 : null,
        };
    }
}

/// <summary>
/// One tab in the source picker. A null <see cref="Key"/> is the "All" tab,
/// otherwise the key is the manifest URL (or name) of the addon.
/// </summary>
public sealed class SourceTab
{
    public string? Key { get; init; }

    public required string Title { get; init; }

    public required IReadOnlyList<PlaybackSource> Sources { get; init; }

    public int Count => Sources.Count;

    public override string ToString() => Title;
}

/// <summary>A season group in the in-player episode list.</summary>
public sealed class PlayerSeason(int number, IReadOnlyList<PlayerEpisode> episodes)
{
    public int Number { get; } = number;

    public string Label { get; } = number == 0 ? "Specials" : $"Season {number}";

    public IReadOnlyList<PlayerEpisode> Episodes { get; } = episodes;

    public string DisplayLabel => Label;

    public override string ToString() => Label;
}

/// <summary>
/// One episode row in the player: the addon's episode plus the local watch
/// state and the "now playing" marker.
/// </summary>
public sealed class PlayerEpisode : ObservableObject
{
    private bool _isCurrent;

    public PlayerEpisode(MetaVideo video, WatchProgressEntry? entry)
    {
        Video = video;
        IsWatched = entry?.IsWatched == true;
        WatchProgress = entry is null
            ? 0
            : entry.Completed
                ? 1
                : entry.ProgressFraction;
    }

    public MetaVideo Video { get; }

    public int Season => Video.Season;

    public int EpisodeNumber => Video.EpisodeNumber;

    public string EpisodeTag => Season > 0
        ? $"S{Season:00}E{EpisodeNumber:00}"
        : $"E{EpisodeNumber:00}";

    public string Title => Video.Title;

    public string DescriptionText => Video.DescriptionText;

    public BitmapImage? ThumbnailImage => Video.ThumbnailImage;

    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }

    public bool IsWatched { get; }

    public double WatchProgress { get; }

    public bool HasWatchProgress => WatchProgress is > 0 and < 1 && !IsWatched;

    public override string ToString() => $"{EpisodeTag} {Title}";
}

/// <summary>
/// A source the user can play, with normalized quality/provider metadata.
/// </summary>
public sealed partial class PlaybackSource : ObservableObject
{
    [GeneratedRegex(@"\b(4k|uhd|2160p)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UhdPattern();

    [GeneratedRegex(@"(?<![0-9])[0-9]{3,4}p\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeightPattern();

    public required string Url { get; init; }

    public required string AddonName { get; init; }

    /// <summary>Manifest URL of the addon that returned this source.</summary>
    public string? AddonUrl { get; init; }

    private bool _isCurrent;

    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }

    public string QualityLabel { get; init; } = "Auto";

    public string ProviderLine { get; init; } = "";

    public string DetailsLine { get; init; } = "";

    public string SizeLabel { get; init; } = "";

    public string FormatLabel { get; init; } = "";

    public long? Size { get; init; }

    public bool IsHls { get; init; }

    public int Score { get; init; }

    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public string Title => string.IsNullOrWhiteSpace(ProviderLine)
        ? $"{QualityLabel} · {AddonName}"
        : $"{QualityLabel} · {ProviderLine}";

    public string SubtitleLine
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(SizeLabel)) parts.Add(SizeLabel);
            if (!string.IsNullOrWhiteSpace(FormatLabel)) parts.Add(FormatLabel);
            if (!string.IsNullOrWhiteSpace(AddonName)) parts.Add(AddonName);
            return string.Join(" · ", parts);
        }
    }

    public bool HasDetails => !string.IsNullOrWhiteSpace(DetailsLine);

    /// <summary>
    /// Picker row headline. The quality has its own badge, so the headline is
    /// the release/provider the addon reported, or just the addon name.
    /// </summary>
    public string PrimaryLine => string.IsNullOrWhiteSpace(ProviderLine) ? AddonName : ProviderLine;

    public static PlaybackSource? From(string addonName, string? addonUrl, StreamItem stream)
    {
        var url = stream.Url;
        if (!TryGetHttpUrlExtension(url, out var extension))
        {
            return null;
        }

        var filename = stream.BehaviorHints?.Filename;
        var height = ParseHeight(stream.Name, stream.Description, filename);

        // Some addons omit resolution text but include it in the URL path.
        if (height == 0)
        {
            height = ParseHeight(url!);
        }

        var quality = height switch
        {
            >= 2000 => "4K",
            > 0 => $"{height}p",
            _ => "Unknown",
        };

        var isHls = extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase);

        var score = height switch
        {
            1080 => 500,
            720 => 400,
            2160 => 360,
            480 => 200,
            360 => 150,
            _ => 100,
        };

        if (isHls) score += 40;

        ParseDescription(stream.Description, addonName, out var provider, out var details);

        string formatLabel;
        if (isHls)
        {
            formatLabel = "HLS";
        }
        else if (extension.Equals(".mpd", StringComparison.OrdinalIgnoreCase))
        {
            formatLabel = "DASH";
        }
        else if (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            formatLabel = "MP4";
        }
        else if (extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase))
        {
            formatLabel = "MKV";
        }
        else
        {
            formatLabel = "Stream";
        }

        return new PlaybackSource
        {
            Url = stream.Url!,
            AddonName = addonName,
            AddonUrl = addonUrl,
            QualityLabel = quality,
            ProviderLine = provider,
            DetailsLine = details,
            SizeLabel = FormatSize(stream.BehaviorHints?.VideoSize),
            FormatLabel = formatLabel,
            Size = stream.BehaviorHints?.VideoSize,
            IsHls = isHls,
            Score = score,
            Headers = stream.BehaviorHints?.ProxyHeaders?.Request,
        };
    }

    private static void ParseDescription(
        string? description,
        string addonName,
        out string provider,
        out string details)
    {
        if (string.IsNullOrEmpty(description))
        {
            provider = addonName.Length > 70 ? string.Concat(addonName.AsSpan(0, 67), "…") : addonName;
            details = "";
            return;
        }

        var span = description.AsSpan();
        var lineCount = 0;
        ReadOnlySpan<char> providerSpan = default;
        ReadOnlySpan<char> detail1 = default;
        ReadOnlySpan<char> detail2 = default;

        foreach (var range in span.Split('\n'))
        {
            var line = span[range].Trim().TrimStart('»').Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (lineCount >= 1 && providerSpan.Length == 0)
            {
                var lastPipe = line.LastIndexOf('|');
                var candidate = (lastPipe >= 0 ? line.Slice(lastPipe + 1) : line).Trim();
                if (candidate.Length > 0)
                {
                    providerSpan = candidate;
                }
            }

            if (lineCount == 2)
            {
                detail1 = line;
            }
            else if (lineCount == 3)
            {
                detail2 = line;
            }

            lineCount++;
            if (lineCount >= 4 && providerSpan.Length > 0)
            {
                break;
            }
        }

        if (providerSpan.Length == 0)
        {
            providerSpan = addonName.AsSpan();
        }

        provider = providerSpan.Length > 70
            ? string.Concat(providerSpan.Slice(0, 67), "…")
            : providerSpan.ToString();

        details = detail1.Length == 0
            ? ""
            : detail2.Length == 0
                ? detail1.ToString()
                : string.Concat(detail1, " · ", detail2);
    }

    private static int ParseHeight(string? first, string? second, string? third)
    {
        if ((!string.IsNullOrEmpty(first) && UhdPattern().IsMatch(first)) ||
            (!string.IsNullOrEmpty(second) && UhdPattern().IsMatch(second)) ||
            (!string.IsNullOrEmpty(third) && UhdPattern().IsMatch(third)))
        {
            return 2160;
        }

        if (TryMatchHeight(first, out var height) ||
            TryMatchHeight(second, out height) ||
            TryMatchHeight(third, out height))
        {
            return height;
        }

        return 0;
    }

    private static int ParseHeight(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        if (UhdPattern().IsMatch(text))
        {
            return 2160;
        }

        return TryMatchHeight(text, out var height) ? height : 0;
    }

    private static bool TryGetHttpUrlExtension(string? url, out ReadOnlySpan<char> extension)
    {
        extension = default;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var span = url.AsSpan();
        int authorityStart;
        if (span.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            authorityStart = 8;
        }
        else if (span.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            authorityStart = 7;
        }
        else
        {
            return false;
        }

        // Fast path for clean HTTP(S) URLs without whitespace or control chars.
        var afterScheme = span.Slice(authorityStart);
        if (afterScheme.Length > 0 && afterScheme.IndexOfAnyInRange('\0', ' ') < 0)
        {
            var slash = afterScheme.IndexOf('/');
            if (slash > 0)
            {
                var path = afterScheme.Slice(slash);
                var queryOrFrag = path.IndexOfAny('?', '#');
                if (queryOrFrag >= 0)
                {
                    path = path.Slice(0, queryOrFrag);
                }

                extension = Path.GetExtension(path);
                return true;
            }
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        extension = Path.GetExtension(uri.AbsolutePath.AsSpan());
        return true;
    }

    private static bool TryMatchHeight(string? text, out int height)
    {
        height = 0;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var span = text.AsSpan();
        foreach (var match in HeightPattern().EnumerateMatches(span))
        {
            // Match ends with 'p' / 'P'; digits precede it.
            return int.TryParse(
                span.Slice(match.Index, match.Length - 1),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out height);
        }

        return false;
    }

    public override string ToString() => Title;

    private static string FormatSize(long? bytes)
    {
        if (bytes is not > 0)
        {
            return "";
        }

        const double gb = 1024d * 1024d * 1024d;
        var value = bytes.Value / gb;
        return value >= 1
            ? $"{value:0.#} GB"
            : $"{bytes.Value / (1024d * 1024d):0} MB";
    }
}
