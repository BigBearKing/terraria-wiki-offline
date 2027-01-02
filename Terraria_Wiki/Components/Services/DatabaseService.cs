using SQLite;
using Terraria_Wiki.Models;
namespace Terraria_Wiki.Services;

public enum DbMode
{
    Manager, // 仅用于管理 (Manager.db)
    Content  // 具体内容库 (Terraria.db 或 Calamity.db)
}
public class DatabaseService
{
    private SQLiteAsyncConnection _db;
    public bool _initialized = false; // 标记是否已经初始化过
    public string DatabasePath { get; private set; }
    public DbMode Mode { get; private set; }
    private readonly SemaphoreSlim _appTaskWriteLock = new(1, 1);

    public DatabaseService(string dbPath, DbMode mode)
    {
        DatabasePath = dbPath;
        Mode = mode;

        var flags = SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache;
        string path = Path.GetDirectoryName(DatabasePath);
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }

        _db = new SQLiteAsyncConnection(DatabasePath, flags);
    }

    // 1. 初始化：这里必须列出所有需要用到的表
    public async Task Init(bool force = false, WikiBook? seedBook = null)
    {
        if (_initialized && !force) return;
        await _db.ExecuteScalarAsync<string>("PRAGMA journal_mode = WAL;");

        if (Mode == DbMode.Manager)
        {
            await _db.CreateTableAsync<WikiBook>();
            await _db.CreateTableAsync<AppTask>();
            await MigrateWikiBookColumnsAsync();
            await SeedWikiBooksAsync();

        }
        else
        {

            await _db.CreateTableAsync<WikiPage>();
            await _db.CreateTableAsync<WikiRedirect>();
            await _db.CreateTableAsync<WikiHistory>();
            await _db.CreateTableAsync<WikiFavorite>();
            await _db.CreateTableAsync<WikiAsset>();
            await InitFtsTableAsync();
            await SeedWikiPageAsync(seedBook);
        }

        _initialized = true;
    }
    public async Task InitFtsTableAsync()
    {
        string createSql = @"
            CREATE VIRTUAL TABLE IF NOT EXISTS WikiSearchIndex USING fts5(
                Title UNINDEXED,          -- 加上 UNINDEXED，现在标题也不参与搜索了
                PlainContent,             -- 只有纯文本内容参与搜索
                tokenize='trigram'        -- 开启支持中文的分词器
            );";

        await _db.ExecuteAsync(createSql);

        // 方案 B：建立 Title -> (FtsRowId, Snippet) 映射表（Title 为主键，自带 B-Tree 索引）。
        // 1. 搜索标题结果取摘要时直接 O(1) 主键点查 Snippet，彻底消除 50 次 FTS5 全表扫描；
        // 2. 更新/删除索引时先 O(1) 拿到 FtsRowId，再按 rowid O(1) 删除 FTS5 旧行，消除 O(N^2) 写入退化；
        // 3. FTS5 内部 rowid 为显式 INTEGER PRIMARY KEY，执行 VACUUM 也不会漂移。
        await _db.ExecuteAsync(@"
            CREATE TABLE IF NOT EXISTS WikiSearchMap (
                Title TEXT PRIMARY KEY,
                FtsRowId INTEGER NOT NULL,
                Snippet TEXT NOT NULL
            );");

        // 兼容老版本 .pkg / data.db：若映射表为空但 FTS5 已有数据，一次性同步即可，无需重建索引。
        var mapCount = await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM WikiSearchMap;");
        if (mapCount == 0)
        {
            var ftsCount = await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM WikiSearchIndex;");
            if (ftsCount > 0)
            {
                await _db.ExecuteAsync(@"
                    INSERT OR REPLACE INTO WikiSearchMap (Title, FtsRowId, Snippet)
                    SELECT Title, rowid, SUBSTR(PlainContent, 1, 60) || '...'
                    FROM WikiSearchIndex
                    WHERE Title IS NOT NULL AND Title != '';");
            }
        }
    }

    public SQLiteAsyncConnection GetConnection()
    {
        return _db; // 返回你类内部持有的异步连接对象
    }

    public async Task CloseConnection()
    {
        await _db.ExecuteScalarAsync<string>("PRAGMA journal_mode = DELETE;");
        await _db.CloseAsync();
    }

    public async Task SwitchDatabaseAsync(string newDbPath)
    {
        if (_db != null)
        {
            await _db.CloseAsync();
            _db = null;
        }
        _initialized = false;
        DatabasePath = newDbPath;
        string dir = Path.GetDirectoryName(newDbPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        var flags = SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache;
        _db = new SQLiteAsyncConnection(DatabasePath, flags);
    }

    public async Task ReconnectAsync()
    {
        // 1. 重置初始化状态
        _initialized = false;

        // 2. 安全地关闭并释放旧连接（最关键的一步）
        if (_db != null)
        {
            await _db.CloseAsync(); // 确保底层文件锁被释放
            _db = null;
        }

        var flags = SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache;
        string path = Path.GetDirectoryName(DatabasePath);

        // 3. 确保目录存在 (加了 null 检查更严谨)
        if (!string.IsNullOrEmpty(path) && !Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }

        // 4. 建立新连接
        _db = new SQLiteAsyncConnection(DatabasePath, flags);

        await Init();
    }
    public async Task DeleteDatabaseFile()
    {
        File.Delete(DatabasePath);
    }

    private async Task MigrateWikiBookColumnsAsync()
    {
        // 为旧版 WikiBook 表补上新增的列（SQLite 的 ALTER TABLE 只支持 ADD COLUMN）
        var newColumns = new Dictionary<string, string>
        {
            ["ApiBaseUrl"] = "TEXT",
            ["PageBaseUrl"] = "TEXT",
            ["UseTls"] = "INTEGER DEFAULT 0",
            ["RedirectListUrl"] = "TEXT",
            ["MainNamespace"] = "INTEGER DEFAULT 0",
            ["GuideNamespace"] = "INTEGER DEFAULT 0",
            ["AdditionalNamespaces"] = "TEXT",
            ["JunkXPath"] = "TEXT",
            ["Language"] = "TEXT DEFAULT ''",
            ["DataFolder"] = "TEXT",
            ["DefaultPageContent"] = "TEXT",
            ["DefaultPageTitle"] = "TEXT",
            ["DefaultMaxPagesPerMinute"] = "INTEGER DEFAULT 0",
            ["CustomMaxPagesPerMinute"] = "INTEGER",
            ["IsCustom"] = "INTEGER DEFAULT 0",
            ["SiteProfile"] = "TEXT DEFAULT ''",
            ["ArticlePath"] = "TEXT DEFAULT ''",
            ["FetchMode"] = "INTEGER DEFAULT 0",
            ["IconDataUrl"] = "TEXT DEFAULT ''",
            ["SiteCopyright"] = "TEXT DEFAULT ''",
        };

        // ★ 先读取现有列，只对真正缺失的列执行 ALTER。
        //   旧写法用 try/catch 吞掉 "duplicate column name" 异常，在 NativeAOT 下
        //   每次异常都会走 FirstChanceException + 污染 BlazorWebView 的 IpcSender
        //   错误通知路径（一次建表触发 12 次无谓异常），是启动期噪音的主要来源。
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var rows = await _db.QueryAsync<PragmaColumn>("PRAGMA table_info(WikiBook);");
            foreach (var r in rows)
            {
                if (!string.IsNullOrEmpty(r.name)) existingColumns.Add(r.name);
            }
        }
        catch
        {
            // PRAGMA 查询失败（极老的库）时退化为逐个尝试，保证兼容。
        }

        foreach (var (colName, colType) in newColumns)
        {
            if (existingColumns.Contains(colName)) continue;

            try
            {
                await _db.ExecuteAsync($"ALTER TABLE WikiBook ADD COLUMN {colName} {colType};");
            }
            catch
            {
                // 列已存在则忽略（并发或探测失败的兜底）
            }
        }
    }

    /// <summary>PRAGMA table_info 的结果行。</summary>
    private sealed class PragmaColumn
    {
        // ReSharper 命名与 SQLite 列名一致，供 SQLite-net 反射映射。
#pragma warning disable IDE1006
        public string name { get; set; } = string.Empty;
#pragma warning restore IDE1006
    }

    private async Task SeedWikiBooksAsync()
    {
        var defaultWikiBooks = BuiltInWikiBooks.CreateDefaults();

        var existingBooks = await _db.Table<WikiBook>().ToListAsync();
        var existingIds = existingBooks.Select(book => book.Id).ToHashSet();
        var missingBooks = defaultWikiBooks.Where(book => !existingIds.Contains(book.Id)).ToList();

        if (missingBooks.Count > 0)
        {
            await _db.InsertAllAsync(missingBooks);
        }

        var defaultDict = defaultWikiBooks.ToDictionary(book => book.Id);
        foreach (var existing in existingBooks)
        {
            // 用户自定义 Wiki 独立维护，种子同步不得覆盖或删除
            if (existing.IsCustom || existing.Id >= FirstCustomWikiId)
                continue;

            if (!defaultDict.TryGetValue(existing.Id, out var definition))
            {
                await _db.DeleteAsync(existing);
                continue;
            }

            bool needsUpdate = false;
            if (existing.Title != definition.Title) { existing.Title = definition.Title; needsUpdate = true; }
            if (existing.Description != definition.Description) { existing.Description = definition.Description; needsUpdate = true; }
            if (existing.BaseUrl != definition.BaseUrl) { existing.BaseUrl = definition.BaseUrl; needsUpdate = true; }
            if (existing.ApiBaseUrl != definition.ApiBaseUrl) { existing.ApiBaseUrl = definition.ApiBaseUrl; needsUpdate = true; }
            if (existing.UseTls != definition.UseTls) { existing.UseTls = definition.UseTls; needsUpdate = true; }
            if (existing.RedirectListUrl != definition.RedirectListUrl) { existing.RedirectListUrl = definition.RedirectListUrl; needsUpdate = true; }
            if (existing.MainNamespace != definition.MainNamespace) { existing.MainNamespace = definition.MainNamespace; needsUpdate = true; }
            if (existing.AdditionalNamespaces != definition.AdditionalNamespaces) { existing.AdditionalNamespaces = definition.AdditionalNamespaces; needsUpdate = true; }
            if (existing.JunkXPath != definition.JunkXPath) { existing.JunkXPath = definition.JunkXPath; needsUpdate = true; }
            if (existing.Language != definition.Language) { existing.Language = definition.Language; needsUpdate = true; }
            if (existing.DataFolder != definition.DataFolder) { existing.DataFolder = definition.DataFolder; needsUpdate = true; }
            if (existing.DefaultPageContent != definition.DefaultPageContent) { existing.DefaultPageContent = definition.DefaultPageContent; needsUpdate = true; }
            if (existing.DefaultPageTitle != definition.DefaultPageTitle) { existing.DefaultPageTitle = definition.DefaultPageTitle; needsUpdate = true; }
            if (existing.DefaultMaxPagesPerMinute != definition.DefaultMaxPagesPerMinute) { existing.DefaultMaxPagesPerMinute = definition.DefaultMaxPagesPerMinute; needsUpdate = true; }
            if (existing.SiteProfile != definition.SiteProfile) { existing.SiteProfile = definition.SiteProfile; needsUpdate = true; }
            if (existing.ArticlePath != definition.ArticlePath) { existing.ArticlePath = definition.ArticlePath; needsUpdate = true; }
            if (existing.FetchMode != definition.FetchMode) { existing.FetchMode = definition.FetchMode; needsUpdate = true; }

            if (needsUpdate)
            {
                await _db.UpdateAsync(existing);
            }
        }
    }

    /// <summary>自定义 WikiBook 起始 ID（1–999 保留给内置站点）。</summary>
    public const int FirstCustomWikiId = 1001;

    /// <summary>按规范化后的 ApiBaseUrl 查找已有 WikiBook（含内置与自定义），用于添加前判重。</summary>
    public async Task<WikiBook?> FindWikiBookByApiUrlAsync(string apiBaseUrl)
    {
        await Init();
        var normalized = NormalizeApiUrl(apiBaseUrl);
        if (string.IsNullOrEmpty(normalized))
            return null;

        var allBooks = await _db.Table<WikiBook>().ToListAsync();
        return allBooks.FirstOrDefault(b =>
            string.Equals(NormalizeApiUrl(b.ApiBaseUrl), normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 添加一个用户自定义 WikiBook：自动校验重复、分配 ID（≥ 1001）并确保 DataFolder 唯一。
    /// </summary>
    public async Task<WikiBook> AddCustomWikiBookAsync(WikiBook book)
    {
        await Init();
        if (Mode != DbMode.Manager)
            throw new InvalidOperationException("只能在 ManagerDb 上添加自定义 WikiBook。");
        if (string.IsNullOrWhiteSpace(book.ApiBaseUrl))
            throw new ArgumentException("ApiBaseUrl 不能为空。", nameof(book));
        if (string.IsNullOrWhiteSpace(book.Title))
            throw new ArgumentException("Title 不能为空。", nameof(book));
        if (string.IsNullOrWhiteSpace(book.DataFolder))
            throw new ArgumentException("DataFolder 不能为空。", nameof(book));

        var allBooks = await _db.Table<WikiBook>().ToListAsync();
        var normalizedApi = NormalizeApiUrl(book.ApiBaseUrl);
        if (allBooks.Any(b => string.Equals(NormalizeApiUrl(b.ApiBaseUrl), normalizedApi, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"该站点已存在（{book.ApiBaseUrl}）。");
        }

        var existingIds = allBooks.Select(b => b.Id).ToHashSet();
        if (book.Id < FirstCustomWikiId || existingIds.Contains(book.Id))
        {
            int maxId = allBooks.Count == 0 ? 0 : allBooks.Max(b => b.Id);
            book.Id = Math.Max(FirstCustomWikiId, maxId + 1);
        }

        var existingFolders = allBooks
            .Select(b => b.DataFolder)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var baseFolder = book.DataFolder.Trim();
        var candidateFolder = baseFolder;
        int suffix = 2;
        while (existingFolders.Contains(candidateFolder))
        {
            candidateFolder = $"{baseFolder}_{suffix++}";
        }

        book.DataFolder = candidateFolder;
        book.IsCustom = true;
        await _db.InsertAsync(book);
        return book;
    }

    private static string NormalizeApiUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ? string.Empty : url.Trim().TrimEnd('/');

    private async Task SeedWikiPageAsync(WikiBook? seedBook = null)
    {
        var defaultTitle = seedBook?.DefaultPageTitle ?? seedBook?.Title;
        if (seedBook != null && defaultTitle != null && !await ItemExistsAsync<WikiPage>(defaultTitle))
        {
            var defaultPage = new WikiPage
            {
                Title = seedBook.DefaultPageTitle ?? seedBook.Title,
                Content = seedBook.DefaultPageContent ?? "请先下载数据",
                LastModified = DateTime.UnixEpoch,
            };
            await _db.InsertAsync(defaultPage);
        }
    }
    // 2.1 通用功能：更新或插入 (InsertOrReplace) - 推荐用这个
    // 如果主键存在就更新，不存在就插入
    public async Task SaveItemAsync<T>(T item) where T : new()
    {
        await Init();
        if (item is AppTask task)
        {
            await _appTaskWriteLock.WaitAsync();
            try
            {
                if (task.IsDownloadTask())
                    task.SaveTaskData();
                if (task.Id == 0)
                    await _db.InsertAsync(task);
                else
                    await _db.InsertOrReplaceAsync(task);
            }
            finally
            {
                _appTaskWriteLock.Release();
            }
            return;
        }
        await _db.InsertOrReplaceAsync(item);
    }

    public async Task SaveItemsAsync<T>(IEnumerable<T> items) where T : new()
    {
        await Init();
        var itemList = items as IList<T> ?? items.ToList();
        if (itemList.Count == 0)
            return;

        await _db.RunInTransactionAsync(tran =>
        {
            foreach (var item in itemList)
            {
                if (item is AppTask task && task.IsDownloadTask())
                    task.SaveTaskData();
                tran.InsertOrReplace(item);
            }
        });
    }

    public async Task<int> GetCountAsync<T>() where T : new()
    {
        await Init();
        return await _db.Table<T>().CountAsync();
    }

    // 2.2 通用功能：删除
    public async Task DeleteItemAsync<T>(object primaryKey) where T : new()
    {

        await Init();
        T item = await _db.FindAsync<T>(primaryKey);
        await _db.DeleteAsync(item);
    }

    public async Task DeleteItemsAsync<T>() where T : new()
    {

        await Init();
        await _db.DeleteAllAsync<T>();
    }

    // 3. 通用功能：取整张表的数据
    public async Task<List<T>> GetItemsAsync<T>() where T : new()
    {
        await Init();
        var items = await _db.Table<T>().ToListAsync();
        if (typeof(T) == typeof(AppTask))
        {
            foreach (var item in items.Cast<AppTask>().Where(task => task.IsDownloadTask()))
                item.LoadTaskData();
        }
        return items;
    }

    // 3.1 轻量查询：只取主键列表，不加载大字段
    public async Task<List<string>> GetAllPrimaryKeysAsync<T>() where T : new()
    {
        await Init();
        var mapping = _db.GetConnection().GetMapping<T>();
        var pk = mapping.PK;
        return await _db.QueryScalarsAsync<string>($"SELECT \"{pk.Name}\" FROM \"{mapping.TableName}\"");
    }

    // 4. 通用功能：根据主键取一条数据 (比如根据 Title 或 Id)
    public async Task<T> GetItemAsync<T>(object primaryKey) where T : new()
    {
        await Init();
        var item = await _db.FindAsync<T>(primaryKey);
        if (item is AppTask task && task.IsDownloadTask())
            task.LoadTaskData();
        return item;
    }

    //验证是否存在
    public async Task<bool> ItemExistsAsync<T>(object primaryKey) where T : new()
    {
        await Init();

        var mapping = _db.GetConnection().GetMapping(typeof(T));

        var query = $"SELECT COUNT(*) FROM \"{mapping.TableName}\" WHERE \"{mapping.PK.Name}\" = ?";

        var count = await _db.ExecuteScalarAsync<int>(query, primaryKey);
        return count > 0;
    }

    //验证历史
    public async Task SaveHistoryAsync(WikiHistory wikiHistory)
    {
        await Init();

        // 1. 根据你的业务逻辑（标题 + 日期）去查旧数据
        var existingItem = await _db.Table<WikiHistory>()
                                    .Where(x => x.WikiTitle == wikiHistory.WikiTitle
                                             && x.DateKey == wikiHistory.DateKey)
                                    .FirstOrDefaultAsync();

        if (existingItem != null)
        {
            // 2. 【关键步骤】如果存在，必须使用旧数据的 ID
            // 否则数据库不知道你要更新哪一行
            wikiHistory.Id = existingItem.Id;

            // 更新 (Update)
            await _db.UpdateAsync(wikiHistory);
        }
        else
        {
            // 3. 不存在，直接插入 (Insert)
            // 此时 Id 为 0，数据库会自动生成新 Id
            await _db.InsertAsync(wikiHistory);
        }
    }

    //获取页面标题和时间
    public async Task<List<WikiPageSummary>> GetPageSummariesPagedAsync(int startIndex, int count)
    {
        await Init();
        string sql = "SELECT Title, LastModified FROM WikiPage ORDER BY Title LIMIT ? OFFSET ?";
        return await _db.QueryAsync<WikiPageSummary>(sql, count, startIndex);
    }

    // 一次性读取所有页面的 (Title, LastModified) 字典，避免增量更新/续传时逐页加载整份 HTML 正文
    public async Task<Dictionary<string, DateTime>> GetPageLastModifiedMapAsync()
    {
        await Init();
        var rows = await _db.QueryAsync<WikiPageSummary>("SELECT Title, LastModified FROM WikiPage");
        var map = new Dictionary<string, DateTime>(rows.Count, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!string.IsNullOrEmpty(row.Title))
                map[row.Title] = row.LastModified;
        }
        return map;
    }

    // 一次性读取所有页面的 (Title, LastModified, RevisionId) 字典，供 HTML 抓取模式按修订号跳过未变更页面
    public async Task<Dictionary<string, (DateTime LastModified, long RevisionId)>> GetPageMetadataMapAsync()
    {
        await Init();
        var rows = await _db.QueryAsync<WikiPageSummary>("SELECT Title, LastModified, RevisionId FROM WikiPage");
        var map = new Dictionary<string, (DateTime LastModified, long RevisionId)>(rows.Count, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!string.IsNullOrEmpty(row.Title))
                map[row.Title] = (row.LastModified, row.RevisionId);
        }
        return map;
    }

    public async Task UpdatePageLastModifiedAsync(string title, DateTime lastModified)
    {
        await Init();
        await _db.ExecuteAsync("UPDATE WikiPage SET LastModified = ? WHERE Title = ?", lastModified, title);
    }

    // 分页获取历史记录（按阅读时间倒序排）
    public async Task<List<WikiHistory>> GetWikiHistoryPagedAsync(int startIndex, int count)
    {
        await Init();
        // 使用 DESC 按时间倒序，确保最新看的在最前面
        string sql = "SELECT * FROM WikiHistory ORDER BY ReadAt DESC LIMIT ? OFFSET ?";
        return await _db.QueryAsync<WikiHistory>(sql, count, startIndex);
    }

    public async Task<List<WikiFavorite>> GetWikiFavoritePagedAsync(int startIndex, int count)
    {
        await Init();
        // 使用 DESC 按时间倒序，确保最新看的在最前面
        string sql = "SELECT * FROM WikiFavorite ORDER BY FavoritedAt DESC LIMIT ? OFFSET ?";
        return await _db.QueryAsync<WikiFavorite>(sql, count, startIndex);
    }

    //释放空间
    public async Task VacuumDatabaseAsync()
    {
        // 执行 SQLite 原生的 VACUUM 命令
        await _db.ExecuteAsync("VACUUM");
    }

    private static void UpsertSearchIndexInTransaction(SQLiteConnection tran, string title, string? plainContent)
    {
        if (string.IsNullOrWhiteSpace(plainContent))
            return;

        string snippet = plainContent.Length > 60
            ? plainContent.Substring(0, 60) + "..."
            : plainContent + "...";

        // 1. O(1) 通过 WikiSearchMap 主键查找旧的 FTS5 rowid，再用 rowid O(1) 删除旧索引
        var oldRowIds = tran.QueryScalars<long>(
            "SELECT FtsRowId FROM WikiSearchMap WHERE Title = ?", title);
        foreach (var oldRowId in oldRowIds)
        {
            tran.Execute("DELETE FROM WikiSearchIndex WHERE rowid = ?", oldRowId);
        }

        // 2. 插入新 FTS5 索引并记录分配到的 rowid
        tran.Execute(@"
            INSERT INTO WikiSearchIndex (Title, PlainContent)
            VALUES (?, ?)",
            title, plainContent);
        long newRowId = tran.ExecuteScalar<long>("SELECT last_insert_rowid()");

        // 3. 同步更新映射表（含 60 字摘要）
        tran.Execute(@"
            INSERT OR REPLACE INTO WikiSearchMap (Title, FtsRowId, Snippet)
            VALUES (?, ?, ?)",
            title, newRowId, snippet);
    }

    //储存搜索索引
    public async Task SaveSearchIndexAsync(string title, string plainContent)
    {
        if (string.IsNullOrWhiteSpace(plainContent))
            return;

        await Init();
        await _db.RunInTransactionAsync(tran =>
        {
            UpsertSearchIndexInTransaction(tran, title, plainContent);
        });
    }

    // 在单次事务中原子保存页面正文 + 全文索引 + 映射表，减少一半提交开销
    public async Task SavePageAndSearchIndexAsync(WikiPage page, string? plainContent)
    {
        await Init();
        await _db.RunInTransactionAsync(tran =>
        {
            tran.InsertOrReplace(page);
            UpsertSearchIndexInTransaction(tran, page.Title, plainContent);
        });
    }

    //搜索功能
    public async Task<List<SearchResultItem>> SearchAsync(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return new List<SearchResultItem>();
        }
        int maxSearchItemCount = Preferences.Default.Get("MaxSearchItemCount", 50);
        // 1. 关键词清洗与预处理
        string cleanKeyword = keyword.Replace("\"", "").Replace("'", "").Trim();
        string likeTerm = $"%{cleanKeyword}%";

        var terms = cleanKeyword.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var ftsTerms = terms.Select(t => $"\"{t}\"*");
        string matchTerm = string.Join(" AND ", ftsTerms);

        // 2. 终极融合 SQL
        string sql = $@"
            WITH 
            -- 【步骤 1：第一梯队 A】先查标题表（极快）
            TitleMatches AS (
                SELECT Title, '' AS RedirectTo, 1 AS Priority, 0 AS RankScore
                FROM WikiPage 
                WHERE Title LIKE ?
                LIMIT {maxSearchItemCount}
            ),

            -- 【步骤 2：第一梯队 B】查重定向表（带短路判定）
            RedirectMatches AS (
                SELECT FromName AS Title, 
                       -- 智能去除 # 及后续锚点文字
                       CASE WHEN INSTR(ToTarget, '#') > 0 THEN SUBSTR(ToTarget, 1, INSTR(ToTarget, '#') - 1) ELSE ToTarget END AS RedirectTo, 
                       1 AS Priority, 0 AS RankScore
                FROM WikiRedirect 
                WHERE FromName LIKE ?
                  -- ⚔️ 核心短路逻辑：如果 TitleMatches 已经够 xx 个了，这句直接为 FALSE，整段查询瞬间跳过
                  AND (SELECT COUNT(*) FROM TitleMatches) < {maxSearchItemCount}
                LIMIT {maxSearchItemCount}
            ),

            -- 【步骤 3：合并第一梯队】把它俩拼起来，并做一次内部去重统计
            Tier1Pool AS (
                SELECT * FROM TitleMatches
                UNION ALL
                SELECT * FROM RedirectMatches
            ),
            Tier1Unique AS (
                SELECT Title, MIN(RedirectTo) AS RedirectTo, MIN(Priority) AS Priority, MIN(RankScore) AS RankScore
                FROM Tier1Pool
                GROUP BY Title
            ),

            -- 【步骤 4：第二梯队】FTS5 全文搜索（带短路判定）
            FtsMatches AS (
                SELECT Title, '' AS RedirectTo, 2 AS Priority, rank AS RankScore,
                       -- FTS 自己生成的高亮摘要先存起来
                       snippet(WikiSearchIndex, 1, '<mark class=""search-highlight"">', '</mark>', '...', 60) AS FtsSnippet
                FROM WikiSearchIndex 
                WHERE WikiSearchIndex MATCH ?
                  -- ⚔️ 核心短路逻辑：如果第一梯队已经凑满 xx 个词条，彻底封死 FTS5 的调用
                  AND (SELECT COUNT(*) FROM Tier1Unique) < {maxSearchItemCount}
                LIMIT 50
            ),

            -- 【步骤 5：大一统】把第一梯队和 FTS5 结果混装
            AllRawMatches AS (
                SELECT Title, RedirectTo, Priority, RankScore, '' AS FtsSnippet FROM Tier1Unique
                UNION ALL
                SELECT Title, RedirectTo, Priority, RankScore, FtsSnippet FROM FtsMatches
            ),

            -- 【步骤 6：全局去重与终极排序】
            FinalTop50 AS (
                SELECT 
                    Title, 
                    MIN(RedirectTo) AS RedirectTo, 
                    MIN(Priority) AS MinPriority,
                    MIN(RankScore) AS FinalRankScore,
                    MAX(FtsSnippet) AS FtsSnippet -- 把 FTS 的摘要带着
                FROM AllRawMatches
                GROUP BY Title
                ORDER BY 
                    MinPriority ASC, 
                    CASE MinPriority WHEN 1 THEN LENGTH(Title) ELSE MIN(RankScore) END ASC,
                    Title ASC
                LIMIT {maxSearchItemCount}
            )

            -- 【最终步：精准制导提取摘要】
            -- 只有这胜出的 xx 位天之骄子，才有资格去取摘要！
            SELECT 
                f.Title, 
                f.RedirectTo,
                CASE 
                    -- 如果是第一梯队（靠标题命中的），直接 O(1) 主键查 WikiSearchMap 拿预存的 60 字摘要
                    WHEN f.MinPriority = 1 THEN 
                        COALESCE((
                            SELECT Snippet
                            FROM WikiSearchMap
                            -- 使用清理过 # 的标题去找摘要
                            WHERE Title = CASE WHEN f.RedirectTo = '' THEN f.Title ELSE f.RedirectTo END
                        ), '暂无描述...')
                    -- 如果是第二梯队，直接用刚才 FTS 自带的高亮摘要
                    ELSE f.FtsSnippet 
                END AS Snippet,
                f.MinPriority
            FROM FinalTop50 f
            ORDER BY 
                f.MinPriority ASC, 
                CASE f.MinPriority WHEN 1 THEN LENGTH(f.Title) ELSE f.FinalRankScore END ASC,
                f.Title ASC;
    ";

        // 传入参数 (对应 WikiPage, WikiRedirect, WikiSearchIndex 的三个问号)
        return await _db.QueryAsync<SearchResultItem>(sql, likeTerm, likeTerm, matchTerm);
    }

    // 1. 获取过滤后的总数
    public async Task<int> GetFilteredCountAsync(string tableName, string searchColumn, string keyword)
    {
        string likeTerm = $"%{keyword}%";
        string sql = $"SELECT COUNT(*) FROM {tableName} WHERE {searchColumn} LIKE ?";
        return await _db.ExecuteScalarAsync<int>(sql, likeTerm);
    }

    // 简易重载版：自动推断表名 (适用于直接查原表的情况)
    public async Task<int> GetFilteredCountAsync<T>(string searchColumn, string keyword) where T : new()
    {
        var tableName = typeof(T).Name;
        return await GetFilteredCountAsync(tableName, searchColumn, keyword);
    }

    // 2. 获取过滤后的分页摘要数据
    public async Task<List<T>> GetFilteredPagedAsync<T>(
        string tableName,
        string selectColumns,
        string searchColumn,
        string keyword,
        string orderByColumn,
        int startIndex,
        int count,
        bool isDesc = true) where T : new()
    {
        string likeTerm = $"%{keyword}%";
        string orderDir = isDesc ? "DESC" : "ASC";

        string sql = $@"
        SELECT {selectColumns} 
        FROM {tableName} 
        WHERE {searchColumn} LIKE ? 
        ORDER BY {orderByColumn} {orderDir} 
        LIMIT ? OFFSET ?";

        return await _db.QueryAsync<T>(sql, likeTerm, count, startIndex);
    }

    // ==========================================
    // 3. 通用：分页 & 过滤查询 (简化版：直接 SELECT * 全表映射)
    // ==========================================
    public async Task<List<T>> GetFilteredPagedAsync<T>(
        string searchColumn,
        string keyword,
        string orderByColumn,
        int startIndex,
        int count,
        bool isDesc = true) where T : new()
    {
        var tableName = typeof(T).Name;

        // 底层调用高级版方法
        return await GetFilteredPagedAsync<T>(
            tableName: tableName,
            selectColumns: "*",
            searchColumn: searchColumn,
            keyword: keyword,
            orderByColumn: orderByColumn,
            startIndex: startIndex,
            count: count,
            isDesc: isDesc);
    }

    // 获取所有资源的元数据（名称、大小、时间），避免加载实际的二进制数据爆内存
    public async Task<List<AssetMetadata>> GetAllAssetsMetadataAsync()
    {
        await Init();

        // 核心技巧：使用 length(Data) 直接在数据库层获取二进制列的长度，绝不提取实际数据
        string sql = @"
            SELECT 
                FileName, 
                length(Data) AS FileSize, 
                LastModified 
            FROM WikiAsset 
            ORDER BY LastModified DESC"; // 按照修改时间倒序排，或者改成 ORDER BY FileName ASC

        return await _db.QueryAsync<AssetMetadata>(sql);
    }

}


