using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Pen = System.Windows.Media.Pen;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace ResourceManager.App;

internal static class LibraryCoverRenderer
{
    internal static byte[] Project()
    {
        using var input = typeof(LibraryCoverRenderer).Assembly.GetManifestResourceStream("ResourceManager.ProjectCover.png")
            ?? throw new InvalidOperationException("缺少项目封面。");
        return LibraryArtwork.Encode(input);
    }

    internal static byte[] Render(string title, string category, string? badge, string? icon)
    {
        string[] palette = ["60E1E1", "89BAFF", "B3ABFF", "69EBBC", "FFBD7A", "F49EC1"];
        var accent = (Color)System.Windows.Media.ColorConverter.ConvertFromString("#" + palette[title.Sum(c => (int)c) % palette.Length]);
        var ink = new SolidColorBrush(accent);
        var tag = category switch
        {
            "软件" => "SOFTWARE", "插件" => "PLUGIN", "代码模块" => "CODE MODULE", "模型" => "3D MODEL",
            "音频" => "AUDIO", "图像" => "IMAGE", "Skill" => "SKILL", _ => "RESOURCE"
        };
        var visual = new DrawingVisual();
        using (var d = visual.RenderOpen())
        {
            var rect = new Rect(0, 0, 900, 540);
            d.DrawRectangle(new LinearGradientBrush(Color.FromRgb(16, 27, 48), Color.FromRgb(27, 46, 65), 90), null, rect);
            var glow = new RadialGradientBrush(Color.FromArgb(95, accent.R, accent.G, accent.B), Colors.Transparent)
            {
                Center = new Point(.82, .24), GradientOrigin = new Point(.82, .24), RadiusX = .58, RadiusY = .96
            };
            d.DrawRectangle(glow, null, rect);
            var ring = new Pen(new SolidColorBrush(Color.FromArgb(26, 215, 240, 255)), 2);
            for (int r = 155; r < 500; r += 38) d.DrawEllipse(null, ring, new Point(450, 204), r, r);
            var dot = new SolidColorBrush(Color.FromArgb(52, 255, 255, 255));
            for (int x = 18; x < 900; x += 36)
                if (Math.Abs(x - 450) > 265)
                    for (int y = 18; y < 540; y += 36) d.DrawEllipse(dot, null, new Point(x, y), 1.25, 1.25);

            void Label(string value, double y, double size, double width, Brush brush)
            {
                var font = new Typeface(new System.Windows.Media.FontFamily("Microsoft YaHei"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                var text = new FormattedText(value, CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight, font, size, brush, 1);
                if (text.Width > width) text.SetFontSize(Math.Max(20, size * width / text.Width));
                text.MaxTextWidth = width;
                text.MaxLineCount = 1;
                text.Trimming = TextTrimming.CharacterEllipsis;
                text.TextAlignment = TextAlignment.Center;
                d.DrawText(text, new Point(450 - width / 2, y - text.Height / 2));
            }

            if (icon != null)
            {
                var image = LibraryArtwork.Decode(LibraryArtwork.Encode(icon));
                var scale = 188d / Math.Max(image.PixelWidth, image.PixelHeight);
                var w = image.PixelWidth * scale;
                var h = image.PixelHeight * scale;
                d.DrawImage(image, new Rect(450 - w / 2, 182 - h / 2, w, h));
            }
            else if (category == "音频")
            {
                var pen = new Pen(ink, 6);
                for (int t = -14; t <= 14; t++)
                {
                    double h = 11 + Math.Abs(Math.Sin(t * .61)) * 80 * (1 - Math.Abs(t) / 18d);
                    d.DrawLine(pen, new Point(450 + t * 10, 185 - h), new Point(450 + t * 10, 185 + h));
                }
            }
            else
            {
                d.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(155, 9, 23, 47)), new Pen(ink, 4), new Rect(309, 96, 282, 169), 36, 36);
                Label(badge ?? category, 180, 82, 240, ink);
            }
            Label(title, 351, 71, 730, Brushes.White);
            Label(tag, 451, 27, 360, ink);
        }
        var bitmap = new RenderTargetBitmap(900, 540, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return LibraryArtwork.Encode(bitmap);
    }
}
