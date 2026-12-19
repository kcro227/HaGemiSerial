using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace HaGemiSerial.App.Services;

/// <summary>
/// The glass and its bevel sample the same light field. Rasterize the curves once
/// per theme, independently of window size, pointer motion and terminal updates.
/// </summary>
internal sealed class LiquidGlassArtwork : IDisposable
{
    private RenderTargetBitmap? _dark;
    private RenderTargetBitmap? _light;
    private Bitmap? _darkBlur;
    private Bitmap? _lightBlur;

    public RenderTargetBitmap Get(bool dark) =>
        dark ? _dark ??= Create(true) : _light ??= Create(false);

    public Bitmap? GetDiffuse(IImageBrushSource? source)
    {
        if (source is null) return null;
        if (ReferenceEquals(source, _dark)) return _darkBlur ??= Blur(_dark!);
        if (ReferenceEquals(source, _light)) return _lightBlur ??= Blur(_light!);
        return null;
    }

    private static Bitmap Blur(RenderTargetBitmap source)
    {
        // Keep the readback below 256 KiB. The same blur is shared by all split panes.
        using var small = new RenderTargetBitmap(new PixelSize(320, 200));
        using (var context = small.CreateDrawingContext())
            context.DrawImage(source, new Rect(small.Size));
        try
        {
            return BackgroundImageLoader.TryCreateBlurredBitmap(small, new PixelRect(small.PixelSize), 8) ?? source;
        }
        catch (NotSupportedException)
        {
            // Some backends can draw a render target but cannot read its pixels.
            return source;
        }
    }

    public void Dispose()
    {
        if (_darkBlur != _dark) _darkBlur?.Dispose();
        if (_lightBlur != _light) _lightBlur?.Dispose();
        _darkBlur = _lightBlur = null;
        _dark?.Dispose();
        _light?.Dispose();
        _dark = _light = null;
    }

    private static RenderTargetBitmap Create(bool dark)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(1600, 1000), new Vector(120, 120));
        try
        {
            using var canvas = bitmap.CreateDrawingContext();
            var bounds = new Rect(0, 0, 1280, 800);
            Color Tone(string night, string day) => Color.Parse(dark ? night : day);
            LinearGradientBrush Wash(double x, double y, double u, double v,
                params (double Offset, string Night, string Day)[] stops)
            {
                var brush = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(x, y, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(u, v, RelativeUnit.Relative),
                };
                foreach (var stop in stops)
                    brush.GradientStops.Add(new GradientStop(Tone(stop.Night, stop.Day), stop.Offset));
                return brush;
            }

            void Bloom(double x, double y, double width, double height, string night, string day)
            {
                var c = Tone(night, day);
                var brush = new RadialGradientBrush
                {
                    Center = RelativePoint.Center, GradientOrigin = RelativePoint.Center,
                    RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
                    RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(c, 0),
                        new GradientStop(Color.FromArgb((byte)(c.A * .46), c.R, c.G, c.B), .48),
                        new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1),
                    }
                };
                canvas.FillRectangle(brush, new Rect(x - width, y - height, width * 2, height * 2));
            }

            void Curve(string data, IBrush fill, IBrush edge) =>
                canvas.DrawGeometry(fill, new Pen(edge, 1.2), StreamGeometry.Parse(data));

            canvas.FillRectangle(Wash(0, 0, 1, 1,
                (0, "#112C58", "#8FCCFF"), (.48, "#080F31", "#EDE8FF"), (1, "#201048", "#A1B4FA")), bounds);
            Bloom(300, 20, 680, 570, "#D31F87CE", "#DA9FFFF9");
            Bloom(1140, 195, 530, 580, "#CF7543DA", "#ECF6C4FF");

            // A broad translucent fold with a sky-blue leading edge.
            Curve("M-20 610 C270 700 540 418 627 188 C687 28 817 -65 1068 -38 L1320 -40 L1320 850 L-20 850 Z",
                Wash(.22, .08, .49, .71,
                    (0, "#EB52DFFC", "#F6E0FFFF"), (.27, "#BA1871D0", "#BF84D6FF"),
                    (.59, "#A21337B1", "#865788FD"), (1, "#0011267E", "#005788FD")),
                Wash(0, .58, .62, 0, (0, "#0089FFFF", "#28FFFFFF"), (.62, "#DAA9FBFF", "#FEFFFFFF"),
                    (1, "#305DBDFF", "#44FFFFFF")));
            Bloom(458, 445, 418, 295, "#B223CDF7", "#C4BCFFFC");
            Bloom(748, 150, 260, 395, "#761035B1", "#72FDFDFF");

            // The crossing crescent leaves a calm, dark area behind the active document.
            Curve("M-20 520 C315 355 442 675 793 438 C1018 286 1044 12 1310 36 L1310 840 L-20 840 Z",
                Wash(.34, .21, .56, .94,
                    (0, "#96143282", "#99FDFDFF"), (.32, "#C70D2B71", "#AB99BEFF"),
                    (.56, "#E707184A", "#D468AAFC"), (1, "#FF080F2F", "#FFC2DFFF")),
                Wash(.17, .55, 1, .09, (0, "#266DA5FF", "#3CFFFFFF"), (.6, "#C597D0FF", "#ECFFFFFF"),
                    (1, "#32CED4FF", "#64FFFFFF")));
            Bloom(1025, 278, 360, 305, "#C47C58FD", "#CEE9D3FF");
            Bloom(280, 790, 580, 410, "#C01C69E1", "#C260E5F2");

            Curve("M102 854 C298 539 625 664 901 487 C1088 367 1136 177 1320 197 L1320 853 Z",
                Wash(.38, .44, .62, .95,
                    (0, "#A208255E", "#AFD1FFFF"), (.24, "#B60A6DCC", "#BD84DFFF"),
                    (.51, "#B00743A5", "#8E5D99F9"), (1, "#2208226B", "#44DBD7FF")),
                Wash(.1, .85, .9, 0, (0, "#26FFFFFF", "#76FFFFFF"), (.52, "#C38BECFF", "#F0FFFFFF"),
                    (1, "#0041BCFF", "#00FFFFFF")));
            Bloom(833, 563, 465, 242, "#8F07B1ED", "#AEF5FFFF");
            Curve("M349 840 C545 619 886 703 1074 501 C1173 395 1250 365 1310 372 L1310 830 Z",
                Wash(.25, .26, .62, .95,
                    (0, "#D61D6CB0", "#D1E6F9FF"), (.2, "#EC103681", "#B7BBC5FF"),
                    (.55, "#EB141859", "#B69996F7"), (1, "#FD291152", "#FCDED0FF")),
                Wash(.1, .75, 1, .17, (0, "#00FFFFFF", "#00FFFFFF"), (.48, "#BF80EEFC", "#EEFFFFFF"),
                    (1, "#66C4ACFF", "#87FFFFFF")));
            Bloom(1250, 670, 470, 440, "#AB9B50E6", "#E4FFCEF0");
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }
}
