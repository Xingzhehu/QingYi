using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace QingYi
{
    // Keep the old clipboard in native memory. Never deserialize it, convert
    // it to text, or pass it to the translation client.
    internal static class SelectionCopy
    {
        [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr window);
        [DllImport("user32.dll")] static extern bool CloseClipboard();
        [DllImport("user32.dll")] static extern bool EmptyClipboard();
        [DllImport("user32.dll")] static extern int CountClipboardFormats();
        [DllImport("user32.dll")] static extern uint EnumClipboardFormats(uint format);
        [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
        [DllImport("user32.dll")] static extern IntPtr SetClipboardData(uint format, IntPtr data);
        [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll", CharSet=CharSet.Unicode)]
        static extern int GetClipboardFormatName(uint format, StringBuilder name, int length);
        [DllImport("ole32.dll")] static extern IntPtr OleDuplicateData(IntPtr data, uint format, uint flags);
        [DllImport("ole32.dll")] static extern void ReleaseStgMedium(ref STGMEDIUM medium);
        [DllImport("gdi32.dll", CharSet=CharSet.Unicode)] static extern IntPtr CopyEnhMetaFile(IntPtr data, string file);
        [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr memory);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr memory);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr memory);
        [DllImport("user32.dll")] static extern uint SendInput(uint count, Input[] events, int size);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)]
        static extern int GetClassName(IntPtr window, StringBuilder name, int length);

        const uint Bitmap = 2, MetaFile = 3, Palette = 9, UnicodeText = 13, EnhancedMetaFile = 14;
        const string CannotBackup = "无法完整备份剪贴板，已取消复制。可用取词快捷键或截图翻译。";
        const string CannotCopy = "没有复制到选中文字，未发起翻译。请重新选择文字或使用截图翻译。";
        const string CannotRestore = "未能完整恢复原剪贴板，请检查剪贴板是否被其他软件占用。";
        static int busy;

        // Win64 INPUT contains an aligned union of KEYBDINPUT and MOUSEINPUT.
        [StructLayout(LayoutKind.Explicit, Size = 40)]
        struct Input
        {
            [FieldOffset(0)] public uint Type;
            [FieldOffset(8)] public ushort Key;
            [FieldOffset(12)] public uint Flags;
        }

        sealed class Item
        {
            public uint Format;
            public STGMEDIUM Data;
        }

        internal interface IClipboard
        {
            uint Sequence { get; }
            int Writer { get; }
            bool Open(int timeout);
            void Close();
            IEnumerable<uint> Formats();
            IntPtr Get(uint format);
            bool Clear();
            bool Put(uint format, IntPtr data);
        }

        sealed class WindowsClipboard : IClipboard
        {
            readonly IntPtr owner;
            public WindowsClipboard(IntPtr owner) { this.owner = owner; }
            public uint Sequence { get { return GetClipboardSequenceNumber(); } }
            public int Writer { get { return Native.Pid(GetClipboardOwner()); } }
            public bool Open(int timeout)
            {
                if (owner == IntPtr.Zero) return false;
                var watch = Stopwatch.StartNew();
                do
                {
                    if (OpenClipboard(owner)) return true;
                    Thread.Sleep(10);
                } while (watch.ElapsedMilliseconds < timeout);
                return false;
            }
            public void Close() { CloseClipboard(); }
            public IEnumerable<uint> Formats()
            {
                int count = CountClipboardFormats();
                var formats = new List<uint>();
                for (uint f = EnumClipboardFormats(0); f != 0; f = EnumClipboardFormats(f))
                    formats.Add(f);
                if (formats.Count < count) throw new Notice(CannotBackup);
                return formats;
            }
            public IntPtr Get(uint format) { return GetClipboardData(format); }
            public bool Clear() { return EmptyClipboard(); }
            public bool Put(uint format, IntPtr data) { return SetClipboardData(format, data) != IntPtr.Zero; }
        }

        sealed class Backup : IDisposable
        {
            readonly List<Item> items = new List<Item>();
            public uint Sequence { get; private set; }

            public void Capture(IClipboard clipboard)
            {
                if (!clipboard.Open(180)) throw new Notice(CannotBackup);
                try
                {
                    bool hasFormats = false;
                    foreach (uint format in clipboard.Formats())
                    {
                        hasFormats = true;
                        // OLE bookkeeping points to the previous owner's COM object.
                        // Restore the rendered formats, never those stale pointers.
                        if (format >= 0xC000)
                        {
                            var name = new StringBuilder(256);
                            GetClipboardFormatName(format, name, name.Capacity);
                            if (name.ToString() == "DataObject" || name.ToString() == "Ole Private Data") continue;
                        }
                        if (format == 0x80 || (format >= 0x200 && format <= 0x3FF))
                            throw new Notice(CannotBackup);
                        var data = clipboard.Get(format);
                        if (data == IntPtr.Zero) throw new Notice(CannotBackup);
                        uint type = format == 0x82 ? Bitmap : format == 0x83 ? MetaFile :
                            format == 0x8E ? EnhancedMetaFile : format;
                        var medium = new STGMEDIUM {
                            tymed = type == Bitmap || type == Palette ? TYMED.TYMED_GDI :
                                type == MetaFile ? TYMED.TYMED_MFPICT :
                                type == EnhancedMetaFile ? TYMED.TYMED_ENHMF : TYMED.TYMED_HGLOBAL,
                            unionmember = type == EnhancedMetaFile ? CopyEnhMetaFile(data, null) :
                                OleDuplicateData(data, type, 2)
                        };
                        if (medium.unionmember == IntPtr.Zero) throw new Notice(CannotBackup);
                        items.Add(new Item { Format = format, Data = medium });
                    }
                    if (hasFormats && items.Count == 0) throw new Notice(CannotBackup);
                    // Rendering delayed formats can itself advance the sequence.
                    Sequence = clipboard.Sequence;
                }
                finally { clipboard.Close(); }
            }

            // Caller still holds the clipboard lock used to read the new text.
            public void RestoreLocked(IClipboard clipboard)
            {
                if (!clipboard.Clear()) throw new Notice(CannotRestore);
                bool failed = false;
                foreach (var item in items)
                {
                    if (!clipboard.Put(item.Format, item.Data.unionmember)) failed = true;
                    else item.Data.unionmember = IntPtr.Zero; // ownership transferred to Windows
                }
                if (failed) throw new Notice(CannotRestore);
            }

            public void Dispose()
            {
                foreach (var item in items)
                    if (item.Data.unionmember != IntPtr.Zero) ReleaseStgMedium(ref item.Data);
                items.Clear();
            }
        }

        static Input Key(ushort key, bool up)
        {
            return new Input { Type = 1, Key = key, Flags = up ? 2u : 0u };
        }

        static bool SendCopy(IntPtr window)
        {
            // Ctrl+C interrupts console jobs. Use the copy shortcut there instead.
            var name = new StringBuilder(128);
            GetClassName(window, name, name.Capacity);
            ushort key = (ushort)(name.ToString() == "ConsoleWindowClass" ||
                name.ToString() == "CASCADIA_HOSTING_WINDOW_CLASS" ? 0x2D : 0x43);
            foreach (int modifier in new[] { 1, 2, 16, 17, 18, 91, 92, (int)key })
                if (Native.GetAsyncKeyState(modifier) < 0) return false;
            if (Native.GetForegroundWindow() != window) return false;
            var keys = new[] { Key(17,false), Key(key,false), Key(key,true), Key(17,true) };
            int size = Marshal.SizeOf(typeof(Input));
            uint sent = SendInput(4, keys, size);
            if (sent > 0 && sent < 4) SendInput(2, new[] { Key(key,true), Key(17,true) }, size);
            return sent >= 2;
        }

        static string ReadUnicode(IClipboard clipboard)
        {
            var data = clipboard.Get(UnicodeText);
            if (data == IntPtr.Zero) return null;
            int length = (int)Math.Min((ulong)Source.Limit + 1, GlobalSize(data).ToUInt64() / 2);
            var ptr = GlobalLock(data);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                int n = 0;
                while (n < length && Marshal.ReadInt16(ptr, n * 2) != 0) n++;
                return Marshal.PtrToStringUni(ptr, n);
            }
            finally { GlobalUnlock(data); }
        }

        internal static bool IsFresh(uint before, uint now, int target, int writer)
        {
            return now != before && target > 0 && writer == target;
        }

        // Once the copy shortcut has been sent, finish the transaction even if
        // the user dismisses the card or switches windows in the meantime.
        internal static string Exchange(IClipboard clipboard, int target, Func<bool> current, Func<bool> send)
        {
            using (var previous = new Backup())
            {
                previous.Capture(clipboard);
                if (!current() || clipboard.Sequence != previous.Sequence) return null;
                if (!send()) throw new Notice(CannotCopy);
                var watch = Stopwatch.StartNew();
                while (clipboard.Sequence == previous.Sequence)
                {
                    if (watch.ElapsedMilliseconds > 1100) throw new Notice(CannotCopy);
                    Thread.Sleep(8);
                }
                if (!clipboard.Open(1200)) throw new Notice(CannotRestore);
                try
                {
                    // Check the writer and restore under the same lock. Never
                    // overwrite a newer copy that came from another program.
                    if (!IsFresh(previous.Sequence, clipboard.Sequence, target, clipboard.Writer)) return null;
                    string result;
                    try { result = ReadUnicode(clipboard); }
                    finally { previous.RestoreLocked(clipboard); }
                    if (String.IsNullOrWhiteSpace(result)) throw new Notice(CannotCopy);
                    return result;
                }
                finally { clipboard.Close(); }
            }
        }

        public static Task<string> Read(IntPtr owner, IntPtr window, Func<bool> current)
        {
            return Task.Run(() => {
                if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return null;
                try
                {
                    int target = Native.Pid(window);
                    if (!current() || target == 0 || target == Native.Self ||
                        Native.GetForegroundWindow() != window) return null;
                    return Exchange(new WindowsClipboard(owner), target, current, () => SendCopy(window));
                }
                finally { Interlocked.Exchange(ref busy, 0); }
            });
        }
    }
}
