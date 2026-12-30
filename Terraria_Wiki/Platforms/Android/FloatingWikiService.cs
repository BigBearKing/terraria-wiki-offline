using System.ComponentModel;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Text.Style;
using Android.Util;
using Android.Views;
using Android.Views.InputMethods;
using Android.Webkit;
using Android.Widget;
using AndroidX.Core.App;
using Java.Interop;
using Terraria_Wiki.Models;
using Terraria_Wiki.Services;
using AndroidColor = Android.Graphics.Color;
using AndroidListView = Android.Widget.ListView;
using AndroidOrientation = Android.Widget.Orientation;
using AndroidPaint = Android.Graphics.Paint;
using AndroidView = Android.Views.View;
using AndroidWebView = Android.Webkit.WebView;

namespace Terraria_Wiki.Platforms.Android;

/// <summary>
/// Android 原生悬浮窗服务（悬浮球 ⇄ 迷你百科窗），UI 与配色对齐 Windows 悬浮窗（FloatingBar + SearchResultPanel）：
///
///   1. 脱离 MainActivity 跑在 ForegroundService 上，切到游戏后依然盖在画面上不被杀；
///   2. 浏览/圆球态带 WindowManagerFlags.NotFocusable，点击浮窗外部直接穿透给游戏；
///      仅在点开右下角搜索框输入时临时移除 NotFocusable 弹出输入法，选完/收起立即归还焦点；
///   3. 词条区使用原生 Android.Webkit.WebView 并挂载 App.VirtualHost.TryRegisterAndroid，
///      使用与主页面一致的 DOM 骨架与主题 CSS，100% 复用离线数据库、图片与亮暗主题；
///   4. 顶栏与底部搜索胶囊复刻 Windows FloatingBar（Fluent 矢量图标、居中省略标题拖动区、
///      右下角 36dp 胶囊展开为蓝框搜索条 + 上方带高亮摘要的搜索结果面板）。
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeSpecialUse)]
public sealed partial class FloatingWikiService : Service
{
    public const string ActionStart = "com.bigbearking.terrariawiki.FLOATING_START";
    public const string ActionStop = "com.bigbearking.terrariawiki.FLOATING_STOP";

    private const string ChannelId = "floating_wiki_channel";
    private const int NotificationId = 2003;

    public static bool IsRunning { get; private set; }

    private IWindowManager? _windowManager;
    private Handler? _mainHandler;
    private ThemePalette _palette;

    // ---- 圆球态 ----
    private FrameLayout? _ballRoot;
    private WindowManagerLayoutParams? _ballParams;

    // ---- 展开态 ----
    private LinearLayout? _windowRoot;
    private WindowManagerLayoutParams? _windowParams;
    private TextView? _titleText;
    private FrameLayout? _zoomOutBtn;
    private FrameLayout? _zoomInBtn;
    private AndroidWebView? _webView;
    private bool _isExpanded;
    private bool _isFocusable;

    // ---- 底部悬浮搜索（仿 Windows FloatingBar + SearchResultPanel） ----
    private AndroidView? _searchScrim;
    private FrameLayout? _searchFab;
    private LinearLayout? _searchBar;
    private EditText? _searchInput;
    private FrameLayout? _searchPanel;
    private TextView? _searchStatusText;
    private AndroidListView? _searchResultList;
    private SearchResultAdapter? _searchAdapter;
    private AndroidView? _resizeGrip;
    private readonly List<SearchResultItem> _searchResults = [];
    private CancellationTokenSource? _searchDebounceCts;
    private int _searchVersion;

    // ---- 浏览导航栈 & 缩放状态 ----
    private readonly Stack<(string Title, double Position)> _backStack = new();
    private string? _currentTitle;
    private string? _pendingInitialTitle;
    private string? _loadedDataFolder;
    private bool _iframeReady;
    private int _currentZoom = 100;

    public override IBinder? OnBind(Intent? intent) => null;

    public static bool Start(Context context)
    {
        if (!AndroidPermissionService.IsOverlayGranted())
            return false;

        var intent = new Intent(context, typeof(FloatingWikiService));
        intent.SetAction(ActionStart);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            context.StartForegroundService(intent);
        else
            context.StartService(intent);
        return true;
    }

    public static void Stop(Context context)
    {
        var intent = new Intent(context, typeof(FloatingWikiService));
        intent.SetAction(ActionStop);
        context.StartService(intent);
    }

    public override void OnCreate()
    {
        base.OnCreate();
        _windowManager = global::Android.Runtime.Extensions.JavaCast<IWindowManager>(GetSystemService(WindowService));
        _mainHandler = new Handler(Looper.MainLooper!);
        _palette = ThemePalette.Create(App.AppStateManager?.IsDarkTheme ?? false);
        _currentZoom = Math.Clamp(Preferences.Default.Get("FloatingZoom", 100), AppState.MinWikiZoom, AppState.MaxWikiZoom);
        CreateNotificationChannel();

        if (App.AppStateManager is not null)
            App.AppStateManager.PropertyChanged += OnAppStatePropertyChanged;
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionStop)
        {
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        if (!AndroidPermissionService.IsOverlayGranted())
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        StartForegroundWithNotification();
        IsRunning = true;
        UpdateAppStateFloatingFlag(true);

        if (_ballRoot is null)
        {
            BuildFloatingBall();
            AttachViewSafely(_ballRoot!, _ballParams!);
        }
        else if (!_isExpanded)
        {
            ExpandToWindow();
        }

        return StartCommandResult.Sticky;
    }

    public override void OnConfigurationChanged(Configuration? newConfig)
    {
        if (newConfig is not null)
            base.OnConfigurationChanged(newConfig);
        if (_windowManager is null) return;

        var (screenW, screenH) = GetScreenSize();
        if (_ballRoot is not null && _ballParams is not null && !_isExpanded)
        {
            int ballPx = Dp(44);
            _ballParams.X = Math.Clamp(_ballParams.X, 0, Math.Max(0, screenW - ballPx));
            _ballParams.Y = Math.Clamp(_ballParams.Y, Dp(24), Math.Max(Dp(24), screenH - ballPx - Dp(24)));
            UpdateViewLayoutSafely(_ballRoot, _ballParams);
        }

        if (_windowRoot is not null && _windowParams is not null && _isExpanded)
        {
            ApplyDefaultWindowBounds(_windowParams, screenW, screenH);
            UpdateSearchPanelMaxHeight();
            UpdateViewLayoutSafely(_windowRoot, _windowParams);
        }
    }

    public override void OnDestroy()
    {
        if (App.AppStateManager is not null)
            App.AppStateManager.PropertyChanged -= OnAppStatePropertyChanged;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = null;

        RemoveViewSafely(_ballRoot);
        RemoveViewSafely(_windowRoot);

        DestroyWebView();

        _ballRoot = null;
        _windowRoot = null;
        _isExpanded = false;
        IsRunning = false;
        UpdateAppStateFloatingFlag(false);

        base.OnDestroy();
    }

    private void DestroyWebView()
    {
        if (_webView is null) return;
        try
        {
            _webView.StopLoading();
            _webView.RemoveJavascriptInterface("FloatingWiki");
            _webView.Destroy();
        }
        catch { }
        _webView = null;
    }

    private void OnAppStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppState.IsDarkTheme))
        {
            _mainHandler?.Post(RebuildForThemeChange);
        }
        else if (e.PropertyName == nameof(AppState.ActiveWikiBook))
        {
            _mainHandler?.Post(() =>
            {
                if (_webView is not null && _isExpanded)
                    LoadWikiHost(forceReload: true);
            });
        }
    }

    private void RebuildForThemeChange()
    {
        bool isDark = App.AppStateManager?.IsDarkTheme ?? false;
        _palette = ThemePalette.Create(isDark);

        if (_windowRoot is null)
            return;

        bool wasExpanded = _isExpanded;
        var savedBounds = _windowParams is not null
            ? (_windowParams.X, _windowParams.Y, _windowParams.Width, _windowParams.Height)
            : ((int, int, int, int)?)null;

        CollapseSearchBar();
        RemoveViewSafely(_windowRoot);
        DestroyWebView();
        _windowRoot = null;
        _iframeReady = false;
        _loadedDataFolder = null;

        BuildFloatingWindow();
        if (savedBounds is var (x, y, w, h) && _windowParams is not null)
        {
            _windowParams.X = x;
            _windowParams.Y = y;
            _windowParams.Width = w;
            _windowParams.Height = h;
            UpdateSearchPanelMaxHeight();
        }

        if (wasExpanded && _windowRoot is not null && _windowParams is not null)
        {
            AttachViewSafely(_windowRoot, _windowParams);
            _pendingInitialTitle = _currentTitle;
            LoadWikiHost(forceReload: true);
        }
    }

    // =========================================================================
    // 前台通知栏保活
    // =========================================================================

    private void CreateNotificationChannel()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O)
            return;

        var nm = (NotificationManager?)GetSystemService(NotificationService);
        var channel = new NotificationChannel(
            ChannelId,
            App.Localization?.Get("FloatingWiki.NotificationChannel") ?? "悬浮窗状态",
            NotificationImportance.Low);
        nm?.CreateNotificationChannel(channel);
    }

    private void StartForegroundWithNotification()
    {
        var openAppIntent = PackageManager?.GetLaunchIntentForPackage(PackageName ?? string.Empty);
        var openPending = openAppIntent is not null
            ? PendingIntent.GetActivity(this, 0, openAppIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)
            : null;

        var stopIntent = new Intent(this, typeof(FloatingWikiService));
        stopIntent.SetAction(ActionStop);
        var stopPending = PendingIntent.GetService(this, 1, stopIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var builder = new NotificationCompat.Builder(this, ChannelId)
            .SetContentTitle(App.Localization?.Get("FloatingWiki.NotificationTitle") ?? "悬浮窗运行中")
            .SetContentText(App.Localization?.Get("FloatingWiki.NotificationText") ?? "点击返回应用，或从下方关闭悬浮窗")
            .SetSmallIcon(Resource.Mipmap.appicon)
            .SetOngoing(true)
            .AddAction(0, App.Localization?.Get("FloatingWiki.Close") ?? "关闭悬浮窗", stopPending);

        if (openPending is not null)
            builder.SetContentIntent(openPending);

        var notification = builder.Build();
        if (Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake)
            StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
        else if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            StartForeground(NotificationId, notification, ForegroundService.TypeNone);
        else
            StartForeground(NotificationId, notification);
    }

    // =========================================================================
    // 圆球态 UI（仿 Windows FloatingIconWindow：白底圆球 + 居中图标）与拖拽吸边
    // =========================================================================

    private void BuildFloatingBall()
    {
        int ballPx = Dp(44);
        var (screenW, screenH) = GetScreenSize();

        var container = new FrameLayout(this);
        var bg = new GradientDrawable();
        bg.SetShape(ShapeType.Oval);
        bg.SetColor(AndroidColor.White);
        bg.SetStroke(Dp(1), AndroidColor.ParseColor("#22000000"));
        container.Background = bg;
        container.ClipToOutline = true;
        container.Elevation = Dp(6);

        var icon = new ImageView(this);
        icon.SetImageResource(Resource.Mipmap.appicon);
        icon.SetScaleType(ImageView.ScaleType.FitCenter);
        int pad = Dp(7);
        icon.SetPadding(pad, pad, pad, pad);
        container.AddView(icon, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));

        var overlayType = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? WindowManagerTypes.ApplicationOverlay
            : WindowManagerTypes.Phone;

        var lp = new WindowManagerLayoutParams(
            ballPx,
            ballPx,
            overlayType,
            WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutNoLimits,
            Format.Translucent)
        {
            Gravity = GravityFlags.Top | GravityFlags.Start,
            X = Math.Max(0, screenW - ballPx - Dp(12)),
            Y = Math.Max(Dp(48), screenH / 3)
        };

        container.SetOnTouchListener(new DragTouchListener(
            getPos: () => (lp.X, lp.Y),
            setPos: (x, y) =>
            {
                var (sw, sh) = GetScreenSize();
                lp.X = Math.Clamp(x, 0, Math.Max(0, sw - ballPx));
                lp.Y = Math.Clamp(y, Dp(20), Math.Max(Dp(20), sh - ballPx - Dp(20)));
                UpdateViewLayoutSafely(container, lp);
            },
            onClick: ExpandToWindow,
            onDragEnd: () =>
            {
                var (sw, _) = GetScreenSize();
                lp.X = lp.X + ballPx / 2 < sw / 2 ? Dp(8) : Math.Max(0, sw - ballPx - Dp(8));
                UpdateViewLayoutSafely(container, lp);
            },
            tapSlopPx: Dp(8)));

        _ballRoot = container;
        _ballParams = lp;
    }

    // =========================================================================
    // 展开态：迷你百科窗（仿 Windows FloatingBar + WebView + 底部搜索胶囊 & 结果面板）
    // =========================================================================

    private void ExpandToWindow()
    {
        if (_isExpanded) return;

        RemoveViewSafely(_ballRoot);
        if (_windowRoot is null)
            BuildFloatingWindow();

        _isExpanded = true;
        AttachViewSafely(_windowRoot!, _windowParams!);

        // 首次展开加载与 Windows 完全一致的 index.html；若主应用停在非首页，就绪后自动跳过去
        if (_loadedDataFolder is null)
        {
            _pendingInitialTitle = App.AppStateManager?.CurrentWikiPage;
            LoadWikiHost(forceReload: false);
        }
    }

    private void CollapseToBall()
    {
        if (!_isExpanded) return;

        CollapseSearchBar();
        RemoveViewSafely(_windowRoot);
        _isExpanded = false;

        if (_ballRoot is not null && _ballParams is not null)
            AttachViewSafely(_ballRoot, _ballParams);
    }

    private void BuildFloatingWindow()
    {
        bool isDark = App.AppStateManager?.IsDarkTheme ?? false;
        _palette = ThemePalette.Create(isDark);
        var p = _palette;

        var root = new LinearLayout(this)
        {
            Orientation = AndroidOrientation.Vertical
        };
        var rootBg = new GradientDrawable();
        rootBg.SetCornerRadius(Dp(10));
        rootBg.SetColor(p.Bg);
        rootBg.SetStroke(Dp(1), p.Border);
        root.Background = rootBg;
        root.ClipToOutline = true;
        root.Elevation = Dp(10);

        var (screenW, screenH) = GetScreenSize();
        var overlayType = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? WindowManagerTypes.ApplicationOverlay
            : WindowManagerTypes.Phone;

        var lp = new WindowManagerLayoutParams(
            0, 0,
            overlayType,
            WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutNoLimits,
            Format.Translucent)
        {
            Gravity = GravityFlags.Top | GravityFlags.Start
        };
        ApplyDefaultWindowBounds(lp, screenW, screenH);
        _windowParams = lp;

        // ---- 1. 顶部操作栏（对齐 Windows FloatingBar：无左右 padding，按钮紧贴排列） ----
        int barHeight = Dp(36);
        var topBar = new LinearLayout(this)
        {
            Orientation = AndroidOrientation.Horizontal
        };
        topBar.SetGravity(GravityFlags.CenterVertical);
        topBar.SetBackgroundColor(p.BgSecondary);

        topBar.AddView(CreateBarIconButton(FloatingIconDrawable.ArrowLeft, p.TextPrimary, p.HoverBg, isDanger: false, GoBack));
        topBar.AddView(CreateBarIconButton(FloatingIconDrawable.Home, p.TextPrimary, p.HoverBg, isDanger: false, GoHome));

        _zoomOutBtn = CreateBarIconButton(FloatingIconDrawable.ZoomOut, p.TextPrimary, p.HoverBg, isDanger: false, () => AdjustZoom(-AppState.WikiZoomStep));
        _zoomInBtn = CreateBarIconButton(FloatingIconDrawable.ZoomIn, p.TextPrimary, p.HoverBg, isDanger: false, () => AdjustZoom(AppState.WikiZoomStep));
        topBar.AddView(_zoomOutBtn);
        topBar.AddView(_zoomInBtn);

        var titleView = new TextView(this)
        {
            Text = _currentTitle
                ?? App.AppStateManager?.CurrentWikiPage
                ?? App.AppStateManager?.ActiveWikiBook?.DefaultPageTitle
                ?? App.AppStateManager?.ActiveWikiBook?.Title
                ?? "Wiki",
            Ellipsize = TextUtils.TruncateAt.End
        };
        titleView.SetSingleLine(true);
        titleView.SetTextSize(ComplexUnitType.Sp, 13);
        titleView.SetTextColor(p.TextSecondary);
        titleView.SetPadding(Dp(6), 0, Dp(6), 0);
        titleView.Gravity = GravityFlags.CenterVertical;
        topBar.AddView(titleView, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f));
        _titleText = titleView;

        // 中间标题区作为窗口拖动手柄
        titleView.SetOnTouchListener(new DragTouchListener(
            getPos: () => (lp.X, lp.Y),
            setPos: (x, y) =>
            {
                var (sw, sh) = GetScreenSize();
                lp.X = Math.Clamp(x, -lp.Width / 2, Math.Max(0, sw - Dp(64)));
                lp.Y = Math.Clamp(y, Dp(12), Math.Max(Dp(12), sh - Dp(64)));
                UpdateViewLayoutSafely(root, lp);
            },
            onClick: null,
            onDragEnd: null,
            tapSlopPx: Dp(4)));

        topBar.AddView(CreateBarIconButton(FloatingIconDrawable.Subtract, p.TextPrimary, p.HoverBg, isDanger: false, CollapseToBall));
        topBar.AddView(CreateBarIconButton(FloatingIconDrawable.ArrowExit, p.TextPrimary, p.RedTertiary, isDanger: true, () => StopSelf()));

        root.AddView(topBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, barHeight));

        // 顶栏底部 1px 分隔线（对应 FloatingBar 的 border-bottom: 1px solid var(--hover-bg)）
        var divider = new AndroidView(this);
        divider.SetBackgroundColor(p.HoverBg);
        root.AddView(divider, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1))));

        // ---- 2. 主体容器（WebView + 遮罩 + 搜索结果面板 + 底部搜索条/圆形搜索键 + 左下角缩放把手） ----
        var body = new FrameLayout(this);
        body.SetBackgroundColor(p.Bg);

        var webView = new AndroidWebView(this);
        webView.Settings.JavaScriptEnabled = true;
        webView.Settings.DomStorageEnabled = true;
        webView.Settings.BuiltInZoomControls = true;
        webView.Settings.DisplayZoomControls = false;
        webView.Settings.TextZoom = 100;
        webView.SetBackgroundColor(p.Bg);
        webView.AddJavascriptInterface(new FloatingWikiJsBridge(this), "FloatingWiki");
        App.VirtualHost?.TryRegisterAndroid(webView, syncMainState: false);
        _webView = webView;

        body.AddView(webView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));

        // ---- 2a. 搜索展开时的透明点击遮罩（点击空白处收起搜索，对应 SearchResultPanel 的 <Mask>） ----
        var scrim = new AndroidView(this)
        {
            Visibility = ViewStates.Gone
        };
        scrim.SetBackgroundColor(AndroidColor.Transparent);
        scrim.Click += (_, _) => CollapseSearchBar();
        body.AddView(scrim, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));
        _searchScrim = scrim;

        // ---- 2b. 搜索结果面板（对齐 SearchResultPanel：浮在搜索条上方 8dp，含标题高亮 + 重定向 + 2行摘要） ----
        var searchPanel = new FrameLayout(this)
        {
            Visibility = ViewStates.Gone
        };
        var panelBg = new GradientDrawable();
        panelBg.SetCornerRadius(Dp(8));
        panelBg.SetColor(p.Bg);
        panelBg.SetStroke(Dp(1), p.PanelBorder);
        searchPanel.Background = panelBg;
        searchPanel.ClipToOutline = true;
        searchPanel.Elevation = Dp(10);

        var statusText = new TextView(this)
        {
            Gravity = GravityFlags.Center,
            Visibility = ViewStates.Gone
        };
        statusText.SetTextSize(ComplexUnitType.Sp, 12.5f);
        statusText.SetTextColor(p.TextSecondary);
        statusText.SetPadding(Dp(12), Dp(14), Dp(12), Dp(14));
        searchPanel.AddView(statusText, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));
        _searchStatusText = statusText;

        var resultList = new AndroidListView(this)
        {
            Divider = null,
            DividerHeight = 0,
            VerticalScrollBarEnabled = true,
            Visibility = ViewStates.Gone
        };
        resultList.Selector = CreateRippleOrStateBg(p.HoverBg, p.PressedBg);
        _searchAdapter = new SearchResultAdapter(this, _searchResults, p, Dp);
        resultList.Adapter = _searchAdapter;
        resultList.ItemClick += (_, e) =>
        {
            if (e.Position >= 0 && e.Position < _searchResults.Count)
            {
                var item = _searchResults[e.Position];
                var target = string.IsNullOrWhiteSpace(item.RedirectTo) ? item.Title : item.RedirectTo;
                CollapseSearchBar();
                NavigateToPage(target);
            }
        };
        searchPanel.AddView(resultList, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));
        _searchResultList = resultList;

        var panelLp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.Bottom,
            LeftMargin = Dp(10),
            RightMargin = Dp(10),
            BottomMargin = Dp(58) // 14dp 底部间距 + 36dp 搜索条 + 8dp 间隙
        };
        body.AddView(searchPanel, panelLp);
        _searchPanel = searchPanel;
        UpdateSearchPanelMaxHeight();

        // ---- 2c. 展开后的搜索输入框胶囊（对齐 FloatingBar .search-wrapper:focus-within） ----
        var searchBar = new LinearLayout(this)
        {
            Orientation = AndroidOrientation.Horizontal,
            Visibility = ViewStates.Gone
        };
        searchBar.SetGravity(GravityFlags.CenterVertical);
        var searchBarBg = new GradientDrawable();
        searchBarBg.SetCornerRadius(Dp(18));
        searchBarBg.SetColor(p.Bg);
        searchBarBg.SetStroke(Dp(1), p.BluePrimary);
        searchBar.Background = searchBarBg;
        searchBar.Elevation = Dp(8);
        searchBar.SetPadding(Dp(12), 0, Dp(4), 0);

        var searchPrefixIcon = new ImageView(this);
        searchPrefixIcon.SetImageDrawable(new FloatingIconDrawable(FloatingIconDrawable.Search, p.TextSecondary, Dp(16)));
        searchPrefixIcon.SetScaleType(ImageView.ScaleType.FitCenter);
        var prefixLp = new LinearLayout.LayoutParams(Dp(16), Dp(16))
        {
            RightMargin = Dp(8)
        };
        searchBar.AddView(searchPrefixIcon, prefixLp);

        var editText = new EditText(this)
        {
            Hint = App.Localization?.Get("TopBar.SearchPlaceholder") ?? "输入关键词搜索……",
            ImeOptions = ImeAction.Search,
            InputType = InputTypes.ClassText
        };
        editText.SetSingleLine(true);
        editText.Background = null;
        editText.SetPadding(0, 0, 0, 0);
        editText.SetTextSize(ComplexUnitType.Sp, 13.5f);
        editText.SetTextColor(p.TextPrimary);
        editText.SetHintTextColor(p.TextSecondary);
        editText.TextChanged += (_, e) => OnSearchTextChanged(e.Text?.ToString() ?? string.Empty);
        editText.EditorAction += (_, e) =>
        {
            if (e.ActionId == ImeAction.Search && _searchResults.Count > 0)
            {
                var first = _searchResults[0];
                var target = string.IsNullOrWhiteSpace(first.RedirectTo) ? first.Title : first.RedirectTo;
                CollapseSearchBar();
                NavigateToPage(target);
                e.Handled = true;
            }
        };
        searchBar.AddView(editText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f));

        // 右侧收起/清空按钮
        var closeSearchBtn = new FrameLayout(this);
        var closeSearchBg = new GradientDrawable();
        closeSearchBg.SetShape(ShapeType.Oval);
        closeSearchBg.SetColor(AndroidColor.Transparent);
        closeSearchBtn.Background = closeSearchBg;
        var closeSearchIcon = new ImageView(this);
        closeSearchIcon.SetImageDrawable(new FloatingIconDrawable(FloatingIconDrawable.Dismiss, p.TextSecondary, Dp(14)));
        closeSearchIcon.SetScaleType(ImageView.ScaleType.FitCenter);
        closeSearchBtn.AddView(closeSearchIcon, new FrameLayout.LayoutParams(Dp(14), Dp(14), GravityFlags.Center));
        closeSearchBtn.Click += (_, _) => CollapseSearchBar();
        searchBar.AddView(closeSearchBtn, new LinearLayout.LayoutParams(Dp(30), Dp(30)));
        _searchInput = editText;

        var searchBarLp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(36))
        {
            Gravity = GravityFlags.Bottom,
            LeftMargin = Dp(10),
            RightMargin = Dp(10),
            BottomMargin = Dp(14)
        };
        body.AddView(searchBar, searchBarLp);
        _searchBar = searchBar;

        // ---- 2d. 右下角 36dp 圆形搜索按钮（对齐 FloatingBar 未聚焦态：--hover-bg 底色 + 16dp search 矢量图标） ----
        var fab = new FrameLayout(this);
        var fabBg = new GradientDrawable();
        fabBg.SetShape(ShapeType.Oval);
        fabBg.SetColor(p.HoverBg);
        fabBg.SetStroke(Dp(1), p.PanelBorder);
        fab.Background = fabBg;
        fab.Elevation = Dp(6);

        var fabIcon = new ImageView(this);
        fabIcon.SetImageDrawable(new FloatingIconDrawable(FloatingIconDrawable.Search, p.TextSecondary, Dp(16)));
        fabIcon.SetScaleType(ImageView.ScaleType.FitCenter);
        fab.AddView(fabIcon, new FrameLayout.LayoutParams(Dp(16), Dp(16), GravityFlags.Center));
        fab.Click += (_, _) => ExpandSearchBar();

        var fabLp = new FrameLayout.LayoutParams(Dp(36), Dp(36))
        {
            Gravity = GravityFlags.Bottom | GravityFlags.End,
            RightMargin = Dp(10),
            BottomMargin = Dp(14)
        };
        body.AddView(fab, fabLp);
        _searchFab = fab;

        // ---- 2e. 左下角极简缩放把手（无字符，仅两条极淡斜线提示，展开搜索时自动隐藏） ----
        var resizeGrip = new ResizeGripView(this, p.TextSecondary, Dp);
        resizeGrip.SetOnTouchListener(new ResizeTouchListener(
            getSize: () => (lp.Width, lp.Height),
            setSize: (w, h) =>
            {
                var (sw, sh) = GetScreenSize();
                lp.Width = Math.Clamp(w, Dp(260), sw - Dp(12));
                lp.Height = Math.Clamp(h, Dp(240), sh - Dp(24));
                UpdateSearchPanelMaxHeight();
                UpdateViewLayoutSafely(root, lp);
            }));
        var gripLp = new FrameLayout.LayoutParams(Dp(24), Dp(24))
        {
            Gravity = GravityFlags.Bottom | GravityFlags.Start
        };
        body.AddView(resizeGrip, gripLp);
        _resizeGrip = resizeGrip;

        root.AddView(body, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        _windowRoot = root;

        UpdateZoomButtonsState();
    }

    /// <summary>
    /// 创建顶栏直角图标按钮（对齐 Windows IconButton Size=Bar：40×36dp、18dp Fluent 矢量图标、按下反馈）。
    /// </summary>
    private FrameLayout CreateBarIconButton(
        string iconName,
        AndroidColor normalIconColor,
        AndroidColor pressedBgColor,
        bool isDanger,
        Action onClick)
    {
        var btn = new FrameLayout(this)
        {
            Clickable = true
        };
        btn.LayoutParameters = new LinearLayout.LayoutParams(Dp(38), ViewGroup.LayoutParams.MatchParent);

        var drawable = new FloatingIconDrawable(iconName, normalIconColor, Dp(18));
        var iconView = new ImageView(this);
        iconView.SetImageDrawable(drawable);
        iconView.SetScaleType(ImageView.ScaleType.FitCenter);
        btn.AddView(iconView, new FrameLayout.LayoutParams(Dp(18), Dp(18), GravityFlags.Center));

        var normalBg = AndroidColor.Transparent;
        var dangerIconColor = _palette.RedPrimary;

        btn.SetOnTouchListener(new BarButtonTouchListener(
            onPressedChanged: pressed =>
            {
                if (!btn.Enabled) return;
                btn.SetBackgroundColor(pressed ? pressedBgColor : normalBg);
                if (isDanger)
                    drawable.SetIconColor(pressed ? dangerIconColor : normalIconColor);
            }));

        btn.Click += (_, _) =>
        {
            if (btn.Enabled)
                onClick();
        };

        return btn;
    }

    private void UpdateZoomButtonsState()
    {
        if (_zoomOutBtn is not null)
        {
            bool canZoomOut = _currentZoom > AppState.MinWikiZoom;
            _zoomOutBtn.Enabled = canZoomOut;
            _zoomOutBtn.Alpha = canZoomOut ? 1f : 0.35f;
        }
        if (_zoomInBtn is not null)
        {
            bool canZoomIn = _currentZoom < AppState.MaxWikiZoom;
            _zoomInBtn.Enabled = canZoomIn;
            _zoomInBtn.Alpha = canZoomIn ? 1f : 0.35f;
        }
    }

    private void UpdateSearchPanelMaxHeight()
    {
        if (_searchResultList is null || _windowParams is null)
            return;

        int maxListH = Math.Clamp((int)(_windowParams.Height * 0.48), Dp(140), Dp(340));
        if (_searchResultList.LayoutParameters is FrameLayout.LayoutParams lp)
        {
            lp.Height = maxListH;
            _searchResultList.LayoutParameters = lp;
        }
    }

    private static StateListDrawable CreateRippleOrStateBg(AndroidColor hoverColor, AndroidColor pressedColor)
    {
        var states = new StateListDrawable();
        states.AddState([global::Android.Resource.Attribute.StatePressed], new ColorDrawable(pressedColor));
        states.AddState([global::Android.Resource.Attribute.StateFocused], new ColorDrawable(hoverColor));
        states.AddState([], new ColorDrawable(AndroidColor.Transparent));
        return states;
    }

    // =========================================================================
    // 动态焦点切换 & 搜索防抖（对齐 FloatingBar + SearchResultPanel）
    // =========================================================================

    private void ExpandSearchBar()
    {
        if (_searchFab is null || _searchBar is null || _searchInput is null)
            return;

        _searchFab.Visibility = ViewStates.Gone;
        if (_resizeGrip is not null)
            _resizeGrip.Visibility = ViewStates.Gone;
        if (_searchScrim is not null)
            _searchScrim.Visibility = ViewStates.Visible;
        _searchBar.Visibility = ViewStates.Visible;
        SetWindowFocusable(true);

        _searchInput.RequestFocus();
        _mainHandler?.PostDelayed(() =>
        {
            var imm = (InputMethodManager?)GetSystemService(InputMethodService);
            imm?.ShowSoftInput(_searchInput, ShowFlags.Implicit);
        }, 60);
    }

    private void CollapseSearchBar()
    {
        _searchVersion++;
        _searchDebounceCts?.Cancel();

        if (_searchInput is not null)
        {
            var imm = (InputMethodManager?)GetSystemService(InputMethodService);
            imm?.HideSoftInputFromWindow(_searchInput.WindowToken, HideSoftInputFlags.None);
            _searchInput.Text = string.Empty;
            _searchInput.ClearFocus();
        }

        if (_searchScrim is not null)
            _searchScrim.Visibility = ViewStates.Gone;
        if (_searchPanel is not null)
            _searchPanel.Visibility = ViewStates.Gone;
        if (_searchStatusText is not null)
            _searchStatusText.Visibility = ViewStates.Gone;
        if (_searchResultList is not null)
            _searchResultList.Visibility = ViewStates.Gone;
        if (_searchBar is not null)
            _searchBar.Visibility = ViewStates.Gone;
        if (_searchFab is not null)
            _searchFab.Visibility = ViewStates.Visible;
        if (_resizeGrip is not null)
            _resizeGrip.Visibility = ViewStates.Visible;

        _searchResults.Clear();
        _searchAdapter?.SetQuery(string.Empty);
        _searchAdapter?.NotifyDataSetChanged();
        SetWindowFocusable(false);
    }

    private void SetWindowFocusable(bool focusable)
    {
        if (_isFocusable == focusable || _windowRoot is null || _windowParams is null)
            return;

        _isFocusable = focusable;
        if (focusable)
            _windowParams.Flags &= ~WindowManagerFlags.NotFocusable;
        else
            _windowParams.Flags |= WindowManagerFlags.NotFocusable;

        UpdateViewLayoutSafely(_windowRoot, _windowParams);
    }

    private void OnSearchTextChanged(string rawQuery)
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = null;

        var query = rawQuery.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            _searchVersion++;
            _searchResults.Clear();
            _searchAdapter?.SetQuery(string.Empty);
            _searchAdapter?.NotifyDataSetChanged();
            if (_searchPanel is not null)
                _searchPanel.Visibility = ViewStates.Gone;
            return;
        }

        // 与 Windows FloatingBar 同规则：单引号不发查询
        if (query.Contains('\''))
            return;

        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = RunDebouncedSearchAsync(query, cts.Token);
    }

    private async Task RunDebouncedSearchAsync(string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(350, token);
            if (token.IsCancellationRequested || App.ContentDb is null) return;

            int version = ++_searchVersion;

            _mainHandler?.Post(() =>
            {
                if (version != _searchVersion || _searchPanel is null || _searchStatusText is null || _searchResultList is null)
                    return;

                _searchStatusText.Text = App.Localization?.Get("SearchResultPanel.Searching") ?? "正在搜索……";
                _searchStatusText.Visibility = ViewStates.Visible;
                _searchResultList.Visibility = ViewStates.Gone;
                _searchPanel.Visibility = ViewStates.Visible;
            });

            var results = await App.ContentDb.SearchAsync(query);
            if (token.IsCancellationRequested || version != _searchVersion) return;

            _mainHandler?.Post(() =>
            {
                if (token.IsCancellationRequested || version != _searchVersion
                    || _searchAdapter is null || _searchPanel is null
                    || _searchStatusText is null || _searchResultList is null)
                    return;

                _searchResults.Clear();
                foreach (var item in results.Take(30))
                    _searchResults.Add(item);

                _searchAdapter.SetQuery(query);
                _searchAdapter.NotifyDataSetChanged();

                if (_searchResults.Count == 0)
                {
                    var notFound = App.Localization?.Get("SearchResultPanel.NotFound", query)
                        ?? $"未找到关于 {query} 的内容";
                    _searchStatusText.Text = notFound;
                    _searchStatusText.Visibility = ViewStates.Visible;
                    _searchResultList.Visibility = ViewStates.Gone;
                }
                else
                {
                    _searchStatusText.Visibility = ViewStates.Gone;
                    _searchResultList.Visibility = ViewStates.Visible;
                    _searchResultList.SetSelection(0);
                    UpdateSearchPanelMaxHeight();
                }

                _searchPanel.Visibility = ViewStates.Visible;
            });
        }
        catch (TaskCanceledException) { }
        catch (Exception ex)
        {
            App.LogManager?.Error($"[FloatingWiki] 搜索失败：{ex.Message}");
        }
    }

    // =========================================================================
    // 词条宿主（复用与 Windows 完全一致的 index.html + iframeBridge + Keep-Alive 池）
    // =========================================================================

    private void LoadWikiHost(bool forceReload)
    {
        if (_webView is null) return;

        var book = App.AppStateManager?.ActiveWikiBook;
        var dataFolder = book?.DataFolder ?? "Terraria_Wiki_zh";
        if (!forceReload && string.Equals(_loadedDataFolder, dataFolder, StringComparison.Ordinal))
            return;

        _loadedDataFolder = dataFolder;
        _iframeReady = false;
        _backStack.Clear();

        bool isDark = App.AppStateManager?.IsDarkTheme ?? false;
        string theme = isDark ? "dark" : "light";
        string bgHex = isDark ? "#131313" : "#ffffff";
        string iframeSrc = $"{WikiVirtualHost.ContentBase}/{dataFolder}/index.html?theme={theme}&isMobile=True&zoom={_currentZoom}";

        string hostHtml = $$"""
<!doctype html>
<html>
<head>
  <meta charset="UTF-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <style>
    html, body { margin: 0; padding: 0; width: 100%; height: 100%; overflow: hidden; background: {{bgHex}}; }
    #wiki-frame { width: 100%; height: 100%; border: none; display: block; background: {{bgHex}}; }
  </style>
</head>
<body>
  <iframe id="wiki-frame" src="{{iframeSrc}}"></iframe>
  <script>
    window.addEventListener('message', function(e) {
      if (!e.data || typeof e.data !== 'object') return;
      var payload = e.data;
      if (payload.type === 'event' && payload.method === 'IframePageReady') {
        var frame = document.getElementById('wiki-frame');
        var pageTitle = '';
        try { pageTitle = (frame && frame.contentWindow && frame.contentWindow.pageTitle) || ''; } catch (_) {}
        payload = { type: 'event', method: 'IframePageReady', data: pageTitle };
      }
      if (window.FloatingWiki) {
        window.FloatingWiki.onIframeMessage(JSON.stringify(payload));
      }
    });
    window.sendToFloatingIframe = function(jsonStr) {
      var frame = document.getElementById('wiki-frame');
      if (frame && frame.contentWindow) {
        frame.contentWindow.postMessage(JSON.parse(jsonStr), '*');
      }
    };
  </script>
</body>
</html>
""";

        _webView.LoadDataWithBaseURL(
            $"{WikiVirtualHost.ContentBase}/",
            hostHtml,
            "text/html",
            "utf-8",
            null);
    }

    private void SendToIframe(string method, object? data)
    {
        if (_webView is null) return;

        var id = Guid.NewGuid().ToString("N")[..8];
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "req",
            ["id"] = id,
            ["method"] = method,
            ["data"] = data
        });
        PostJsonToIframe(payload);
    }

    private void ReplyToIframe(string? id, object? data)
    {
        if (_webView is null || string.IsNullOrEmpty(id)) return;

        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "res",
            ["id"] = id,
            ["data"] = data
        });
        PostJsonToIframe(payload);
    }

    private void PostJsonToIframe(string payloadJson)
    {
        var jsArg = JsonSerializer.Serialize(payloadJson);
        _mainHandler?.Post(() =>
        {
            _webView?.EvaluateJavascript($"window.sendToFloatingIframe && window.sendToFloatingIframe({jsArg});", null);
        });
    }

    internal void HandleIframeMessage(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
            var method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() : null;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            string dataStr = root.TryGetProperty("data", out var dEl)
                ? (dEl.ValueKind == JsonValueKind.String ? dEl.GetString() ?? string.Empty : dEl.GetRawText())
                : string.Empty;

            if (type == "event")
            {
                if (method == "IframePageReady")
                {
                    _mainHandler?.Post(() =>
                    {
                        if (!string.IsNullOrWhiteSpace(dataStr))
                        {
                            _currentTitle = dataStr;
                            if (_titleText is not null)
                                _titleText.Text = dataStr;
                        }

                        if (!_iframeReady)
                        {
                            _iframeReady = true;
                            var pending = _pendingInitialTitle;
                            _pendingInitialTitle = null;
                            var homeTitle = App.AppStateManager?.ActiveWikiBook?.DefaultPageTitle;
                            if (!string.IsNullOrWhiteSpace(pending)
                                && !string.Equals(pending, homeTitle, StringComparison.Ordinal)
                                && !string.Equals(pending, _currentTitle, StringComparison.Ordinal))
                            {
                                SendToIframe("GotoPage", pending);
                            }
                        }
                    });
                }
                return;
            }

            if (type != "req")
                return;

            switch (method)
            {
                case "GetIframeLocalization":
                {
                    var translations = App.Localization?.GetWebTranslations() ?? new Dictionary<string, string>();
                    ReplyToIframe(id, IframeBridge.ObjToJson(translations));
                    break;
                }
                case "NotifyPageActivated":
                {
                    if (!string.IsNullOrWhiteSpace(dataStr))
                    {
                        _currentTitle = dataStr;
                        _mainHandler?.Post(() =>
                        {
                            if (_titleText is not null)
                                _titleText.Text = dataStr;
                        });
                    }
                    ReplyToIframe(id, "[]");
                    break;
                }
                case "SaveToTabHistory":
                {
                    try
                    {
                        using var hDoc = JsonDocument.Parse(dataStr);
                        var hRoot = hDoc.RootElement;
                        var prevTitle = hRoot.TryGetProperty("title", out var pt) ? pt.GetString() : null;
                        double prevPos = hRoot.TryGetProperty("position", out var pp) && pp.TryGetDouble(out var d) ? d : 0;
                        if (!string.IsNullOrWhiteSpace(prevTitle))
                        {
                            if (_backStack.Count == 0 || !string.Equals(_backStack.Peek().Title, prevTitle, StringComparison.Ordinal))
                                _backStack.Push((prevTitle, prevPos));
                        }
                    }
                    catch { }
                    ReplyToIframe(id, null);
                    break;
                }
                case "WikiBackAsync":
                {
                    _mainHandler?.Post(GoBack);
                    ReplyToIframe(id, null);
                    break;
                }
                case "OpenExternalWebsite":
                {
                    if (!string.IsNullOrWhiteSpace(dataStr))
                    {
                        MainThread.BeginInvokeOnMainThread(async () =>
                        {
                            try { await Launcher.Default.OpenAsync(dataStr); } catch { }
                        });
                    }
                    ReplyToIframe(id, null);
                    break;
                }
                default:
                    ReplyToIframe(id, null);
                    break;
            }
        }
        catch (Exception ex)
        {
            App.LogManager?.Error($"[FloatingWiki] 处理 iframe 消息失败：{ex.Message}");
        }
    }

    private void NavigateToPage(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return;

        if (!_iframeReady)
        {
            _pendingInitialTitle = title;
            LoadWikiHost(forceReload: false);
            return;
        }

        SendToIframe("GotoPage", title);
    }

    private void GoBack()
    {
        if (_backStack.Count == 0)
            return;

        var (prevTitle, prevPos) = _backStack.Pop();
        var argsJson = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["title"] = prevTitle,
            ["position"] = prevPos
        });
        SendToIframe("BackToPage", argsJson);
    }

    private void GoHome()
    {
        if (!_iframeReady)
        {
            LoadWikiHost(forceReload: false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_currentTitle))
        {
            var homeTitle = App.AppStateManager?.ActiveWikiBook?.DefaultPageTitle;
            if (!string.Equals(_currentTitle, homeTitle, StringComparison.Ordinal))
                _backStack.Push((_currentTitle, 0));
        }
        SendToIframe("BackHome", "");
    }

    private void AdjustZoom(int delta)
    {
        int next = Math.Clamp(_currentZoom + delta, AppState.MinWikiZoom, AppState.MaxWikiZoom);
        if (next == _currentZoom)
            return;

        _currentZoom = next;
        Preferences.Default.Set("FloatingZoom", next);
        UpdateZoomButtonsState();
        SendToIframe("SetZoom", next);
    }

    // =========================================================================
    // 辅助工具
    // =========================================================================

    private void ApplyDefaultWindowBounds(WindowManagerLayoutParams lp, int screenW, int screenH)
    {
        bool landscape = screenW > screenH;
        if (landscape)
        {
            lp.Width = Math.Clamp((int)(screenW * 0.44), Dp(320), Math.Max(Dp(320), screenW - Dp(24)));
            lp.Height = Math.Clamp((int)(screenH * 0.84), Dp(260), Math.Max(Dp(260), screenH - Dp(24)));
            lp.X = Math.Max(Dp(8), screenW - lp.Width - Dp(12));
            lp.Y = Math.Max(Dp(12), (screenH - lp.Height) / 2);
        }
        else
        {
            lp.Width = Math.Clamp((int)(screenW * 0.88), Dp(280), Math.Max(Dp(280), screenW - Dp(16)));
            lp.Height = Math.Clamp((int)(screenH * 0.62), Dp(300), Math.Max(Dp(300), screenH - Dp(48)));
            lp.X = Math.Max(0, (screenW - lp.Width) / 2);
            lp.Y = Math.Max(Dp(36), (screenH - lp.Height) / 3);
        }
    }

    private (int Width, int Height) GetScreenSize()
    {
        var dm = Resources?.DisplayMetrics;
        return (dm?.WidthPixels ?? 1080, dm?.HeightPixels ?? 1920);
    }

    private int Dp(int dp)
    {
        float density = Resources?.DisplayMetrics?.Density ?? 2f;
        return (int)Math.Round(dp * density);
    }

    private void AttachViewSafely(AndroidView view, WindowManagerLayoutParams lp)
    {
        try
        {
            if (view.Parent is null)
                _windowManager?.AddView(view, lp);
        }
        catch (Exception ex)
        {
            App.LogManager?.Error($"[FloatingWiki] AddView 失败：{ex.Message}");
        }
    }

    private void RemoveViewSafely(AndroidView? view)
    {
        if (view is null) return;
        try
        {
            if (view.IsAttachedToWindow || view.Parent is not null)
                _windowManager?.RemoveView(view);
        }
        catch { }
    }

    private void UpdateViewLayoutSafely(AndroidView view, WindowManagerLayoutParams lp)
    {
        try
        {
            if (view.IsAttachedToWindow || view.Parent is not null)
                _windowManager?.UpdateViewLayout(view, lp);
        }
        catch { }
    }

    private static void UpdateAppStateFloatingFlag(bool open)
    {
        if (App.AppStateManager is null) return;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            App.AppStateManager.FloatingSearchOpen = open;
        });
    }

    // =========================================================================
    // 主题色板（直接对应 wwwroot/css/variables.css）
    // =========================================================================

    private readonly record struct ThemePalette(
        AndroidColor Bg,
        AndroidColor BgSecondary,
        AndroidColor TextPrimary,
        AndroidColor TextSecondary,
        AndroidColor HoverBg,
        AndroidColor PressedBg,
        AndroidColor BluePrimary,
        AndroidColor RedPrimary,
        AndroidColor RedTertiary,
        AndroidColor YellowText,
        AndroidColor YellowBg,
        AndroidColor Border,
        AndroidColor PanelBorder)
    {
        public static ThemePalette Create(bool isDark) => isDark
            ? new ThemePalette(
                Bg: AndroidColor.ParseColor("#FF131313"),
                BgSecondary: AndroidColor.ParseColor("#FF1E1F21"),
                TextPrimary: AndroidColor.ParseColor("#FFF9FAFB"),
                TextSecondary: AndroidColor.ParseColor("#FF9CA3AF"),
                HoverBg: AndroidColor.ParseColor("#FF1F2937"),
                PressedBg: AndroidColor.ParseColor("#FF374151"),
                BluePrimary: AndroidColor.ParseColor("#FF0091FF"),
                RedPrimary: AndroidColor.ParseColor("#FFFF4245"),
                RedTertiary: AndroidColor.ParseColor("#29FF4245"),
                YellowText: AndroidColor.ParseColor("#FFE5C13A"),
                YellowBg: AndroidColor.ParseColor("#29FFD600"),
                Border: AndroidColor.ParseColor("#FF2C2F36"),
                PanelBorder: AndroidColor.ParseColor("#FF262A30"))
            : new ThemePalette(
                Bg: AndroidColor.ParseColor("#FFFFFFFF"),
                BgSecondary: AndroidColor.ParseColor("#FFF6F6F6"),
                TextPrimary: AndroidColor.ParseColor("#FF111827"),
                TextSecondary: AndroidColor.ParseColor("#FF6B7280"),
                HoverBg: AndroidColor.ParseColor("#FFEEEEEE"),
                PressedBg: AndroidColor.ParseColor("#FFE3E3E3"),
                BluePrimary: AndroidColor.ParseColor("#FF0088FF"),
                RedPrimary: AndroidColor.ParseColor("#FFFF383C"),
                RedTertiary: AndroidColor.ParseColor("#29FF383C"),
                YellowText: AndroidColor.ParseColor("#FFB57C00"),
                YellowBg: AndroidColor.ParseColor("#29FFCC00"),
                Border: AndroidColor.ParseColor("#FFE0E2E6"),
                PanelBorder: AndroidColor.ParseColor("#FFE5E7EB"));
    }

    // =========================================================================
    // 搜索结果列表适配器（复刻 SearchResultPanel：标题高亮 + 跳转提示 + 两行摘要）
    // =========================================================================

    private sealed class SearchResultAdapter(
        Context context,
        List<SearchResultItem> items,
        ThemePalette palette,
        Func<int, int> dp) : BaseAdapter
    {
        private string _query = string.Empty;
        private Regex? _highlightRegex;

        public void SetQuery(string query)
        {
            _query = query;
            var terms = query
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(t => t.Length)
                .Select(Regex.Escape)
                .ToArray();

            _highlightRegex = terms.Length > 0
                ? new Regex(string.Join("|", terms), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                : null;
        }

        public override int Count => items.Count;

        public override Java.Lang.Object? GetItem(int position) => null;

        public override long GetItemId(int position) => position;

        public override AndroidView GetView(int position, AndroidView? convertView, ViewGroup? parent)
        {
            LinearLayout row;
            TextView titleView;
            TextView snippetView;

            if (convertView is LinearLayout existing && existing.ChildCount >= 2
                && existing.GetChildAt(0) is TextView existingTitle
                && existing.GetChildAt(1) is TextView existingSnippet)
            {
                row = existing;
                titleView = existingTitle;
                snippetView = existingSnippet;
            }
            else
            {
                row = new LinearLayout(context)
                {
                    Orientation = AndroidOrientation.Vertical
                };
                row.SetPadding(dp(12), dp(9), dp(12), dp(9));

                titleView = new TextView(context);
                titleView.SetTextSize(ComplexUnitType.Sp, 13.5f);
                titleView.SetTextColor(palette.TextPrimary);
                titleView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
                row.AddView(titleView, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent));

                snippetView = new TextView(context)
                {
                    Ellipsize = TextUtils.TruncateAt.End
                };
                snippetView.SetMaxLines(2);
                snippetView.SetTextSize(ComplexUnitType.Sp, 12f);
                snippetView.SetTextColor(palette.TextSecondary);
                snippetView.SetLineSpacing(0f, 1.35f);
                var snippetLp = new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = dp(3)
                };
                row.AddView(snippetView, snippetLp);
            }

            var item = items[position];
            titleView.SetText(BuildTitleSpan(item), TextView.BufferType.Spannable);

            var snippetSpan = BuildSnippetSpan(item.Snippet);
            if (snippetSpan.Length() > 0)
            {
                snippetView.SetText(snippetSpan, TextView.BufferType.Spannable);
                snippetView.Visibility = ViewStates.Visible;
            }
            else
            {
                snippetView.Visibility = ViewStates.Gone;
            }

            return row;
        }

        private SpannableStringBuilder BuildTitleSpan(SearchResultItem item)
        {
            var sb = new SpannableStringBuilder();
            AppendHighlighted(sb, item.Title ?? string.Empty);

            if (!string.IsNullOrWhiteSpace(item.RedirectTo))
            {
                var redirectLabel = App.Localization?.Get("SearchResultPanel.RedirectTo") ?? "跳转至";
                int start = sb.Length();
                sb.Append($"   ➔ {redirectLabel}: ");
                int targetStart = sb.Length();
                AppendHighlighted(sb, item.RedirectTo);
                int end = sb.Length();

                sb.SetSpan(new ForegroundColorSpan(palette.TextSecondary), start, targetStart, SpanTypes.ExclusiveExclusive);
                sb.SetSpan(new RelativeSizeSpan(0.84f), start, end, SpanTypes.ExclusiveExclusive);
                sb.SetSpan(new StyleSpan(TypefaceStyle.Normal), start, end, SpanTypes.ExclusiveExclusive);
            }

            return sb;
        }

        private void AppendHighlighted(SpannableStringBuilder sb, string text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            int baseOffset = sb.Length();
            sb.Append(text);

            if (_highlightRegex is null)
                return;

            foreach (Match m in _highlightRegex.Matches(text))
            {
                if (m.Length <= 0) continue;
                int s = baseOffset + m.Index;
                int e = s + m.Length;
                sb.SetSpan(new BackgroundColorSpan(palette.YellowBg), s, e, SpanTypes.ExclusiveExclusive);
                sb.SetSpan(new ForegroundColorSpan(palette.YellowText), s, e, SpanTypes.ExclusiveExclusive);
                sb.SetSpan(new StyleSpan(TypefaceStyle.Bold), s, e, SpanTypes.ExclusiveExclusive);
            }
        }

        private SpannableStringBuilder BuildSnippetSpan(string? rawSnippet)
        {
            var sb = new SpannableStringBuilder();
            if (string.IsNullOrWhiteSpace(rawSnippet))
                return sb;

            // FTS5 摘要中可能带有 <mark class="search-highlight">...</mark>
            var parts = MarkSplitRegex().Split(rawSnippet);
            foreach (var part in parts)
            {
                if (string.IsNullOrEmpty(part)) continue;

                var markMatch = MarkExtractRegex().Match(part);
                if (markMatch.Success)
                {
                    var inner = WebUtility.HtmlDecode(StripHtmlTags(markMatch.Groups[1].Value));
                    int s = sb.Length();
                    sb.Append(inner);
                    int e = sb.Length();
                    if (e > s)
                    {
                        sb.SetSpan(new BackgroundColorSpan(palette.YellowBg), s, e, SpanTypes.ExclusiveExclusive);
                        sb.SetSpan(new ForegroundColorSpan(palette.YellowText), s, e, SpanTypes.ExclusiveExclusive);
                        sb.SetSpan(new StyleSpan(TypefaceStyle.Bold), s, e, SpanTypes.ExclusiveExclusive);
                    }
                }
                else
                {
                    sb.Append(WebUtility.HtmlDecode(StripHtmlTags(part)));
                }
            }

            return sb;
        }

        private static string StripHtmlTags(string input) =>
            HtmlTagRegex().Replace(input, string.Empty);
    }

    [GeneratedRegex("(<mark\\b[^>]*>.*?</mark>)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MarkSplitRegex();

    [GeneratedRegex("^<mark\\b[^>]*>(.*?)</mark>$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MarkExtractRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    // =========================================================================
    // 左下角极简缩放指示器
    // =========================================================================

    private sealed class ResizeGripView : AndroidView
    {
        private readonly AndroidPaint _paint;
        private readonly Func<int, int> _dp;

        public ResizeGripView(Context context, AndroidColor color, Func<int, int> dp) : base(context)
        {
            _dp = dp;
            _paint = new AndroidPaint(PaintFlags.AntiAlias)
            {
                Color = color,
                Alpha = 90,
                StrokeWidth = Math.Max(1.5f, dp(1) * 1.2f)
            };
            _paint.SetStyle(AndroidPaint.Style.Stroke);
            _paint.StrokeCap = AndroidPaint.Cap.Round;
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            float h = Height;
            float p1 = _dp(5);
            float p2 = _dp(11);
            float p3 = _dp(9);
            float p4 = _dp(15);
            canvas.DrawLine(p1, h - p2, p2, h - p1, _paint);
            canvas.DrawLine(p1, h - p4, p4, h - p1, _paint);
        }
    }

    // =========================================================================
    // JS 桥接 & 触摸监听器
    // =========================================================================

    private sealed class FloatingWikiJsBridge(FloatingWikiService owner) : Java.Lang.Object
    {
        [JavascriptInterface]
        [Export("onIframeMessage")]
        public void OnIframeMessage(string rawJson) => owner.HandleIframeMessage(rawJson);
    }

    private sealed class BarButtonTouchListener(Action<bool> onPressedChanged)
        : Java.Lang.Object, AndroidView.IOnTouchListener
    {
        public bool OnTouch(AndroidView? v, MotionEvent? e)
        {
            if (e is null) return false;
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    onPressedChanged(true);
                    break;
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                case MotionEventActions.Outside:
                    onPressedChanged(false);
                    break;
            }
            return false; // 放行给 Click 事件
        }
    }

    private sealed class DragTouchListener(
        Func<(int X, int Y)> getPos,
        Action<int, int> setPos,
        Action? onClick,
        Action? onDragEnd,
        int tapSlopPx) : Java.Lang.Object, AndroidView.IOnTouchListener
    {
        private int _startX;
        private int _startY;
        private float _touchStartX;
        private float _touchStartY;
        private bool _moved;

        public bool OnTouch(AndroidView? v, MotionEvent? e)
        {
            if (e is null) return false;
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    (_startX, _startY) = getPos();
                    _touchStartX = e.RawX;
                    _touchStartY = e.RawY;
                    _moved = false;
                    return true;

                case MotionEventActions.Move:
                    float dx = e.RawX - _touchStartX;
                    float dy = e.RawY - _touchStartY;
                    if (!_moved && (Math.Abs(dx) > tapSlopPx || Math.Abs(dy) > tapSlopPx))
                        _moved = true;

                    if (_moved)
                        setPos(_startX + (int)dx, _startY + (int)dy);
                    return true;

                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    if (!_moved)
                        onClick?.Invoke();
                    else
                        onDragEnd?.Invoke();
                    return true;
            }
            return false;
        }
    }

    private sealed class ResizeTouchListener(
        Func<(int W, int H)> getSize,
        Action<int, int> setSize) : Java.Lang.Object, AndroidView.IOnTouchListener
    {
        private int _startW;
        private int _startH;
        private float _touchStartX;
        private float _touchStartY;

        public bool OnTouch(AndroidView? v, MotionEvent? e)
        {
            if (e is null) return false;
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    (_startW, _startH) = getSize();
                    _touchStartX = e.RawX;
                    _touchStartY = e.RawY;
                    return true;

                case MotionEventActions.Move:
                    // 把手在左下角：向左拉宽、向下拉高
                    int newW = _startW - (int)(e.RawX - _touchStartX);
                    int newH = _startH + (int)(e.RawY - _touchStartY);
                    setSize(newW, newH);
                    return true;

                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    return true;
            }
            return false;
        }
    }
}
