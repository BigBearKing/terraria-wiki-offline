/**
 * Terraria Wiki 网页端通用脚本
 *
 * 该脚本运行在 MAUI 应用内嵌的 WebView 中，负责：
 * 1. 通过 iframeBridge 与 C# 原生代码通信（页面加载、历史记录、主题切换等）；
 * 2. 处理页面内的链接点击、鼠标侧键返回、图片查看等交互；
 * 3. 桌面端（非移动端）提供自定义右键菜单（复制文本/图片、打开源码页面）。
 */
(function () {
    // 导航版本号：每次发起导航都会自增。
    // 用于丢弃过期导航的异步结果，避免快速连续点击时旧页面覆盖新页面。
    let navigationVersion = 0;

    /**
     * 调用 C# 原生方法（异步）。
     * @param {string} method C# 侧注册的方法名
     * @param {*} [data] 传给 C# 的参数
     * @returns {Promise<string>} C# 返回的字符串结果
     */
    function callCSharpAsync(method, data) {
        return window.iframeBridge.callCSharpAsync(method, data);
    }

    let localization = {};
    let lastModifiedValue = "";

    function t(key, fallback) {
        return localization[key] || fallback;
    }

    async function loadLocalization() {
        try {
            const json = await callCSharpAsync("GetIframeLocalization", "");
            localization = json ? JSON.parse(json) : {};
        } catch (error) {
            console.warn('Failed to load iframe localization:', error);
            localization = {};
        }
    }

    function refreshLocalizedUi(config) {
        const contextMenu = document.getElementById('custom-context-menu');
        if (contextMenu) {
            contextMenu.querySelector('#menu-copy').textContent = t('Web.Copy', 'Copy');
            contextMenu.querySelector('#menu-new-tab').textContent = t('Web.OpenInNewTab', 'Open in new tab');
            contextMenu.querySelector('#menu-open-source').textContent = t('Web.OpenOriginal', 'Open original');
        }

        const lastModified = document.getElementById('footer-info-lastmod');
        if (lastModified && lastModifiedValue) {
            lastModified.textContent = (config?.lastModifiedPrefix || t('Web.LastEdited', 'This page was last edited on ')) + lastModifiedValue;
        }
    }

    /**
     * 开始一次新的导航并使导航版本号自增。
     * @returns {number} 本次导航的版本号
     */
    function beginNavigation() {
        navigationVersion += 1;
        return navigationVersion;
    }

    /**
     * 判断给定的版本号是否为最新导航，若不是则说明导航已被更新导航取代。
     * @param {number} version 发起导航时记录的版本号
     * @returns {boolean} 是否为当前有效的导航
     */
    function isCurrentNavigation(version) {
        return version === navigationVersion;
    }

    /**
     * 脚本入口：读取 URL 参数、注册 C# 消息处理器、绑定页面交互，最后加载首页。
     * @param {object} config 配置对象（由各平台页面传入）
     */
    async function start(config) {
        // 从 URL 查询参数中读取初始主题与设备类型
        const urlParams = new URLSearchParams(window.location.search);
        const initialTheme = urlParams.get('theme');
        const isMobile = urlParams.get('isMobile');
        const initialZoom = Number.parseInt(urlParams.get('zoom') || '100', 10);
        applyWikiZoom(initialZoom);

        // 应用初始主题（若 URL 中指定了 theme 参数）
        if (initialTheme === "dark") {
            changeTheme('True');
        } else if (initialTheme === "light") {
            changeTheme('False');
        } else if (initialTheme === "original") {
            changeTheme('Original');
        }

        await loadLocalization();
        ensureCommonUI(); // 注入公共 UI（右键菜单结构、公共样式）
        refreshLocalizedUi(config);

        window.pageTitle = null; // 当前页面标题，初始为空
        registerHandlers(config); // 注册 C# -> JS 的消息处理器
        bindNavigation(config);   // 绑定链接点击、鼠标侧键等导航交互
        window.addEventListener('hashchange', expandCollapsiblesForHash);

        // 仅桌面端启用自定义右键菜单
        if (isMobile === "False") {
            initContextMenu(config);
        }

        // 加载首页（redirect 内部会发起导航并渲染页面）
        redirect(config.homePage, config).catch(error => console.error('Failed to load wiki page:', error));
    }

    /**
     * 注册 C# 原生代码调用的消息处理器（C# -> JS 方向）。
     * @param {object} config 配置对象
     */
    /**
     * 解析 C# 传来的缩放值。
     * 宿主 hostBridge.sendToIframe 会把参数再 JSON 序列化一次，因此这里可能收到
     * 数字 125、"125" 或双重编码的 "\"125\""，三种都要能解出数值。
     * @param {*} value 原始参数
     * @returns {number} 无法解析时返回 NaN
     */
    function parseZoomValue(value) {
        if (typeof value === 'number') return value;
        if (typeof value !== 'string') return Number.NaN;
        let text = value.trim();
        if (text.startsWith('"') && text.endsWith('"')) {
            try { text = JSON.parse(text); } catch (error) { /* 保持原样继续尝试 */ }
        }
        return Number.parseInt(text, 10);
    }

    function applyWikiZoom(value) {
        const zoom = Number.isFinite(value) ? Math.min(200, Math.max(50, value)) : 100;
        document.documentElement.style.zoom = `${zoom}%`;
    }

    function registerHandlers(config) {
        window.iframeBridge.registerHandler("SetZoom", (value) => {
            applyWikiZoom(parseZoomValue(value));
            return null;
        });

        window.iframeBridge.registerHandler("SetLocalization", (json) => {
            try {
                localization = typeof json === 'string' ? JSON.parse(json) : (json || {});
            } catch (error) {
                console.warn('Failed to apply iframe localization:', error);
            }
            refreshLocalizedUi(config);
            config.refresh();
            return null;
        });

        // 跳转到指定词条页面（msg 为词条标题）
        window.iframeBridge.registerHandler("GotoPage", async (msg) => {
            await gotoPage(msg, config);
            return null;
        });

        // 返回历史中的某一页：msg 为 JSON 字符串，包含 Title（标题）与 Position（滚动位置）
        window.iframeBridge.registerHandler("BackToPage", async (msg) => {
            const args = JSON.parse(msg);
            await backToPage(args.title, args.position, config);
            return null;
        });

        // 返回首页并滚到顶部（优先命中 Keep-Alive 池秒开）
        window.iframeBridge.registerHandler("BackHome", async () => {
            await backToPage(config.homePage, 0, config);
            return null;
        });

        // 平滑滚动到页面顶部
        window.iframeBridge.registerHandler("ToTop", () => {
            window.scrollTo({ top: 0, left: 0, behavior: 'smooth' });
            return null;
        });

        // 切换深色/浅色主题（参数为 "True"/"False"）
        window.iframeBridge.registerHandler("ChangeTheme", (isDarkTheme) => {
            changeTheme(isDarkTheme);
            return null;
        });

        // 清空页面正文与 Keep-Alive 池（例如刷新或切换 Wiki 时调用）
        window.iframeBridge.registerHandler("ClearPage", () => {
            beginNavigation();
            clearPagePool();
            return null;
        });
    }

    /**
     * 绑定页面内的导航交互：链接点击与鼠标侧键返回。
     * @param {object} config 配置对象
     */
    function bindNavigation(config) {
        // 禁止 WebView 中除复制、粘贴和查找之外的 Ctrl/Alt 浏览器快捷键。
        document.addEventListener('keydown', function (e) {
            const key = e.key.toLowerCase();
            const isAllowedCtrlShortcut = e.ctrlKey && !e.altKey && !e.metaKey && !e.shiftKey
                && (key === 'c' || key === 'v' || key === 'f');

            if ((e.ctrlKey || e.altKey) && !isAllowedCtrlShortcut) {
                e.preventDefault();
            }
        }, { capture: true });

        document.addEventListener('wheel', function (e) {
            if (e.ctrlKey) {
                e.preventDefault();
            }
        }, { capture: true, passive: false });

        // 处理所有链接点击
        document.addEventListener('click', function (e) {
            const targetLink = e.target.closest('a');
            console.log('点击了',targetLink);
            if (targetLink) {
                // 点击缩略图（thumb）中的图片链接 -> 打开图片查看器
                // 注意：thumbcaption 说明文字里的普通文本链接（无 <img>）不属于图片，
                // 不应被劫持，应继续走下方正常的站内跳转逻辑
                if (targetLink.closest("div.thumb") && targetLink.querySelector('img')) {
                    openThumb(targetLink);
                    return;
                }

                // 配置允许时：点击图片链接 -> 打开图片查看器
                if (config.openImageLinks && targetLink.classList.contains('image') && targetLink.querySelector('img')) {
                    e.preventDefault();
                    openThumb(targetLink);
                    return;
                }

                const wikiTitle = targetLink.getAttribute('data-wiki');
                const href = targetLink.getAttribute('href') || '';
                // 外链 -> 交给 C# 用系统浏览器打开
                if (href.startsWith('http')) {
                    e.preventDefault();
                    callCSharpAsync("OpenExternalWebsite", href);
                    return;
                }
                // 带 data-wiki 属性的站内链接 -> 应用内跳转
                if (wikiTitle && !href) {
                    gotoPage(wikiTitle, config);
                }
            }
        });

        // 鼠标侧键（前进/后退键）按下 -> 通知 C# 执行返回操作
        document.addEventListener('mouseup', function (e) {
            if (e.button === 3 || e.button === 4) {
                e.preventDefault();
                callCSharpAsync("WikiBackAsync", "");
            }
        });
    }

    // ============================================================
    // 10 页智能 Keep-Alive 池 + 虚拟主机 /_page 直传
    // - 同一规范词条只保留 1 个 DOM 实体（不同标签/历史共用同一实体，按位置跳转）
    // - 上限 10 页：所有已打开标签的当前页受保护不被淘汰，剩余槽位按 LRU 缓存历史/前进页
    // ============================================================
    const MAX_KEEP_ALIVE_PAGES = 10;
    const pagePool = new Map();
    let activePoolEntry = null;
    let poolClock = 0;
    let pinnedTabTitles = new Set();

    function updatePinnedTitles(list) {
        if (Array.isArray(list)) {
            pinnedTabTitles = new Set(list.filter(Boolean));
        }
    }

    function clearPagePool() {
        cleanupWideTableHandlers();
        pagePool.clear();
        activePoolEntry = null;
        const container = document.getElementById("mw-content-text");
        if (container) container.innerHTML = "";
    }

    function evictPoolIfNeeded(protectedTitle) {
        while (pagePool.size > MAX_KEEP_ALIVE_PAGES) {
            let victimKey = null;
            let victimTime = Infinity;

            // 优先淘汰「不在任何打开标签的当前页」中最久未使用的历史页
            for (const [key, entry] of pagePool.entries()) {
                if (key === protectedTitle || pinnedTabTitles.has(key)) continue;
                if (entry.lastUsedAt < victimTime) {
                    victimTime = entry.lastUsedAt;
                    victimKey = key;
                }
            }

            // 极端兜底：如果全部都在保护列表中，淘汰除当前页外最久未使用的
            if (victimKey === null) {
                for (const [key, entry] of pagePool.entries()) {
                    if (key === protectedTitle) continue;
                    if (entry.lastUsedAt < victimTime) {
                        victimTime = entry.lastUsedAt;
                        victimKey = key;
                    }
                }
            }

            if (victimKey === null) break;
            const victim = pagePool.get(victimKey);
            pagePool.delete(victimKey);
            if (victim && victim.el && victim.el.parentNode) {
                victim.el.remove();
            }
        }
    }

    function applyPageChrome(title, lastModified, config) {
        window.pageTitle = title;
        document.getElementById(config.headingId).textContent = title;
        lastModifiedValue = lastModified;
        document.getElementById("footer-info-lastmod").textContent =
            (config.lastModifiedPrefix || t('Web.LastEdited', 'This page was last edited on ')) + lastModified;

        const isHomePage = title === config.homePage;
        if (config.homePageClass) {
            document.body.classList.toggle(config.homePageClass, isHomePage);
        }

        const homeHeading = document.getElementById(config.homeHeadingId || config.headingId);
        if (isHomePage) {
            homeHeading.setAttribute("style", "display:none");
        } else {
            homeHeading.removeAttribute("style");
        }
    }

    function activatePoolEntry(entry, config) {
        if (activePoolEntry && activePoolEntry !== entry) {
            activePoolEntry.el.classList.add('wiki-slot-hidden');
        }
        entry.el.classList.remove('wiki-slot-hidden');
        entry.lastUsedAt = ++poolClock;
        activePoolEntry = entry;
        applyPageChrome(entry.title, entry.lastModified, config);
    }

    function notifyPageActivatedBackground(title) {
        callCSharpAsync("NotifyPageActivated", title)
            .then(json => {
                if (!json) return;
                try { updatePinnedTitles(JSON.parse(json)); } catch (e) { /* 忽略 */ }
            })
            .catch(() => { /* 忽略 */ });
    }

    async function fetchPageDirect(rawTitle) {
        const response = await fetch(`/_page/${encodeURIComponent(rawTitle)}`, { cache: 'no-store' });
        if (!response.ok) return null;
        const text = await response.text();
        const nl = text.indexOf('\n');
        if (nl < 0) return null;
        const meta = JSON.parse(text.slice(0, nl));
        const content = text.slice(nl + 1);
        return {
            title: meta.title,
            anchor: meta.anchor || null,
            lastModified: meta.lastModified || '',
            pinnedTitles: meta.pinnedTitles || [],
            content
        };
    }

    async function fetchEmbedDirect(rawTitle) {
        const response = await fetch(`/_embed/${encodeURIComponent(rawTitle)}`, { cache: 'no-store' });
        if (!response.ok) return null;
        const text = await response.text();
        const nl = text.indexOf('\n');
        if (nl < 0) return null;
        const meta = JSON.parse(text.slice(0, nl));
        const content = text.slice(nl + 1);
        return {
            title: meta.title,
            anchor: meta.anchor || null,
            content
        };
    }

    /**
     * 离线还原原版 MediaWiki:Gadget-ajax.js / Common.js 的 Template:Ajax（table.ajax）功能：
     * - 移除「需要启用 JavaScript」的 .nojs-message 提示；
     * - 在表头右侧或 .showLinkHere 处生成加载按钮；
     * - 点击后从本地虚拟主机 /_embed/<sourceTitle> 离线加载目标词条正文，
     *   自动剔除 .ajaxHide、处理 data-ajax-remove-terraria-class，并初始化内嵌内容中的折叠/宽表/交互；
     * - 加载完成后提供 [查看页面]（应用内跳转）与 [隐藏]/[显示] 切换。
     */
    function initAjaxTables(root, config) {
        const scope = root || activePoolEntry?.el || document;
        const tables = scope.querySelectorAll('table.ajax');
        if (!tables.length) return;

        tables.forEach((table, idx) => {
            if (table.dataset.ajaxInitialized === 'true') return;
            table.dataset.ajaxInitialized = 'true';
            if (!table.id) table.id = `ajaxTable${idx}`;

            table.querySelectorAll('.nojs-message').forEach(el => el.remove());

            const firstTh = table.querySelector('th');
            const headerLinks = document.createElement('span');
            headerLinks.className = 'ajax-header-links';
            headerLinks.style.float = 'right';
            if (firstTh) {
                firstTh.appendChild(headerLinks);
            }

            const cell = table.querySelector('td');
            if (!cell) return;

            if (cell.parentElement) {
                cell.parentElement.style.display = '';
            }

            let needLink = true;
            if (cell.classList.contains('showLinkHere')) {
                const oldHtml = cell.innerHTML;
                const replaced = oldHtml.replace(
                    /\[link\](.*?)\[\/link\]/,
                    '<a href="javascript:;" class="ajax-load-link">$1</a>'
                );
                if (replaced !== oldHtml) {
                    cell.innerHTML = replaced;
                    needLink = false;
                }
            }

            if (needLink && firstTh) {
                const link = document.createElement('a');
                link.href = 'javascript:;';
                link.className = 'ajax-load-link';
                link.textContent = t('Web.AjaxShowData', 'show data');
                headerLinks.append(document.createTextNode('['), link, document.createTextNode(']'));
            }

            const removeTerrariaRaw = table.getAttribute('data-ajax-remove-terraria-class');
            const removeTerrariaClass = removeTerrariaRaw !== null &&
                removeTerrariaRaw !== '' &&
                removeTerrariaRaw.toLowerCase() !== 'false' &&
                removeTerrariaRaw !== '0';

            const loadTriggers = new Set();
            table.querySelectorAll('.ajax-load-link').forEach(el => {
                if (el.tagName === 'A') {
                    loadTriggers.add(el);
                } else if (el.parentElement && el.parentElement.tagName === 'A') {
                    loadTriggers.add(el.parentElement);
                } else {
                    loadTriggers.add(el);
                }
            });

            let loading = false;
            const handleLoadClick = async (event) => {
                event.preventDefault();
                event.stopPropagation();
                if (loading) return;

                let sourceTitle = table.getAttribute('data-ajax-source-page');
                if (!sourceTitle) {
                    const fallbackLink = table.querySelector('a[data-wiki]');
                    sourceTitle = fallbackLink?.getAttribute('data-wiki') || '';
                }
                if (!sourceTitle) {
                    cell.textContent = t('Web.AjaxError', 'Unable to load table; the source article for it might not exist.');
                    return;
                }

                loading = true;
                cell.textContent = t('Web.AjaxWait', 'Please wait, the content is being loaded...');

                try {
                    const data = await fetchEmbedDirect(sourceTitle);
                    if (!data || !data.content) {
                        cell.textContent = t('Web.AjaxError', 'Unable to load table; the source article for it might not exist.');
                        loading = false;
                        return;
                    }

                    cell.innerHTML = data.content;
                    cell.querySelectorAll('.ajaxHide').forEach(el => el.remove());
                    if (removeTerrariaClass) {
                        cell.querySelectorAll('.terraria:not(.ajaxForceTerraria)')
                            .forEach(el => el.classList.remove('terraria'));
                    }

                    // 递归初始化内嵌正文中的折叠块、嵌套 AJAX 表格与页面交互
                    initCollapsibles(cell);
                    initAjaxTables(cell, config);
                    if (config && typeof config.refresh === 'function') {
                        config.refresh();
                    }
                    if (typeof window.renderWikiMath === 'function') {
                        window.renderWikiMath(cell);
                    }
                    refreshWideTables(cell);

                    if (firstTh) {
                        const resolvedTitle = data.title || sourceTitle;
                        headerLinks.textContent = '';

                        const viewLink = document.createElement('a');
                        viewLink.href = 'javascript:;';
                        viewLink.textContent = t('Web.AjaxView', 'view');
                        viewLink.addEventListener('click', (e) => {
                            e.preventDefault();
                            e.stopPropagation();
                            gotoPage(resolvedTitle, config);
                        });

                        let shown = true;
                        const toggleLink = document.createElement('a');
                        toggleLink.href = 'javascript:;';
                        toggleLink.textContent = t('Web.AjaxHide', 'hide');
                        toggleLink.addEventListener('click', (e) => {
                            e.preventDefault();
                            e.stopPropagation();
                            shown = !shown;
                            cell.style.display = shown ? '' : 'none';
                            toggleLink.textContent = shown
                                ? t('Web.AjaxHide', 'hide')
                                : t('Web.AjaxShow', 'show');
                            if (shown) {
                                requestAnimationFrame(() => refreshWideTables(cell));
                            }
                        });

                        headerLinks.append(
                            document.createTextNode('['),
                            viewLink,
                            document.createTextNode(']\u00A0['),
                            toggleLink,
                            document.createTextNode(']')
                        );
                    }
                } catch (error) {
                    console.error('Failed to load AJAX embedded page:', sourceTitle, error);
                    cell.textContent = t('Web.AjaxError', 'Unable to load table; the source article for it might not exist.');
                    loading = false;
                }
            };

            loadTriggers.forEach(trigger => {
                trigger.addEventListener('click', handleLoadClick);
            });
        });
    }

    /**
     * 跳转到指定词条：优先命中 10 页 Keep-Alive 池秒开，未命中则走虚拟主机 /_page 单次直传。
     */
    async function gotoPage(title, config, navigationId = beginNavigation()) {
        const navStart = performance.now();
        const args = {
            title: window.pageTitle,
            position: window.pageYOffset
        };

        const hashIndex = title.indexOf('#');
        const baseTitle = hashIndex >= 0 ? title.slice(0, hashIndex) : title;
        const rawAnchor = hashIndex >= 0 ? title.slice(hashIndex + 1) : null;

        // 快路径：直接命中 Keep-Alive 池（同一页面只保留 1 个实体，0ms 切换）
        const cachedEntry = pagePool.get(baseTitle);
        if (cachedEntry) {
            activatePoolEntry(cachedEntry, config);
            window.scrollTo({ top: 0, left: 0, behavior: 'instant' });
            if (rawAnchor) {
                const element = document.getElementById(rawAnchor);
                if (element) element.scrollIntoView({ behavior: "smooth" });
            }
            window.parent.postMessage({ type: "event", method: "IframePageReady", data: null }, '*');
            notifyPageActivatedBackground(cachedEntry.title);

            requestAnimationFrame(() => {
                if (!isCurrentNavigation(navigationId)) return;
                const totalMs = performance.now() - navStart;
                console.log(`[WikiPerf] ${cachedEntry.title} [池命中 ${pagePool.size}/${MAX_KEEP_ALIVE_PAGES}] | 总耗时: ${totalMs.toFixed(1)}ms`);
            });

            if (isCurrentNavigation(navigationId)) {
                callCSharpAsync("SaveToTabHistory", JSON.stringify(args));
            }
            return;
        }

        // 未命中池：单次 /_page 直传完成「查重定向 + 拆锚点 + 取正文」
        const loaded = await redirect(title, config, navigationId, navStart);
        if (loaded == null || !isCurrentNavigation(navigationId)) return;

        window.scrollTo({ top: 0, left: 0, behavior: 'instant' });
        const targetAnchor = loaded.anchor || rawAnchor;
        if (targetAnchor) {
            const element = document.getElementById(targetAnchor);
            if (element) {
                element.scrollIntoView({ behavior: "smooth" });
            }
        }

        if (isCurrentNavigation(navigationId)) {
            callCSharpAsync("SaveToTabHistory", JSON.stringify(args));
        }
    }

    /**
     * 返回历史中的某一页或切换标签：命中 Keep-Alive 池直接显隐并精准恢复滚动位置。
     */
    async function backToPage(title, position, config, navigationId = beginNavigation()) {
        const navStart = performance.now();
        const cachedEntry = pagePool.get(title);
        if (cachedEntry) {
            activatePoolEntry(cachedEntry, config);
            window.scrollTo({ top: position || 0, left: 0, behavior: 'instant' });
            window.parent.postMessage({ type: "event", method: "IframePageReady", data: null }, '*');
            notifyPageActivatedBackground(cachedEntry.title);

            requestAnimationFrame(() => {
                if (!isCurrentNavigation(navigationId)) return;
                const totalMs = performance.now() - navStart;
                console.log(`[WikiPerf] ${cachedEntry.title} [池命中 ${pagePool.size}/${MAX_KEEP_ALIVE_PAGES}] | 总耗时: ${totalMs.toFixed(1)}ms`);
            });
            return;
        }

        const loaded = await redirect(title, config, navigationId, navStart);
        if (loaded == null || !isCurrentNavigation(navigationId)) return;

        // 兜底：若该页已被淘汰出 10 页池且需要恢复非零滚动位置，临时放开 content-visibility 一帧以算准真实高度
        if (position > 0) {
            document.documentElement.classList.add('wiki-find-measuring');
            window.scrollTo({ top: position, left: 0, behavior: 'instant' });
            requestAnimationFrame(() => {
                document.documentElement.classList.remove('wiki-find-measuring');
            });
        } else {
            window.scrollTo({ top: 0, left: 0, behavior: 'instant' });
        }
    }

    /**
     * 核心渲染函数：走虚拟主机 /_page 直传取正文，并挂载到 Keep-Alive 池槽位中。
     */
    async function redirect(title, config, navigationId = beginNavigation(), navStart = performance.now()) {
        const tFetchStart = performance.now();
        const result = await fetchPageDirect(title);
        if (result == null || !isCurrentNavigation(navigationId)) return null;
        const tAfterFetch = performance.now();

        updatePinnedTitles(result.pinnedTitles);

        // 去重：若重定向后的规范标题已经在池中，直接复用已有 DOM 实体，不重复创建
        const existingEntry = pagePool.get(result.title);
        if (existingEntry) {
            activatePoolEntry(existingEntry, config);
            window.parent.postMessage({ type: "event", method: "IframePageReady", data: null }, '*');
            requestAnimationFrame(() => {
                if (!isCurrentNavigation(navigationId)) return;
                const totalMs = performance.now() - navStart;
                console.log(`[WikiPerf] ${existingEntry.title} [重定向池命中 ${pagePool.size}/${MAX_KEEP_ALIVE_PAGES}] | 总耗时: ${totalMs.toFixed(1)}ms (fetch: ${(tAfterFetch - tFetchStart).toFixed(1)}ms)`);
            });
            return result;
        }

        const container = document.getElementById("mw-content-text");
        const slotEl = document.createElement("div");
        slotEl.className = "wiki-page-slot";
        slotEl.dataset.wikiPage = result.title;
        slotEl.innerHTML = result.content;
        const tAfterInnerHtml = performance.now();

        const entry = {
            title: result.title,
            el: slotEl,
            lastModified: result.lastModified,
            lastUsedAt: ++poolClock
        };
        pagePool.set(result.title, entry);
        container.appendChild(slotEl);
        activatePoolEntry(entry, config);

        // 先初始化可折叠元素与内嵌 AJAX 表格，再执行页面刷新脚本
        initCollapsibles();
        initAjaxTables(slotEl, config);
        const tAfterCollapse = performance.now();
        config.refresh();
        const tAfterRefresh = performance.now();

        evictPoolIfNeeded(result.title);
        window.parent.postMessage({ type: "event", method: "IframePageReady", data: null }, '*');

        const fetchMs = tAfterFetch - tFetchStart;
        const innerHtmlMs = tAfterInnerHtml - tAfterFetch;
        const collapseMs = tAfterCollapse - tAfterInnerHtml;
        const refreshMs = tAfterRefresh - tAfterCollapse;
        const sizeKb = ((result.content?.length || 0) / 1024).toFixed(1);
        const pageLabel = result.title;
        requestAnimationFrame(() => {
            if (!isCurrentNavigation(navigationId)) return;
            const tPaint = performance.now();
            const paintMs = tPaint - tAfterRefresh;
            const totalMs = tPaint - navStart;
            console.log(
                `[WikiPerf] ${pageLabel} (${sizeKb} KB) [池 ${pagePool.size}/${MAX_KEEP_ALIVE_PAGES}] | 总耗时: ${totalMs.toFixed(1)}ms ` +
                `(fetch直传: ${fetchMs.toFixed(1)}ms, innerHTML: ${innerHtmlMs.toFixed(1)}ms, ` +
                `折叠: ${collapseMs.toFixed(1)}ms, 刷新: ${refreshMs.toFixed(1)}ms, 首帧绘制: ${paintMs.toFixed(1)}ms)`
            );
        });
        return result;
    }

    /**
     * 用 Viewer（viewerjs）以弹窗形式打开图片查看器。
     * @param {HTMLElement} thumb 缩略图链接（<a>）元素
     */
    function openThumb(thumb) {
        const img = thumb.querySelector('img');
        if (!img) return;

        const viewer = new Viewer(img, {
            inline: false,   // 非内嵌模式，使用弹窗预览
            button: true,    // 显示关闭按钮
            navbar: false,   // 不显示底部缩略图导航栏
            title: true,     // 显示标题
            toolbar: false,  // 不显示顶部工具栏
            backdrop: true,  // 点击遮罩可关闭
            zoomRatio: 0.3,  // 每次滚轮/按钮缩放的倍率
            hidden: function () {
                viewer.destroy(); // 关闭后销毁实例，避免内存泄漏
            },
        });

        viewer.show();
    }

    /**
     * 切换深色/浅色主题：通过给 <html> 添加 light/dark 类实现。
     * @param {string|boolean} isDarkTheme 是否深色（"True"/"False" 或布尔值）
     */
    function changeTheme(isDarkTheme) {
        const root = document.documentElement;
        const raw = String(isDarkTheme ?? "").trim().toLowerCase();
        if (raw === "original") {
            root.classList.remove("dark", "light", "view-dark", "view-light", "skin-theme-clientpref-night", "skin-theme-clientpref-day");
            window.dispatchEvent(new CustomEvent("wiki-theme-changed", { detail: { mode: "original", isDark: false } }));
            return;
        }
        const isDark = isDarkTheme === true || raw === "true";
        if (isDark) {
            root.classList.remove("light", "view-light", "skin-theme-clientpref-day");
            root.classList.add("dark", "view-dark", "skin-theme-clientpref-night");
        } else {
            root.classList.remove("dark", "view-dark", "skin-theme-clientpref-night");
            root.classList.add("light", "view-light", "skin-theme-clientpref-day");
        }
        window.dispatchEvent(new CustomEvent("wiki-theme-changed", { detail: { mode: isDark ? "dark" : "light", isDark } }));
    }

    /**
     * 注入所有 wiki 页面共用的 UI 元素与样式。
     *
     * 原先这些内容（自定义右键菜单的 HTML 结构，以及滚动条、
     * Viewer 动画、右键菜单等公共 CSS）在各站点的 index.html 中重复出现，
     * 现统一由本函数动态创建，保证所有页面外观与行为一致。
     */
    function ensureCommonUI() {
        // ---- 自定义右键菜单结构（仅桌面端使用，initContextMenu 中绑定行为）----
        if (!document.getElementById("custom-context-menu")) {
            const menu = document.createElement("div");
            menu.id = "custom-context-menu";
            menu.className = "hidden-menu";

            const copyItem = document.createElement("div");
            copyItem.className = "menu-item";
            copyItem.id = "menu-copy";
            copyItem.textContent = t('Web.Copy', 'Copy');

            const openNewTabItem = document.createElement("div");
            openNewTabItem.className = "menu-item";
            openNewTabItem.id = "menu-new-tab";
            openNewTabItem.textContent = t('Web.OpenInNewTab', 'Open in new tab');

            const openSourceItem = document.createElement("div");
            openSourceItem.className = "menu-item";
            openSourceItem.id = "menu-open-source";
            openSourceItem.textContent = t('Web.OpenOriginal', 'Open original');

            menu.appendChild(copyItem);
            menu.appendChild(openNewTabItem);
            menu.appendChild(openSourceItem);
            document.body.appendChild(menu);
        }

        // ---- 公共样式：只注入一次，避免重复 ----
        if (!document.getElementById("wiki-common-style")) {
            const style = document.createElement("style");
            style.id = "wiki-common-style";
            style.textContent = `
            /* 关掉 iOS 的"文本自动放大"（text autosizing）：它是按文本块逐个做启发式判断的，
               横竖屏切换时会重新判定一遍 —— 表现就是转屏后同样字号的文字有的被放大、有的不动，
               而且之后用 html 的 zoom 缩放也追不平（两边已经被放到了不同的基准上）。
               宿主 index.html 那边 base.css 早就给主文档写了 100%，但 iframe 里这套样式
               （vendor 的 vector.css / common.css）只有 Calamity 那个 wiki 写了，其余几个
               都会中招，所以在公共样式里统一补上。text-size-adjust 是继承属性，写在 html 上
               就够，body 再写一遍是兜底。 */
            html, body {
                -webkit-text-size-adjust: 100%;
                text-size-adjust: 100%;
            }

            body {
                padding-right: 0 !important;
            }

            /* 覆盖 Viewer.js 全局的形变/缩放动画速度 */
            .viewer-transition {
                transition: all 0.15s !important;
                /* 默认通常是 0.3s，数值越小越快 */
            }

            /* 覆盖 Viewer.js 背景和遮罩层的淡入淡出速度 */
            .viewer-fade {
                transition: opacity 0.15s !important;
            }

            .mclist {
                overflow-y: hidden;
            }

            .wiki-slot-hidden {
                display: none !important;
            }

            /* 窄屏（≤720px）取消右侧浮动盒子挤压文字（原 8 份 app.js 的 fixMobileFloating JS 逻辑改由纯 CSS 处理） */
            @media (max-width: 720px) {
                .mw-parser-output .infobox,
                .mw-parser-output .tright,
                .mw-parser-output .floatright,
                .mw-parser-output figure[class*="float-right"] {
                    float: none !important;
                    margin-left: 0 !important;
                    width: fit-content;
                }
            }

            /* 跳过视口外顶层块级内容（含 div/table/ul/ol/section）的样式计算、布局与绘制，
               排除浮动元素（infobox/tright/floatright/thumb 等）及含 handy-scroll 的宽表容器
               （content-visibility: auto 隐式创建 layout/paint containment，会截获 handy-scroll 的 position: fixed 使其无法吸底）。 */
            .mw-parser-output > div:not(.infobox):not(.tright):not(.floatright):not(.tleft):not(.floatleft):not(.thumb):not(.toc):not(.table-wide):not(.crafting-tree),
            .mw-parser-output > table:not(.infobox),
            .mw-parser-output > ul,
            .mw-parser-output > ol,
            .mw-parser-output > section {
                content-visibility: auto;
                contain-intrinsic-size: auto 240px;
            }

            .mw-parser-output > div:has(handy-scroll),
            .mw-parser-output > .table-wide,
            .mw-parser-output > .crafting-tree {
                content-visibility: visible !important;
            }

            /* 页内查找收集文本 / 恢复滚动位置期间临时放开当前可见槽位，防止漏掉屏外文本 */
            html.wiki-find-measuring .wiki-page-slot:not(.wiki-slot-hidden) .mw-parser-output > div,
            html.wiki-find-measuring .wiki-page-slot:not(.wiki-slot-hidden) .mw-parser-output > table,
            html.wiki-find-measuring .wiki-page-slot:not(.wiki-slot-hidden) .mw-parser-output > ul,
            html.wiki-find-measuring .wiki-page-slot:not(.wiki-slot-hidden) .mw-parser-output > ol,
            html.wiki-find-measuring .wiki-page-slot:not(.wiki-slot-hidden) .mw-parser-output > section {
                content-visibility: visible !important;
            }

            /* 1. 基础宽度 - 稍微收窄一点，显得更精致 */
            ::-webkit-scrollbar {
                width: 6px;
                height: 6px;
            }

            /* 2. 轨道 - 保持完全透明 */
            ::-webkit-scrollbar-track {
                background: transparent;
            }

            /* 3. 滑块 - 使用半透明色，确保在深色/浅色背景下都能"透"出来 */
            ::-webkit-scrollbar-thumb {
                background-color: rgba(128, 128, 128, 0.3);
                border-radius: 999px;
                transition: background-color 0.2s;
            }

            /* 4. 悬停状态 - 宽度不变，但颜色加深，增加互动反馈 */
            ::-webkit-scrollbar-thumb:hover {
                background-color: rgba(128, 128, 128, 0.5);
            }

            /* 自定义右键菜单基础样式 */
            #custom-context-menu {
                position: fixed;
                background: #ffffff;
                border-radius: 6px;
                box-shadow: 0 4px 12px rgba(0, 0, 0, 0.15);
                z-index: 100000;
                min-width: 140px;
                padding: 4px 0;
                /* 用 opacity + visibility 实现淡入淡出：
                   visibility 支持过渡，会在淡出动画结束后才真正隐藏，
                   淡入时立即可见再配合 opacity 过渡，避免 display 切换无动画 */
                opacity: 0;
                visibility: hidden;
                transition: opacity 0.08s ease, visibility 0.08s ease;
                font-family: inherit;
            }

            /* 显示菜单的状态 */
            #custom-context-menu.show-menu {
                opacity: 1;
                visibility: visible;
            }

            /* 菜单项样式 */
            .menu-item {
                padding: 6px 16px;
                font-size: 14px;
                color: #333;
                cursor: pointer;
                transition: background-color 0.1s;
            }

            .menu-item:hover {
                background-color: #f0f0f0;
            }


            /* ---- 深色模式 (dark theme) 适配 ---- */
            html.dark #custom-context-menu {
                background: #2b2b2b;
                border-color: #444;
                box-shadow: 0 4px 12px rgba(0, 0, 0, 0.5);
            }

            html.dark .menu-item {
                color: #eee;
            }

            html.dark .menu-item:hover {
                background-color: #3a3a3a;
            }

            html.dark .menu-divider {
                background-color: #444;
            }

            /* ---- MediaWiki 可折叠元素（jquery.makeCollapsible.styles）----
               放入最低层 @layer mw-defaults，确保既兼容未分层老站，又不会压穿
               通用阅读壳 @layer site-styles 中的自定义折叠箭头/隐藏括号规则。 */
            @layer mw-defaults {
                .mw-collapsible-toggle {
                    float: right;
                    -webkit-user-select: none;
                    user-select: none;
                    cursor: pointer;
                }

                .mw-collapsible-toggle-default {
                    -webkit-appearance: none;
                    appearance: none;
                    background: none;
                    margin: 0;
                    padding: 0;
                    border: 0;
                    font: inherit;
                    cursor: pointer;
                }

                .mw-collapsible-toggle-default .mw-collapsible-text {
                    /* 依次回退到各 wiki 自己的链接色变量，都没有则继承 */
                    color: var(--color-link, var(--wiki-content-link-color, var(--theme-link-color, inherit)));
                    text-decoration: none;
                }

                .mw-collapsible-toggle-default .mw-collapsible-text:hover,
                .mw-collapsible-toggle-default .mw-collapsible-text:active {
                    text-decoration: underline;
                }

                .mw-collapsible-toggle-default::before {
                    content: '[';
                }

                .mw-collapsible-toggle-default::after {
                    content: ']';
                }

                .mw-customtoggle {
                    cursor: pointer;
                }

                caption .mw-collapsible-toggle {
                    float: none;
                }
            }
            `;
            document.head.appendChild(style);
        }
    }

    // ============================================================
    // 可折叠元素（mw-collapsible）
    //
    // 原生 JS 移植版，逐函数对应 MediaWiki 核心模块 jquery.makeCollapsible
    // (REL1_43)，只是把 jQuery 操作换成 DOM API：
    //   https://gerrit.wikimedia.org/r/plugins/gitiles/mediawiki/core/+/refs/heads/REL1_43/resources/src/jquery/jquery.makeCollapsible.js
    // 入口与官方一致：mediawiki.page.ready 里的
    //   $content.find('.mw-collapsible').makeCollapsible()
    //
    // 为什么要自己实现：折叠完全依赖 ResourceLoader 下发的核心 JS，
    // 离线包里既没有 ResourceLoader 也没有任何替代实现，于是
    // .mw-collapsible / .mw-collapsed 退化成惰性类名 ——
    // 没有 toggle 元素可点、没有事件、也没有任何隐藏样式。
    // ============================================================

    /** 查询单个元素。 */
    function qs(selector, root) {
        return (root || document).querySelector(selector);
    }

    /** 查询多个元素并返回真正的数组（便于 filter 等操作）。 */
    function qsa(selector, root) {
        return Array.prototype.slice.call((root || document).querySelectorAll(selector));
    }

    /** 取直接子元素中匹配选择器的那些（等价于 jQuery 的 "> sel"）。 */
    function directChildren(el, selector) {
        return Array.prototype.filter.call(el.children, function (child) {
            return child.matches(selector);
        });
    }

    /**
     * 在 root 中查找「预制」toggle。
     *
     * 对应官方选择器 `'> .mw-collapsible-toggle, .mw-collapsible-toggle-placeholder'`
     * —— 注意选择器列表里**只有第一项带 `>`**：
     *   · `.mw-collapsible-toggle`        只找**直接子元素**
     *   · `.mw-collapsible-toggle-placeholder`  在**全部后代**里找
     * 各 wiki 的模板正依赖第二点，例如 Terraria 的
     * `.ranger-navbox > .ranger-title > .mw-collapsible-toggle-placeholder`
     * 与 `.ranger-section > .ranger-header > .mw-collapsible-toggle-placeholder`，
     * 配套 CSS 也写成 `.ranger-navbox .ranger-header > .mw-collapsible-toggle`。
     *
     * @param {HTMLElement|HTMLElement[]} roots 一个或多个查找起点
     * @returns {HTMLElement|null}
     */
    function findToggle(roots) {
        const list = Array.isArray(roots) ? roots : [roots];
        let direct = null;
        let placeholder = null;
        list.forEach(function (root) {
            if (!root) return;
            if (!direct) {
                direct = Array.prototype.find.call(root.children, function (child) {
                    return child.classList.contains('mw-collapsible-toggle');
                }) || null;
            }
            if (!placeholder) {
                placeholder = root.querySelector('.mw-collapsible-toggle-placeholder');
            }
        });
        // 两者都存在时按文档顺序取靠前的（与官方 .first() 一致）
        if (direct && placeholder) {
            return (direct.compareDocumentPosition(placeholder) & Node.DOCUMENT_POSITION_FOLLOWING)
                ? direct
                : placeholder;
        }
        return direct || placeholder || null;
    }

    /** CSS.escape 兜底（把 id 拼成选择器时用）。 */
    function escapeSelector(value) {
        if (window.CSS && CSS.escape) return CSS.escape(value);
        return String(value).replace(/[^\w-]/g, '\\$&');
    }

    /** 是否中文页面：官方消息 collapsible-collapse / collapsible-expand 取页面内容语言。 */
    function isZhContent() {
        return (document.documentElement.getAttribute('lang') || 'en').toLowerCase().indexOf('zh') === 0;
    }

    /** 折叠时 toggle 上的文字（collapsible-collapse）。 */
    function collapsibleCollapseText() {
        return isZhContent() ? '折叠' : 'Collapse';
    }

    /** 展开时 toggle 上的文字（collapsible-expand）。 */
    function collapsibleExpandText() {
        return isZhContent() ? '展开' : 'Expand';
    }

    /**
     * 生成默认 toggle（官方 buildDefaultToggleLink）：
     * <button type="button" class="mw-collapsible-toggle mw-collapsible-toggle-default">
     *     <span class="mw-collapsible-text">折叠</span>
     * </button>
     * @param {string} text 初始文字（官方固定用 collapseText）
     * @returns {HTMLButtonElement}
     */
    function buildDefaultToggleLink(text) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'mw-collapsible-toggle mw-collapsible-toggle-default';
        const span = document.createElement('span');
        span.className = 'mw-collapsible-text';
        span.textContent = text;
        button.appendChild(span);
        return button;
    }

    /**
     * 真正展开/折叠容器内容（官方 toggleElement）。
     * @param {HTMLElement} collapsible .mw-collapsible 元素
     * @param {boolean} expand true 展开，false 折叠
     * @param {HTMLElement|null} defaultToggle 默认 toggle（表格/列表要排除它所在的那一行/项）
     * @param {object} [options] 支持 plainMode
     */
    function toggleCollapsibleElement(collapsible, expand, defaultToggle, options) {
        options = options || {};
        if (defaultToggle === undefined) defaultToggle = null;

        const tag = collapsible.tagName.toLowerCase();
        let containers;

        if (!options.plainMode && tag === 'table') {
            // 表格：有 caption 就折叠除 caption 外的所有行，否则折叠 tbody 的行
            if (directChildren(collapsible, 'caption').length) {
                containers = qsa(':scope > * > tr', collapsible);
            } else {
                containers = qsa(':scope > tbody > tr', collapsible);
            }
            if (defaultToggle) {
                const toggleRow = defaultToggle.closest('tr');
                containers = containers.filter(function (row) { return row !== toggleRow; });
            }
        } else if (!options.plainMode && (tag === 'ul' || tag === 'ol')) {
            // 列表：折叠每一项（toggle 自己所在项除外）
            containers = directChildren(collapsible, 'li');
            if (defaultToggle) {
                const toggleItem = defaultToggle.parentElement;
                containers = containers.filter(function (item) { return item !== toggleItem; });
            }
        } else {
            // 其余（div/p 等）：优先折叠 .mw-collapsible-content；
            // 没有它说明是「自定义 toggle + 整块切换」的 remote 场景，折叠元素自身
            const content = directChildren(collapsible, '.mw-collapsible-content');
            containers = (!options.plainMode && content.length) ? content : [collapsible];
        }

        containers.forEach(function (el) {
            el.style.display = expand ? '' : 'none';
        });
    }

    /**
     * 处理一次折叠/展开（官方 togglingHandler）。
     * @param {HTMLElement} toggle 被操作的 toggle
     * @param {HTMLElement} collapsible 受控容器
     * @param {Event|null} e 触发事件（初始化时传 null）
     * @param {object} [options] toggleClasses / toggleARIA / toggleText / wasCollapsed
     */
    function handleCollapsibleToggle(toggle, collapsible, e, options) {
        options = options || {};

        if (e) {
            // 点到 toggle 内部的链接（预置 toggle 的情况）→ 放行，不折叠
            if (e.type === 'click'
                && e.target.nodeName.toLowerCase() === 'a'
                && e.target.getAttribute('href')) {
                return;
            }
            // 键盘只认 Enter / Space（官方用 e.which 13 / 32）
            if (e.type === 'keydown'
                && e.key !== 'Enter' && e.key !== ' ' && e.key !== 'Spacebar') {
                return;
            }
            e.preventDefault();
            e.stopPropagation();
        }

        // options.wasCollapsed 用于初始化时绕开类名判断
        const wasCollapsed = options.wasCollapsed !== undefined
            ? options.wasCollapsed
            : collapsible.classList.contains('mw-collapsed');

        collapsible.classList.toggle('mw-collapsed', !wasCollapsed);

        if (options.toggleClasses) {
            toggle.classList.toggle('mw-collapsible-toggle-collapsed', !wasCollapsed);
            toggle.classList.toggle('mw-collapsible-toggle-expanded', wasCollapsed);
        }
        if (options.toggleARIA) {
            toggle.setAttribute('aria-expanded', wasCollapsed ? 'true' : 'false');
        }
        if (options.toggleText) {
            const textContainer = qs('.mw-collapsible-text', toggle);
            if (textContainer) {
                textContainer.textContent = wasCollapsed
                    ? options.toggleText.collapseText
                    : options.toggleText.expandText;
            }
        }

        toggleCollapsibleElement(collapsible, !!wasCollapsed, toggle, options);

        // 用户手动展开折叠块后，按需测量并包裹内部新露出的宽表格
        if (e && wasCollapsed) {
            requestAnimationFrame(() => refreshWideTables(collapsible));
        }
    }

    /**
     * 找到（或创建）默认 toggle，并把 .mw-collapsible-toggle-placeholder 换成真正的 toggle。
     * 对应官方 makeCollapsible 里 else 分支的元素分类逻辑。
     * @param {HTMLElement} collapsible 目标元素
     * @param {string} collapseText 初始文字
     * @returns {HTMLElement} 最终的 toggle 元素
     */
    function createDefaultToggle(collapsible, collapseText) {
        function build() { return buildDefaultToggleLink(collapseText); }

        const tag = collapsible.tagName.toLowerCase();
        let toggle = null;

        if (tag === 'table') {
            const caption = directChildren(collapsible, 'caption')[0];
            if (caption) {
                // 有 caption：toggle 放在 caption 末尾
                toggle = findToggle(caption);
                if (!toggle) {
                    toggle = build();
                    caption.appendChild(toggle);
                }
            } else {
                // 没有 caption：toggle 放在第一行最后一个 th/td 的最前面
                // table.rows 按 thead → tbody → tfoot 顺序返回，rows[0] 即第一行
                const firstRow = collapsible.rows.length ? collapsible.rows[0] : null;
                const cells = firstRow ? Array.prototype.slice.call(firstRow.cells) : [];
                const lastCell = cells[cells.length - 1];
                toggle = findToggle(cells);
                if (!toggle && lastCell) {
                    toggle = build();
                    lastCell.insertBefore(toggle, lastCell.firstChild);
                }
            }
        } else if (collapsible.parentElement
            && collapsible.parentElement.tagName.toLowerCase() === 'li'
            && directChildren(collapsible.parentElement, '.mw-collapsible').length === 1
            && !findToggle(collapsible)) {
            // 特例：<li> 中只有一个可折叠元素 → toggle 直接放在它前面
            toggle = build();
            collapsible.parentElement.insertBefore(toggle, collapsible);
        } else if (tag === 'ul' || tag === 'ol') {
            // 列表：toggle 放在第一个 li 里；没有则包一层 li 放到列表最前
            const firstItem = qs('li', collapsible);
            toggle = findToggle(firstItem);
            if (!toggle) {
                if (firstItem) {
                    // 保证序号不被挤乱：把第一项强制成 1（value 属性已被占用则不动）
                    const value = firstItem.getAttribute('value');
                    if (value === null || value === '' || value === '-1') {
                        firstItem.setAttribute('value', '1');
                    }
                }
                toggle = build();
                const wrapper = document.createElement('li');
                wrapper.className = 'mw-collapsible-toggle-li';
                wrapper.appendChild(toggle);
                collapsible.insertBefore(wrapper, collapsible.firstChild);
            }
        } else {
            // div / p 等：toggle 作为第一个子元素，其余内容整体包进 .mw-collapsible-content
            toggle = findToggle(collapsible);
            if (!directChildren(collapsible, '.mw-collapsible-content').length) {
                const wrapper = document.createElement('div');
                wrapper.className = 'mw-collapsible-content';
                while (collapsible.firstChild) wrapper.appendChild(collapsible.firstChild);
                collapsible.appendChild(wrapper);
            }
            if (!toggle) {
                toggle = build();
                collapsible.insertBefore(toggle, collapsible.firstChild);
            }
        }

        // 占位符 → 真正的 toggle
        if (toggle && toggle.classList.contains('mw-collapsible-toggle-placeholder')) {
            const real = build();
            toggle.parentNode.replaceChild(real, toggle);
            toggle = real;
        }
        return toggle;
    }

    /**
     * 让一个元素变成可折叠（官方 $.fn.makeCollapsible）。
     * @param {HTMLElement} collapsible 目标元素
     * @param {object} [options] collapseText / expandText / collapsed / plainMode / $customTogglers
     */
    function makeCollapsible(collapsible, options) {
        options = options || {};
        collapsible.classList.add('mw-collapsible');

        // 已初始化过就直接返回，避免重复绑定
        if (collapsible.dataset.mwMadeCollapsible) return;
        collapsible.classList.add('mw-made-collapsible');
        collapsible.dataset.mwMadeCollapsible = '1';

        // 文字优先取 options，再取 data-* 属性，最后用官方消息
        const collapseText = options.collapseText
            || collapsible.getAttribute('data-collapsetext') || collapsibleCollapseText();
        const expandText = options.expandText
            || collapsible.getAttribute('data-expandtext') || collapsibleExpandText();

        /** 为某个 toggle 生成事件处理器（官方 actionHandler）。 */
        function makeActionHandler(toggleEl, baseOptions) {
            return function (e, overrides) {
                // 处理克隆内容（如引用弹窗）：toggle 不在原容器内时，改用它所属的容器
                const target = collapsible.contains(toggleEl)
                    ? collapsible
                    : (toggleEl.closest('.mw-collapsible') || collapsible);
                handleCollapsibleToggle(toggleEl, target, e, Object.assign({}, baseOptions, overrides));
            };
        }

        // 自定义 toggle：id="mw-customcollapsible-XXX" 对应 class="mw-customtoggle-XXX"
        let customToggles = null;
        if (options.$customTogglers) {
            customToggles = options.$customTogglers;
        } else {
            const id = collapsible.getAttribute('id') || '';
            if (id.indexOf('mw-customcollapsible-') === 0) {
                customToggles = qsa('.' + escapeSelector(id.replace('mw-customcollapsible', 'mw-customtoggle')));
                customToggles.forEach(function (t) { t.classList.add('mw-customtoggle'); });
            }
        }

        let toggles;
        let defaultOptions;
        if (customToggles && customToggles.length) {
            // 自定义 toggle 不套用默认的 toggleText / toggleClasses / ARIA
            defaultOptions = {};
            toggles = customToggles;
        } else {
            defaultOptions = {
                toggleClasses: true,
                toggleARIA: true,
                toggleText: { collapseText: collapseText, expandText: expandText }
            };
            toggles = [createDefaultToggle(collapsible, collapseText)];
        }

        // 绑定点击/键盘，并设置无障碍属性
        toggles.forEach(function (toggleEl) {
            const handler = makeActionHandler(toggleEl, defaultOptions);
            toggleEl.addEventListener('click', handler);
            toggleEl.addEventListener('keydown', handler);
            toggleEl.setAttribute('aria-expanded', 'true');
            toggleEl.tabIndex = 0;
        });

        // 暴露折叠 API（对应官方 $.data('mw-collapsible')）
        const firstHandler = makeActionHandler(toggles[0], defaultOptions);
        collapsible.__mwCollapsible = {
            collapse: function () { firstHandler(null, { wasCollapsed: false }); },
            expand: function () { firstHandler(null, { wasCollapsed: true }); },
            toggle: function () { firstHandler(null, null); }
        };

        // 初始状态：带 mw-collapsed 类（或 options.collapsed）则立即折叠
        if (options.collapsed || collapsible.classList.contains('mw-collapsed')) {
            firstHandler(null, { wasCollapsed: false });
        }
    }

    /**
     * 对容器内所有 .mw-collapsible 启用折叠。
     * 等价于官方 mediawiki.page.ready 中的
     * `$content.find('.mw-collapsible').makeCollapsible()`（$content = #mw-content-text）。
     * @param {HTMLElement} [root] 搜索范围，默认 #mw-content-text
     */
    function initCollapsibles(root) {
        const container = root || document.getElementById('mw-content-text');
        if (!container) return;
        qsa('.mw-collapsible', container).forEach(function (el) { makeCollapsible(el); });
    }

    /**
     * 把 URL 片段（#id）所在的折叠容器全部展开并滚动过去（官方 hashHandler）。
     * 用于正文里点击 #cite_note-xxx 之类的锚点链接时，自动展开被折叠的祖先。
     */
    function expandCollapsiblesForHash() {
        const hash = decodeURIComponent(window.location.hash || '').slice(1);
        if (!hash) return;
        const target = document.getElementById(hash)
            || qs('[name="' + escapeSelector(hash) + '"]');
        if (!target) return;

        // 收集所有处于折叠状态的祖先容器
        const collapsedParents = [];
        for (let node = target.parentElement; node; node = node.parentElement) {
            if (node.classList && node.classList.contains('mw-collapsed')) collapsedParents.push(node);
        }
        if (!collapsedParents.length) return;

        collapsedParents.forEach(function (el) {
            if (el.__mwCollapsible) el.__mwCollapsible.expand();
            else el.classList.remove('mw-collapsed');
        });
        target.scrollIntoView();
    }

    /**
     * 初始化自定义右键菜单（仅桌面端使用，替代 WebView 默认右键菜单）。
     * 菜单项包括：复制文本/图片、打开源码页面。
     * @param {object} config 配置对象
     */
    function initContextMenu(config) {
        const contextMenu = document.getElementById('custom-context-menu');
        if (!contextMenu) return;

        // 右键时记录目标元素与选中的文本，供菜单按钮使用
        let rightClickTarget = null;
        let rightClickSelectedText = "";

        // 点击菜单以外的区域时关闭菜单
        function handleGlobalClick(e) {
            if (!contextMenu.contains(e.target)) {
                hideMenu();
            }
        }

        // 隐藏菜单并解除所有临时监听器
        function hideMenu() {
            if (contextMenu.classList.contains('show-menu')) {
                contextMenu.classList.remove('show-menu');
                window.removeEventListener('scroll', hideMenu);
                window.removeEventListener('wheel', hideMenu);
                window.removeEventListener('resize', hideMenu);
                document.removeEventListener('click', handleGlobalClick);
            }
        }

        // 监听右键事件：拦截默认菜单，在鼠标位置弹出自定义菜单
        document.addEventListener('contextmenu', function (e) {
            e.preventDefault();
            rightClickTarget = e.target; // 记录右键点击的目标元素
            rightClickSelectedText = window.getSelection().toString().trim(); // 记录当前选中的文本
            contextMenu.classList.add('show-menu');

            // 计算菜单位置，防止超出窗口边界（留 5px 边距）
            const winWidth = window.innerWidth;
            const winHeight = window.innerHeight;
            const menuWidth = contextMenu.offsetWidth;
            const menuHeight = contextMenu.offsetHeight;

            let x = e.clientX;
            let y = e.clientY;

            if (x + menuWidth > winWidth) x = winWidth - menuWidth - 5;
            if (y + menuHeight > winHeight) y = winHeight - menuHeight - 5;

            contextMenu.style.left = `${x}px`;
            contextMenu.style.top = `${y}px`;

            // 下一帧再注册监听，避免本次右键的 click 事件立即触发 handleGlobalClick
            setTimeout(() => {
                window.addEventListener('scroll', hideMenu, { passive: true });
                window.addEventListener('wheel', hideMenu, { passive: true });
                window.addEventListener('resize', hideMenu, { passive: true });
                document.addEventListener('click', handleGlobalClick);
            }, 0);
        });

        // 事件委托：在菜单容器上只注册一次 click，按菜单项 id 分发处理
        contextMenu.addEventListener('click', (e) => {
            const item = e.target.closest('.menu-item');
            if (!item) return;

            switch (item.id) {
                // “复制”菜单项：优先复制选中的文本；右键目标是图片时复制图片
                case 'menu-copy':
                    if (rightClickSelectedText) {
                        callCSharpAsync("CopyTextToClipboard", rightClickSelectedText);
                    } else if (rightClickTarget && rightClickTarget.tagName === 'IMG') {
                        // 通过图片文件名让 C# 侧定位并复制图片
                        callCSharpAsync("CopyImageToClipboard", rightClickTarget.src.split('/').pop());
                    }
                    break;

                // “打开源码”菜单项：右键的是外链则打开该链接，否则打开当前词条的源码页面
                case 'menu-open-source': {
                    const aTag = rightClickTarget ? rightClickTarget.closest('a') : null;
                    let targetUrl = '';

                    if (aTag && aTag.href && aTag.href.startsWith('http')) {
                        targetUrl = aTag.href;
                    } else {
                        const title = window.pageTitle || config.homePage;
                        targetUrl = config.sourceUrl(title);
                    }

                    if (targetUrl) {
                        callCSharpAsync("OpenExternalWebsite", targetUrl);
                    }
                    break;
                }

                // “在新标签页打开”菜单项：
                // 站内词条链接 -> 新标签页打开该词条；外链 -> 系统浏览器打开；其余 -> 新标签页打开当前页
                case 'menu-new-tab': {
                    const aTag = rightClickTarget ? rightClickTarget.closest('a') : null;
                    const href = aTag ? (aTag.getAttribute('href') || '') : '';
                    const wikiTitle = aTag ? aTag.getAttribute('data-wiki') : null;

                    // 外链 -> 交给 C# 用系统浏览器打开
                    if (href.startsWith('http')) {
                        callCSharpAsync("OpenExternalWebsite", href);
                    } else if (wikiTitle && !href) {
                        // 带 data-wiki 属性的站内链接 -> 在新标签页打开该词条
                        const args = {
                            title: wikiTitle,
                            position: 0
                        };
                        callCSharpAsync("OpenInNewTab", JSON.stringify(args));
                    } else {
                        // 空白处右键、相对链接或锚点链接 -> 在新标签页打开当前页
                        const args = {
                            title: window.pageTitle,
                            position: window.pageYOffset
                        };
                        callCSharpAsync("OpenInNewTab", JSON.stringify(args));
                    }
                    break; // 统一由下方 hideMenu() 关闭菜单
                }


                default:
                    // 未识别的菜单项：不关闭菜单，交由自定义逻辑处理
                    return;
            }

            hideMenu();
        });
    }

    // ============================================================
    // 宽表格两阶段批处理 + 视口外延迟包裹（消除强制同步回流）
    // ============================================================
    let wideTableResizeHandler = null;
    let wideTableResizeTimer = null;
    let wideTableObserver = null;
    let wideTableContainerSelector = '#bodyContent';

    function cleanupWideTableHandlers() {
        if (wideTableResizeHandler) {
            window.removeEventListener('resize', wideTableResizeHandler);
            wideTableResizeHandler = null;
        }
        clearTimeout(wideTableResizeTimer);
        if (wideTableObserver) {
            wideTableObserver.disconnect();
            wideTableObserver = null;
        }
    }

    function processWideTableBatch(tables) {
        if (!tables || tables.length === 0) return;

        const TABLE_WIDE_CLASS = 'table-wide';
        const TABLE_WIDE_INNER_CLASS = 'table-wide-inner';
        const plan = [];

        // 第一阶段：只读布局（把 N 次强制同步重排压成 1 次）
        for (let i = 0; i < tables.length; i++) {
            const table = tables[i];
            if (!table || !table.isConnected) continue;

            const isWrapped = !!(table.parentNode && table.parentNode.classList && table.parentNode.classList.contains(TABLE_WIDE_INNER_CLASS));
            if (!table._originalContainer) {
                table._originalContainer = isWrapped ? table.parentNode.parentNode?.parentNode : table.parentNode;
            }
            const originalContainer = table._originalContainer;
            if (!originalContainer || !originalContainer.isConnected) continue;

            const tableRect = table.getBoundingClientRect();
            if (tableRect.width === 0 && tableRect.height === 0) continue; // 折叠/隐藏状态跳过

            const containerWidth = originalContainer.getBoundingClientRect().width;
            if (containerWidth === 0) continue;

            plan.push({
                table,
                isWrapped,
                outerBox: isWrapped ? table.parentNode.parentNode : null,
                overwide: tableRect.width > containerWidth
            });
        }

        // 第二阶段：统一写入 DOM
        for (let i = 0; i < plan.length; i++) {
            const item = plan[i];
            const { table, isWrapped, outerBox, overwide } = item;

            if (isWrapped) {
                if (overwide) {
                    const handyComponent = outerBox?.querySelector('handy-scroll');
                    if (handyComponent && typeof handyComponent.update === 'function') {
                        handyComponent.update();
                    }
                } else if (outerBox && outerBox.parentNode) {
                    outerBox.parentNode.insertBefore(table, outerBox);
                    outerBox.remove();
                }
            } else if (overwide && table.parentNode) {
                const newOuter = document.createElement('div');
                newOuter.className = TABLE_WIDE_CLASS;

                const newInner = document.createElement('div');
                newInner.className = TABLE_WIDE_INNER_CLASS;

                const uniqueId = 'scroll-inner-' + Math.random().toString(36).substring(2, 9);
                newInner.id = uniqueId;

                table.parentNode.insertBefore(newOuter, table);
                newInner.appendChild(table);
                newOuter.appendChild(newInner);

                const handyComponent = document.createElement('handy-scroll');
                handyComponent.setAttribute('owner', uniqueId);
                newOuter.appendChild(handyComponent);
            }
        }
    }

    function refreshWideTables(root) {
        const container = root || document.querySelector(wideTableContainerSelector);
        if (!container) return;
        const tables = [];
        if (container.tagName && container.tagName.toLowerCase() === 'table') {
            tables.push(container);
        }
        container.querySelectorAll('table').forEach(t => tables.push(t));
        processWideTableBatch(tables);
    }

    function initHandyScrollForTables(containerSelector = '#bodyContent') {
        cleanupWideTableHandlers();
        wideTableContainerSelector = containerSelector;

        const containerEl = activePoolEntry?.el || document.querySelector(containerSelector);
        if (!containerEl) return;

        const allTables = Array.from(containerEl.querySelectorAll('table'));
        if (allTables.length === 0) return;

        // 直接交由 IntersectionObserver 异步观察：
        // 绝不在首帧同步调用 getBoundingClientRect()，否则会把所有 content-visibility: auto
        // 的屏外表格全部强行触发布局，导致刷新阶段耗时飙升。
        if (typeof IntersectionObserver !== 'undefined') {
            wideTableObserver = new IntersectionObserver((entries, obs) => {
                const batch = [];
                for (let i = 0; i < entries.length; i++) {
                    if (entries[i].isIntersecting) {
                        const tbl = entries[i].target;
                        obs.unobserve(tbl);
                        batch.push(tbl);
                    }
                }
                if (batch.length > 0) {
                    processWideTableBatch(batch);
                }
            }, { rootMargin: '400px 0px' });

            for (let i = 0; i < allTables.length; i++) {
                wideTableObserver.observe(allTables[i]);
            }
        } else {
            processWideTableBatch(allTables);
        }

        wideTableResizeHandler = () => {
            clearTimeout(wideTableResizeTimer);
            wideTableResizeTimer = setTimeout(() => {
                // 窗口缩放时重新测量视口内与已包裹表格（仍走两阶段批处理）
                initHandyScrollForTables(containerSelector);
            }, 150);
        };
        window.addEventListener('resize', wideTableResizeHandler);
    }

    // 对外暴露入口，供页面脚本调用 window.wikiApp.start(config)
    window.wikiApp = {
        start,
        t,
        initHandyScrollForTables,
        refreshWideTables
    };
})();