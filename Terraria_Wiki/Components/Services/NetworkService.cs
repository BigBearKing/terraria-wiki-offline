using LuYao.TlsClient;
using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Terraria_Wiki.Services;

public sealed record NetworkResponse(
    byte[] Data,
    HttpStatusCode StatusCode,
    string ContentType,
    DateTime? LastModified);

/// <summary>
/// 服务端返回 HTTP 429（Too Many Requests）时抛出的专用异常，保留可选的 Retry-After 冷却时长。
/// 继承自 <see cref="HttpRequestException"/>，以兼容所有既有异常捕获逻辑。
/// </summary>
public sealed class RateLimitException : HttpRequestException
{
    public TimeSpan? RetryAfter { get; }

    public RateLimitException(string message, TimeSpan? retryAfter)
        : base(message, null, HttpStatusCode.TooManyRequests)
    {
        RetryAfter = retryAfter;
    }
}

/// <summary>
/// 单个分片的下载进度：只由负责该分片的协程顺序更新。
/// </summary>
internal sealed class DownloadSegment
{
    public int Index { get; }
    public long Start { get; }
    public long End { get; }
    public long Length => End - Start + 1;
    public long Downloaded { get; set; }
    public long Remaining => Length - Downloaded;
    public bool IsCompleted => Downloaded >= Length;

    public DownloadSegment(int index, long start, long end)
    {
        Index = index;
        Start = start;
        End = end;
    }
}

/// <summary>
/// 大文件（≥ 5MB）多线程分片下载状态：跨重试保留各分片已写入的数据与进度。
/// </summary>
internal sealed class SegmentedDownloadState
{
    public byte[] Data { get; }
    public DownloadSegment[] Segments { get; }

    public SegmentedDownloadState(long totalLength, int segmentCount)
    {
        Data = new byte[totalLength];
        Segments = CreateSegments(totalLength, segmentCount);
    }

    private static DownloadSegment[] CreateSegments(long totalLength, int segmentCount)
    {
        var count = Math.Max(1, segmentCount);
        var baseSize = totalLength / count;
        var remainder = totalLength % count;
        var segments = new DownloadSegment[count];
        long offset = 0;

        for (int i = 0; i < count; i++)
        {
            long length = baseSize + (i < remainder ? 1 : 0);
            segments[i] = new DownloadSegment(i, offset, offset + length - 1);
            offset += length;
        }

        return segments;
    }
}

/// <summary>
/// 单次资源下载的续传状态：重试时保留已收到的字节，用 HTTP Range 只补剩余部分。
/// 大文件（≥ 5MB）且服务端支持 Range 时，会升级为多线程分片状态。
/// 只由同一个下载 worker 顺序使用，不需要加锁。
/// </summary>
public sealed class DownloadResumeState
{
    public MemoryStream Buffer { get; } = new();

    /// <summary>强 ETag（If-Range 用）；弱 ETag 不参与续传校验。</summary>
    public string? ETag { get; set; }

    public DateTime? LastModified { get; set; }

    public string? ContentType { get; set; }

    public long? TotalLength { get; set; }

    /// <summary>确认服务端不支持分片 Range 时置为 true，后续重试直接走单流。</summary>
    internal bool RangeUnsupported { get; set; }

    /// <summary>大文件多线程分片下载状态；为 null 时走单流续传。</summary>
    internal SegmentedDownloadState? Segmented { get; set; }

    public void Reset()
    {
        Buffer.SetLength(0);
        Buffer.Position = 0;
        ETag = null;
        LastModified = null;
        ContentType = null;
        TotalLength = null;
        Segmented = null;
    }
}

public static class NetworkService
{
    /// <summary>
    /// 能不能用 LuYao.TlsClient 的指纹客户端。
    /// 这个库的原生库只发布了 win-* / linux-* / osx-* 三套（runtimes/ 下就这些），
    /// 而 maccatalyst-arm64、ios-arm64、android-arm64 在 .NET 的 RID 图里**没有**
    /// osx-* / linux-* 回退，所以这三个平台的包里根本不会有 tls-client.dylib，
    /// P/Invoke 时必然抛 DllNotFoundException（就是日志里那串
    /// "Unable to load shared library 'tls-client'"）。
    /// 这几个平台改用系统 HttpClient：iOS / Mac Catalyst 走 NSUrlSession、
    /// Android 走 AndroidMessageHandler（两者 UseNativeHttpHandler 默认就是 true），
    /// 它们的 TLS 指纹本身就是 Safari / Chrome 的，再配合同样的浏览器头，
    /// 对按指纹拦爬虫的站点（灾厄用的 huijiwiki）一样有效。
    /// </summary>
    private static readonly bool TlsClientSupported =
        !OperatingSystem.IsIOS() && !OperatingSystem.IsMacCatalyst() && !OperatingSystem.IsAndroid();

    /// <summary>
    /// Windows 下走 tls-client 原生库时所有请求共用一个会话：
    /// Cloudflare 的 __cf_bm / cf_clearance 之类 cookie 要跨请求保留，
    /// 否则每个请求都会被重新挑战。
    /// </summary>
    private static readonly string TlsSessionId = Guid.NewGuid().ToString();

    /// <summary>Firefox 135 的 UA（必须和 Firefox_135 指纹配套，别拿 Chrome UA 配 Firefox 指纹）。</summary>
    private const string FirefoxUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:135.0) Gecko/20100101 Firefox/135.0";

    /// <summary>等响应头的上限（含连接建立）。大文件不会卡在这里。</summary>
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(30);

    /// <summary>响应体"空闲"上限：连续这么久没收到字节才判定连接死了，收到一块就重置。</summary>
    private static readonly TimeSpan BodyIdleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>低速检测时间窗：连续超过这个时长且窗口均速低于阈值，判定为僵尸慢连接并断开重连续传。</summary>
    private static readonly TimeSpan LowSpeedWindow = TimeSpan.FromSeconds(15);

    /// <summary>低速重连阈值（8 KB/s）：低于该速率说明连接已事实卡死，换连接 Range 续传通常能恢复。</summary>
    private const double LowSpeedMinBytesPerSecond = 8 * 1024;

    /// <summary>触发多线程分片下载的资源大小阈值（5 MB）。</summary>
    private const long SegmentedDownloadThreshold = 5L * 1024 * 1024;

    /// <summary>单个大文件的最大分片并发数。</summary>
    private const int MaxSegmentsPerFile = 4;

    /// <summary>单个分片内部快速重试次数（局部超时/低速只在当前分片续传，不打断其他分片）。</summary>
    private const int MaxSegmentInternalRetries = 3;

    /// <summary>全局额外分片并发上限，防止多个 worker 同时下大文件时瞬间并发过高触发 429。</summary>
    private static readonly SemaphoreSlim ExtraSegmentConcurrencyGate = new(16, 16);

    /// <summary>文本响应（页面 / JSON）的总读取上限，页面体积小，用总时长更简单。</summary>
    private static readonly TimeSpan StringBodyTimeout = TimeSpan.FromSeconds(60);

#if WINDOWS
    private static readonly HttpClient HttpClient = new(new SocketsHttpHandler
    {
        // 允许同一域名开启多条 HTTP/2 连接，避免大文件分片被同一条丢包 TCP 流拖慢。
        EnableMultipleHttp2Connections = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        // 固定总超时会误杀"文件大但一直在传"的下载：
        // 响应头交给 HeadersTimeout，响应体交给 BodyIdleTimeout + 低速重连。
        Timeout = System.Threading.Timeout.InfiniteTimeSpan
    };
#else
    private static readonly HttpClient HttpClient = new()
    {
        // 固定总超时会误杀"文件大但一直在传"的下载：
        // 响应头交给 HeadersTimeout，响应体交给 BodyIdleTimeout + 低速重连。
        Timeout = System.Threading.Timeout.InfiniteTimeSpan
    };
#endif

    public static Task<bool> IsNetworkAvailableAsync(CancellationToken cancellationToken = default)
    {
#if WINDOWS
        // NativeAOT 下 Microsoft.Maui.Networking.Connectivity 会去调 COM 的
        // Network List Manager：Marshal.GetTypeFromCLSID -> NotSupportedException
        // "COM Interop is not supported on this platform."（Win10 22H2 实测）。
        // Windows 直接用 Win32 的 NetworkInterface，不碰 COM。
        return Task.FromResult(NetworkInterface.GetIsNetworkAvailable());
#else
        return Task.FromResult(Connectivity.Current.NetworkAccess == NetworkAccess.Internet);
#endif
    }

    /// <summary>
    /// 判断一次失败是不是"连不上"这类网络故障（而不是服务端返回了错误）。
    ///
    /// 用异常本身当判据：断网时 .NET 抛的是带
    /// <see cref="HttpRequestError.ConnectionError"/> / <see cref="HttpRequestError.NameResolutionError"/>
    /// 的 <see cref="HttpRequestException"/>，或者 <see cref="SocketException"/>、超时；
    /// 而 404 / 500 / 403 也是 HttpRequestException，但 HttpRequestError 是 Unknown —— 那种只该重试，不该暂停。
    /// 平台 handler（NSUrlSession / AndroidMessageHandler）偶尔不填 HttpRequestError，
    /// 所以调用方还会叠加一次 Connectivity 判断兜底。
    /// </summary>
    public static bool IsConnectivityFailure(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case HttpRequestException
                {
                    HttpRequestError: HttpRequestError.NameResolutionError
                        or HttpRequestError.ConnectionError
                        or HttpRequestError.SecureConnectionError
                        or HttpRequestError.ProxyTunnelError
                }:
                case SocketException:
                case TimeoutException:
                    return true;

                // 断网时请求常常是"卡到超时"才失败，这类也按网络问题处理
                case TaskCanceledException:
                    return true;
            }
        }

        return false;
    }

    // ---- 各平台的"自称"必须和该平台真正用的 TLS 栈对得上 ----
    //   Windows：走 LuYao.TlsClient，ClientHello 是 Chrome 131 桌面版 → 桌面 Chrome 的 UA + Client Hints
    //   iOS / Mac Catalyst：走 NSUrlSession，ClientHello 是 Safari 的 → Safari 的 UA，
    //                       且 Safari 根本不发 Sec-CH-UA*（发了反而露馅）
    //   Android：走 AndroidMessageHandler，ClientHello 是 Chrome for Android 的 →
    //            移动版 Chrome UA + 移动版 hints
    // 混着发（比如 Apple 的 TLS 配 Windows Chrome 的 UA）会被 WAF 当成爬虫直接拦掉。
    private const string AcceptValue = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
    private const string AcceptLanguageValue = "zh-CN,zh;q=0.9";

    private const string ChromeDesktopUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string ChromeClientHints =
        "\"Not_A Brand\";v=\"99\", \"Google Chrome\";v=\"131\", \"Chromium\";v=\"131\"";

    private const string SafariMacUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 " +
        "(KHTML, like Gecko) Version/18.5 Safari/605.1.15";
    private const string SafariIphoneUserAgent =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 18_5 like Mac OS X) AppleWebKit/605.1.15 " +
        "(KHTML, like Gecko) Version/18.5 Mobile/15E148 Safari/604.1";
    private const string SafariIpadUserAgent =
        "Mozilla/5.0 (iPad; CPU OS 18_5 like Mac OS X) AppleWebKit/605.1.15 " +
        "(KHTML, like Gecko) Version/18.5 Mobile/15E148 Safari/604.1";

    private const string ChromeAndroidUserAgent =
        "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36";

    private const string CrawlerUserAgent =
        "TerrariaWikiScraper/1.0 (contact: bigbearkingus@gmail.com)";

    /// <summary>
    /// 一条"浏览器画像"：User-Agent + Client Hints。
    /// <paramref name="ClientHints"/> 为 null 表示这个浏览器不发 Client Hints（Safari）。
    /// </summary>
    private readonly record struct BrowserProfile(
        string UserAgent,
        string? ClientHints,
        string MobileHint,
        string PlatformHint);

    /// <summary>按当前平台挑一组和 TLS 指纹匹配的浏览器画像。</summary>
    private static BrowserProfile GetBrowserProfile()
    {
        if (OperatingSystem.IsIOS())
        {
            var userAgent = DeviceInfo.Current.Idiom == DeviceIdiom.Tablet
                ? SafariIpadUserAgent
                : SafariIphoneUserAgent;
            return new BrowserProfile(userAgent, null, "", "");
        }

        if (OperatingSystem.IsMacCatalyst())
            return new BrowserProfile(SafariMacUserAgent, null, "", "");

        if (OperatingSystem.IsAndroid())
            return new BrowserProfile(ChromeAndroidUserAgent, ChromeClientHints, "?1", "\"Android\"");

        // Windows（以及将来支持 tls-client 的桌面平台）：桌面 Chrome
        return new BrowserProfile(ChromeDesktopUserAgent, ChromeClientHints, "?0", "\"Windows\"");
    }

    public static async Task<string> GetStringAsync(
        string url,
        bool useTls = false,
        CancellationToken cancellationToken = default)
    {
        if (useTls && TlsClientSupported)
        {
            try
            {
                var response = await Task.Run(() => RequestViaTls(url, ifModifiedSince: null), cancellationToken);
                EnsureSuccessStatusCode(response.Status, url, response.Headers);
                return response.Body;
            }
            catch (Exception ex) when (IsTlsNativeUnavailable(ex))
            {
                // 原生库没带上（平台不支持 / 打包缺失）：退回系统 HttpClient，别让整个任务失败
                LogTlsFallbackOnce(ex);
            }
        }

        using var requestMessage = CreateRequest(url, useTls);
        using var responseMessage = await SendWithHeadersTimeoutAsync(requestMessage, cancellationToken);
        EnsureSuccessOrRateLimit(responseMessage);

        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bodyCts.CancelAfter(StringBodyTimeout);
        try
        {
            return await responseMessage.Content.ReadAsStringAsync(bodyCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw CreateRetryableTimeout($"读取响应内容超时（{StringBodyTimeout.TotalSeconds:0}s）");
        }
    }

    public static async Task<byte[]> GetBytesAsync(
        string url,
        bool useTls = false,
        DateTime? ifModifiedSince = null,
        CancellationToken cancellationToken = default,
        DownloadResumeState? resume = null)
    {
        var response = await GetBytesResponseAsync(url, useTls, ifModifiedSince, cancellationToken, resume);
        return response.Data;
    }

    /// <summary>
    /// 下载二进制资源。传入同一个 <paramref name="resume"/> 可在重试时用 HTTP Range 续传：
    /// 已收到的字节保留在 <see cref="DownloadResumeState.Buffer"/> 里，只补剩余部分。
    /// 读取阶段按"空闲超时"判定死连接，不会因为文件大、传得久而误超时。
    /// </summary>
    public static async Task<NetworkResponse> GetBytesResponseAsync(
        string url,
        bool useTls = false,
        DateTime? ifModifiedSince = null,
        CancellationToken cancellationToken = default,
        DownloadResumeState? resume = null)
    {
        if (useTls && TlsClientSupported)
        {
            try
            {
                var response = await Task.Run(() => RequestViaTls(url, ifModifiedSince), cancellationToken);
                if (response.Status != (int)HttpStatusCode.NotModified)
                    EnsureSuccessStatusCode(response.Status, url, response.Headers);

                var contentType = GetResponseHeader(response.Headers, "Content-Type") ?? "application/octet-stream";
                var lastModified = ParseLastModified(GetResponseHeader(response.Headers, "Last-Modified"));
                var data = response.Status == (int)HttpStatusCode.NotModified
                    ? []
                    : Encoding.UTF8.GetBytes(response.Body);

                return new NetworkResponse(data, (HttpStatusCode)response.Status, contentType, lastModified);
            }
            catch (Exception ex) when (IsTlsNativeUnavailable(ex))
            {
                // 同上：原生库不可用就退回系统 HttpClient
                LogTlsFallbackOnce(ex);
            }
        }

        resume ??= new DownloadResumeState();

        // 上一次尝试已进入大文件分片下载且保留了未完成分片：直接并发补完剩余分片，无需重发全量 GET
        if (resume.Segmented is not null)
        {
            return await DownloadSegmentedAsync(url, useTls, resume, initialResponse: null, cancellationToken);
        }

        // useTls 时带上浏览器头：系统 handler 的 TLS 指纹本来就是 Safari / Chrome 的，
        // 再缺这组头（UA / Sec-CH-UA / Accept-Language）反而容易被 WAF 认成爬虫。
        using var requestMessage = CreateRequest(url, useTls);
        long offset = resume.Buffer.Length;

        if (offset > 0)
        {
            requestMessage.Headers.Range = new RangeHeaderValue(offset, null);
            ApplyIfRange(requestMessage, resume);
            App.LogManager?.Info($"资源续传：{url}（已有 {offset} 字节）");
        }
        else if (ifModifiedSince.HasValue)
        {
            requestMessage.Headers.IfModifiedSince = new DateTimeOffset(
                DateTime.SpecifyKind(ifModifiedSince.Value, DateTimeKind.Utc));
        }

        using var responseMessage = await SendWithHeadersTimeoutAsync(requestMessage, cancellationToken);

        if (responseMessage.StatusCode == HttpStatusCode.NotModified)
        {
            if (offset > 0)
            {
                // 发了 Range 却拿到 304：服务器没按续传处理，丢掉残留重新下一遍
                resume.Reset();
                throw CreateRetryableTimeout("续传请求收到 304，重新下载");
            }

            return new NetworkResponse(
                [],
                HttpStatusCode.NotModified,
                responseMessage.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                responseMessage.Content.Headers.LastModified?.UtcDateTime);
        }

        if (responseMessage.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0)
        {
            // 文件变短 / 变了，旧偏移已经越界：丢掉残留，下一轮从 0 开始
            resume.Reset();
            throw CreateRetryableTimeout("续传位置已失效（416），重新下载");
        }

        EnsureSuccessOrRateLimit(responseMessage);

        bool append = false;
        if (responseMessage.StatusCode == HttpStatusCode.PartialContent)
        {
            var contentRange = responseMessage.Content.Headers.ContentRange;
            if (offset <= 0 || contentRange?.From is not long from || from != offset)
            {
                resume.Reset();
                throw CreateRetryableTimeout("服务器返回的 Range 起点不一致，重新下载");
            }

            append = true;
        }
        else if (offset > 0)
        {
            // 服务器忽略了 Range（200 全量）：只能丢掉残留，从头接收
            resume.Reset();
            append = false;
        }

        if (!append)
        {
            resume.Buffer.SetLength(0);
        }

        resume.Buffer.Position = resume.Buffer.Length;

        var etag = responseMessage.Headers.ETag;
        if (etag is { IsWeak: false })
        {
            var etagText = etag.ToString();
            if (append && !string.IsNullOrEmpty(resume.ETag) && resume.ETag != etagText)
            {
                resume.Reset();
                throw CreateRetryableTimeout("文件在续传期间发生变化，重新下载");
            }

            resume.ETag = etagText;
        }
        else if (etag is null)
        {
            resume.ETag = null;
        }

        if (responseMessage.Content.Headers.LastModified is { } lastModifiedHeader)
            resume.LastModified = lastModifiedHeader.UtcDateTime;

        if (responseMessage.Content.Headers.ContentType?.MediaType is { } mediaType)
            resume.ContentType = mediaType;

        long? totalLength = responseMessage.Content.Headers.ContentRange?.Length
                            ?? responseMessage.Content.Headers.ContentLength;
        if (totalLength is long total)
        {
            if (resume.TotalLength is long previousTotal && previousTotal != total)
            {
                resume.Reset();
                throw CreateRetryableTimeout("文件总长度发生变化，重新下载");
            }

            resume.TotalLength = total;
        }

        if (resume.TotalLength is long knownTotal && resume.Buffer.Length > knownTotal)
        {
            resume.Reset();
            throw CreateRetryableTimeout("已下载数据超过文件总长度，重新下载");
        }

        // 大文件（≥ 5MB）首次下载且服务端支持 byte Range：升级为多线程分片并发下载，
        // 第 0 片直接复用当前响应流，其余分片并发发起 Range 请求。
        if (!append &&
            !resume.RangeUnsupported &&
            responseMessage.StatusCode == HttpStatusCode.OK &&
            resume.TotalLength is long segTotal &&
            segTotal >= SegmentedDownloadThreshold &&
            segTotal <= int.MaxValue &&
            SupportsByteRanges(responseMessage))
        {
            resume.Segmented = new SegmentedDownloadState(segTotal, MaxSegmentsPerFile);
            App.LogManager?.Info(
                $"大文件分片下载：{url}（{segTotal / 1024.0 / 1024.0:0.00} MB，{resume.Segmented.Segments.Length} 线程）");

            return await DownloadSegmentedAsync(url, useTls, resume, responseMessage, cancellationToken);
        }

        using (var stream = await responseMessage.Content.ReadAsStreamAsync(cancellationToken))
        {
            await CopyBodyWithIdleTimeoutAsync(stream, resume.Buffer, cancellationToken);
        }

        if (resume.TotalLength is long expectedTotal && resume.Buffer.Length != expectedTotal)
        {
            throw CreateRetryableTimeout(
                $"资源下载不完整（{resume.Buffer.Length}/{expectedTotal} 字节），准备续传");
        }

        var dataBytes = resume.Buffer.ToArray();
        var contentTypeResult = resume.ContentType ?? "application/octet-stream";
        var lastModifiedResult = resume.LastModified;
        resume.Reset();   // 成功后释放累积的字节（10MB 级资源不长期占内存）

        return new NetworkResponse(dataBytes, responseMessage.StatusCode, contentTypeResult, lastModifiedResult);
    }

    /// <summary>
    /// 判断异常是不是"原生库没加载起来"。TlsClient 是静态字段，某些情况下首次访问会包一层
    /// TypeInitializationException，所以一并算进来。
    /// </summary>
    private static bool IsTlsNativeUnavailable(Exception ex) =>
        ex is DllNotFoundException or EntryPointNotFoundException or TypeInitializationException
            or MarshalDirectiveException;

    private static int _tlsFallbackLogged;

    /// <summary>退回系统 HttpClient 只记一次日志，避免每个请求刷一条。</summary>
    private static void LogTlsFallbackOnce(Exception ex)
    {
        if (Interlocked.Exchange(ref _tlsFallbackLogged, 1) == 0)
            App.LogManager?.Error($"TLS 客户端不可用，已改用系统 HttpClient：{ex.Message}");
    }

    private static HttpRequestMessage CreateRequest(string url, bool useTls)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, EncodeUrl(url));

#if ANDROID
        // Android 的 HttpClient 走 AndroidMessageHandler，TLS/HTTP2 指纹并不是 Chrome。
        // 实测（CalamityProbe）：Crawler UA 的重定向页 / API / 图片全部 200；
        // 换成 Chrome Android UA + Client Hints 后反而三个入口全 403。
        // Cloudflare 会把"UA 说自己是 Chrome、TLS 却不是 Chrome"的请求当成伪装拦掉。
        // 所以 Android 不冒充浏览器，统一用 Crawler UA。
        _ = useTls;
        request.Headers.UserAgent.ParseAdd(CrawlerUserAgent);
#else
        if (useTls)
            AddHttpBrowserHeaders(request);
        else
            // 爬虫自己的 UA 只挂在请求上，不再塞进 HttpClient.DefaultRequestHeaders：
            // 否则带浏览器头的回退请求会同时叠两条 UA，服务器看到的是拼接后的怪串。
            request.Headers.UserAgent.ParseAdd(CrawlerUserAgent);
#endif

        return request;
    }

    /// <summary>
    /// 走 tls-client 原生库的请求。
    ///
    /// 用 Firefox_135 指纹 + Firefox UA + 完整导航头：实测灾厄的 Cloudflare
    /// 对 Chrome_131 / Chrome_133 / Safari 指纹都弹"请稍候…"挑战（403），
    /// Firefox_135 能稳定拿到 200（API 与重定向列表均实测通过）。
    ///
    /// 所有请求共用一个 <see cref="TlsSessionId"/> 并打开 cookie jar，
    /// 让 __cf_bm / cf_clearance 之类 cookie 能跨请求保留。
    /// </summary>
    private static Response RequestViaTls(string url, DateTime? ifModifiedSince)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["User-Agent"] = FirefoxUserAgent,
            ["Accept"] = AcceptValue,
            ["Accept-Language"] = AcceptLanguageValue,
            ["Accept-Encoding"] = "gzip, deflate, br",
            ["Sec-Fetch-Dest"] = "document",
            ["Sec-Fetch-Mode"] = "navigate",
            ["Sec-Fetch-Site"] = "none",
            ["Sec-Fetch-User"] = "?1",
            ["Upgrade-Insecure-Requests"] = "1"
        };

        if (ifModifiedSince.HasValue)
        {
            headers["If-Modified-Since"] = new DateTimeOffset(
                DateTime.SpecifyKind(ifModifiedSince.Value, DateTimeKind.Utc)).ToString("R");
        }

        var input = new RequestInput
        {
            SessionId = TlsSessionId,
            FollowRedirects = true,
            TLSClientIdentifier = ClientIdentifiers.Firefox_135,
            TimeoutSeconds = 20,
            RequestUrl = EncodeUrl(url),
            RequestMethod = "GET",
            Headers = headers,
            HeaderOrder = headers.Keys.ToList(),
            WithDefaultCookieJar = true
        };

        return TlsClientNative.Request(input);
    }

    private static void AddHttpBrowserHeaders(HttpRequestMessage request)
    {
        var profile = GetBrowserProfile();
        request.Headers.UserAgent.ParseAdd(profile.UserAgent);
        request.Headers.Accept.ParseAdd(AcceptValue);
        request.Headers.AcceptLanguage.ParseAdd(AcceptLanguageValue);

        if (profile.ClientHints is null) return;
        request.Headers.TryAddWithoutValidation("Sec-CH-UA", profile.ClientHints);
        request.Headers.TryAddWithoutValidation("Sec-CH-UA-Mobile", profile.MobileHint);
        request.Headers.TryAddWithoutValidation("Sec-CH-UA-Platform", profile.PlatformHint);
    }

    private static void EnsureSuccessOrRateLimit(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = ParseRetryAfter(response.Headers.RetryAfter);
            throw new RateLimitException(
                "Response status code does not indicate success: 429 (Too Many Requests).",
                retryAfter);
        }

        response.EnsureSuccessStatusCode();
    }

    private static void EnsureSuccessStatusCode(
        int status,
        string url,
        Dictionary<string, List<string>>? headers = null)
    {
        if (status == (int)HttpStatusCode.TooManyRequests)
        {
            var retryAfter = ParseRetryAfter(GetResponseHeader(headers, "Retry-After"));
            throw new RateLimitException(
                $"TLS request failed with status 429 (Too Many Requests) for {url}",
                retryAfter);
        }

        if (status < 200 || status >= 300)
            throw new HttpRequestException($"TLS request failed with status {status} for {url}", null, (HttpStatusCode)status);
    }

    private static TimeSpan? ParseRetryAfter(RetryConditionHeaderValue? header)
    {
        if (header is null) return null;
        if (header.Delta is { } delta && delta > TimeSpan.Zero)
            return delta;
        if (header.Date is { } date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
                return remaining;
        }
        return null;
    }

    private static TimeSpan? ParseRetryAfter(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return null;
        if (int.TryParse(rawValue.Trim(), out var seconds) && seconds > 0)
            return TimeSpan.FromSeconds(seconds);
        if (DateTimeOffset.TryParse(rawValue, out var date))
        {
            var remaining = date - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
                return remaining;
        }
        return null;
    }

    // 同上，Headers 的真实类型是 Dictionary<string, List<string>>，无需 dynamic。
    private static string? GetResponseHeader(Dictionary<string, List<string>>? headers, string name)
    {
        if (headers is null)
            return null;

        if (headers.TryGetValue(name, out var values) && values.Count > 0)
            return values[0];

        foreach (var kv in headers)
        {
            if (kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase) && kv.Value is { Count: > 0 })
                return kv.Value[0];
        }

        return null;
    }

    private static DateTime? ParseLastModified(string? value)
        => DateTime.TryParse(value, out var dateTime)
            ? dateTime.ToUniversalTime()
            : null;

    /// <summary>只给"等响应头"设上限；连接建立也在这 30 秒里。</summary>
    private static async Task<HttpResponseMessage> SendWithHeadersTimeoutAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(HeadersTimeout);
        try
        {
            return await HttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw CreateRetryableTimeout($"等待响应头超时（{HeadersTimeout.TotalSeconds:0}s）");
        }
    }

    /// <summary>续传时带上 If-Range：文件变了服务器会回 200 全量，而不是拼出错位的数据。</summary>
    private static void ApplyIfRange(HttpRequestMessage request, DownloadResumeState resume)
    {
        if (!string.IsNullOrEmpty(resume.ETag) &&
            EntityTagHeaderValue.TryParse(resume.ETag, out var etag) &&
            etag is { IsWeak: false })
        {
            request.Headers.IfRange = new RangeConditionHeaderValue(etag);
            return;
        }

        if (resume.LastModified is { } lastModified)
        {
            request.Headers.IfRange = new RangeConditionHeaderValue(
                new DateTimeOffset(DateTime.SpecifyKind(lastModified, DateTimeKind.Utc)));
        }
    }

    /// <summary>
    /// 边读边攒，每次 ReadAsync 单独给一个 30 秒空闲超时，并叠加 15 秒窗口低速检测：
    /// 只要还在正常收数据就重置计时，10MB 传 10 分钟也不会被误杀；
    /// 连续 30 秒没数据或持续低于 8 KB/s 才抛可重试异常，走 Range 续传换连接。
    /// </summary>
    private static async Task CopyBodyWithIdleTimeoutAsync(
        Stream source, Stream destination, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long windowStart = Stopwatch.GetTimestamp();
            long windowBytes = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter(BodyIdleTimeout);

                int read;
                try
                {
                    read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw CreateRetryableTimeout(
                        $"响应体读取超时（{BodyIdleTimeout.TotalSeconds:0}s 没有收到数据），准备续传");
                }

                if (read == 0) break;

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);

                CheckLowSpeedWindow(ref windowStart, ref windowBytes, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class RangeNotSupportedException(string message) : Exception(message);

    private sealed class SegmentedFileChangedException(string message) : Exception(message);

    private static bool SupportsByteRanges(HttpResponseMessage response)
    {
        // 经过透明压缩（gzip/br 等）的响应字节偏移与解压后内容不一致，不能按字节分片拼接
        if (response.Content.Headers.ContentEncoding.Count > 0)
            return false;

        foreach (var unit in response.Headers.AcceptRanges)
        {
            if (string.Equals(unit, "bytes", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 并发下载或续传 <see cref="DownloadResumeState.Segmented"/> 中的所有未完成分片。
    /// 若传入了 <paramref name="initialResponse"/>，第 0 片直接复用其响应流，避免浪费首包连接。
    /// </summary>
    private static async Task<NetworkResponse> DownloadSegmentedAsync(
        string url,
        bool useTls,
        DownloadResumeState resume,
        HttpResponseMessage? initialResponse,
        CancellationToken cancellationToken)
    {
        var segmented = resume.Segmented
            ?? throw new InvalidOperationException("Segmented download state is missing.");

        using var groupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var groupToken = groupCts.Token;
        Exception? firstError = null;

        void SignalFailure(Exception ex)
        {
            if (Interlocked.CompareExchange(ref firstError, ex, null) is null)
                groupCts.Cancel();
        }

        var tasks = new List<Task>(segmented.Segments.Length);
        for (int i = 0; i < segmented.Segments.Length; i++)
        {
            var segment = segmented.Segments[i];
            if (segment.IsCompleted) continue;

            var initialForThisSegment = i == 0 ? initialResponse : null;
            bool acquireExtraSlot = i > 0;

            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await DownloadSegmentWithRetriesAsync(
                        url,
                        useTls,
                        resume,
                        segmented,
                        segment,
                        initialForThisSegment,
                        acquireExtraSlot,
                        groupToken);
                }
                catch (OperationCanceledException) when (groupToken.IsCancellationRequested)
                {
                    // 由用户取消或同组其他分片失败触发的联动取消，不覆盖根因异常
                }
                catch (Exception ex)
                {
                    SignalFailure(ex);
                }
            }, CancellationToken.None));
        }

        await Task.WhenAll(tasks);

        cancellationToken.ThrowIfCancellationRequested();

        if (firstError is not null)
        {
            if (firstError is RangeNotSupportedException)
            {
                resume.Reset();
                resume.RangeUnsupported = true;
                throw CreateRetryableTimeout($"服务端不支持分片 Range，退回单流下载：{firstError.Message}");
            }

            if (firstError is SegmentedFileChangedException)
            {
                resume.Reset();
                throw CreateRetryableTimeout(firstError.Message);
            }

            ExceptionDispatchInfo.Capture(firstError).Throw();
        }

        // 兜底核验所有分片完整
        foreach (var seg in segmented.Segments)
        {
            if (!seg.IsCompleted)
            {
                throw CreateRetryableTimeout(
                    $"分片 #{seg.Index} 下载不完整（{seg.Downloaded}/{seg.Length} 字节），准备续传");
            }
        }

        var dataBytes = segmented.Data;
        var contentTypeResult = resume.ContentType ?? "application/octet-stream";
        var lastModifiedResult = resume.LastModified;
        resume.Reset();

        return new NetworkResponse(dataBytes, HttpStatusCode.OK, contentTypeResult, lastModifiedResult);
    }

    private static async Task DownloadSegmentWithRetriesAsync(
        string url,
        bool useTls,
        DownloadResumeState resume,
        SegmentedDownloadState segmented,
        DownloadSegment segment,
        HttpResponseMessage? initialResponse,
        bool acquireExtraSlot,
        CancellationToken cancellationToken)
    {
        bool gateAcquired = false;
        if (acquireExtraSlot)
        {
            await ExtraSegmentConcurrencyGate.WaitAsync(cancellationToken);
            gateAcquired = true;
        }

        try
        {
            int attempt = 0;
            while (!segment.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (initialResponse is not null)
                    {
                        var responseToUse = initialResponse;
                        initialResponse = null;

                        using var stream = await responseToUse.Content.ReadAsStreamAsync(cancellationToken);
                        await ReadSegmentStreamAsync(stream, segmented.Data, segment, cancellationToken);
                    }
                    else
                    {
                        await DownloadSegmentRangeOnceAsync(url, useTls, resume, segmented, segment, cancellationToken);
                    }
                }
                catch (Exception ex) when (IsRetryableSegmentFailure(ex, cancellationToken))
                {
                    attempt++;
                    if (attempt > MaxSegmentInternalRetries)
                        throw;

                    App.LogManager?.Info(
                        $"分片 #{segment.Index} 续传重试（{attempt}/{MaxSegmentInternalRetries}，已有 {segment.Downloaded}/{segment.Length} 字节）：{ex.Message}");

                    await Task.Delay(500 * attempt, cancellationToken);
                }
            }
        }
        finally
        {
            if (gateAcquired)
                ExtraSegmentConcurrencyGate.Release();
        }
    }

    private static async Task DownloadSegmentRangeOnceAsync(
        string url,
        bool useTls,
        DownloadResumeState resume,
        SegmentedDownloadState segmented,
        DownloadSegment segment,
        CancellationToken cancellationToken)
    {
        long rangeStart = segment.Start + segment.Downloaded;
        long rangeEnd = segment.End;

        using var request = CreateRequest(url, useTls);
        request.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);
        ApplyIfRange(request, resume);

        using var response = await SendWithHeadersTimeoutAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            throw new SegmentedFileChangedException("分片续传位置失效（416），重新下载");

        if (response.StatusCode == HttpStatusCode.NotModified)
            throw new SegmentedFileChangedException("分片请求收到 304，重新下载");

        EnsureSuccessOrRateLimit(response);

        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            // 收到 200 全量：可能是 If-Range 命中文件已变更，也可能是代理忽略了 Range
            var respEtag = response.Headers.ETag is { IsWeak: false } e ? e.ToString() : null;
            var respLen = response.Content.Headers.ContentLength;
            bool fileChanged = (!string.IsNullOrEmpty(resume.ETag) && !string.IsNullOrEmpty(respEtag) && respEtag != resume.ETag)
                               || (respLen is long l && resume.TotalLength is long expected && l != expected);

            if (fileChanged)
                throw new SegmentedFileChangedException("文件在分片下载期间发生变化，重新下载");

            throw new RangeNotSupportedException($"分片 #{segment.Index} 收到 {(int)response.StatusCode} 而非 206");
        }

        var contentRange = response.Content.Headers.ContentRange;
        if (contentRange?.From is not long from || from != rangeStart)
            throw new RangeNotSupportedException($"分片 #{segment.Index} 返回的 Range 起点不一致");

        if (contentRange.Length is long reportedTotal &&
            resume.TotalLength is long knownTotal &&
            reportedTotal != knownTotal)
        {
            throw new SegmentedFileChangedException("文件总长度在分片下载期间发生变化，重新下载");
        }

        if (response.Headers.ETag is { IsWeak: false } partEtag &&
            !string.IsNullOrEmpty(resume.ETag) &&
            partEtag.ToString() != resume.ETag)
        {
            throw new SegmentedFileChangedException("文件 ETag 在分片下载期间发生变化，重新下载");
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await ReadSegmentStreamAsync(stream, segmented.Data, segment, cancellationToken);
    }

    private static async Task ReadSegmentStreamAsync(
        Stream source,
        byte[] targetBuffer,
        DownloadSegment segment,
        CancellationToken cancellationToken)
    {
        long windowStart = Stopwatch.GetTimestamp();
        long windowBytes = 0;

        while (!segment.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int writeOffset = checked((int)(segment.Start + segment.Downloaded));
            int toRead = (int)Math.Min(81920, segment.Remaining);

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCts.CancelAfter(BodyIdleTimeout);

            int read;
            try
            {
                read = await source.ReadAsync(targetBuffer.AsMemory(writeOffset, toRead), readCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw CreateRetryableTimeout(
                    $"分片 #{segment.Index} 读取超时（{BodyIdleTimeout.TotalSeconds:0}s 没有收到数据），准备续传");
            }

            if (read == 0)
            {
                throw CreateRetryableTimeout(
                    $"分片 #{segment.Index} 连接提前结束（{segment.Downloaded}/{segment.Length} 字节），准备续传");
            }

            segment.Downloaded += read;
            CheckLowSpeedWindow(ref windowStart, ref windowBytes, read, segment.Index);
        }
    }

    private static void CheckLowSpeedWindow(
        ref long windowStart, ref long windowBytes, int bytesRead, int? segmentIndex = null)
    {
        windowBytes += bytesRead;
        var elapsed = Stopwatch.GetElapsedTime(windowStart);
        if (elapsed < LowSpeedWindow)
            return;

        double bytesPerSecond = windowBytes / elapsed.TotalSeconds;
        if (bytesPerSecond < LowSpeedMinBytesPerSecond)
        {
            string prefix = segmentIndex.HasValue ? $"分片 #{segmentIndex.Value} " : string.Empty;
            throw CreateRetryableTimeout(
                $"{prefix}下载速度过慢（{bytesPerSecond / 1024.0:0.0} KB/s），断开重连并续传");
        }

        windowStart = Stopwatch.GetTimestamp();
        windowBytes = 0;
    }

    private static bool IsRetryableSegmentFailure(Exception ex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return false;

        if (ex is RateLimitException or RangeNotSupportedException or SegmentedFileChangedException)
            return false;

        if (ex is HttpRequestException hre && hre.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            return false;

        // 真正断网（DNS / 连接失败）直接交给外层 CheckNetworkBeforeRetryAsync 暂停，不在分片内盲重试
        if (IsConnectivityFailure(ex))
            return false;

        return ex is HttpRequestException or IOException;
    }

    /// <summary>
    /// 超时用 HttpRequestError.Unknown + IOException 包装：
    /// 既不会被 IsConnectivityFailure 误判成"断网"（那会把整个任务暂停），
    /// 又会让 BatchTaskScheduler 按普通失败重试。
    /// </summary>
    private static HttpRequestException CreateRetryableTimeout(string message)
        => new(HttpRequestError.Unknown, message, new IOException(message));

    private static string EncodeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("输入的字符串不是合法的完整绝对 URL", nameof(url));
        }

        return uri.AbsoluteUri;
    }
}
