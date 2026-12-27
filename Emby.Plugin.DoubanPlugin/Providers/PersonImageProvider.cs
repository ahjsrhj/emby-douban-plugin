using Emby.Plugin.DoubanPlugin.Api;
using ILogManager = MediaBrowser.Model.Logging.ILogManager;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Plugin.DoubanPlugin.Providers
{
    public class PersonImageProvider : BaseProvider, IRemoteImageProvider
    {
        public PersonImageProvider(ILogManager logManager, IHttpClient httpClient, ILibraryManager libraryManager)
            : base(logManager, httpClient, libraryManager)
        {
        }

        /// <inheritdoc />
        public string Name => Plugin.PluginName;

        /// <inheritdoc />
        public bool Supports(BaseItem item) => item is Person;

        /// <inheritdoc />
        public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
        {
            yield return ImageType.Primary;
        }

        /// <inheritdoc />
        public async Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, LibraryOptions libraryOptions, CancellationToken cancellationToken)
        {
            var list = new List<RemoteImageInfo>();
            var cid = item.GetProviderId(DoubanPersonProviderId);
            var metaSource = item.GetMetaSource(Plugin.ProviderId);
            this.Log($"GetImages for item: {item.Name} [metaSource]: {metaSource}");
            if (!string.IsNullOrEmpty(cid))
            {
                var celebrity = await this._doubanApi.GetCelebrityAsync(cid, cancellationToken).ConfigureAwait(false);
                if (celebrity != null && !string.IsNullOrEmpty(celebrity.Img))
                {
                    list.Add(new RemoteImageInfo
                    {
                        ProviderName = this.Name,
                        Url = this.GetProxyImageUrl(celebrity.Img),
                        Type = ImageType.Primary,
                        Language = "zh",
                    });
                }

                var photos = await this._doubanApi.GetCelebrityPhotosAsync(cid, cancellationToken).ConfigureAwait(false);
                photos?.ForEach(x =>
                {
                    // 过滤不是竖图
                    if (x == null || string.IsNullOrEmpty(x.Raw) || x.Width < 400 || x.Height < x.Width * 1.3)
                    {
                        return;
                    }

                    list.Add(new RemoteImageInfo
                    {
                        ProviderName = this.Name,
                        Url = this.GetProxyImageUrl(x.Raw),
                        Width = x.Width,
                        Height = x.Height,
                        Type = ImageType.Primary,
                        Language = "zh",
                    });
                });
            }

            var tmdbId = item.GetProviderId(MetadataProviders.Tmdb);
            if (TryParsePositiveInt(tmdbId, out var tmdbIdValue))
            {
                var person = await this._tmdbApi.GetPersonAsync(tmdbIdValue, cancellationToken).ConfigureAwait(false);
                var preferredLanguage = item.GetPreferredMetadataLanguage();
                if (person != null && !string.IsNullOrWhiteSpace(person.ProfilePath))
                {
                    AddImage(list, this.Name, this._tmdbApi.GetProfileUrl(person.ProfilePath), preferredLanguage);
                }

                if (person?.Images?.Profiles != null)
                {
                    foreach (var image in person.Images.Profiles)
                    {
                        if (string.IsNullOrWhiteSpace(image.FilePath))
                        {
                            continue;
                        }

                        AddImage(
                            list,
                            this.Name,
                            this._tmdbApi.GetProfileUrl(image.FilePath),
                            this.AdjustImageLanguage(image.Iso_639_1, preferredLanguage),
                            image.Width,
                            image.Height);
                    }
                }
            }

            if (list.Count == 0)
            {
                this.Log($"Got images failed because the images of \"{item.Name}\" is empty!");
            }
            return list;
        }

        private static void AddImage(
            IList<RemoteImageInfo> list,
            string providerName,
            string? url,
            string? language,
            int width = 0,
            int height = 0)
        {
            if (string.IsNullOrEmpty(url) || list.Any(x => string.Equals(x.Url, url, StringComparison.Ordinal)))
            {
                return;
            }

            list.Add(new RemoteImageInfo
            {
                ProviderName = providerName,
                Url = url,
                Type = ImageType.Primary,
                Language = language,
                Width = width,
                Height = height,
            });
        }

    }
}
