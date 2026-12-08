using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using static Blurt.Native;

namespace Blurt
{
    /// <summary>Types text into the active window: clipboard + Ctrl+V, then puts the old clipboard back.</summary>
    static class Paster
    {
        const ushort VK_CONTROL = 0x11, VK_V = 0x56;

        /// <summary>Copy of the current clipboard (call on the UI thread, ideally while recognition runs).</summary>
        public static DataObject Save()
        {
            try
            {
                var cur = Clipboard.GetDataObject();
                if (cur == null) return null;
                var copy = new DataObject();
                foreach (var f in cur.GetFormats(false))
                {
                    try { var d = cur.GetData(f, false); if (d != null) copy.SetData(f, false, d); } catch { }
                }
                return copy;
            }
            catch { return null; }
        }

        public static void Paste(string text, DataObject saved)
        {
            var o = new DataObject();
            o.SetData(DataFormats.UnicodeText, false, text);
            // keep dictations out of Windows clipboard history / cloud clipboard
            o.SetData("ExcludeClipboardContentFromMonitorProcessing", false, new MemoryStream(new byte[4]));
            o.SetData("CanIncludeInClipboardHistory", false, new MemoryStream(new byte[4]));
            Clipboard.SetDataObject(o, false, 5, 20);
            uint seq = GetClipboardSequenceNumber();

            var keys = new[] { Key(VK_CONTROL, false), Key(VK_V, false), Key(VK_V, true), Key(VK_CONTROL, true) };
            SendInput((uint)keys.Length, keys, Marshal.SizeOf<INPUT>());

            // the target app reads the clipboard asynchronously: restore a moment later,
            // and only if nobody copied something new in the meantime
            var t = new Timer { Interval = 300 };
            t.Tick += (s, e) =>
            {
                t.Dispose();
                if (GetClipboardSequenceNumber() != seq) return;
                try { if (saved != null) Clipboard.SetDataObject(saved, true, 5, 20); else Clipboard.Clear(); } catch { }
            };
            t.Start();
        }
    }
}
