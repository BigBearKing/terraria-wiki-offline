using HtmlAgilityPack;
using System.Text.Json;
using System.Text.RegularExpressions;
using Terraria_Wiki.Models;

namespace Terraria_Wiki.Services;

/// <summary>MediaWiki 命名空间候选项，供添加自定义 Wiki 向导展示与勾选。</summary>
public sealed record WikiNamespaceOption(
    int Id,
    string Name,
    bool IsContent,
    bool IsDefaultSelected);

/// <summary>站点自动探测结果（纯数据快照，不含写库副作用）。</summary>
public sealed class WikiProbeResult
{
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Language { get; init; } = string.Empty;
    public string RawLanguage { get; init; } = string.Empty;
    public string BaseUrl { get; init; } = string.Empty;
    public string ApiBaseUrl { get; init; } = string.Empty;
    public string ArticlePath { get; init; } = string.Empty;
    public string RedirectListUrl { get; init; } = string.Empty;
    public string DefaultPageTitle { get; init; } = string.Empty;
    public string SuggestedDataFolder { get; init; } = string.Empty;
    public string SiteProfile { get; init; } = "wikigg";
    public string SiteCopyright { get; init; } = string.Empty;
    public string LogoUrl { get; init; } = string.Empty;
    public string IconDataUrl { get; init; } = string.Empty;
    public int ArticleCount { get; init; }
    public int DefaultMaxPagesPerMinute { get; init; } = 90;
    public List<WikiNamespaceOption> ExtraNamespaces { get; init; } = [];
    public WikiBook? ExistingWiki { get; set; }
}

/// <summary>
/// MediaWiki 站点自动探测服务（当前优先支持任意 *.wiki.gg 站点，同时保留通用结构以便后续扩展）。
/// 全程使用 <see cref="JsonDocument"/> 解析 JSON，确保 NativeAOT 下零反射依赖。
/// </summary>
public sealed class WikiProbeService
{
    public const string WikiGgProfile = "wikigg";
    public const int DefaultWikiGgRpm = 90;
    public const string DefaultWikiGgJunkXPath =
        "//div[@id='marker-for-new-portlet-link']|//span[@class='mw-editsection']|//comment()";

    private const int MaxLogoBytes = 512 * 1024;
    private static readonly Regex LangSegmentRegex = new(
        @"^[a-z]{2,3}(?:-[a-z0-9]{2,8})*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UnsafeFolderCharsRegex = new(
        @"[^a-zA-Z0-9_-]+",
        RegexOptions.Compiled);
    private static readonly Regex RemoteCssUrlRegex = new(
        @"@import\s+(?:url\()?['""]?(?:https?:)?//[^;]+;?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> ReservedWikiGgHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "wiki.gg",
        "www.wiki.gg",
        "commons.wiki.gg",
        "support.wiki.gg",
        "help.wiki.gg"
    };

    private readonly StoragePathService _storagePath;
    private readonly LogService _log;

    public WikiProbeService(StoragePathService storagePath, LogService log)
    {
        _storagePath = storagePath;
        _log = log;
    }

    /// <summary>
    /// 探测任意 <c>*.wiki.gg</c> 站点并返回可直接用于预览确认与建库的 <see cref="WikiProbeResult"/>。
    /// </summary>
    public async Task<WikiProbeResult> ProbeWikiGgAsync(string rawInput, CancellationToken cancellationToken = default)
    {
        var (baseUrl, langPrefix, originalUri) = NormalizeWikiGgInput(rawInput);

        // 1. 优先按约定拼接 api.php；若失败再从页面 HTML 的 <link rel="EditURI"> 兜底发现真实 api.php
        string candidateApiUrl = $"{baseUrl}{langPrefix}/api.php";
        string? siteInfoJson = await TryFetchSiteInfoAsync(candidateApiUrl, cancellationToken);
        string resolvedApiUrl = candidateApiUrl;

        if (siteInfoJson is null)
        {
            string? discoveredApiUrl = await TryDiscoverApiUrlFromHtmlAsync(originalUri.ToString(), baseUrl, cancellationToken);
            if (!string.IsNullOrWhiteSpace(discoveredApiUrl) &&
                !string.Equals(discoveredApiUrl, candidateApiUrl, StringComparison.OrdinalIgnoreCase))
            {
                siteInfoJson = await TryFetchSiteInfoAsync(discoveredApiUrl, cancellationToken);
                if (siteInfoJson is not null)
                    resolvedApiUrl = discoveredApiUrl;
            }
        }

        if (siteInfoJson is null)
        {
            throw new InvalidOperationException(
                $"无法连接该 wiki.gg 站点的 MediaWiki API（{candidateApiUrl}），请检查网址是否正确或网络是否畅通。");
        }

        // 2. 解析 siteinfo（general / namespaces / statistics / rightsinfo）
        using var doc = JsonDocument.Parse(siteInfoJson);
        if (!doc.RootElement.TryGetProperty("query", out var queryEl) ||
            !queryEl.TryGetProperty("general", out var generalEl))
        {
            throw new InvalidOperationException("目标站点返回的数据不是有效的 MediaWiki siteinfo 响应。");
        }

        string title = GetString(generalEl, "sitename");
        string mainPage = GetString(generalEl, "mainpage");
        string rawLang = GetString(generalEl, "lang");
        string normalizedLang = NormalizeLanguageCode(rawLang);
        string articlePath = GetString(generalEl, "articlepath");
        string rawLogo = GetString(generalEl, "logo");
        string server = GetString(generalEl, "server");

        if (!string.IsNullOrWhiteSpace(server))
        {
            string resolvedServer = ResolveAbsoluteUrl(baseUrl, server);
            if (Uri.TryCreate(resolvedServer, UriKind.Absolute, out var serverUri) &&
                serverUri.Host.EndsWith(".wiki.gg", StringComparison.OrdinalIgnoreCase))
            {
                baseUrl = $"https://{serverUri.Host}";
            }
        }

        if (string.IsNullOrWhiteSpace(title))
            title = originalUri.Host;
        if (string.IsNullOrWhiteSpace(mainPage))
            mainPage = title;
        if (string.IsNullOrWhiteSpace(articlePath))
            articlePath = $"{langPrefix}/wiki/$1";

        string effectiveLangPrefix = ExtractApiPrefix(resolvedApiUrl);
        string redirectListUrl = $"{effectiveLangPrefix}/wiki/Special:ListRedirects?limit=5000";

        int articleCount = 0;
        if (queryEl.TryGetProperty("statistics", out var statsEl) &&
            statsEl.TryGetProperty("articles", out var articlesEl) &&
            articlesEl.TryGetInt32(out var parsedCount))
        {
            articleCount = parsedCount;
        }

        string copyrightText = string.Empty;
        if (queryEl.TryGetProperty("rightsinfo", out var rightsEl))
        {
            copyrightText = GetString(rightsEl, "text");
        }

        var extraNamespaces = ParseExtraNamespaces(queryEl);
        string logoUrl = ResolveAbsoluteUrl(baseUrl, rawLogo);

        // 3. 并行获取 Logo 与首页简介（两者均为非关键信息，失败不影响探测成功）
        var logoTask = TryDownloadLogoDataUrlAsync(logoUrl, cancellationToken);
        var descTask = TryFetchDescriptionAsync(resolvedApiUrl, mainPage, cancellationToken);
        await Task.WhenAll(logoTask, descTask);

        string iconDataUrl = logoTask.Result;
        string description = descTask.Result;
        if (string.IsNullOrWhiteSpace(description))
            description = $"{title} ({baseUrl})";

        string suggestedFolder = BuildSuggestedDataFolder(originalUri.Host, effectiveLangPrefix, normalizedLang);

        var result = new WikiProbeResult
        {
            Title = title,
            Description = description,
            Language = normalizedLang,
            RawLanguage = rawLang,
            BaseUrl = baseUrl,
            ApiBaseUrl = resolvedApiUrl,
            ArticlePath = articlePath,
            RedirectListUrl = redirectListUrl,
            DefaultPageTitle = mainPage,
            SuggestedDataFolder = suggestedFolder,
            SiteProfile = WikiGgProfile,
            SiteCopyright = copyrightText,
            LogoUrl = logoUrl,
            IconDataUrl = iconDataUrl,
            ArticleCount = articleCount,
            DefaultMaxPagesPerMinute = DefaultWikiGgRpm,
            ExtraNamespaces = extraNamespaces
        };

        if (App.ManagerDb is not null)
        {
            result.ExistingWiki = await App.ManagerDb.FindWikiBookByApiUrlAsync(resolvedApiUrl);
        }

        return result;
    }

    /// <summary>
    /// 将探测结果组装为可入库的自定义 <see cref="WikiBook"/>。
    /// </summary>
    public static WikiBook BuildCustomWikiBook(
        WikiProbeResult probe,
        string? customTitle = null,
        string? customDescription = null,
        IEnumerable<int>? selectedExtraNamespaces = null,
        int? customMaxPagesPerMinute = null)
    {
        ArgumentNullException.ThrowIfNull(probe);

        string title = string.IsNullOrWhiteSpace(customTitle) ? probe.Title : customTitle.Trim();
        string description = string.IsNullOrWhiteSpace(customDescription) ? probe.Description : customDescription.Trim();

        var nsIds = selectedExtraNamespaces is not null
            ? selectedExtraNamespaces.Where(id => id > 0).Distinct().OrderBy(id => id)
            : probe.ExtraNamespaces.Where(ns => ns.IsDefaultSelected).Select(ns => ns.Id).OrderBy(id => id);

        bool isChinese = string.Equals(probe.Language, "zh", StringComparison.OrdinalIgnoreCase);

        return new WikiBook
        {
            Title = title,
            Description = description,
            Language = probe.Language,
            ApiBaseUrl = probe.ApiBaseUrl,
            BaseUrl = probe.BaseUrl,
            UseTls = false,
            RedirectListUrl = probe.RedirectListUrl,
            MainNamespace = 0,
            AdditionalNamespaces = string.Join(",", nsIds),
            JunkXPath = DefaultWikiGgJunkXPath,
            DataFolder = probe.SuggestedDataFolder,
            DefaultPageContent = isChinese ? "请先下载数据" : "Please download data first",
            DefaultPageTitle = probe.DefaultPageTitle,
            DefaultMaxPagesPerMinute = probe.DefaultMaxPagesPerMinute,
            CustomMaxPagesPerMinute = customMaxPagesPerMinute,
            IsCustom = true,
            SiteProfile = probe.SiteProfile,
            ArticlePath = probe.ArticlePath,
            FetchMode = (int)WikiFetchMode.Api,
            IconDataUrl = probe.IconDataUrl,
            SiteCopyright = probe.SiteCopyright
        };
    }

    /// <summary>
    /// 拉取并缓存目标站点的 <c>site.styles</c> 样式表至 <c>{DataFolder}/site-styles.css</c>，
    /// 供通用阅读器壳按需加载（失败仅记录日志，不阻断主流程）。
    /// </summary>
    public async Task<bool> FetchAndSaveSiteStylesAsync(WikiBook book, CancellationToken cancellationToken = default)
    {
        if (book is null || string.IsNullOrWhiteSpace(book.ApiBaseUrl) || string.IsNullOrWhiteSpace(book.DataFolder))
            return false;

        if (!book.ApiBaseUrl.EndsWith("/api.php", StringComparison.OrdinalIgnoreCase))
            return false;

        string loadUrl = book.ApiBaseUrl.Substring(0, book.ApiBaseUrl.Length - "/api.php".Length)
            + "/load.php?modules=site.styles&only=styles";

        try
        {
            string css = await NetworkService.GetStringAsync(loadUrl, useTls: book.UseTls, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(css))
                return false;

            // 移除外链 @import，确保完全离线加载不阻塞
            css = RemoteCssUrlRegex.Replace(css, string.Empty);

            string targetDir = Path.Combine(_storagePath.RootPath, book.DataFolder);
            Directory.CreateDirectory(targetDir);
            string cssPath = Path.Combine(targetDir, "site-styles.css");
            await File.WriteAllTextAsync(cssPath, css, cancellationToken);
            WikiContentProvider.InvalidateCache();
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Info($"获取站点样式表失败（将回退通用样式）：{book.Title} - {ex.Message}");
            return false;
        }
    }

    private static (string BaseUrl, string LangPrefix, Uri OriginalUri) NormalizeWikiGgInput(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            throw new ArgumentException("请输入 wiki.gg 站点网址。", nameof(rawInput));

        string trimmed = rawInput.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            throw new ArgumentException("输入的网址格式无效。", nameof(rawInput));

        string host = uri.Host.ToLowerInvariant();
        if (ReservedWikiGgHosts.Contains(host) || !host.EndsWith(".wiki.gg", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("当前阶段仅支持具体游戏子站的 *.wiki.gg 网址（例如 balatro.wiki.gg 或 palworld.wiki.gg/zh）。");
        }

        string baseUrl = $"https://{host}";
        string langPrefix = ExtractLangPrefixFromUri(uri);
        var normalizedUri = new Uri(baseUrl + uri.PathAndQuery);
        return (baseUrl, langPrefix, normalizedUri);
    }

    private static string ExtractLangPrefixFromUri(Uri uri)
    {
        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0)
            return string.Empty;

        string first = segments[0];
        if (string.Equals(first, "wiki", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(first, "api.php", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(first, "index.php", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(first, "load.php", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        // 例如 /zh、/zh/wiki/...、/zh-hans/wiki/...、/ja/api.php
        if (LangSegmentRegex.IsMatch(first))
            return "/" + first.ToLowerInvariant();

        return string.Empty;
    }

    private static string ExtractApiPrefix(string apiUrl)
    {
        if (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri))
            return string.Empty;

        string path = uri.AbsolutePath;
        if (path.EndsWith("/api.php", StringComparison.OrdinalIgnoreCase))
            path = path.Substring(0, path.Length - "/api.php".Length);

        return path.TrimEnd('/');
    }

    private static async Task<string?> TryFetchSiteInfoAsync(string apiUrl, CancellationToken cancellationToken)
    {
        string url = $"{apiUrl}?action=query&meta=siteinfo&siprop=general|namespaces|statistics|rightsinfo&format=json";
        try
        {
            string body = await NetworkService.GetStringAsync(url, useTls: false, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{'))
                return null;
            return body;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryDiscoverApiUrlFromHtmlAsync(
        string pageUrl,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            string html = await NetworkService.GetStringAsync(pageUrl, useTls: false, cancellationToken: cancellationToken);
            var htmlDoc = new HtmlDocument();
            htmlDoc.LoadHtml(html);

            var editUriNode = htmlDoc.DocumentNode.SelectSingleNode("//link[@rel='EditURI']");
            string? href = editUriNode?.GetAttributeValue("href", null);
            if (string.IsNullOrWhiteSpace(href))
                return null;

            string absolute = ResolveAbsoluteUrl(baseUrl, href);
            int queryIdx = absolute.IndexOf('?');
            if (queryIdx > 0)
                absolute = absolute.Substring(0, queryIdx);

            return absolute.EndsWith("/api.php", StringComparison.OrdinalIgnoreCase) ? absolute : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> TryDownloadLogoDataUrlAsync(string logoUrl, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(logoUrl))
            return string.Empty;

        try
        {
            var resp = await NetworkService.GetBytesResponseAsync(logoUrl, useTls: false, cancellationToken: cancellationToken);
            if (resp.Data is null || resp.Data.Length == 0 || resp.Data.Length > MaxLogoBytes)
                return string.Empty;

            string mime = string.IsNullOrWhiteSpace(resp.ContentType)
                ? InferImageMime(logoUrl)
                : resp.ContentType.Split(';')[0].Trim();

            if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                mime = InferImageMime(logoUrl);

            return $"data:{mime};base64,{Convert.ToBase64String(resp.Data)}";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<string> TryFetchDescriptionAsync(
        string apiUrl,
        string mainPageTitle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mainPageTitle))
            return string.Empty;

        try
        {
            string url = $"{apiUrl}?action=query&titles={Uri.EscapeDataString(mainPageTitle)}&prop=description|extracts&exintro=1&explaintext=1&exsentences=2&redirects=1&format=json";
            string json = await NetworkService.GetStringAsync(url, useTls: false, cancellationToken: cancellationToken);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("query", out var queryEl) ||
                !queryEl.TryGetProperty("pages", out var pagesEl))
                return string.Empty;

            foreach (var prop in pagesEl.EnumerateObject())
            {
                var pageEl = prop.Value;
                string desc = GetString(pageEl, "description").Trim();
                if (!string.IsNullOrWhiteSpace(desc))
                    return TruncateSingleLine(desc, 160);

                string extract = GetString(pageEl, "extract").Trim();
                if (!string.IsNullOrWhiteSpace(extract))
                    return TruncateSingleLine(extract, 160);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 非关键信息，忽略失败
        }

        return string.Empty;
    }

    private static List<WikiNamespaceOption> ParseExtraNamespaces(JsonElement queryEl)
    {
        var result = new List<WikiNamespaceOption>();
        if (!queryEl.TryGetProperty("namespaces", out var nsRoot))
            return result;

        foreach (var prop in nsRoot.EnumerateObject())
        {
            var nsEl = prop.Value;
            if (!nsEl.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out int id))
                continue;

            // MediaWiki 中 id >= 100 的偶数空间为自定义内容空间（奇数为对应的讨论页）
            if (id < 100 || (id % 2) != 0)
                continue;

            string name = GetString(nsEl, "*");
            if (string.IsNullOrWhiteSpace(name))
                name = GetString(nsEl, "canonical");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            bool isContent = nsEl.TryGetProperty("content", out _);
            result.Add(new WikiNamespaceOption(
                Id: id,
                Name: name,
                IsContent: isContent,
                IsDefaultSelected: isContent));
        }

        return result.OrderBy(ns => ns.Id).ToList();
    }

    private static string BuildSuggestedDataFolder(string host, string langPrefix, string normalizedLang)
    {
        string slug = host.EndsWith(".wiki.gg", StringComparison.OrdinalIgnoreCase)
            ? host.Substring(0, host.Length - ".wiki.gg".Length)
            : host;

        slug = UnsafeFolderCharsRegex.Replace(slug, "_").Trim('_');
        if (string.IsNullOrWhiteSpace(slug))
            slug = "custom";

        string langSuffix = !string.IsNullOrWhiteSpace(langPrefix)
            ? UnsafeFolderCharsRegex.Replace(langPrefix.TrimStart('/'), "_").Trim('_')
            : (string.IsNullOrWhiteSpace(normalizedLang) ? "default" : normalizedLang);

        return $"wikigg_{slug}_{langSuffix}".ToLowerInvariant();
    }

    private static string NormalizeLanguageCode(string rawLang)
    {
        if (string.IsNullOrWhiteSpace(rawLang))
            return "en";

        string lower = rawLang.Trim().ToLowerInvariant();
        if (lower == "zh" || lower.StartsWith("zh-", StringComparison.Ordinal))
            return "zh";
        if (lower == "en" || lower.StartsWith("en-", StringComparison.Ordinal))
            return "en";

        int dash = lower.IndexOf('-');
        return dash > 0 ? lower.Substring(0, dash) : lower;
    }

    private static string ResolveAbsoluteUrl(string baseUrl, string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return string.Empty;

        string trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        if (trimmed.StartsWith("//", StringComparison.Ordinal))
            return "https:" + trimmed;

        return baseUrl.TrimEnd('/') + (trimmed.StartsWith('/') ? trimmed : "/" + trimmed);
    }

    private static string InferImageMime(string url)
    {
        string clean = url.Split('?')[0].ToLowerInvariant();
        if (clean.EndsWith(".svg")) return "image/svg+xml";
        if (clean.EndsWith(".webp")) return "image/webp";
        if (clean.EndsWith(".jpg") || clean.EndsWith(".jpeg")) return "image/jpeg";
        if (clean.EndsWith(".gif")) return "image/gif";
        return "image/png";
    }

    private static string TruncateSingleLine(string text, int maxLength)
    {
        string compact = Regex.Replace(text, @"\s+", " ").Trim();
        return compact.Length <= maxLength ? compact : compact.Substring(0, maxLength - 1).TrimEnd() + "…";
    }

    private static string GetString(JsonElement el, string propertyName)
    {
        if (el.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString() ?? string.Empty;
        return string.Empty;
    }
}
