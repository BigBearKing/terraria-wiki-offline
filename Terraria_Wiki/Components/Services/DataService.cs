using HtmlAgilityPack;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Terraria_Wiki.Models;

namespace Terraria_Wiki.Services
{
    public class DataService
    {
        private string _baseDir;
        private string _currentDataDir;
        private string _resListPath;
        private string _tempResListPath;
        private string _pageListPath;
        private string _failedPageListPath;
        private string _tempFailedPageListPath;
        private string _failedResListPath;
        private string _tempFailedResListPath;
        private string _updatePageListPath;
        private string _updateResListPath;

        private string TaskRecordsDir => Path.Combine(_storagePath.RootPath, "Tasks");

        private string TempDir => Path.Combine(_storagePath.RootPath, "Temp");

        private string WikiTaskRecordsDir(int wikiId) => Path.Combine(TaskRecordsDir, wikiId.ToString());

        private string PublicFailedPageListPath => Path.Combine(
            WikiTaskRecordsDir(App.AppStateManager!.ActiveWikiBookId), "failed_pages.txt");

        private string PublicFailedResourceListPath => Path.Combine(
            WikiTaskRecordsDir(App.AppStateManager!.ActiveWikiBookId), "failed_resources.txt");

        // 从 WikiBook 加载的 Wiki 源配置
        private string _baseApiUrl;
        private string _baseUrl;
        private string _redirectStartUrl;
        private string _articlePath = string.Empty;
        private WikiFetchMode _fetchMode = WikiFetchMode.Api;
        private bool _isCustomWiki;
        private int _mainNamespace;
        private List<int> _additionalNamespaces = [];
        private string _junkXPath;
        // ================= 事件与状态 =================
        private readonly LogService _log;
        private readonly LocalizationService _loc;
        private readonly StoragePathService _storagePath;
        private readonly AppTaskRunner _taskRunner;
        private readonly WikiProbeService _wikiProbe;
        private const int PageConcurrency = 8;
        private int _maxRetryAttempts;
        private int _resConcurrency;
        private int _pageRateLimitPerMinute;
        private volatile AdaptiveRateLimiter? _activePageRateLimiter;
        private readonly SemaphoreSlim _downloadLock = new(1, 1);
        private CancellationTokenSource? _downloadCts;
        private AppTask? _activeDownloadTask;
        private int _completedPages;
        private int _completedResources;
        private int _totalPages;
        private int _totalResources;
        private readonly SemaphoreSlim _taskSaveLock = new(1, 1);
        private readonly SemaphoreSlim _resourceProgressLock = new(1, 1);

        public DataService(LogService logService, LocalizationService localizationService, StoragePathService storagePath, AppTaskRunner taskRunner, WikiProbeService wikiProbe)
        {
            _log = logService;
            _loc = localizationService;
            _storagePath = storagePath;
            _taskRunner = taskRunner;
            _wikiProbe = wikiProbe;
        }

        public async Task StartOrResumeDownloadAsync(bool includeResources)
        {
            await RunDownloadAsync(
                includeResources,
                includeResources ? AppTaskType.DownloadAll : AppTaskType.DownloadPages);
        }

        public async Task PauseDownloadAsync()
        {
            if (_activeDownloadTask is null) return;
            if (await _taskRunner.PauseAsync(_activeDownloadTask.Id))
                return;
            _activeDownloadTask.Status = AppTaskStatus.Paused;
            await SaveAppTaskAsync();
            _downloadCts?.Cancel();
        }

        public async Task DownloadDataAsync(bool includeResources, CancellationToken cancellationToken = default) =>
            await StartOrResumeDownloadAsync(includeResources);

        public async Task DownloadResourcesAsync(CancellationToken cancellationToken = default) =>
            await RunDownloadAsync(true, AppTaskType.DownloadResources);

        private async Task<AppTask> GetOrCreateTaskAsync(
            int wikiId,
            AppTaskType taskType,
            bool includeResources,
            AppTaskPhase initialPhase)
        {
            var task = (await App.ManagerDb!.GetItemsAsync<AppTask>())
                .Where(t => t.WikiId == wikiId && t.TaskType == taskType && t.Status != AppTaskStatus.Completed)
                .OrderByDescending(t => t.UpdatedTime)
                .FirstOrDefault();

            if (task is null)
            {
                task = new AppTask
                {
                    WikiId = wikiId,
                    TaskType = taskType,
                    IncludeResources = includeResources,
                    Phase = initialPhase,
                    CreatedTime = DateTime.Now,
                    UpdatedTime = DateTime.Now
                };
                await App.ManagerDb.SaveItemAsync(task);
            }

            task.IncludeResources = includeResources;
            if (string.IsNullOrWhiteSpace(task.TaskDirectory) ||
                !task.TaskDirectory.StartsWith(WikiTaskRecordsDir(wikiId), StringComparison.OrdinalIgnoreCase))
            {
                task.TaskDirectory = Path.Combine(WikiTaskRecordsDir(wikiId), task.Id.ToString());
                await App.ManagerDb.SaveItemAsync(task);
            }

            Directory.CreateDirectory(task.TaskDirectory);
            Directory.CreateDirectory(WikiTaskRecordsDir(wikiId));
            return task;
        }

        private async Task<bool> RunManagedTaskAsync(
            AppTask task,
            Func<CancellationToken, Task> action,
            CancellationToken cancellationToken = default,
            bool showError = false)
        {
            if (task.Status == AppTaskStatus.Failed)
                ResetFailedTask(task);

            task.CanPause = true;
            if (!await EnsureNetworkAvailableAsync(task))
                return false;

            return await _taskRunner.RunExistingAsync(
                task,
                async token =>
                {
                    _activeDownloadTask = task;
                    await action(token);
                },
                new AppTaskOptions { ShowError = showError },
                cancellationToken,
                AppTaskAccess.Exclusive);
        }

    private bool CanStartDownloadTask(AppTaskType taskType)
    {
        var currentTask = App.AppStateManager?.CurrentDownloadTask;
        if (currentTask is null || currentTask.Status is AppTaskStatus.Completed or AppTaskStatus.Failed)
            return true;

        return currentTask.TaskType == taskType;
    }

        private void ResetFailedTask(AppTask task)
        {
            task.Status = AppTaskStatus.Pending;
            task.LastError = null;
            task.CompletedPages = 0;
            task.CompletedResources = 0;
            task.TotalPages = 0;
            task.TotalResources = 0;
            task.ResumePageLine = 0;
            task.ResumeResourceLine = 0;
            task.CompletedResourceLines = [];
            task.Phase = task.TaskType == AppTaskType.DownloadResources
                ? AppTaskPhase.DownloadingResources
                : AppTaskPhase.FetchingLists;

            if (task.TaskType == AppTaskType.RetryFailed)
                return;

            if (Directory.Exists(task.TaskDirectory))
                Directory.Delete(task.TaskDirectory, true);
            Directory.CreateDirectory(task.TaskDirectory);
        }

        private async Task RunDownloadAsync(bool includeResources, AppTaskType taskType)
        {
            if (!CanStartDownloadTask(taskType)) return;
            if (!await _downloadLock.WaitAsync(0)) return;
            try
            {
                InitializeSettings();
                var wikiBook = App.AppStateManager!.ActiveWikiBook
                    ?? throw new InvalidOperationException("当前 Wiki 不存在。");
                var wikiId = wikiBook.Id;
                var hadPages = wikiBook.IsPageDownloaded;
                var hadResources = wikiBook.IsResourceDownloaded;
                var existingResourceList = _resListPath;
                var task = await GetOrCreateTaskAsync(
                    wikiId,
                    taskType,
                    includeResources,
                    taskType == AppTaskType.DownloadResources
                        ? AppTaskPhase.DownloadingResources
                        : AppTaskPhase.FetchingLists);
                var completed = await RunManagedTaskAsync(
                    task,
                    async token =>
                    {
                        _downloadStopped = false;
                        ConfigureDownloadPaths(task);
                        ConfigurePublicFailedPaths(wikiId);
                        if (task.TaskType == AppTaskType.DownloadResources && !File.Exists(_resListPath) && File.Exists(existingResourceList))
                            File.Copy(existingResourceList, _resListPath, true);
                        await SaveAppTaskAsync();
                        await CleanupBrokenNodeCountLimitPagesOnceAsync(wikiBook);
                        if (!string.Equals(wikiBook.SiteProfile, "huiji", StringComparison.OrdinalIgnoreCase))
                            await _wikiProbe.FetchAndSaveSiteStylesAsync(wikiBook, token);
                        await ExecuteDownloadAsync(task, token);
                    },
                    showError: true);

                var finishedFirstDownload = completed &&
                    ((!hadPages && wikiBook.IsPageDownloaded) ||
                     (!hadResources && wikiBook.IsResourceDownloaded));
                if (finishedFirstDownload)
                {
                    App.AppStateManager.ResetWikiNavigation();
                    await AppService.WikiRefreshAsync();
                }
            }
            finally
            {
                _downloadCts?.Dispose();
                _downloadCts = null;
                if (_activeDownloadTask is not null)
                    App.AppStateManager?.RemoveActiveTask(_activeDownloadTask.Id);
                _activeDownloadTask = null;
                _downloadLock.Release();
            }
        }

        private async Task<bool> EnsureNetworkAvailableAsync(AppTask task)
        {
            if (await NetworkService.IsNetworkAvailableAsync())
                return true;

            await MarkNetworkUnavailableAsync(task);
            return false;
        }

        private async Task MarkNetworkUnavailableAsync(AppTask task)
        {
            // 多个 worker 会同时走到这里：只让第一个把状态写库并提示，其余直接返回，
            // 否则会排队弹好几次"网络不可用"。
            if (task.Status == AppTaskStatus.Paused)
                return;

            task.Status = task.Phase == AppTaskPhase.FetchingLists
                ? AppTaskStatus.Failed
                : AppTaskStatus.Paused;
            task.LastError = _loc.Get("DataService.NetworkUnavailable");
            task.UpdatedTime = DateTime.Now;
            await App.ManagerDb!.SaveItemAsync(task);
            App.AppStateManager!.SetCurrentDownloadTask(task);
            App.AppStateManager.TriggerAlert(
                _loc.Get("Common.Notice"),
                _loc.Get("DataService.NetworkUnavailable"));
        }

        /// <summary>
        /// 本次下载是否已经因为断网停下。第一个 worker 判定断网后置位，
        /// 其余 worker 随即跟着停（不再各自去发请求、也不各自弹一次提示）。
        /// </summary>
        private volatile bool _downloadStopped;

        private async Task<bool> CheckNetworkBeforeRetryAsync(
            int workerId, BatchLineItem item, int retry, Exception ex, CancellationToken token)
        {
            // 用户主动取消：不算网络问题，交给调度器的取消通道
            token.ThrowIfCancellationRequested();

            // 已经判定过断网：其余 worker 直接跟着停
            if (_downloadStopped)
                throw new DownloadStoppedException();

            // ★ 出错先判"是不是网络断了"：
            //   · 异常本身是连接类故障（DNS / 连不上 / TLS 握手 / 超时）→ 停；
            //   · 异常看着是服务端错误，但系统报告当前无网络 → 也停；
            //   · 都不成立 → 只是这一条失败，交给调度器 1 秒后重试。
            //
            // 断网这条分支刻意不打异常堆栈：断网时每条失败都带 15 行堆栈，
            // 8~10 个 worker 同时失败，一秒就能刷出几百行（实测一次断网 4.9 万行，
            // 系统日志还报了 "QUARANTINED DUE TO HIGH LOGGING VOLUME"）。
            // 这里只留一行"哪条 URL、什么原因"，堆栈对断网没有诊断价值。
            bool networkAvailable = await NetworkService.IsNetworkAvailableAsync(token);
            bool isConnectivityFailure = NetworkService.IsConnectivityFailure(ex);

            // 网络在线且非连接类错误 → 正常重试；
            // 网络在线但偶发 TLS 握手/连接重置（例如 CDN 10 并发抖动）→ 先允许正常重试 2 次，
            // 第 3 次仍报连接类故障或系统明确离线时，才判定为断网并停止任务。
            if (networkAvailable && (!isConnectivityFailure || retry <= 2))
            {
                _log.Error(
                    _loc.Get("DataService.Log.RetryingFailed", workerId, retry, _maxRetryAttempts, item.Line),
                    ex);
                return true;
            }

            _log.Error(_loc.Get("DataService.Log.NetworkUnavailableStopping", item.Line, ex.Message));

            _downloadStopped = true;
            if (_activeDownloadTask is not null)
                await MarkNetworkUnavailableAsync(_activeDownloadTask);
            else
                App.AppStateManager?.TriggerAlert(
                    _loc.Get("Common.Notice"),
                    _loc.Get("DataService.NetworkUnavailable"));

            throw new DownloadStoppedException();
        }

        private static void MergeAndDeduplicateResourceLists(string targetPath, string additionalPath)
        {
            var tempPath = targetPath + ".merge.tmp";
            if (File.Exists(tempPath))
                File.Delete(tempPath);
            using (var writer = new BatchLineWriter(tempPath, 500))
            {
                if (File.Exists(targetPath))
                    foreach (var line in File.ReadLines(targetPath)) writer.Add(line);
                if (File.Exists(additionalPath))
                    foreach (var line in File.ReadLines(additionalPath)) writer.Add(line);
            }

            File.Move(tempPath, targetPath, true);
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }

        /// <summary>
        /// 下载主体。断网时 <see cref="DownloadStoppedException"/> 会从调度器一路上浮到这里：
        /// 任务早已被标成 Paused，这里直接返回 —— 不跑后处理、不清理待续清单，
        /// 用户联网后点继续/重试就能接着下。
        /// </summary>
        private async Task ExecuteDownloadAsync(AppTask task, CancellationToken token)
        {
            try
            {
                await ExecuteDownloadCoreAsync(task, token);
            }
            catch (DownloadStoppedException)
            {
                _log.Info(_loc.Get("DataService.Log.DownloadStoppedNoNetwork"));
            }
        }

        private async Task ExecuteDownloadCoreAsync(AppTask task, CancellationToken token)
        {
            var book = App.AppStateManager!.ActiveWikiBook;
            if (task.TaskType != AppTaskType.DownloadResources)
            {
                if (task.Phase == AppTaskPhase.FetchingLists)
                {
                    if (!File.Exists(_pageListPath) || new FileInfo(_pageListPath).Length == 0)
                    {
                        await FetchWikiRedirectsListAsync(token);
                        await FetchWikiPagesListAsync(token);
                    }
                    task.TotalPages = CountLines(_pageListPath);
                    task.Phase = AppTaskPhase.DownloadingPages;
                    await SaveAppTaskAsync();
                }

                _totalPages = task.TotalPages;
                _completedPages = task.CompletedPages;
                await DownloadPagesBatchAsync(_pageListPath, _resListPath, _failedPageListPath, PageConcurrency, token);
                if (task.IncludeResources)
                {
                    task.Phase = AppTaskPhase.DownloadingResources;
                    if (!File.Exists(_resListPath)) throw new InvalidOperationException("资源清单不存在。");
                    if (task.TotalResources == 0)
                        task.TotalResources = CountLines(_resListPath);
                    if (!File.Exists(_tempResListPath)) File.Copy(_resListPath, _tempResListPath, true);
                    _totalResources = task.TotalResources;
                    _completedResources = task.CompletedResources;
                    await SaveAppTaskAsync();
                    await DownloadResourcesBatchAsync(_resListPath, _failedResListPath, _resConcurrency, cancellationToken: token);
                    book.IsResourceDownloaded = true;
                }
            }
            else
            {
                if (!FileHelper.IsFileValid(_resListPath)) throw new InvalidOperationException("资源清单无效。");
                task.Phase = AppTaskPhase.DownloadingResources;
                if (task.TotalResources == 0)
                    task.TotalResources = CountLines(_resListPath);
                _totalResources = task.TotalResources;
                if (!File.Exists(_tempResListPath)) File.Copy(_resListPath, _tempResListPath, true);
                _completedResources = task.CompletedResources;
                await DownloadResourcesBatchAsync(_resListPath, _failedResListPath, _resConcurrency, cancellationToken: token);
                book.IsResourceDownloaded = true;
            }
            task.Phase = AppTaskPhase.PostProcessing;
            await SaveAppTaskAsync();
            book.IsPageDownloaded = task.TaskType != AppTaskType.DownloadResources || book.IsPageDownloaded;
            book.UpdateTime = DateTime.Now;
            await App.ManagerDb.SaveItemAsync(book);
            await AppService.RefreshWikiBookAsync(App.ManagerDb, App.ContentDb);
            CleanupDownloadDirectory(task);
            task.Status = AppTaskStatus.Completed;
            await SaveAppTaskAsync();
            App.AppStateManager.CurrentDownloadTask = task;
        }

        private void ConfigureDownloadPaths(AppTask task)
        {
            var dir = task.TaskDirectory;
            Directory.CreateDirectory(dir);
            _pageListPath = Path.Combine(dir, "pages.pending.txt");
            _resListPath = Path.Combine(dir, "resources.txt");
            _tempResListPath = Path.Combine(dir, "resources.pending.txt");
            ConfigurePublicFailedPaths(task.WikiId!.Value);
        }

        private static int CountLines(string path) => File.Exists(path) ? File.ReadLines(path).Count() : 0;

        private void ConfigureRetryPaths(string taskDirectory)
        {
            Directory.CreateDirectory(taskDirectory);
            _tempFailedPageListPath = Path.Combine(taskDirectory, "failed_pages.pending.txt");
            _tempFailedResListPath = Path.Combine(taskDirectory, "failed_resources.pending.txt");
        }

        private void ConfigurePublicFailedPaths(int wikiId)
        {
            Directory.CreateDirectory(WikiTaskRecordsDir(wikiId));
            _failedPageListPath = Path.Combine(WikiTaskRecordsDir(wikiId), "failed_pages.txt");
            _failedResListPath = Path.Combine(WikiTaskRecordsDir(wikiId), "failed_resources.txt");
        }

        private async Task SaveAppTaskAsync()
        {
            if (_activeDownloadTask is null || App.ManagerDb is null) return;
            await _taskSaveLock.WaitAsync();
            try
            {
                _activeDownloadTask.UpdatedTime = DateTime.Now;
                _activeDownloadTask.SaveTaskData();
                await App.ManagerDb.SaveItemAsync(_activeDownloadTask);
                App.AppStateManager!.CurrentDownloadTask = _activeDownloadTask;
                App.AppStateManager.NotifyActiveTasksChanged();
            }
            finally
            {
                _taskSaveLock.Release();
            }
        }

        private void CleanupDownloadDirectory(AppTask task)
        {
            if (task.Status != AppTaskStatus.Completed) return;
            if (Directory.Exists(task.TaskDirectory)) Directory.Delete(task.TaskDirectory, true);
        }

        //更新页面和资源
        public async Task UpdateDataAsync(bool includeResources, CancellationToken cancellationToken = default)
        {
            var taskType = includeResources ? AppTaskType.UpdateAll : AppTaskType.UpdatePages;
            if (!CanStartDownloadTask(taskType)) return;
            if (!await _downloadLock.WaitAsync(0)) return;

            if (includeResources)
            {
                _log.Info(_loc.Get("DataService.Log.UpdateAllPagesAndAssets"));
            }
            else
            {
                _log.Info(_loc.Get("DataService.Log.UpdatePagesOnly"));
            }
            try
            {
                InitializeSettings(cleanupTemporaryFiles: false);
                var wikiId = App.AppStateManager!.ActiveWikiBookId;
                var task = await GetOrCreateTaskAsync(
                    wikiId,
                    taskType,
                    includeResources,
                    AppTaskPhase.FetchingLists);
                await RunManagedTaskAsync(
                    task,
                    async token =>
                    {
                        ConfigureUpdatePaths(task);
                        ConfigureRetryPaths(task.TaskDirectory);
                        ConfigurePublicFailedPaths(wikiId);
                        await SaveAppTaskAsync();
                        var activeBook = App.AppStateManager?.ActiveWikiBook;
                        if (activeBook is not null && !string.Equals(activeBook.SiteProfile, "huiji", StringComparison.OrdinalIgnoreCase))
                            await _wikiProbe.FetchAndSaveSiteStylesAsync(activeBook, token);
                        await ExecuteUpdateAsync(task, token);
                    },
                    cancellationToken);
            }
            finally
            {
                if (_activeDownloadTask is not null)
                    App.AppStateManager?.RemoveActiveTask(_activeDownloadTask.Id);
                _activeDownloadTask = null;
                _downloadLock.Release();
            }
        }

        private void ConfigureUpdatePaths(AppTask task)
        {
            Directory.CreateDirectory(task.TaskDirectory);
            _pageListPath = Path.Combine(task.TaskDirectory, "pages.txt");
            _tempResListPath = Path.Combine(task.TaskDirectory, "resources.pending.txt");
            _updatePageListPath = Path.Combine(task.TaskDirectory, "update_pages.txt");
            _updateResListPath = Path.Combine(task.TaskDirectory, "update_resources.txt");
            ConfigurePublicFailedPaths(task.WikiId!.Value);
        }

        private async Task ExecuteUpdateAsync(AppTask task, CancellationToken cancellationToken)
        {
            try
            {
                await ExecuteUpdateCoreAsync(task, cancellationToken);
            }
            catch (DownloadStoppedException)
            {
                _log.Info(_loc.Get("DataService.Log.DownloadStoppedNoNetwork"));
            }
        }

        private async Task ExecuteUpdateCoreAsync(AppTask task, CancellationToken cancellationToken)
        {
            var resourceListPath = _resListPath;
            if (task.Phase == AppTaskPhase.FetchingLists)
            {
                await FetchWikiRedirectsListAsync(cancellationToken);
                await FetchWikiPagesListAsync(cancellationToken);

                await CleanupBrokenNodeCountLimitPagesOnceAsync(App.AppStateManager?.ActiveWikiBook);
                var updateCount = await CheckForPageUpdatesAsync(cancellationToken);
                _log.Success(_loc.Get("DataService.Log.UpdateListReady", updateCount));
                if (updateCount == 0)
                {
                    task.Phase = AppTaskPhase.PostProcessing;
                    task.Status = AppTaskStatus.Completed;
                    await SaveAppTaskAsync();
                    CleanupDownloadDirectory(task);
                    App.AppStateManager?.TriggerAlert(_loc.Get("Common.Notice"), _loc.Get("DataService.Log.NoPagesNeedUpdate"));
                    return;
                }

                _totalPages = task.TotalPages = updateCount;
                _completedPages = task.CompletedPages = 0;
                task.ResumePageLine = 0;
                task.ResumeResourceLine = 0;
                task.CompletedResourceLines = [];
                task.Phase = AppTaskPhase.DownloadingPages;
                await SaveAppTaskAsync();
            }

            if (task.Phase == AppTaskPhase.DownloadingPages)
            {
                _totalPages = task.TotalPages;
                _completedPages = task.CompletedPages;
                await DownloadPagesBatchAsync(_updatePageListPath, _updateResListPath, _failedPageListPath, PageConcurrency, cancellationToken);
                if (task.IncludeResources)
                {
                    task.Phase = AppTaskPhase.DownloadingResources;
                    if (task.TotalResources == 0)
                        task.TotalResources = CountLines(_updateResListPath);
                    _totalResources = task.TotalResources;
                    _completedResources = task.CompletedResources;
                    await SaveAppTaskAsync();
                }
            }

            if (task.Phase == AppTaskPhase.DownloadingResources)
            {
                if (FileHelper.IsFileValid(_updateResListPath) || FileHelper.IsFileValid(_tempResListPath))
                {
                    if (task.TotalResources == 0)
                        task.TotalResources = CountLines(_updateResListPath);
                    _totalResources = task.TotalResources;
                    _completedResources = task.CompletedResources;
                    await DownloadResourcesBatchAsync(_updateResListPath, _failedResListPath, _resConcurrency, cancellationToken: cancellationToken);
                }
            }

            task.Phase = AppTaskPhase.PostProcessing;
            await SaveAppTaskAsync();
            if (FileHelper.IsFileValid(_updateResListPath))
            {
                await FileHelper.AppendFileAsync(_updateResListPath, resourceListPath);
                if (File.Exists(resourceListPath))
                {
                    string tempFile = Path.Combine(_currentDataDir, $"temp_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                    FileHelper.RemoveDuplicatesOptimized(resourceListPath, tempFile);
                    File.Delete(resourceListPath);
                    File.Move(tempFile, resourceListPath, true);
                }
            }
            var book = App.AppStateManager.ActiveWikiBook;
            book.UpdateTime = DateTime.Now;
            await App.ManagerDb.SaveItemAsync(book);
            await AppService.RefreshWikiBookAsync(App.ManagerDb, App.ContentDb);
            CleanupTemporaryFiles();
            task.Status = AppTaskStatus.Completed;
            await SaveAppTaskAsync();
            CleanupDownloadDirectory(task);

            if (task.IncludeResources)
            {
                _log.Success(_loc.Get("DataService.Log.AllPagesAndAssetsUpdated"));
                App.AppStateManager?.TriggerAlert(_loc.Get("Common.Notice"), _loc.Get("DataService.Log.AllPagesAndAssetsUpdated"));
            }
            else
            {
                _log.Success(_loc.Get("DataService.Log.PagesUpdateCompleted"));
                App.AppStateManager?.TriggerAlert(_loc.Get("Common.Notice"), _loc.Get("DataService.Log.PagesUpdateCompleted"));
            }
        }


        //检查是否有要更新的页面
        private async Task<int> CheckForPageUpdatesAsync(CancellationToken cancellationToken = default)
        {
            if (!File.Exists(_pageListPath))
                return 0;

            // 一次性只查 (Title, LastModified)，避免逐页读取整份 HTML 正文
            var localLastModified = await App.ContentDb!.GetPageLastModifiedMapAsync();
            using var writer = new BatchLineWriter(_updatePageListPath, 200);
            int updateCount = 0;

            foreach (var line in File.ReadLines(_pageListPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parts = line.Split('|');
                if (parts.Length < 2)
                    continue;

                if (!DateTime.TryParse(parts[1], out var remoteLastModified))
                    continue;

                if (!localLastModified.TryGetValue(parts[0], out var localTime) || localTime != remoteLastModified)
                {
                    writer.Add(line);
                    updateCount++;
                }
            }

            writer.Flush();
            return updateCount;
        }

        //删除图片资源
        public async Task DeleteResourcesAsync()
            => await _taskRunner.RunAsync(AppTaskType.DeleteResources, _ => DeleteResourcesCoreAsync(), access: AppTaskAccess.Exclusive);

        private async Task DeleteResourcesCoreAsync()
        {
            _log.Info(_loc.Get("DataService.Log.DeleteAssetsStart"));
            await App.ContentDb.DeleteItemsAsync<WikiAsset>();
                var wikiBook = App.AppStateManager.ActiveWikiBook;
                wikiBook.IsResourceDownloaded = false;
                await App.ManagerDb.SaveItemAsync(wikiBook);
                await AppService.RefreshWikiBookAsync(App.ManagerDb, App.ContentDb);
                await AppService.WikiRefreshAsync();

                // 后台压缩数据库：先合并 WAL 回主库，再 VACUUM 回收磁盘空间
                // （SQLite 的 DELETE 只标记空闲页，文件大小不变，必须 VACUUM 才归还空间）
                // 注意：VACUUM 会重建整个库文件，期间避免并发读写，故放后台线程执行
                await Task.Run(async () =>
                {
                    var conn = App.ContentDb.GetConnection();
                    await conn.ExecuteAsync("PRAGMA wal_checkpoint(TRUNCATE)");
                    await App.ContentDb.VacuumDatabaseAsync();
                });

            _log.Success(_loc.Get("DataService.Log.DeleteAssetsCompleted"));
            App.AppStateManager?.TriggerAlert(_loc.Get("Common.Notice"), _loc.Get("DataService.Log.DeleteAssetsCompleted"));
        }

        //检查是否有失败列表
        public bool HasFailedItems()
        {
            if (App.AppStateManager.HasActiveTasks)
            {
                return false;
            }
            ConfigurePublicFailedPaths(App.AppStateManager!.ActiveWikiBookId);
            return FileHelper.IsFileValid(_failedResListPath) || FileHelper.IsFileValid(_failedPageListPath);

        }

        //重试失败列表
        public async Task RetryFailedItemsAsync(CancellationToken cancellationToken = default)
        {
            if (!CanStartDownloadTask(AppTaskType.RetryFailed)) return;
            if (!await _downloadLock.WaitAsync(0)) return;
            try
            {
                bool includeResources = true;
                var wikiBook = App.AppStateManager.ActiveWikiBook;
                if (!wikiBook.IsResourceDownloaded) includeResources = false;
                InitializeSettings(cleanupTemporaryFiles: false);
                var task = await GetOrCreateTaskAsync(
                    wikiBook.Id,
                    AppTaskType.RetryFailed,
                    includeResources,
                    AppTaskPhase.DownloadingPages);
                await RunManagedTaskAsync(
                    task,
                    token => ExecuteRetryFailedAsync(task, includeResources, token),
                    cancellationToken);
            }
            finally
            {
                if (_activeDownloadTask is not null)
                    App.AppStateManager?.RemoveActiveTask(_activeDownloadTask.Id);
                _activeDownloadTask = null;
                _downloadLock.Release();
            }
        }

        private async Task ExecuteRetryFailedAsync(AppTask task, bool includeResources, CancellationToken token)
        {
            ConfigureRetryPaths(task.TaskDirectory);
            ConfigurePublicFailedPaths(task.WikiId!.Value);
            _activeDownloadTask = task;
            bool isNewRetry = task.CompletedPages == 0 && task.CompletedResources == 0 &&
                              task.TotalPages == 0 && task.TotalResources == 0;
            task.Status = AppTaskStatus.Running;
            task.IncludeResources = includeResources;
            if (isNewRetry)
            {
                task.Phase = AppTaskPhase.DownloadingPages;
                task.TotalPages = FileHelper.IsFileValid(_failedPageListPath) ? CountLines(_failedPageListPath) : 0;
                task.CompletedPages = 0;
                task.TotalResources = 0;
                task.CompletedResources = 0;
            }
            _totalPages = task.TotalPages;
            _completedPages = task.CompletedPages;
            _totalResources = task.TotalResources;
            _completedResources = task.CompletedResources;
            await SaveAppTaskAsync();

            if (task.Phase == AppTaskPhase.DownloadingPages && FileHelper.IsFileValid(_failedPageListPath))
            {
                _log.Info(_loc.Get("DataService.Log.RetryFailedPages"));
                await DownloadPagesBatchAsync(_failedPageListPath, _failedResListPath, $@"{_tempFailedPageListPath}", PageConcurrency, token);
                MergeAndDeduplicateResourceLists(_resListPath, _failedResListPath);
                ReplaceFailedList(_tempFailedPageListPath, _failedPageListPath);
            }

            if (task.Phase == AppTaskPhase.DownloadingPages && includeResources)
            {
                task.Phase = AppTaskPhase.DownloadingResources;
                if (task.TotalResources == 0)
                    task.TotalResources = FileHelper.IsFileValid(_failedResListPath) ? CountLines(_failedResListPath) : 0;
                _totalResources = task.TotalResources;
                _completedResources = task.CompletedResources;
                await SaveAppTaskAsync();
            }

            if (task.Phase == AppTaskPhase.DownloadingResources && FileHelper.IsFileValid(_failedResListPath) && includeResources)
            {
                _log.Info(_loc.Get("DataService.Log.RetryFailedAssets"));
                await DownloadResourcesBatchAsync(_failedResListPath, _tempFailedResListPath, _resConcurrency, true, token);
                ReplaceFailedList(_tempFailedResListPath, _failedResListPath);
            }
            else if (includeResources)
            {
                task.TotalResources = task.CompletedResources;
            }

            bool hasFailedItems = FileHelper.IsFileValid(_failedPageListPath) || FileHelper.IsFileValid(_failedResListPath);
            task.Status = AppTaskStatus.Completed;
            task.Phase = AppTaskPhase.PostProcessing;
            await SaveAppTaskAsync();
            await AppService.RefreshWikiBookAsync(App.ManagerDb, App.ContentDb);
            var retryMessageKey = hasFailedItems
                ? "DataService.Log.RetryCompletedWithFailures"
                : "DataService.Log.RetryCompleted";
            _log.Success(_loc.Get(retryMessageKey));
            App.AppStateManager?.TriggerAlert(_loc.Get("Common.Notice"), _loc.Get(retryMessageKey));
        }

        public async Task ClearFailedListAsync()
        {
            await _taskRunner.RunAsync(AppTaskType.ClearFailedList, _ =>
            {
                ClearFailedListCore();
                return Task.CompletedTask;
            });
        }

        private void ClearFailedListCore()
        {
            InitializeSettings(cleanupTemporaryFiles: false);
            ConfigurePublicFailedPaths(App.AppStateManager!.ActiveWikiBookId);
            if (File.Exists(_failedPageListPath))
            {
                File.Delete(_failedPageListPath);
                _log.Info(_loc.Get("DataService.Log.FailedPagesCleared"));
            }
            if (File.Exists(_failedResListPath))
            {
                File.Delete(_failedResListPath);
                _log.Info(_loc.Get("DataService.Log.FailedAssetsCleared"));
            }
            if (File.Exists(_tempFailedPageListPath)) File.Delete(_tempFailedPageListPath);
            if (File.Exists(_tempFailedResListPath)) File.Delete(_tempFailedResListPath);
            _log.Info(_loc.Get("DataService.Log.FailedListCleared"));
        }
        //删除文件夹
        public async Task DeleteDatabaseAsync(int wikiId)
            => await _taskRunner.RunAsync(
                AppTaskType.DeleteData,
                _ => DeleteDatabaseCoreAsync(wikiId),
                access: AppTaskAccess.Exclusive,
                wikiId: wikiId);

        private async Task DeleteDatabaseCoreAsync(int wikiId)
        {
            _log.Info(_loc.Get("DataService.Log.DeletingDatabase"));
            var wikiBook = await App.ManagerDb!.GetItemAsync<WikiBook>(wikiId);
            if (wikiBook is null)
                throw new InvalidOperationException($"WikiBook {wikiId} 不存在。");

            var downloadTasks = (await App.ManagerDb.GetItemsAsync<AppTask>())
                .Where(task => task.WikiId == wikiId)
                .ToList();
            var targetDataDirectory = Path.Combine(_storagePath.RootPath, wikiBook.DataFolder);
            var isActiveWiki = App.AppStateManager!.ActiveWikiBookId == wikiId;

            if (isActiveWiki)
                await App.ContentDb.CloseConnection();

            await Task.Run(() =>
            {
                foreach (var appTask in downloadTasks)
                {
                    if (!string.IsNullOrWhiteSpace(appTask.TaskDirectory) && Directory.Exists(appTask.TaskDirectory))
                        Directory.Delete(appTask.TaskDirectory, true);
                }

                if (Directory.Exists(targetDataDirectory))
                    Directory.Delete(targetDataDirectory, true);
            });

            foreach (var appTask in downloadTasks)
                await App.ManagerDb.DeleteItemAsync<AppTask>(appTask.Id);

            if (App.AppStateManager.CurrentDownloadTask?.WikiId == wikiId)
                App.AppStateManager.CurrentDownloadTask = null;

            if (wikiBook.IsCustom)
            {
                // 自定义 Wiki 仅删除已下载数据库并重置统计状态，保留站点配置卡片
                wikiBook.IsPageDownloaded = false;
                wikiBook.IsResourceDownloaded = false;
                wikiBook.PageCount = 0;
                wikiBook.ResourceCount = 0;
                wikiBook.RedirectCount = 0;
                wikiBook.DataSize = 0;
                wikiBook.UpdateTime = default;
                await App.ManagerDb.SaveItemAsync(wikiBook);

                if (isActiveWiki)
                {
                    App.AppStateManager.ActiveWikiBook = wikiBook;
                    await App.ContentDb.ReconnectAsync();
                    await App.ContentDb.Init(true, wikiBook);
                    App.AppStateManager.ResetWikiNavigation();
                    await AppService.WikiRefreshAsync();
                }
            }
            else
            {
                await App.ManagerDb.DeleteItemAsync<WikiBook>(wikiId);

                if (isActiveWiki)
                {
                    await App.ManagerDb.Init(true);
                    await App.ContentDb.ReconnectAsync();
                    await App.ContentDb.Init(true, App.AppStateManager.ActiveWikiBook);
                    App.AppStateManager.ResetWikiNavigation();
                    await AppService.WikiRefreshAsync();
                }
            }

            _log.Success(_loc.Get("DataService.Log.DatabaseDeleted"));
            App.AppStateManager?.TriggerAlert(_loc.Get("Common.Notice"), _loc.Get("DataService.Log.DatabaseDeleted"));
        }

        /// <summary>
        /// 彻底移除一个用户自定义 Wiki（删除其全部任务、本地数据目录与 ManagerDb 中的配置记录）。
        /// 若当前正浏览该 Wiki，会自动切回首个内置 Wiki。
        /// </summary>
        public async Task RemoveCustomWikiAsync(int wikiId)
            => await _taskRunner.RunAsync(
                AppTaskType.DeleteData,
                _ => RemoveCustomWikiCoreAsync(wikiId),
                access: AppTaskAccess.Exclusive,
                wikiId: wikiId);

        private async Task RemoveCustomWikiCoreAsync(int wikiId)
        {
            var wikiBook = await App.ManagerDb!.GetItemAsync<WikiBook>(wikiId);
            if (wikiBook is null)
                throw new InvalidOperationException($"WikiBook {wikiId} 不存在。");
            if (!wikiBook.IsCustom)
                throw new InvalidOperationException("内置 Wiki 不支持移除，请使用删除数据库功能。");

            var downloadTasks = (await App.ManagerDb.GetItemsAsync<AppTask>())
                .Where(task => task.WikiId == wikiId)
                .ToList();
            var targetDataDirectory = Path.Combine(_storagePath.RootPath, wikiBook.DataFolder);
            var wikiTaskRecordsDirectory = WikiTaskRecordsDir(wikiId);
            var isActiveWiki = App.AppStateManager!.ActiveWikiBookId == wikiId;

            if (isActiveWiki)
                await App.ContentDb!.CloseConnection();

            await Task.Run(() =>
            {
                foreach (var appTask in downloadTasks)
                {
                    if (!string.IsNullOrWhiteSpace(appTask.TaskDirectory) && Directory.Exists(appTask.TaskDirectory))
                        Directory.Delete(appTask.TaskDirectory, true);
                }

                if (Directory.Exists(wikiTaskRecordsDirectory))
                    Directory.Delete(wikiTaskRecordsDirectory, true);

                if (Directory.Exists(targetDataDirectory))
                    Directory.Delete(targetDataDirectory, true);
            });

            foreach (var appTask in downloadTasks)
                await App.ManagerDb.DeleteItemAsync<AppTask>(appTask.Id);

            if (App.AppStateManager.CurrentDownloadTask?.WikiId == wikiId)
                App.AppStateManager.CurrentDownloadTask = null;

            await App.ManagerDb.DeleteItemAsync<WikiBook>(wikiId);

            if (isActiveWiki)
            {
                var remaining = await App.ManagerDb.GetItemsAsync<WikiBook>();
                var fallback = remaining.FirstOrDefault(b => !b.IsCustom) ?? remaining.FirstOrDefault();
                if (fallback is not null)
                {
                    await AppService.SwitchWikiBookAsync(fallback.Id);
                }
            }

            _log.Success($"已移除自定义 Wiki：{wikiBook.Title}");
        }
        public void DeleteDataDirectory()
        {
            if (Directory.Exists(_currentDataDir))
                Directory.Delete(_currentDataDir, true);
        }

        /// <summary>
        /// 判断站点是否需要走 HTML 网页抓取模式（显式配置为 Html 模式，或灰机 Wiki 启用了 api.php 门禁）。
        /// </summary>
        public static bool UsesHtmlScraping(WikiBook? wiki) =>
            wiki is not null &&
            (wiki.EffectiveFetchMode == WikiFetchMode.Html ||
             (!string.IsNullOrEmpty(wiki.BaseUrl) && wiki.BaseUrl.Contains("huijiwiki.com", StringComparison.OrdinalIgnoreCase)) ||
             (!string.IsNullOrEmpty(wiki.ApiBaseUrl) && wiki.ApiBaseUrl.Contains("huijiwiki.com", StringComparison.OrdinalIgnoreCase)));

        private bool ShouldUseHtmlScraping() =>
            _fetchMode == WikiFetchMode.Html ||
            (!string.IsNullOrEmpty(_baseUrl) && _baseUrl.Contains("huijiwiki.com", StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(_baseApiUrl) && _baseApiUrl.Contains("huijiwiki.com", StringComparison.OrdinalIgnoreCase));

        // ================= 核心功能 1: 获取页面清单 =================
        private async Task<int> FetchWikiPagesListAsync(CancellationToken cancellationToken = default)
        {
            if (ShouldUseHtmlScraping())
                return await FetchWikiPagesListViaHtmlAsync(cancellationToken);

            _log.Info(_loc.Get("DataService.Log.FetchingPageList"));
            await UpdateListProgressAsync(0.5, 0);
            var writer = new BatchLineWriter(_pageListPath, 200);
            int pagesCount = 0;
            bool firstBatch = true;

            // 将所有需要爬取的命名空间放入队列：主命名空间 + 额外命名空间
            var namespaceQueue = new Queue<int>();
            namespaceQueue.Enqueue(_mainNamespace);
            foreach (var ns in _additionalNamespaces)
                namespaceQueue.Enqueue(ns);

            while (namespaceQueue.Count > 0)
            {
                int currentNs = namespaceQueue.Dequeue();
                string? gapContinue = null;
                int retryCount = 0;
                string currentBaseUrl = $"{_baseApiUrl}?action=query&format=json&prop=info&inprop=url&generator=allpages&gapnamespace={currentNs}&gapfilterredir=nonredirects&gaplimit=max";

                while (true)
                {
                    string currentUrl = currentBaseUrl + (string.IsNullOrEmpty(gapContinue) ? "" : $"&gapcontinue={Uri.EscapeDataString(gapContinue)}");
                    _log.Info(_loc.Get("DataService.Log.PagesFetched", pagesCount));

                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string jsonResponse = await NetworkService.GetStringAsync(currentUrl, useTls: App.AppStateManager?.ActiveWikiBook?.UseTls == true, cancellationToken: cancellationToken);
                        retryCount = 0;

                        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                        var rawData = JsonSerializer.Deserialize(jsonResponse, AppJsonContext.Custom.RawResponse);

                        if (rawData?.Query?.Pages != null)
                        {
                            int batchCount = 0;
                            foreach (var page in rawData.Query.Pages.Values)
                            {
                                writer.Add($"{page.Title}|{page.Touched}");
                                pagesCount++;
                                batchCount++;
                            }

                            if (firstBatch)
                            {
                                firstBatch = false;
                                _log.Info(_loc.Get("DataService.Log.FirstBatchSize", batchCount));
                            }

                            await UpdateListProgressAsync(
                                0.5 + 0.49 * (1 - 1d / (pagesCount + 1)),
                                pagesCount);
                        }

                        if (string.IsNullOrEmpty(rawData?.Continue?.GapContinue))
                            break;

                        gapContinue = rawData?.Continue?.GapContinue;
                    }
                    catch (Exception e) when (!cancellationToken.IsCancellationRequested &&
                                               (e is HttpRequestException or TaskCanceledException))
                    {
                        if (++retryCount > _maxRetryAttempts) throw;
                        _log.Error(
                            _loc.Get("DataService.Log.RequestFailedRetrying", retryCount, _maxRetryAttempts),
                            e);
                        await Task.Delay(1000, cancellationToken);
                    }
                }
            }

            writer.Flush();
            await UpdateListProgressAsync(1, pagesCount);
            _log.Success(_loc.Get("DataService.Log.FetchCompleted", pagesCount));

            return pagesCount;
        }

        /// <summary>
        /// 通过抓取 MediaWiki 的 <c>Special:AllPages</c> HTML 页面翻页获取页面清单（不依赖 api.php）。
        /// </summary>
        private async Task<int> FetchWikiPagesListViaHtmlAsync(CancellationToken cancellationToken = default)
        {
            _log.Info(_loc.Get("DataService.Log.FetchingPageList"));
            await UpdateListProgressAsync(0.5, 0);
            int pagesCount = 0;
            bool firstBatch = true;
            bool useTls = App.AppStateManager?.ActiveWikiBook?.UseTls == true;
            string listTimestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            var seenTitles = new HashSet<string>(StringComparer.Ordinal);
            var collectedTitles = new List<string>();

            var namespaceQueue = new Queue<int>();
            namespaceQueue.Enqueue(_mainNamespace);
            foreach (var ns in _additionalNamespaces)
                namespaceQueue.Enqueue(ns);

            while (namespaceQueue.Count > 0)
            {
                int currentNs = namespaceQueue.Dequeue();
                string? currentUrl = $"{_baseUrl.TrimEnd('/')}/wiki/Special:AllPages?namespace={currentNs}&hideredirects=1";
                var visitedUrls = new HashSet<string>(StringComparer.Ordinal);
                int retryCount = 0;

                while (!string.IsNullOrEmpty(currentUrl))
                {
                    if (!visitedUrls.Add(currentUrl))
                        break;

                    _log.Info(_loc.Get("DataService.Log.PagesFetched", pagesCount));

                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string html = await NetworkService.GetStringAsync(currentUrl, useTls: useTls, cancellationToken: cancellationToken);
                        retryCount = 0;

                        var (titles, nextRelativeUrl) = await Task.Run(() =>
                        {
                            var doc = new HtmlDocument();
                            doc.LoadHtml(html);

                            var extracted = new List<string>();
                            var linkNodes = doc.DocumentNode.SelectNodes("//div[@class='mw-allpages-body']//li/a");
                            if (linkNodes is not null)
                            {
                                foreach (var a in linkNodes)
                                {
                                    var title = HtmlEntity.DeEntitize(a.GetAttributeValue("title", a.InnerText)).Trim();
                                    if (!string.IsNullOrEmpty(title))
                                        extracted.Add(title);
                                }
                            }

                            string? nextHref = null;
                            var navLinks = doc.DocumentNode.SelectNodes("//div[@class='mw-allpages-nav']//a");
                            if (navLinks is not null)
                            {
                                foreach (var nav in navLinks)
                                {
                                    var text = HtmlEntity.DeEntitize(nav.InnerText);
                                    if (text.Contains("下一页", StringComparison.Ordinal) ||
                                        text.Contains("Next page", StringComparison.OrdinalIgnoreCase))
                                    {
                                        var href = HtmlEntity.DeEntitize(nav.GetAttributeValue("href", string.Empty));
                                        if (!string.IsNullOrEmpty(href))
                                        {
                                            nextHref = href;
                                            break;
                                        }
                                    }
                                }
                            }

                            return (extracted, nextHref);
                        }, cancellationToken);

                        int batchCount = 0;
                        foreach (var title in titles)
                        {
                            if (seenTitles.Add(title))
                            {
                                collectedTitles.Add(title);
                                pagesCount++;
                                batchCount++;
                            }
                        }

                        if (firstBatch && batchCount > 0)
                        {
                            firstBatch = false;
                            _log.Info(_loc.Get("DataService.Log.FirstBatchSize", batchCount));
                        }

                        await UpdateListProgressAsync(
                            0.5 + 0.49 * (1 - 1d / (pagesCount + 1)),
                            pagesCount);

                        if (string.IsNullOrEmpty(nextRelativeUrl))
                        {
                            currentUrl = null;
                        }
                        else
                        {
                            currentUrl = nextRelativeUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                                ? nextRelativeUrl
                                : _baseUrl.TrimEnd('/') + (nextRelativeUrl.StartsWith('/') ? nextRelativeUrl : "/" + nextRelativeUrl);
                            await Task.Delay(300, cancellationToken);
                        }
                    }
                    catch (Exception e) when (!cancellationToken.IsCancellationRequested &&
                                               (e is HttpRequestException or TaskCanceledException))
                    {
                        visitedUrls.Remove(currentUrl);
                        if (++retryCount > _maxRetryAttempts) throw;
                        _log.Error(
                            _loc.Get("DataService.Log.RequestFailedRetrying", retryCount, _maxRetryAttempts),
                            e);
                        await Task.Delay(1000, cancellationToken);
                    }
                }
            }

            // 打乱下载顺序，避免按字典序逐页遍历暴露明显的顺序爬取特征（写入磁盘后断点续传行号仍保持一致）
            Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(collectedTitles));
            using (var writer = new BatchLineWriter(_pageListPath, 200))
            {
                foreach (var title in collectedTitles)
                    writer.Add($"{title}|{listTimestamp}");
                writer.Flush();
            }

            await UpdateListProgressAsync(1, pagesCount);
            _log.Success(_loc.Get("DataService.Log.FetchCompleted", pagesCount));

            return pagesCount;
        }

        private async Task FetchWikiRedirectsListAsync(CancellationToken cancellationToken = default)
        {
            // 自定义 Wiki（或未配置 HTML 重定向页的 API 站点）优先使用 MediaWiki 标准 API 拉取重定向，
            // 跨语言通用，不依赖各语言 Special:ListRedirects 的 URL 写法与 HTML 结构。
            if (!ShouldUseHtmlScraping() && (_isCustomWiki || string.IsNullOrWhiteSpace(_redirectStartUrl)))
            {
                await FetchWikiRedirectsViaApiAsync(cancellationToken);
                return;
            }

            string nextUrl = _redirectStartUrl;
            int pageCount = 1;
            int totalRedirects = 0;
            await UpdateListProgressAsync(0, 0);
            _log.Info(_loc.Get("DataService.Log.FetchingRedirects"));
            while (!string.IsNullOrEmpty(nextUrl))
            {
                int retry = 0;
                while (true)
                {
                    try
                    {
                        string fullUrl = _baseUrl + nextUrl;
                        cancellationToken.ThrowIfCancellationRequested();
                        string html = await NetworkService.GetStringAsync(fullUrl, useTls: App.AppStateManager?.ActiveWikiBook?.UseTls == true, cancellationToken: cancellationToken);
                        var doc = new HtmlDocument();
                        doc.LoadHtml(html);
                        var listItems = doc.DocumentNode.SelectNodes("//div[@class='mw-spcontent']//ol/li");

                        if (listItems == null)
                        {
                            _log.Error(_loc.Get("DataService.Log.NoDataOnPage"));
                            break;
                        }

                        var wikiRedirects = new List<WikiRedirect>();
                        foreach (var li in listItems)
                        {
                            var links = li.SelectNodes(".//a");

                            if (links != null && links.Count >= 2)
                            {
                                string fromTitle = HtmlEntity.DeEntitize(links[0].InnerText);
                                string toTitle = HtmlEntity.DeEntitize(links.Last().InnerText);
                                var wikiRedirect = new WikiRedirect { FromName = fromTitle, ToTarget = toTitle };
                                wikiRedirects.Add(wikiRedirect);
                                totalRedirects++;
                            }
                        }
                        await App.ContentDb.SaveItemsAsync(wikiRedirects);
                        await UpdateListProgressAsync(
                            0.49 * (1 - 1d / (pageCount + 1)),
                            totalRedirects);
                        _log.Info(_loc.Get("DataService.Log.PageParsed", pageCount));
                        var nextLinkNode = doc.DocumentNode.SelectSingleNode("//a[@class='mw-nextlink']");

                        if (nextLinkNode != null)
                        {
                            nextUrl = HtmlEntity.DeEntitize(nextLinkNode.GetAttributeValue("href", ""));
                            pageCount++;
                            await Task.Delay(500, cancellationToken);
                        }
                        else
                        {
                            await UpdateListProgressAsync(0.5, totalRedirects);
                            _log.Success(_loc.Get("DataService.Log.RedirectsFetched", totalRedirects));
                            nextUrl = null;
                            break;
                        }

                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (++retry > _maxRetryAttempts)
                        {
                            _log.Error(_loc.Get("DataService.Log.RedirectsFetchFailed", _maxRetryAttempts, ex.Message));
                            nextUrl = null;
                            throw;
                        }
                        _log.Error(_loc.Get("DataService.Log.RedirectsFetchError", retry, _maxRetryAttempts));
                        await Task.Delay(1000, cancellationToken);
                    }
                }

            }
        }

        private async Task FetchWikiRedirectsViaApiAsync(CancellationToken cancellationToken = default)
        {
            int pageCount = 1;
            int totalRedirects = 0;
            bool useTls = App.AppStateManager?.ActiveWikiBook?.UseTls == true;

            await UpdateListProgressAsync(0, 0);
            _log.Info(_loc.Get("DataService.Log.FetchingRedirects"));

            var namespaceQueue = new Queue<int>();
            namespaceQueue.Enqueue(_mainNamespace);
            foreach (var ns in _additionalNamespaces)
                namespaceQueue.Enqueue(ns);

            while (namespaceQueue.Count > 0)
            {
                int currentNs = namespaceQueue.Dequeue();
                string? gapContinue = null;
                int retry = 0;
                string baseQueryUrl =
                    $"{_baseApiUrl}?action=query&format=json&generator=allpages&gapnamespace={currentNs}&gapfilterredir=redirects&gaplimit=max&redirects=1";

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string requestUrl = string.IsNullOrEmpty(gapContinue)
                        ? baseQueryUrl
                        : $"{baseQueryUrl}&gapcontinue={Uri.EscapeDataString(gapContinue)}";

                    try
                    {
                        string json = await NetworkService.GetStringAsync(requestUrl, useTls: useTls, cancellationToken: cancellationToken);
                        using var doc = JsonDocument.Parse(json);

                        var batch = new List<WikiRedirect>();
                        if (doc.RootElement.TryGetProperty("query", out var queryEl) &&
                            queryEl.TryGetProperty("redirects", out var redirectsEl) &&
                            redirectsEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in redirectsEl.EnumerateArray())
                            {
                                string? fromTitle = item.TryGetProperty("from", out var fromEl) ? fromEl.GetString() : null;
                                string? toTitle = item.TryGetProperty("to", out var toEl) ? toEl.GetString() : null;
                                string? toFragment = item.TryGetProperty("tofragment", out var fragEl) ? fragEl.GetString() : null;

                                if (string.IsNullOrWhiteSpace(fromTitle) || string.IsNullOrWhiteSpace(toTitle))
                                    continue;

                                string target = string.IsNullOrWhiteSpace(toFragment) ? toTitle : $"{toTitle}#{toFragment}";
                                batch.Add(new WikiRedirect { FromName = fromTitle, ToTarget = target });
                                totalRedirects++;
                            }
                        }

                        if (batch.Count > 0)
                            await App.ContentDb!.SaveItemsAsync(batch);

                        await UpdateListProgressAsync(
                            0.49 * (1 - 1d / (pageCount + 1)),
                            totalRedirects);
                        _log.Info(_loc.Get("DataService.Log.PageParsed", pageCount));

                        retry = 0;
                        if (doc.RootElement.TryGetProperty("continue", out var continueEl) &&
                            continueEl.TryGetProperty("gapcontinue", out var nextContinueEl))
                        {
                            gapContinue = nextContinueEl.GetString();
                            pageCount++;
                            await Task.Delay(300, cancellationToken);
                        }
                        else
                        {
                            break;
                        }
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (++retry > _maxRetryAttempts)
                        {
                            _log.Error(_loc.Get("DataService.Log.RedirectsFetchFailed", _maxRetryAttempts, ex.Message));
                            throw;
                        }
                        _log.Error(_loc.Get("DataService.Log.RedirectsFetchError", retry, _maxRetryAttempts));
                        await Task.Delay(1000, cancellationToken);
                    }
                }
            }

            await UpdateListProgressAsync(0.5, totalRedirects);
            _log.Success(_loc.Get("DataService.Log.RedirectsFetched", totalRedirects));
        }

        private async Task UpdateListProgressAsync(double progress, int itemsFetched)
        {
            if (_activeDownloadTask is null)
                return;

            _activeDownloadTask.ListItemsFetched = itemsFetched;
            await SaveAppTaskAsync();
        }

        // ================= 业务入口: 下载页面 =================
        private async Task DownloadPagesBatchAsync(string pageListPath, string resListPath, string failedPageListPath, int maxConcurrency, CancellationToken cancellationToken = default)
        {
            using var writer = new BatchLineWriter(resListPath, 200);
            using var failedWriter = new BatchLineWriter(failedPageListPath, 200);
            int totalCount = 0;
            if (File.Exists(pageListPath))
            {
                totalCount = File.ReadLines(pageListPath).Count();
            }
            _log.Info(_loc.Get("DataService.Log.DownloadPagesStart", totalCount));
            using var provider = new BatchLineProvider(
                pageListPath,
                startLine: _activeDownloadTask?.ResumePageLine ?? _completedPages,
                initialCompletedCount: _activeDownloadTask?.ResumePageLine ?? _completedPages);
            async Task MarkPageCompletedAsync()
            {
                if (_activeDownloadTask != null)
                {
                    _activeDownloadTask.CompletedPages = _completedPages = provider.CompletedItemCount;
                    _activeDownloadTask.ResumePageLine = provider.CompletedLineCount;
                    await SaveAppTaskAsync();
                }
            }
            // 定义如何处理单行数据


            // 预先把本地已有页面的修改时间与修订号载入内存字典，跳过判定变为 O(1)，不再逐页查库读正文
            var localPageMeta = await App.ContentDb!.GetPageMetadataMapAsync();

            var rateLimiter = new AdaptiveRateLimiter(_pageRateLimitPerMinute);
            _activePageRateLimiter = rateLimiter;
            if (_pageRateLimitPerMinute > 0)
            {
                _log.Info(_loc.Get("DataService.Log.PageRateLimit", _pageRateLimitPerMinute));
            }

            var scheduler = new BatchTaskScheduler<BatchLineItem>(_maxRetryAttempts);
            async Task ProcessPageLine(int workerId, BatchLineItem item, CancellationToken token)
            {
                string line = item.Line;
                bool processed = false;
                var parts = line.Split('|');
                if (parts.Length < 2)
                {
                    item.Complete();
                    await MarkPageCompletedAsync();
                    return;
                }
                var page = new PageInfo { Title = parts[0], LastModified = DateTime.Parse(parts[1]) };
                bool downloaded = false;
                try
                {
                    downloaded = await DownloadAndSavePageToDbAsync(page, writer, localPageMeta, rateLimiter, token);
                    item.Complete();
                    processed = true;
                }
                finally
                {
                    if (processed)
                    {
                        await MarkPageCompletedAsync();
                        _log.Info(_loc.Get(
                            downloaded ? "DataService.Log.PageCompleted" : "DataService.Log.PageSkipped",
                            workerId,
                            provider.CompletedItemCount,
                            totalCount,
                            page.Title));
                    }
                }


            }

            try
            {
                await scheduler.RunAsync(
                    provider.GetNextItemAsync,
                    ProcessPageLine,
                    async (_, item, ex, token) =>
                    {
                        failedWriter.Add(item.Line);
                        item.Complete();
                        await MarkPageCompletedAsync();
                    },
                    maxConcurrency,
                    onRetry: CheckNetworkBeforeRetryAsync,
                    onNotFound: async (workerId, item, ex) =>
                    {
                        _log.Info(_loc.Get("DataService.Log.ResourceNotFound", workerId, item.Line));
                        item.Complete();
                        await MarkPageCompletedAsync();
                    },
                    rateLimiter: rateLimiter,
                    onRateLimited: report =>
                    {
                        _log.Info($"触发站点 429 限流：全局冷却 {Math.Ceiling(report.CooldownDuration.TotalSeconds):0} 秒，当前速率已自动下调至 {report.CurrentRpm} 页/分钟");
                    },
                    cancellationToken: cancellationToken);
            }
            finally
            {
                _activePageRateLimiter = null;
            }
            failedWriter.Flush();
            File.Delete(pageListPath);

            // 爬取完成后，清洗一下数据
            if (File.Exists(resListPath))
            {
                string tempFile = Path.Combine(_currentDataDir, $"temp_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                FileHelper.RemoveDuplicatesOptimized(resListPath, tempFile);

                // 替换原文件
                File.Delete(resListPath);
                File.Move(tempFile, resListPath, true);
            }
            _log.Info(_loc.Get("DataService.Log.AllPagesCompleted"));

        }

        // ================= 业务入口: 下载资源 =================
        private async Task DownloadResourcesBatchAsync(string resListPath, string failedResListPath, int maxConcurrency, bool deleteFile = false, CancellationToken cancellationToken = default)
        {
            int totalCount = 0;
            if (File.Exists(resListPath))
            {
                totalCount = File.ReadLines(resListPath).Count();
            }
            _log.Info(_loc.Get("DataService.Log.DownloadAssetsStart", totalCount));
            var inputListPath = deleteFile ? resListPath : _tempResListPath;
            if (!deleteFile && !File.Exists(inputListPath))
                File.Copy(resListPath, inputListPath, true);
            using var provider = new BatchLineProvider(
                inputListPath,
                startLine: _activeDownloadTask?.ResumeResourceLine ?? _completedResources,
                initialCompletedCount: _activeDownloadTask?.CompletedResources ?? _completedResources,
                completedLines: _activeDownloadTask?.CompletedResourceLines);
            async Task MarkResourceCompletedAsync()
            {
                if (_activeDownloadTask != null)
                {
                    await _resourceProgressLock.WaitAsync();
                    try
                    {
                        _activeDownloadTask.CompletedResources = _completedResources = provider.CompletedItemCount;
                        _activeDownloadTask.ResumeResourceLine = provider.CompletedLineCount;
                        _activeDownloadTask.CompletedResourceLines = provider.GetCompletedLineNumbers().ToHashSet();
                        await SaveAppTaskAsync();
                    }
                    finally
                    {
                        _resourceProgressLock.Release();
                    }
                }
            }
            using var failedWriter = new BatchLineWriter(failedResListPath, 200);
            var scheduler = new BatchTaskScheduler<BatchLineItem>(_maxRetryAttempts);
            async Task ProcessResLine(int workerId, BatchLineItem item, CancellationToken token)
            {
                string url = item.Line;
                bool changeData = false;
                bool processed = false;
                string fileName = DataService.GetFileNameFromUrl(url);
                var resumeState = item.DownloadState ??= new DownloadResumeState();
                try
                {
                    changeData = await DownloadAndSaveResourceAsync(url, fileName, resumeState, token);
                    item.DownloadState = null;
                    item.Complete();
                    processed = true;
                }
                finally
                {
                    if (processed)
                    {
                        await MarkResourceCompletedAsync();
                        _log.Info(_loc.Get(
                            changeData
                                ? "DataService.Log.AssetCompleted"
                                : "DataService.Log.AssetSkipped",
                            workerId,
                            provider.CompletedItemCount,
                            totalCount,
                            fileName));
                    }
                }

            }
            if (!deleteFile)
            {
                await scheduler.RunAsync(
                    provider.GetNextItemAsync,
                    ProcessResLine,
                    async (_, item, ex, token) =>
                    {
                        failedWriter.Add(item.Line);
                        item.Complete();
                        await MarkResourceCompletedAsync();
                    },
                    maxConcurrency,
                    onRetry: CheckNetworkBeforeRetryAsync,
                    onNotFound: async (workerId, item, ex) =>
                {
                    _log.Info(_loc.Get("DataService.Log.ResourceNotFound", workerId, item.Line));
                    item.Complete();
                        await MarkResourceCompletedAsync();
                },
                    cancellationToken: cancellationToken);
            }
            else
            {
                await scheduler.RunAsync(
                    provider.GetNextItemAsync,
                    ProcessResLine,
                    async (_, item, ex, token) =>
                    {
                        failedWriter.Add(item.Line);
                        item.Complete();
                        await MarkResourceCompletedAsync();
                    },
                    maxConcurrency,
                    onRetry: CheckNetworkBeforeRetryAsync,
                    onNotFound: async (workerId, item, ex) =>
                {
                    _log.Info(_loc.Get("DataService.Log.ResourceNotFound", workerId, item.Line));
                    item.Complete();
                        await MarkResourceCompletedAsync();
                },
                    cancellationToken: cancellationToken);
            }

            failedWriter.Flush();
            File.Delete(inputListPath);

            _log.Info(_loc.Get("DataService.Log.AssetsDownloadCompleted"));
        }


        // ================= 具体的处理逻辑 =================

        private static readonly Regex WgRevisionIdRegex =
            new("\"wgRevisionId\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);

        private static long ExtractRevisionId(string pageHtml)
        {
            var match = WgRevisionIdRegex.Match(pageHtml);
            return match.Success && long.TryParse(match.Groups[1].Value, out var revId) ? revId : 0;
        }

        private async Task<bool> DownloadAndSavePageToDbAsync(
            PageInfo pageInfo,
            BatchLineWriter writer,
            IReadOnlyDictionary<string, (DateTime LastModified, long RevisionId)>? localPageMeta = null,
            AdaptiveRateLimiter? rateLimiter = null,
            CancellationToken cancellationToken = default)
        {
            // 如果本地已存在该页面且最后修改时间一致，则跳过下载（优先走预载的内存字典）
            DateTime? existingLastModified = null;
            long existingRevisionId = 0;
            if (localPageMeta != null)
            {
                if (localPageMeta.TryGetValue(pageInfo.Title, out var existingMeta))
                {
                    existingLastModified = existingMeta.LastModified;
                    existingRevisionId = existingMeta.RevisionId;
                    if (existingMeta.LastModified == pageInfo.LastModified)
                        return false;
                }
            }
            else if (await App.ContentDb.ItemExistsAsync<WikiPage>(pageInfo.Title))
            {
                var existingPage = await App.ContentDb.GetItemAsync<WikiPage>(pageInfo.Title);
                existingLastModified = existingPage.LastModified;
                existingRevisionId = existingPage.RevisionId;
                if (existingPage.LastModified == pageInfo.LastModified)
                {
                    return false;
                }
            }

            // ★ 标题必须转义：Wiki 标题里带 & 的（例如 Thorium 的 "Song of Ice & Fire"）不转义会把查询串切断——
            //   服务端只收到 page=Song of Ice，返回 missingtitle、响应里没有 <text> 节点，这页就永远下不下来。
            bool useTls = App.AppStateManager?.ActiveWikiBook?.UseTls == true;

            if (ShouldUseHtmlScraping())
            {
                if (rateLimiter is not null)
                    await rateLimiter.WaitAsync(cancellationToken);

                var webUrl = BuildWikiPageUrl(pageInfo.Title);
                var response = await NetworkService.GetBytesResponseAsync(
                    webUrl,
                    useTls: useTls,
                    ifModifiedSince: existingLastModified,
                    cancellationToken: cancellationToken);
                rateLimiter?.ReportSuccess();

                // 未修改（304）：跳过正文解析、图片提取与写库，连带避免未改动页面的图片进入更新列表
                if (response.StatusCode == HttpStatusCode.NotModified)
                    return false;

                var pageHtml = Encoding.UTF8.GetString(response.Data);
                long remoteRevisionId = ExtractRevisionId(pageHtml);

                // 服务端缓存过期导致回了 200，但词条修订号 wgRevisionId 没变：
                // 跳过 DOM 解析、图片提取、正文写库与搜索索引重建，仅轻量刷新 LastModified
                if (remoteRevisionId > 0 && existingRevisionId == remoteRevisionId)
                {
                    if (response.LastModified is { } newLm && newLm != existingLastModified)
                        await App.ContentDb.UpdatePageLastModifiedAsync(pageInfo.Title, newLm);
                    return false;
                }

                var htmlParsed = await Task.Run<(string? CleanHtml, string? PlainText)>(() =>
                {
                    var contentHtml = ExtractMainContentHtml(pageHtml);
                    if (string.IsNullOrEmpty(contentHtml))
                        return (null, null);

                    var (cleanHtml, plainText) = ParseCleanPageHtml(contentHtml, writer);
                    return (cleanHtml, plainText);
                }, cancellationToken);

                if (htmlParsed.CleanHtml is null)
                {
                    throw new HttpRequestException(
                        $"页面不存在或未找到正文节点：{pageInfo.Title}",
                        null,
                        HttpStatusCode.NotFound);
                }

                var htmlWikiPage = new WikiPage
                {
                    Title = pageInfo.Title,
                    Content = htmlParsed.CleanHtml,
                    LastModified = response.LastModified ?? pageInfo.LastModified,
                    RevisionId = remoteRevisionId
                };
                await App.ContentDb.SavePageAndSearchIndexAsync(htmlWikiPage, htmlParsed.PlainText);
                AppService.InvalidatePageCache(pageInfo.Title);
                return true;
            }

            if (rateLimiter is not null)
                await rateLimiter.WaitAsync(cancellationToken);

            var pageUrl = _baseApiUrl + $"?action=parse&page={Uri.EscapeDataString(pageInfo.Title)}&prop=text&format=xml";

            string xml = await NetworkService.GetStringAsync(pageUrl, useTls: useTls, cancellationToken: cancellationToken);
            rateLimiter?.ReportSuccess();

            // ★ 解析与清洗全是同步的 CPU 活：XDocument.Parse 要把整页 XML 读成树，
            //   HtmlAgilityPack 的 LoadHtml + 四条 XPath + OuterHtml 又是几遍全树遍历。
            //   这些代码跑在调用方所在的线程上 —— 下载是从 UI 线程发起的，于是每处理一页
            //   就卡一次界面。整段丢进线程池，只把结果（清洗后的 HTML、搜索索引文本）拿回来。
            //   writer（BatchLineWriter）的 Add 内部有锁，跨线程写没问题。
            var parsed = await Task.Run<(string? Error, string? CleanHtml, string? PlainText, string? RawHtml, bool NeedsWebFallback)>(() =>
            {
                var xmldoc = XDocument.Parse(xml);

                // 直接取 <text> 节点内容
                var html = xmldoc.Descendants("text").FirstOrDefault()?.Value;

                if (string.IsNullOrEmpty(html))
                {
                    // API 没给 <text>：这个词条在 wiki 上不存在（旧标题 / 已删除 / 已改名），或者 API 本身报错。
                    // 以前这里把 null 直接丢给 LoadHtml → ArgumentNullException：重试 5 次全白跑，还会永久留在失败列表里。
                    // 现在借用调度器已有的"404 = 不存在"通道（见 BatchTaskScheduler 的 onNotFound）：只记一条日志、不再重试。
                    var errorCode = xmldoc.Descendants("error").FirstOrDefault()?.Attribute("code")?.Value;
                    return (errorCode ?? "missing <text>", null, null, null, false);
                }

                if (html.Contains("Node-count limit exceeded", StringComparison.Ordinal))
                {
                    return (null, null, null, html, true);
                }

                var (cleanHtml, plainText) = ParseCleanPageHtml(html, writer);
                return (null, cleanHtml, plainText, null, false);
            }, cancellationToken);

            // 仅当 action=parse 触发 MediaWiki 预处理器节点上限时，回退抓取网页端缓存正文
            if (parsed.NeedsWebFallback)
            {
                string? fallbackHtml = null;
                try
                {
                    var webUrl = BuildWikiPageUrl(pageInfo.Title);
                    var pageHtml = await NetworkService.GetStringAsync(webUrl, useTls: useTls, cancellationToken: cancellationToken);
                    fallbackHtml = await Task.Run(() =>
                    {
                        var pageDoc = new HtmlDocument();
                        pageDoc.LoadHtml(pageHtml);
                        var parserNode = pageDoc.DocumentNode.SelectSingleNode(
                            "//div[@id='mw-content-text']//div[contains(concat(' ', @class, ' '), ' mw-parser-output ')]")
                            ?? pageDoc.DocumentNode.SelectSingleNode("//div[contains(concat(' ', @class, ' '), ' mw-parser-output ')]");
                        if (parserNode is null)
                            return null;

                        var outer = parserNode.OuterHtml;
                        return outer.Contains("Node-count limit exceeded", StringComparison.Ordinal) ? null : outer;
                    }, cancellationToken);
                }
                catch
                {
                    // 网页端回退失败（如被网关拦截）时沿用原 API 结果，避免整页下载失败
                }

                var finalHtml = fallbackHtml ?? parsed.RawHtml!;
                parsed = await Task.Run(() =>
                {
                    var (cleanHtml, plainText) = ParseCleanPageHtml(finalHtml, writer);
                    return ((string?)null, cleanHtml, plainText, (string?)null, false);
                }, cancellationToken);
            }

            if (parsed.CleanHtml is null)
            {
                throw new HttpRequestException(
                    $"页面不存在或 API 报错：{pageInfo.Title}（{parsed.Error}）",
                    null,
                    HttpStatusCode.NotFound);
            }

            var wikiPage = new WikiPage
            {
                Title = pageInfo.Title,
                Content = parsed.CleanHtml,
                LastModified = pageInfo.LastModified
            };
            await App.ContentDb.SavePageAndSearchIndexAsync(wikiPage, parsed.PlainText);
            AppService.InvalidatePageCache(pageInfo.Title);
            return true;
        }

        private (string CleanHtml, string PlainText) ParseCleanPageHtml(string html, BatchLineWriter writer)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var contentNode = doc.DocumentNode;

            CleanJunkElements(contentNode);
            ProcessAnchorLinks(contentNode);
            ProcessAudioTags(contentNode);
            ProcessImages(contentNode, writer);

            return (contentNode.OuterHtml, ExtractSearchableText(contentNode));
        }

        private static string? ExtractMainContentHtml(string pageHtml)
        {
            var pageDoc = new HtmlDocument();
            pageDoc.LoadHtml(pageHtml);
            var parserNode = pageDoc.DocumentNode.SelectSingleNode(
                "//div[@id='mw-content-text']//div[contains(concat(' ', @class, ' '), ' mw-parser-output ')]")
                ?? pageDoc.DocumentNode.SelectSingleNode("//div[contains(concat(' ', @class, ' '), ' mw-parser-output ')]");
            return parserNode?.OuterHtml;
        }

        private string BuildWikiPageUrl(string title)
        {
            var encodedTitle = string.Join(
                "/",
                title.Replace(' ', '_').Split('/').Select(Uri.EscapeDataString));

            if (!string.IsNullOrWhiteSpace(_articlePath) &&
                _articlePath.Contains("$1", StringComparison.Ordinal))
            {
                string relative = _articlePath.Replace("$1", encodedTitle, StringComparison.Ordinal);
                if (relative.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return relative;

                return _baseUrl.TrimEnd('/') + (relative.StartsWith('/') ? relative : "/" + relative);
            }

            if (!string.IsNullOrEmpty(_baseApiUrl) &&
                _baseApiUrl.EndsWith("/api.php", StringComparison.OrdinalIgnoreCase))
            {
                var prefix = _baseApiUrl.Substring(0, _baseApiUrl.Length - "/api.php".Length);
                return $"{prefix}/wiki/{encodedTitle}";
            }
            return $"{_baseUrl.TrimEnd('/')}/wiki/{encodedTitle}";
        }

        /// <summary>
        /// 一次性清理旧库中因 MediaWiki 预处理器超限（Node-count limit exceeded）而存下的坏页面，
        /// 以便接下来的增量更新自动重抓，此后通过 Preferences 标记跳过，保持零额外扫描开销。
        /// </summary>
        private static async Task CleanupBrokenNodeCountLimitPagesOnceAsync(WikiBook? wikiBook)
        {
            if (wikiBook is null || string.IsNullOrEmpty(wikiBook.DataFolder))
                return;

            var prefKey = $"CleanedNodeCountLimit_v1_{wikiBook.DataFolder}";
            if (Preferences.Default.Get(prefKey, false))
                return;

            try
            {
                await App.ContentDb!.GetConnection()
                    .ExecuteAsync("DELETE FROM WikiPage WHERE Content LIKE ?", "%Node-count limit exceeded%");
                Preferences.Default.Set(prefKey, true);
            }
            catch
            {
                // 清理失败时不写标记，下次更新再试
            }
        }

        private void CleanJunkElements(HtmlNode node)
        {
            if (!string.IsNullOrEmpty(_junkXPath))
                node.SelectNodes(_junkXPath)?.ToList().ForEach(n => n.Remove());
        }

        private void ProcessAnchorLinks(HtmlNode node)
        {
            node.SelectNodes("//a[@href and @title]")?.ToList().ForEach(n =>
            {
                string href = n.Attributes["href"].Value;

                // 纯锚点（如 href="#历史"）是页内目录跳转，保持原样交给浏览器原生处理
                if (href.StartsWith('#'))
                {
                    return;
                }

                // 跳过外链、跨站 interwiki 链接与非页面协议，避免误转为站内 data-wiki 死链
                string cssClass = n.GetAttributeValue("class", "");
                if (cssClass.Contains("external", StringComparison.OrdinalIgnoreCase) ||
                    cssClass.Contains("extiw", StringComparison.OrdinalIgnoreCase) ||
                    href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    href.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    href.StartsWith("//", StringComparison.Ordinal) ||
                    href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                    href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // 把 #锚点 合并进 title，作为站内跳转目标（含锚点定位）
                int hashIndex = href.IndexOf('#');
                if (hashIndex >= 0)
                {
                    n.SetAttributeValue("title", n.GetAttributeValue("title", "") + href.Substring(hashIndex));
                }

                // 前端 JS 通过 data-wiki 识别站内链接并触发应用内跳转
                n.SetAttributeValue("data-wiki", n.GetAttributeValue("title", ""));
                n.Attributes.Remove("href");
            });
        }

        private void ProcessAudioTags(HtmlNode node)
        {
            node.SelectNodes("//audio")?.ToList().ForEach(n =>
            {
                var sources = n.SelectNodes("./source");
                if (sources != null && sources.Count > 1)
                {
                    var keep = sources.FirstOrDefault(s => !s.GetAttributeValue("src", "").Contains("/transcoded/"))
                               ?? sources.Last();

                    foreach (var s in sources.ToArray()) // ToArray防止修改集合时报错
                    {
                        if (s != keep) s.Remove();
                    }
                }
            });
        }

        private void ProcessImages(HtmlNode node, BatchLineWriter writer)
        {
            // 移除图片链接
            node.SelectNodes("//a[@class='image' and @href]")?.ToList().ForEach(n => n.Attributes.Remove("href"));

            // 处理 src
            node.SelectNodes("//*[@src]")?.ToList().ForEach(n =>
            {
                // 清理属性
                foreach (var attr in new[] { "loading", "data-file-width", "data-file-height", "srcset" })
                    n.Attributes.Remove(attr);

                string src = n.Attributes["src"].Value?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(src) || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    return;

                // 补全 URL（兼容 //commons.wiki.gg/... 协议相对路径与 /images/... 站内相对路径）
                if (src.StartsWith("//", StringComparison.Ordinal))
                    src = "https:" + src;
                else if (!src.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                         !src.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    src = _baseUrl.TrimEnd('/') + (src.StartsWith('/') ? src : "/" + src);

                // 还原缩略图
                src = Regex.Replace(src, @"/thumb/(.+)/[^/]+$", "/$1");
                src = DataService.GetUrlWithoutQuery(src);

                // 灰机 wiki 的缩略图域名与原图域名不同，需要切换
                if (src.Contains("huiji-thumb", StringComparison.OrdinalIgnoreCase))
                    src = src.Replace("huiji-thumb", "huiji-public");

                // 写入文件
                writer.Add(src);
                string htmlSrc = Uri.EscapeDataString(DataService.GetFileNameFromUrl(src));
                // 替换为本地路径
                n.SetAttributeValue("src", "/src/" + htmlSrc);
            });
        }

        //处理搜索索引
        private static string ExtractSearchableText(HtmlNode contentNode)
        {


            var notNeedNodes = contentNode.SelectNodes("//div[contains(concat(' ', @class, ' '), ' message-box ') or contains(concat(' ', @class, ' '), ' infobox ') or contains(concat(' ', @role, ' '), ' navigation ')]");

            if (notNeedNodes != null)
            {
                foreach (var node in notNeedNodes)
                {
                    node.Remove();
                }
            }

            var targetNodes = contentNode.SelectNodes("//p | //h1 | //h2 | //h3 | //h4 | //h5 | //h6 | //li");
            string plainText = string.Empty;

            if (targetNodes != null)
            {
                plainText = string.Join(" ", targetNodes.Select(n => n.InnerText));
            }

            plainText = WebUtility.HtmlDecode(plainText);
            return Regex.Replace(plainText, @"\s+", " ").Trim();
        }

        private async Task<bool> DownloadAndSaveResourceAsync(
            string url,
            string fileName,
            DownloadResumeState resumeState,
            CancellationToken cancellationToken = default)
        {
            // 1. 尝试从数据库获取已存在的资源记录
            WikiAsset existingAsset = null;
            if (await App.ContentDb.ItemExistsAsync<WikiAsset>(fileName))
            {
                existingAsset = await App.ContentDb.GetItemAsync<WikiAsset>(fileName);
            }

            // 2. 下载资源，并在已有记录时使用 Last-Modified 进行条件请求
            //    resumeState 里若有上次中断留下的字节，NetworkService 会自动走 Range 续传。
            var response = await NetworkService.GetBytesResponseAsync(
                url,
                useTls: false,
                ifModifiedSince: existingAsset?.LastModified,
                cancellationToken: cancellationToken,
                resume: resumeState);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return false;
            }

            byte[] data = response.Data;
            DateTime lastModifiedDate = response.LastModified ?? DateTime.UtcNow;
            await App.ContentDb.SaveItemAsync(new WikiAsset
            {
                FileName = fileName,
                Data = data,
                MimeType = response.ContentType,
                LastModified = lastModifiedDate
            });
            return true;
        }

        // ================= 每 Wiki 抓取限速配置 =================

        /// <summary>
        /// 更新指定 Wiki 的每分钟页面抓取上限并持久化到 ManagerDb。
        /// 传入 <c>null</c> 恢复该 Wiki 默认值；传入 <c>0</c> 表示不限速；传入正数表示自定义每分钟上限。
        /// 若当前正在下载该 Wiki，会立即热更新运行中的限流器。
        /// </summary>
        public async Task SetWikiPageRateLimitAsync(int wikiId, int? customMaxPagesPerMinute)
        {
            if (customMaxPagesPerMinute is < 0)
                throw new ArgumentOutOfRangeException(nameof(customMaxPagesPerMinute), "每分钟抓取上限不能为负数。");

            var book = await App.ManagerDb!.GetItemAsync<WikiBook>(wikiId)
                ?? throw new InvalidOperationException($"未找到 ID={wikiId} 的 Wiki 配置。");

            book.CustomMaxPagesPerMinute = customMaxPagesPerMinute;
            await App.ManagerDb.SaveItemAsync(book);

            if (App.AppStateManager?.ActiveWikiBook is { } active && active.Id == wikiId)
            {
                active.CustomMaxPagesPerMinute = customMaxPagesPerMinute;
                _pageRateLimitPerMinute = active.EffectiveMaxPagesPerMinute;
                _activePageRateLimiter?.UpdateMaxRequestsPerMinute(_pageRateLimitPerMinute);
            }
        }

        // ================= 辅助工具方法 =================

        //更新成员变量
        public void InitializeSettings(bool cleanupTemporaryFiles = true)
        {
            _maxRetryAttempts = Preferences.Default.Get("MaxRetryAttempts", 5);
            _resConcurrency = Preferences.Default.Get("ResConcurrency", 10);

            // 从 WikiBook 加载 Wiki 源配置（含 DataFolder，必须在路径使用前加载）
            var book = App.AppStateManager.ActiveWikiBook;
            _baseApiUrl = book.ApiBaseUrl;
            _baseUrl = book.BaseUrl;
            _redirectStartUrl = book.RedirectListUrl;
            _articlePath = book.ArticlePath ?? string.Empty;
            _fetchMode = book.EffectiveFetchMode;
            _isCustomWiki = book.IsCustom;
            _mainNamespace = book.MainNamespace;
            _additionalNamespaces = string.IsNullOrEmpty(book.AdditionalNamespaces)
                ? []
                : book.AdditionalNamespaces.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(int.Parse).ToList();
            _junkXPath = book.JunkXPath;
            _pageRateLimitPerMinute = book.EffectiveMaxPagesPerMinute;

            // 根据 DataFolder 设置数据目录和所有文件路径
            _baseDir = _storagePath.RootPath;
            _currentDataDir= Path.Combine(_baseDir, book.DataFolder);
            _resListPath = Path.Combine(_currentDataDir, "res.txt");
            _tempResListPath = Path.Combine(_currentDataDir, "temp_res.txt");
            _pageListPath = Path.Combine(_currentDataDir, "pages.txt");
            _updatePageListPath = Path.Combine(_currentDataDir, "update_pages.txt");
            _updateResListPath = Path.Combine(_currentDataDir, "update_res.txt");

            if (!Directory.Exists(_currentDataDir)) Directory.CreateDirectory(_currentDataDir);
            if (cleanupTemporaryFiles)
                CleanupTemporaryFiles();
        }

        //清理临时文件
        //★ 先查有没有残留再写日志：正常启动时这里什么都不会删，
        //  无条件输出"正在清理临时文件"只会让用户以为每次都在做无用功。
        private void CleanupTemporaryFiles()
        {
            if (!Directory.Exists(_currentDataDir))
                return;

            var leftovers = Directory.EnumerateFiles(
                _currentDataDir, "*.merge.tmp", SearchOption.TopDirectoryOnly).ToList();

            if (leftovers.Count == 0)
                return;

            _log.Info(_loc.Get("DataService.Log.CleaningTempFiles"));
            foreach (var mergeFile in leftovers)
            {
                try { File.Delete(mergeFile); } catch { }
            }
        }

        //清理 URL 中的查询参数，获取干净的文件名
        private static string GetUrlWithoutQuery(string url)
        {
            int qIdx = url.IndexOf('?');
            return (qIdx > 0) ? url.Substring(0, qIdx) : url;
        }

        // 从 URL 中提取文件名，并进行 URL 解码
        public static string GetFileNameFromUrl(string url)
        {
            string cleanUrl = DataService.GetUrlWithoutQuery(url);
            string name = cleanUrl.Substring(cleanUrl.LastIndexOf('/') + 1);
            string decodedName = WebUtility.UrlDecode(name);
            return decodedName;
        }

        // 追加失败的 URL 到文件，使用异步方法并捕获异常以防止崩溃
        private static async Task AppendFailedUrlAsync(string path, string url)
        {
            await File.AppendAllLinesAsync(path, [url]);
        }

        // 用临时失败列表替换旧失败列表：如果临时文件有内容则替换，否则直接删除旧文件
        private static void ReplaceFailedList(string tempPath, string targetPath)
        {
            if (FileHelper.IsFileValid(tempPath))
            {
                File.Delete(targetPath);
                File.Move(tempPath, targetPath);
            }
            else
            {
                File.Delete(targetPath);
            }
        }


    }
}