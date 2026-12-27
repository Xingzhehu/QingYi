using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace QingYi
{
    // Standard synchronous text/image input and text output, USD per 1M tokens.
    // https://ai.google.dev/gemini-api/docs/pricing (checked 2026-12-27)
    internal sealed class Rate
    {
        public string Id { get; private set; }
        public string Label { get; private set; }
        public string Use { get; private set; }
        public decimal Input, Output, Cached;
        public string Price { get { return "输入 " + USD(Input) + "   输出 " + USD(Output); } }
        public string Choice { get { return Label + "    ·    " + Use; } }
        public override string ToString() { return Id; }

        static string USD(decimal value) { return "$" + value.ToString("0.00", CultureInfo.InvariantCulture); }
        Rate(string id, string name, string use, decimal input, decimal output, decimal cached)
        {
            Id = id; Label = name; Use = use;
            Input = input; Output = output; Cached = cached;
        }

        public static Rate[] List()
        {
            return new[] {
                new Rate("gemini-2.5-flash-lite", "2.5 Flash-Lite", "高频查词", .10m, .40m, .01m),
                new Rate(Settings.DefaultModel, "3.1 Flash-Lite", "日常阅读", .25m, 1.50m, .025m),
                new Rate("gemini-3.5-flash-lite", "3.5 Flash-Lite", "文献翻译", .30m, 2.50m, .03m),
                new Rate("gemini-3.8-flash", "3.8 Flash", "复杂长句", 1.50m, 7.50m, .15m),
                new Rate("gemini-helium", "Helium", "专业段落", 1.50m, 7.50m, .075m)
            };
        }

        public static Rate Find(string id)
        {
            return List().FirstOrDefault(r => r.Id == id || (id == "gemini-4-helium" && r.Id == "gemini-helium"));
        }

        public decimal Estimate(long input, long cached, long output)
        {
            return ((input - cached) * Input + cached * Cached + output * Output) / 1000000m;
        }
    }

    internal sealed class Meter
    {
        public string Day { get; set; }
        public string Model { get; set; }
        public int Calls { get; set; }
        public int Unknown { get; set; }
        public long Input { get; set; }
        public long Cached { get; set; }
        public long Output { get; set; }
        public long Thinking { get; set; }
        public decimal Cost { get; set; }

        public void Add(Meter item)
        {
            Calls += item.Calls;
            Unknown += item.Unknown;
            Input += item.Input;
            Cached += item.Cached;
            Output += item.Output;
            Thinking += item.Thinking;
            Cost += item.Cost;
        }

        [ScriptIgnore]
        public string Amount
        {
            get
            {
                if (Calls == 0 || Calls == Unknown) return "—";
                if (Cost > 0 && Cost < 0.000001m) return "< $0.000001";
                return "$" + Cost.ToString("0.000000##", CultureInfo.InvariantCulture);
            }
        }
    }

    // No source text, images, API keys, or response content are persisted.
    internal sealed class UsageBook
    {
        readonly object sync = new object();
        readonly string file;
        readonly List<Meter> rows = new List<Meter>();
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16777216 };
        bool unreadable, pending;
        public string StorageWarning { get; private set; }
        public bool SaveFailed { get { return !String.IsNullOrEmpty(StorageWarning); } }
        public event Action Changed;

        public UsageBook(string path)
        {
            file = path;
            if (path == null) return;
            var tmp = file + ".tmp";
            try
            {
                var current = ReadSnapshot(file);
                var staged = ReadSnapshot(tmp);
                if (current == null && staged == null)
                {
                    if (File.Exists(file) || File.Exists(tmp)) throw new InvalidDataException();
                    return;
                }
                // Each file is a complete snapshot, never a delta. A failed replacement
                // can leave a newer cumulative copy next to the first successful save.
                if (staged != null && (current == null || Covers(staged, current)))
                {
                    rows.AddRange(staged);
                    if (current == null && File.Exists(file)) Archive(file);
                    pending = true;
                    Publish();
                }
                else
                {
                    rows.AddRange(current);
                    if (File.Exists(tmp))
                    {
                        if (staged == null || !Covers(current, staged)) Archive(tmp);
                        File.Delete(tmp);
                    }
                }
            }
            catch
            {
                unreadable = true;
                StorageWarning = "无法安全读取本机用量文件，已保留原文件。本次运行的新记录暂存于内存。";
            }
        }

        List<Meter> ReadSnapshot(string path)
        {
            if (!File.Exists(path)) return null;
            string text = File.ReadAllText(path);
            try
            {
                var items = json.Deserialize<List<Meter>>(text);
                if (items == null) return null;
                var keys = new HashSet<string>();
                foreach (var x in items)
                {
                    DateTime date;
                    if (x == null || !DateTime.TryParseExact(x.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out date) || String.IsNullOrWhiteSpace(x.Model) ||
                        !keys.Add(x.Day + "/" + x.Model) || x.Calls < 1 || x.Unknown < 0 || x.Unknown > x.Calls ||
                        x.Input < 0 || x.Output < 0 || x.Thinking < 0 || x.Cached < 0 || x.Cost < 0) return null;
                }
                return items;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (FormatException) { return null; }
            catch (OverflowException) { return null; }
        }

        static bool Covers(List<Meter> newer, List<Meter> older)
        {
            var index = newer.ToDictionary(x => x.Day + "/" + x.Model);
            foreach (var old in older)
            {
                Meter next;
                if (!index.TryGetValue(old.Day + "/" + old.Model, out next) ||
                    next.Calls < old.Calls || next.Unknown < old.Unknown || next.Input < old.Input ||
                    next.Output < old.Output || next.Cached < old.Cached || next.Thinking < old.Thinking ||
                    next.Cost < old.Cost) return false;
            }
            return true;
        }

        static void Archive(string path)
        {
            File.Copy(path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
        }

        void Publish()
        {
            try
            {
                LocalFile.Publish(file + ".tmp", file);
                pending = false;
                StorageWarning = null;
            }
            catch (Exception e)
            {
                StorageWarning = "用量主文件更新失败，已保留临时记录，将在下次写入或启动时重试。" + ErrorCode(e);
            }
        }

        static string ErrorCode(Exception error)
        {
            var win32 = error as System.ComponentModel.Win32Exception;
            return win32 != null ? "（Windows " + win32.NativeErrorCode + "）" : "（0x" + error.HResult.ToString("X8") + "）";
        }

        static long Count(object data, string field)
        {
            var n = Gemini.Field(data, field);
            return n == null ? 0 : Math.Max(0, Convert.ToInt64(n, CultureInfo.InvariantCulture));
        }

        public void Record(string model, object metadata, DateTime now)
        {
            var item = new Meter { Day = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Model = model, Calls = 1 };
            try
            {
                long input = Count(metadata, "promptTokenCount");
                long cached = Count(metadata, "cachedContentTokenCount");
                long thinking = Count(metadata, "thoughtsTokenCount");
                long output = Count(metadata, "candidatesTokenCount") + thinking;
                long total = Count(metadata, "totalTokenCount");
                if (total > input && output == 0 && Count(metadata, "toolUsePromptTokenCount") == 0)
                    output = total - input;
                item.Input = input;
                item.Cached = cached;
                item.Thinking = thinking;
                item.Output = output;
                var rate = Rate.Find(model);
                if (rate == null || input == 0 || cached > input || (output == 0 && total != input) ||
                    Count(metadata, "toolUsePromptTokenCount") > 0) item.Unknown = 1;
                else item.Cost = rate.Estimate(input, cached, output);
            }
            catch { item.Unknown = 1; }
            lock (sync)
            {
                var row = rows.FirstOrDefault(x => x.Day == item.Day && x.Model == item.Model);
                if (row == null) rows.Add(item);
                else row.Add(item);
                if (file != null && !unreadable)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(file));
                        if (pending) Publish();
                        if (!pending)
                        {
                            LocalFile.Write(file + ".tmp", Encoding.UTF8.GetBytes(json.Serialize(rows)));
                            pending = true;
                            Publish();
                        }
                        else StorageWarning = "上次用量记录仍未写入主文件，后续记录暂存于内存。";
                    }
                    catch (Exception e) { StorageWarning = "用量写入失败，新记录暂存于内存。" + ErrorCode(e); }
                }
            }
            var changed = Changed;
            if (changed != null) changed();
        }

        public List<Meter> Summary(string prefix)
        {
            lock (sync)
            {
                var output = new List<Meter>();
                foreach (var row in rows.Where(x => x.Day.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    var group = output.FirstOrDefault(x => x.Model == row.Model);
                    if (group == null) { group = new Meter { Model = row.Model }; output.Add(group); }
                    group.Add(row);
                }
                return output.OrderByDescending(x => x.Cost).ToList();
            }
        }
        public static Meter Total(IEnumerable<Meter> entries)
        {
            var total = new Meter();
            foreach (var item in entries) total.Add(item);
            return total;
        }
    }
}
