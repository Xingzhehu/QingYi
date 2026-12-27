using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace QingYi
{
    // Physical pixels throughout, including displays left of the primary monitor.
    internal sealed class Snip : Form
    {
        readonly Bitmap desktop;
        readonly Rectangle bounds;
        Point first, cursor;
        bool dragging;
        public Rectangle SelectionBox { get; private set; }
        public Point ScreenPoint { get { return new Point(bounds.X + cursor.X, bounds.Y + cursor.Y); } }

        public Snip(Bitmap desktop, Rectangle bounds)
        {
            this.desktop = desktop;
            this.bounds = bounds;
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            Cursor = Cursors.Cross;
            KeyPreview = true;
            Bounds = bounds;
            cursor = new Point(Cursor.Position.X - bounds.X, Cursor.Position.Y - bounds.Y);
            Shown += delegate {
                Native.SetWindowPos(Handle, new IntPtr(-1), bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0x0040);
                Activate();
                Native.SetForegroundWindow(Handle);
            };
            Deactivate += delegate { if (Visible && DialogResult == DialogResult.None) DialogResult = DialogResult.Cancel; };
            KeyDown += delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) DialogResult = DialogResult.Cancel; };
        }

        public static Bitmap Freeze(Rectangle bounds)
        {
            var shot = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            try
            {
                using (var g = Graphics.FromImage(shot))
                    g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                return shot;
            }
            catch { shot.Dispose(); throw; }
        }

        public static byte[] Encode(Bitmap desktop, Rectangle region)
        {
            // The request only contains this crop. Avoid oversized inline PNGs for large displays.
            double ratio = Math.Min(1, Math.Sqrt(3500000.0 / region.Width / region.Height));
            int w = Math.Max(1, (int)Math.Round(region.Width * ratio));
            int h = Math.Max(1, (int)Math.Round(region.Height * ratio));
            using (var image = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            using (var ms = new MemoryStream())
            {
                using (var g = Graphics.FromImage(image))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    using (var crop = desktop.Clone(region, PixelFormat.Format24bppRgb))
                        g.DrawImage(crop, new Rectangle(0, 0, w, h), new Rectangle(0, 0, crop.Width, crop.Height), GraphicsUnit.Pixel);
                }
                image.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

        public static Rectangle RegionFor(Point a, Point b, Size limit)
        {
            return Rectangle.Intersect(Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
                Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)), new Rectangle(Point.Empty, limit));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { DialogResult = DialogResult.Cancel; return; }
            if (e.Button != MouseButtons.Left) return;
            first = cursor = e.Location;
            dragging = Capture = true;
            SelectionBox = Rectangle.Empty;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            cursor = e.Location;
            if (dragging) SelectionBox = RegionFor(first, cursor, desktop.Size);
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !dragging) return;
            cursor = e.Location;
            SelectionBox = RegionFor(first, cursor, desktop.Size);
            Capture = dragging = false;
            if (SelectionBox.Width >= 5 && SelectionBox.Height >= 5) DialogResult = DialogResult.OK;
            else { SelectionBox = Rectangle.Empty; Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var r = SelectionBox;
            float scale = (float)Native.Scale(ScreenPoint);
            g.DrawImageUnscaled(desktop, Point.Empty);
            using (var shade = new SolidBrush(Color.FromArgb(107, 5, 21, 26)))
            {
                if (!r.IsEmpty) g.ExcludeClip(r);
                g.FillRectangle(shade, ClientRectangle);
                g.ResetClip();
            }
            if (!r.IsEmpty)
            {
                using (var edge = new Pen(Color.FromArgb(53, 234, 190), 2 * scale)) g.DrawRectangle(edge, r);
                float k = scale * 6;
                foreach (int x in new[] {r.Left, r.Right})
                    foreach (int y in new[] {r.Top, r.Bottom}) g.FillEllipse(Brushes.White, x-k/2, y-k/2, k, k);
            }
            string hint = dragging ? r.Width + " × " + r.Height : "拖动框选翻译区域    ·    Esc 取消";
            var screen = Screen.FromPoint(ScreenPoint).Bounds;
            screen.Offset(-bounds.X, -bounds.Y);
            using (var font = new Font("Microsoft YaHei UI", scale * 13, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fill = new SolidBrush(Color.FromArgb(243, 18, 46, 47)))
            {
                var size = g.MeasureString(hint, font);
                float w = size.Width + 26 * scale, h = size.Height + 16 * scale;
                float x = Math.Max(screen.Left, Math.Min(cursor.X + 18*scale, screen.Right-w-4));
                float y = cursor.Y + 21*scale;
                if (y + h > screen.Bottom) y = cursor.Y-h-16*scale;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float d = 15 * scale;
                using (var path = new GraphicsPath())
                {
                    path.AddArc(x,y,d,d,180,90); path.AddArc(x+w-d,y,d,d,270,90);
                    path.AddArc(x+w-d,y+h-d,d,d,0,90); path.AddArc(x,y+h-d,d,d,90,90);
                    path.CloseFigure();
                    g.FillPath(fill, path);
                }
                g.DrawString(hint, font, Brushes.White, x + 13*scale, y + 8*scale);
            }
        }
    }
}
