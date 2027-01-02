# UI 设计语言规范（Apple HIG 极简阅读风）

本文档定义了本应用（宿主 Blazor UI + 通用 MediaWiki 阅读壳）的统一视觉设计系统。所有新页面、新弹窗与样式重构均以此为唯一准绳，禁止随意引入散装色值、圆角或过渡曲线。

> 核心原则：**克制、通透、内容至上**。UI 退居背景，靠细腻的 4 级冷灰阶梯、半透明交互填充与同心圆角建立秩序，把视觉注意力留给百科阅读内容。

---

## 1. 色彩系统（Color Tokens）

定义源文件：
- 宿主应用：`Terraria_Wiki/wwwroot/css/variables.css`
- 通用阅读壳：`Terraria_Wiki/Resources/Raw/Web/_generic_mediawiki/theme/light.css` & `dark.css`

### 1.1 4 级表面色阶（Surface Elevation）

| 层级 | 宿主 Token | 阅读壳 Token | 浅色 (Light) | 深色 (Dark) | 适用元素 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Level 0** | `--surface-0` (`--bg-color`) | `--ws-surface-0` | `#FFFFFF` (`systemBackground`) | `#1C1C1E` (`systemGray6`) | 主画布、顶栏、激活标签、正文阅读底（顶栏与正文零色差无缝衔接） |
| **Level 1** | `--surface-1` (`--bg-color-secondary`) | `--ws-surface-1` | `#F2F2F7` (`systemGray6`) | `#2C2C2E` (`systemGray5`) | 侧栏、标签条、分组卡片、设置卡、表格/信息框/导航框/目录底 |
| **Level 2** | `--surface-2` (`--bg-color-tertiary`) | `--ws-surface-2` | `#E5E5EA` (`systemGray5`) | `#3A3A3C` (`systemGray4`) | 暗色浮层/弹窗/下拉、表头 `<th>`、嵌套二级表格、卡片内代码块 |
| **Level 3** | `--surface-3` (`--bg-color-quaternary`) | `--ws-surface-3` | `#D1D1D6` (`systemGray4`) | `#48484A` (`systemGray3`) | 三级嵌套容器、开关关闭轨道、深层表头与排序悬停 |
| **Elevated** | `--surface-elevated` | — | `#FFFFFF` + `--popover-shadow` | `#3A3A3C` + `--popover-shadow` | 弹窗 Modal、下拉菜单、悬浮搜索框、日志抽屉、`MoreList` |

> **关键规则**：
> - 静态 `Level 1` 卡片**不加阴影**，纯靠底色与 `Level 0` 拉开层次。
> - 浮在内容上方的控件（如窄屏悬浮搜索框、弹窗、下拉菜单）**必须使用不透明的 `--surface-elevated`**，严禁使用半透明 `--hover-bg` 防止底层正文透字。
> - 弹窗内的输入框/日志区（凹槽）用 `--bg-color-secondary`（`Level 1`），与 `--surface-elevated` 形成柔和的深浅反差。

### 1.2 4 级语义文本色（Label Hierarchy）

| 层级 | 宿主 Token | 阅读壳 Token | 浅色 (Light) | 深色 (Dark) | 适用元素 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **1 级主文字** | `--text-primary` | `--ws-text-1` | `#1D1D1F` | `#F5F5F7` | 标题、正文、按钮主标签（柔化黑白防炫光） |
| **2 级次文字** | `--text-secondary` | `--ws-text-2` | `rgba(60, 60, 67, 0.60)` | `rgba(235, 235, 245, 0.60)` | 副标题、说明、图注、页脚、时间 |
| **3 级弱文字** | `--text-tertiary` | `--ws-text-3` | `rgba(60, 60, 67, 0.30)` | `rgba(235, 235, 245, 0.30)` | 占位符、禁用文案、次级提示 |
| **4 级微文字** | `--text-quaternary` | `--ws-text-4` | `rgba(60, 60, 67, 0.18)` | `rgba(235, 235, 245, 0.18)` | 水印、极弱装饰 |

### 1.3 交互填充、分隔线与语义强调色

- **交互填充**：统一使用半透明 Apple System Fill，自动适配任意表面底色：
  - 悬停 `--hover-bg`：Light `rgba(120, 120, 128, 0.12)` ｜ Dark `rgba(120, 120, 128, 0.24)`
  - 按下 `--pressed-bg`：Light `rgba(120, 120, 128, 0.20)` ｜ Dark `rgba(120, 120, 128, 0.36)`
- **分隔线**：统一使用 `--separator-color`（Light `rgba(60, 60, 67, 0.22)` ｜ Dark `rgba(84, 84, 88, 0.65)`），禁止拿 `--hover-bg` 或 `--text-secondary` 充当边框。
- **4 组语义强调色**（均提供 `primary` 100% / `secondary` 60% / `tertiary` 16% 浅底三档）：
  - 蓝（主操作/选中）：Light `#0088FF` ｜ Dark `#0091FF`（阅读正文链接采用高对比度 `#0066CC` / `#2997FF`）
  - 绿（成功/导出）：Light `#34C759` ｜ Dark `#30D158`
  - 红（危险/删除/失败）：Light `#FF383C` ｜ Dark `#FF4245`（红链柔化 `#D70015` / `#FF6961`）
  - 黄（高亮/警告）：Light `#FFCC00` ｜ Dark `#FFD600`

---

## 2. 几何圆角体系（Concentric Radius）

遵循同心圆角原则：**外层圆角 ≈ 内层圆角 + 内边距**。全站只允许使用以下 5 档 Token：

| Token | 数值 | 适用组件 |
| :--- | :--- | :--- |
| `--radius-xs` | `6px` | 徽章、行内代码、搜索高亮块、小缩略图 |
| `--radius-sm` | `8px` | 小按钮、图标按钮、下拉菜单项、侧栏导航项、Tab 顶部圆角 |
| `--radius-md` | `12px` | 大按钮、行项（`RowButton.Row`）、输入行、下拉菜单外框（`4px` 内边距 + `8px` 项 = `12px`）、`MoreList`、小型浮层 |
| `--radius-lg` | `16px` | 分组卡片（`RowButton.Card` / `Settings`）、统计面板、导入区、模态弹窗 Modal、日志面板 |
| `--radius-pill` | `9999px` | 搜索框、语言筛选胶囊、状态标签、进度条、开关轨道、Toast |

---

## 3. 间距网格（4px / 8px Grid）

全站 `padding`、`gap`、`margin` 严格取自 4px 倍数阶梯，避免出现 `7px`、`13px`、`15px`、`18px` 等随意数字：

| Token | 数值 | 常见用途 |
| :--- | :--- | :--- |
| `--space-1` | `4px` | 紧凑图标间距、下拉外框内边距 |
| `--space-2` | `8px` | 按钮组间距、标题与正文间距、控件内小间隙 |
| `--space-3` | `12px` | 列表行内边距、卡片之间纵向间距、区块内元素间距 |
| `--space-4` | `16px` | 页面左右留白（`--page-gutter`）、卡片内边距、主要区块间距 |
| `--space-5` | `20px` | 弹窗内边距、统计面板内边距 |
| `--space-6` | `24px` | 大区块留白、空状态间距 |

---

## 4. 字号与排版阶梯（Typography Scale）

| Token | 尺寸 | 推荐字重 / 行高 | 用途 |
| :--- | :--- | :--- | :--- |
| `--font-size-page-title` | `1.375rem` (`22px`) | `700` / `1.25` | 页面大标题（`PageHeader`） |
| `--font-size-section` | `1.0625rem` (`17px`) | `600` / `1.3` | 弹窗标题、分区标题、日志标题 |
| `--font-size-body` | `0.9375rem` (`15px`) | `500`（标题）/ `400`（正文）/ `1.45` | 列表主标题、表单项、正文 |
| `--font-size-sub` | `0.8125rem` (`13px`) | `400` / `1.4` | 副标题、卡片描述、辅助说明 |
| `--font-size-caption` | `0.75rem` (`12px`) | `500` / `1.2` | 徽章、进度计数、时间戳 |

> 动态变化的数字（下载百分比、文件大小、缩放比例、命中计数）统一启用 `font-variant-numeric: tabular-nums`，避免刷新时宽度抖动。

---

## 5. 动效与交互规范

- **统一曲线**：`--ease-apple: cubic-bezier(0.25, 0.1, 0.25, 1)`
- **两档时长**：
  - `--duration-fast: 150ms`：悬停、按下、Tab 切换、开关滑动、边框聚焦
  - `--duration-normal: 240ms`：弹窗显隐、菜单展开、侧栏与抽屉过渡
- **悬停媒体查询**：所有 `:hover` 样式必须包裹在 `@media (hover: hover) and (pointer: fine)` 中，防止触屏设备点击后残留悬停态。
- **弹窗与层级规范**：
  - 模态弹窗一律放进 `<SectionContent SectionName="modal-root">` 传送门；
  - 遮罩与浮层 `z-index` 严格使用 `UiLayers` 常量（返回键关闭顺序自动按 `z-index` 降序联动）。

---

## 6. 现有标准基础组件（优先复用）

开发新界面时优先组合以下组件，不再重复造轮子：
- `PageHeader`：统一页面标题头与返回箭头（固定内容高度 32px / 总高 52px）
- `ActionButton`：主按钮 / 小按钮 / 胶囊筛选 / 描边按钮 / 链接按钮
- `IconButton`：纯图标圆形 / 方形按钮
- `RowButton`：卡片行（`Card`）与普通列表行（`Row`），统一悬停/按下/选中态
- `CustomSelect` / `SwitchToggle`：下拉选择器与开关
- `Mask` / `Toast`：统一遮罩（联动返回键）与底部轻提示
