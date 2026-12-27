using System;
using ILogManager = MediaBrowser.Model.Logging.ILogManager;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.DoubanPlugin.Api;
using Emby.Plugin.DoubanPlugin.Core;
using Emby.Plugin.DoubanPlugin.Model;
using Microsoft.Extensions.Logging;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace Emby.Plugin.DoubanPlugin.Controllers
{
    /// <summary>
    /// 图片代理请求。
    /// </summary>
    [Route("/emby/Plugins/DoubanPlugin/Image", "GET")]
    public class GetImageInfo
    {
        /// <summary>
        /// 原始图片地址。
        /// </summary>
        public string url { get; set; }
    }

    /// <summary>
    /// 豆瓣登录状态检查请求。
    /// </summary>
    [Route("/emby/Plugins/DoubanPlugin/DoubanCheckLogin", "GET")]
    public class DoubanCheckLoginRequest
    {
    }

    /// <summary>
    /// 图片代理服务。
    /// </summary>
    [Unauthenticated]
    public class ImageService : IService, IRequiresRequest
    {
        private const long MaxImageBytes = 20 * 1024 * 1024;
        private static readonly SemaphoreSlim ConcurrencyGate = new(16, 16);

        private readonly IHttpResultFactory _resultFactory;
        private readonly IHttpClient _httpClient;

        /// <summary>
        /// Gets or sets the request context.
        /// </summary>
        public IRequest Request { get; set; }

        /// <summary>
        /// Initializes a new instance of the <see cref="ImageService"/> class.
        /// </summary>
        public ImageService(IHttpResultFactory resultFactory, IHttpClient httpClient)
        {
            _resultFactory = resultFactory;
            _httpClient = httpClient;
        }

        /// <summary>
        /// 代理访问豆瓣图片。
        /// </summary>
        /// <param name="request">请求参数。</param>
        /// <returns>图片响应。</returns>
        public async Task<object> Get(GetImageInfo request)
        {
            var url = request?.url;
            if (string.IsNullOrEmpty(url))
            {
                throw new ResourceNotFoundException();
            }

            // 该接口匿名开放，只允许代理豆瓣图床域名，避免未授权 SSRF
            if (!IsAllowedDoubanImageUrl(url))
            {
                throw new ResourceNotFoundException();
            }

            var cancellationToken = Request?.CancellationToken ?? CancellationToken.None;
            await ConcurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var options = new HttpRequestOptions
                {
                    Url = url,
                    UserAgent = DoubanApi.HTTP_USER_AGENT,
                    Referer = DoubanApi.HTTP_REFERER,
                    CancellationToken = cancellationToken,
                    TimeoutMs = 15000,
                    ThrowOnErrorResponse = false
                };

                var response = await _httpClient.GetResponse(options).ConfigureAwait(false);
                if ((int)response.StatusCode < 200 || (int)response.StatusCode >= 300)
                {
                    response.Content?.Dispose();
                    throw new ResourceNotFoundException();
                }

                // 不信任自动重定向后的最终地址，必须仍落在受控的豆瓣图床内
                if (!IsAllowedDoubanImageUrl(response.ResponseUrl ?? url)
                    || !IsImageContentType(response.ContentType))
                {
                    response.Content?.Dispose();
                    throw new ResourceNotFoundException();
                }

                if (response.ContentLength.HasValue && response.ContentLength.Value > MaxImageBytes)
                {
                    response.Content?.Dispose();
                    throw new ResourceNotFoundException();
                }

                using var source = response.Content;
                if (source == null)
                {
                    throw new ResourceNotFoundException();
                }

                var buffer = new MemoryStream();
                try
                {
                    var copyBuffer = new byte[81920];
                    int read;
                    while ((read = await source.ReadAsync(copyBuffer.AsMemory(0, copyBuffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + read > MaxImageBytes)
                        {
                            throw new ResourceNotFoundException();
                        }

                        buffer.Write(copyBuffer, 0, read);
                    }

                    if (buffer.Length == 0)
                    {
                        throw new ResourceNotFoundException();
                    }

                    buffer.Position = 0;
                    return _resultFactory.GetResult(Request, buffer, response.ContentType, new Dictionary<string, string>());
                }
                catch
                {
                    buffer.Dispose();
                    throw;
                }
            }
            finally
            {
                ConcurrencyGate.Release();
            }
        }

        /// <summary>
        /// 判断 url 是否指向豆瓣图床域名（http/https）。
        /// </summary>
        /// <param name="url">待校验的 url。</param>
        /// <returns>是豆瓣图床域名时返回 true。</returns>
        public static bool IsAllowedDoubanImageUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(uri.UserInfo)
                || (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.Port != 80)
                || (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && uri.Port != 443))
            {
                return false;
            }

            var host = uri.IdnHost;
            return string.Equals(host, "doubanio.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".doubanio.com", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 判断 Content-Type 是否为图片类型。
        /// </summary>
        /// <param name="mediaType">上游返回的 media type。</param>
        /// <returns>是图片类型时返回 true。</returns>
        public static bool IsImageContentType(string mediaType)
        {
            return !string.IsNullOrEmpty(mediaType)
                && mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 检查豆瓣 cookie 是否失效。
    /// </summary>
    public class DoubanCheckLoginService : IService, IRequiresRequest
    {
        private readonly DoubanApi _doubanApi;

        /// <summary>
        /// Gets or sets the request context.
        /// </summary>
        public IRequest Request { get; set; }

        /// <summary>
        /// Initializes a new instance of the <see cref="DoubanCheckLoginService"/> class.
        /// </summary>
        public DoubanCheckLoginService(ILogManager logManager)
        {
            _doubanApi = DoubanPluginApiProvider.GetDouban(new EmbyLoggerFactory(logManager));
        }

        /// <summary>
        /// 检查豆瓣登录状态。
        /// </summary>
        /// <param name="request">请求参数。</param>
        /// <returns>登录状态。</returns>
        public async Task<object> Get(DoubanCheckLoginRequest request)
        {
            var loginInfo = await _doubanApi
                .GetLoginInfoAsync(Request?.CancellationToken ?? CancellationToken.None)
                .ConfigureAwait(false);
            return new ApiResult(loginInfo.IsLogined ? 1 : 0, loginInfo.Name);
        }
    }
}
