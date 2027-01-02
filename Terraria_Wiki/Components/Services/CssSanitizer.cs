#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Terraria_Wiki.Services;

/// <summary>
/// CSS 自动清洗统计信息，供日志输出与头部元信息注释使用。
/// </summary>
public sealed class CssSanitizeReport
{
    public const string SanitizerVersion = "v1";

    public int RawBytes { get; init; }
    public int CleanedBytes { get; init; }
    public int TotalRulesSeen { get; init; }
    public int KeptRules { get; init; }
    public int DroppedRules { get; init; }
    public int DroppedSelectors { get; init; }
    public int DroppedAtRules { get; init; }
    public int SanitizedRootRules { get; init; }
    public int RewrittenExternalUrls { get; init; }
    public int LocalizedAssetUrls { get; init; }
    public int PreservedDataUrls { get; init; }
    public int PrunedDeadVars { get; init; }
    public int InlinedImports { get; init; }
    public Dictionary<string, int> DroppedByCategory { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// CSS 自动清洗结果。
/// </summary>
public sealed class CssSanitizeResult
{
    public string Css { get; init; } = string.Empty;
    public CssSanitizeReport Report { get; init; } = new();
}

/// <summary>
/// 面向 MediaWiki / wiki.gg 站点样式表（<c>site.styles</c>）的轻量零依赖自动清洗器。
/// <para>
/// 设计原则：
/// 1. 使用词法状态机拆解块级节点，正确跳过注释、字符串与括号（不破坏内联 SVG Data URI）。
/// 2. 剔除离线阅读器不存在的外壳 UI（OOUI/Codex/编辑器/Diff/通知/Vector 导航栏/广告/打印）。
/// 3. 对根容器（html/body/#content/.mw-body）仅剥离破坏布局的网格与定位声明，完整保留 <c>--*</c> 主题变量。
/// 4. 保留全部 <c>url(data:...)</c> 内联图标，将外链/站内路径 <c>url(...)</c> 安全改写为合法 <c>none</c>。
/// 5. 零反射依赖，NativeAOT 完全安全。
/// </para>
/// </summary>
public static class CssSanitizer
{
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex UrlFuncRegex = new(
        @"url\(\s*(?:""([^""]*)""|'([^']*)'|([^)\s""']*))\s*\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VarRefRegex = new(
        @"var\(\s*(--[a-zA-Z0-9_-]+)",
        RegexOptions.Compiled);
    private static readonly Regex ImportUrlRegex = new(
        @"^@import\s+(?:url\(\s*(?:""([^""]+)""|'([^']+)'|([^)\s""']+))\s*\)|""([^""]+)""|'([^']+)')(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ImportantRegex = new(
        @"\s*!important\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ------------------------------------------------------------------
    // 选择器黑名单（. / # 本身即复合选择器边界，支持匹配 input[type=submit].mw-ui-button / .a.oo-ui-b；
    // 严格约束后缀边界，避免误杀 .difficulty / .version 等正文类）
    // ------------------------------------------------------------------
    private static readonly (string Category, Regex Pattern)[] BlockedSelectorRules =
    [
        (
            "UI控件库(OOUI/Codex/jQueryUI)",
            new Regex(
                @"(?:\.oo-ui-|\.cdx-|\.mw-ui-|\.ui-widget|\.ui-state-|\.ui-dialog|\.ui-button|\.mw-widget-|\.mw-widgets-)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase)
        ),
        (
            "编辑器/Diff/通知/特殊页",
            new Regex(
                @"(?:\.mw-echo-|\.mw-rcfilters-|\.mw-recentchanges-|\.mw-prefs-|\.diff(?:$|[\s,>+~.:#\[\]-])|\.diffchange|\.mw-diff|#mw-diff|\.mw-changeslist|\.mw-editsection|#wpTextbox|#editform\b|\.mw-editform|\.wikiEditor|\.ext-WikiEditor|\.ve-|\.ace_editor|\.mw-twocolconflict|\.mw-advancedSearch|\.mw-notification|\.autocomment|\.apihelp-|\.mw-installed-software|#mw-allmessagestable|\.searchdigest|\.search-types|\.suggestions(?:$|[\s,>+~.:#\[\]-])|\.action-edit\b|\.action-history\b|\.ns-special\b|\.mw-special|\.page-Special_|#pagehistory\b|\.mw-email-|\.postedit|\.mw-scribunto-print)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase)
        ),
        (
            "导航栏/侧边栏/顶栏/搜索框",
            new Regex(
                @"(?:#mw-head(?:$|[\s,>+~.:#\[\]])|#mw-panel\b|#mw-navigation\b|#mw-page-base\b|#p-personal\b|#p-namespaces\b|#p-views\b|#p-cactions\b|#p-search\b|#p-tb\b|#p-lang\b|#p-interaction\b|#p-wikis\b|#p-variants\b|#left-navigation\b|#right-navigation\b|#nav-content-size-toggle\b|#ca-[a-z0-9-]+|#pt-[a-z0-9-]+|#t-(?:whatlinkshere|recentchangeslinked|specialpages|print|permalink|info|contributions|upload|log|blockip|emailuser|userrights)\b|#searchform\b|#searchInput\b|#simpleSearch\b|\.mw-sidebar|\.vector-menu|\.vector-header|\.vector-pinnable|\.vector-sticky|\.vector-dropdown|\.vector-page-toolbar|#wikigg-header|\.wikigg-header|\.wgg-|#netbar\b|\.netbar\b|\.cookie-warning|\.ad-slot)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase)
        ),
        (
            "公告/分类栏/顶部元信息",
            new Regex(
                @"(?:#siteNotice\b|#localNotice\b|#siteSub\b|#mw-content-subtitle\b|#mw-hidden-catlinks\b|#jump-to-nav\b|\.printfooter\b|#mw-indicator|\.mw-indicator(?:s)?(?:$|[\s,>+~.:#\[\]-])|#catlinks\b|\.catlinks\b)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase)
        ),
        (
            "维基维护/翻译/Cargo钻取",
            new Regex(
                @"(?:\.l10n-data-table|\.translationproject|\.drilldown-|#drilldown-)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase)
        ),
        (
            "第三方滚动条插件(.fl-scrolls)",
            new Regex(
                @"\.fl-scrolls",
                RegexOptions.Compiled | RegexOptions.IgnoreCase)
        )
    ];

    // 仅作用于 index.html 静态外壳容器自身的选择器（支持 div#p-logo、footer#footer 等带标签前缀的写法，且不吞掉 ::before/::after 伪元素）
    private const string ShellNodeToken =
        @"(?::root|html|body|main|(?:[a-zA-Z]+)?(?:#content|\.mw-body|#bodyContent|\.vector-body|#mw-content-text|\.content-wrapper|\.content-body|#main-content|#p-logo|#mw-head-base|#footer|\.mw-footer|#footer-info))(?:[.#\[][^\s>+~:]*|:(?!:)[a-zA-Z0-9_-]+(?:\([^)]*\))?)*";

    private static readonly Regex RootContainerSelectorRegex = new(
        $@"^{ShellNodeToken}(?:(?:\s*>\s*|\s+){ShellNodeToken})*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 命中 #p-logo 本身或其内部 Logo 链接（如 #p-logo、div#p-logo、#p-logo a、#p-logo .mw-wiki-logo）
    private static readonly Regex LogoSlotSelectorRegex = new(
        $@"^(?:{ShellNodeToken}(?:\s*>\s*|\s+))?(?:[a-zA-Z]+)?#p-logo(?:[.#\[][^\s>+~:]*|:(?!:)[a-zA-Z0-9_-]+(?:\([^)]*\))?)*(?:(?:\s*>\s*|\s+)(?:a(?:\.[a-zA-Z0-9_-]+)*|\.mw-wiki-logo)(?:[.#\[][^\s>+~:]*|:(?!:)[a-zA-Z0-9_-]+(?:\([^)]*\))?)*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 命中 #mw-head-base 顶边装饰槽位
    private static readonly Regex HeadBaseSelectorRegex = new(
        $@"^(?:{ShellNodeToken}(?:\s*>\s*|\s+))?(?:[a-zA-Z]+)?#mw-head-base(?:[.#\[][^\s>+~:]*|:(?!:)[a-zA-Z0-9_-]+(?:\([^)]*\))?)*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 仅 :root 选择器（全部保留变量定义，不做外壳白名单裁剪）
    private static readonly Regex PureRootPseudoRegex = new(
        @"^:root(?:\.[a-zA-Z0-9_-]+|\[[^\]]+\])*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ==================================================================
    // 静态外壳元素严格视觉白名单（替代脆弱黑名单）：
    // index.html 中的静态外壳节点（html/body/.content-wrapper/#p-logo/
    // #mw-head-base/#content/#footer）只允许抓取 CSS 涂色/换肤/字体/边框，
    // 任何定位、边距、Grid/Flex、transform、显隐等布局属性默认全部拦截，
    // 彻底杜绝未知皮肤干扰外壳结构。
    // ==================================================================
    private static readonly HashSet<string> ShellContainerAllowedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "background", "background-color", "background-image", "background-position",
        "background-position-x", "background-position-y", "background-size",
        "background-repeat", "background-attachment", "background-clip",
        "background-origin", "background-blend-mode",
        "color", "color-scheme", "accent-color", "caret-color", "scrollbar-color",
        "font", "font-family", "font-size", "font-weight", "font-style",
        "font-variant", "font-variant-ligatures", "font-variant-numeric",
        "font-feature-settings", "line-height", "letter-spacing", "word-spacing",
        "text-rendering", "direction",
        "border", "border-width", "border-style", "border-color", "border-radius",
        "border-top", "border-top-width", "border-top-style", "border-top-color",
        "border-right", "border-right-width", "border-right-style", "border-right-color",
        "border-bottom", "border-bottom-width", "border-bottom-style", "border-bottom-color",
        "border-left", "border-left-width", "border-left-style", "border-left-color",
        "border-top-left-radius", "border-top-right-radius",
        "border-bottom-right-radius", "border-bottom-left-radius",
        "border-image", "border-image-source", "border-image-slice",
        "border-image-width", "border-image-outset", "border-image-repeat",
        "outline", "outline-color", "outline-style", "outline-width", "outline-offset",
        "box-shadow", "backdrop-filter", "-webkit-backdrop-filter", "filter", "opacity",
        "padding", "padding-top", "padding-right", "padding-bottom", "padding-left",
        "padding-inline", "padding-inline-start", "padding-inline-end",
        "padding-block", "padding-block-start", "padding-block-end"
    };

    private static readonly HashSet<string> ShellLogoAllowedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "background", "background-color", "background-image", "background-position",
        "background-position-x", "background-position-y", "background-size",
        "background-repeat", "background-clip", "background-origin",
        "filter", "opacity", "width", "height", "max-width", "max-height",
        "text-decoration"
    };

    private static readonly HashSet<string> ShellHeadBaseAllowedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "background", "background-color", "background-image", "background-position",
        "background-position-x", "background-position-y", "background-size",
        "background-repeat", "background-clip", "background-origin",
        "filter", "opacity", "border", "border-top", "border-bottom", "box-shadow",
        "top"
    };

    // 通用过时前缀与打印分页属性（所有规则都可直接清理）
    private static readonly HashSet<string> GlobalObsoleteProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "-moz-border-radius", "-moz-border-radius-topleft", "-moz-border-radius-topright",
        "-moz-border-radius-bottomleft", "-moz-border-radius-bottomright",
        "-webkit-border-radius", "-webkit-border-top-left-radius", "-webkit-border-top-right-radius",
        "-webkit-border-bottom-left-radius", "-webkit-border-bottom-right-radius",
        "*zoom", "page-break-before", "page-break-after", "page-break-inside",
        "break-before", "break-after"
    };

    // 允许进行“零引用裁剪”的外壳专属 CSS 变量前缀（保留 --layout-logo-* 和 --theme-site-logo-* 供顶部 Logo 使用）
    private static readonly string[] PrunableShellVarPrefixes =
    [
        "--icon-",
        "--layout-sidebar-",
        "--layout-sidespace",
        "--layout-footerspace",
        "--layout-content-width",
        "--wikigg-header-",
        "--theme-tab-",
        "--theme-legacy-search-"
    ];

    private static readonly Regex BlockedKeyframesRegex = new(
        @"^@(?:-webkit-)?keyframes\s+(?:unseen-|mw-echo-|oo-ui-)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 从原始 CSS 中提取安全、非打印媒体的同生态 <c>load.php</c> <c>@import</c> 地址。
    /// 供 <see cref="WikiProbeService"/> 在调用 <see cref="Sanitize"/> 前执行递归展开。
    /// </summary>
    public static List<string> ExtractSafeImportUrls(string css, Uri baseUri)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(css))
            return results;

        var nodes = ParseBlock(css, 0, css.Length);
        CollectImports(nodes, baseUri, results);
        return results;
    }

    /// <summary>
    /// 在完成规则过滤与死变量裁剪后，提取保留规则中实际引用的外部静态资源 URL（去重，已按 <paramref name="baseUri"/> 解析为绝对地址）。
    /// 供 <see cref="WikiProbeService"/> 精准离线下载站点背景图、Logo、草皮装饰条与小图标，而不下载已剔除的导航栏/编辑器图片。
    /// </summary>
    public static List<string> ExtractReferencedExternalUrls(string rawCss, Uri baseUri)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var urls = new List<string>();
        if (string.IsNullOrWhiteSpace(rawCss))
            return urls;

        Sanitize(
            rawCss,
            wrapInLayer: false,
            includeHeaderComment: false,
            inlinedImports: 0,
            baseUri: baseUri,
            externalUrlRewriter: resolvedUrl =>
            {
                if (seen.Add(resolvedUrl))
                    urls.Add(resolvedUrl);
                return resolvedUrl;
            });

        return urls;
    }

    /// <summary>
    /// 执行完整清洗并返回清洗后的 CSS 与统计报告。
    /// 若提供 <paramref name="externalUrlRewriter"/>，会将外链 URL 先基于 <paramref name="baseUri"/> 解析后交给回调重写
    /// （例如改写为本地 <c>/site-assets/xxx.png</c>）；回调返回 <c>null</c> 或空字符串时安全降级为 <c>none</c>。
    /// </summary>
    public static CssSanitizeResult Sanitize(
        string rawCss,
        bool wrapInLayer = true,
        bool includeHeaderComment = true,
        int inlinedImports = 0,
        Uri? baseUri = null,
        Func<string, string?>? externalUrlRewriter = null)
    {
        rawCss ??= string.Empty;
        int rawBytes = Encoding.UTF8.GetByteCount(rawCss);

        var stats = new SanitizeStats
        {
            BaseUri = baseUri,
            ExternalUrlRewriter = externalUrlRewriter
        };
        var nodes = ParseBlock(rawCss, 0, rawCss.Length);
        var cleanedNodes = CleanNodes(nodes, stats);

        // 对外壳专属死变量做传递闭包裁剪
        int prunedVars = PruneDeadShellVariables(cleanedNodes);
        stats.PrunedDeadVars = prunedVars;

        // 裁剪后再次移除可能变空的节点
        cleanedNodes = PruneEmptyNodes(cleanedNodes);

        var sb = new StringBuilder(Math.Max(1024, rawCss.Length / 2));
        if (wrapInLayer)
        {
            sb.AppendLine("@layer site-styles {");
            EmitNodes(cleanedNodes, sb, indent: "");
            sb.AppendLine("}");
        }
        else
        {
            EmitNodes(cleanedNodes, sb, indent: "");
        }

        string bodyCss = sb.ToString();
        int cleanedBytes = Encoding.UTF8.GetByteCount(bodyCss);

        var report = new CssSanitizeReport
        {
            RawBytes = rawBytes,
            CleanedBytes = cleanedBytes,
            TotalRulesSeen = stats.TotalRulesSeen,
            KeptRules = stats.KeptRules,
            DroppedRules = stats.DroppedRules,
            DroppedSelectors = stats.DroppedSelectors,
            DroppedAtRules = stats.DroppedAtRules,
            SanitizedRootRules = stats.SanitizedRootRules,
            RewrittenExternalUrls = stats.RewrittenExternalUrls,
            LocalizedAssetUrls = stats.LocalizedAssetUrls,
            PreservedDataUrls = stats.PreservedDataUrls,
            PrunedDeadVars = stats.PrunedDeadVars,
            InlinedImports = inlinedImports,
            DroppedByCategory = stats.DroppedByCategory
        };

        if (includeHeaderComment)
        {
            string header =
                $"/* wikishelf-css-sanitizer: {CssSanitizeReport.SanitizerVersion}" +
                $" | raw: {rawBytes / 1024.0:F1}KB -> cleaned: {cleanedBytes / 1024.0:F1}KB" +
                $" | rules: {report.KeptRules}/{report.TotalRulesSeen} kept" +
                $" | dropped: {report.DroppedRules} rules, {report.DroppedAtRules} @-rules" +
                $" | urls: {report.LocalizedAssetUrls} localized, {report.RewrittenExternalUrls} stripped, {report.PreservedDataUrls} data: kept" +
                $" | pruned-vars: {report.PrunedDeadVars}" +
                $" | imports: {inlinedImports} */\n";
            bodyCss = header + bodyCss;
            report = new CssSanitizeReport
            {
                RawBytes = report.RawBytes,
                CleanedBytes = Encoding.UTF8.GetByteCount(bodyCss),
                TotalRulesSeen = report.TotalRulesSeen,
                KeptRules = report.KeptRules,
                DroppedRules = report.DroppedRules,
                DroppedSelectors = report.DroppedSelectors,
                DroppedAtRules = report.DroppedAtRules,
                SanitizedRootRules = report.SanitizedRootRules,
                RewrittenExternalUrls = report.RewrittenExternalUrls,
                LocalizedAssetUrls = report.LocalizedAssetUrls,
                PreservedDataUrls = report.PreservedDataUrls,
                PrunedDeadVars = report.PrunedDeadVars,
                InlinedImports = report.InlinedImports,
                DroppedByCategory = report.DroppedByCategory
            };
        }

        return new CssSanitizeResult
        {
            Css = bodyCss,
            Report = report
        };
    }

    // ==================================================================
    // 1. 词法块级解析器
    // ==================================================================

    private enum NodeKind
    {
        AtStatement,
        AtContainer, // @media / @supports / @layer / @container
        AtOpaque,    // @font-face / @keyframes / @page / 其他
        StyleRule
    }

    private sealed class CssDecl
    {
        public string Name { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    private sealed class CssNode
    {
        public NodeKind Kind { get; init; }
        public string Header { get; set; } = string.Empty;
        public string RawBody { get; set; } = string.Empty;
        public List<string> Selectors { get; set; } = [];
        public List<CssDecl> Declarations { get; set; } = [];
        public List<CssNode> Children { get; set; } = [];
    }

    private sealed class SanitizeStats
    {
        public Uri? BaseUri;
        public Func<string, string?>? ExternalUrlRewriter;
        public int TotalRulesSeen;
        public int KeptRules;
        public int DroppedRules;
        public int DroppedSelectors;
        public int DroppedAtRules;
        public int SanitizedRootRules;
        public int RewrittenExternalUrls;
        public int LocalizedAssetUrls;
        public int PreservedDataUrls;
        public int PrunedDeadVars;
        public Dictionary<string, int> DroppedByCategory { get; } = new(StringComparer.Ordinal);

        public void AddDroppedCategory(string category)
        {
            DroppedByCategory[category] = DroppedByCategory.TryGetValue(category, out int c) ? c + 1 : 1;
        }
    }

    private static List<CssNode> ParseBlock(string s, int start, int end)
    {
        var nodes = new List<CssNode>();
        int i = start;

        while (i < end)
        {
            SkipWsAndComments(s, ref i, end);
            if (i >= end)
                break;

            int headerStart = i;
            int paren = 0;
            int bracket = 0;

            while (i < end)
            {
                char c = s[i];
                if (c == '/' && i + 1 < end && s[i + 1] == '*')
                {
                    SkipComment(s, ref i, end);
                    continue;
                }
                if (c == '"' || c == '\'')
                {
                    SkipString(s, ref i, end);
                    continue;
                }
                if (c == '(') paren++;
                else if (c == ')') paren = Math.Max(0, paren - 1);
                else if (c == '[') bracket++;
                else if (c == ']') bracket = Math.Max(0, bracket - 1);
                else if (paren == 0 && bracket == 0 && (c == '{' || c == ';'))
                {
                    break;
                }
                i++;
            }

            if (i >= end)
                break;

            string rawHeader = StripComments(s.Substring(headerStart, i - headerStart)).Trim();
            if (s[i] == ';')
            {
                i++;
                if (rawHeader.Length > 0)
                {
                    nodes.Add(new CssNode
                    {
                        Kind = NodeKind.AtStatement,
                        Header = NormalizeWhitespace(rawHeader)
                    });
                }
                continue;
            }

            // s[i] == '{'
            int close = FindMatchingBrace(s, i, end);
            int bodyStart = i + 1;
            int bodyLen = Math.Max(0, close - bodyStart);
            string rawBody = s.Substring(bodyStart, bodyLen);
            i = Math.Min(end, close + 1);

            if (rawHeader.Length == 0)
                continue;

            if (rawHeader[0] == '@')
            {
                string normHeader = NormalizeWhitespace(rawHeader);
                if (IsContainerAtRule(normHeader))
                {
                    nodes.Add(new CssNode
                    {
                        Kind = NodeKind.AtContainer,
                        Header = normHeader,
                        Children = ParseBlock(s, bodyStart, bodyStart + bodyLen)
                    });
                }
                else
                {
                    nodes.Add(new CssNode
                    {
                        Kind = NodeKind.AtOpaque,
                        Header = normHeader,
                        RawBody = rawBody
                    });
                }
            }
            else
            {
                var selectors = SplitTopLevel(rawHeader, ',')
                    .Select(NormalizeWhitespace)
                    .Where(sel => sel.Length > 0)
                    .ToList();

                if (selectors.Count == 0)
                    continue;

                nodes.Add(new CssNode
                {
                    Kind = NodeKind.StyleRule,
                    Selectors = selectors,
                    Declarations = ParseDeclarations(rawBody)
                });
            }
        }

        return nodes;
    }

    private static List<CssDecl> ParseDeclarations(string body)
    {
        var list = new List<CssDecl>();
        string clean = StripComments(body);

        foreach (string part in SplitTopLevel(clean, ';'))
        {
            string trimmed = part.Trim();
            if (trimmed.Length == 0)
                continue;

            int colon = FindTopLevelChar(trimmed, ':');
            if (colon <= 0)
                continue;

            string name = trimmed.Substring(0, colon).Trim();
            string value = NormalizeDeclValue(trimmed.Substring(colon + 1));
            if (name.Length == 0 || value.Length == 0)
                continue;

            // CSS 自定义属性区分大小写，标准属性统一小写
            if (!name.StartsWith("--", StringComparison.Ordinal))
                name = name.ToLowerInvariant();

            list.Add(new CssDecl { Name = name, Value = value });
        }

        return list;
    }

    // ==================================================================
    // 2. @import 提取（白名单 + 跳过 @media print）
    // ==================================================================

    private static void CollectImports(List<CssNode> nodes, Uri baseUri, List<string> results)
    {
        foreach (var node in nodes)
        {
            if (node.Kind == NodeKind.AtContainer)
            {
                if (IsPrintMedia(node.Header))
                    continue;
                CollectImports(node.Children, baseUri, results);
                continue;
            }

            if (node.Kind != NodeKind.AtStatement ||
                !node.Header.StartsWith("@import", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = ImportUrlRegex.Match(node.Header);
            if (!match.Success)
                continue;

            string mediaRest = match.Groups[6].Value;
            if (mediaRest.Contains("print", StringComparison.OrdinalIgnoreCase) &&
                !mediaRest.Contains("screen", StringComparison.OrdinalIgnoreCase) &&
                !mediaRest.Contains("all", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string rawUrl = string.Empty;
            for (int g = 1; g <= 5; g++)
            {
                if (match.Groups[g].Success && !string.IsNullOrWhiteSpace(match.Groups[g].Value))
                {
                    rawUrl = match.Groups[g].Value.Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(rawUrl))
                continue;

            if (!Uri.TryCreate(baseUri, rawUrl, out var resolved))
                continue;

            if (IsSafeImportTarget(resolved, baseUri))
                results.Add(resolved.ToString());
        }
    }

    private static bool IsSafeImportTarget(Uri target, Uri baseUri)
    {
        if (target.Scheme != Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttp)
            return false;

        // 禁止导入打印样式
        if (target.Query.Contains("Print.css", StringComparison.OrdinalIgnoreCase))
            return false;

        // 仅允许同站点或同 *.wiki.gg 生态的 load.php
        bool sameHost = string.Equals(target.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase);
        bool sameWikiGg =
            target.Host.EndsWith(".wiki.gg", StringComparison.OrdinalIgnoreCase) &&
            baseUri.Host.EndsWith(".wiki.gg", StringComparison.OrdinalIgnoreCase);

        if (!sameHost && !sameWikiGg)
            return false;

        return target.AbsolutePath.EndsWith("/load.php", StringComparison.OrdinalIgnoreCase);
    }

    // ==================================================================
    // 3. 节点级清洗
    // ==================================================================

    private static List<CssNode> CleanNodes(List<CssNode> nodes, SanitizeStats stats)
    {
        var output = new List<CssNode>(nodes.Count);

        foreach (var node in nodes)
        {
            switch (node.Kind)
            {
                case NodeKind.AtStatement:
                {
                    // @import / @charset 均不保留进最终内联输出
                    if (node.Header.StartsWith("@import", StringComparison.OrdinalIgnoreCase) ||
                        node.Header.StartsWith("@charset", StringComparison.OrdinalIgnoreCase))
                    {
                        stats.DroppedAtRules++;
                        stats.AddDroppedCategory("@import/@charset");
                        continue;
                    }
                    output.Add(node);
                    break;
                }

                case NodeKind.AtContainer:
                {
                    if (IsPrintMedia(node.Header))
                    {
                        stats.DroppedAtRules++;
                        stats.AddDroppedCategory("@media print");
                        continue;
                    }

                    var cleanedChildren = CleanNodes(node.Children, stats);
                    if (cleanedChildren.Count == 0)
                    {
                        stats.DroppedAtRules++;
                        stats.AddDroppedCategory("空@media/@supports容器");
                        continue;
                    }

                    output.Add(new CssNode
                    {
                        Kind = NodeKind.AtContainer,
                        Header = node.Header,
                        Children = cleanedChildren
                    });
                    break;
                }

                case NodeKind.AtOpaque:
                {
                    string h = node.Header;
                    if (h.StartsWith("@page", StringComparison.OrdinalIgnoreCase))
                    {
                        stats.DroppedAtRules++;
                        stats.AddDroppedCategory("@page打印规则");
                        continue;
                    }

                    if (h.StartsWith("@font-face", StringComparison.OrdinalIgnoreCase))
                    {
                        if (HasExternalUrl(node.RawBody))
                        {
                            stats.DroppedAtRules++;
                            stats.AddDroppedCategory("远程@font-face");
                            continue;
                        }
                        output.Add(node);
                        continue;
                    }

                    if (BlockedKeyframesRegex.IsMatch(h))
                    {
                        stats.DroppedAtRules++;
                        stats.AddDroppedCategory("通知/UI动画(@keyframes)");
                        continue;
                    }

                    // 其他 @keyframes 等保留，顺手清理其中可能存在的外链 url
                    string sanitizedBody = SanitizeUrlsInText(node.RawBody, isCursorProp: false, stats);
                    output.Add(new CssNode
                    {
                        Kind = NodeKind.AtOpaque,
                        Header = h,
                        RawBody = sanitizedBody
                    });
                    break;
                }

                case NodeKind.StyleRule:
                {
                    stats.TotalRulesSeen++;
                    ProcessStyleRule(node, output, stats);
                    break;
                }
            }
        }

        return output;
    }

    private enum RootCleanMode
    {
        None,
        RootContainer,
        LogoSlot,
        HeadBase
    }

    private static void ProcessStyleRule(CssNode rule, List<CssNode> output, SanitizeStats stats)
    {
        var normalSelectors = new List<string>();
        var rootSelectors = new List<string>();
        var logoSelectors = new List<string>();
        var headBaseSelectors = new List<string>();
        string? firstDropCat = null;

        foreach (string sel in rule.Selectors)
        {
            if (TryMatchBlockedSelector(sel, out string category))
            {
                stats.DroppedSelectors++;
                firstDropCat ??= category;
                continue;
            }

            if (HeadBaseSelectorRegex.IsMatch(sel))
                headBaseSelectors.Add(sel);
            else if (LogoSlotSelectorRegex.IsMatch(sel))
                logoSelectors.Add(sel);
            else if (IsRootContainerSelector(sel))
                rootSelectors.Add(sel);
            else
                normalSelectors.Add(sel);
        }

        if (normalSelectors.Count == 0 && rootSelectors.Count == 0 &&
            logoSelectors.Count == 0 && headBaseSelectors.Count == 0)
        {
            stats.DroppedRules++;
            stats.AddDroppedCategory(firstDropCat ?? "黑名单规则");
            return;
        }

        int emittedGroups = 0;

        // 1) 普通正文选择器：完整保留样式，仅清理过时属性与外链 URL
        if (normalSelectors.Count > 0)
        {
            var decls = CleanDeclarations(rule.Declarations, RootCleanMode.None, stats);
            if (decls.Count > 0)
            {
                emittedGroups++;
                stats.KeptRules++;
                output.Add(new CssNode
                {
                    Kind = NodeKind.StyleRule,
                    Selectors = normalSelectors,
                    Declarations = decls
                });
            }
        }

        // 2) #p-logo 及其 Logo 链接：仅放行视觉/宽高白名单，杜绝位移与定位干扰
        if (logoSelectors.Count > 0)
        {
            var decls = CleanDeclarations(rule.Declarations, RootCleanMode.LogoSlot, stats);
            stats.SanitizedRootRules++;
            if (decls.Count > 0)
            {
                emittedGroups++;
                stats.KeptRules++;
                output.Add(new CssNode
                {
                    Kind = NodeKind.StyleRule,
                    Selectors = logoSelectors,
                    Declarations = decls
                });
            }
        }

        // 3) #mw-head-base 顶边装饰槽位：仅放行背景/装饰白名单，拦截 margin-top:-5em / height:5em / display:none
        if (headBaseSelectors.Count > 0)
        {
            var decls = CleanDeclarations(rule.Declarations, RootCleanMode.HeadBase, stats);
            stats.SanitizedRootRules++;
            if (decls.Count > 0)
            {
                emittedGroups++;
                stats.KeptRules++;
                output.Add(new CssNode
                {
                    Kind = NodeKind.StyleRule,
                    Selectors = headBaseSelectors,
                    Declarations = decls
                });
            }
        }

        // 4) 静态外壳容器（html/body/#content/.mw-body/#footer 等）：仅放行视觉白名单与 --* 变量
        if (rootSelectors.Count > 0)
        {
            bool onlyPureRoot = rootSelectors.All(s => PureRootPseudoRegex.IsMatch(s));
            var mode = onlyPureRoot ? RootCleanMode.None : RootCleanMode.RootContainer;
            var decls = CleanDeclarations(rule.Declarations, mode, stats);
            if (!onlyPureRoot)
                stats.SanitizedRootRules++;

            if (decls.Count > 0)
            {
                emittedGroups++;
                stats.KeptRules++;
                output.Add(new CssNode
                {
                    Kind = NodeKind.StyleRule,
                    Selectors = rootSelectors,
                    Declarations = decls
                });
            }
        }

        if (emittedGroups == 0)
        {
            stats.DroppedRules++;
            stats.AddDroppedCategory(normalSelectors.Count > 0 ? "声明清空" : "静态外壳非视觉属性清空");
        }
    }

    private static List<CssDecl> CleanDeclarations(
        List<CssDecl> rawDecls,
        RootCleanMode cleanMode,
        SanitizeStats stats)
    {
        var result = new List<CssDecl>(rawDecls.Count);

        foreach (var d in rawDecls)
        {
            string name = d.Name;
            string value = d.Value;

            if (GlobalObsoleteProperties.Contains(name))
                continue;

            bool isCustomProp = name.StartsWith("--", StringComparison.Ordinal);

            if (cleanMode != RootCleanMode.None && !isCustomProp)
            {
                bool allowed = cleanMode switch
                {
                    RootCleanMode.RootContainer => ShellContainerAllowedProperties.Contains(name),
                    RootCleanMode.LogoSlot => ShellLogoAllowedProperties.Contains(name),
                    RootCleanMode.HeadBase => ShellHeadBaseAllowedProperties.Contains(name) &&
                        !(name == "top" && value.Contains("--wikigg-header", StringComparison.OrdinalIgnoreCase)),
                    _ => true
                };

                if (!allowed)
                    continue;

                // 静态外壳节点一律剥离 !important，确保无法击穿 base.css 外壳保护层
                value = ImportantRegex.Replace(value, string.Empty).Trim();
                if (value.Length == 0)
                    continue;
            }

            bool isCursor = name == "cursor";
            value = SanitizeUrlsInText(value, isCursor, stats).Trim();
            if (value.Length == 0)
                continue;

            result.Add(new CssDecl { Name = name, Value = value });
        }

        return result;
    }

    // ==================================================================
    // 4. 外壳专属死变量裁剪（带传递闭包，绝不误删业务/主题变量）
    // ==================================================================

    private static int PruneDeadShellVariables(List<CssNode> nodes)
    {
        // 记录所有变量定义之间的依赖，以及所有非可删变量/普通属性对变量的引用
        var directUsed = new HashSet<string>(StringComparer.Ordinal);
        var varDeps = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        CollectVarUsage(nodes, directUsed, varDeps);

        // 从 directUsed 做 BFS 传递闭包，得到所有被活跃样式间接依赖的变量
        var liveVars = new HashSet<string>(directUsed, StringComparer.Ordinal);
        var queue = new Queue<string>(directUsed);
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (!varDeps.TryGetValue(current, out var deps))
                continue;

            foreach (string dep in deps)
            {
                if (liveVars.Add(dep))
                    queue.Enqueue(dep);
            }
        }

        return RemoveDeadPrunableVars(nodes, liveVars);
    }

    private static void CollectVarUsage(
        List<CssNode> nodes,
        HashSet<string> directUsed,
        Dictionary<string, HashSet<string>> varDeps)
    {
        foreach (var node in nodes)
        {
            if (node.Kind == NodeKind.AtContainer)
            {
                CollectVarUsage(node.Children, directUsed, varDeps);
            }
            else if (node.Kind == NodeKind.AtOpaque)
            {
                foreach (Match m in VarRefRegex.Matches(node.RawBody))
                    directUsed.Add(m.Groups[1].Value);
            }
            else if (node.Kind == NodeKind.StyleRule)
            {
                foreach (var d in node.Declarations)
                {
                    if (IsPrunableShellVar(d.Name))
                    {
                        foreach (Match m in VarRefRegex.Matches(d.Value))
                        {
                            if (!varDeps.TryGetValue(d.Name, out var set))
                            {
                                set = new HashSet<string>(StringComparer.Ordinal);
                                varDeps[d.Name] = set;
                            }
                            set.Add(m.Groups[1].Value);
                        }
                    }
                    else
                    {
                        foreach (Match m in VarRefRegex.Matches(d.Value))
                            directUsed.Add(m.Groups[1].Value);
                    }
                }
            }
        }
    }

    private static int RemoveDeadPrunableVars(List<CssNode> nodes, HashSet<string> liveVars)
    {
        int removed = 0;
        foreach (var node in nodes)
        {
            if (node.Kind == NodeKind.AtContainer)
            {
                removed += RemoveDeadPrunableVars(node.Children, liveVars);
            }
            else if (node.Kind == NodeKind.StyleRule)
            {
                for (int i = node.Declarations.Count - 1; i >= 0; i--)
                {
                    string name = node.Declarations[i].Name;
                    if (IsPrunableShellVar(name) && !liveVars.Contains(name))
                    {
                        node.Declarations.RemoveAt(i);
                        removed++;
                    }
                }
            }
        }
        return removed;
    }

    private static List<CssNode> PruneEmptyNodes(List<CssNode> nodes)
    {
        var result = new List<CssNode>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node.Kind == NodeKind.StyleRule)
            {
                if (node.Declarations.Count > 0 && node.Selectors.Count > 0)
                    result.Add(node);
            }
            else if (node.Kind == NodeKind.AtContainer)
            {
                node.Children = PruneEmptyNodes(node.Children);
                if (node.Children.Count > 0)
                    result.Add(node);
            }
            else
            {
                result.Add(node);
            }
        }
        return result;
    }

    // ==================================================================
    // 5. CSS 输出（每条规则单行，兼顾体积与可读性）
    // ==================================================================

    private static void EmitNodes(List<CssNode> nodes, StringBuilder sb, string indent)
    {
        foreach (var node in nodes)
        {
            switch (node.Kind)
            {
                case NodeKind.AtStatement:
                    sb.Append(indent).Append(node.Header).AppendLine(";");
                    break;

                case NodeKind.AtOpaque:
                    sb.Append(indent).Append(node.Header).Append('{').Append(node.RawBody.Trim()).AppendLine("}");
                    break;

                case NodeKind.AtContainer:
                    sb.Append(indent).Append(node.Header).AppendLine("{");
                    EmitNodes(node.Children, sb, indent + "  ");
                    sb.Append(indent).AppendLine("}");
                    break;

                case NodeKind.StyleRule:
                    sb.Append(indent);
                    for (int s = 0; s < node.Selectors.Count; s++)
                    {
                        if (s > 0) sb.Append(',');
                        sb.Append(node.Selectors[s]);
                    }
                    sb.Append('{');
                    for (int d = 0; d < node.Declarations.Count; d++)
                    {
                        if (d > 0) sb.Append(';');
                        sb.Append(node.Declarations[d].Name).Append(':').Append(node.Declarations[d].Value);
                    }
                    sb.AppendLine("}");
                    break;
            }
        }
    }

    // ==================================================================
    // 6. 判定与字符串辅助
    // ==================================================================

    private static bool TryMatchBlockedSelector(string selector, out string category)
    {
        foreach (var (cat, pattern) in BlockedSelectorRules)
        {
            if (pattern.IsMatch(selector))
            {
                category = cat;
                return true;
            }
        }
        category = string.Empty;
        return false;
    }

    private static bool IsRootContainerSelector(string selector) =>
        RootContainerSelectorRegex.IsMatch(selector);

    private static bool IsPrunableShellVar(string name)
    {
        foreach (string prefix in PrunableShellVarPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsContainerAtRule(string header) =>
        header.StartsWith("@media", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("@supports", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("@layer", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("@container", StringComparison.OrdinalIgnoreCase) ||
        header.StartsWith("@scope", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrintMedia(string header)
    {
        if (!header.StartsWith("@media", StringComparison.OrdinalIgnoreCase))
            return false;
        string rest = header.Substring(6);
        return rest.Contains("print", StringComparison.OrdinalIgnoreCase) &&
               !rest.Contains("screen", StringComparison.OrdinalIgnoreCase) &&
               !rest.Contains("all", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasExternalUrl(string text)
    {
        foreach (Match m in UrlFuncRegex.Matches(text))
        {
            string url = ExtractMatchedUrl(m);
            if (!IsOfflineSafeUrl(url))
                return true;
        }
        return false;
    }

    private static string SanitizeUrlsInText(string text, bool isCursorProp, SanitizeStats stats)
    {
        if (!text.Contains("url(", StringComparison.OrdinalIgnoreCase))
            return text;

        if (isCursorProp)
        {
            // cursor: url(foo.cur), pointer -> 移除外链段，保留标准回退光标
            var parts = SplitTopLevel(text, ',');
            var kept = new List<string>(parts.Count);
            foreach (string rawPart in parts)
            {
                string part = rawPart.Trim();
                if (part.Contains("url(", StringComparison.OrdinalIgnoreCase) && HasExternalUrl(part))
                {
                    stats.RewrittenExternalUrls++;
                    continue;
                }
                if (part.Length > 0)
                    kept.Add(part);
            }
            return string.Join(", ", kept);
        }

        return UrlFuncRegex.Replace(text, m =>
        {
            string url = ExtractMatchedUrl(m);
            if (IsOfflineSafeUrl(url))
            {
                stats.PreservedDataUrls++;
                return m.Value;
            }

            if (stats.ExternalUrlRewriter is not null)
            {
                string resolved = ResolveUrl(url, stats.BaseUri);
                string? rewritten = stats.ExternalUrlRewriter(resolved);
                if (!string.IsNullOrWhiteSpace(rewritten))
                {
                    stats.LocalizedAssetUrls++;
                    return $"url(\"{rewritten}\")";
                }
            }

            stats.RewrittenExternalUrls++;
            return "none";
        });
    }

    private static string ResolveUrl(string rawUrl, Uri? baseUri)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return string.Empty;

        string trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
            return "https:" + trimmed;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var abs))
            return abs.ToString();

        if (baseUri is not null && Uri.TryCreate(baseUri, trimmed, out var combined))
            return combined.ToString();

        return trimmed;
    }

    private static string ExtractMatchedUrl(Match m)
    {
        if (m.Groups[1].Success) return m.Groups[1].Value.Trim();
        if (m.Groups[2].Success) return m.Groups[2].Value.Trim();
        if (m.Groups[3].Success) return m.Groups[3].Value.Trim();
        return string.Empty;
    }

    private static bool IsOfflineSafeUrl(string url) =>
        string.IsNullOrEmpty(url) ||
        url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith('#');

    private static void SkipWsAndComments(string s, ref int i, int end)
    {
        while (i < end)
        {
            if (char.IsWhiteSpace(s[i]))
            {
                i++;
                continue;
            }
            if (i + 1 < end && s[i] == '/' && s[i + 1] == '*')
            {
                SkipComment(s, ref i, end);
                continue;
            }
            break;
        }
    }

    private static void SkipComment(string s, ref int i, int end)
    {
        i += 2;
        while (i + 1 < end && !(s[i] == '*' && s[i + 1] == '/'))
            i++;
        i = Math.Min(end, i + 2);
    }

    private static void SkipString(string s, ref int i, int end)
    {
        char quote = s[i++];
        while (i < end)
        {
            if (s[i] == '\\')
            {
                i = Math.Min(end, i + 2);
                continue;
            }
            if (s[i] == quote)
            {
                i++;
                break;
            }
            i++;
        }
    }

    private static int FindMatchingBrace(string s, int openIdx, int end)
    {
        int depth = 0;
        int i = openIdx;
        while (i < end)
        {
            char c = s[i];
            if (c == '/' && i + 1 < end && s[i + 1] == '*')
            {
                SkipComment(s, ref i, end);
                continue;
            }
            if (c == '"' || c == '\'')
            {
                SkipString(s, ref i, end);
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
            i++;
        }
        return end - 1;
    }

    private static string StripComments(string s)
    {
        if (!s.Contains("/*", StringComparison.Ordinal))
            return s;

        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '"' || c == '\'')
            {
                int start = i;
                SkipString(s, ref i, s.Length);
                sb.Append(s, start, i - start);
                continue;
            }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                SkipComment(s, ref i, s.Length);
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static List<string> SplitTopLevel(string s, char separator)
    {
        var parts = new List<string>();
        int paren = 0;
        int bracket = 0;
        int start = 0;

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"' || c == '\'')
            {
                SkipString(s, ref i, s.Length);
                i--; // for 循环会再 ++
                continue;
            }
            if (c == '(') paren++;
            else if (c == ')') paren = Math.Max(0, paren - 1);
            else if (c == '[') bracket++;
            else if (c == ']') bracket = Math.Max(0, bracket - 1);
            else if (c == separator && paren == 0 && bracket == 0)
            {
                parts.Add(s.Substring(start, i - start));
                start = i + 1;
            }
        }

        parts.Add(s.Substring(start));
        return parts;
    }

    private static int FindTopLevelChar(string s, char target)
    {
        int paren = 0;
        int bracket = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"' || c == '\'')
            {
                SkipString(s, ref i, s.Length);
                i--;
                continue;
            }
            if (c == '(') paren++;
            else if (c == ')') paren = Math.Max(0, paren - 1);
            else if (c == '[') bracket++;
            else if (c == ']') bracket = Math.Max(0, bracket - 1);
            else if (c == target && paren == 0 && bracket == 0)
                return i;
        }
        return -1;
    }

    private static string NormalizeWhitespace(string s) =>
        WhitespaceRegex.Replace(s.Trim(), " ");

    private static string NormalizeDeclValue(string s)
    {
        // 不压缩引号内部（保护 data:image/svg+xml 中的空格），仅压缩外围空白
        string trimmed = s.Trim();
        if (!trimmed.Contains('"') && !trimmed.Contains('\''))
            return WhitespaceRegex.Replace(trimmed, " ");

        var sb = new StringBuilder(trimmed.Length);
        bool inWs = false;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == '"' || c == '\'')
            {
                if (inWs && sb.Length > 0)
                {
                    sb.Append(' ');
                    inWs = false;
                }
                int start = i;
                SkipString(trimmed, ref i, trimmed.Length);
                sb.Append(trimmed, start, i - start);
                i--;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                inWs = true;
            }
            else
            {
                if (inWs && sb.Length > 0)
                {
                    sb.Append(' ');
                    inWs = false;
                }
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
