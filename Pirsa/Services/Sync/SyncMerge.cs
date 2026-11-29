using System.Runtime.InteropServices;

namespace Pirsa.Services.Sync;

/// <summary>
/// The timestamp comparison behind sync. Pure and I/O-free: the engine applies
/// what this returns, and a provider never has to know the merge rules.
/// </summary>
public static class SyncMerge
{
    /// <summary>
    /// Returns only the remote facts that are strictly newer than the local
    /// fact for the same key. A missing local row is older than anything.
    /// </summary>
    public static SyncPlan Plan(RemoteSnapshot remote, SyncSnapshot local)
    {
        var watchFacts = LocalWatchFacts(local);
        var listFacts = LocalWatchlistFacts(local);

        var newestRemoteWatched = NewestRemoteWatched(remote.Watched);
        var applyWatched = new List<WatchEvent>();
        var addUnwatched = new List<WatchEvent>();

        foreach (var (key, item) in newestRemoteWatched)
        {
            if (watchFacts.TryGetValue(key, out var localAt) && localAt >= item.At)
            {
                continue;
            }

            applyWatched.Add(item);
        }

        if (applyWatched.Count > 1)
        {
            applyWatched.Sort(static (left, right) => left.At.CompareTo(right.At));
        }

        foreach (var item in CollectionsMarshal.AsSpan(applyWatched))
        {
            if (item.Change == WatchEventKind.Unwatched)
            {
                addUnwatched.Add(item);
            }
        }

        var newestRemoteWatchlist = NewestRemoteWatchlist(remote.Watchlist);
        var applyWatchlist = new List<WatchlistChange>();
        var addWatchlistRemoved = new List<WatchlistChange>();

        foreach (var (key, item) in newestRemoteWatchlist)
        {
            if (listFacts.TryGetValue(key, out var localAt) && localAt >= item.At)
            {
                continue;
            }

            applyWatchlist.Add(item);
        }

        if (applyWatchlist.Count > 1)
        {
            applyWatchlist.Sort(static (left, right) => left.At.CompareTo(right.At));
        }

        foreach (var item in CollectionsMarshal.AsSpan(applyWatchlist))
        {
            if (!item.Added)
            {
                addWatchlistRemoved.Add(item);
            }
        }

        return new SyncPlan(
            applyWatched,
            applyWatchlist,
            addUnwatched,
            addWatchlistRemoved);
    }

    private static Dictionary<WatchMergeKey, WatchEvent> NewestRemoteWatched(
        IReadOnlyList<WatchEvent> events)
    {
        var newest = new Dictionary<WatchMergeKey, WatchEvent>(events.Count);
        for (var i = 0; i < events.Count; i++)
        {
            var item = events[i];
            var key = WatchMergeKey.From(item);
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(newest, key, out var exists);
            if (!exists || item.At > slot!.At)
            {
                slot = item;
            }
        }

        return newest;
    }

    private static Dictionary<WatchlistMergeKey, WatchlistChange> NewestRemoteWatchlist(
        IReadOnlyList<WatchlistChange> changes)
    {
        var newest = new Dictionary<WatchlistMergeKey, WatchlistChange>(changes.Count);
        for (var i = 0; i < changes.Count; i++)
        {
            var item = changes[i];
            var key = new WatchlistMergeKey(item.ImdbId, item.Kind);
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(newest, key, out var exists);
            if (!exists || item.At > slot!.At)
            {
                slot = item;
            }
        }

        return newest;
    }

    private static Dictionary<WatchMergeKey, DateTimeOffset> LocalWatchFacts(SyncSnapshot local)
    {
        var facts = new Dictionary<WatchMergeKey, DateTimeOffset>(
            local.Watched.Count + local.Unwatched.Count);

        for (var i = 0; i < local.Watched.Count; i++)
        {
            var item = local.Watched[i];
            facts[WatchMergeKey.From(item)] = item.At;
        }

        for (var i = 0; i < local.Unwatched.Count; i++)
        {
            var item = local.Unwatched[i];
            var key = WatchMergeKey.From(item);
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(facts, key, out var exists);
            if (!exists || item.At >= slot)
            {
                slot = item.At;
            }
        }

        return facts;
    }

    private static Dictionary<WatchlistMergeKey, DateTimeOffset> LocalWatchlistFacts(SyncSnapshot local)
    {
        var facts = new Dictionary<WatchlistMergeKey, DateTimeOffset>(
            local.Watchlist.Count + local.WatchlistRemoved.Count);

        for (var i = 0; i < local.Watchlist.Count; i++)
        {
            var item = local.Watchlist[i];
            facts[new WatchlistMergeKey(item.ImdbId, item.Kind)] = item.At;
        }

        for (var i = 0; i < local.WatchlistRemoved.Count; i++)
        {
            var item = local.WatchlistRemoved[i];
            var key = new WatchlistMergeKey(item.ImdbId, item.Kind);
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(facts, key, out var exists);
            if (!exists || item.At >= slot)
            {
                slot = item.At;
            }
        }

        return facts;
    }

    private readonly struct WatchMergeKey(string imdbId, SyncMediaKind kind, int season, int episode)
        : IEquatable<WatchMergeKey>
    {
        private readonly string _imdbId = imdbId;
        private readonly SyncMediaKind _kind = kind;
        private readonly int _season = season;
        private readonly int _episode = episode;

        public static WatchMergeKey From(WatchEvent item) =>
            item.Kind == SyncMediaKind.Series
                ? new WatchMergeKey(item.ImdbId, SyncMediaKind.Series, item.Season ?? 0, item.Episode ?? 0)
                : new WatchMergeKey(item.ImdbId, item.Kind, 0, 0);

        public bool Equals(WatchMergeKey other) =>
            _kind == other._kind &&
            _season == other._season &&
            _episode == other._episode &&
            StringComparer.OrdinalIgnoreCase.Equals(_imdbId, other._imdbId);

        public override bool Equals(object? obj) => obj is WatchMergeKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(_imdbId),
                (int)_kind,
                _season,
                _episode);
    }

    private readonly struct WatchlistMergeKey(string imdbId, SyncMediaKind kind)
        : IEquatable<WatchlistMergeKey>
    {
        private readonly string _imdbId = imdbId;
        private readonly SyncMediaKind _kind = kind;

        public bool Equals(WatchlistMergeKey other) =>
            _kind == other._kind &&
            StringComparer.OrdinalIgnoreCase.Equals(_imdbId, other._imdbId);

        public override bool Equals(object? obj) => obj is WatchlistMergeKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(_imdbId),
                (int)_kind);
    }
}
