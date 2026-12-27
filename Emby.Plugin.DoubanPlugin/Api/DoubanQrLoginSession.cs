using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Plugin.DoubanPlugin.Api
{
    /// <summary>
    /// 豆瓣扫码登录会话。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 豆瓣网页登录已改为 accounts.douban.com 的单页应用，常规的表单登录接口需要 App 端 apikey，
    /// 因此这里采用其 <c>/j/mobile/</c> 系列的扫码登录接口（无需 apikey）：
    /// 创建二维码 → 用户用豆瓣 App 扫码 → 轮询状态 → 登录态通过 Set-Cookie 下发。
    /// </para>
    /// <para>
    /// 整个流程由服务端发起，因此 Cookie 落在服务端，插件可直接接管并写入插件配置，
    /// 用户无需手工复制 Cookie。
    /// </para>
    /// </remarks>
    public sealed class DoubanQrLoginSession : IDisposable
    {
        private const string AccountsBase = "https://accounts.douban.com/";
        private const string QrCodeApi = AccountsBase + "j/mobile/login/qrlogin_code";
        private const string QrStatusApi = AccountsBase + "j/mobile/login/qrlogin_status";
        private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan MinimumRequestInterval = TimeSpan.FromSeconds(1);

        private readonly CookieContainer _cookieContainer = new CookieContainer();
        private readonly HttpClient _httpClient;
        private readonly SemaphoreSlim _operationLock = new SemaphoreSlim(1, 1);
        private int _disposed;
        private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;

        /// <summary>
        /// Initializes a new instance of the <see cref="DoubanQrLoginSession"/> class.
        /// </summary>
        public DoubanQrLoginSession()
        {
            var handler = new HttpClientHandler
            {
                UseCookies = true,
                CookieContainer = _cookieContainer,
                AllowAutoRedirect = true
            };

            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(25)
            };
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DoubanApi.HTTP_USER_AGENT);
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", AccountsBase + "passport/login");
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://accounts.douban.com");
            CreatedAtUtc = DateTimeOffset.UtcNow;
        }

        /// <summary>
        /// Gets the session creation time.
        /// </summary>
        public DateTimeOffset CreatedAtUtc { get; }

        /// <summary>
        /// Gets a value indicating whether the session has exceeded its lifetime.
        /// </summary>
        public bool IsExpired => DateTimeOffset.UtcNow - CreatedAtUtc >= SessionLifetime;

        /// <summary>
        /// 获取二维码对应的登录码。
        /// </summary>
        public string? Code { get; private set; }

        /// <summary>
        /// 获取二维码图片地址（需要带 Referer 与会话 Cookie 才能访问）。
        /// </summary>
        public string? ImageUrl { get; private set; }

        /// <summary>
        /// 获取扫码后跳转的地址。
        /// </summary>
        public string? LoginUrl { get; private set; }

        /// <summary>
        /// 创建二维码。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>创建成功返回 true。</returns>
        public async Task<bool> CreateAsync(CancellationToken cancellationToken)
        {
            await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                await WaitForMinimumRequestIntervalAsync(cancellationToken).ConfigureAwait(false);

                using var content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var response = await _httpClient
                    .PostAsync(new Uri(QrCodeApi), content, cancellationToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    return false;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;

                if (!root.TryGetProperty("payload", out var payload))
                {
                    return false;
                }

                Code = payload.TryGetProperty("code", out var code) ? code.GetString() : null;
                ImageUrl = payload.TryGetProperty("img", out var img) ? img.GetString() : null;
                LoginUrl = payload.TryGetProperty("login_url", out var url) ? url.GetString() : null;
                if (!string.IsNullOrWhiteSpace(ImageUrl))
                {
                    ImageUrl = new Uri(new Uri(AccountsBase), ImageUrl).AbsoluteUri;
                }

                return !string.IsNullOrEmpty(Code) && !string.IsNullOrEmpty(ImageUrl);
            }
            finally
            {
                _operationLock.Release();
            }
        }

        /// <summary>
        /// 轮询扫码登录状态。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>登录状态：pending / scan / login。</returns>
        public async Task<string> PollAsync(CancellationToken cancellationToken)
        {
            await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                await WaitForMinimumRequestIntervalAsync(cancellationToken).ConfigureAwait(false);

                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["code"] = Code ?? string.Empty
                });

                using var response = await _httpClient
                    .PostAsync(new Uri(QrStatusApi), form, cancellationToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    return "error";
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;

                if (root.TryGetProperty("payload", out var payload)
                    && payload.TryGetProperty("login_status", out var status))
                {
                    return (status.GetString() ?? "pending").Trim().ToLowerInvariant();
                }

                return "expired";
            }
            finally
            {
                _operationLock.Release();
            }
        }

        /// <summary>
        /// 取出本次登录得到的 Cookie 串（格式：<c>name=value; name2=value2</c>）。
        /// </summary>
        /// <returns>Cookie 串，未登录时返回空字符串。</returns>
        public string GetCookieString()
        {
            var uri = new Uri("https://www.douban.com/");
            var cookies = _cookieContainer.GetCookies(uri);
            var parts = new List<string>();

            foreach (Cookie cookie in cookies)
            {
                if (string.IsNullOrEmpty(cookie.Value))
                {
                    continue;
                }

                // bid 是匿名访问的会话标识，登录态由 db-clid / uid 等决定，无需保留
                if (cookie.Name.Equals("bid", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                parts.Add(cookie.Name + "=" + cookie.Value);
            }

            return string.Join("; ", parts);
        }

        /// <summary>
        /// 代理下载二维码图片（豆瓣要求带 Referer 与会话 Cookie）。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>PNG 图片字节，失败时返回空数组。</returns>
        public async Task<byte[]> GetQrImageAsync(CancellationToken cancellationToken)
        {
            await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                if (string.IsNullOrEmpty(ImageUrl) || !IsAllowedQrImageUrl(ImageUrl))
                {
                    return Array.Empty<byte>();
                }

                using var response = await _httpClient
                    .GetAsync(new Uri(ImageUrl), cancellationToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    return Array.Empty<byte>();
                }

                return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _operationLock.Release();
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _httpClient.CancelPendingRequests();
            _httpClient.Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(DoubanQrLoginSession));
            }
        }

        private async Task WaitForMinimumRequestIntervalAsync(CancellationToken cancellationToken)
        {
            var elapsed = DateTimeOffset.UtcNow - _lastRequestAt;
            if (elapsed < MinimumRequestInterval)
            {
                await Task.Delay(MinimumRequestInterval - elapsed, cancellationToken).ConfigureAwait(false);
            }

            _lastRequestAt = DateTimeOffset.UtcNow;
        }

        private static bool IsAllowedQrImageUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || uri.Port != 443)
            {
                return false;
            }

            var host = uri.IdnHost;
            return string.Equals(host, "douban.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".douban.com", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "doubanio.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".doubanio.com", StringComparison.OrdinalIgnoreCase);
        }
    }
}
