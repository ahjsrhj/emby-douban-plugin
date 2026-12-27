using System;
using ILogManager = MediaBrowser.Model.Logging.ILogManager;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.DoubanPlugin.Core;
using Emby.Plugin.DoubanPlugin.Providers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Emby.Plugin.DoubanPlugin.ScheduledTasks
{
    /// <summary>
    /// 重新刮削之前刮削失败的影片。
    /// </summary>
    public class RefreshMetadataTask : IScheduledTask
    {
        private readonly ILogger<RefreshMetadataTask> _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;

        /// <summary>
        /// Initializes a new instance of the <see cref="RefreshMetadataTask"/> class.
        /// </summary>
        public RefreshMetadataTask(ILogManager logManager, ILibraryManager libraryManager, IProviderManager providerManager)
        {
            _logger = new EmbyLoggerFactory(logManager).CreateLogger<RefreshMetadataTask>();
            _libraryManager = libraryManager;
            _providerManager = providerManager;
        }

        /// <inheritdoc />
        public string Name => "重新刮削失败的影片";

        /// <inheritdoc />
        // Key 沿用旧值，保持已有计划任务与触发器不被重建
        public string Key => "DoubanPluginRefreshMissingMetadata";

        /// <inheritdoc />
        public string Description => "重新刮削同时缺少豆瓣和 TMDB ID 的影片/剧集";

        /// <inheritdoc />
        public string Category => Plugin.PluginName;

        /// <inheritdoc />
        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // 无默认触发器，仅手动执行
            return Enumerable.Empty<TaskTriggerInfo>();
        }

        /// <inheritdoc />
        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger.LogInformation("Starting task to refresh items with missing provider IDs.");

            var itemsToRefresh = GetItemsWithoutProviderIds(cancellationToken);
            int totalItems = itemsToRefresh.Count;
            int processedCount = 0;

            if (totalItems == 0)
            {
                _logger.LogInformation("No items found missing both Douban and TMDB provider IDs.");
                progress?.Report(100);
                return;
            }

            _logger.LogInformation("Found {Count} items to refresh.", totalItems);

            foreach (var item in itemsToRefresh)
            {
                cancellationToken.ThrowIfCancellationRequested();

                _logger.LogDebug("Queueing refresh for item: {Name} (Id: {Id})", item.Name, item.Id);

                try
                {
                    var refreshOptions = new MetadataRefreshOptions(new DoubanPluginDirectoryService())
                    {
                        MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                        ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                        ReplaceAllMetadata = false,
                        ReplaceAllImages = false,
                    };

                    _providerManager.QueueRefresh(item.InternalId, refreshOptions, RefreshPriority.Normal);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Queueing refresh failed for item: {Name} (Id: {Id})", item.Name, item.Id);
                }

                processedCount++;
                progress?.Report(processedCount * 100.0 / totalItems);

                // 等待5秒，避免短时间内请求过多
                await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation("Finished queueing refreshes for {Count} items.", totalItems);
        }

        private List<BaseItem> GetItemsWithoutProviderIds(CancellationToken cancellationToken)
        {
            var result = new List<BaseItem>();
            var libraries = _libraryManager.QueryItemsCompat(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "CollectionFolder" },
                Parent = _libraryManager.RootFolder,
            });

            foreach (var library in libraries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var typeOptions = _libraryManager.GetLibraryOptions(library)?.TypeOptions;
                if (typeOptions == null)
                {
                    continue;
                }

                const int pageSize = 500;
                var startIndex = 0;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var items = _libraryManager.QueryItemsCompat(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { "Movie", "Series" },
                        IsVirtualItem = false,
                        Recursive = true,
                        Parent = library,
                        StartIndex = startIndex,
                        Limit = pageSize,
                    });

                    foreach (var item in items)
                    {
                        var itemType = item is MediaBrowser.Controller.Entities.TV.Series ? "Series" : "Movie";
                        var pluginEnabled = typeOptions.Any(x =>
                            string.Equals(x.Type, itemType, StringComparison.OrdinalIgnoreCase)
                            && (x.MetadataFetchers?.Contains(Plugin.PluginName) ?? false));
                        if (!pluginEnabled)
                        {
                            continue;
                        }

                        var hasDoubanId = !string.IsNullOrWhiteSpace(item.GetProviderId(BaseProvider.DoubanProviderId));
                        var hasTmdbId = !string.IsNullOrWhiteSpace(item.GetProviderId(MetadataProviders.Tmdb));
                        if (!hasDoubanId && !hasTmdbId)
                        {
                            result.Add(item);
                        }
                    }

                    if (items.Count < pageSize)
                    {
                        break;
                    }

                    startIndex += pageSize;
                }
            }

            return result;
        }
    }
}
