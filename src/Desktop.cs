using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Threading;
using Rect = System.Windows.Rect;
using Point = System.Drawing.Point;
using WPoint = System.Windows.Point;

namespace QingYi
{
    internal static class Native
    {
        public delegate IntPtr Hook(int code, IntPtr msg, IntPtr data);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window, int flags);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int type, Hook proc, IntPtr module, int thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr msg, IntPtr data);
        [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string module);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(Point point, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int kind, out uint x, out uint y);
        [DllImport("dwmapi.dll")] public static extern int DwmFlush();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int x, int y, uint data, UIntPtr extra);
        public static readonly int Self = System.Diagnostics.Process.GetCurrentProcess().Id;

        public static int Pid(IntPtr window)
        {
            int pid;
            GetWindowThreadProcessId(window, out pid);
            return pid;
        }

        public static double Scale(Point pt)
        {
            uint x, y;
            return GetDpiForMonitor(MonitorFromPoint(pt, 2), 0, out x, out y) == 0 ? x / 96.0 : 1;
        }
    }

    // Selection geometry stays local. Only a later click inside it can request the text.
    internal sealed class Mark
    {
        public readonly IntPtr Window;
        public readonly Point Start, End;
        readonly uint released;
        public volatile bool EdgePdf;
        public Rect[] Boxes;
        public Mark(IntPtr window, Point start, Point end, uint released = 0)
        {
            Window = window; Start = start; End = end;
            this.released = released;
        }

        public bool Contains(IntPtr foreground, Point point)
        {
            if (foreground != Window || Boxes == null) return false;
            foreach (var box in Boxes)
                if (box.Contains(point.X, point.Y)) return true;
            return false;
        }

        public bool AtEnd(Point point)
        {
            return Math.Abs(point.X - End.X) <= 5 && Math.Abs(point.Y - End.Y) <= 5;
        }

        public bool OverDocument(Point point)
        {
            var hit = Native.GetAncestor(Native.WindowFromPoint(point), 2);
            if (hit == Window) return true;
            // Edge places its PDF mini toolbar's transparent border directly
            // over the release point. Never admit unrelated windows or apps.
            return AtEnd(point) && OwnsPopup(hit);
        }

        public bool OwnsPopup(IntPtr hit)
        {
            return hit != IntPtr.Zero && hit != Window && Native.GetAncestor(hit, 3) == Window &&
                Native.Pid(hit) == Native.Pid(Window);
        }

        public Point InsideEnd(int offset)
        {
            double scale = Native.Scale(End);
            int delta = (int)Math.Ceiling(offset * scale);
            bool forward = Math.Abs(End.Y - Start.Y) > 10 * scale ? End.Y > Start.Y : End.X >= Start.X;
            return new Point(End.X + (forward ? -delta : delta), End.Y);
        }

        // Reserve a plausible click while the accessibility provider is still
        // loading. This alone never authorizes copying or a network request.
        public bool Candidate(IntPtr foreground, Point point, uint now)
        {
            if (foreground != Window) return false;
            if (Contains(foreground, point)) return true;
            if (Boxes != null && !EdgePdf) return false;
            if (unchecked(now - released) > 20000) return false;
            int pad = (int)Math.Ceiling(16 * Native.Scale(point));
            if (point.Y < Math.Min(Start.Y, End.Y) - pad || point.Y > Math.Max(Start.Y, End.Y) + pad)
                return false;
            if (Math.Abs(Start.Y - End.Y) >= pad) return true;
            int width = Start == End ? pad * 6 : pad;
            return point.X >= Math.Min(Start.X, End.X) - width && point.X <= Math.Max(Start.X, End.X) + width;
        }
    }

    // Do not wait for accessibility providers or network operations in the hook.
    internal sealed class Desktop : IDisposable
    {
        readonly HwndSource window;
        readonly Native.Hook callback;
        readonly IntPtr hook;
        readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        Point lastDown, start;
        uint lastTime;
        bool doubleClick, tracking;
        Mark marked, rightDown;
        public bool RightClickEnabled;
        public readonly string SelectKey, ShotKey;
        public bool MouseAvailable { get { return hook != IntPtr.Zero; } }
        public IntPtr ClipboardWindow { get { return window.Handle; } }
        public event Action<Point> Pressed;
        public event Action<Point, Mark> Confirmed;
        public Mark CurrentMark { get { return marked; } }
        public event Action Grab, Capture;

        public Desktop()
        {
            window = new HwndSource(new HwndSourceParameters("QingYi.Messages") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
            window.AddHook(Messages);
            SelectKey = Register(1, "TQY");
            ShotKey = Register(2, "SXR");
            callback = Mouse;
            hook = Native.SetWindowsHookEx(14, callback, Native.GetModuleHandle(null), 0);
        }

        string Register(int id, string choices)
        {
            foreach (char key in choices)
                if (Native.RegisterHotKey(window.Handle, id, 0x4003, key)) return key.ToString();
            return "";
        }

        IntPtr Messages(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == 0x312)
            {
                handled = true;
                var handler = w.ToInt32() == 1 ? Grab : Capture;
                if (handler != null) dispatcher.BeginInvoke(handler);
            }
            return IntPtr.Zero;
        }

        async void Measure(Mark item)
        {
            if (item != marked) return;
            var area = await Selection.Fetch(item.Start, item.End, item.Window, false, true, item);
            if (marked != item) return;
            if (area == null)
            {
                await Task.Delay(125);
                if (marked != item) return;
                area = await Selection.Fetch(item.Start, item.End, item.Window, false, true, item);
            }
            // Edge can expose an empty selection even after the PDF is painted.
            // Retain this gesture for one local check on the next right-click.
            if (marked == item && area != null) item.Boxes = area.Boxes;
        }

        static bool Modified()
        {
            return Native.GetAsyncKeyState(0x10) < 0 || Native.GetAsyncKeyState(0x11) < 0 ||
                Native.GetAsyncKeyState(0x12) < 0 || Native.GetAsyncKeyState(0x01) < 0;
        }

        public void ResetMark() { marked = null; tracking = false; }

        public void RestoreMenu(IntPtr owner, Point click)
        {
            // A provisional click missed. Only pass it back at its original
            // location, never into a different window or a new gesture.
            Point cursor;
            if (marked != null || tracking || rightDown != null || Modified() ||
                Native.GetAsyncKeyState(2) < 0 || !Native.GetCursorPos(out cursor) ||
                Math.Abs(cursor.X - click.X) > 4 || Math.Abs(cursor.Y - click.Y) > 4 ||
                Native.GetForegroundWindow() != owner ||
                Native.GetAncestor(Native.WindowFromPoint(cursor), 2) != owner) return;
            Native.mouse_event(8, 0, 0, 0, UIntPtr.Zero);
            Native.mouse_event(16, 0, 0, 0, UIntPtr.Zero);
        }

        IntPtr Mouse(int code, IntPtr msg, IntPtr data)
        {
            int kind = msg.ToInt32();
            if (code >= 0 && (kind == 0x20A || kind == 0x20E)) marked = null;
            if (code >= 0 && (kind == 0x201 || kind == 0x202 || kind == 0x204 || kind == 0x205 || kind == 0x207))
            {
                var pt = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
                uint time = unchecked((uint)Marshal.ReadInt32(data, 16));
                bool modified = (kind == 0x204 || kind == 0x205) && Modified();
                if (ProcessButton(kind, pt, time, modified)) return new IntPtr(1);
            }
            return Native.CallNextHookEx(hook, code, msg, data);
        }

        internal bool ProcessButton(int kind, Point pt, uint now, bool modified)
        {
            if (kind == 0x205)
            {
                var click = rightDown;
                rightDown = null;
                if (click != null)
                {
                    if (RightClickEnabled && click.Candidate(Native.GetForegroundWindow(), pt, now) && !modified)
                        dispatcher.BeginInvoke(new Action(() => { if (Confirmed != null) Confirmed(pt, click); }));
                    return true;
                }
            }
            else if (kind == 0x202)
            {
                Point from = start;
                bool gesture = tracking && (doubleClick || Math.Abs(pt.X-from.X) >= 4 || Math.Abs(pt.Y-from.Y) >= 4);
                tracking = false;
                if (gesture && RightClickEnabled)
                {
                    var owner = Native.GetForegroundWindow();
                    if (owner != IntPtr.Zero && Native.Pid(owner) != Native.Self &&
                        Native.GetAncestor(Native.WindowFromPoint(from), 2) == owner)
                    {
                        var item = marked = new Mark(owner, from, pt, now);
                        dispatcher.BeginInvoke(new Action(() => Measure(item)));
                    }
                }
            }
            else
            {
                var previous = marked;
                marked = null;
                tracking = kind == 0x201;
                if (tracking)
                {
                    doubleClick = unchecked(now - lastTime) <= Native.GetDoubleClickTime()
                        && Math.Abs(pt.X-lastDown.X) <= 5 && Math.Abs(pt.Y-lastDown.Y) <= 5;
                    lastTime = now;
                    start = lastDown = pt;
                }
                dispatcher.BeginInvoke(new Action(() => { if (Pressed != null) Pressed(pt); }));
                if (kind == 0x204 && RightClickEnabled && previous != null && !modified &&
                    previous.Window == Native.GetForegroundWindow() &&
                    previous.OverDocument(pt))
                {
                    if (previous.Candidate(previous.Window, pt, now))
                    {
                        rightDown = previous;
                        return true;
                    }
                }
            }
            return false;
        }

        public void Dispose()
        {
            if (MouseAvailable) Native.UnhookWindowsHookEx(hook);
            Native.UnregisterHotKey(window.Handle, 1);
            Native.UnregisterHotKey(window.Handle, 2);
            window.Dispose();
        }
    }

    internal static class Selection
    {
        internal sealed class Result
        {
            public string Text;
            public Rect[] Boxes;
        }
        static readonly SemaphoreSlim Slots = new SemaphoreSlim(2);
        public static async Task<bool> Confirm(Mark gesture, Point click, Func<bool> current)
        {
            if (gesture == null) return false;
            var window = gesture.Window;
            // A new right-click may arrive before the left-up paint, or while
            // Measure is still waiting for Edge. Never block the mouse hook.
            for (int attempt = 0; attempt < 2; ++attempt)
            {
                if (!current() || Native.GetForegroundWindow() != window || !gesture.OverDocument(click)) return false;
                var area = await Fetch(click, click, window, false, true, gesture, true);
                if (area != null && Array.Exists(area.Boxes, box => box.Contains(click.X, click.Y)))
                    return true;
                if (attempt == 0) await Task.Delay(75);
            }
            return false;
        }

        // UIA is an out-of-process call. Cap the work even if a document provider hangs.
        public static async Task<Result> Fetch(Point start, Point end, IntPtr window, bool manual,
            bool geometryOnly = false, Mark gesture = null, bool checkingClick = false)
        {
            if (!Slots.Wait(0)) return null;
            var read = Task.Run(() => {
                try { return Inspect(start, end, window, manual, geometryOnly, gesture, checkingClick); }
                catch (Exception) { return null; } // the originating document may have closed
                finally { Slots.Release(); }
            });
            return await Task.WhenAny(read, Task.Delay(manual ? 2000 : 1100)) == read ? await read : null;
        }

        static Result Inspect(Point start, Point end, IntPtr window, bool manual, bool geometryOnly, Mark gesture, bool checkingClick)
        {
            int pid = Native.Pid(window);
            if (pid == 0 || pid == Native.Self || Native.GetForegroundWindow() != window) return null;
            var focus = AutomationElement.FocusedElement;
            if (focus != null && focus.Current.IsPassword) return null;
            if (focus != null && focus.Current.ProcessId != pid) focus = null;
            if (geometryOnly && gesture != null && gesture.Window == window)
            {
                // Some Edge PDF tabs expose neither a document nor ranges
                // to UI Automation. Their window title still identifies the PDF.
                if (!gesture.EdgePdf && PdfSelection.HasPdfTitle(window, pid)) gesture.EdgePdf = true;
                if (checkingClick && gesture.EdgePdf && PdfSelection.ConfirmedHighlight(gesture, end))
                    return new Result { Boxes = new[] { new Rect(end.X, end.Y, 1, 1) } };
            }
            var sources = new List<AutomationElement>();
            if (manual && focus != null) sources.Add(focus);
            if (Native.GetAncestor(Native.WindowFromPoint(start), 2) == window)
                sources.Add(AutomationElement.FromPoint(new WPoint(start.X, start.Y)));
            if (end != start && Native.GetAncestor(Native.WindowFromPoint(end), 2) == window)
                sources.Add(AutomationElement.FromPoint(new WPoint(end.X, end.Y)));
            if (!manual && focus != null) sources.Add(focus);
            var visited = new HashSet<AutomationElement>();
            // Only the ends of a drag tolerate imprecision. A right-click
            // still has to be within the current selection.
            double pad = !checkingClick && geometryOnly && gesture != null && start == gesture.Start && end == gesture.End
                ? 14 * Native.Scale(end) : 0;
            foreach (var source in sources)
            {
                var node = source;
                for (int depth = 0; node != null && depth < 9 && visited.Add(node); depth++)
                {
                    if (Native.GetForegroundWindow() != window || node.Current.IsPassword) return null;
                    if (node.Current.ProcessId != pid && node.Current.ProcessId != source.Current.ProcessId) break;
                    if (node.Current.ProcessId == Native.Self || node.Current.ControlType == ControlType.Window) break;
                    if (checkingClick && gesture != null && !gesture.EdgePdf && gesture.Window == window &&
                        node.Current.ControlType == ControlType.Document && PdfSelection.IsEdgePdf(node, window) &&
                        PdfSelection.ConfirmedHighlight(gesture, end))
                        return new Result { Boxes = new[] { new Rect(end.X, end.Y, 1, 1) } };
                    var text = ReadRange(node, start, end, pad, manual, geometryOnly, window, gesture);
                    if (text != null) return text;
                    node = TreeWalker.ControlViewWalker.GetParent(node);
                }
            }
            return null;
        }

        internal static Result ReadRange(AutomationElement node, Point start, Point end, double pad, bool manual,
            bool geometryOnly = false, IntPtr window = default(IntPtr), Mark gesture = null)
        {
            object value;
            if (node.Current.IsPassword || !node.TryGetCurrentPattern(TextPattern.Pattern, out value)) return null;
            var pattern = (TextPattern)value;
            if (pattern.SupportedTextSelection == SupportedTextSelection.None) return null;
            bool pdf = window != IntPtr.Zero && node.Current.FrameworkId == "Chrome" && PdfSelection.IsEdgePdf(node, window);
            if (pdf && gesture != null && gesture.Window == window) gesture.EdgePdf = true;
            var range = pdf && gesture != null && gesture.Window == window
                ? PdfSelection.FromDrag(pattern, gesture) : null;
            if (range == null)
            {
                var ranges = pattern.GetSelection();
                if (ranges == null || ranges.Length != 1) return null;
                range = ranges[0];
                if (range.CompareEndpoints(System.Windows.Automation.Text.TextPatternRangeEndpoint.Start, range,
                    System.Windows.Automation.Text.TextPatternRangeEndpoint.End) == 0) return null;
            }
            // A stale selection elsewhere in the foreground app must never be submitted.
            Rect[] boxes = null;
            if (pdf)
            {
                boxes = range.GetBoundingRectangles();
                if (geometryOnly)
                {
                    boxes = PdfSelection.HighlightBoxes(boxes, window);
                    if (boxes == null) return null;
                }
                else
                {
                    range = PdfSelection.Adjust(pattern, range, ref boxes, window);
                    if (range == null) return null;
                }
            }
            if (manual) return new Result { Text = pdf ? PdfSelection.ReadText(pattern, range) : range.GetText(Source.Limit + 1) };
            if (boxes == null) boxes = range.GetBoundingRectangles();
            foreach (var box in boxes)
            {
                if (box.IsEmpty || box.Width <= 0 || box.Height <= 0) continue;
                var area = box;
                area.Inflate(pad, pad);
                if (area.Contains(start.X, start.Y) || area.Contains(end.X, end.Y))
                    return new Result { Boxes = boxes, Text = geometryOnly ? null :
                        pdf ? PdfSelection.ReadText(pattern, range) : range.GetText(Source.Limit + 1) };
            }
            return null;
        }
    }
}
