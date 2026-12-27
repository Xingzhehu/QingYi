using System;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace QingYi
{
    internal sealed partial class Preferences
    {
        ComboBox period;
        static readonly CultureInfo Number = CultureInfo.InvariantCulture;
        void SetupUsage()
        {
            period = Find<ComboBox>("Period");
            period.ItemsSource = new[] { "今日", "本月", "全部" };
            period.SelectedIndex = 1;
            period.SelectionChanged += delegate { RefreshUsage(); };
            Button("Usage").Click += delegate { ShowUsage(); };
            Button("Back").Click += delegate { ShowSettings(); };
            Button("Spend").Click += delegate { Browse("https://aistudio.google.com/spend"); };
            Button("OfficialRates").Click += delegate { Browse("https://ai.google.dev/gemini-api/docs/pricing"); };
            client.Usage.Changed += delegate {
                if (!Window.Dispatcher.HasShutdownStarted)
                    Window.Dispatcher.BeginInvoke(new Action(() => { if (Window.IsVisible) RefreshUsage(); }));
            };
        }

        void Browse(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { MessageBox.Show(Window, "请在浏览器打开 " + url, "轻译"); }
        }

        public void ShowUsage()
        {
            Find<StackPanel>("MainPanel").Visibility = Visibility.Collapsed;
            Find<StackPanel>("UsagePanel").Visibility = Visibility.Visible;
            period.SelectedIndex = 1;
            RefreshUsage();
            Find<ScrollViewer>("Page").ScrollToTop();
        }
        public void ShowSettings()
        {
            Find<StackPanel>("UsagePanel").Visibility = Visibility.Collapsed;
            Find<StackPanel>("MainPanel").Visibility = Visibility.Visible;
            RefreshUsage();
            Find<ScrollViewer>("Page").ScrollToTop();
        }

        void RefreshPrice()
        {
            var id = model.Text.Trim();
            if (id.StartsWith("models/", StringComparison.Ordinal)) id = id.Substring(7);
            var rate = Rate.Find(id);
            Find<TextBlock>("Price").Text = rate == null ? "自定义模型仅统计 Token，暂无单价" :
                rate.Price + "   /   百万 Token（标准付费档）";
        }

        static void Row(StackPanel panel, string name, string middle, string last, bool heading)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(94) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
            int i = 0;
            foreach (var label in new[] { name, middle, last })
            {
                var text = new TextBlock { Text = label, TextAlignment = i == 0 ? TextAlignment.Left : TextAlignment.Right,
                    FontSize = heading ? 12 : 13.5, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = label,
                    Foreground = ColorOf(heading ? "#627777" : "#203D3C") };
                Grid.SetColumn(text, i++);
                row.Children.Add(text);
            }
            panel.Children.Add(row);
        }

        void RefreshUsage()
        {
            var today = DateTime.Today;
            var month = today.ToString("yyyy-MM", Number);
            var monthly = UsageBook.Total(client.Usage.Summary(month));
            Find<TextBlock>("MonthCost").Text = client.Usage.SaveFailed ? "保存受阻 · 查看详情" :
                monthly.Calls == 0 ? "暂无记录" : monthly.Amount;
            if (Find<StackPanel>("UsagePanel").Visibility != Visibility.Visible) return;
            var prefix = period.SelectedIndex == 0 ? today.ToString("yyyy-MM-dd",Number) : period.SelectedIndex == 1 ? month : "";
            var models = client.Usage.Summary(prefix);
            var total = UsageBook.Total(models);
            Find<TextBlock>("TotalCost").Text = total.Amount;
            var totals = Find<TextBlock>("TokenTotals");
            totals.Text = total.Calls == 0 ? "此时段暂无轻译用量记录" :
                String.Format(Number, "{0:N0} 次请求    输入 {1:N0}    输出 {2:N0} Token", total.Calls, total.Input, total.Output);
            totals.ToolTip = String.Format(Number, "输入中含缓存 {0:N0}，输出中含思考 {1:N0} Token", total.Cached, total.Thinking);
            var note = Find<TextBlock>("StorageWarning");
            note.Text = client.Usage.StorageWarning ?? "";
            note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var details = Find<StackPanel>("Details");
            details.Children.Clear();
            details.Visibility = total.Calls == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (total.Calls > 0)
            {
                Row(details, "模型", "请求次数", "估算金额", true);
                foreach (var m in models)
                {
                    var rate = Rate.Find(m.Model);
                    Row(details, rate == null ? m.Model : rate.Label, m.Calls.ToString("N0",Number), m.Amount, false);
                }
            }
            var table = Find<StackPanel>("Rates");
            table.Children.Clear();
            Row(table, "Gemini", "输入", "输出", true);
            foreach (var rate in Rate.List())
                Row(table, rate.Label, "$" + rate.Input.ToString("0.00",Number), "$" + rate.Output.ToString("0.00",Number), false);
        }
    }
}
