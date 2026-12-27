// ============================================================

let headerResizeHandler = null;

function refresh() {

    if (headerResizeHandler) {
        window.removeEventListener('resize', headerResizeHandler);
    }

    // 4. Template:Sound (音频播放控制)
    const sounds = document.querySelectorAll('.sound');
    sounds.forEach(container => {
        container.style.cursor = 'pointer';
        container.title = window.wikiApp.t('Web.ClickToPlay', 'Click to play');

        const audio = container.querySelector('audio');
        if (!audio) return;

        audio.addEventListener('ended', function () {
            container.classList.remove('sound-playing');
            container.title = window.wikiApp.t('Web.ClickToPlay', 'Click to play');
            audio.currentTime = 0;
        });

        container.addEventListener('click', function (e) {
            if (e.target.tagName === 'A') return;

            document.querySelectorAll('audio').forEach(otherAudio => {
                if (otherAudio !== audio && !otherAudio.paused) {
                    otherAudio.pause();
                    otherAudio.currentTime = 0;
                    otherAudio.closest('.sound')?.classList.remove('sound-playing');
                }
            });

            if (audio.paused) {
                audio.play();
                this.classList.add('sound-playing');
                this.title = window.wikiApp.t('Web.ClickToStop', 'Click to stop');
            } else {
                audio.pause();
                audio.currentTime = 0;
                this.classList.remove('sound-playing');
                this.title = window.wikiApp.t('Web.ClickToPlay', 'Click to play');
            }
        });
    });

    // 5. NPC/Item Infobox Mode Switch (模式切换 Tab)
    const tabs = document.querySelectorAll('.modesbox .modetabs .tab');
    tabs.forEach(tab => {
        tab.addEventListener('click', function () {
            const siblings = this.parentElement.children;
            for (let sib of siblings) {
                sib.classList.remove('current');
            }
            this.classList.add('current');

            const box = this.closest('.modesbox');
            if (!box) return;

            box.classList.remove('c-normal', 'c-expert', 'c-master');
            if (this.classList.contains('normal')) {
                box.classList.add('c-normal');
            } else if (this.classList.contains('expert')) {
                box.classList.add('c-expert');
            } else if (this.classList.contains('master')) {
                box.classList.add('c-master');
            }
        });
    });

    // 6. 首页切换显示
    if (document.querySelector('#box-wikiheader-toggle-link')) {
        const toggleBtn = document.querySelector('#box-wikiheader #box-wikiheader-toggle-link');
        const wikiHeader = document.querySelector('#box-wikiheader');
        const content = document.querySelector('#content');

        if (!toggleBtn || !wikiHeader || !content) return;
        if (toggleBtn.dataset.toggleBound === 'true') return;
        toggleBtn.dataset.toggleBound = 'true';

        function debounce(func, wait) {
            let timeout;
            return function () {
                const context = this, args = arguments;
                clearTimeout(timeout);
                timeout = setTimeout(() => func.apply(context, args), wait);
            };
        }

        function updateHeaderState() {
            const width = window.innerWidth;
            if (width < 1300) {
                wikiHeader.classList.add('collapsable');
            } else {
                wikiHeader.classList.remove('collapsable');
            }
            if (width < 730) {
                wikiHeader.classList.add('collapsed');
            } else {
                wikiHeader.classList.remove('collapsed');
            }
        }

        updateHeaderState();
        headerResizeHandler = debounce(updateHeaderState, 200);
        window.addEventListener('resize', headerResizeHandler);

        toggleBtn.addEventListener('click', function () {
            wikiHeader.classList.toggle('collapsed');
        });
    }

    // 7. 表格展开和折叠功能
    function initToggleBox() {
        if (!window._toggleBoxInitialized) {
            document.addEventListener('click', function (event) {
                const handle = event.target.closest('.trw-togglehandle');
                if (handle) {
                    const toggleable = handle.closest('.trw-toggleable');
                    if (toggleable) {
                        toggleable.classList.toggle('toggled');
                        toggleable.classList.toggle('not-toggled');
                        requestAnimationFrame(() => window.wikiApp.refreshWideTables(toggleable));
                    }
                }
            });
            window._toggleBoxInitialized = true;
        }

        const anchor = window.location.hash.substring(1);
        if (anchor) {
            const targetId = decodeURI(anchor).replaceAll(' ', '_');
            const target = document.getElementById(targetId);

            if (target) {
                let parent = target.parentElement;
                while (parent) {
                    if (parent.matches('.trw-toggleable.trw-toggled-with-anchor')) {
                        parent.classList.add('toggled');
                        parent.classList.remove('not-toggled');
                    }
                    parent = parent.parentElement;
                }
            }
        }
    }
    initToggleBox();

    // 8. 表格头尾处理
    function emulateTHeadAndFoot(table) {
        if (!table || table.tagName.toLowerCase() !== 'table') return;
        const tbody = table.querySelector(':scope > tbody') || table;
        const rows = Array.from(tbody.querySelectorAll(':scope > tr'));

        if (!table.tHead) {
            const thead = document.createElement('thead');
            for (let row of rows) {
                if (row.querySelector('td')) break;
                thead.appendChild(row);
            }
            if (thead.children.length > 0) {
                table.insertBefore(thead, tbody);
            }
        }

        if (!table.tFoot) {
            const tfoot = document.createElement('tfoot');
            let tfootRows = [];
            let remainingCellRowSpan = 0;
            const remainingRows = Array.from(tbody.querySelectorAll(':scope > tr'));

            for (let row of remainingRows) {
                const cells = row.querySelectorAll('td');
                for (let cell of cells) {
                    remainingCellRowSpan = Math.max(cell.rowSpan, remainingCellRowSpan);
                }
                if (remainingCellRowSpan > 0) {
                    tfootRows = [];
                    remainingCellRowSpan--;
                } else {
                    tfootRows.push(row);
                }
            }

            if (tfootRows.length > 0) {
                for (let row of tfootRows) {
                    tfoot.appendChild(row);
                }
                table.appendChild(tfoot);
            }
        }
    }
    document.querySelectorAll('table').forEach(table => {
        emulateTHeadAndFoot(table);
    });

    window.wikiApp.initHandyScrollForTables();
}

window.wikiApp.start({
    homePage: "Spirit Mod Wiki",
    headingId: "firstHeading",
    homeHeadingId: "firstHeading",
    lastModifiedPrefix: "This page was last edited on ",
    homePageClass: "rootpage-Spirit_Mod_Wiki",
    openImageLinks: true,
    sourceUrl: (title) => "https://spiritmod.wiki.gg/wiki/" + encodeURIComponent(title.replace(/ /g, "_")),
    refresh
});
