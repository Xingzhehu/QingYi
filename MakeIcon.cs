using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// Generate all shell icon sizes locally, including the small tray glyph.
class MakeIcon
{
    static byte[] Draw(int size)
    {
        int pixels = Math.Max(128, size);
        using (var canvas = new Bitmap(pixels, pixels))
        using (var g = Graphics.FromImage(canvas))
        using (var bg = new LinearGradientBrush(new Rectangle(0,0,64,64), Color.FromArgb(18,172,149), Color.FromArgb(0,97,87), 65f))
        using (var shape = new GraphicsPath())
        using (var mint = new SolidBrush(Color.FromArgb(156,250,218)))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(pixels / 64f, pixels / 64f);
            for (int i = 0; i < 4; i++)
                shape.AddArc(i == 1 || i == 2 ? 30 : 1, i >= 2 ? 30 : 1, 33, 33, 180 + i * 90, 90);
            shape.CloseFigure();
            g.FillPath(bg, shape);
            shape.Reset();
            shape.AddBezier(14,42,14,21,14,16,25,16);
            shape.AddLine(25,16,41,16);
            shape.AddBezier(41,16,41,23,37,28,30,28);
            shape.AddBezier(30,28,23,28,20,38,14,42);
            g.FillPath(Brushes.White, shape);
            shape.Reset();
            shape.AddBezier(50,22,50,43,50,48,39,48);
            shape.AddLine(39,48,23,48);
            shape.AddBezier(23,48,23,41,27,36,34,36);
            shape.AddBezier(34,36,41,36,44,26,50,22);
            g.FillPath(mint, shape);
            using (var ms = new MemoryStream())
            using (var small = new Bitmap(canvas, size, size))
            {
                small.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }
    }

    static void Main()
    {
        int[] sizes = {16,20,24,32,40,48,64,128,256};
        byte[][] frames = Array.ConvertAll(sizes, Draw);
        using (var output = new BinaryWriter(File.Create(@"build\QingYi.ico")))
        {
            output.Write((short)0); output.Write((short)1); output.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                output.Write((byte)sizes[i]); output.Write((byte)sizes[i]); output.Write((short)0);
                output.Write((short)1); output.Write((short)32);
                output.Write(frames[i].Length); output.Write(offset);
                offset += frames[i].Length;
            }
            foreach (byte[] frame in frames) output.Write(frame);
        }
    }
}
