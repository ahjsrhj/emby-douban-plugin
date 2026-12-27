using Emby.Plugin.DoubanPlugin.Model;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Plugin.DoubanPlugin.Api
{
    public class OmdbApi : IDisposable
    {
        private readonly ILogger<OmdbApi> _logger;
        private readonly IMemoryCache _memoryCache;
        private readonly HttpClient httpClient;

        public OmdbApi(ILoggerFactory loggerFactory)
        {
            _logger = loggerFactory.CreateLogger<OmdbApi>();
            _memoryCache = new MemoryCache(new MemoryCacheOptions());
            httpClient = new HttpClient();
            httpClient.Timeout = TimeSpan.FromSeconds(5);
        }

        /// <summary>
        /// 通过imdb获取信息（会返回最新的imdb id）
        /// </summary>
        /// <param name="id">imdb id</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async Task<OmdbItem?> GetByImdbID(string id, CancellationToken cancellationToken)
        {
            if (!this.IsEnable())
            {
                return null;
            }

            var cacheKey = $"GetByImdbID_{id}";
            var expiredOption = new MemoryCacheEntryOptions() { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30) };
            if (this._memoryCache.TryGetValue<OmdbItem?>(cacheKey, out var item))
            {
                return item;
            }

            try
            {
                var apiKey = Plugin.Instance?.Configuration?.OmdbApiKey?.Trim() ?? string.Empty;
                var url = $"https://www.omdbapi.com/?i={Uri.EscapeDataString(id)}&apikey={Uri.EscapeDataString(apiKey)}";
                item = await this.httpClient.GetFromJsonAsync<OmdbItem>(url, cancellationToken).ConfigureAwait(false);
                _memoryCache.Set(cacheKey, item, expiredOption);
                return item;
            }
            catch (Exception ex)
            {
                this._logger.LogError(ex, "GetByImdbID error. id: {0}", id);
                _memoryCache.Set<OmdbItem?>(cacheKey, null, expiredOption);
                return null;
            }
        }


        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _memoryCache.Dispose();
                httpClient.Dispose();
            }
        }

        private bool IsEnable()
        {
            var config = Plugin.Instance?.Configuration;
            return config != null
                && config.EnableTmdb
                && !string.IsNullOrWhiteSpace(config.OmdbApiKey);
        }
    }
}
