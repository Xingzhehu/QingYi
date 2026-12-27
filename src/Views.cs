using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Forms = System.Windows.Forms;
using DPoint = System.Drawing.Point;

namespace QingYi
{
    internal class View
    {
        public readonly Window Window;
        public T Find<T>(string id) where T : class { return (T)Window.FindName(id); }
        public Button Button(string name) { return Find<Button>(name); }
        public static Brush ColorOf(string value) { return (Brush)new BrushConverter().ConvertFromString(value); }
        public static object Read(string name)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name + ".xaml"))
                return XamlReader.Load(stream);
        }

        protected View(string name, string header)
        {
            Window = (Window)Read(name);
            Find<Grid>(header).MouseLeftButtonDown += delegate {
                if (Mouse.LeftButton == MouseButtonState.Pressed)
                    try { Window.DragMove(); } catch (InvalidOperationException) { }
            };
        }

        public bool Contains(DPoint pt)
        {
            if (!Window.IsVisible) return false;
            var p = Window.PointFromScreen(new Point(pt.X, pt.Y));
            return p.X >= 15 && p.Y >= 13 && p.X <= Window.ActualWidth - 15 && p.Y <= Window.ActualHeight - 19;
        }
    }

    internal sealed partial class Preferences : View
    {
        readonly PasswordBox key;
        readonly ComboBox model, language;
        readonly CheckBox rightClick;
        readonly TextBlock status;
        readonly Gemini client;
        CancellationTokenSource testing;
        bool filling;
        public event Action<string> ModelSelected;
        public event Action<Settings> Saved;
        public event Action Cleared;
        public event Action Dismissed;

        public Preferences(Gemini client, string selectKey, string shotKey) : base("Settings", "Header")
        {
            this.client = client;
            key = Find<PasswordBox>("Key");
            model = Find<ComboBox>("Model");
            language = Find<ComboBox>("Language");
            rightClick = Find<CheckBox>("RightClick");
            status = Find<TextBlock>("Status");
            SetupUsage();
            Window.SizeChanged += delegate {
                if (!Window.IsVisible) return;
                var screen = Forms.Screen.FromHandle(new WindowInteropHelper(Window).Handle);
                var area = screen.WorkingArea;
                var origin = Window.PointToScreen(new Point(0,0));
                double scale = Native.Scale(new DPoint(area.Left,area.Top));
                int y = Math.Max(area.Top, Math.Min((int)origin.Y, area.Bottom-(int)Math.Ceiling(Window.ActualHeight*scale)));
                if (Math.Abs(y-origin.Y) > 1)
                    Native.SetWindowPos(new WindowInteropHelper(Window).Handle, IntPtr.Zero, (int)origin.X, y, 0, 0, 0x0015);
            };
            language.ItemsSource = Settings.Languages;
            Keys("SelectKeys", selectKey);
            Keys("ShotKeys", shotKey);
            DrawWaves(Find<Canvas>("Waves"));
            key.PasswordChanged += delegate {
                Find<TextBlock>("Hint").Visibility = key.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                ResetTest();
            };
            model.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(delegate {
                ResetTest();
                Window.Dispatcher.BeginInvoke(new Action(RefreshPrice));
            }));
            model.SelectionChanged += delegate {
                var selected = model.SelectedItem as Rate;
                if (!filling && selected != null && ModelSelected != null) ModelSelected(selected.Id);
            };
            language.SelectionChanged += delegate { ResetTest(); };
            Button("Close").Click += delegate { Dismiss(); };
            Button("GetKey").Click += delegate {
                try { Process.Start(new ProcessStartInfo("https://aistudio.google.com/apikey") { UseShellExecute = true }); }
                catch { Report("请在浏览器打开 aistudio.google.com/apikey", true); }
            };
            Button("Test").Click += delegate { Test(); };
            Button("Save").Click += delegate {
                try
                {
                    var value = Collect();
                    if (Saved != null) Saved(value);
                }
                catch (Notice ex) { Report(ex.Message, true); }
                catch (Exception) { Report("保存失败，请检查本机账户和设置文件夹权限。", true); }
            };
            Button("Clear").Click += delegate {
                if (MessageBox.Show(Window, "清除本机保存的密钥和翻译设置？", "轻译", MessageBoxButton.OKCancel,
                    MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)
                {
                    try { if (Cleared != null) Cleared(); }
                    catch { Report("无法删除配置文件，请检查文件夹权限。", true); }
                }
            };
            Window.Closing += (sender, args) => { args.Cancel = true; Dismiss(); };
            Window.PreviewKeyDown += (sender, args) => {
                if (args.Key == Key.Escape && !model.IsDropDownOpen && !language.IsDropDownOpen && !period.IsDropDownOpen)
                {
                    if (Find<StackPanel>("UsagePanel").IsVisible) ShowSettings();
                    else Dismiss();
                }
            };
        }

        static void DrawWaves(Canvas canvas)
        {
            var strokes = new LinearGradientBrush();
            strokes.StartPoint = new Point(0,0);
            strokes.EndPoint = new Point(1,0);
            strokes.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0, 9,136,111), 0));
            strokes.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(62, 9,136,111), 0.58));
            strokes.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0, 9,136,111), 0.91));
            for (int i = 0; i < 16; i++)
            {
                var f = new PathFigure { StartPoint = new Point(0, 52 + i * 3), IsFilled = false };
                f.Segments.Add(new BezierSegment(new Point(94, 159-i*2.4), new Point(132, -46+i*6.3), new Point(268, 27+i*4.0), true));
                var curve = new PathGeometry(); curve.Figures.Add(f);
                canvas.Children.Add(new System.Windows.Shapes.Path { Stroke = strokes, StrokeThickness = 0.9, Data = curve });
            }
        }

        void Keys(string name, string keyName)
        {
            var panel = Find<StackPanel>(name);
            if (keyName.Length == 0)
            {
                panel.Children.Add(new TextBlock { Text = "快捷键被占用", Foreground = ColorOf("#9D4F2B") });
                return;
            }
            foreach (string label in new[] { "Ctrl", "Alt", keyName })
            {
                var content = new TextBlock { Text = label, FontSize = 13, Foreground = ColorOf("#445A59"),
                    FontFamily = new FontFamily("Segoe UI"), TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                panel.Children.Add(new Border { Child = content, CornerRadius = new CornerRadius(5), Margin = new Thickness(5,0,0,0),
                    Background = ColorOf("#F7F9F9"), BorderBrush = ColorOf("#DDE5E4"), BorderThickness = new Thickness(1,1,1,1.5),
                    MinWidth = 28, Height = 26, Padding = new Thickness(7,0,7,0) });
            }
        }

        public void Open(Settings settings, string warning)
        {
            if (!Window.IsVisible)
            {
                Window.MaxHeight = SystemParameters.WorkArea.Height;
                Fill(settings);
                Window.Show();
            }
            if (!String.IsNullOrEmpty(warning)) Report(warning, true);
            Window.Activate();
            Native.SetForegroundWindow(new WindowInteropHelper(Window).Handle);
        }

        public void Fill(Settings settings)
        {
            ShowSettings();
            key.Password = settings.Key;
            filling = true;
            try
            {
                model.ItemsSource = Rate.List();
                model.Text = settings.Model;
            }
            finally { filling = false; }
            RefreshPrice();
            language.SelectedItem = settings.Language;
            rightClick.IsChecked = settings.RightClick;
            Stored(settings.Key.Length > 0);
            ResetTest();
        }

        public void Stored(bool stored)
        {
            Button("Clear").Visibility = stored ? Visibility.Visible : Visibility.Collapsed;
            Find<StackPanel>("Privacy").HorizontalAlignment = stored ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        }
        public void SetRightClick(bool value) { rightClick.IsChecked = value; }

        void Dismiss()
        {
            Hide();
            if (Dismissed != null) Dismissed();
        }

        public void Hide()
        {
            Window.Hide();
            key.Clear();
            ResetTest();
        }

        public void Report(string message, bool error)
        {
            status.Text = message;
            status.Foreground = ColorOf(error ? "#A24C27" : "#007661");
            status.Visibility = Visibility.Visible;
        }

        Settings Collect()
        {
            var value = new Settings { Key = key.Password.Trim(), Model = model.Text.Trim(),
                Language = language.SelectedItem as string, RightClick = rightClick.IsChecked == true };
            value.Validate();
            return value;
        }

        void ResetTest()
        {
            if (testing != null) testing.Cancel();
            testing = null;
            Button("Test").IsEnabled = true;
            Button("Test").Content = "测试连接";
            status.Visibility = Visibility.Collapsed;
        }

        async void Test()
        {
            var request = new CancellationTokenSource();
            testing = request;
            try
            {
                var settings = Collect();
                Button("Test").Content = "测试中…";
                Button("Test").IsEnabled = false;
                status.Visibility = Visibility.Collapsed;
                await client.CheckModel(settings, request.Token);
                if (!request.IsCancellationRequested) Report("连接成功，已读取模型信息，未消耗翻译 Token。", false);
            }
            catch (Exception ex) { if (!request.IsCancellationRequested) Report(Notice.Describe(ex), true); }
            finally
            {
                if (testing == request)
                {
                    testing = null;
                    Button("Test").Content = "测试连接";
                    Button("Test").IsEnabled = true;
                }
                request.Dispose();
            }
        }
    }

    internal sealed class Card : View
    {
        readonly TextBox result;
        readonly TextBlock problem, original, copyLabel;
        readonly Image image;
        bool moved;
        DPoint anchor;
        public bool Pinned { get; private set; }
        public event Action CloseRequested, Options, Retry, Paste;

        public Card() : base("Card", "Bar")
        {
            result = Find<TextBox>("Result");
            problem = Find<TextBlock>("Problem");
            original = Find<TextBlock>("Original");
            copyLabel = Find<TextBlock>("CopyLabel");
            image = Find<Image>("Picture");
            Button("Pin").Click += delegate { Pin(!Pinned); };
            Button("Copy").Click += delegate {
                try { Clipboard.SetText(result.Text); copyLabel.Text = "已复制"; }
                catch { copyLabel.Text = "复制失败"; }
            };
            Button("Preferences").Click += delegate { if (Options != null) Options(); };
            Button("Retry").Click += delegate { if (Retry != null) Retry(); };
            Button("Paste").Click += delegate { if (Paste != null) Paste(); };
            Button("Close").Click += delegate { if (CloseRequested != null) CloseRequested(); };
            Window.PreviewKeyDown += (sender, args) => { if (args.Key == Key.Escape && CloseRequested != null) CloseRequested(); };
            Find<Grid>("Bar").MouseLeftButtonDown += delegate { moved = true; };
            Window.SizeChanged += delegate { if (!moved && Window.IsVisible) Position(); };
            Window.Closing += (sender,args) => { args.Cancel = true; if (CloseRequested != null) CloseRequested(); };
        }

        void Pin(bool value)
        {
            Pinned = value;
            Button("Pin").ToolTip = value ? "取消固定" : "固定窗口";
            Button("Pin").Background = value ? ColorOf("#DDF5ED") : Brushes.Transparent;
            Button("Pin").Foreground = ColorOf(value ? "#007561" : "#64767B");
        }

        void Visible(string id, bool show) { Find<FrameworkElement>(id).Visibility = show ? Visibility.Visible : Visibility.Collapsed; }
        public void Begin(Source source, DPoint pt, string lang, string modelId = null)
        {
            bool picture = source != null && source.IsImage;
            bool retain = Window.IsVisible && Pinned;
            if (!retain) { anchor = pt; moved = false; }
            var area = Forms.Screen.FromPoint(anchor).WorkingArea;
            var scale = Native.Scale(anchor);
            Window.MaxHeight = area.Height / scale;
            Window.MaxWidth = area.Width / scale;
            result.MaxHeight = Math.Max(66, Math.Min(300, Window.MaxHeight - 256));
            Window.Width = source != null && !picture && source.Text.Length < 32 ? 376 : 434;
            Find<TextBlock>("Mode").Text = picture ? "截图翻译" : "取词翻译";
            Find<TextBlock>("Target").Text = lang;
            var model = Find<TextBlock>("RequestModel");
            var rate = Rate.Find(modelId);
            model.Text = modelId == null ? "Gemini" : rate == null ? modelId : rate.Label;
            model.ToolTip = modelId;
            Visible("Input", source != null);
            Visible("Original", !picture);
            Visible("Picture", picture);
            image.Source = null;
            original.Text = "";
            if (picture)
            {
                using (var ms = new MemoryStream(source.Png))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms; bmp.DecodePixelWidth = 710; bmp.EndInit(); bmp.Freeze();
                    image.Source = bmp;
                }
            }
            else if (source != null) original.Text = source.Text;
            result.Clear();
            problem.Text = "";
            copyLabel.Text = "复制译文";
            Visible("Busy", true);
            Visible("Problem", false); Visible("Result", false);
            Visible("Retry", false); Visible("Paste", false); Visible("Copy", false);
            if (!Window.IsVisible)
            {
                Window.Left = (anchor.X + 4) / scale;
                Window.Top = (anchor.Y + 4) / scale;
                Window.Show();
            }
            Window.UpdateLayout();
            if (!moved) Position();
        }

        public void Finish(string value, bool error, bool allowPaste, bool allowRetry = true)
        {
            Visible("Busy", false);
            Visible("Result", !error); Visible("Copy", !error);
            Visible("Problem", error); Visible("Retry", allowRetry && !allowPaste); Visible("Paste", allowPaste);
            if (error) problem.Text = value;
            else { result.Text = value; result.ScrollToHome(); }
            Window.UpdateLayout();
            if (!moved) Position();
        }

        void Position()
        {
            var work = Forms.Screen.FromPoint(anchor).WorkingArea;
            double scale = Native.Scale(anchor);
            int width = (int)Math.Ceiling(Window.ActualWidth * scale);
            int height = (int)Math.Ceiling(Window.ActualHeight * scale);
            int x = anchor.X - (int)(30 * scale);
            int y = anchor.Y + (int)(7 * scale);
            if (y + height > work.Bottom) y = anchor.Y - height - (int)(3 * scale);
            x = Math.Max(work.Left, Math.Min(x, work.Right-width));
            y = Math.Max(work.Top, Math.Min(y, work.Bottom-height));
            Native.SetWindowPos(new WindowInteropHelper(Window).Handle, IntPtr.Zero, x, y, 0, 0, 0x0015);
        }

        public void Dismiss()
        {
            Window.Hide();
            result.Clear();
            original.Text = "";
            image.Source = null;
            Pin(false);
        }
    }
}
