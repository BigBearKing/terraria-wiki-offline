/**
 * 通用 Apple HIG 四级色阶动态重映射引擎 (apple-theme-engine.js)
 *
 * 定位：保留各 MediaWiki 站点的原生布局与组件几何（.wikitable / .infobox / 制作树 /
 * .navbox / .toc / 网格排版），将任意原站颜色体系（棕/红/暗灰/深蓝/白底）统一
 * 重映射到 App 的 Apple HIG 4 级亮/暗色阶，零外部依赖、零 CSS filter（不破坏
 * handy-scroll 的 position: fixed 与 Viewer.js），所有贴图/图标/Logo 保持原色。
 */
(function () {
    "use strict";

    const STYLE_VARS_ID = "ws-apple-theme-vars";
    const STYLE_RULES_ID = "ws-apple-theme-rules";
    const COLOR_KEYWORD_SKIP = new Set([
        "transparent", "inherit", "initial", "unset", "revert", "revert-layer",
        "currentcolor", "none", "auto"
    ]);
    const LITERAL_COLOR_RE =
        /#(?:[0-9a-f]{3,4}|[0-9a-f]{6}|[0-9a-f]{8})\b|(?:rgba?|hsla?|hwb|lab|lch|oklab|oklch)\([^)]*\)|color-mix\([^)]*\)/gi;

    let probeEl = null;
    let currentIsDark = false;
    let baselineLuminance = null;
    let cachedRootVarDefs = null;
    let cachedSiteRules = null;
    let observer = null;
    let observerPending = false;

    function ensureProbe() {
        if (!probeEl || !probeEl.isConnected) {
            probeEl = document.createElement("div");
            probeEl.id = "ws-apple-color-probe";
            probeEl.style.cssText =
                "position:fixed;width:0;height:0;opacity:0;pointer-events:none;visibility:hidden;contain:strict;";
            (document.body || document.documentElement).appendChild(probeEl);
        }
        return probeEl;
    }

    function parseRgbaString(str) {
        if (!str) return null;
        const m = str.match(/rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:\s*[,/]\s*([\d.]+%?))?\s*\)/i);
        if (!m) return null;
        let a = 1;
        if (m[4] !== undefined) {
            a = m[4].endsWith("%") ? parseFloat(m[4]) / 100 : parseFloat(m[4]);
        }
        return { r: Number(m[1]), g: Number(m[2]), b: Number(m[3]), a };
    }

    function resolveCssColor(expr, isBg = false) {
        if (!expr) return null;
        const trimmed = expr.trim();
        if (!trimmed || COLOR_KEYWORD_SKIP.has(trimmed.toLowerCase())) return null;
        const probe = ensureProbe();
        if (isBg) {
            probe.style.background = "";
            probe.style.backgroundColor = "";
            probe.style.background = trimmed;
            const c = parseRgbaString(window.getComputedStyle(probe).backgroundColor);
            if (c && c.a > 0.005) return c;
            // 处理仅含 linear-gradient 的情况：抽取第一个色值作为代表色
            const match = trimmed.match(LITERAL_COLOR_RE);
            if (match && match.length > 0) {
                probe.style.color = "";
                probe.style.color = match[0];
                return parseRgbaString(window.getComputedStyle(probe).color);
            }
            return null;
        } else {
            probe.style.color = "";
            probe.style.color = trimmed;
            return parseRgbaString(window.getComputedStyle(probe).color);
        }
    }

    function rgbToHsl(r, g, b) {
        const rn = r / 255;
        const gn = g / 255;
        const bn = b / 255;
        const max = Math.max(rn, gn, bn);
        const min = Math.min(rn, gn, bn);
        const l = (max + min) / 2;
        if (max === min) return { h: 0, s: 0, l };
        const d = max - min;
        const s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        let h;
        if (max === rn) h = (gn - bn) / d + (gn < bn ? 6 : 0);
        else if (max === gn) h = (bn - rn) / d + 2;
        else h = (rn - gn) / d + 4;
        return { h: Math.round(h * 60), s, l };
    }

    function perceivedLuminance(c) {
        return (0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b) / 255;
    }

    function isVividSemanticColor(hsl) {
        // 饱和度高且不在极黑/极白区间的颜色视为语义色（如稀有度、专家金、大师红、状态标记）
        return hsl.s >= 0.52 && hsl.l >= 0.16 && hsl.l <= 0.86;
    }

    /**
     * 将任意背景色映射到 Apple HIG 4 级表面阶梯（或语义色柔和填充）。
     * 通过与原站基准底色 L_base 的亮度差保留原站 4 级卡片嵌套层次。
     */
    function mapSurfaceColor(rgba, isDark, isElevatedHint = false) {
        if (!rgba || rgba.a <= 0.01) return "transparent";
        const hsl = rgbToHsl(rgba.r, rgba.g, rgba.b);
        const lum = perceivedLuminance(rgba);
        const baseL = baselineLuminance ?? (lum < 0.45 ? 0.25 : 0.98);

        // 1) 高饱和语义底色（如专家橙金、大师暗红、警告黄、成功绿）保留色相并调和为 Apple 柔色底
        if (isVividSemanticColor(hsl)) {
            const sat = Math.min(82, Math.round(hsl.s * 85));
            if (rgba.a < 0.85) {
                const alpha = isDark ? 0.22 : 0.15;
                const light = isDark ? 48 : 48;
                return `hsla(${hsl.h}, ${sat}%, ${light}%, ${alpha})`;
            }
            const light = isDark ? 24 : 91;
            return `hsl(${hsl.h}, ${Math.min(62, sat)}%, ${light}%)`;
        }

        // 2) 半透明中性叠加层（如 rgba(20,20,20,0.25) / rgba(255,255,255,0.2)）映射到 Apple 半透明填充
        if (rgba.a < 0.82) {
            return rgba.a < 0.22 ? "var(--ws-fill-1)" : "var(--ws-fill-2)";
        }

        // 3) 不透明中性/站点底色按相对基准亮度差映射到 Apple HIG Level 0~3
        const delta = Math.abs(lum - baseL);
        if (!isElevatedHint && delta < 0.045) return "var(--ws-surface-0)";
        if (delta < 0.13) return "var(--ws-surface-1)";
        if (delta < 0.26) return "var(--ws-surface-2)";
        return "var(--ws-surface-3)";
    }

    /**
     * 将任意文字色映射到 Apple HIG 主/次文本色，或保留高饱和语义色相并钳位对比度。
     */
    function mapTextColor(rgba, isDark, isLink = false, isVisited = false, isRedlink = false) {
        if (!rgba || rgba.a <= 0.01) return null;
        if (isRedlink) return "var(--ws-red)";
        if (isVisited) return "var(--ws-link-visited)";
        if (isLink) return "var(--ws-link)";

        const hsl = rgbToHsl(rgba.r, rgba.g, rgba.b);
        if (hsl.s >= 0.42 && hsl.l >= 0.14 && hsl.l <= 0.88) {
            // 保留语义文字色相（稀有度、Boss 阶段标注、Quote），按亮/暗背景强制保证 WCAG 可读亮度
            const sat = Math.min(92, Math.round(hsl.s * 95));
            let targetL;
            if (isDark) {
                // 暗底 (#1C1C1E) 上提亮到 66%~78%，蓝紫色略提更亮
                const minL = (hsl.h >= 210 && hsl.h <= 285) ? 72 : 66;
                targetL = Math.max(minL, Math.min(78, Math.round(hsl.l * 100)));
            } else {
                // 亮底 (#FFFFFF) 上压暗到 30%~42%，黄/青/绿色压更深确保清晰
                const maxL = (hsl.h >= 40 && hsl.h <= 195) ? 34 : 42;
                targetL = Math.min(maxL, Math.max(26, Math.round(hsl.l * 100)));
            }
            return rgba.a < 0.95
                ? `hsla(${hsl.h}, ${sat}%, ${targetL}%, ${rgba.a.toFixed(2)})`
                : `hsl(${hsl.h}, ${sat}%, ${targetL}%)`;
        }

        // 中性灰/白/黑字按与原站背景对比强弱映射到 Apple 主文本或次级文本
        const lum = perceivedLuminance(rgba);
        const baseL = baselineLuminance ?? 0.5;
        const contrastSpan = Math.abs(lum - baseL);
        if (rgba.a < 0.72 || contrastSpan < 0.36) {
            return "var(--ws-text-secondary)";
        }
        return "var(--ws-text-primary)";
    }

    function mapBorderColor(rgba, isDark) {
        if (!rgba || rgba.a <= 0.01) return "transparent";
        const hsl = rgbToHsl(rgba.r, rgba.g, rgba.b);
        if (isVividSemanticColor(hsl)) {
            const sat = Math.min(82, Math.round(hsl.s * 90));
            const light = isDark ? 56 : 46;
            return `hsla(${hsl.h}, ${sat}%, ${light}%, ${Math.min(0.85, rgba.a).toFixed(2)})`;
        }
        return "var(--ws-separator)";
    }

    function shouldSkipSelector(selectorText) {
        if (!selectorText) return true;
        const s = selectorText.toLowerCase();
        return s.includes("#p-logo") ||
            s.includes(".mw-wiki-logo") ||
            s.includes("#mw-head-base") ||
            s.includes(".sound-title") ||
            s.includes("handy-scroll");
    }

    function hasPreservedIconUrl(val) {
        if (!val || !/url\s*\(/i.test(val)) return false;
        // 保留内联 SVG 图标 / 声音图标 / 箭头图标，剥离整块背景贴图（Content-background / Theme_Top_Background / Site-background 等）
        if (/data:image\/svg\+xml/i.test(val)) return true;
        if (/Audio\.svg|redirect-(?:ltr|rtl)\.svg|Dlc\.svg|Hist\.svg|Main\.svg/i.test(val)) return true;
        return false;
    }

    function isDecorativeTextureUrl(val) {
        if (!val || !/url\s*\(/i.test(val)) return false;
        if (hasPreservedIconUrl(val)) return false;
        return /Site-background|Content-background|Navbar-background|Button-background|Notification-background|Theme_Border|background/i.test(val);
    }

    /**
     * 首次运行：在应用任何 Apple 覆写之前，采样原站基准底色、收集 :root 颜色变量与 /site-styles.css 字面色规则。
     */
    function captureSiteColorModel() {
        if (cachedRootVarDefs !== null) return;

        // 1. 测量原站基准亮度（从原站 :root 背景变量采样，避免读到 base.css 自己的 --ws-surface-0）
        const initialRootStyle = window.getComputedStyle(document.documentElement);
        let sampledBase = null;
        for (const baseVar of [
            "--theme-background",
            "--theme-content-background",
            "--theme-page-background-color",
            "--wiki-content-background-color",
            "--background-color-base"
        ]) {
            const val = initialRootStyle.getPropertyValue(baseVar).trim();
            if (val) {
                const c = resolveCssColor(val, true);
                if (c && c.a >= 0.35) {
                    sampledBase = perceivedLuminance(c);
                    break;
                }
            }
        }
        if (sampledBase === null) {
            const fg = resolveCssColor(initialRootStyle.getPropertyValue("--theme-text-color").trim() ||
                initialRootStyle.getPropertyValue("--wiki-content-text-color").trim(), false);
            sampledBase = fg && perceivedLuminance(fg) > 0.55 ? 0.22 : 0.96;
        }
        baselineLuminance = sampledBase;

        // 2. 收集 /site-styles.css 中的 :root 变量名、每个变量的实际消费角色（bg/text/border）与所有含字面颜色的样式规则
        const varNames = new Set();
        const varRoles = new Map(); // varName -> Set<'bg'|'text'|'border'>
        const varAliasDeps = new Map(); // varName -> Set<referencedVarName>
        const literalRules = [];
        const VAR_REF_RE = /var\(\s*(--[a-zA-Z0-9_-]+)/g;

        const recordVarUsage = (rawValue, role) => {
            if (!rawValue || !rawValue.includes("var(")) return;
            VAR_REF_RE.lastIndex = 0;
            let m;
            while ((m = VAR_REF_RE.exec(rawValue)) !== null) {
                const vName = m[1];
                if (!varRoles.has(vName)) varRoles.set(vName, new Set());
                varRoles.get(vName).add(role);
            }
        };

        const walkRules = (ruleList, mediaCondition = null) => {
            if (!ruleList) return;
            for (const rule of ruleList) {
                if (rule.type === CSSRule.STYLE_RULE) {
                    const sel = rule.selectorText || "";
                    const style = rule.style;

                    if (/^:root\b|^html\b/i.test(sel.trim())) {
                        for (let i = 0; i < style.length; i++) {
                            const prop = style[i];
                            if (prop.startsWith("--")) {
                                varNames.add(prop);
                                const vVal = style.getPropertyValue(prop);
                                if (vVal && vVal.includes("var(")) {
                                    VAR_REF_RE.lastIndex = 0;
                                    let m;
                                    while ((m = VAR_REF_RE.exec(vVal)) !== null) {
                                        if (!varAliasDeps.has(prop)) varAliasDeps.set(prop, new Set());
                                        varAliasDeps.get(prop).add(m[1]);
                                    }
                                }
                            }
                        }
                    }

                    if (shouldSkipSelector(sel)) continue;

                    // 记录普通规则中各 CSS 变量被用于背景/文字/边框的真实角色
                    recordVarUsage(style.getPropertyValue("background"), "bg");
                    recordVarUsage(style.getPropertyValue("background-color"), "bg");
                    recordVarUsage(style.getPropertyValue("background-image"), "bg");
                    recordVarUsage(style.getPropertyValue("color"), "text");
                    recordVarUsage(style.getPropertyValue("border-top-color"), "border");
                    recordVarUsage(style.getPropertyValue("border-right-color"), "border");
                    recordVarUsage(style.getPropertyValue("border-bottom-color"), "border");
                    recordVarUsage(style.getPropertyValue("border-left-color"), "border");
                    recordVarUsage(style.getPropertyValue("outline-color"), "border");

                    const propsToRecord = [];
                    const checkProp = (propName, role) => {
                        const raw = style.getPropertyValue(propName);
                        if (!raw) return;
                        const trimmed = raw.trim();
                        if (!trimmed || COLOR_KEYWORD_SKIP.has(trimmed.toLowerCase())) return;
                        // 若该声明纯粹引用已被 Pass 1 重映射的 var(--*)，无需重复生成规则
                        if (/^var\(--[^)]+\)$/i.test(trimmed)) return;
                        if (role === "bg" && hasPreservedIconUrl(trimmed)) return;
                        if (role === "bg" && !LITERAL_COLOR_RE.test(trimmed) && !isDecorativeTextureUrl(trimmed)) {
                            LITERAL_COLOR_RE.lastIndex = 0;
                            // 可能是命名颜色（如 background: white / #content background: gray）
                            const resolved = resolveCssColor(trimmed, true);
                            if (!resolved) return;
                            propsToRecord.push({ prop: propName, role, raw: trimmed, rgba: resolved });
                            return;
                        }
                        LITERAL_COLOR_RE.lastIndex = 0;
                        const resolved = resolveCssColor(trimmed, role === "bg");
                        if (resolved || (role === "bg" && isDecorativeTextureUrl(trimmed))) {
                            propsToRecord.push({ prop: propName, role, raw: trimmed, rgba: resolved });
                        }
                    };

                    checkProp("background-color", "bg");
                    checkProp("background-image", "bg-img");
                    checkProp("color", "text");
                    checkProp("border-top-color", "border");
                    checkProp("border-right-color", "border");
                    checkProp("border-bottom-color", "border");
                    checkProp("border-left-color", "border");
                    checkProp("outline-color", "border");

                    if (propsToRecord.length > 0) {
                        literalRules.push({ selector: sel, media: mediaCondition, props: propsToRecord });
                    }
                } else if (rule.cssRules) {
                    const nextMedia = rule.type === CSSRule.MEDIA_RULE
                        ? (mediaCondition ? `${mediaCondition} and ${rule.conditionText}` : rule.conditionText)
                        : mediaCondition;
                    walkRules(rule.cssRules, nextMedia);
                }
            }
        };

        for (const sheet of document.styleSheets) {
            const href = sheet.href || "";
            if (!href.includes("/site-styles.css")) continue;
            try {
                walkRules(sheet.cssRules);
            } catch (_) { }
        }

        // 2.5 传递变量别名角色（例如 --custom-mode-theme-background-color: var(--theme-accent-color) 时，
        // 若外层被用作 bg，则其引用的 --theme-accent-color 也继承 bg 角色，绝不会误判为 text）
        for (let pass = 0; pass < 3; pass++) {
            for (const [aliasVar, targets] of varAliasDeps.entries()) {
                const roles = varRoles.get(aliasVar);
                if (!roles || roles.size === 0) continue;
                for (const target of targets) {
                    if (!varRoles.has(target)) varRoles.set(target, new Set());
                    for (const r of roles) varRoles.get(target).add(r);
                }
            }
        }

        // 3. 解析每个 :root 变量的原始颜色值并分类（优先依据真实消费角色，再用变量名兜底）
        const rootStyle = window.getComputedStyle(document.documentElement);
        const varDefs = [];
        for (const name of varNames) {
            const lower = name.toLowerCase();
            // 绝不碰尺寸、间距、字体、Logo、图标、纯 RGB 数字元组（*--rgb）与我们自己的 --ws-* 变量
            if (lower.startsWith("--ws-") ||
                lower.endsWith("--rgb") ||
                lower.endsWith("-rgb") ||
                lower.includes("top-background") ||
                lower.includes("logo") ||
                lower.includes("icon") ||
                lower.includes("font") ||
                lower.includes("width") ||
                lower.includes("height") ||
                lower.includes("size") ||
                lower.includes("radius") ||
                lower.includes("padding") ||
                lower.includes("margin") ||
                lower.includes("gap") ||
                lower.includes("scale") ||
                lower.includes("offset") ||
                lower.includes("filter") ||
                lower.includes("ooui")) {
                continue;
            }

            const rawVal = rootStyle.getPropertyValue(name).trim();
            if (!rawVal) continue;

            const usedRoles = varRoles.get(name);
            let role = null;
            if (lower.includes("shadow")) {
                role = "shadow";
            } else if (lower.includes("redlink") || lower.includes("destructive") || lower.includes("error") || lower.includes("alert")) {
                role = "redlink";
            } else if (lower.includes("visited")) {
                role = "visited";
            } else if (lower.includes("link") || lower.includes("progressive")) {
                role = "link";
            } else if (lower.includes("background") || lower.includes("surface") || lower.includes("-bg")) {
                role = "bg";
            } else if (lower.includes("border") || lower.includes("-hr-") || lower.endsWith("-hr") || lower.includes("separator") || lower.includes("divider")) {
                role = "border";
            } else if (usedRoles && usedRoles.has("bg") && !lower.includes("text") && !lower.includes("label")) {
                // 真实消费在 background/background-color 中（如瑟银 --theme-accent-color），强制按背景色阶映射
                role = "bg";
            } else if (usedRoles && usedRoles.has("border") && !usedRoles.has("text")) {
                role = "border";
            } else if (lower.includes("text") || lower.includes("heading") || lower.includes("label") || lower.includes("color")) {
                role = "text";
            }

            if (!role) continue;
            if (role === "bg" && hasPreservedIconUrl(rawVal)) continue;

            const rgba = role === "shadow" ? null : resolveCssColor(rawVal, role === "bg");
            if (role === "shadow" || rgba || (role === "bg" && isDecorativeTextureUrl(rawVal))) {
                varDefs.push({ name, role, raw: rawVal, rgba });
            }
        }

        cachedRootVarDefs = varDefs;
        cachedSiteRules = literalRules;
    }

    function buildAppleRootVarsCss(isDark) {
        if (!cachedRootVarDefs || cachedRootVarDefs.length === 0) return "";
        const decls = [];

        for (const v of cachedRootVarDefs) {
            const lower = v.name.toLowerCase();
            if (v.role === "shadow") {
                if (lower.includes("widget")) {
                    decls.push(`${v.name}:var(--ws-card-shadow)`);
                } else {
                    decls.push(`${v.name}:none`);
                }
                continue;
            }
            if (v.role === "redlink") {
                decls.push(`${v.name}:var(--ws-red)`);
                continue;
            }
            if (v.role === "visited") {
                decls.push(`${v.name}:var(--ws-link-visited)`);
                continue;
            }
            if (v.role === "link") {
                decls.push(`${v.name}:var(--ws-link)`);
                continue;
            }
            if (v.role === "border") {
                decls.push(`${v.name}:${mapBorderColor(v.rgba, isDark)}`);
                continue;
            }
            if (v.role === "bg") {
                const isMainBg = lower === "--theme-background" ||
                    lower === "--theme-content-background" ||
                    lower === "--theme-page-background-color" ||
                    lower === "--wiki-content-background-color" ||
                    lower === "--background-color-base";
                const isHeaderOrAccent = lower.includes("heading") || lower.includes("header") || lower.includes("accent") || lower.includes("highlight") || lower.includes("button");
                const isBox = lower.includes("box") || lower.includes("secondary") || lower.includes("card") || lower.includes("table") || lower.includes("toc");

                if (isMainBg) {
                    decls.push(`${v.name}:var(--ws-surface-0)`);
                } else if (isHeaderOrAccent && (!v.rgba || !isVividSemanticColor(rgbToHsl(v.rgba.r, v.rgba.g, v.rgba.b)))) {
                    decls.push(`${v.name}:var(--ws-surface-2)`);
                } else if (v.rgba) {
                    const mapped = mapSurfaceColor(v.rgba, isDark, isBox || isHeaderOrAccent);
                    decls.push(`${v.name}:${mapped}`);
                } else {
                    decls.push(`${v.name}:${isHeaderOrAccent ? "var(--ws-surface-2)" : "var(--ws-surface-1)"}`);
                }
                continue;
            }
            if (v.role === "text") {
                const isSubtle = lower.includes("subtle") || lower.includes("muted") || lower.includes("secondary") || lower.includes("placeholder") || lower.includes("disabled");
                if (isSubtle) {
                    decls.push(`${v.name}:var(--ws-text-secondary)`);
                } else {
                    const mapped = mapTextColor(v.rgba, isDark, false, false, false);
                    if (mapped) decls.push(`${v.name}:${mapped}`);
                }
            }
        }

        if (decls.length === 0) return "";
        return `@layer site-styles { :root, html.light, html.dark { ${decls.join(";")}; } }`;
    }

    function buildAppleLiteralRulesCss(isDark) {
        if (!cachedSiteRules || cachedSiteRules.length === 0) return "";
        const chunks = [];

        for (const r of cachedSiteRules) {
            const selLower = r.selector.toLowerCase();
            const isLinkSel = /(?:^|[\s,>+~])a(?:[:.\[#\s,>+~]|$)/.test(selLower);
            const isVisitedSel = isLinkSel && selLower.includes(":visited");
            const isRedlinkSel = isLinkSel && (selLower.includes(".new") || selLower.includes("redlink"));
            const isElevatedSel = /\.(?:infobox|navbox|toc|ambox|message-box|mbox|thumbinner|wikitable|box|card|panel|tabber)\b|(?:\bth\b|\bpre\b|\bcode\b)/i.test(selLower);

            const decls = [];
            for (const p of r.props) {
                if (p.role === "bg-img") {
                    if (isDecorativeTextureUrl(p.raw) || /linear-gradient/i.test(p.raw)) {
                        decls.push("background-image:none");
                    }
                    continue;
                }
                if (p.role === "bg") {
                    if (p.rgba) {
                        decls.push(`${p.prop}:${mapSurfaceColor(p.rgba, isDark, isElevatedSel)}`);
                    }
                    continue;
                }
                if (p.role === "text") {
                    const mapped = mapTextColor(p.rgba, isDark, isLinkSel, isVisitedSel, isRedlinkSel);
                    if (mapped) decls.push(`${p.prop}:${mapped}`);
                    continue;
                }
                if (p.role === "border") {
                    decls.push(`${p.prop}:${mapBorderColor(p.rgba, isDark)}`);
                }
            }

            if (decls.length > 0) {
                const ruleText = `${r.selector}{${decls.join(";")}}`;
                chunks.push(r.media ? `@media ${r.media}{${ruleText}}` : ruleText);
            }
        }

        if (chunks.length === 0) return "";
        return `@layer site-styles {\n${chunks.join("\n")}\n}`;
    }

    function upsertStyleTag(id, cssText) {
        let el = document.getElementById(id);
        if (!cssText) {
            if (el) el.remove();
            return;
        }
        if (!el) {
            el = document.createElement("style");
            el.id = id;
            document.head.appendChild(el);
        }
        el.textContent = cssText;
    }

    /**
     * Pass 3：处理正文 HTML 里的内联 style="background:...; color:...; border-color:..."
     * （例如物品稀有度彩色文字、Boss 阶段彩色标注、模板内联底色表格）。
     */
    function remapInlineStyles(rootEl, isDark) {
        if (!rootEl) return;
        const nodes = rootEl.querySelectorAll("[style]");
        for (const el of nodes) {
            if (el.id === "ws-apple-color-probe" || el.closest("#p-logo")) continue;

            // 缓存原始内联颜色，保证亮/暗反复切换无损可逆
            if (el.dataset.wsInlineCaptured !== "1") {
                el.dataset.wsInlineCaptured = "1";
                if (el.style.backgroundColor) el.dataset.wsOrigBg = el.style.backgroundColor;
                if (el.style.background && !el.style.backgroundColor) el.dataset.wsOrigBgShort = el.style.background;
                if (el.style.color) el.dataset.wsOrigColor = el.style.color;
                if (el.style.borderColor) el.dataset.wsOrigBorder = el.style.borderColor;
            }

            const origBg = el.dataset.wsOrigBg || el.dataset.wsOrigBgShort;
            if (origBg && !hasPreservedIconUrl(origBg)) {
                const bgRgba = resolveCssColor(origBg, true);
                if (bgRgba) {
                    el.style.setProperty("background-color", mapSurfaceColor(bgRgba, isDark, true));
                    if (el.dataset.wsOrigBgShort && /linear-gradient/i.test(origBg)) {
                        el.style.setProperty("background-image", "none");
                    }
                }
            }

            if (el.dataset.wsOrigColor) {
                const fgRgba = resolveCssColor(el.dataset.wsOrigColor, false);
                if (fgRgba) {
                    const mappedFg = mapTextColor(fgRgba, isDark, el.tagName === "A", false, false);
                    if (mappedFg) el.style.setProperty("color", mappedFg);
                }
            }

            if (el.dataset.wsOrigBorder) {
                const bdRgba = resolveCssColor(el.dataset.wsOrigBorder, false);
                if (bdRgba) {
                    el.style.setProperty("border-color", mapBorderColor(bdRgba, isDark));
                }
            }
        }
    }

    let isActive = false;

    function restoreInlineStyles(rootEl) {
        if (!rootEl) return;
        const nodes = rootEl.querySelectorAll("[data-ws-inline-captured='1']");
        for (const el of nodes) {
            if (el.dataset.wsOrigBg !== undefined) el.style.backgroundColor = el.dataset.wsOrigBg;
            else if (el.dataset.wsOrigBgShort !== undefined) el.style.background = el.dataset.wsOrigBgShort;
            if (el.dataset.wsOrigColor !== undefined) el.style.color = el.dataset.wsOrigColor;
            if (el.dataset.wsOrigBorder !== undefined) el.style.borderColor = el.dataset.wsOrigBorder;
        }
    }

    function ensureObserver() {
        if (observer) return;
        const target = document.getElementById("mw-content-text");
        if (!target) return;
        observer = new MutationObserver(() => {
            if (!isActive || observerPending) return;
            observerPending = true;
            requestAnimationFrame(() => {
                observerPending = false;
                if (isActive) {
                    remapInlineStyles(document.getElementById("mw-content-text"), currentIsDark);
                }
            });
        });
        observer.observe(target, { childList: true, subtree: true });
    }

    function apply(isDark) {
        isActive = true;
        currentIsDark = Boolean(isDark);
        captureSiteColorModel();

        upsertStyleTag(STYLE_VARS_ID, buildAppleRootVarsCss(currentIsDark));
        upsertStyleTag(STYLE_RULES_ID, buildAppleLiteralRulesCss(currentIsDark));
        remapInlineStyles(document.getElementById("mw-content-text"), currentIsDark);
        ensureObserver();
    }

    function reset() {
        isActive = false;
        upsertStyleTag(STYLE_VARS_ID, "");
        upsertStyleTag(STYLE_RULES_ID, "");
        restoreInlineStyles(document.getElementById("mw-content-text"));
    }

    window.appleThemeEngine = {
        apply,
        reset,
        refreshInline: () => {
            if (isActive) remapInlineStyles(document.getElementById("mw-content-text"), currentIsDark);
        }
    };
})();
