using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ResourceManager.Core;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace ResourceManager.App;

internal static class LibraryArtwork
{
    internal static BitmapSource Decode(byte[] bytes, int maxWidth = 640)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var source = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if ((long)source.PixelWidth * source.PixelHeight > 80_000_000)
            throw new InvalidDataException("图片过大。");
        var width = Math.Clamp(maxWidth, 1, 640);
        var scale = Math.Min(1, Math.Min((double)width / source.PixelWidth, width * .625 / source.PixelHeight));
        BitmapSource pixels = scale < 1 ? new TransformedBitmap(source, new ScaleTransform(scale, scale)) : source;
        // Detach the decoded pixels so the image does not keep the input byte[] or decoder alive.
        var bitmap = new WriteableBitmap(pixels);
        bitmap.Freeze();
        return bitmap;
    }

    internal static byte[] Encode(string path)
    {
        using var source = File.OpenRead(path);
        return Encode(source);
    }

    internal static byte[] Encode(Stream source)
    {
        var decoder = BitmapDecoder.Create(source, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        return Encode(decoder.Frames[0]);
    }

    internal static byte[] Encode(BitmapSource frame)
    {
        if ((long)frame.PixelWidth * frame.PixelHeight > 80_000_000) throw new InvalidDataException("图片过大，请选择较小的封面。");
        var scale = Math.Min(1, Math.Min(640d / frame.PixelWidth, 400d / frame.PixelHeight));
        var scaled = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        using var output = new MemoryStream();
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(scaled));
        png.Save(output);
        if (output.Length <= 524288) return output.ToArray();
        var jpeg = new JpegBitmapEncoder { QualityLevel = 88 };
        jpeg.Frames.Add(BitmapFrame.Create(scaled));
        output.SetLength(0);
        jpeg.Save(output);
        return output.ToArray();
    }

    private static readonly Dictionary<string, ImageSource> illustrations = [];
    internal static ImageSource Default(string category)
    {
        if (illustrations.TryGetValue(category, out var image)) return image;
        static Brush Paint(string hex) => new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString("#" + hex));
        var drawing = new DrawingGroup();
        using (var d = drawing.Open())
        {
            void Box(double x, double y, double w, double h, string hex, double r = 5) =>
                d.DrawRoundedRectangle(Paint(hex), null, new Rect(x,y,w,h), r,r);
            void Label(string text, int x, int y, string color, int size) =>
                d.DrawText(new FormattedText(text, CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                    new Typeface("Consolas"), size, Paint(color), 1),new Point(x,y));
            void Shape(string path, string hex) => d.DrawGeometry(Paint(hex), null, Geometry.Parse(path));
            Box(0,0,320,200,"EEF3FA",10);
            switch (category)
            {
                case "模型":
                    Shape("M160,20 L246,63 160,106 74,63 Z","8FBDFA");
                    Shape("M74,70 L157,112 157,185 74,144 Z","4278D0");
                    Shape("M246,70 L163,112 163,185 246,144 Z","244F9D");
                    break;
                case "音频":
                    Box(0,0,320,200,"EBE8FD",10);
                    for (int i=0;i<45;i++)
                    {
                        double h=8+Math.Abs(Math.Sin(i*1.78))*116*Math.Pow(Math.Sin(i*Math.PI/44),2);
                        Box(26+i*6,100-h/2,4,h,i<25?"6952CA":"9983EB",2);
                    }
                    break;
                case LibraryItem.Software:
                    Box(0,0,320,200,"E6F1FC",10);
                    Box(53,27,214,145,"284F92",12);
                    Box(57,49,206,119,"FFFFFF",7);
                    for (int i=0;i<3;i++) Box(66+i*12,35,6,6,"C9E9FF",3);
                    Box(66,58,45,101,"E0EEFF",6);
                    for (int i=0;i<4;i++) Box(75,71+i*17,27,5,i==0?"3673D1":"91AEDA",2);
                    Box(122,62,80,9,"244C86",3);
                    for (int i=0;i<3;i++) Box(122+i*45,82,39,26,i==0?"8DB8F5":"D4E6FF",5);
                    Shape("M122,147 L150,129 178,136 220,116 250,130 250,155 122,155Z","CDE8FC");
                    Shape("M122,144 L150,126 178,133 220,113 250,127 250,132 220,118 178,138 150,131 122,149Z","3375CF");
                    break;
                case LibraryItem.Plugin:
                    Box(0,0,320,200,"E1F3F0",10);
                    Box(84,41,131,129,"B4DFD8",15);
                    Shape("M80,154 L80,52 Q80,35 97,35 L130,35 C113,-6 187,-6 170,35 L200,35 Q215,35 215,51 L215,79 C258,60 258,132 215,113 L215,144 Q215,157 199,157 L171,157 C188,115 112,115 130,157 L95,157 Q80,157 80,142Z","197F77");
                    Box(98,55,94,8,"B3F2DD",4);
                    Box(98,75,59,6,"65C9B5",3);
                    Box(98,91,75,6,"65C9B5",3);
                    break;
                case "代码模块":
                    Box(0,0,320,200,"192B45",10);
                    for (int i=0;i<3;i++) Box(22+i*14,19,8,8,new[]{"F5998E","FFD087","68D4AC"}[i]);
                    Label("public class",24,47,"8AD8FF",20);
                    Label("{",24,78,"FFFFFF",20);
                    Label("return value;",54,109,"7BE3BF",20);
                    Label("}",24,140,"FFFFFF",20);
                    break;
                case LibrarySkill.Category:
                    Box(0,0,320,200,"E9EEFF",10);
                    Box(72,45,151,133,"ADBDF4",14);
                    Box(84,34,151,133,"637ADD",14);
                    Box(96,23,151,133,"FFFFFF",14);
                    Box(116,47,49,8,"4E60BD",4);
                    Box(116,68,91,6,"C4CEF4",3);
                    Box(116,83,68,6,"C4CEF4",3);
                    Box(115,105,111,31,"303F86",6);
                    Label("SKILL.md",127,109,"FFFFFF",19);
                    Shape("M232,13 Q235,43 265,46 Q235,50 232,80 Q228,50 198,46 Q228,43 232,13Z","7956DA");
                    Shape("M265,65 Q266,76 278,78 Q266,79 265,91 Q263,79 252,78 Q263,76 265,65Z","377DBD");
                    break;
                case "图像":
                    Box(0,0,320,200,"D7EFFB",10);
                    Box(205,32,49,49,"FFCA78",25);
                    Shape("M0,170 L92,69 218,200 0,200 Z","759FD6");
                    Shape("M63,200 L199,99 320,177 320,200 Z","408492");
                    break;
                default:
                    Box(0,0,320,200,"DEF3ED",10);
                    Box(53,26,214,148,"FFFFFF",9);
                    Box(53,26,214,28,"348D7C",5);
                    for(int i=0;i<4;i++)
                        for(int j=0;j<3;j++)
                            Box(65+j*68,68+i*26,52,13,(i+j)%2==0?"B5DFD1":"DDEDE8",3);
                    break;
            }
        }
        drawing.Freeze();
        image = new DrawingImage(drawing);
        image.Freeze();
        return illustrations[category] = image;
    }
}
