using System.Text.Json.Serialization;
using Terraria_Wiki.Services;
namespace Terraria_Wiki.Models;

public class WikiPageSummary
{
    public string Title { get; set; }
    public DateTime LastModified { get; set; }
    public long RevisionId { get; set; }
}
public class WikiPageStringTime
{
    public string Title { get; set; }
    public string Content { get; set; }
    public string LastModified { get; set; }
}

class HistoryTimelineItem
{
    public WikiHistory Data { get; set; } = new();

    // 决定这个条目上方要不要显示日期标题
    public bool ShowDateHeader { get; set; }

    // 具体的标题文本（如 "今天", "10月5日"）
    public string DateLabel { get; set; } = "";
}

// DataService Models 定义
public class PageInfo
{
    public string Title { get; set; }
    public DateTime LastModified { get; set; }
}

public class RawResponse
{
    public RawContinue Continue { get; set; }
    public RawQuery Query { get; set; }
}
public class RawContinue
{
    [JsonPropertyName("gapcontinue")] public string GapContinue { get; set; }
}

public class RawQuery
{
    public Dictionary<string, RawPage> Pages { get; set; }
}

public class RawPage
{
    public string Title { get; set; }
    public string Touched { get; set; }
    public string FullUrl { get; set; }
}

// AppState Models 定义

public class PageViewInfo
{
    public string Title { get; set; }
    public float Position { get; set; }
}
public class TitleWithAnchor
{
    public string Title { get; set; }
    public string Anchor { get; set; }
}
public sealed class ActiveWikiConfig
{
    public string Title { get; set; } = string.Empty;
    public string HomePage { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiBaseUrl { get; set; } = string.Empty;
    public string ArticlePath { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public string Copyright { get; set; } = string.Empty;
    public string SiteProfile { get; set; } = string.Empty;
}
public class JsMsg { public string Type { get; set; } public string Id { get; set; } public string Method { get; set; } public string Data { get; set; } }

public class GitHubReleaseInfo
{
    // GitHub API 返回的 JSON 字段映射
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("body")]
    public string ReleaseNotes { get; set; } = string.Empty;

    [JsonPropertyName("html_url")]
    public string ReleaseUrl { get; set; } = string.Empty;
}

// 更新检查结果模型
public class UpdateCheckResult
{
    public bool IsUpdateAvailable { get; set; }
    public string LatestVersion { get; set; } = string.Empty;
    public string ReleaseNotes { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
}

//搜索结果
public class SearchResultItem
{
    public string Title { get; set; }
    public string RedirectTo { get; set; }
    public string Snippet { get; set; }
}
// 辅助类：用于接收 LIKE 查询出的完整文本
public class RawSearchResult
{
    public string Title { get; set; }
    public string PlainContent { get; set; }
}

//导出数据结构
public class WikiPackageInfo
{
    public int Id { get; set; }
    public string Title { get; set; }
    public bool IsPageDownloaded { get; set; }
    public bool IsResourceDownloaded { get; set; }
    public DateTime UpdateTime { get; set; }
    public string AppVersion { get; set; }
    public List<FileMeta> Files { get; set; }
}

// 记录单个文件的信息
public class FileMeta
{
    public string RelativePath { get; set; }
    public long Size { get; set; }
    public string MD5 { get; set; }
}

public class AssetMetadata
{
    public string FileName { get; set; }
    // SQLite 的 length() 函数返回的是 long 类型（字节数）
    public long FileSize { get; set; }
    public DateTime? LastModified { get; set; }
}

public class TaskConfig
{
    public AppTaskType Id { get; set; }
    public string NameKey { get; set; }
    public string ProcessingTextKey { get; set; }

    public string GetName(LocalizationService loc) =>
        string.IsNullOrEmpty(NameKey) ? "" : loc.Get(NameKey);

    public string GetProcessingText(LocalizationService loc) =>
        string.IsNullOrEmpty(ProcessingTextKey) ? "" : loc.Get(ProcessingTextKey);
}

public class TabModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Title { get; set; } = "";
    public List<PageViewInfo> TabHistory { get; set; } = new();

    // 保存当前正在浏览的页面状态（不在 TabHistory 中）
    public PageViewInfo? CurrentPage { get; set; }
}