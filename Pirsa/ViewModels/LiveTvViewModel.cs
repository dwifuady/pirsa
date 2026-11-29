using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pirsa.Models;
using Pirsa.Services;

namespace Pirsa.ViewModels;

public enum LiveTvSourceKind
{
    All,
    M3u,
    AddonCatalog,
}

/// <summary>
/// One selectable source tab on the Live TV page: "All", an M3U playlist, or
/// an included Stremio addon catalog.
/// </summary>
public sealed class LiveTvSourceOption
{
    public const string AllKey = "all";

    public required string Key { get; init; }

    public required string Title { get; init; }

    public required LiveTvSourceKind Kind { get; init; }

    public M3uPlaylistEntry? Playlist { get; init; }

    public AddonEntry? AddonEntry { get; init; }

    public AddonCatalog? Catalog { get; init; }

    public override string ToString() => Title;
}

/// <summary>
/// Backs the Live TV page: combines enabled M3U playlists, auto-detected
/// Stremio live TV catalogs (type tv/channel), and any custom addon catalogs
/// the user added manually into one unified channel browsing surface.
/// </summary>
public partial class LiveTvViewModel : ObservableObject
{
    private const string AllCategoriesLabel = "All categories";
    private const int MaxTabTitleLength = 26;

    private readonly AddonRegistry _addons;
    private readonly LiveTvStore _store;
    private readonly Dictionary<string, IReadOnlyList<LiveChannelItem>> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    private List<LiveTvSourceOption> _realSources = [];
    private List<LiveChannelItem> _sourceChannels = [];
    private CancellationTokenSource? _loadCts;
    private bool _suspend;
    private bool _ready;
    private bool _usesRemoteCategoryFilter;
    private string? _remoteAllCategory;

    public LiveTvViewModel(AddonRegistry addons, LiveTvStore store)
    {
        _addons = addons;
        _store = store;
        FilterText = "";
        LoadErrorMessage = "";
        ChannelCountText = "";
        SourcesSummaryText = "";
    }

    private readonly BulkObservableCollection<LiveChannelItem> _channels = [];

    public ObservableCollection<LiveTvSourceOption> Sources { get; } = [];

    public ObservableCollection<string> Categories { get; } = [];

    public ObservableCollection<LiveChannelItem> Channels => _channels;

    [ObservableProperty]
    public partial LiveTvSourceOption? SelectedSource { get; set; }

    [ObservableProperty]
    public partial string? SelectedCategory { get; set; }

    [ObservableProperty]
    public partial string FilterText { get; set; }

    [ObservableProperty]
    public partial bool IsInitializing { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    [ObservableProperty]
    public partial bool CanLoadMore { get; set; }

    [ObservableProperty]
    public partial bool HasLoadError { get; set; }

    [ObservableProperty]
    public partial string LoadErrorMessage { get; set; }

    [ObservableProperty]
    public partial string ChannelCountText { get; set; }

    [ObservableProperty]
    public partial string SourcesSummaryText { get; set; }

    public bool HasSources => _realSources.Count > 0;

    public bool HasNoSources => !IsInitializing && _realSources.Count == 0;

    public bool HasMultipleSources => _realSources.Count > 1;

    public bool HasCategories => Categories.Count > 1;

    public bool HasChannels => Channels.Count > 0;

    public bool ShowToolbar => HasSources;

    public bool ShowChannelGrid => HasSources && HasChannels;

    public bool ShowLoadingState => !IsInitializing && HasSources && IsLoading && !HasChannels;

    public bool ShowEmptyFilterState =>
        !IsInitializing && HasSources && !IsLoading && !HasChannels && !HasLoadError;

    public string EmptyFilterTitle =>
        !string.IsNullOrWhiteSpace(FilterText)
            ? $"No channels match \u201c{FilterText.Trim()}\u201d"
            : "No channels here";

    public string EmptyFilterMessage =>
        !string.IsNullOrWhiteSpace(FilterText)
            ? "Try a shorter name or clear the search filter."
            : "This source didn't return any channels. Try refreshing or check Sources.";

    /// <summary>Heading passed to the player's Channels flyout.</summary>
    public string ActiveListTitle
    {
        get
        {
            var baseTitle = SelectedSource switch
            {
                { Kind: LiveTvSourceKind.All } => "All Live TV",
                { Title: var title } => title,
                _ => "Live TV",
            };

            if (!string.IsNullOrWhiteSpace(SelectedCategory) &&
                !IsAllCategorySelected)
            {
                return $"{baseTitle} · {SelectedCategory}";
            }

            return baseTitle;
        }
    }

    private bool IsAllCategorySelected =>
        string.IsNullOrWhiteSpace(SelectedCategory) ||
        SelectedCategory.Equals(AllCategoriesLabel, StringComparison.OrdinalIgnoreCase) ||
        (_remoteAllCategory is not null &&
         SelectedCategory.Equals(_remoteAllCategory, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Seeds the in-memory channel cache right after validating a newly added
    /// M3U playlist so the page shows its channels without downloading twice.
    /// </summary>
    public void SeedPlaylistCache(string sourceKey, IReadOnlyList<LiveChannelItem> channels)
    {
        _cache[sourceKey] = channels;
    }

    public async Task InitializeAsync(bool clearCache = false, CancellationToken cancellationToken = default)
    {
        if (clearCache)
        {
            _cache.Clear();
        }

        IsInitializing = true;
        HasLoadError = false;
        LoadErrorMessage = "";
        _ready = false;

        try
        {
            await _store.EnsureLoadedAsync(cancellationToken);
            await _addons.EnsureLoadedAsync(cancellationToken);
            await _addons.LoadManifestsAsync(cancellationToken);

            RebuildSources();
            _ready = true;

            if (HasSources)
            {
                await ReloadCurrentSourceAsync(forceRefresh: clearCache);
            }
            else
            {
                _sourceChannels = [];
                Channels.Clear();
                Categories.Clear();
                ChannelCountText = "";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            HasLoadError = true;
            LoadErrorMessage = exception.Message;
        }
        finally
        {
            IsInitializing = false;
            NotifyUiState();
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (SelectedSource is not { } source)
        {
            await InitializeAsync(clearCache: true);
            return;
        }

        if (source.Kind == LiveTvSourceKind.All)
        {
            _cache.Clear();
        }
        else
        {
            _cache.Remove(source.Key);
        }

        await ReloadCurrentSourceAsync(forceRefresh: true);
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (SelectedSource is not { Kind: LiveTvSourceKind.AddonCatalog, AddonEntry: not null, Catalog: not null } source ||
            IsLoadingMore ||
            !CanLoadMore)
        {
            return;
        }

        await LoadAddonCatalogAsync(source, append: true, forceRefresh: true);
    }

    /// <summary>Rebuilds the source strip after playlists or included catalogs change.</summary>
    public async Task RefreshSourcesAsync()
    {
        await _store.EnsureLoadedAsync();
        await _addons.EnsureLoadedAsync();
        await _addons.LoadManifestsAsync();

        RebuildSources();
        _ready = true;

        if (HasSources)
        {
            await ReloadCurrentSourceAsync(forceRefresh: false);
        }
        else
        {
            _sourceChannels = [];
            Channels.Clear();
            Categories.Clear();
            ChannelCountText = "";
            HasLoadError = false;
            LoadErrorMessage = "";
            NotifyUiState();
        }
    }

    partial void OnSelectedSourceChanged(LiveTvSourceOption? value)
    {
        if (_suspend || !_ready || value is null)
        {
            return;
        }

        _ = _store.SetLastSourceKeyAsync(value.Key);
        _ = ReloadCurrentSourceAsync(forceRefresh: false);
    }

    partial void OnSelectedCategoryChanged(string? value)
    {
        if (_suspend || !_ready)
        {
            return;
        }

        if (_usesRemoteCategoryFilter && SelectedSource?.Kind == LiveTvSourceKind.AddonCatalog)
        {
            _ = ReloadCurrentSourceAsync(forceRefresh: false, rebuildCategories: false);
        }
        else
        {
            ApplyClientFilters();
        }
    }

    partial void OnFilterTextChanged(string value)
    {
        if (_suspend || !_ready)
        {
            return;
        }

        ApplyClientFilters();
    }

    private void RebuildSources()
    {
        var previousKey = SelectedSource?.Key ?? _store.LastSourceKey;

        var real = new List<LiveTvSourceOption>();

        foreach (var playlist in _store.Playlists.Where(p => p.IsEnabled))
        {
            real.Add(new LiveTvSourceOption
            {
                Key = playlist.SourceKey,
                Title = TrimTabTitle(playlist.DisplayName),
                Kind = LiveTvSourceKind.M3u,
                Playlist = playlist,
            });
        }

        var includedCatalogs = new List<(AddonEntry Entry, AddonCatalog Catalog)>();
        foreach (var entry in _addons.EnabledEntries)
        {
            if (entry.Manifest?.SupportsCatalog != true)
            {
                continue;
            }

            foreach (var catalog in entry.Manifest.Catalogs)
            {
                if (!catalog.IsBrowsable || !_store.IsCatalogIncluded(entry, catalog))
                {
                    continue;
                }

                includedCatalogs.Add((entry, catalog));
            }
        }

        var multipleCatalogAddons = includedCatalogs
            .Select(item => item.Entry.ManifestUrl)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() > 1;

        foreach (var (entry, catalog) in includedCatalogs)
        {
            var title = BuildCatalogTabTitle(entry, catalog, multipleCatalogAddons);
            real.Add(new LiveTvSourceOption
            {
                Key = CatalogSourceKey(entry.ManifestUrl, catalog.Type, catalog.Id),
                Title = TrimTabTitle(title),
                Kind = LiveTvSourceKind.AddonCatalog,
                AddonEntry = entry,
                Catalog = catalog,
            });
        }

        _realSources = real;

        _suspend = true;
        try
        {
            Sources.Clear();
            if (real.Count > 1)
            {
                Sources.Add(new LiveTvSourceOption
                {
                    Key = LiveTvSourceOption.AllKey,
                    Title = "All",
                    Kind = LiveTvSourceKind.All,
                });
            }

            foreach (var option in real)
            {
                Sources.Add(option);
            }

            SelectedSource =
                Sources.FirstOrDefault(s => s.Key.Equals(previousKey, StringComparison.OrdinalIgnoreCase))
                ?? Sources.FirstOrDefault();
        }
        finally
        {
            _suspend = false;
        }

        SourcesSummaryText = real.Count switch
        {
            0 => "No sources",
            1 => "1 source",
            var count => $"{count} sources",
        };

        NotifyUiState();
    }

    private async Task ReloadCurrentSourceAsync(bool forceRefresh, bool rebuildCategories = true)
    {
        var source = SelectedSource;
        if (source is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _loadCts, cts);
        previous?.Cancel();
        previous?.Dispose();

        IsLoading = true;
        HasLoadError = false;
        LoadErrorMessage = "";
        CanLoadMore = false;
        NotifyUiState();

        try
        {
            switch (source.Kind)
            {
                case LiveTvSourceKind.M3u:
                    await LoadM3uSourceAsync(source, forceRefresh, cts);
                    break;

                case LiveTvSourceKind.AddonCatalog:
                    if (rebuildCategories)
                    {
                        ConfigureCatalogCategories(source.Catalog!);
                    }

                    await LoadAddonCatalogAsync(source, append: false, forceRefresh: forceRefresh, cts: cts);
                    break;

                case LiveTvSourceKind.All:
                    await LoadAllSourcesAsync(forceRefresh, cts);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
                IsLoadingMore = false;
                NotifyUiState();
            }
        }
    }

    private async Task LoadM3uSourceAsync(
        LiveTvSourceOption source,
        bool forceRefresh,
        CancellationTokenSource cts)
    {
        _usesRemoteCategoryFilter = false;
        _remoteAllCategory = null;

        var playlist = source.Playlist!;
        IReadOnlyList<LiveChannelItem> items;

        if (!forceRefresh && _cache.TryGetValue(source.Key, out var cached))
        {
            items = cached;
        }
        else
        {
            try
            {
                items = await M3uParser.FetchAsync(
                    playlist.Url,
                    source.Key,
                    playlist.DisplayName,
                    cts.Token);
                _cache[source.Key] = items;
                playlist.LoadedChannelCount = items.Count;
                playlist.LoadError = null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (!ReferenceEquals(_loadCts, cts))
                {
                    return;
                }

                playlist.LoadError = exception.Message;
                _sourceChannels = [];
                Channels.Clear();
                ClearCategories();
                HasLoadError = true;
                LoadErrorMessage = $"{playlist.DisplayName}: {exception.Message}";
                return;
            }
        }

        if (!ReferenceEquals(_loadCts, cts))
        {
            return;
        }

        _sourceChannels = items.ToList();
        PopulateLocalCategories(_sourceChannels);
        ApplyClientFilters();
    }

    private async Task LoadAddonCatalogAsync(
        LiveTvSourceOption source,
        bool append,
        bool forceRefresh,
        CancellationTokenSource? cts = null)
    {
        var ownedCts = cts ?? _loadCts ?? new CancellationTokenSource();
        var token = ownedCts.Token;
        var entry = source.AddonEntry!;
        var catalog = source.Catalog!;

        if (append)
        {
            IsLoadingMore = true;
            NotifyUiState();
        }

        var remoteGenre = _usesRemoteCategoryFilter ? ResolveRemoteGenre(catalog) : null;
        var cacheKey = string.IsNullOrWhiteSpace(remoteGenre)
            ? source.Key
            : $"{source.Key}|genre={remoteGenre}";

        try
        {
            IReadOnlyList<LiveChannelItem> loaded;

            if (!append && !forceRefresh && _cache.TryGetValue(cacheKey, out var cached))
            {
                loaded = cached;
                _sourceChannels = loaded.ToList();
                CanLoadMore = catalog.SupportsSkip && loaded.Count > 0;
            }
            else
            {
                var query = new CatalogQuery
                {
                    Genre = remoteGenre,
                    Skip = append ? _sourceChannels.Count : 0,
                };

                var metas = await entry.Client.GetCatalogAsync(catalog, query, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_loadCts, ownedCts))
                {
                    return;
                }

                var fresh = new List<LiveChannelItem>(metas.Count);
                foreach (var meta in metas)
                {
                    meta.SourceAddonUrl = entry.ManifestUrl;
                    if (string.IsNullOrWhiteSpace(meta.Type))
                    {
                        meta.Type = catalog.Type;
                    }

                    fresh.Add(LiveChannelItem.FromMeta(
                        meta,
                        source.Key,
                        source.Title,
                        fallbackGroup: remoteGenre));
                }

                if (append)
                {
                    var seen = new HashSet<string>(_sourceChannels.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
                    var added = 0;
                    foreach (var item in fresh)
                    {
                        if (seen.Add(item.Id))
                        {
                            _sourceChannels.Add(item);
                            added++;
                        }
                    }

                    _cache[cacheKey] = _sourceChannels.ToList();
                    CanLoadMore = catalog.SupportsSkip && metas.Count > 0 && added > 0;
                }
                else
                {
                    _sourceChannels = fresh;
                    _cache[cacheKey] = fresh;
                    CanLoadMore = catalog.SupportsSkip && metas.Count > 0;
                }
            }

            if (!_usesRemoteCategoryFilter)
            {
                PopulateLocalCategories(_sourceChannels);
            }

            ApplyClientFilters();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!ReferenceEquals(_loadCts, ownedCts))
            {
                return;
            }

            if (!append)
            {
                _sourceChannels = [];
                Channels.Clear();
            }

            HasLoadError = true;
            LoadErrorMessage = $"{source.Title}: {exception.Message}";
            CanLoadMore = false;
        }
        finally
        {
            if (append && ReferenceEquals(_loadCts, ownedCts))
            {
                IsLoadingMore = false;
                NotifyUiState();
            }
        }
    }

    private async Task LoadAllSourcesAsync(bool forceRefresh, CancellationTokenSource cts)
    {
        _usesRemoteCategoryFilter = false;
        _remoteAllCategory = null;

        var errors = new List<string>();
        var resultsByKey = new Dictionary<string, IReadOnlyList<LiveChannelItem>>(StringComparer.OrdinalIgnoreCase);

        var tasks = _realSources.Select(async source =>
        {
            if (!forceRefresh && _cache.TryGetValue(source.Key, out var cached))
            {
                return (source, Items: cached, Error: (string?)null);
            }

            try
            {
                if (source.Kind == LiveTvSourceKind.M3u && source.Playlist is { } playlist)
                {
                    var items = await M3uParser.FetchAsync(
                        playlist.Url,
                        source.Key,
                        playlist.DisplayName,
                        cts.Token);
                    _cache[source.Key] = items;
                    playlist.LoadedChannelCount = items.Count;
                    playlist.LoadError = null;
                    return (source, Items: items, Error: (string?)null);
                }

                if (source.Kind == LiveTvSourceKind.AddonCatalog &&
                    source.AddonEntry is { } entry &&
                    source.Catalog is { } catalog)
                {
                    var query = catalog.RequiredGenreValue is { } reqGenre
                        ? new CatalogQuery { Genre = reqGenre }
                        : null;
                    var metas = await entry.Client.GetCatalogAsync(catalog, query, cts.Token);
                    var items = metas.Select(meta =>
                    {
                        meta.SourceAddonUrl = entry.ManifestUrl;
                        if (string.IsNullOrWhiteSpace(meta.Type))
                        {
                            meta.Type = catalog.Type;
                        }

                        return LiveChannelItem.FromMeta(meta, source.Key, source.Title, fallbackGroup: query?.Genre);
                    }).ToList();

                    _cache[source.Key] = items;
                    return (source, Items: (IReadOnlyList<LiveChannelItem>)items, Error: (string?)null);
                }

                return (source, Items: (IReadOnlyList<LiveChannelItem>)[], Error: (string?)null);
            }
            catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (source.Playlist is { } playlist)
                {
                    playlist.LoadError = exception.Message;
                }

                return (source, Items: (IReadOnlyList<LiveChannelItem>)[], Error: $"{source.Title}: {exception.Message}");
            }
        }).ToList();

        var results = await Task.WhenAll(tasks);
        if (!ReferenceEquals(_loadCts, cts))
        {
            return;
        }

        foreach (var result in results)
        {
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                errors.Add(result.Error);
            }

            resultsByKey[result.source.Key] = result.Items;
        }

        var combined = new List<LiveChannelItem>();
        foreach (var source in _realSources)
        {
            if (resultsByKey.TryGetValue(source.Key, out var items))
            {
                combined.AddRange(items);
            }
        }

        _sourceChannels = combined;
        PopulateLocalCategories(_sourceChannels);
        ApplyClientFilters();

        if (errors.Count > 0)
        {
            HasLoadError = true;
            LoadErrorMessage = errors.Count == 1
                ? errors[0]
                : $"{errors.Count} sources couldn't be loaded. First error — {errors[0]}";
        }
    }

    private void ConfigureCatalogCategories(AddonCatalog catalog)
    {
        var extra = catalog.FilterExtra;
        _suspend = true;
        try
        {
            Categories.Clear();
            if (extra is { Options.Count: > 0 })
            {
                _usesRemoteCategoryFilter = true;
                _remoteAllCategory = AllCategoriesLabel;

                if (!extra.IsRequired)
                {
                    Categories.Add(AllCategoriesLabel);
                }

                foreach (var option in extra.Options)
                {
                    if (!Categories.Contains(option))
                    {
                        Categories.Add(option);
                    }
                }

                SelectedCategory = extra.IsRequired
                    ? (catalog.RequiredGenreValue ?? extra.Options[0])
                    : AllCategoriesLabel;
            }
            else
            {
                _usesRemoteCategoryFilter = false;
                _remoteAllCategory = null;
                SelectedCategory = null;
            }
        }
        finally
        {
            _suspend = false;
        }

        OnPropertyChanged(nameof(HasCategories));
    }

    private void PopulateLocalCategories(IReadOnlyList<LiveChannelItem> items)
    {
        var previous = SelectedCategory;
        var groups = items
            .Select(item => item.Group.Trim())
            .Where(group => group.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _suspend = true;
        try
        {
            Categories.Clear();
            if (groups.Count > 1)
            {
                Categories.Add(AllCategoriesLabel);
                foreach (var group in groups)
                {
                    Categories.Add(group);
                }

                SelectedCategory = previous is not null && Categories.Contains(previous)
                    ? previous
                    : AllCategoriesLabel;
            }
            else
            {
                SelectedCategory = null;
            }
        }
        finally
        {
            _suspend = false;
        }

        OnPropertyChanged(nameof(HasCategories));
    }

    private void ClearCategories()
    {
        _suspend = true;
        try
        {
            Categories.Clear();
            SelectedCategory = null;
        }
        finally
        {
            _suspend = false;
        }

        OnPropertyChanged(nameof(HasCategories));
    }

    private string? ResolveRemoteGenre(AddonCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(SelectedCategory))
        {
            return catalog.RequiredGenreValue;
        }

        return IsAllCategorySelected ? null : SelectedCategory;
    }

    private void ApplyClientFilters()
    {
        var showSource = SelectedSource?.Kind == LiveTvSourceKind.All;
        var query = FilterText.Trim();
        var hasQuery = query.Length > 0;
        var filterCategory = !_usesRemoteCategoryFilter && !IsAllCategorySelected
            ? SelectedCategory
            : null;
        var hasCategory = !string.IsNullOrWhiteSpace(filterCategory);

        var sourceSpan = CollectionsMarshal.AsSpan(_sourceChannels);
        var next = new List<LiveChannelItem>(hasCategory || hasQuery ? Math.Min(sourceSpan.Length, 256) : sourceSpan.Length);
        var number = 0;

        foreach (var item in sourceSpan)
        {
            if (hasCategory && !item.Group.Equals(filterCategory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (hasQuery &&
                !item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Group.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.SourceName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            number++;
            next.Add(item.WithPresentation(number, showSource));
        }

        _channels.ReplaceAll(next);

        ChannelCountText = _channels.Count switch
        {
            0 => "",
            1 => "1 channel",
            var count => $"{count.ToString("N0", CultureInfo.CurrentCulture)} channels",
        };

        NotifyUiState();
    }

    private void NotifyUiState()
    {
        OnPropertyChanged(nameof(HasSources));
        OnPropertyChanged(nameof(HasNoSources));
        OnPropertyChanged(nameof(HasMultipleSources));
        OnPropertyChanged(nameof(HasCategories));
        OnPropertyChanged(nameof(HasChannels));
        OnPropertyChanged(nameof(ShowToolbar));
        OnPropertyChanged(nameof(ShowChannelGrid));
        OnPropertyChanged(nameof(ShowLoadingState));
        OnPropertyChanged(nameof(ShowEmptyFilterState));
        OnPropertyChanged(nameof(EmptyFilterTitle));
        OnPropertyChanged(nameof(EmptyFilterMessage));
    }

    private static string CatalogSourceKey(string manifestUrl, string type, string id) =>
        $"catalog:{manifestUrl.TrimEnd('/')}|{type}|{id}";

    private static string BuildCatalogTabTitle(
        AddonEntry entry,
        AddonCatalog catalog,
        bool includeAddonName)
    {
        var name = string.IsNullOrWhiteSpace(catalog.Name)
            ? catalog.DisplayName
            : catalog.Name.Trim();

        if (!includeAddonName ||
            name.Contains(entry.Name, StringComparison.OrdinalIgnoreCase))
        {
            return name;
        }

        return $"{name} · {entry.Name}";
    }

    private static string TrimTabTitle(string title)
    {
        var trimmed = title.Trim();
        return trimmed.Length > MaxTabTitleLength
            ? string.Concat(trimmed.AsSpan(0, MaxTabTitleLength - 1), "…")
            : trimmed;
    }

    private sealed class BulkObservableCollection<T> : ObservableCollection<T>
    {
        private static readonly PropertyChangedEventArgs CountChangedArgs = new(nameof(Count));
        private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");
        private static readonly NotifyCollectionChangedEventArgs ResetChangedArgs =
            new(NotifyCollectionChangedAction.Reset);

        public void ReplaceAll(List<T> items)
        {
            CheckReentrancy();

            var backing = (List<T>)Items;
            backing.Clear();
            if (items.Count > 0)
            {
                backing.EnsureCapacity(items.Count);
                backing.AddRange(items);
            }

            OnPropertyChanged(CountChangedArgs);
            OnPropertyChanged(IndexerChangedArgs);
            OnCollectionChanged(ResetChangedArgs);
        }
    }
}
