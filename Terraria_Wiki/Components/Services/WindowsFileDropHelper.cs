#if WINDOWS
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Terraria_Wiki.Services;

/// <summary>
/// Win32 WM_DROPFILES 文件拖放接管器（NativeAOT 安全）。
///
/// 为什么需要它：WinUI 3 的 AllowDrop 底层走 WinRT CoreDragDropManager，
/// 在 Windows 10（尤其内置 Administrator / 关闭 UAC EnableLUA=0 / WebView2 子窗口拦截场景）
/// 以及管理员权限运行（UIPI 隔离）下会彻底失效，拖文件只显示禁止图标 🚫。
///
/// 这里直接用 Win32 原生通道：
///   1. ChangeWindowMessageFilterEx 放行 WM_DROPFILES / WM_COPYDATA / WM_COPYGLOBALDATA（穿透 UIPI）；
///   2. 枚举并 RevokeDragDrop 主窗口与所有子 HWND（含 WebView2 的 Chrome_WidgetWin），避免子窗口吞掉拖放；
///   3. 仅在导入页开启 DragAcceptFiles(hwnd, true)，离开时关闭；
///   4. SetWindowSubclass 拦截 WM_DROPFILES，通过 DragQueryFileW 直接取文件路径回调导入。
/// </summary>
internal static unsafe class WindowsFileDropHelper
{
    private const uint WM_DROPFILES = 0x0233;
    private const uint WM_COPYDATA = 0x004A;
    private const uint WM_COPYGLOBALDATA = 0x0049;
    private const uint MSGFLT_ALLOW = 1;
    private const nuint SubclassId = 0x54574452; // "TWDR"

    private static IntPtr _attachedHwnd;
    private static Action<string>? _onFileDropped;

    [DllImport("ole32.dll")]
    private static extern int RevokeDragDrop(IntPtr hwnd);

    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool fAccept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, char* lpszFile, uint cch);

    [DllImport("shell32.dll")]
    private static extern void DragFinish(IntPtr hDrop);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr pChangeFilterStruct);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(
        IntPtr hWndParent,
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> lpEnumFunc,
        IntPtr lParam);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd,
        delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, nuint, nuint, IntPtr> pfnSubclass,
        nuint uIdSubclass,
        nuint dwRefData);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// Windows 10 一律启用 Win32 WM_DROPFILES；Windows 11 仅在管理员权限运行时启用。
    /// </summary>
    public static bool ShouldUseWin32Drop()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return true;

        return IsRunningElevated();
    }

    private static bool IsRunningElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static void Attach(IntPtr hwnd, Action<string> onFileDropped)
    {
        if (hwnd == IntPtr.Zero)
            return;

        _onFileDropped = onFileDropped;
        if (_attachedHwnd == hwnd)
            return;

        _attachedHwnd = hwnd;

        // 放行 UIPI 拖放消息（管理员权限 / EnableLUA=0 也能接收普通资源管理器拖入的文件）
        ChangeWindowMessageFilterEx(hwnd, WM_DROPFILES, MSGFLT_ALLOW, IntPtr.Zero);
        ChangeWindowMessageFilterEx(hwnd, WM_COPYDATA, MSGFLT_ALLOW, IntPtr.Zero);
        ChangeWindowMessageFilterEx(hwnd, WM_COPYGLOBALDATA, MSGFLT_ALLOW, IntPtr.Zero);

        SetWindowSubclass(hwnd, &SubclassWndProc, SubclassId, 0);
    }

    /// <summary>
    /// 开启或关闭窗口的文件拖放接收。开启时会清掉主窗口与所有子 HWND（含 WebView2）上的
    /// OLE IDropTarget，确保系统把 WM_DROPFILES 路由到主窗口。
    /// </summary>
    public static void SetAcceptFiles(bool accept)
    {
        var hwnd = _attachedHwnd;
        if (hwnd == IntPtr.Zero)
            return;

        if (accept)
        {
            RevokeDragDrop(hwnd);
            EnumChildWindows(hwnd, &RevokeChildDropTargetProc, IntPtr.Zero);
        }

        DragAcceptFiles(hwnd, accept);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int RevokeChildDropTargetProc(IntPtr childHwnd, IntPtr lParam)
    {
        RevokeDragDrop(childHwnd);
        DragAcceptFiles(childHwnd, false);
        return 1; // 继续枚举
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr SubclassWndProc(
        IntPtr hWnd,
        uint uMsg,
        IntPtr wParam,
        IntPtr lParam,
        nuint uIdSubclass,
        nuint dwRefData)
    {
        if (uMsg == WM_DROPFILES)
        {
            var hDrop = wParam;
            string? firstFile = null;
            try
            {
                uint charCount = DragQueryFileW(hDrop, 0, null, 0);
                if (charCount > 0 && charCount < 32768)
                {
                    char[] buffer = new char[charCount + 1];
                    fixed (char* ptr = buffer)
                    {
                        uint copied = DragQueryFileW(hDrop, 0, ptr, (uint)buffer.Length);
                        if (copied > 0)
                            firstFile = new string(ptr, 0, (int)copied);
                    }
                }
            }
            finally
            {
                DragFinish(hDrop);
            }

            if (!string.IsNullOrEmpty(firstFile))
            {
                var callback = _onFileDropped;
                if (callback is not null)
                {
                    var path = firstFile;
                    MainThread.BeginInvokeOnMainThread(() => callback(path));
                }
            }

            return IntPtr.Zero;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }
}
#endif
