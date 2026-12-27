using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Process = System.Diagnostics.Process;

namespace QingYi
{
    class Checks
    {
        sealed class Fake : HttpMessageHandler
        {
            public string Body;
            public string ExpectedModel = Settings.DefaultModel;
            public bool SimulateTimeout;
            public int Status = 200;
            public string Content = @"{""candidates"":[{""finishReason"":""STOP"",""content"":{""parts"":[{""thought"":true,""text"":""ignore""},{""text"":""你好""},{""text"":""！""}]}}]}";
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                if (request.Method == HttpMethod.Get)
                {
                    Check(request.RequestUri.AbsoluteUri == "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.1-flash-lite","model metadata endpoint");
                    Check(request.Content == null && request.Headers.GetValues("x-goog-api-key").Single() == "LOCAL-TEST-ONLY","no content for test");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content =
                        new StringContent(@"{""supportedGenerationMethods"":[""generateContent""]}") };
                }
                Check(request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri ==
                    "https://generativelanguage.googleapis.com/v1beta/models/" + ExpectedModel + ":generateContent", "selected model endpoint");
                Check(request.Headers.GetValues("x-goog-api-key").Single() == "LOCAL-TEST-ONLY", "key header");
                Body = await request.Content.ReadAsStringAsync();
                Check(!Body.Contains("LOCAL-TEST-ONLY"), "no secret in payload");
                if (SimulateTimeout) await Task.Delay(5000, token);
                return new HttpResponseMessage((HttpStatusCode)Status) { Content = new StringContent(Content) };
            }
        }

        static void Check(bool ok, string what)
        {
            if (!ok) throw new Exception(what);
        }

        static async Task Api(Settings s, byte[] png)
        {
            var fake = new Fake();
            using (var api = new Gemini(fake))
            {
                var text = new Source("Hello world");
                await api.CheckModel(s, CancellationToken.None);
                Check(api.Usage.Summary("").Count == 0 && fake.Body == null, "metadata test does not generate");
                fake.Content = fake.Content.Replace(@"""candidates"":", @"""usageMetadata"":{""promptTokenCount"":100,""cachedContentTokenCount"":20,""candidatesTokenCount"":12,""thoughtsTokenCount"":8,""totalTokenCount"":120},""candidates"":");
                Check(await api.Translate(s, text, CancellationToken.None) == "你好！", "output");
                Check(api.Usage.Summary("").Single().Cost == .0000505m, "cached input and thinking charges");
                Check(fake.Body.Contains("Hello world") && fake.Body.Contains("systemInstruction") && !fake.Body.Contains("inlineData"), "text");
                Check(await api.Translate(s, new Source(png), CancellationToken.None) == "你好！", "image response");
                Check(fake.Body.Contains(Convert.ToBase64String(png)) && fake.Body.Contains("image/png"), "embedded image");
                fake.Status = 429;
                try { await api.Translate(s, text, CancellationToken.None); throw new Exception("429"); }
                catch (Notice e) { Check(e.Message.Contains("额度"), "quota"); }
                fake.Status = 200;
                fake.Content = @"{""candidates"":[{""finishReason"":""MAX_TOKENS""}]}";
                try { await api.Translate(s, text, CancellationToken.None); throw new Exception("truncation"); }
                catch (Notice e) { Check(e.Message.Contains("长度"), "truncated text"); }
                fake.SimulateTimeout = true;
                using (var cts = new CancellationTokenSource(100))
                {
                    try { await api.Translate(s, text, cts.Token); throw new Exception("cancellation"); }
                    catch (OperationCanceledException) { }
                }
                var meter = api.Usage.Summary("").Single();
                Check(meter.Calls == 4 && meter.Unknown == 2 && meter.Cost == .000101m && meter.Thinking == 16, "unknown and cancelled requests");
            }
        }

        static void Ledger(UsageBook example)
        {
            string path = Path.GetFullPath(@"build\usage-test.json");
            var day = new DateTime(2026,12,27);
            var usage = new System.Collections.Generic.Dictionary<string,object> {
                { "promptTokenCount", 1000 }, { "candidatesTokenCount", 200 }, { "thoughtsTokenCount", 100 },
                { "cachedContentTokenCount", 20 }, { "ignoreMe", "SENSITIVE SAMPLE" }
            };
            try
            {
                // Existing estimates include the old display-only Amount field and promotional rate.
                File.WriteAllText(path, @"[{""Day"":""2026-12-27"",""Model"":""gemini-3.8-flash"",""Calls"":1,""Unknown"":0,""Input"":1000,""Cached"":20,""Output"":300,""Thinking"":100,""Cost"":0.0018615,""Amount"":""$0.0018615""}]");
                var book = new UsageBook(path);
                Check(book.Summary("").Single().Cost == .0018615m, "legacy estimate preserved on load");
                book.Record("gemini-3.8-flash", usage, day);
                book.Record("gemini-3.8-flash", usage, day.AddDays(7));
                book.Record("custom-model", usage, day.AddDays(7));
                var saved = new UsageBook(path);
                var before = saved.Summary("2026-12").Single();
                Check(before.Cost == .0018615m + .003723m && !File.ReadAllText(path).Contains("SENSITIVE SAMPLE"), "new Flash rate now, existing cost preserved");
                var after = UsageBook.Total(saved.Summary("2027-01"));
                Check(after.Cost == .003723m && after.Unknown == 1 && after.Output == 600 && after.Cached == 40, "same Flash rate into January");
                Check(UsageBook.Total(saved.Summary("")).Calls == 4, "total calls");
                example.Record(Settings.DefaultModel, usage, DateTime.Now);
                example.Record("gemini-3.5-flash-lite", usage, DateTime.Now);
            }
            finally { File.Delete(path); }
            Console.WriteLine("Usage aggregation, price changes and persistence OK");
        }

        static void ProfileStorage()
        {
            // Exercise the actual profile filesystem, isolated from the user's data.
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QingYi", "probe-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir, "usage.json");
            string config = Path.Combine(dir, "settings.bin");
            Directory.CreateDirectory(dir);
            var day = new DateTime(2026, 12, 27);
            var sample = new System.Collections.Generic.Dictionary<string,object> {
                { "promptTokenCount", 100 }, { "candidatesTokenCount", 13 }
            };
            try
            {
                var book = new UsageBook(path);
                book.Record(Settings.DefaultModel, sample, day);
                Check(!book.SaveFailed, "initial profile save");
                var first = File.ReadAllBytes(path);
                book.Record(Settings.DefaultModel, sample, day);
                Check(!book.SaveFailed, "second profile save failed");
                book.Record(Settings.DefaultModel, null, day);
                var latest = File.ReadAllBytes(path);
                Check(!book.SaveFailed && !File.Exists(path + ".tmp"), "profile save completed");
                File.WriteAllBytes(path, first);
                File.WriteAllBytes(path + ".tmp", latest);
                var recovered = new UsageBook(path);
                var sum = recovered.Summary("").Single();
                Check(!recovered.SaveFailed && sum.Calls == 3 && sum.Unknown == 1 && sum.Cost == .000089m, "recover cumulative pending usage once");
                Check(!File.Exists(path + ".tmp") && new UsageBook(path).Summary("").Single().Calls == 3, "durable recovery");
                File.WriteAllBytes(path + ".tmp", first);
                Check(new UsageBook(path).Summary("").Single().Calls == 3, "ignore an older staging file");
                File.WriteAllText(path + ".tmp", "[{");
                Check(new UsageBook(path).Summary("").Single().Calls == 3 && !File.Exists(path + ".tmp") &&
                    Directory.GetFiles(dir, "*.bak").Length == 1, "archive partial staging file once");
                File.Delete(path);
                File.WriteAllBytes(path + ".tmp", latest);
                Check(new UsageBook(path).Summary("").Single().Calls == 3 && File.Exists(path), "missing primary");
                File.WriteAllText(path, "[{");
                File.WriteAllBytes(path + ".tmp", latest);
                var restored = new UsageBook(path);
                Check(!restored.SaveFailed && restored.Summary("").Single().Calls == 3, "damaged primary with valid pending");
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    restored.Record(Settings.DefaultModel, sample, day);
                    Check(restored.SaveFailed && File.Exists(path + ".tmp"), "locked destination keeps complete pending copy");
                }
                restored.Record(Settings.DefaultModel, sample, day);
                Check(!restored.SaveFailed && new UsageBook(path).Summary("").Single().Calls == 5, "retry after lock released");
                var value = new Settings { Key = "LOCAL-TEST-ONLY" };
                value.Save(config);
                value.RightClick = false;
                value.Save(config);
                Check(!Settings.Load(config).RightClick, "profile settings overwrite");
                Console.WriteLine("Profile repeated writes and recovery OK (" + File.GetAttributes(path) + ")");
            }
            finally
            {
                foreach (var name in Directory.GetFiles(dir)) File.Delete(name);
                Directory.Delete(dir);
            }
        }

        static void SharedProfile()
        {
            var root = Path.Combine(Path.GetFullPath("build"), "profile-" + Guid.NewGuid().ToString("N"));
            string local = Path.Combine(root, "local"), other = Path.Combine(root, "other"), shared = Path.Combine(root, "shared");
            var sample = new Settings { Key = "LOCAL-TEST-ONLY", Model = "gemini-3.5-flash-lite" };
            try
            {
                sample.Save(Path.Combine(local, "settings.bin"));
                sample.Model = Settings.DefaultModel;
                sample.Save(Path.Combine(other, "settings.bin"));
                string usage = Path.Combine(local, "usage.json");
                var first = new UsageBook(usage);
                var tokens = new System.Collections.Generic.Dictionary<string,object> {
                    { "promptTokenCount", 100 }, { "candidatesTokenCount", 13 }
                };
                first.Record(Settings.DefaultModel, tokens, DateTime.Today);
                File.Copy(usage, usage + ".tmp");
                var prepared = LocalFile.PrepareProfile(shared, local);
                Check(!File.Exists(Path.Combine(local, "settings.bin")), "move DPAPI settings");
                var sharedUsage = Path.Combine(shared, "usage.json");
                var migrated = new UsageBook(sharedUsage);
                Check(migrated.Summary("").Single().Cost == .0000445m, "migrate prior spend exactly once");
                migrated.Record("gemini-3.5-flash-lite", tokens, DateTime.Today);
                var reopened = LocalFile.PrepareProfile(shared, other);
                Check(prepared == reopened && Settings.Load(reopened).Model == "gemini-3.5-flash-lite", "same model across launches");
                var total = UsageBook.Total(new UsageBook(sharedUsage).Summary(""));
                Check(total.Calls == 2 && total.Cost == .000107m, "same spend across launches");
                File.Delete(prepared);
                Check(!File.Exists(LocalFile.PrepareProfile(shared, other)), "do not reimport cleared key");
                Console.WriteLine("Shared profile migration, spend, model and clear OK");
            }
            finally
            {
                foreach (var folder in new[] { local, other, shared })
                {
                    if (!Directory.Exists(folder)) continue;
                    foreach (var name in Directory.GetFiles(folder)) File.Delete(name);
                    Directory.Delete(folder);
                }
                if (Directory.Exists(root)) Directory.Delete(root);
            }
        }

        static void HighlightBounds()
        {
            var active = new IntPtr(42);
            var pending = new Mark(active, new Drawing.Point(90, 80), new Drawing.Point(365, 85), 100);
            Check(pending.Candidate(active, new Drawing.Point(202, 84), 100) &&
                !pending.Candidate(active, new Drawing.Point(202, 350), 120) &&
                !pending.Candidate(IntPtr.Zero, new Drawing.Point(202, 84), 140) &&
                !pending.Candidate(active, new Drawing.Point(202, 84), 30100), "pending selection gate");
            var reverse = new Mark(active, new Drawing.Point(310, 320), new Drawing.Point(426, 90), 100);
            Check(reverse.Candidate(active, new Drawing.Point(190, 146), 120), "middle line outside endpoint X span");
            Check(reverse.InsideEnd(9).X > reverse.End.X && pending.InsideEnd(5).X < pending.End.X,
                "probe into selection for reverse and forward PDF drags");
            reverse.Boxes = new[] { new Rect(445,90,75,20) };
            reverse.EdgePdf = true;
            Check(reverse.Candidate(active,reverse.End,650) &&
                !reverse.Candidate(active,new Drawing.Point(400,490),650), "toolbar may obscure the release point only");
            using (var patch = new Drawing.Bitmap(31,91))
            using (var g = Drawing.Graphics.FromImage(patch))
            {
                var blue = Drawing.Color.FromArgb(153,193,218);
                g.Clear(blue);
                Check(!PdfSelection.HasHighlight(patch), "solid background is not a highlight");
                g.Clear(Drawing.Color.White);
                using (var brush = new Drawing.SolidBrush(blue))
                {
                    g.FillRectangle(brush,0,25,9,40);
                    Check(!PdfSelection.HasHighlight(patch), "click beside highlight");
                    g.FillRectangle(brush,0,25,31,40);
                    g.FillRectangle(Drawing.Brushes.Black,14,32,3,22);
                    Check(PdfSelection.HasHighlight(patch), "click on glyph in a highlighted PDF line");
                }
            }
            using (var band = new Drawing.Bitmap(1030, 46))
            using (var blue = new Drawing.SolidBrush(Drawing.Color.FromArgb(153,193,218)))
            {
                var reported = new Rect(723, 1158, 678, 46);
                using (var g = Drawing.Graphics.FromImage(band))
                {
                    g.Clear(Drawing.Color.White);
                    g.FillRectangle(blue, 235, 0, 685, 45);
                    for (int x = 239; x < 913; x += 12)
                        g.FillRectangle(Drawing.Brushes.Black, x, 9, 4, 25);
                }
                var hit = PdfSelection.Highlight(band, 436, reported);
                Check(hit.Left == 671 && hit.Right == 1356, "highlight independent of shifted accessibility range");
                var mark = new Mark(new IntPtr(42), Drawing.Point.Empty, Drawing.Point.Empty) { Boxes = new[] { hit } };
                Check(mark.Contains(mark.Window, new Drawing.Point(678, 1180)) &&
                    !mark.Contains(mark.Window, new Drawing.Point(1387,1180)), "PDF click inside visible selection only");
                using (var g = Drawing.Graphics.FromImage(band)) g.FillRectangle(blue, 955, 0, 15, 45);
                Check(PdfSelection.Highlight(band,436,reported).IsEmpty, "ambiguous highlight");
                using (var g = Drawing.Graphics.FromImage(band)) g.Clear(Drawing.Color.White);
                Check(PdfSelection.Highlight(band,436,reported).IsEmpty, "no highlight");
                using (var g = Drawing.Graphics.FromImage(band)) g.FillRectangle(blue, 725, 0, 80, 46);
                Check(PdfSelection.Highlight(band,-800,reported).Left == -75, "secondary display");
            }
            var rows = PdfSelection.Lines(new[] {
                new Rect(776,1158,1571,46), new Rect(1922,1158,18,46),
                new Rect(512,1205,1832,46), new Rect(512,1252,42,45),
                new Rect(525,1252,19,45), new Rect(564,1252,1780,45), new Rect(564,1252,19,45),
                new Rect(512,1298,1829,46), new Rect(512,1345,1829,46),
                new Rect(1376,1345,19,46), new Rect(1415,1345,19,46),
                new Rect(512,1392,1832,46), new Rect(2146,1392,19,46),
                new Rect(512,1438,918,46), new Rect(512,1509,148,45)
            });
            Check(rows.Length == 8 && rows[2].Left == 512 && rows[2].Right == 2344, "merge overlapping reference boxes");
            Rect first, last;
            var start = new Rect(722,1158,1618,46);
            Check(PdfSelection.SelectedLines(rows, row => row.Top == 1509 ? Rect.Empty :
                row.Top == 1158 ? start : row, out first, out last) &&
                first == start && last.Top == 1438 && last.Right == 1430, "exclude unselected next paragraph");
            Check(!PdfSelection.SelectedLines(rows, row => row.Top == 1509 ? (Rect?)null : row,
                out first, out last), "do not guess when an edge is obscured");
            Check(!PdfSelection.SelectedLines(rows, row => Rect.Empty, out first, out last), "no stale unhighlighted text");
            var hitRows = PdfSelection.HighlightBoxes(rows, row => row.Top == 1509 ? Rect.Empty :
                row.Top == 1158 ? start : row);
            Check(hitRows.Length == rows.Length - 1 && hitRows[0] == start &&
                hitRows[hitRows.Length - 1].Top == 1438, "right-click uses visible rows without snapping characters");
            Console.WriteLine("PDF alignment, multiline selection, overlapping citations and hit testing OK");
        }

        static void Snapshot(Window window, string name)
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
            var bmp = new RenderTargetBitmap((int)window.ActualWidth * 2, (int)window.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
            bmp.Render((Visual)VisualTreeHelper.GetChild(window,0));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(@"build\" + name + ".png")) encoder.Save(fs);
            Console.WriteLine("{0} {1} x {2}", name, window.ActualWidth, window.ActualHeight);
        }

        static byte[] Crop()
        {
            var region = Snip.RegionFor(new Drawing.Point(354,82), new Drawing.Point(14,12), new Drawing.Size(360,90));
            Check(region == new Drawing.Rectangle(14,12,340,70), "reverse selection");
            using (var bg = new Drawing.Bitmap(360, 90))
            {
                using (var g = Drawing.Graphics.FromImage(bg))
                using (var f = new Drawing.Font("Segoe UI", 21, Drawing.GraphicsUnit.Pixel))
                {
                    g.Clear(Drawing.Color.Red);
                    g.FillRectangle(Drawing.Brushes.WhiteSmoke, region);
                    g.DrawString("A small step toward clarity.", f, Drawing.Brushes.Black, 30, 30);
                }
                var png = Snip.Encode(bg, region);
                using (var ms = new MemoryStream(png))
                using (var crop = new Drawing.Bitmap(ms))
                {
                    Check(crop.Size == region.Size, "crop size");
                    Check(crop.GetPixel(0,0).G == crop.GetPixel(0,0).R, "no outside color");
                }
                return png;
            }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                if (args.Length > 0) return Probe(args);
                ProfileStorage();
                SharedProfile();
                HighlightBounds();
                ClipboardChecks.Run();
                Check(SelectionCopy.IsFresh(30,32,81,81), "fresh copy from the target application");
                Check(!SelectionCopy.IsFresh(30,30,81,81), "never translate existing clipboard if copy fails");
                Check(!SelectionCopy.IsFresh(30,31,81,99), "ignore a concurrent copy from another app");
                Check(!SelectionCopy.IsFresh(30,31,81,0), "ignore unverified clipboard writer");
                var s = new Settings { Key = "LOCAL-TEST-ONLY", Model = "models/" + Settings.DefaultModel };
                string path = Path.GetFullPath(@"build\settings.test.tmp");
                try
                {
                    s.Save(path);
                    s.RightClick = false; s.Save(path);
                    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(s.Key), "encryption");
                    var read = Settings.Load(path);
                    Check(!read.RightClick && read.Key == s.Key && read.Model == Settings.DefaultModel, "settings round trip");
                }
                finally { File.Delete(path); }
                Console.WriteLine("DPAPI and atomic settings OK");
                var png = Crop();
                Api(s, png).GetAwaiter().GetResult();
                Console.WriteLine("Crop and mock HTTP OK");
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources = (ResourceDictionary)View.Read("Theme");
                using (var desktop = new Desktop())
                using (var client = new Gemini(new Fake()))
                {
                    Console.WriteLine("Mouse: {0}; global hotkeys: {1} {2}", desktop.MouseAvailable, desktop.SelectKey, desktop.ShotKey);
                    var prefs = new Preferences(client, desktop.SelectKey, desktop.ShotKey);
                    prefs.Window.ShowActivated = false;
                    prefs.Window.Opacity = 0;
                    prefs.Fill(new Settings());
                    prefs.Window.Show();
                    Snapshot(prefs.Window,"Setup");
                    var model = prefs.Find<ComboBox>("Model");
                    Check(model.Items.Count == 5 && model.Text == Settings.DefaultModel, "short list and default");
                    model.IsDropDownOpen = true;
                    prefs.Window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                    var option = (ComboBoxItem)model.ItemContainerGenerator.ContainerFromIndex(1);
                    Check(option != null && option.ActualHeight > 44 && option.ContentTemplate != null, "model price row is visible");
                    model.IsDropDownOpen = false;
                    model.SelectedIndex = 2;
                    prefs.Window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                    Check(model.Text == "gemini-3.5-flash-lite" && prefs.Find<TextBlock>("Price").Text.Contains("$2.50"), "model selection updates price");
                    model.SelectedIndex = 3;
                    prefs.Window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                    Check(model.Text == "gemini-3.8-flash" && prefs.Find<TextBlock>("Price").Text.StartsWith("输入 $1.50   输出 $7.50"), "3.8 Flash display");
                    prefs.ShowUsage();
                    Snapshot(prefs.Window,"UsageEmpty");
                    Ledger(client.Usage);
                    client.Usage.Record(Settings.DefaultModel, null, DateTime.Now);
                    Snapshot(prefs.Window,"Usage");
                    var total = UsageBook.Total(client.Usage.Summary(""));
                    Check(total.Calls == 3 && total.Unknown == 1 && total.Amount == "$0.0017401", "missing usage counts only");
                    Check(prefs.Find<TextBlock>("MonthCost").Text == total.Amount &&
                        prefs.Find<TextBlock>("TotalCost").Text == total.Amount &&
                        prefs.Find<TextBlock>("StorageWarning").Visibility == Visibility.Collapsed, "no missing usage warning or asterisk");
                    prefs.ShowSettings();
                    prefs.Fill(s);
                    prefs.Report("连接成功，已读取模型信息，未消耗翻译 Token。", false);
                    Snapshot(prefs.Window,"Connected");
                    prefs.Hide();
                    var card = new Card();
                    card.Window.Opacity = 0;
                    var pt = new Drawing.Point(375,295);
                    card.Begin(new Source("serendipity"), pt, "智能互译", "gemini-3.5-flash-lite");
                    Check(card.Find<TextBlock>("RequestModel").Text == "3.5 Flash-Lite", "show request model in card");
                    card.Finish("机缘巧合，意外发现美好事物的幸运。", false, false);
                    Snapshot(card.Window,"Word");
                    card.Begin(new Source(png), pt, "简体中文");
                    card.Finish("向清晰迈出一小步。", false, false);
                    Snapshot(card.Window,"Image");
                    card.Begin(new Source("Something with more text to verify that the card adapts to sentence length."),pt,"智能互译");
                    card.Finish(String.Concat(Enumerable.Repeat("这是一段较长的译文，用于检查内容区是否能正常滚动。\n", 60)),false,false);
                    Snapshot(card.Window,"Long");
                    card.Begin(null,pt,"智能互译");
                    card.Finish("读不到选区。请先复制文字，再点「翻译剪贴板」，或使用截图翻译。",true,true);
                    Snapshot(card.Window,"Fallback");
                    card.Dismiss();
                }
                VerifySelection();
                VerifyOverlay();
                VerifyHost(app, path);
                Console.WriteLine("PASS");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);

        static void VerifyOverlay()
        {
            using (var sample = new Drawing.Bitmap(360,150))
            {
                foreach (var cancel in new[] {true,false})
                using (var overlay = new Snip(sample,new Drawing.Rectangle(80,80,360,150)))
                {
                    overlay.Shown += delegate {
                        overlay.BeginInvoke(new Action(() => {
                            var handle = overlay.Handle;
                            if (cancel)
                            {
                                SendMessage(handle, 0x100, new IntPtr(27), IntPtr.Zero);
                                return;
                            }
                            SendMessage(handle, 0x201, new IntPtr(1), new IntPtr(40 * 65536 + 50));
                            SendMessage(handle, 0x200, new IntPtr(1), new IntPtr(100 * 65536 + 275));
                            SendMessage(handle, 0x202, IntPtr.Zero, new IntPtr(100 * 65536 + 275));
                        }));
                    };
                    using (var timer = new Forms.Timer { Interval = 2000 })
                    {
                        timer.Tick += delegate { overlay.DialogResult = Forms.DialogResult.Abort; };
                        timer.Start();
                        var result = overlay.ShowDialog();
                        Check(result == (cancel ? Forms.DialogResult.Cancel : Forms.DialogResult.OK), "overlay result " + result);
                        if (!cancel) Check(overlay.SelectionBox == new Drawing.Rectangle(50, 40, 225, 60), "overlay region");
                    }
                }
            }
            Console.WriteLine("Snip selection and Esc OK");
        }

        static void VerifyHost(Application app, string path)
        {
            try
            {
                using (var host = new Host(app, path, new Fake()))
                {
                    host.Start();
                    var settings = app.Windows.Cast<Window>().Single(w => w.Title == "轻译" && w.IsVisible);
                    Check(((ComboBox)settings.FindName("Model")).Text == Settings.DefaultModel, "default model");
                    ((PasswordBox)settings.FindName("Key")).Password = "LOCAL-TEST-ONLY";
                    ((CheckBox)settings.FindName("RightClick")).IsChecked = false;
                    ((Button)settings.FindName("Test")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var frame = new DispatcherFrame();
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                    var start = DateTime.UtcNow;
                    timer.Tick += delegate {
                        if (((Button)settings.FindName("Test")).IsEnabled || DateTime.UtcNow.Subtract(start).TotalSeconds > 3)
                            frame.Continue = false;
                    };
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                    timer.Stop();
                    Check(((TextBlock)settings.FindName("Status")).Text.Contains("连接成功"), "test button");
                    ((Button)settings.FindName("Save")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(!settings.IsVisible && !Settings.Load(path).RightClick, "save and hide");
                    host.Configure();
                    Check(settings.IsVisible && ((PasswordBox)settings.FindName("Key")).Password == "LOCAL-TEST-ONLY", "restore settings");
                    const string selected = "gemini-3.5-flash-lite";
                    var model = (ComboBox)settings.FindName("Model");
                    model.SelectedIndex = 2;
                    ((Button)settings.FindName("Close")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var reopened = Settings.Load(path);
                    Check(reopened.Model == selected && !reopened.RightClick, "model choice survives closing without Save");
                    host.Configure();
                    Check(model.Text == selected, "selected model displayed on reopening");
                    using (var api = new Gemini(new Fake { ExpectedModel = selected }))
                    {
                        api.Translate(reopened, new Source("offline test"), CancellationToken.None).GetAwaiter().GetResult();
                        api.Translate(reopened, new Source(Crop()), CancellationToken.None).GetAwaiter().GetResult();
                        var usage = api.Usage.Summary("").Single();
                        Check(usage.Model == selected && usage.Calls == 2, "text and screenshot use selected model");
                    }
                    ((Button)settings.FindName("Save")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(Settings.Load(path).Model == selected, "Save keeps selected model");
                    app.Dispatcher.BeginInvoke(new Action(app.Shutdown));
                    app.Run();
                }
            }
            finally { File.Delete(path); }
            Console.WriteLine("Tray, test, save, reopen and exit OK");
        }

        // Use a second process to exercise actual cross-process selection, never touch outside documents.
        static int Probe(string[] args)
        {
            var handle = new IntPtr(long.Parse(args[0]));
            var pt = new Drawing.Point(int.Parse(args[1]), int.Parse(args[2]));
            Console.WriteLine("Probe expected {0}, foreground {1}, at point {2}, pid {3}", handle, Native.GetForegroundWindow(),
                Native.GetAncestor(Native.WindowFromPoint(pt),2), Native.Pid(handle));
            var far = new Drawing.Point(pt.X + 270, pt.Y + 25);
            if (Native.GetAncestor(Native.WindowFromPoint(pt),2) != handle) return 5;
            if (Native.GetForegroundWindow() != handle)
            {
                Console.WriteLine("Windows kept current foreground; checking rejection and explicit UIA range separately.");
                if (Selection.Fetch(pt, pt, handle, false).GetAwaiter().GetResult() != null) return 9;
            }
            else if (Selection.Fetch(pt, pt, handle, false).GetAwaiter().GetResult().Text != "selected sample") return 10;
            var node = System.Windows.Automation.AutomationElement.FromPoint(new Point(pt.X,pt.Y));
            if (node.Current.ProcessId != Native.Pid(handle)) return 11;
            var geometry = Selection.ReadRange(node,pt,pt,14,false,true);
            if (geometry == null || geometry.Text != null) return 12;
            var target = new Mark(handle,pt,pt) { Boxes = geometry.Boxes };
            if (!target.Contains(handle, pt) || target.Contains(handle, far) || target.Contains(IntPtr.Zero, pt)) return 13;
            if (Selection.ReadRange(node, pt, pt, 0, false).Text != "selected sample") return 6;
            if (Selection.ReadRange(node, pt, pt, 0, true).Text != "selected sample") return 7;
            if (Selection.ReadRange(node, far, far, 14, false) != null) return 8;
            if (Native.GetForegroundWindow() == handle) VerifyRightClick(handle, pt, far);
            return 0;
        }

        static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += delegate { frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }

        // Exercise the production button handler with local events only. No synthetic OS input.
        static void VerifyRightClick(IntPtr fixture, Drawing.Point point, Drawing.Point far)
        {
            using (var desktop = new Desktop())
            {
                int confirms = 0;
                desktop.Confirmed += (at, gesture) => { if (gesture.Window == fixture && at == point && gesture.Start == point) confirms++; };
                desktop.RightClickEnabled = true;
                var end = new Drawing.Point(point.X + 30, point.Y);
                for (uint n = 1; n <= 4; n++)
                {
                    if (Native.GetForegroundWindow() != fixture) return;
                    desktop.ProcessButton(0x201, point, n*1000, false);
                    desktop.ProcessButton(0x202, end, n*1000+100, false);
                    if (n != 4) Pump(280);
                    Check(confirms == (n == 4 ? 1 : 0), "plain drag must not request a translation");
                    if (Native.GetForegroundWindow() != fixture) return;
                    var location = n == 1 ? far : point;
                    bool down = desktop.ProcessButton(0x204, location, n*1000+420, n == 2);
                    bool up = desktop.ProcessButton(0x205, location, n*1000+470, n == 2);
                    Pump(25);
                    Check(down == (n >= 3) && up == (n >= 3), "preserve ordinary and Shift context menus");
                    Check(confirms == (n >= 3 ? n-2 : 0), "one request for immediate and delayed right clicks");
                }
                Console.WriteLine("Right click, ordinary menu, Shift override and no auto-translation OK");
            }
        }

        static void VerifySelection()
        {
            var box = new TextBox { Text = "selected sample", FontSize = 18, Padding = new Thickness(10) };
            var w = new Window { Title = "轻译 · 本地取词测试", Width = 350, Height = 100, Content = box, ShowInTaskbar = false, Topmost = true };
            w.Show(); w.Activate(); box.Focus(); box.SelectAll();
            var h = new WindowInteropHelper(w).Handle;
            w.UpdateLayout();
            var p = box.PointToScreen(new Point(18,20));
            var info = new System.Diagnostics.ProcessStartInfo(Forms.Application.ExecutablePath, h + " " + (int)p.X + " " + (int)p.Y) {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var child = Process.Start(info))
            {
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                timer.Tick += delegate { if (child.HasExited) frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
                timer.Stop();
                w.Close();
                Console.WriteLine(child.StandardOutput.ReadToEnd());
                Console.WriteLine(child.StandardError.ReadToEnd());
                Check(child.ExitCode == 0, "selection check " + child.ExitCode);
            }
            Console.WriteLine("Windows UI Automation selection OK");
        }
    }
}
