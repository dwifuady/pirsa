using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pirsa.Models;

namespace Pirsa.Services;

/// <summary>
/// Persists the user's Live TV sources (M3U playlist URLs plus manually
/// included or hidden Stremio addon catalogs) in <c>live-tv.json</c>.
///
/// Addon catalogs whose type is <c>tv</c> or <c>channel</c> are included
/// automatically without setup; any other browsable catalog can be added
/// manually from the Live TV page's Sources dialog.
/// </summary>
public sealed class LiveTvStore
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private Task? _loadTask;
    private string? _storagePath;

    public ObservableCollection<M3uPlaylistEntry> Playlists { get; } = [];

    /// <summary>Non-tv/channel addon catalogs manually included in Live TV.</summary>
    public List<LiveCatalogRef> AddedCatalogs { get; } = [];

    /// <summary>Auto-detected tv/channel addon catalogs the user explicitly unchecked.</summary>
    public List<LiveCatalogRef> HiddenCatalogs { get; } = [];

    /// <summary>Last selected source tab on the Live TV page.</summary>
    public string? LastSourceKey { get; private set; }

    /// <summary>Bumped whenever playlists or catalog selections change.</summary>
    public int Revision { get; private set; }

    public event EventHandler? Changed;

    public static bool IsAutoLiveCatalog(AddonCatalog catalog) =>
        catalog.Type.Equals("tv", StringComparison.OrdinalIgnoreCase) ||
        catalog.Type.Equals("channel", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when this addon catalog should appear on the Live TV page:
    /// automatically for tv/channel catalogs unless hidden, and manually for
    /// any custom catalog the user added.
    /// </summary>
    public bool IsCatalogIncluded(AddonEntry entry, AddonCatalog catalog)
    {
        if (IsAutoLiveCatalog(catalog))
        {
            return !HiddenCatalogs.Any(r => r.Matches(entry.ManifestUrl, catalog.Type, catalog.Id));
        }

        return AddedCatalogs.Any(r => r.Matches(entry.ManifestUrl, catalog.Type, catalog.Id));
    }

    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        Task load;
        lock (_gate)
        {
            load = _loadTask ??= LoadCoreAsync();
        }

        await load.WaitAsync(cancellationToken);
    }

    public async Task<M3uPlaylistEntry> AddPlaylistAsync(
        string url,
        string? name = null,
        int? channelCount = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken);

        var trimmed = url?.Trim() ?? "";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new StremioException("Enter a valid http(s) M3U playlist URL.");
        }

        var normalized = uri.AbsoluteUri;
        var existing = Playlists.FirstOrDefault(p =>
            p.Url.TrimEnd('/').Equals(normalized.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            throw new StremioException(existing.IsEnabled
                ? "That M3U playlist is already added."
                : "That M3U playlist is already added but turned off. Turn it on in the list instead.");
        }

        var entry = new M3uPlaylistEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(name) ? M3uParser.InferPlaylistName(normalized) : name.Trim(),
            Url = normalized,
            IsEnabled = true,
            AddedAt = DateTimeOffset.UtcNow,
            LoadedChannelCount = channelCount,
        };

        Playlists.Add(entry);
        Revision++;
        await SaveAndNotifyAsync(cancellationToken);
        return entry;
    }

    public async Task RemovePlaylistAsync(
        M3uPlaylistEntry entry,
        CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken);

        if (Playlists.Remove(entry))
        {
            Revision++;
            await SaveAndNotifyAsync(cancellationToken);
        }
    }

    public async Task SetPlaylistEnabledAsync(
        M3uPlaylistEntry entry,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken);

        if (entry.IsEnabled == enabled)
        {
            return;
        }

        entry.IsEnabled = enabled;
        Revision++;
        await SaveAndNotifyAsync(cancellationToken);
    }

    public async Task SetCatalogIncludedAsync(
        AddonEntry entry,
        AddonCatalog catalog,
        bool included,
        CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken);

        var changed = false;

        if (IsAutoLiveCatalog(catalog))
        {
            if (included)
            {
                changed = HiddenCatalogs.RemoveAll(r =>
                    r.Matches(entry.ManifestUrl, catalog.Type, catalog.Id)) > 0;
            }
            else if (!HiddenCatalogs.Any(r => r.Matches(entry.ManifestUrl, catalog.Type, catalog.Id)))
            {
                HiddenCatalogs.Add(new LiveCatalogRef
                {
                    Url = entry.ManifestUrl,
                    Type = catalog.Type,
                    Id = catalog.Id,
                });
                changed = true;
            }
        }
        else
        {
            if (included)
            {
                if (!AddedCatalogs.Any(r => r.Matches(entry.ManifestUrl, catalog.Type, catalog.Id)))
                {
                    AddedCatalogs.Add(new LiveCatalogRef
                    {
                        Url = entry.ManifestUrl,
                        Type = catalog.Type,
                        Id = catalog.Id,
                    });
                    changed = true;
                }
            }
            else
            {
                changed = AddedCatalogs.RemoveAll(r =>
                    r.Matches(entry.ManifestUrl, catalog.Type, catalog.Id)) > 0;
            }
        }

        if (changed)
        {
            Revision++;
            await SaveAndNotifyAsync(cancellationToken);
        }
    }

    public async Task SetLastSourceKeyAsync(string? sourceKey, CancellationToken cancellationToken = default)
    {
        await EnsureLoadedAsync(cancellationToken);

        if (string.Equals(LastSourceKey, sourceKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        LastSourceKey = sourceKey;
        await SaveAsync(cancellationToken);
    }

    private async Task LoadCoreAsync()
    {
        var path = GetStoragePath();
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            var record = await JsonSerializer.DeserializeAsync(
                stream,
                LiveTvJsonContext.Default.LiveTvRecord);
            if (record is null)
            {
                return;
            }

            if (record.Playlists is { Count: > 0 })
            {
                foreach (var playlist in record.Playlists)
                {
                    if (string.IsNullOrWhiteSpace(playlist.Url))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(playlist.Id))
                    {
                        playlist.Id = Guid.NewGuid().ToString("N");
                    }

                    Playlists.Add(playlist);
                }
            }

            if (record.AddedCatalogs is { Count: > 0 })
            {
                AddedCatalogs.AddRange(record.AddedCatalogs.Where(r =>
                    !string.IsNullOrWhiteSpace(r.Url) &&
                    !string.IsNullOrWhiteSpace(r.Type) &&
                    !string.IsNullOrWhiteSpace(r.Id)));
            }

            if (record.HiddenCatalogs is { Count: > 0 })
            {
                HiddenCatalogs.AddRange(record.HiddenCatalogs.Where(r =>
                    !string.IsNullOrWhiteSpace(r.Url) &&
                    !string.IsNullOrWhiteSpace(r.Type) &&
                    !string.IsNullOrWhiteSpace(r.Id)));
            }

            LastSourceKey = record.LastSourceKey;
        }
        catch
        {
            // Fall back to empty store if the file is unreadable.
        }
    }

    private async Task SaveAndNotifyAsync(CancellationToken cancellationToken)
    {
        await SaveAsync(cancellationToken);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            var path = GetStoragePath();
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var record = new LiveTvRecord
            {
                Version = 1,
                Playlists = Playlists.ToList(),
                AddedCatalogs = AddedCatalogs.Count > 0 ? AddedCatalogs.ToList() : null,
                HiddenCatalogs = HiddenCatalogs.Count > 0 ? HiddenCatalogs.ToList() : null,
                LastSourceKey = string.IsNullOrWhiteSpace(LastSourceKey) ? null : LastSourceKey,
            };

            await using var stream = new FileStream(
                path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await JsonSerializer.SerializeAsync(
                stream,
                record,
                LiveTvJsonContext.Default.LiveTvRecord,
                cancellationToken);
        }
        catch
        {
            // Keep in-memory state if disk write fails.
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private string GetStoragePath() =>
        _storagePath ??= Path.Combine(LocalPaths.Root, "live-tv.json");

    internal sealed class LiveTvRecord
    {
        public int Version { get; set; } = 1;

        public List<M3uPlaylistEntry>? Playlists { get; set; }

        public List<LiveCatalogRef>? AddedCatalogs { get; set; }

        public List<LiveCatalogRef>? HiddenCatalogs { get; set; }

        public string? LastSourceKey { get; set; }
    }
}
