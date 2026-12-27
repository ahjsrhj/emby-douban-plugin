using System;
using ILogManager = MediaBrowser.Model.Logging.ILogManager;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.DoubanPlugin.Api;
using Emby.Plugin.DoubanPlugin.Core;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Emby.Plugin.DoubanPlugin
{
    /// <summary>
    /// 自动创建合集管理器。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Jellyfin 通过 <c>IHostedService</c> 启动，Emby 没有对应机制，
    /// 这里改用 Emby 原生的 <see cref="IServerEntryPoint"/> 在服务启动时挂接媒体库变更事件。
    /// </para>
    /// <para>
    /// Emby 的影片没有 <c>CollectionName</c> 字段，因此改为按 TMDB 合集 ProviderId
    /// （<c>TmdbCollection</c>）分组，再通过 TMDB 查询合集名称。
    /// </para>
    /// </remarks>
    public class BoxSetManager : IServerEntryPoint
    {
        private const string TmdbCollectionProviderId = "TmdbCollection";
        private const int TimerDelayMilliseconds = 60000;

        private readonly ILibraryManager _libraryManager;
        private readonly ICollectionManager _collectionManager;
        private readonly ILoggerFactory _loggerFactory;
        private TmdbApi TmdbApi => DoubanPluginApiProvider.GetTmdb(_loggerFactory);
        private readonly Timer _timer;
        private readonly HashSet<string> _queuedTmdbCollection = new HashSet<string>(StringComparer.Ordinal);
        private readonly object _queueLock = new object();
        private readonly SemaphoreSlim _operationGate = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private readonly ILogger<BoxSetManager> _logger;
        private int _processing;
        private bool _disposed;

        public BoxSetManager(ILogManager logManager, ILibraryManager libraryManager, ICollectionManager collectionManager)
        {
            var loggerFactory = new EmbyLoggerFactory(logManager);
            _libraryManager = libraryManager;
            _collectionManager = collectionManager;
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<BoxSetManager>();
            _timer = new Timer(_ => OnTimerElapsed(), null, Timeout.Infinite, Timeout.Infinite);
        }

        /// <inheritdoc />
        public void Run()
        {
            _libraryManager.ItemUpdated += OnLibraryManagerItemUpdated;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (_queueLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _queuedTmdbCollection.Clear();
                try
                {
                    _timer.Change(Timeout.Infinite, Timeout.Infinite);
                }
                catch (ObjectDisposedException)
                {
                }
            }

            _libraryManager.ItemUpdated -= OnLibraryManagerItemUpdated;
            _disposeCts.Cancel();
            _timer.Dispose();
            GC.SuppressFinalize(this);
        }

        public async Task ScanLibrary(IProgress<double> progress, CancellationToken cancellationToken = default)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null || !config.EnableTmdbCollection || !config.EnableTmdb)
            {
                _logger.LogInformation("插件配置中未打开自动创建合集功能");
                progress?.Report(100);
                return;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            var token = linkedCts.Token;
            await _operationGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                await ScanLibraryCoreAsync(progress, token).ConfigureAwait(false);
            }
            finally
            {
                _operationGate.Release();
            }
        }

        private async Task ScanLibraryCoreAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var boxSets = GetAllBoxSetsFromLibrary();
            var movieCollections = GetMoviesFromLibrary();

            _logger.LogInformation("共找到 {Count} 个合集信息", movieCollections.Count);
            int index = 0;
            foreach (var (collectionId, collectionMovies) in movieCollections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(100.0 * index / movieCollections.Count);

                var collectionName = await ResolveCollectionNameAsync(collectionId, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(collectionName))
                {
                    index++;
                    continue;
                }

                var boxSet = FindBoxSet(boxSets, collectionId, collectionName);
                await AddMoviesToCollection(collectionId, collectionMovies, collectionName, boxSet, cancellationToken).ConfigureAwait(false);
                index++;
            }

            progress?.Report(100);
        }

        private async Task<string?> ResolveCollectionNameAsync(string collectionId, CancellationToken cancellationToken)
        {
            if (!int.TryParse(collectionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmdbCollectionId)
                || tmdbCollectionId <= 0)
            {
                return null;
            }

            try
            {
                var collection = await TmdbApi.GetCollectionAsync(tmdbCollectionId, null, null, cancellationToken).ConfigureAwait(false);
                return collection?.Name;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "获取 tmdb 合集信息失败，CollectionId: {CollectionId}", collectionId);
                return null;
            }
        }

        private async Task AddMoviesToCollection(
            string collectionId,
            IList<Movie> movies,
            string collectionName,
            BoxSet? boxSet,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (movies.Count < 2)
            {
                // 只有一个影片时不自动创建合集
                return;
            }

            var movieIds = movies.Select(m => m.InternalId).ToArray();
            if (boxSet is null)
            {
                _logger.LogInformation("创建合集 [{CollectionName}]，添加电影：{MoviesNames}", collectionName, string.Join(", ", movies.Select(m => m.Name)));
                boxSet = await _collectionManager.CreateCollection(new CollectionCreationOptions
                {
                    Name = collectionName,
                    ProviderIds = new ProviderIdDictionary
                    {
                        { MetadataProviders.TmdbCollection.ToString(), collectionId },
                        { MetadataProviders.Tmdb.ToString(), collectionId },
                    },
                }).ConfigureAwait(false);

                if (boxSet == null)
                {
                    _logger.LogWarning("创建合集失败，CollectionId: {CollectionId}", collectionId);
                    return;
                }

                EnsureCollectionProviderIds(boxSet, collectionId);
                cancellationToken.ThrowIfCancellationRequested();
                await _collectionManager.AddToCollection(boxSet.InternalId, movieIds).ConfigureAwait(false);

                // 等获取 boxset 元数据后再更新一次合集，用于修正刷新元数据后丢失关联电影的 BUG
                EnqueueCollection(collectionId);
            }
            else
            {
                _logger.LogInformation("更新合集 [{CollectionName}]，添加电影：{MoviesNames}", collectionName, string.Join(", ", movies.Select(m => m.Name)));
                EnsureCollectionProviderIds(boxSet, collectionId);
                cancellationToken.ThrowIfCancellationRequested();
                await _collectionManager.AddToCollection(boxSet.InternalId, movieIds).ConfigureAwait(false);
            }
        }

        private void EnsureCollectionProviderIds(BoxSet boxSet, string collectionId)
        {
            var needsUpdate = !string.Equals(boxSet.GetProviderId(MetadataProviders.TmdbCollection), collectionId, StringComparison.Ordinal)
                || !string.Equals(boxSet.GetProviderId(MetadataProviders.Tmdb), collectionId, StringComparison.Ordinal);
            if (!needsUpdate)
            {
                return;
            }

            boxSet.SetProviderId(MetadataProviders.TmdbCollection, collectionId);
            boxSet.SetProviderId(MetadataProviders.Tmdb, collectionId);
            try
            {
                _libraryManager.UpdateItem(boxSet, boxSet.Parent, ItemUpdateType.MetadataEdit);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "更新合集 ProviderId 失败，CollectionId: {CollectionId}", collectionId);
            }
        }

        private static bool MatchesCollection(BoxSet boxSet, string collectionId)
        {
            return string.Equals(boxSet.GetProviderId(MetadataProviders.TmdbCollection), collectionId, StringComparison.Ordinal)
                || string.Equals(boxSet.GetProviderId(MetadataProviders.Tmdb), collectionId, StringComparison.Ordinal);
        }

        private static BoxSet? FindBoxSet(IReadOnlyCollection<BoxSet> boxSets, string collectionId, string collectionName)
        {
            var providerMatch = boxSets.FirstOrDefault(b => MatchesCollection(b, collectionId));
            if (providerMatch != null)
            {
                return providerMatch;
            }

            // 兼容旧版仅按名称关联的合集；仅在没有 ProviderId 且同名唯一时采用，避免同名误合并
            var legacyMatches = boxSets.Where(b =>
                string.Equals(b.Name, collectionName, StringComparison.Ordinal)
                && string.IsNullOrEmpty(b.GetProviderId(MetadataProviders.TmdbCollection))
                && string.IsNullOrEmpty(b.GetProviderId(MetadataProviders.Tmdb))).ToList();
            return legacyMatches.Count == 1 ? legacyMatches[0] : null;
        }

        private IReadOnlyCollection<BoxSet> GetAllBoxSetsFromLibrary()
        {
            return _libraryManager.QueryItemsCompat(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "BoxSet" },
                Recursive = true
            }).Select(b => b as BoxSet).Where(b => b != null).Cast<BoxSet>().ToList();
        }

        /// <summary>
        /// 按 TMDB 合集 ID 对媒体库中的影片分组。
        /// </summary>
        /// <returns>合集 ID 到影片列表的映射。</returns>
        public IDictionary<string, IList<Movie>> GetMoviesFromLibrary()
        {
            var collectionMoviesMap = new Dictionary<string, IList<Movie>>();

            foreach (var library in GetCollectionFolders())
            {
                // 判断当前媒体库是否是电影，并开启了豆瓣元数据插件
                var typeOptions = _libraryManager.GetLibraryOptions(library)?.TypeOptions;
                if (typeOptions == null)
                {
                    continue;
                }

                if (typeOptions.FirstOrDefault(x => x.Type == "Movie" && (x.MetadataFetchers?.Contains(Plugin.PluginName) ?? false)) == null)
                {
                    continue;
                }

                var startIndex = 0;
                var pagesize = 1000;

                while (true)
                {
                    var movies = _libraryManager.QueryItemsCompat(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { "Movie" },
                        IsVirtualItem = false,
                        OrderBy = new[] { ("SortName", SortOrder.Ascending) },
                        Parent = library,
                        StartIndex = startIndex,
                        Limit = pagesize,
                        Recursive = true,
                        HasAnyProviderId = new[] { TmdbCollectionProviderId }
                    }).Select(b => b as Movie).Where(m => m != null).Cast<Movie>().ToList();

                    foreach (var movie in movies)
                    {
                        var collectionId = movie.GetProviderId(MetadataProviders.TmdbCollection);
                        if (string.IsNullOrEmpty(collectionId))
                        {
                            continue;
                        }

                        if (collectionMoviesMap.TryGetValue(collectionId, out var movieList))
                        {
                            movieList.Add(movie);
                        }
                        else
                        {
                            collectionMoviesMap[collectionId] = new List<Movie>() { movie };
                        }
                    }

                    if (movies.Count < pagesize)
                    {
                        break;
                    }

                    startIndex += pagesize;
                }
            }

            return collectionMoviesMap;
        }

        private IEnumerable<BaseItem> GetCollectionFolders()
        {
            return _libraryManager.QueryItemsCompat(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "CollectionFolder" },
                Parent = _libraryManager.RootFolder
            });
        }

        private void OnLibraryManagerItemUpdated(object sender, ItemChangeEventArgs e)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null || !config.EnableTmdbCollection || !config.EnableTmdb)
            {
                return;
            }

            // 目前只支持电影
            if (e.Item is not Movie movie || e.Item.LocationType == LocationType.Virtual)
            {
                return;
            }

            var collectionId = movie.GetProviderId(MetadataProviders.TmdbCollection);
            if (string.IsNullOrEmpty(collectionId))
            {
                return;
            }

            // 判断 item 所在的媒体库是否是电影，并开启了豆瓣元数据插件
            var typeOptions = _libraryManager.GetLibraryOptions(movie)?.TypeOptions;
            if (typeOptions == null)
            {
                return;
            }

            if (typeOptions.FirstOrDefault(x => x.Type == "Movie" && (x.MetadataFetchers?.Contains(Plugin.PluginName) ?? false)) == null)
            {
                return;
            }

            EnqueueCollection(collectionId);
        }

        private void OnTimerElapsed()
        {
            _ = ProcessQueuedCollectionsAsync();
        }

        private void EnqueueCollection(string collectionId)
        {
            if (string.IsNullOrWhiteSpace(collectionId))
            {
                return;
            }

            lock (_queueLock)
            {
                if (_disposed)
                {
                    return;
                }

                _queuedTmdbCollection.Add(collectionId);
                if (Volatile.Read(ref _processing) == 0)
                {
                    ScheduleTimerLocked(TimerDelayMilliseconds);
                }
            }
        }

        private void ScheduleTimerLocked(int delayMilliseconds)
        {
            try
            {
                _timer.Change(delayMilliseconds, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task ProcessQueuedCollectionsAsync()
        {
            if (Interlocked.Exchange(ref _processing, 1) != 0)
            {
                lock (_queueLock)
                {
                    if (!_disposed && _queuedTmdbCollection.Count > 0)
                    {
                        ScheduleTimerLocked(TimerDelayMilliseconds);
                    }
                }

                return;
            }

            try
            {
                string[] tmdbCollectionIds;
                lock (_queueLock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    ScheduleTimerLocked(Timeout.Infinite);
                    tmdbCollectionIds = _queuedTmdbCollection.ToArray();
                    _queuedTmdbCollection.Clear();
                }

                if (tmdbCollectionIds.Length == 0)
                {
                    return;
                }

                var cancellationToken = _disposeCts.Token;
                await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var boxSets = GetAllBoxSetsFromLibrary();
                    var movies = GetMoviesFromLibrary();
                    foreach (var collectionId in tmdbCollectionIds)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            if (!movies.TryGetValue(collectionId, out var collectionMovies))
                            {
                                continue;
                            }

                            var collectionName = await ResolveCollectionNameAsync(collectionId, cancellationToken).ConfigureAwait(false);
                            if (string.IsNullOrEmpty(collectionName))
                            {
                                continue;
                            }

                            var boxSet = FindBoxSet(boxSets, collectionId, collectionName);
                            await AddMoviesToCollection(collectionId, collectionMovies, collectionName, boxSet, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "自动创建合集失败，CollectionId: {CollectionId}", collectionId);
                        }
                    }
                }
                finally
                {
                    _operationGate.Release();
                }
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
                // 插件卸载时正常退出
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "自动创建合集定时任务执行失败");
            }
            finally
            {
                Interlocked.Exchange(ref _processing, 0);
                lock (_queueLock)
                {
                    if (!_disposed && _queuedTmdbCollection.Count > 0)
                    {
                        ScheduleTimerLocked(TimerDelayMilliseconds);
                    }
                }
            }
        }
    }
}
