using Android.Graphics;
using Android.Graphics.Drawables;
using AndroidX.Core.Graphics;
using AndroidColor = Android.Graphics.Color;
using AndroidPath = Android.Graphics.Path;
using AndroidPaint = Android.Graphics.Paint;

namespace Terraria_Wiki.Platforms.Android;

/// <summary>
/// 复用 Icon.razor（24×24 viewBox）中的 Fluent 矢量图标路径，
/// 让 Android 悬浮窗顶栏与搜索框图标与 Windows 悬浮窗保持完全一致的视觉风格。
/// </summary>
internal sealed class FloatingIconDrawable : Drawable
{
    public const string ArrowLeft = "arrow-left";
    public const string Home = "home";
    public const string ZoomOut = "zoom-out";
    public const string ZoomIn = "zoom-in";
    public const string Subtract = "subtract";
    public const string ArrowExit = "arrow-exit";
    public const string Search = "search";
    public const string Dismiss = "dismiss";

    private readonly AndroidPath _sourcePath;
    private readonly AndroidPath _renderPath = new();
    private readonly Matrix _matrix = new();
    private readonly AndroidPaint _paint;
    private readonly float _offsetX;
    private readonly float _offsetY;
    private readonly int _intrinsicSizePx;
    private int _alpha = 255;

    public FloatingIconDrawable(string iconName, AndroidColor color, int intrinsicSizePx)
    {
        var (pathData, offsetX, offsetY) = GetIconSpec(iconName);
        _sourcePath = PathParser.CreatePathFromPathData(pathData) ?? new AndroidPath();
        _sourcePath.SetFillType(AndroidPath.FillType.EvenOdd);
        _offsetX = offsetX;
        _offsetY = offsetY;
        _intrinsicSizePx = intrinsicSizePx;

        _paint = new AndroidPaint(PaintFlags.AntiAlias)
        {
            Color = color
        };
        _paint.SetStyle(AndroidPaint.Style.Fill);
    }

    public void SetIconColor(AndroidColor color)
    {
        _paint.Color = color;
        _paint.Alpha = _alpha;
        InvalidateSelf();
    }

    public override int IntrinsicWidth => _intrinsicSizePx;
    public override int IntrinsicHeight => _intrinsicSizePx;

    public override int Opacity => (int)Format.Translucent;

    public override void Draw(Canvas canvas)
    {
        var bounds = Bounds;
        if (bounds.Width() <= 0 || bounds.Height() <= 0)
            return;

        float scale = Math.Min(bounds.Width(), bounds.Height()) / 24f;
        float dx = bounds.Left + (bounds.Width() - 24f * scale) / 2f;
        float dy = bounds.Top + (bounds.Height() - 24f * scale) / 2f;

        _matrix.Reset();
        if (_offsetX != 0f || _offsetY != 0f)
            _matrix.PostTranslate(_offsetX, _offsetY);
        _matrix.PostScale(scale, scale);
        _matrix.PostTranslate(dx, dy);

        _sourcePath.Transform(_matrix, _renderPath);
        _renderPath.SetFillType(AndroidPath.FillType.EvenOdd);
        canvas.DrawPath(_renderPath, _paint);
    }

    public override void SetAlpha(int alpha)
    {
        _alpha = Math.Clamp(alpha, 0, 255);
        _paint.Alpha = _alpha;
        InvalidateSelf();
    }

    public override void SetColorFilter(ColorFilter? colorFilter)
    {
        _paint.SetColorFilter(colorFilter);
        InvalidateSelf();
    }

    private static (string PathData, float OffsetX, float OffsetY) GetIconSpec(string name) => name switch
    {
        ArrowLeft => (
            "M10.295 19.716a1 1 0 0 0 1.404-1.425l-5.37-5.29h13.67a1 1 0 1 0 0-2H6.336L11.7 5.714a1 1 0 0 0-1.404-1.424l-6.924 6.822a1.25 1.25 0 0 0 0 1.78l6.924 6.823Z",
            0f, 0f),
        Home => (
            "M10.55 2.532a2.25 2.25 0 0 1 2.9 0l6.75 5.692c.507.428.8 1.057.8 1.72v9.803a1.75 1.75 0 0 1-1.75 1.75h-3.5a1.75 1.75 0 0 1-1.75-1.75v-5.5a.25.25 0 0 0-.25-.25h-3.5a.25.25 0 0 0-.25.25v5.5a1.75 1.75 0 0 1-1.75 1.75h-3.5A1.75 1.75 0 0 1 3 19.747V9.944c0-.663.293-1.292.8-1.72l6.75-5.692Zm1.933 1.147a.75.75 0 0 0-.966 0L4.767 9.37a.75.75 0 0 0-.267.573v9.803c0 .138.112.25.25.25h3.5a.25.25 0 0 0 .25-.25v-5.5c0-.967.784-1.75 1.75-1.75h3.5c.966 0 1.75.783 1.75 1.75v5.5c0 .138.112.25.25.25h3.5a.25.25 0 0 0 .25-.25V9.944a.75.75 0 0 0-.267-.573l-6.75-5.692Z",
            0f, 0.25f),
        ZoomOut => (
            "M10 2C14.4183 2 18 5.58172 18 10C18 11.9391 17.3098 13.7168 16.1621 15.1016L20.7803 19.7197C21.0731 20.0126 21.0731 20.4874 20.7803 20.7803C20.4874 21.0732 20.0126 21.0732 19.7197 20.7803L15.1016 16.1621C13.7168 17.3098 11.9391 18 10 18C5.58172 18 2 14.4183 2 10C2 5.58172 5.58172 2 10 2ZM7.25 9.25C6.83579 9.25 6.5 9.58579 6.5 10C6.5 10.4142 6.83579 10.75 7.25 10.75H12.75C13.1642 10.75 13.5 10.4142 13.5 10C13.5 9.58579 13.1642 9.25 12.75 9.25H7.25Z",
            0.5f, 0.5f),
        ZoomIn => (
            "M10 2C14.4183 2 18 5.58172 18 10C18 11.9391 17.3098 13.7168 16.1621 15.1016L20.7803 19.7197C21.0731 20.0126 21.0731 20.4874 20.7803 20.7803C20.4874 21.0732 20.0126 21.0732 19.7197 20.7803L15.1016 16.1621C13.7168 17.3098 11.9391 18 10 18C5.58172 18 2 14.4183 2 10C2 5.58172 5.58172 2 10 2ZM10 6.5C9.58579 6.5 9.25 6.83579 9.25 7.25V9.25H7.25C6.83579 9.25 6.5 9.58579 6.5 10C6.5 10.4142 6.83579 10.75 7.25 10.75H9.25V12.75C9.25 13.1642 9.58579 13.5 10 13.5C10.4142 13.5 10.75 13.1642 10.75 12.75V10.75H12.75C13.1642 10.75 13.5 10.4142 13.5 10C13.5 9.58579 13.1642 9.25 12.75 9.25H10.75V7.25C10.75 6.83579 10.4142 6.5 10 6.5Z",
            0.5f, 0.5f),
        Subtract => (
            "M3.99609 13H19.9996C20.5519 13 20.9996 12.5523 20.9996 12C20.9996 11.4477 20.5519 11 19.9996 11H3.99609C3.44381 11 2.99609 11.4477 2.99609 12C2.99609 12.5523 3.44381 13 3.99609 13Z",
            0f, 0f),
        ArrowExit => (
            "M6.5 3C4.567 3 3 4.567 3 6.5V17.5C3 19.433 4.567 21 6.5 21H15C15.5523 21 16 20.5523 16 20C16 19.4477 15.5523 19 15 19H6.5C5.67157 19 5 18.3284 5 17.5V6.5C5 5.67157 5.67157 5 6.5 5H15C15.5523 5 16 4.55228 16 4C16 3.44772 15.5523 3 15 3H6.5ZM17.7071 7.29289C17.3166 6.90237 16.6834 6.90237 16.2929 7.29289C15.9024 7.68342 15.9024 8.31658 16.2929 8.70711L18.5858 11H9C8.44772 11 8 11.4477 8 12C8 12.5523 8.44772 13 9 13H18.5858L16.2929 15.2929C15.9024 15.6834 15.9024 16.3166 16.2929 16.7071C16.6834 17.0976 17.3166 17.0976 17.7071 16.7071L21.7071 12.7071C22.0976 12.3166 22.0976 11.6834 21.7071 11.2929L17.7071 7.29289Z",
            0f, 0f),
        Search => (
            "M10 2.75a7.25 7.25 0 0 1 5.63 11.819l4.9 4.9a.75.75 0 0 1-.976 1.134l-.084-.073-4.901-4.9A7.25 7.25 0 1 1 10 2.75Zm0 1.5a5.75 5.75 0 1 0 0 11.5 5.75 5.75 0 0 0 0-11.5Z",
            0.249f, 0.249f),
        Dismiss => (
            "m4.21 4.387.083-.094a1 1 0 0 1 1.32-.083l.094.083L12 10.585l6.293-6.292a1 1 0 1 1 1.414 1.414L13.415 12l6.292 6.293a1 1 0 0 1 .083 1.32l-.083.094a1 1 0 0 1-1.32.083l-.094-.083L12 13.415l-6.293 6.292a1 1 0 0 1-1.414-1.414L10.585 12 4.293 5.707a1 1 0 0 1-.083-1.32l.083-.094-.083.094Z",
            0f, 0f),
        _ => ("", 0f, 0f)
    };
}
