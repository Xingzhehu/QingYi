using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;

[assembly: AssemblyTitle("轻译")]
[assembly: AssemblyProduct("轻译 · Gemini 桌面翻译")]
[assembly: AssemblyDescription("取词翻译和截图翻译")]
[assembly: AssemblyVersion("1.1.6.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace QingYi
{
    internal static class Program
    {
        [STAThread]
        public static int Main()
        {
            bool first;
            using (var single = new Mutex(true, @"Local\QingYi.Desktop.v1", out first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\QingYi.Show.v1"))
            {
                if (!first) { show.Set(); return 0; }
                try
                {
                    ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
                    ServicePointManager.Expect100Continue = false;
                    Forms.Application.EnableVisualStyles();
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources = (ResourceDictionary)View.Read("Theme");
                    using (var host = new Host(app, Settings.PrepareProfile(), new HttpClientHandler { AllowAutoRedirect = false }))
                    {
                        var wait = ThreadPool.RegisterWaitForSingleObject(show, (state, timedOut) => {
                            app.Dispatcher.BeginInvoke(new Action(host.Configure));
                        }, null, Timeout.Infinite, false);
                        try { host.Start(); return app.Run(); }
                        finally { wait.Unregister(null); }
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show("无法启动轻译，请重新打开程序。\n" + ex.GetBaseException().Message, "轻译",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    return 1;
                }
                finally { single.ReleaseMutex(); }
            }
        }
    }

    internal sealed class Host : IDisposable
    {
        readonly Application app;
        readonly Desktop desktop = new Desktop();
        readonly Gemini gemini;
        readonly string path;
        readonly Preferences prefs;
        readonly Card card = new Card();
        readonly Forms.NotifyIcon tray;
        readonly Forms.ContextMenuStrip menu;
        readonly Forms.ToolStripMenuItem toggle, shoot;
        readonly Icon icon;
        Settings settings;
        Source last;
        Point anchor;
        CancellationTokenSource active;
        bool capturing, disposed;
        int generation;
        string warning;

        bool Ready { get { return settings.Key.Length > 0; } }

        public Host(Application app, string path, HttpMessageHandler handler)
        {
            this.app = app;
            this.path = path;
            gemini = new Gemini(handler, new UsageBook(Path.Combine(Path.GetDirectoryName(path), "usage.json")));
            try { settings = Settings.Load(path); }
            catch { settings = new Settings(); warning = "无法读取本机配置，请重新填写密钥并保存。"; }
            prefs = new Preferences(gemini, desktop.SelectKey, desktop.ShotKey);
            prefs.Saved += Save;
            prefs.ModelSelected += ChooseModel;
            prefs.Cleared += Clear;
            prefs.Dismissed += delegate {
                if (!Ready) Balloon("尚未配置密钥，点击托盘图标可继续设置。");
            };
            card.CloseRequested += CloseCard;
            card.Options += Configure;
            card.Retry += delegate { if (last != null) Translate(last, anchor); };
            card.Paste += Paste;
            desktop.Capture += Screenshot;
            desktop.Grab += delegate {
                Point pt = Forms.Cursor.Position;
                HandleSelection(pt, Native.GetForegroundWindow(), true, desktop.CurrentMark);
            };
            desktop.Pressed += Pressed;
            desktop.Confirmed += delegate(Point point, Mark selection) {
                if (desktop.RightClickEnabled && Ready) HandleSelection(point, selection.Window, false, selection);
            };

            icon = Icon.ExtractAssociatedIcon(Forms.Application.ExecutablePath);
            menu = new Forms.ContextMenuStrip { ShowImageMargin = true, Font = new Font("Microsoft YaHei UI", 9.5f) };
            toggle = new Forms.ToolStripMenuItem("划词后右键翻译", null, delegate { Toggle(); });
            shoot = new Forms.ToolStripMenuItem("截图翻译", null, delegate { Screenshot(); });
            if (desktop.ShotKey.Length != 0) shoot.ShortcutKeyDisplayString = "Ctrl+Alt+" + desktop.ShotKey;
            menu.Items.Add(toggle);
            menu.Items.Add(shoot);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("用量与费用", null, delegate { if (!capturing) { Configure(); prefs.ShowUsage(); } });
            menu.Items.Add("轻译设置", null, delegate { Configure(); });
            menu.Items.Add("退出轻译", null, delegate { app.Shutdown(); });
            tray = new Forms.NotifyIcon { Icon = icon, ContextMenuStrip = menu, Text = "轻译" };
            tray.MouseClick += (sender, args) => { if (args.Button == Forms.MouseButtons.Left) Configure(); };
            tray.BalloonTipClicked += delegate { Configure(); };
            app.DispatcherUnhandledException += Unexpected;
        }

        void Unexpected(object sender, DispatcherUnhandledExceptionEventArgs args)
        {
            if (disposed || app.Dispatcher.HasShutdownStarted) return;
            args.Handled = true;
            CloseCard();
            Balloon("这次操作未能完成，请重试或重新启动轻译。");
        }

        public void Start()
        {
            RefreshTray();
            tray.Visible = true;
            if (!Ready || warning != null || !desktop.MouseAvailable || desktop.ShotKey == "" || desktop.SelectKey == "") Configure();
            else Balloon(HelpText());
        }

        void RefreshTray()
        {
            toggle.Checked = Ready && settings.RightClick && desktop.MouseAvailable;
            desktop.ResetMark();
            desktop.RightClickEnabled = toggle.Checked;
            toggle.Enabled = Ready && desktop.MouseAvailable;
            tray.Text = !Ready ? "轻译 · 等待配置" : toggle.Checked ? "轻译 · 划词后右键翻译" : "轻译 · 仅快捷键";
        }

        string HelpText()
        {
            string first = toggle.Checked ? "选中文字后，在选区内点右键翻译。" : "右键翻译已关闭。";
            return first + (desktop.ShotKey != "" ? "按 Ctrl + Alt + " + desktop.ShotKey + " 截图翻译。" : "右键托盘图标可截图翻译。");
        }

        void Balloon(string message)
        {
            if (!disposed && tray.Visible) tray.ShowBalloonTip(3000, "轻译", message, Forms.ToolTipIcon.None);
        }

        public void Configure()
        {
            if (capturing || disposed) return;
            CloseCard();
            string notice = warning;
            if (!desktop.MouseAvailable) notice = "未能启动鼠标检测，可使用取词及截图快捷键。";
            prefs.Open(settings, notice);
            prefs.ShowSettings();
            if (!Ready && File.Exists(path)) prefs.Stored(true);
            warning = null;
        }

        void ChooseModel(string id)
        {
            if (!Ready || settings.Model == id) return;
            // Only commit the chosen preset. Keep unsaved edits and in-flight requests separate.
            var updated = new Settings { Key = settings.Key, Model = id,
                Language = settings.Language, RightClick = settings.RightClick };
            settings = updated;
            try { updated.Save(path); }
            catch
            {
                app.Dispatcher.BeginInvoke(new Action(() => {
                    if (settings == updated)
                        prefs.Report("本次已切换模型，但未保存。请点「保存并在后台运行」重试。", true);
                }));
            }
        }

        void Save(Settings value)
        {
            value.Save(path);
            settings = value;
            prefs.Hide();
            CloseCard();
            RefreshTray();
            Balloon(HelpText());
        }

        void Clear()
        {
            File.Delete(path);
            settings = new Settings();
            RefreshTray();
            CloseCard();
            prefs.Fill(settings);
            prefs.Report("已清除本机密钥和设置，翻译已暂停。", false);
        }

        void Toggle()
        {
            settings.RightClick = !settings.RightClick;
            try { settings.Save(path); }
            catch { settings.RightClick = !settings.RightClick; Balloon("无法保存设置，请检查本机文件夹权限。"); }
            prefs.SetRightClick(settings.RightClick);
            RefreshTray();
            CloseCard();
        }

        void Pressed(Point pt)
        {
            generation++;
            if (!capturing && card.Window.IsVisible && !card.Pinned && !card.Contains(pt) && !menu.Visible) CloseCard();
        }

        async void HandleSelection(Point end, IntPtr window, bool manual, Mark gesture)
        {
            if (capturing || disposed) return;
            if (!Ready) { if (manual) Configure(); return; }
            if (window == IntPtr.Zero || Native.Pid(window) == Native.Self) return;
            if (window != Native.GetForegroundWindow()) return;
            desktop.ResetMark();
            int id = ++generation;
            // Right-click reads only coordinates through UI Automation. The
            // application that owns the selection supplies the actual text.
            string text;
            if (manual)
            {
                var selection = await Selection.Fetch(end, end, window, true, false, gesture);
                text = selection == null ? null : selection.Text;
            }
            else
            {
                bool hit = await Selection.Confirm(gesture, end, () => !disposed && id == generation);
                if (disposed || id != generation || window != Native.GetForegroundWindow()) return;
                if (!hit)
                {
                    desktop.RestoreMenu(window, end);
                    return;
                }
                try
                {
                    text = await SelectionCopy.Read(desktop.ClipboardWindow, window,
                        () => !disposed && id == Volatile.Read(ref generation));
                }
                catch (Exception ex)
                {
                    if (!disposed && id == generation && window == Native.GetForegroundWindow())
                        ShowHint(end, ex is Notice ? ex.Message : "无法复制选中文字，请重试或使用截图翻译。", false);
                    return;
                }
            }
            if (disposed || id != generation || window != Native.GetForegroundWindow()) return;
            if (!String.IsNullOrWhiteSpace(text))
            {
                if (text.Length > Source.Limit) ShowHint(end, "选区超过 16,000 个字符，请分段翻译。", false);
                else Translate(new Source(text), end);
            }
            else if (manual)
                ShowHint(end, "读不到选区。请先复制文字，再点「翻译剪贴板」，或使用截图翻译。", true);
        }

        void ShowHint(Point pt, string message, bool paste)
        {
            Cancel();
            last = null;
            anchor = pt;
            card.Begin(null, pt, settings.Language);
            card.Finish(message, true, paste, false);
        }

        void Paste()
        {
            try
            {
                var text = Clipboard.GetText();
                if (String.IsNullOrWhiteSpace(text)) ShowHint(anchor, "剪贴板里还没有文字。", true);
                else Translate(new Source(text), anchor);
            }
            catch { ShowHint(anchor, "暂时读不到剪贴板，请重试。", true); }
        }

        async void Screenshot()
        {
            if (capturing || disposed) return;
            if (!Ready) { Configure(); return; }
            capturing = true;
            bool restore = prefs.Window.IsVisible;
            CloseCard();
            if (restore) prefs.Window.Hide();
            try
            {
                await Task.Delay(125);
                if (disposed) return;
                Native.DwmFlush();
                var bounds = Forms.SystemInformation.VirtualScreen;
                using (var screen = Snip.Freeze(bounds))
                using (var overlay = new Snip(screen, bounds))
                {
                    if (overlay.ShowDialog() != Forms.DialogResult.OK) return;
                    var area = overlay.SelectionBox;
                    var pt = overlay.ScreenPoint;
                    var png = await Task.Run(() => Snip.Encode(screen, area));
                    if (!disposed) Translate(new Source(png), pt);
                }
            }
            catch { if (!disposed) Balloon("无法截取当前屏幕，请返回桌面重试。"); }
            finally
            {
                capturing = false;
                if (restore && !disposed) prefs.Window.Show();
            }
        }

        async void Translate(Source src, Point pt)
        {
            Cancel();
            last = src;
            anchor = pt;
            var selected = settings;
            card.Begin(src, pt, selected.Language, selected.Model);
            var request = active = new CancellationTokenSource();
            try
            {
                var value = await gemini.Translate(selected, src, request.Token);
                if (active == request) card.Finish(value, false, false);
            }
            catch (Exception e)
            {
                if (active == request) card.Finish(Notice.Describe(e), true, false);
            }
            finally
            {
                if (active == request) active = null;
                request.Dispose();
            }
        }

        void Cancel()
        {
            generation++;
            var previous = active;
            active = null;
            if (previous != null) previous.Cancel();
        }

        void CloseCard()
        {
            Cancel();
            last = null;
            card.Dismiss();
        }

        public void Dispose()
        {
            disposed = true;
            Cancel();
            app.DispatcherUnhandledException -= Unexpected;
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
            icon.Dispose();
            desktop.Dispose();
            gemini.Dispose();
        }
    }
}
