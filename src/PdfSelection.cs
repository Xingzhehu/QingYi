using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Rect = System.Windows.Rect;
using Endpoint = System.Windows.Automation.Text.TextPatternRangeEndpoint;
using WPoint = System.Windows.Point;

namespace QingYi
{
    internal static class PdfSelection
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(IntPtr window, StringBuilder title, int length);

        internal static bool HasPdfTitle(IntPtr window, int pid)
        {
            using (var process = Process.GetProcessById(pid))
                if (!String.Equals(process.ProcessName, "msedge", StringComparison.OrdinalIgnoreCase)) return false;
            var title = new StringBuilder(512);
            return GetWindowText(window, title, title.Capacity) > 0 &&
                title.ToString().IndexOf(".pdf", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Probe a small patch around the click. Edge can report zero ranges,
        // or put a floating toolbar over one end of a visibly selected line.
        // This confirms the click only, it never supplies text.
        internal static bool ConfirmedHighlight(Mark gesture, Point click)
        {
            if (!gesture.AtEnd(click)) return ClickOnHighlight(gesture.Window, click);
            if (ClickOnHighlight(gesture.Window, click, gesture) ||
                ClickOnHighlight(gesture.Window, gesture.InsideEnd(5), gesture)) return true;
            // Reverse drags can put the first glyph under the toolbar shadow.
            // Only probe a little farther if this toolbar belongs to the PDF.
            var hit = Native.GetAncestor(Native.WindowFromPoint(click), 2);
            return gesture.OwnsPopup(hit) && ClickOnHighlight(gesture.Window, gesture.InsideEnd(9), gesture);
        }

        internal static bool ClickOnHighlight(IntPtr window, Point click, Mark endpoint = null)
        {
            var hit = Native.GetAncestor(Native.WindowFromPoint(click), 2);
            if (Native.GetForegroundWindow() != window || (hit != window &&
                (endpoint == null || !endpoint.OwnsPopup(hit)))) return false;
            int radius = (int)Math.Ceiling(10 * Native.Scale(click));
            using (var patch = new Bitmap(2 * radius + 1, 6 * radius + 1, PixelFormat.Format32bppArgb))
            {
                using (var graphics = Graphics.FromImage(patch))
                    graphics.CopyFromScreen(click.X - radius, click.Y - 3 * radius, 0, 0, patch.Size);
                return HasHighlight(patch);
            }
        }

        internal static bool HasHighlight(Bitmap patch)
        {
            int x = patch.Width / 2, y = patch.Height / 2;
            int rows = 0, near = 0, outside = 0;
            for (int j = 0; j < patch.Height; j++)
            {
                int blue = 0, center = 0;
                for (int i = 0; i < patch.Width; i++)
                    if (Blue(patch.GetPixel(i, j).ToArgb()))
                    {
                        ++blue;
                        if (Math.Abs(i - x) <= 2) ++center;
                    }
                if (blue < patch.Width / 4 || center < 2) continue;
                int distance = Math.Abs(j - y);
                if (distance <= x) ++rows;
                if (distance <= 3) ++near;
                if (distance > 2 * x) ++outside;
            }
            // Require blue behind the glyph, not an adjacent selection or
            // solid blue page background.
            return rows >= Math.Max(3, x / 3) && near >= 1 && outside < 2 * x;
        }

        static bool Blue(int pixel)
        {
            int r = (pixel >> 16) & 255, g = (pixel >> 8) & 255, b = pixel & 255;
            return b >= 135 && b - r >= 24 && g - r >= 7 && b - g >= 8;
        }
        // Accessibility selection offsets can include invisible annotation
        // characters. Use the original drag to locate the rows, then require
        // a visible highlight before either endpoint is accepted.
        internal static TextPatternRange FromDrag(TextPattern pattern, Mark gesture)
        {
            if (gesture.Start == gesture.End) return null;
            try
            {
                var a = pattern.RangeFromPoint(new WPoint(gesture.Start.X, gesture.Start.Y));
                var b = pattern.RangeFromPoint(new WPoint(gesture.End.X, gesture.End.Y));
                if (a == null || b == null) return null;
                if (a.CompareEndpoints(Endpoint.Start, b, Endpoint.Start) > 0)
                {
                    var temp = a; a = b; b = temp;
                }
                b.ExpandToEnclosingUnit(TextUnit.Character);
                a.MoveEndpointByRange(Endpoint.End, b, Endpoint.End);
                return a.CompareEndpoints(Endpoint.Start, a, Endpoint.End) < 0 ? a : null;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        // Edge's PDF reader exposes the PDF as an unnamed automation ID document
        // nested inside its own web view. Ordinary web pages use RootWebArea.
        public static bool IsEdgePdf(AutomationElement node, IntPtr window)
        {
            if (node.Current.FrameworkId != "Chrome") return false;
            using (var process = Process.GetProcessById(Native.Pid(window)))
                if (!String.Equals(process.ProcessName, "msedge", StringComparison.OrdinalIgnoreCase)) return false;
            var walker = TreeWalker.ControlViewWalker;
            // FromPoint often stops on the containing canvas. Keyboard focus
            // instead lands on the PDF document itself or a text descendant.
            bool embeddedDocument = false;
            if (node.Current.ControlType == ControlType.Document && node.Current.AutomationId == "RootWebArea")
            {
                var child = walker.GetFirstChild(node);
                embeddedDocument = child != null && child.Current.ControlType == ControlType.Document &&
                    String.IsNullOrEmpty(child.Current.AutomationId);
            }
            int roots = 0;
            for (int i = 0; node != null && i < 12; ++i, node = walker.GetParent(node))
            {
                if (node.Current.ControlType == ControlType.Window) break;
                if (node.Current.ControlType != ControlType.Document) continue;
                if (node.Current.AutomationId == "RootWebArea") ++roots;
                else if (String.IsNullOrEmpty(node.Current.AutomationId)) embeddedDocument = true;
                if (embeddedDocument && roots == 2)
                {
                    if ((node.Current.Name ?? "").IndexOf(".pdf", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    var controls = walker.GetFirstChild(node);
                    return controls != null && controls.Current.ControlType == ControlType.ToolBar;
                }
            }
            return false;
        }

        // The PDF accessibility tree includes separate overlapping boxes for
        // links, even where the link text is already in the underlying text run.
        internal static Rect[] Lines(Rect[] boxes)
        {
            var rows = new List<Rect>();
            foreach (var box in boxes)
            {
                if (box.IsEmpty || box.Width < 1 || box.Height < 1) continue;
                if (rows.Count > 0)
                {
                    var last = rows[rows.Count - 1];
                    if (Math.Min(last.Bottom, box.Bottom) - Math.Max(last.Top, box.Top) >
                        Math.Min(last.Height, box.Height) * .65 && box.Left <= last.Right + last.Height &&
                        box.Right >= last.Left - last.Height)
                    {
                        rows[rows.Count - 1] = Rect.Union(last, box);
                        continue;
                    }
                }
                rows.Add(box);
            }
            return rows.ToArray();
        }

        // An empty line is not highlighted. A null result is ambiguous and
        // must not be silently skipped when looking for the selected edges.
        internal static Rect Highlight(Bitmap band, int originX, Rect line)
        {
            return Scan(band, originX, line) ?? Rect.Empty;
        }

        internal static Rect? Scan(Bitmap band, int originX, Rect line)
        {
            int width = band.Width, height = band.Height;
            var hits = new byte[width];
            var data = band.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                var pixels = new int[width];
                foreach (int percent in new[] { 6, 12, 26, 69, 85, 92 })
                {
                    int y = height * percent / 100;
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, 0, width);
                    for (int i = 0; i < width; ++i)
                    {
                        if (Blue(pixels[i])) ++hits[i];
                    }
                }
            }
            finally { band.UnlockBits(data); }
            int left = -1, right = -1, votes = 0;
            for (int x = 0; x < width; ++x)
            {
                if (hits[x] < 3) continue;
                if (right >= 0 && x - right > Math.Max(5, height * .4)) return null;
                if (left < 0) left = x;
                right = x;
                ++votes;
            }
            // Disjoint highlights or clipped regions are ambiguous.
            if (votes < 3) return Rect.Empty;
            if (left <= 0 || right >= width - 1 || votes < (right - left + 1) * .80) return null;
            return new Rect(originX + left, line.Top, right - left + 1, line.Height);
        }

        static Rect? VisibleLine(Rect box, IntPtr window, Rectangle screen)
        {
            if (box.IsEmpty || box.Height < 6 || box.Height > 250 || box.Width < 1) return null;
            int margin = Math.Max(320, (int)(box.Height * 14));
            int left = Math.Max(screen.Left, (int)box.Left - margin);
            int right = Math.Min(screen.Right, (int)Math.Ceiling(box.Right) + margin);
            int top = (int)box.Top, height = (int)box.Height;
            if (left >= right || top < screen.Top || top + height > screen.Bottom ||
                Native.GetForegroundWindow() != window) return null;
            using (var band = new Bitmap(right - left, height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(band))
                    g.CopyFromScreen(left, top, 0, 0, band.Size);
                var scan = Scan(band, left, box);
                if (!scan.HasValue || scan.Value.IsEmpty) return scan;
                var visible = scan.Value;
                int y = top + height / 2;
                foreach (var x in new[] { visible.Left, visible.Right - 1 })
                    if (Native.GetAncestor(Native.WindowFromPoint(new Point((int)x, y)), 2) != window)
                        return null;
                return visible;
            }
        }

        static bool Snap(TextPattern pattern, TextPatternRange target, Endpoint side, Rect box)
        {
            double x = side == Endpoint.Start ? box.Left : box.Right;
            double y = box.Top + box.Height / 2;
            var glyph = pattern.RangeFromPoint(new WPoint(x, y));
            if (glyph == null) return false;
            glyph.ExpandToEnclosingUnit(TextUnit.Character);
            var bounds = glyph.GetBoundingRectangles();
            if (bounds.Length != 1 || bounds[0].IsEmpty || bounds[0].Width <= 0) return false;
            var rect = bounds[0];
            if (y < rect.Top || y > rect.Bottom || x < rect.Left - 3 || x > rect.Right + 3) return false;
            target.MoveEndpointByRange(side, glyph, x - rect.Left < rect.Right - x ? Endpoint.Start : Endpoint.End);
            return true;
        }

        internal static TextPatternRange Align(TextPattern pattern, TextPatternRange original, Rect first, Rect last)
        {
            if (first.IsEmpty || last.IsEmpty) return null;
            var corrected = original.Clone();
            if (!Snap(pattern, corrected, Endpoint.Start, first) || !Snap(pattern, corrected, Endpoint.End, last) ||
                corrected.CompareEndpoints(Endpoint.Start, corrected, Endpoint.End) >= 0) return null;
            var result = Lines(corrected.GetBoundingRectangles());
            if (result.Length == 0 || Math.Abs(result[0].Left - first.Left) > first.Height * .65 ||
                Math.Abs(result[result.Length-1].Right - last.Right) > last.Height * .65) return null;
            return corrected;
        }

        static Rectangle ScreenBounds(IntPtr window)
        {
            var bounds = AutomationElement.FromHandle(window).Current.BoundingRectangle;
            if (bounds.IsEmpty) return Rectangle.Empty;
            return Rectangle.Intersect(System.Windows.Forms.SystemInformation.VirtualScreen,
                new Rectangle((int)bounds.X, (int)bounds.Y, (int)bounds.Width, (int)bounds.Height));
        }

        // Native copy needs a hit test, not character offsets. Links in PDFs
        // can make the two disagree even when the highlight is unambiguous.
        public static Rect[] HighlightBoxes(Rect[] boxes, IntPtr window)
        {
            var screen = ScreenBounds(window);
            if (screen.IsEmpty || boxes == null) return null;
            return HighlightBoxes(boxes, box => VisibleLine(box, window, screen));
        }

        internal static Rect[] HighlightBoxes(Rect[] boxes, Func<Rect, Rect?> scan)
        {
            var rows = Lines(boxes);
            Rect first, last;
            if (!SelectedLines(rows, scan, out first, out last)) return null;
            var visible = new List<Rect> { first };
            if (first != last)
            {
                foreach (var row in rows)
                    if (row.Top > first.Top && row.Top < last.Top) visible.Add(row);
                visible.Add(last);
            }
            return visible.ToArray();
        }

        public static TextPatternRange Adjust(TextPattern pattern, TextPatternRange original,
            ref Rect[] boxes, IntPtr window)
        {
            if (boxes == null || boxes.Length == 0) return null;
            var screen = ScreenBounds(window);
            if (screen.IsEmpty) return null;
            return Adjust(pattern, original, ref boxes, box => VisibleLine(box, window, screen));
        }

        internal static bool SelectedLines(Rect[] rows, Func<Rect, Rect?> scan, out Rect first, out Rect last)
        {
            first = last = Rect.Empty;
            int start = 0, end = rows.Length - 1;
            // Offsets introduced by links can spill beyond a paragraph. Look
            // inward over unpainted lines only, never cross an occluded line.
            for (; start <= end && start < 5; start++)
            {
                var hit = scan(rows[start]);
                if (!hit.HasValue) return false;
                if (!hit.Value.IsEmpty) { first = hit.Value; break; }
            }
            if (first.IsEmpty) return false;
            for (; end > start && end >= rows.Length - 5; end--)
            {
                var hit = scan(rows[end]);
                if (!hit.HasValue) return false;
                if (!hit.Value.IsEmpty) { last = hit.Value; break; }
            }
            if (start == end) last = first;
            return !last.IsEmpty;
        }

        internal static TextPatternRange Adjust(TextPattern pattern, TextPatternRange original,
            ref Rect[] boxes, Func<Rect, Rect?> scan)
        {
            var rows = Lines(boxes);
            Rect first, last;
            if (!SelectedLines(rows, scan, out first, out last)) return null;
            if (rows.Length == 1 &&
                Math.Abs(first.Width - rows[0].Width) > Math.Max(first.Height * 2, rows[0].Width * .5))
                return null;
            var corrected = Align(pattern, original, first, last);
            if (corrected == null) return null;
            boxes = Lines(corrected.GetBoundingRectangles());
            if (boxes.Length == 0) return null;
            boxes[0] = first;
            boxes[boxes.Length - 1] = last;
            return corrected;
        }

        static bool Overlaid(Rect link, Rect[] boxes)
        {
            if (link.IsEmpty || link.Width < 1 || link.Height < 1) return false;
            foreach (var box in boxes)
            {
                if (box.Width <= link.Width + 2) continue;
                var overlap = Rect.Intersect(box, link);
                if (!overlap.IsEmpty && overlap.Width > link.Width * .75 && overlap.Height > link.Height * .75)
                    return true;
            }
            return false;
        }

        // Read only after a confirmed click. Exclude link annotations that repeat
        // text already present at the same position, preserving normal links.
        internal static string ReadText(TextPattern pattern, TextPatternRange range)
        {
            int limit = Source.Limit + 1;
            var raw = range.GetText(limit);
            if (raw.Length >= limit) return raw;
            var boxes = range.GetBoundingRectangles();
            if (boxes.Length < 2) return raw;
            var page = range.GetEnclosingElement();
            if (page == null || page.Current.ControlType != ControlType.Group) return raw;
            var links = page.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink));
            var remaining = range.Clone();
            var text = new StringBuilder();
            foreach (AutomationElement node in links)
            {
                if (!Overlaid(node.Current.BoundingRectangle, boxes)) continue;
                var link = pattern.RangeFromChild(node);
                if (link == null || link.CompareEndpoints(Endpoint.Start, remaining, Endpoint.Start) < 0 ||
                    link.CompareEndpoints(Endpoint.End, remaining, Endpoint.End) > 0) continue;
                var before = remaining.Clone();
                before.MoveEndpointByRange(Endpoint.End, link, Endpoint.Start);
                string part = before.GetText(limit);
                string label = link.GetText(limit);
                if (String.IsNullOrWhiteSpace(label)) continue;
                string preceding = text.ToString() + part;
                if (!preceding.Substring(preceding.LastIndexOf('\n') + 1).Contains(label)) continue;
                text.Append(part);
                remaining.MoveEndpointByRange(Endpoint.Start, link, Endpoint.End);
            }
            return text.Length == 0 ? raw : text.Append(remaining.GetText(limit)).ToString();
        }
    }
}
