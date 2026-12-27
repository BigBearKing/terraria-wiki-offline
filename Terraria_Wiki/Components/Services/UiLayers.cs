namespace Terraria_Wiki.Services;

/// <summary>
/// 全应用 UI 浮层层级（z-index）与返回键关闭顺序的唯一真源。
/// 数值与 <c>wwwroot/css/app.css</c> 中的 <c>--z-*</c> 变量保持 1:1 一致：
/// 视觉上层级越高的浮层，按返回键时越优先关闭。
/// </summary>
public static class UiLayers
{
    // L1: 页内下拉控件（必须低于 PageHeader，确保列表上滑时标题头可正常压住）
    public const int DropdownMask = 100;
    public const int DropdownTrigger = 101;
    public const int DropdownMenu = 102;

    // L2: 吸顶标题头与页头内下拉菜单
    public const int HeaderMenuMask = 199;
    public const int PageHeader = 200;
    public const int HeaderMenu = 201;

    // L3: 搜索与悬浮条
    public const int SearchMask = 210;
    public const int SearchPanel = 211;

    // L4: 全局工具面板与抽屉
    public const int LogPanel = 300;
    public const int MoreListMask = 310;
    public const int MoreList = 311;
    public const int SidebarMask = 320;
    public const int Sidebar = 321;

    // L5: 全局模态卡片（通过 MainLayout 的 modal-root 渲染在最顶层）
    public const int ModalMask = 400;
    public const int Modal = 401;

    // L6: MAUI 原生浮层（永远高于 Blazor WebView 内所有 CSS 层级）
    public const int NativeFindPanel = 500;
}
