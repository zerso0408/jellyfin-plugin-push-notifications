using System.Collections.Concurrent;
using Jellyfin.Plugin.PushNotifications.Requests;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.Alerts;

/// <summary>
/// Listens for newly added episodes and movies. Episodes of the same series are collected until no
/// new one arrived for <c>DelaySeconds</c>, so a whole season becomes one notification per user.
/// Movies wait the same time, so their metadata (TMDB id for Seerr) can arrive. When the TMDB id is
/// still missing and Seerr is set up, the item is retried a few times.
/// </summary>
public sealed class LibraryWatcher : IHostedService, IDisposable
{
    private const int MaxAttempts = 5;
    private readonly ILibraryManager _libraryManager;
    private readonly AlertDispatcher _dispatcher;
    private readonly ILogger<LibraryWatcher> _logger;
    private readonly ConcurrentDictionary<Guid, Batch> _pending = new();
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryWatcher"/> class.
    /// </summary>
    public LibraryWatcher(ILibraryManager libraryManager, AlertDispatcher dispatcher, ILogger<LibraryWatcher> logger)
    {
        _libraryManager = libraryManager;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemAdded;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        _stopping.Cancel();
        foreach (var batch in _pending.Values)
        {
            batch.Timer.Dispose();
        }

        _pending.Clear();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stopping.Dispose();
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (!Plugin.Config.Enabled || e.Item.IsVirtualItem)
        {
            return;
        }

        switch (e.Item)
        {
            case Episode episode when episode.SeriesId != Guid.Empty:
                Enqueue(episode.SeriesId, isMovie: false, new[] { episode.Id }, attempt: 1);
                break;
            case Movie movie when SeerrClient.IsConfigured:
                Enqueue(movie.Id, isMovie: true, new[] { movie.Id }, attempt: 1);
                break;
        }
    }

    private void Enqueue(Guid key, bool isMovie, IEnumerable<Guid> itemIds, int attempt)
    {
        var delay = TimeSpan.FromSeconds(Math.Max(5, Plugin.Config.DelaySeconds));
        while (true)
        {
            var batch = _pending.GetOrAdd(key, k => new Batch(new Timer(_ => Flush(k)), isMovie));
            lock (batch)
            {
                // Flushed between GetOrAdd and lock: start a new batch.
                if (batch.Closed)
                {
                    continue;
                }

                batch.ItemIds.UnionWith(itemIds);
                batch.Attempt = Math.Max(batch.Attempt, attempt);
                batch.Timer.Change(delay, Timeout.InfiniteTimeSpan);
                return;
            }
        }
    }

    private void Flush(Guid key)
    {
        if (!_pending.TryRemove(key, out var batch))
        {
            return;
        }

        List<Guid> ids;
        lock (batch)
        {
            batch.Closed = true;
            ids = batch.ItemIds.ToList();
            batch.Timer.Dispose();
        }

        _ = Task.Run(
            async () =>
            {
                try
                {
                    if (!Plugin.Config.Enabled)
                    {
                        return;
                    }

                    var report = batch.IsMovie
                        ? await _dispatcher.RunMovieAsync(key, dryRun: false, _stopping.Token).ConfigureAwait(false)
                        : await _dispatcher.RunSeriesAsync(key, ids, dryRun: false, _stopping.Token).ConfigureAwait(false);

                    if (report.MissingTmdb && SeerrClient.IsConfigured && batch.Attempt < MaxAttempts)
                    {
                        _logger.LogInformation("PushNotifications: {Item} has no TMDB id yet; trying again later ({Attempt}/{Max}).", report.Item, batch.Attempt + 1, MaxAttempts);
                        Enqueue(key, batch.IsMovie, ids, batch.Attempt + 1);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "PushNotifications: processing new items of {Key} failed.", key);
                }
            },
            _stopping.Token);
    }

    private sealed class Batch
    {
        public Batch(Timer timer, bool isMovie)
        {
            Timer = timer;
            IsMovie = isMovie;
        }

        public Timer Timer { get; }

        public bool IsMovie { get; }

        public HashSet<Guid> ItemIds { get; } = new();

        public int Attempt { get; set; } = 1;

        public bool Closed { get; set; }
    }
}
