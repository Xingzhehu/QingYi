using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace QingYi
{
    // Use real HGLOBAL buffers but never read or change the desktop clipboard.
    internal sealed class ClipboardChecks : SelectionCopy.IClipboard, IDisposable
    {
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr handle);
        readonly Dictionary<uint, IntPtr> data = new Dictionary<uint, IntPtr>();
        bool locked;
        public uint Sequence { get; private set; }
        public int Writer { get; private set; }
        public bool Open(int timeout) { Check(!locked); return locked = true; }
        public void Close() { Check(locked); locked = false; }
        public IEnumerable<uint> Formats() { Check(locked); return data.Keys; }
        public IntPtr Get(uint format) { Check(locked); return data.ContainsKey(format) ? data[format] : IntPtr.Zero; }
        public bool Clear() { Check(locked); Dispose(); ++Sequence; return true; }
        public bool Put(uint format, IntPtr value) { Check(locked); data.Add(format,value); ++Sequence; return true; }
        public void Dispose()
        {
            foreach (var handle in data.Values) GlobalFree(handle);
            data.Clear();
        }

        static void Check(bool ok)
        {
            if (!ok) throw new Exception("Clipboard transaction check failed");
        }

        bool Copy(string text, int writer = 81, uint format = 13)
        {
            Check(!locked);
            Dispose();
            if (text != null) data[format] = Marshal.StringToHGlobalUni(text);
            Writer = writer;
            ++Sequence;
            return true;
        }

        void Verify(string original, uint format = 13)
        {
            Check(!locked && data.ContainsKey(format));
            var handle = data[format];
            var value = GlobalLock(handle);
            try { Check(value != IntPtr.Zero && Marshal.PtrToStringUni(value) == original); }
            finally { GlobalUnlock(handle); }
        }

        void ExpectFailure(Func<bool> send)
        {
            try { SelectionCopy.Exchange(this, 81, () => true, send); }
            catch (Notice) { Check(!locked); return; }
            throw new Exception("Expected a copy failure");
        }

        public static void Run()
        {
            using (var clip = new ClipboardChecks())
            {
                const string sample = "distillation [1]\r\n下一行";
                Check(SelectionCopy.Exchange(clip,81,() => true,() => clip.Copy(sample)) == sample);
                Check(clip.data.Count == 0 && !clip.locked);
                clip.Copy("previous");
                clip.data.Add(7,Marshal.StringToHGlobalUni("extra format"));
                Check(SelectionCopy.Exchange(clip,81,() => true,() => clip.Copy(sample)) == sample);
                clip.Verify("previous");
                clip.Verify("extra format",7);
                clip.ExpectFailure(() => false);
                clip.ExpectFailure(() => true); // Copy ignored. No sequence change.
                clip.ExpectFailure(() => clip.Copy("not Unicode",81,8));
                clip.Verify("previous");
                clip.Verify("extra format",7);
                Check(SelectionCopy.Exchange(clip,81,() => true,() => clip.Copy("previous")) == "previous");
                clip.Verify("previous");
                Check(SelectionCopy.Exchange(clip,81,() => true,() => clip.Copy("newer user copy",93)) == null);
                clip.Verify("newer user copy");
                Check(SelectionCopy.Exchange(clip,81,() => clip.Copy("new before send",93),
                    () => { throw new Exception("Must not send a copy here"); }) == null);
                clip.Verify("new before send");
                clip.Copy("private",81,0x200);
                clip.ExpectFailure(() => { throw new Exception("Unsafe clipboard must be left alone"); });
                clip.Verify("private",0x200);
            }
            Console.WriteLine("Selection copy, restoration, unsupported data, timeout and concurrent copy OK");
        }
    }
}
