using System;
using System.Net;
using System.Reflection;
using System.Linq;
using MediaBrowser.Model.Plugins;

namespace Emby.Plugin.DoubanPlugin.Configuration;


/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public const int MAX_CAST_MEMBERS = 15;
    public const int MAX_SEARCH_RESULT = 5;
    private const int MaxCookieLength = 16 * 1024;
    private const int MaxApiKeyLength = 512;
    private const int MaxUrlLength = 2048;
    private const int MaxHostLength = 253;

    /// <summary>
    /// 插件版本
    /// </summary>
    public string Version { get; } = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? string.Empty;

    public string DoubanCookies { get; set; } = string.Empty;
    /// <summary>
    /// 豆瓣开启防封禁
    /// </summary>
    public bool EnableDoubanAvoidRiskControl { get; set; } = false;
    /// <summary>
    /// 豆瓣海报使用大图
    /// </summary>
    public bool EnableDoubanLargePoster { get; set; } = true;
    /// <summary>
    /// 豆瓣背景图使用原图
    /// </summary>
    public bool EnableDoubanBackdropRaw { get; set; } = false;
    /// <summary>
    /// 豆瓣图片代理地址
    /// </summary>
    public string DoubanImageProxyBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// 启用获取tmdb元数据
    /// </summary>
    public bool EnableTmdb { get; set; } = true;

    /// <summary>
    /// 启用显示tmdb搜索结果
    /// </summary>
    public bool EnableTmdbSearch { get; set; } = false;

    /// <summary>
    /// 启用tmdb自动匹配
    /// </summary>
    public bool EnableTmdbMatch { get; set; } = true;

    /// <summary>
    /// 启用tmdb获取背景图
    /// </summary>
    public bool EnableTmdbBackdrop { get; set; } = true;

    /// <summary>
    /// 启用tmdb获取商标
    /// </summary>
    public bool EnableTmdbLogo { get; set; } = true;
    
    /// <summary>
    /// 是否根据电影系列自动创建合集
    /// </summary>
    public bool EnableTmdbCollection { get; set; } = true;
    /// <summary>
    /// 启用tmdb获取成人内容
    /// </summary>
    public bool EnableTmdbAdult { get; set; } = false;
    /// <summary>
    /// 是否获取tmdb分级信息
    /// </summary>
    public bool EnableTmdbOfficialRating { get; set; } = true;
    /// <summary>
    /// tmdb api key
    /// </summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>
    /// OMDb API Key（可选，用于修正旧 IMDb ID）
    /// </summary>
    public string OmdbApiKey { get; set; } = string.Empty;

    /// <summary>
    /// tmdb api host
    /// </summary>
    public string TmdbHost { get; set; } = string.Empty;
    /// <summary>
    /// 代理服务器类型：空、http、https 或 socks5
    /// </summary>
    public string TmdbProxyType { get; set; } = string.Empty;
    /// <summary>
    /// 代理服务器端口
    /// </summary>
    public string TmdbProxyPort { get; set; } = string.Empty;
    /// <summary>
    /// 代理服务器 host
    /// </summary>
    public string TmdbProxyHost { get; set; } = string.Empty;

    /// <summary>
    /// 创建用于并发更新的配置副本。
    /// </summary>
    public PluginConfiguration Clone()
    {
        return new PluginConfiguration
        {
            DoubanCookies = DoubanCookies ?? string.Empty,
            EnableDoubanAvoidRiskControl = EnableDoubanAvoidRiskControl,
            EnableDoubanLargePoster = EnableDoubanLargePoster,
            EnableDoubanBackdropRaw = EnableDoubanBackdropRaw,
            DoubanImageProxyBaseUrl = DoubanImageProxyBaseUrl ?? string.Empty,
            EnableTmdb = EnableTmdb,
            EnableTmdbSearch = EnableTmdbSearch,
            EnableTmdbMatch = EnableTmdbMatch,
            EnableTmdbBackdrop = EnableTmdbBackdrop,
            EnableTmdbLogo = EnableTmdbLogo,
            EnableTmdbCollection = EnableTmdbCollection,
            EnableTmdbAdult = EnableTmdbAdult,
            EnableTmdbOfficialRating = EnableTmdbOfficialRating,
            TmdbApiKey = TmdbApiKey ?? string.Empty,
            OmdbApiKey = OmdbApiKey ?? string.Empty,
            TmdbHost = TmdbHost ?? string.Empty,
            TmdbProxyType = TmdbProxyType ?? string.Empty,
            TmdbProxyHost = TmdbProxyHost ?? string.Empty,
            TmdbProxyPort = TmdbProxyPort ?? string.Empty,
        };
    }

    /// <summary>
    /// 校验配置，避免非法代理/URL 在客户端初始化时抛异常。
    /// </summary>
    public bool TryValidate(out string error)
    {
        error = string.Empty;

        if ((DoubanCookies?.Length ?? 0) > MaxCookieLength)
        {
            error = "豆瓣 Cookie 过长";
            return false;
        }

        if ((TmdbApiKey?.Length ?? 0) > MaxApiKeyLength)
        {
            error = "TMDB API Key 过长";
            return false;
        }

        if ((OmdbApiKey?.Length ?? 0) > MaxApiKeyLength)
        {
            error = "OMDb API Key 过长";
            return false;
        }

        var imageProxyBaseUrl = DoubanImageProxyBaseUrl?.Trim() ?? string.Empty;
        if (imageProxyBaseUrl.Length > MaxUrlLength
            || (!string.IsNullOrEmpty(imageProxyBaseUrl) && !IsValidHttpUrl(imageProxyBaseUrl)))
        {
            error = "豆瓣图片代理地址必须是有效的 http/https 地址";
            return false;
        }

        var tmdbHost = TmdbHost?.Trim() ?? string.Empty;
        if (tmdbHost.Length > MaxHostLength || (!string.IsNullOrEmpty(tmdbHost) && !IsValidHost(tmdbHost)))
        {
            error = "TMDB 主机地址不合法，只填写域名或 IP，不要包含协议或路径";
            return false;
        }

        var proxyType = TmdbProxyType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrEmpty(proxyType))
        {
            return true;
        }

        if (proxyType != "http" && proxyType != "https" && proxyType != "socks5")
        {
            error = "代理类型仅支持 http、https 或 socks5";
            return false;
        }

        var proxyHost = TmdbProxyHost?.Trim() ?? string.Empty;
        if (proxyHost.Length > MaxHostLength || !IsValidHost(proxyHost))
        {
            error = "代理主机不能为空，且只填写域名或 IP";
            return false;
        }

        if (!int.TryParse(TmdbProxyPort?.Trim(), out var port) || port < 1 || port > 65535)
        {
            error = "代理端口必须是 1-65535 之间的整数";
            return false;
        }

        return TryGetTmdbProxyUri(out _);
    }

    /// <summary>
    /// 获取 TMDB 连接配置指纹，用于配置变更后热替换客户端。
    /// </summary>
    public string GetTmdbConnectionSignature()
    {
        return string.Join(
            "\n",
            (TmdbApiKey ?? string.Empty).Trim(),
            (TmdbHost ?? string.Empty).Trim().ToLowerInvariant(),
            (TmdbProxyType ?? string.Empty).Trim().ToLowerInvariant(),
            (TmdbProxyHost ?? string.Empty).Trim().ToLowerInvariant(),
            (TmdbProxyPort ?? string.Empty).Trim());
    }

    /// <summary>
    /// 获取 TMDB 主机地址，未配置或非法时回落到官方地址。
    /// </summary>
    public string GetTmdbHost()
    {
        var host = TmdbHost?.Trim() ?? string.Empty;
        return !string.IsNullOrEmpty(host) && IsValidHost(host) ? host : Api.TmdbApi.DEFAULT_API_HOST;
    }

    public IWebProxy? GetTmdbWebProxy()
    {
        if (!TryGetTmdbProxyUri(out var proxyUri) || proxyUri == null)
        {
            return null;
        }

        return new WebProxy(proxyUri, true);
    }

    private bool TryGetTmdbProxyUri(out Uri? proxyUri)
    {
        proxyUri = null;
        var proxyType = TmdbProxyType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrEmpty(proxyType))
        {
            return true;
        }

        if (proxyType != "http" && proxyType != "https" && proxyType != "socks5")
        {
            return false;
        }

        var host = TmdbProxyHost?.Trim() ?? string.Empty;
        if (!IsValidHost(host)
            || !int.TryParse(TmdbProxyPort?.Trim(), out var port)
            || port < 1
            || port > 65535)
        {
            return false;
        }

        try
        {
            proxyUri = new UriBuilder(proxyType, host, port).Uri;
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static bool IsValidHttpUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrEmpty(uri.Host)
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment);
    }

    private static bool IsValidHost(string value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Contains("://", StringComparison.Ordinal)
            || value.Any(char.IsWhiteSpace)
            || value.IndexOfAny(new[] { '/', '\\', '?', '#', '@' }) >= 0)
        {
            return false;
        }

        return Uri.CheckHostName(value) != UriHostNameType.Unknown;
    }
}
