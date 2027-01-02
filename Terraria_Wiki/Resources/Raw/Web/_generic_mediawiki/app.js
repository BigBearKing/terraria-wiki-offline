/**
 * 通用 MediaWiki 离线阅读壳入口脚本
 * 零硬编码：启动时通过 GetActiveWikiConfig 从 C# 动态获取当前 Wiki 的站点名、首页、原文路径与版权信息。
 * 折叠块（.mw-collapsible）、搜索、图片查看（Viewer.js）、MathJax、Template:Ajax 与宽表滚动均复用 /_common/。
 */

function encodeWikiTitle(title) {
    return String(title || "")
        .replace(/ /g, "_")
        .split("/")
        .map(segment => encodeURIComponent(segment))
        .join("/");
}

function buildSourceUrl(config, title) {
    const encoded = encodeWikiTitle(title);
    const baseUrl = (config.baseUrl || "").replace(/\/+$/, "");
    const articlePath = config.articlePath || "";

    if (articlePath && articlePath.includes("$1")) {
        const relative = articlePath.replace("$1", encoded);
        if (/^https?:\/\//i.test(relative)) {
            return relative;
        }
        return baseUrl + (relative.startsWith("/") ? relative : "/" + relative);
    }

    const apiUrl = config.apiBaseUrl || "";
    if (/\/api\.php$/i.test(apiUrl)) {
        return apiUrl.replace(/\/api\.php$/i, "") + "/wiki/" + encoded;
    }

    return baseUrl + "/wiki/" + encoded;
}

function initAudioPlayers() {
    const sounds = document.querySelectorAll('.sound');
    sounds.forEach(container => {
        if (container.dataset.soundBound === 'true') return;
        container.dataset.soundBound = 'true';
        container.style.cursor = 'pointer';
        container.title = window.wikiApp.t('Web.ClickToPlay', 'Click to play');

        const audio = container.querySelector('audio');
        if (!audio) return;

        audio.addEventListener('ended', () => {
            container.classList.remove('sound-playing');
            container.title = window.wikiApp.t('Web.ClickToPlay', 'Click to play');
            audio.currentTime = 0;
        });

        container.addEventListener('click', (e) => {
            if (e.target.closest('a')) return;

            document.querySelectorAll('audio').forEach(otherAudio => {
                if (otherAudio !== audio && !otherAudio.paused) {
                    otherAudio.pause();
                    otherAudio.currentTime = 0;
                    otherAudio.closest('.sound')?.classList.remove('sound-playing');
                }
            });

            if (audio.paused) {
                audio.play().catch(() => { });
                container.classList.add('sound-playing');
                container.title = window.wikiApp.t('Web.ClickToStop', 'Click to stop');
            } else {
                audio.pause();
                audio.currentTime = 0;
                container.classList.remove('sound-playing');
                container.title = window.wikiApp.t('Web.ClickToPlay', 'Click to play');
            }
        });
    });
}

function initTabbers() {
    // 1. TabberNeue（wiki.gg 与现代 MediaWiki 主流扩展）
    document.querySelectorAll('.tabber').forEach(tabber => {
        if (tabber.dataset.tabberBound === 'true') return;

        const tabs = Array.from(tabber.querySelectorAll(':scope > .tabber__header .tabber__tab'));
        const panels = Array.from(tabber.querySelectorAll(':scope > .tabber__section > .tabber__panel'));
        if (tabs.length === 0 || panels.length === 0) return;

        tabber.dataset.tabberBound = 'true';
        tabber.classList.add('tabber--live');

        const activate = (index) => {
            tabs.forEach((tab, i) => {
                const active = i === index;
                tab.setAttribute('aria-selected', active ? 'true' : 'false');
                tab.classList.toggle('tabber__tab--active', active);
            });
            panels.forEach((panel, i) => {
                const active = i === index;
                panel.setAttribute('aria-hidden', active ? 'false' : 'true');
                panel.classList.toggle('tabber__panel--active', active);
                if (active) {
                    requestAnimationFrame(() => window.wikiApp.refreshWideTables(panel));
                }
            });
        };

        tabs.forEach((tab, index) => {
            tab.addEventListener('click', (e) => {
                e.preventDefault();
                activate(index);
            });
        });

        const initialIdx = tabs.findIndex(t => t.getAttribute('aria-selected') === 'true');
        activate(initialIdx >= 0 ? initialIdx : 0);
    });

    // 2. 兼容旧版 .tabberlive / .tabbertab 结构
    document.querySelectorAll('.tabber').forEach(tabber => {
        if (tabber.dataset.tabberBound === 'true') return;

        const legacyPanels = Array.from(tabber.querySelectorAll(':scope > .tabbertab'));
        if (legacyPanels.length === 0) return;

        tabber.dataset.tabberBound = 'true';
        tabber.classList.add('tabber--live');

        const nav = document.createElement('div');
        nav.className = 'tabber__header';
        const navList = document.createElement('div');
        navList.className = 'tabber__tabs';
        nav.appendChild(navList);

        const activate = (index) => {
            Array.from(navList.children).forEach((btn, i) => {
                const active = i === index;
                btn.setAttribute('aria-selected', active ? 'true' : 'false');
                btn.classList.toggle('tabber__tab--active', active);
            });
            legacyPanels.forEach((panel, i) => {
                const active = i === index;
                panel.style.display = active ? '' : 'none';
                if (active) {
                    requestAnimationFrame(() => window.wikiApp.refreshWideTables(panel));
                }
            });
        };

        legacyPanels.forEach((panel, index) => {
            const label = panel.getAttribute('title') || panel.dataset.title || `Tab ${index + 1}`;
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'tabber__tab';
            btn.textContent = label;
            btn.addEventListener('click', () => activate(index));
            navList.appendChild(btn);
        });

        tabber.insertBefore(nav, tabber.firstChild);
        activate(0);
    });
}

function initTerrariaCompatWidgets() {
    // 数据驱动的通用模式切换器（零硬编码标签栏名与难度名）：
    // 自动按父容器对 .modesbox 内的 .tab 分组，根据按钮自身的语义类名动态切换父容器的 c-<mode> 类，
    // 并在切组后若其他分组的当前激活项被站点 CSS 隐藏，自动切到该组首个可见项。
    const ignoredTabClasses = new Set(['tab', 'current', 'active', 'selected']);
    const getTabKeys = (tab) =>
        Array.from(tab.classList).filter(c => !ignoredTabClasses.has(c) && !c.startsWith('m-'));

    document.querySelectorAll('.modesbox').forEach(box => {
        if (box.dataset.modesboxBound === 'true') return;
        box.dataset.modesboxBound = 'true';

        const groups = new Map();
        box.querySelectorAll('.tab').forEach(tab => {
            const group = tab.parentElement;
            if (!group) return;
            if (!groups.has(group)) groups.set(group, []);
            groups.get(group).push(tab);
        });

        groups.forEach((groupTabs, group) => {
            const groupKeys = new Set();
            groupTabs.forEach(t => getTabKeys(t).forEach(k => groupKeys.add(k)));
            if (groupKeys.size === 0) return;

            groupTabs.forEach(tab => {
                tab.addEventListener('click', () => {
                    groupTabs.forEach(sib => sib.classList.remove('current'));
                    tab.classList.add('current');

                    groupKeys.forEach(k => box.classList.remove(`c-${k}`));
                    getTabKeys(tab).forEach(k => box.classList.add(`c-${k}`));

                    groups.forEach((otherTabs, otherGroup) => {
                        if (otherGroup === group) return;
                        const active = otherTabs.find(t => t.classList.contains('current'));
                        if (active && window.getComputedStyle(active).display === 'none') {
                            const firstVisible = otherTabs.find(t => window.getComputedStyle(t).display !== 'none');
                            if (firstVisible) firstVisible.click();
                        }
                    });
                });
            });
        });
    });

    if (!window._genericToggleBoxInitialized) {
        document.addEventListener('click', (event) => {
            const handle = event.target.closest('.trw-togglehandle');
            if (!handle) return;
            const toggleable = handle.closest('.trw-toggleable');
            if (!toggleable) return;
            toggleable.classList.toggle('toggled');
            toggleable.classList.toggle('not-toggled');
            requestAnimationFrame(() => window.wikiApp.refreshWideTables(toggleable));
        });
        window._genericToggleBoxInitialized = true;
    }
}

function emulateTHeadAndFoot(table) {
    if (!table || table.tagName.toLowerCase() !== 'table') return;
    const tbody = table.querySelector(':scope > tbody') || table;
    const rows = Array.from(tbody.querySelectorAll(':scope > tr'));

    if (!table.tHead) {
        const thead = document.createElement('thead');
        for (const row of rows) {
            if (row.querySelector('td')) break;
            thead.appendChild(row);
        }
        if (thead.children.length > 0) {
            table.insertBefore(thead, tbody);
        }
    }
}

function initSortableTables() {
    document.querySelectorAll('table.sortable').forEach(table => {
        if (table.dataset.sortableBound === 'true') return;
        const thead = table.tHead;
        const tbody = table.tBodies[0];
        if (!thead || !tbody) return;

        const headerRows = Array.from(thead.rows);
        if (headerRows.length === 0) return;
        const headerCells = Array.from(headerRows[headerRows.length - 1].cells);
        if (headerCells.length === 0) return;

        table.dataset.sortableBound = 'true';

        const parseSortValue = (cell) => {
            if (!cell) return { num: Number.NaN, text: '' };
            const raw = (cell.getAttribute('data-sort-value') ?? cell.textContent ?? '').trim();
            const cleaned = raw.replace(/[,，\s%]/g, '');
            const num = cleaned !== '' ? Number(cleaned) : Number.NaN;
            return { num, text: raw.toLowerCase() };
        };

        headerCells.forEach((th, colIndex) => {
            if (th.classList.contains('unsortable')) return;
            th.classList.add('ws-sortable-th');
            th.addEventListener('click', () => {
                const currentDir = th.dataset.sortDir === 'asc' ? 'desc' : 'asc';
                headerCells.forEach(cell => {
                    delete cell.dataset.sortDir;
                    cell.classList.remove('ws-sort-asc', 'ws-sort-desc');
                });
                th.dataset.sortDir = currentDir;
                th.classList.add(currentDir === 'asc' ? 'ws-sort-asc' : 'ws-sort-desc');

                const rows = Array.from(tbody.rows);
                const factor = currentDir === 'asc' ? 1 : -1;
                rows.sort((a, b) => {
                    const va = parseSortValue(a.cells[colIndex]);
                    const vb = parseSortValue(b.cells[colIndex]);
                    if (Number.isFinite(va.num) && Number.isFinite(vb.num)) {
                        return (va.num - vb.num) * factor;
                    }
                    return va.text.localeCompare(vb.text, undefined, { numeric: true }) * factor;
                });
                rows.forEach(r => tbody.appendChild(r));
            });
        });
    });
}

function initInfoboxInteractions() {
    // 1. PortableInfobox 可折叠分组（.pi-collapse > .pi-header）
    document.querySelectorAll('aside.portable-infobox .pi-collapse > .pi-header').forEach(header => {
        if (header.dataset.piCollapseBound === 'true') return;
        header.dataset.piCollapseBound = 'true';
        header.addEventListener('click', () => {
            const group = header.parentElement;
            if (!group) return;
            group.classList.toggle('pi-collapse-closed');
            group.classList.toggle('pi-collapse-open', !group.classList.contains('pi-collapse-closed'));
        });
    });

    // 2. PortableInfobox 多图切换标签（.pi-image-collection）
    document.querySelectorAll('aside.portable-infobox .pi-image-collection').forEach(collection => {
        if (collection.dataset.piGalleryBound === 'true') return;
        const tabs = Array.from(collection.querySelectorAll(':scope > .pi-image-collection-tabs > li'));
        const contents = Array.from(collection.querySelectorAll(':scope > .pi-image-collection-tab-content'));
        if (tabs.length === 0 || contents.length === 0) return;

        collection.dataset.piGalleryBound = 'true';
        const activate = (index) => {
            tabs.forEach((tab, i) => tab.classList.toggle('current', i === index));
            contents.forEach((panel, i) => panel.classList.toggle('current', i === index));
        };

        tabs.forEach((tab, index) => {
            tab.addEventListener('click', (e) => {
                e.preventDefault();
                activate(index);
            });
        });

        const initialIdx = tabs.findIndex(t => t.classList.contains('current'));
        activate(initialIdx >= 0 ? initialIdx : 0);
    });

    // 3. wiki.gg DRUID Infobox 标签切换（.druid-tabs）
    document.querySelectorAll('.druid-infobox').forEach(box => {
        if (box.dataset.druidBound === 'true') return;
        const tabGroups = box.querySelectorAll('.druid-tabs');
        if (tabGroups.length === 0) return;
        box.dataset.druidBound = 'true';

        tabGroups.forEach(group => {
            const tabs = Array.from(group.querySelectorAll('.druid-tab'));
            if (tabs.length === 0) return;

            tabs.forEach((tab, index) => {
                tab.addEventListener('click', () => {
                    const key = tab.getAttribute('data-druid-tab') || tab.textContent?.trim();
                    tabs.forEach((t, i) => {
                        const active = i === index;
                        t.classList.toggle('druid-tab-active', active);
                        t.setAttribute('aria-selected', active ? 'true' : 'false');
                    });
                    if (!key) return;
                    box.querySelectorAll('[data-druid-tab-content]').forEach(el => {
                        const match = el.getAttribute('data-druid-tab-content') === key;
                        el.style.display = match ? '' : 'none';
                    });
                });
            });
        });
    });
}

function refresh() {
    initAudioPlayers();
    initTabbers();
    initInfoboxInteractions();
    initTerrariaCompatWidgets();

    document.querySelectorAll('table.wikitable, table.sortable').forEach(emulateTHeadAndFoot);
    initSortableTables();
    window.wikiApp.initHandyScrollForTables();
    window.appleThemeEngine?.refreshInline?.();
}

function applyUniversalTheme(mode) {
    if (mode === "original") {
        window.appleThemeEngine?.reset?.();
        return;
    }
    window.appleThemeEngine?.apply?.(mode === "dark");
}

function initUniversalThemeEngine() {
    if (window._universalThemeInitialized) return;
    window._universalThemeInitialized = true;

    window.addEventListener("wiki-theme-changed", (event) => {
        const mode = event?.detail?.mode || (event?.detail?.isDark ? "dark" : "light");
        requestAnimationFrame(() => applyUniversalTheme(mode));
    });

    const applyInitial = () => {
        const root = document.documentElement;
        const themeParam = new URLSearchParams(window.location.search).get("theme");
        if (themeParam === "original") {
            applyUniversalTheme("original");
        } else if (root.classList.contains("dark")) {
            applyUniversalTheme("dark");
        } else if (root.classList.contains("light")) {
            applyUniversalTheme("light");
        } else {
            // 未指定 light/dark（默认原版模式），不做 Apple 覆盖
            applyUniversalTheme("original");
        }
    };

    if (document.readyState === "complete") {
        requestAnimationFrame(applyInitial);
    } else {
        window.addEventListener("load", () => requestAnimationFrame(applyInitial), { once: true });
    }
}

async function bootstrap() {
    initUniversalThemeEngine();

    let activeConfig = {
        title: "Wiki",
        homePage: "Main Page",
        baseUrl: "",
        apiBaseUrl: "",
        articlePath: "/wiki/$1",
        language: "en",
        copyright: "",
        siteProfile: "generic"
    };

    try {
        const raw = await window.iframeBridge.callCSharpAsync("GetActiveWikiConfig", "");
        if (raw) {
            const parsed = JSON.parse(raw);
            if (parsed && typeof parsed === 'object') {
                activeConfig = { ...activeConfig, ...parsed };
            }
        }
    } catch (error) {
        console.warn("Failed to load ActiveWikiConfig:", error);
    }

    document.title = activeConfig.title || "Wiki";
    if (activeConfig.language) {
        document.documentElement.lang = activeConfig.language;
    }

    const copyrightEl = document.getElementById("footer-info-copyright");
    if (copyrightEl) {
        copyrightEl.textContent = activeConfig.copyright
            || (activeConfig.baseUrl ? `${activeConfig.title} · ${activeConfig.baseUrl}` : activeConfig.title);
    }

    const homePage = activeConfig.homePage || activeConfig.title || "Main Page";
    const safeHomeClass = "rootpage-" + homePage.replace(/\s+/g, "_").replace(/[^a-zA-Z0-9_\u4e00-\u9fff-]/g, "");

    window.wikiApp.start({
        homePage,
        headingId: "firstHeading",
        homeHeadingId: "firstHeading",
        homePageClass: safeHomeClass,
        openImageLinks: false,
        sourceUrl: (title) => buildSourceUrl(activeConfig, title),
        refresh
    });
}

bootstrap();
