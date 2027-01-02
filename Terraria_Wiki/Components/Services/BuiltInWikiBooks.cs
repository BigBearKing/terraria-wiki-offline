using Terraria_Wiki.Models;

namespace Terraria_Wiki.Services;

/// <summary>
/// 内置官方泰拉瑞亚生态 Wiki 的编译期定义与白名单。
///
/// 为什么不再放在 Resources/Raw/default-wikibooks.json：
/// 1. Windows 免安装包下，Raw 文件会以明文 JSON 散落在 exe 旁，用户误改容易导致启动解析崩溃；
/// 2. 编进程序集（Windows Release 下进入 NativeAOT 原生二进制）后，外部无法通过篡改 JSON 伪造内置站点，
///    同时 <see cref="IsOfficialBuiltIn"/> 核对 Id + ApiBaseUrl，可作为后续免费内置额度校验的可信白名单。
/// </summary>
public static class BuiltInWikiBooks
{
    private static readonly Dictionary<int, string> OfficialBuiltInApiById = new()
    {
        [1] = "https://terraria.wiki.gg/zh/api.php",
        [2] = "https://calamity.huijiwiki.com/api.php",
        [3] = "https://terraria.wiki.gg/api.php",
        [4] = "https://calamitymod.wiki.gg/api.php",
        [5] = "https://fargosmods.wiki.gg/zh/api.php",
        [6] = "https://thoriummod.wiki.gg/zh/api.php",
        [7] = "https://fargosmods.wiki.gg/api.php",
        [8] = "https://thoriummod.wiki.gg/api.php",
    };

    /// <summary>
    /// 严格判定一条 WikiBook 是否为官方内置站点（同时核对 Id 与 ApiBaseUrl，不单信数据库里的 IsCustom 列）。
    /// </summary>
    public static bool IsOfficialBuiltIn(WikiBook? book)
    {
        if (book is null || book.IsCustom)
            return false;

        if (!OfficialBuiltInApiById.TryGetValue(book.Id, out var expectedApi))
            return false;

        var actualApi = book.ApiBaseUrl?.Trim().TrimEnd('/') ?? string.Empty;
        return string.Equals(actualApi, expectedApi, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>每次调用返回全新的默认内置 WikiBook 列表实例，供种子同步使用。</summary>
    public static List<WikiBook> CreateDefaults() =>
    [
        new WikiBook
        {
            Id = 1,
            Title = "泰拉瑞亚中文百科",
            Description = "《泰拉瑞亚》是冒险之地！是神秘之地！是可让你塑造、捍卫、享受的大地。在泰拉瑞亚，你有无穷选择。手指发痒的动作游戏迷？建筑大师？收藏家？探险家？每个人都能找到自己想要的。",
            ApiBaseUrl = "https://terraria.wiki.gg/zh/api.php",
            BaseUrl = "https://terraria.wiki.gg",
            UseTls = false,
            RedirectListUrl = "/zh/wiki/Special:ListRedirects?limit=5000",
            MainNamespace = 0,
            AdditionalNamespaces = "10000",
            JunkXPath = "//div[@id='marker-for-new-portlet-link']|//span[@class='mw-editsection']|//comment()",
            Language = "zh",
            DataFolder = "Terraria_Wiki_zh",
            DefaultPageContent = "请先下载数据",
            DefaultPageTitle = "Terraria Wiki",
            DefaultMaxPagesPerMinute = 90,
            IsCustom = false,
            SiteProfile = "wikigg",
            ArticlePath = "/zh/wiki/$1",
            FetchMode = (int)WikiFetchMode.Api,
        },
        new WikiBook
        {
            Id = 2,
            Title = "灾厄中文百科",
            Description = "灾厄模组是泰拉瑞亚的最大内容添加类模组，在原版毕业之后加入了数个小时的新流程，还有大量新敌怪和数量超越原版的新Boss。",
            BaseUrl = "https://calamity.huijiwiki.com",
            ApiBaseUrl = "https://calamity.huijiwiki.com/api.php",
            UseTls = true,
            RedirectListUrl = "/wiki/%E7%89%B9%E6%AE%8A:%E9%87%8D%E5%AE%9A%E5%90%91%E9%A1%B5%E5%88%97%E8%A1%A8?limit=5000",
            MainNamespace = 0,
            AdditionalNamespaces = "",
            JunkXPath = "//span[@class='mw-editsection']|//comment()",
            Language = "zh",
            DataFolder = "Calamity_Wiki_zh",
            DefaultPageContent = "请先下载数据",
            DefaultPageTitle = "首页",
            DefaultMaxPagesPerMinute = 300,
            IsCustom = false,
            SiteProfile = "huiji",
            ArticlePath = "/wiki/$1",
            FetchMode = (int)WikiFetchMode.Html,
        },
        new WikiBook
        {
            Id = 3,
            Title = "Terraria Wiki",
            Description = "Terraria is a land of adventure! A land of mystery! A land that's yours to shape, defend, and enjoy. Your options in Terraria are limitless. Are you an action gamer with an itchy trigger finger? A master builder? A collector? An explorer? There's something for everyone.",
            ApiBaseUrl = "https://terraria.wiki.gg/api.php",
            BaseUrl = "https://terraria.wiki.gg",
            UseTls = false,
            RedirectListUrl = "/wiki/Special:ListRedirects?limit=5000",
            MainNamespace = 0,
            AdditionalNamespaces = "110",
            JunkXPath = "//div[@id='marker-for-new-portlet-link']|//span[@class='mw-editsection']|//comment()",
            Language = "en",
            DataFolder = "Terraria_Wiki_en",
            DefaultPageContent = "please download data first",
            DefaultPageTitle = "Terraria Wiki",
            DefaultMaxPagesPerMinute = 90,
            IsCustom = false,
            SiteProfile = "wikigg",
            ArticlePath = "/wiki/$1",
            FetchMode = (int)WikiFetchMode.Api,
        },
        new WikiBook
        {
            Id = 4,
            Title = "Calamity Mod Wiki",
            Description = "The Calamity Mod is a large content mod for Terraria which adds many hours of endgame content and dozens of enemies and bosses dispersed throughout the vanilla game's progression. The Calamity Mod also features several harder difficulty modes, five new biomes and new structures, a new class, more than fifty new songs, over fifty recipes for previously uncraftable vanilla items, and other assorted changes to vanilla gameplay.",
            ApiBaseUrl = "https://calamitymod.wiki.gg/api.php",
            BaseUrl = "https://calamitymod.wiki.gg",
            UseTls = false,
            RedirectListUrl = "/wiki/Special:ListRedirects?limit=5000",
            MainNamespace = 0,
            AdditionalNamespaces = "10000",
            JunkXPath = "//div[@id='marker-for-new-portlet-link']|//span[@class='mw-editsection']|//comment()",
            Language = "en",
            DataFolder = "Calamity_Wiki_en",
            DefaultPageContent = "please download data first",
            DefaultPageTitle = "Calamity Mod Wiki",
            DefaultMaxPagesPerMinute = 90,
            IsCustom = false,
            SiteProfile = "wikigg",
            ArticlePath = "/wiki/$1",
            FetchMode = (int)WikiFetchMode.Api,
        },
        new WikiBook
        {
            Id = 5,
            Title = "法狗中文百科",
            Description = "Fargo's Mod（俗称法狗）在泰拉瑞亚游戏流程的各时期加入各种内容，主要分为「Fargo突变」与「Fargo魂石」两个模组：突变侧重减少肝度的功能与出售召唤物的城镇 NPC；魂石则加入魔石、魂石等大量可合成饰品，并大幅重做原版内容。",
            ApiBaseUrl = "https://fargosmods.wiki.gg/zh/api.php",
            BaseUrl = "https://fargosmods.wiki.gg",
            UseTls = false,
            RedirectListUrl = "/zh/wiki/Special:ListRedirects?limit=5000",
            MainNamespace = 0,
            AdditionalNamespaces = "",
            JunkXPath = "//span[@class='mw-editsection']|//comment()",
            Language = "zh",
            DataFolder = "Fargo_Wiki_zh",
            DefaultPageContent = "请先下载数据",
            DefaultPageTitle = "Fargo's Mods Wiki",
            DefaultMaxPagesPerMinute = 90,
            IsCustom = false,
            SiteProfile = "wikigg",
            ArticlePath = "/zh/wiki/$1",
            FetchMode = (int)WikiFetchMode.Api,
        },
        new WikiBook
        {
            Id = 6,
            Title = "瑟银中文百科",
            Description = "瑟银模组是泰拉瑞亚最大的模组之一，加入了超过 2600 件新物品、11 场全新的 Boss 战斗、一批新敌怪、一个全新生物群落，以及三个新职业。",
            ApiBaseUrl = "https://thoriummod.wiki.gg/zh/api.php",
            BaseUrl = "https://thoriummod.wiki.gg",
            UseTls = false,
            RedirectListUrl = "/zh/wiki/Special:ListRedirects?limit=5000",
            MainNamespace = 0,
            AdditionalNamespaces = "10000",
            JunkXPath = "//span[@class='mw-editsection']|//comment()",
            Language = "zh",
            DataFolder = "Thorium_Wiki_zh",
            DefaultPageContent = "请先下载数据",
            DefaultPageTitle = "Thorium Mod Wiki",
            DefaultMaxPagesPerMinute = 90,
            IsCustom = false,
            SiteProfile = "wikigg",
            ArticlePath = "/zh/wiki/$1",
            FetchMode = (int)WikiFetchMode.Api,
        },
        new WikiBook
        {
            Id = 7,
            Title = "Fargo's Mods Wiki",
            Description = "Fargo's Mods are a set of Terraria mods that collectively add content across all stages of progression. The project consists of two primary mods: Fargo's Mutant Mod, mainly centered around QOL, and Fargo's Souls Mod, which adds content and significantly revamps vanilla content. Fargo's Souls Mod also has three officially supported addons: Fargo's Music Mod, Calamity - Fargo's Souls DLC and Fargo's Best of Both Worlds.",
            ApiBaseUrl = "https://fargosmods.wiki.gg/api.php",
            BaseUrl = "https://fargosmods.wiki.gg",
            UseTls = false,
            RedirectListUrl = "/wiki/Special:ListRedirects?limit=5000",
            MainNamespace = 0,
            AdditionalNamespaces = "",
            JunkXPath = "//span[@class='mw-editsection']|//comment()",
            Language = "en",
            DataFolder = "Fargo_Wiki_en",
            DefaultPageContent = "please download data first",
            DefaultPageTitle = "Fargo's Mods Wiki",
            DefaultMaxPagesPerMinute = 90,
            IsCustom = false,
            SiteProfile = "wikigg",
            ArticlePath = "/wiki/$1",
            FetchMode = (int)WikiFetchMode.Api,
        },
        new WikiBook
        {
            Id = 8,
            Title = "Thorium Mod Wiki",
            Description = "Thorium Mod is one of the largest content mods for Terraria, adding over 2,600 new items, 11 challenging new boss fights, a host of new enemies, an entirely new biome and three new classes, along with many new mechanics to explore.",
            ApiBaseUrl = "https://thoriummod.wiki.gg/api.php",
            BaseUrl = "https://thoriummod.wiki.gg",
            UseTls = false,
            RedirectListUrl = "/wiki/Special:ListRedirects?limit=5000",
            MainNamespace = 0,
            AdditionalNamespaces = "10000",
            JunkXPath = "//span[@class='mw-editsection']|//comment()",
            Language = "en",
            DataFolder = "Thorium_Wiki_en",
            DefaultPageContent = "please download data first",
            DefaultPageTitle = "Thorium Mod Wiki",
            DefaultMaxPagesPerMinute = 90,
            IsCustom = false,
            SiteProfile = "wikigg",
            ArticlePath = "/wiki/$1",
            FetchMode = (int)WikiFetchMode.Api,
        },
    ];
}
