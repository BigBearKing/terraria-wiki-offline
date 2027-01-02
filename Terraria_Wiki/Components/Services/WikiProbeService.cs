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
    private const int MaxSiteCssTotalBytes = 2 * 1024 * 1024;
    private const int MaxCssImportDepth = 2;
    private const int MaxCompanionAssets = 60;
    private const int MaxCompanionAssetBytes = 4 * 1024 * 1024;
    /// <summary>
    /// 第一段：原站 MediaWiki 核心皮肤 + 常用扩展模块（对应原站 HTML &lt;head&gt; 中的 vector.css）。
    /// MediaWiki load.php 对未安装的模块会静默跳过，不会报错。
    /// 必须独立于 site.styles 先加载，否则 load.php 单次请求内按字母序打包会导致 skins.* 覆盖 site.styles。
    /// </summary>
    private const string CoreAndExtensionStyleModules =
        "skins.vector.styles.legacy|mediawiki.page.gallery.styles|ext.cite.styles|ext.pygments|ext.tabberNeue.styles|ext.portableInfobox.styles|ext.gadget.sound-styles";
    /// <summary>第二段：站点自定义样式（对应原站 common.css / MediaWiki:Common.css + Vector.css）。</summary>
    private const string SiteCustomStyleModules = "site.styles";

    private static readonly Regex LangSegmentRegex = new(
        @"^[a-z]{2,3}(?:-[a-z0-9]{2,8})*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UnsafeFolderCharsRegex = new(
        @"[^a-zA-Z0-9_-]+",
        RegexOptions.Compiled);
    private static readonly Regex UnsafeFileNameCharsRegex = new(
        @"[^a-zA-Z0-9._-]+",
        RegexOptions.Compiled);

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
    /// 按原站原生加载顺序拉取两段样式表：
    /// 1) 第一段：优先解析首页 &lt;head&gt; 实际声明的非 site.styles 皮肤/扩展样式（失败则回退标准 Vector+扩展模块组合）；
    /// 2) 第二段：拉取 site.styles 并递归展开同生态 &lt;c&gt;@import&lt;/c&gt;；
    /// 合并后统一离线化伴随图并过一次 <see cref="CssSanitizer"/>，落盘至
    /// <c>{DataFolder}/site-styles.css</c> 与 <c>{DataFolder}/site-assets/</c>。
    /// 失败仅记录日志，不阻断主流程。
    /// </summary>
    public async Task<bool> FetchAndSaveSiteStylesAsync(WikiBook book, CancellationToken cancellationToken = default)
    {
        if (book is null || string.IsNullOrWhiteSpace(book.ApiBaseUrl) || string.IsNullOrWhiteSpace(book.DataFolder))
            return false;

        if (!book.ApiBaseUrl.EndsWith("/api.php", StringComparison.OrdinalIgnoreCase))
            return false;

        string loadPrefix = book.ApiBaseUrl.Substring(0, book.ApiBaseUrl.Length - "/api.php".Length);
        string coreFallbackUrl = $"{loadPrefix}/load.php?modules={Uri.EscapeDataString(CoreAndExtensionStyleModules)}&only=styles&skin=vector";
        string siteStylesUrl = $"{loadPrefix}/load.php?modules={SiteCustomStyleModules}&only=styles&skin=vector";

        try
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int totalBytes = 0;
            int inlinedImports = 0;
            var merged = new System.Text.StringBuilder(128 * 1024);

            // 第一段：优先按目标站首页 <head> 声明的真实样式链接拉取核心皮肤与扩展模块
            var (discoveredCoreUrls, discoveredSiteUrls) =
                await TryDiscoverHomepageStylesheetsAsync(book, loadPrefix, cancellationToken);

            if (discoveredCoreUrls.Count > 0)
            {
                foreach (string coreUrl in discoveredCoreUrls)
                {
                    string css = await FetchCssWithImportsAsync(
                        coreUrl,
                        book.UseTls,
                        depth: 0,
                        visited,
                        ref totalBytes,
                        ref inlinedImports,
                        cancellationToken);
                    if (!string.IsNullOrWhiteSpace(css))
                        merged.AppendLine(css);
                }
            }
            else
            {
                string coreCss = await FetchCssWithImportsAsync(
                    coreFallbackUrl,
                    book.UseTls,
                    depth: 0,
                    visited,
                    ref totalBytes,
                    ref inlinedImports,
                    cancellationToken);
                if (!string.IsNullOrWhiteSpace(coreCss))
                    merged.AppendLine(coreCss);
            }

            // 第二段：后加载 site.styles（及其 @import 链），保持与原站一致的原生层叠顺序
            bool loadedAnySiteStyles = false;
            var siteTargets = discoveredSiteUrls.Count > 0 ? discoveredSiteUrls : [siteStylesUrl];
            foreach (string sUrl in siteTargets)
            {
                string siteCss = await FetchCssWithImportsAsync(
                    sUrl,
                    book.UseTls,
                    depth: 0,
                    visited,
                    ref totalBytes,
                    ref inlinedImports,
                    cancellationToken);
                if (!string.IsNullOrWhiteSpace(siteCss))
                {
                    merged.AppendLine(siteCss);
                    loadedAnySiteStyles = true;
                }
            }

            // 若首页发现的 siteUrl 失败，保底再拉一次标准 site.styles
            if (!loadedAnySiteStyles && discoveredSiteUrls.Count > 0)
            {
                string siteCss = await FetchCssWithImportsAsync(
                    siteStylesUrl,
                    book.UseTls,
                    depth: 0,
                    visited,
                    ref totalBytes,
                    ref inlinedImports,
                    cancellationToken);
                if (!string.IsNullOrWhiteSpace(siteCss))
                    merged.AppendLine(siteCss);
            }

            string rawCss = merged.ToString();
            if (string.IsNullOrWhiteSpace(rawCss))
                return false;

            var baseUri = new Uri(siteStylesUrl);
            var companionUrls = CssSanitizer.ExtractReferencedExternalUrls(rawCss, baseUri);

            string targetDir = Path.Combine(_storagePath.RootPath, book.DataFolder);
            string assetsDir = Path.Combine(targetDir, "site-assets");
            Directory.CreateDirectory(targetDir);

            var localizedMap = await DownloadCompanionAssetsAsync(
                companionUrls,
                assetsDir,
                book.UseTls,
                cancellationToken);

            var sanitized = CssSanitizer.Sanitize(
                rawCss,
                wrapInLayer: true,
                includeHeaderComment: true,
                inlinedImports: inlinedImports,
                baseUri: baseUri,
                externalUrlRewriter: resolvedUrl =>
                    localizedMap.TryGetValue(resolvedUrl, out string? localPath) ? localPath : null);

            string finalCss = AppendFallbackLogoRuleIfNeeded(sanitized.Css, book.IconDataUrl);
            string cssPath = Path.Combine(targetDir, "site-styles.css");
            await File.WriteAllTextAsync(cssPath, finalCss, cancellationToken);
            WikiContentProvider.InvalidateCache();

            var r = sanitized.Report;
            _log.Info(
                $"站点样式清洗完成：{book.Title}（{r.RawBytes / 1024.0:F1}KB → {r.CleanedBytes / 1024.0:F1}KB，" +
                $"保留 {r.KeptRules}/{r.TotalRulesSeen} 条规则，离线化 {r.LocalizedAssetUrls} 处伴随图，" +
                $"展开 {r.InlinedImports} 个 @import）");
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Info($"获取站点样式表失败（将回退通用样式）：{book.Title} - {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 尝试抓取站点首页 HTML 并从 &lt;head&gt; 提取原站实际加载的 load.php 样式链接，
    /// 拆分为「前置核心皮肤/扩展」与「后置 site.styles」两组以保持原生层叠顺序。
    /// 若首页受风控或不可达则返回空列表，由上层自动回退标准模块组合。
    /// </summary>
    private static async Task<(List<string> CoreUrls, List<string> SiteUrls)> TryDiscoverHomepageStylesheetsAsync(
        WikiBook book,
        string loadPrefix,
        CancellationToken cancellationToken)
    {
        var coreUrls = new List<string>();
        var siteUrls = new List<string>();

        if (!Uri.TryCreate(loadPrefix + "/", UriKind.Absolute, out var prefixUri))
            return (coreUrls, siteUrls);

        string homeUrl;
        if (!string.IsNullOrWhiteSpace(book.BaseUrl) &&
            !string.IsNullOrWhiteSpace(book.ArticlePath) &&
            book.ArticlePath.Contains("$1", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(book.DefaultPageTitle))
        {
            string encodedTitle = Uri.EscapeDataString(book.DefaultPageTitle.Replace(' ', '_')).Replace("%2F", "/");
            string rel = book.ArticlePath.Replace("$1", encodedTitle, StringComparison.Ordinal);
            homeUrl = rel.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      rel.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? rel
                : book.BaseUrl.TrimEnd('/') + (rel.StartsWith('/') ? rel : "/" + rel);
        }
        else
        {
            homeUrl = loadPrefix.TrimEnd('/') + "/wiki/";
        }

        string? html = null;
        try
        {
            html = await NetworkService.GetStringAsync(homeUrl, useTls: book.UseTls, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (coreUrls, siteUrls);
        }

        if (string.IsNullOrWhiteSpace(html) ||
            !html.Contains("load.php", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(homeUrl, UriKind.Absolute, out var homeUri))
        {
            return (coreUrls, siteUrls);
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var links = doc.DocumentNode.SelectNodes("//head//link[@rel='stylesheet'][@href]");
        if (links is null)
            return (coreUrls, siteUrls);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
        {
            string media = link.GetAttributeValue("media", string.Empty);
            if (media.Contains("print", StringComparison.OrdinalIgnoreCase))
                continue;

            string rawHref = HtmlEntity.DeEntitize(link.GetAttributeValue("href", string.Empty)).Trim();
            if (string.IsNullOrWhiteSpace(rawHref))
                continue;

            if (!Uri.TryCreate(homeUri, rawHref, out var resolved))
                continue;

            if (!string.Equals(resolved.Host, prefixUri.Host, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!resolved.AbsolutePath.EndsWith("/load.php", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!resolved.Query.Contains("only=styles", StringComparison.OrdinalIgnoreCase))
                continue;

            string absUrl = resolved.AbsoluteUri;
            if (!seen.Add(absUrl))
                continue;

            bool isSiteStyles = resolved.Query.Contains("modules=site.styles", StringComparison.OrdinalIgnoreCase) &&
                                !resolved.Query.Contains("%7C", StringComparison.OrdinalIgnoreCase) &&
                                !resolved.Query.Contains('|');

            if (isSiteStyles)
                siteUrls.Add(absUrl);
            else
                coreUrls.Add(absUrl);
        }

        return (coreUrls, siteUrls);
    }

    private async Task<string> FetchCssWithImportsAsync(
        string cssUrl,
        bool useTls,
        int depth,
        HashSet<string> visited,
        ref int totalBytes,
        ref int inlinedImports,
        CancellationToken cancellationToken)
    {
        if (depth > MaxCssImportDepth || !visited.Add(cssUrl) || totalBytes >= MaxSiteCssTotalBytes)
            return string.Empty;

        string? body = await TryFetchCssTextAsync(cssUrl, useTls, cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
            return string.Empty;

        int byteCount = System.Text.Encoding.UTF8.GetByteCount(body);
        if (totalBytes + byteCount > MaxSiteCssTotalBytes)
            return string.Empty;
        totalBytes += byteCount;

        if (depth >= MaxCssImportDepth || !Uri.TryCreate(cssUrl, UriKind.Absolute, out var currentUri))
            return body;

        var safeImports = CssSanitizer.ExtractSafeImportUrls(body, currentUri);
        if (safeImports.Count == 0)
            return body;

        var sb = new System.Text.StringBuilder(body.Length * 2);
        foreach (string importUrl in safeImports)
        {
            string importedCss = await FetchCssWithImportsAsync(
                importUrl,
                useTls,
                depth + 1,
                visited,
                ref totalBytes,
                ref inlinedImports,
                cancellationToken);

            if (!string.IsNullOrWhiteSpace(importedCss))
            {
                inlinedImports++;
                sb.AppendLine(importedCss);
            }
        }

        // 先放被 @import 的上游主站样式，再放当前站点覆盖样式，保持原生层叠顺序
        sb.AppendLine(body);
        return sb.ToString();
    }

    private static async Task<string?> TryFetchCssTextAsync(
        string cssUrl,
        bool useTls,
        CancellationToken cancellationToken)
    {
        foreach (bool tlsAttempt in useTls ? new[] { true } : new[] { false, true })
        {
            try
            {
                string text = await NetworkService.GetStringAsync(cssUrl, useTls: tlsAttempt, cancellationToken: cancellationToken);
                if (IsLikelyCssContent(text))
                    return text;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 尝试下一种 TLS 模式
            }
        }

        return null;
    }

    private static bool IsLikelyCssContent(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string head = text.TrimStart();
        // 防止把 Cloudflare 拦截页或 404 HTML 错误页落盘成 CSS
        if (head.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
            head.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            head.StartsWith("<head", StringComparison.OrdinalIgnoreCase) ||
            head.StartsWith("<body", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static async Task<Dictionary<string, string>> DownloadCompanionAssetsAsync(
        List<string> urls,
        string assetsDir,
        bool useTls,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (urls.Count == 0)
            return map;

        Directory.CreateDirectory(assetsDir);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int downloadedCount = 0;

        foreach (string rawUrl in urls)
        {
            if (downloadedCount >= MaxCompanionAssets)
                break;

            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                continue;
            }

            try
            {
                var resp = await NetworkService.GetBytesResponseAsync(rawUrl, useTls: useTls, cancellationToken: cancellationToken);
                if (resp.Data is null || resp.Data.Length == 0 || resp.Data.Length > MaxCompanionAssetBytes)
                    continue;

                // 防止将 HTML 错误页存成图片
                if (!string.IsNullOrWhiteSpace(resp.ContentType) &&
                    resp.ContentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fileName = BuildSafeAssetFileName(uri, usedNames);
                string filePath = Path.Combine(assetsDir, fileName);
                await File.WriteAllBytesAsync(filePath, resp.Data, cancellationToken);
                map[rawUrl] = $"/site-assets/{fileName}";
                downloadedCount++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 单张伴随图下载失败自动降级为 none，不阻断整体清洗
            }
        }

        return map;
    }

    private static string BuildSafeAssetFileName(Uri uri, HashSet<string> usedNames)
    {
        string rawName = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(rawName))
            rawName = "asset.png";

        string safe = UnsafeFileNameCharsRegex.Replace(rawName, "_").Trim('_');
        if (string.IsNullOrWhiteSpace(safe))
            safe = "asset.png";

        string ext = Path.GetExtension(safe);
        string stem = Path.GetFileNameWithoutExtension(safe);
        if (stem.Length > 64)
            stem = stem.Substring(0, 64);

        string candidate = stem + ext;
        int suffix = 2;
        while (!usedNames.Add(candidate))
        {
            candidate = $"{stem}_{suffix++}{ext}";
        }

        return candidate;
    }

    private static string AppendFallbackLogoRuleIfNeeded(string sanitizedCss, string? iconDataUrl)
    {
        if (string.IsNullOrWhiteSpace(iconDataUrl) ||
            !iconDataUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            return sanitizedCss;
        }

        // 若站点 CSS 已自行定义 --theme-site-logo-image，则无需兜底
        if (sanitizedCss.Contains("--theme-site-logo-image", StringComparison.OrdinalIgnoreCase))
            return sanitizedCss;

        // 将兜底规则注入 @layer site-styles 首行：既能填补默认 .mw-wiki-logo 缺图，又允许站点后续子主题规则覆盖
        const string marker = "@layer site-styles {";
        int idx = sanitizedCss.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
            return sanitizedCss;

        string escapedUrl = iconDataUrl.Replace("\"", "%22");
        string rule = $"\n.mw-wiki-logo{{background-image:url(\"{escapedUrl}\");background-position:center;background-repeat:no-repeat;background-size:contain}}";
        return sanitizedCss.Insert(idx + marker.Length, rule);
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
