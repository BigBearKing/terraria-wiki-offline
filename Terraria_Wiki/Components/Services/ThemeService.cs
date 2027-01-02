using Microsoft.JSInterop;

namespace Terraria_Wiki.Services
{
    public class ThemeService
    {

        // --- 属性读取（仅负责读） ---

        public static string AppTheme => Preferences.Default.Get("AppTheme", "auto");

        public static string ContentTheme => Preferences.Default.Get("ContentTheme", "auto");

        public static IJSRuntime JS;



        public static async Task SetAppThemeAsync(string value)
        {

            Preferences.Default.Set("AppTheme", value);


        }

        public static async Task SetContentThemeAsync(string value)
        {
            Preferences.Default.Set("ContentTheme", value);
            if (JS is not null)
            {
                string iframeState = value == "original"
                    ? "Original"
                    : (App.AppStateManager.IsDarkTheme ? "True" : "False");
                try
                {
                    await JS.InvokeVoidAsync("applyContentTheme", iframeState);
                }
                catch
                {
                    // 设置页打开时若 iframe 尚未挂载则忽略，下次打开将从 GetIframeThemeState() 读取最新配置
                }
            }
        }


        public static void InitTheme()
        {
            bool isDark = false;
            var theme = AppTheme;

            if (theme == "dark")
            {
                isDark = true;
            }
            else if (theme == "light")
            {
                isDark = false;
            }
            else // auto 跟随系统
            {
                // 使用 MAUI 原生 API 获取系统当前主题，瞬间完成！
                if (App.AppStateManager?.IsWindows == true)
                {
                    isDark = Application.Current?.RequestedTheme == Microsoft.Maui.ApplicationModel.AppTheme.Dark;
                }
                else
                    isDark = AppInfo.Current.RequestedTheme == Microsoft.Maui.ApplicationModel.AppTheme.Dark;
            }

            App.AppStateManager.IsDarkTheme = isDark;
        }
        public static async Task InitIframeThemeAsync(IJSRuntime JS)
        {
            ThemeService.JS = JS;
            await JS.InvokeAsync<object>("initTheme", App.AppStateManager.IsDarkTheme ? "True" : "False");
        }
        public static string GetIframeThemeState()
        {
            if (ContentTheme == "auto")
            {
                // 注意这里，返回全小写的字符串方便前端处理
                return App.AppStateManager.IsDarkTheme ? "dark" : "light";
            }
            return "original";
        }
        public static async Task ToggleTheme()
        {
            App.AppStateManager.IsDarkTheme = await JS.InvokeAsync<bool>("toggleTheme", ContentTheme);
            // 同步更新 Windows 标题栏（含最小化/最大化/关闭按钮）颜色
            WindowHelper.ApplyTitleBarTheme(App.AppStateManager.IsDarkTheme);
        }

    }
}