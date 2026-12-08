using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using static Blurt.Native;

namespace Blurt
{
    enum Trigger { Hold, Tap, DoubleTap }

    /// <summary>
    /// The dictation key, via a low-level keyboard hook.
    /// Hold:      hold to talk, release to finish. A short tap is passed on as a normal key press.
    /// Tap:       tap to start, tap again to finish. The key is reserved for Blurt.
    /// DoubleTap: double-tap to start, tap to finish. Otherwise the key works as usual.
    /// The key presses Blurt uses never reach Windows (no auto-repeat while holding Tab, for example),
    /// and pressing another key together with it turns it back into a normal key (Right Ctrl + C still works).
    /// Esc cancels a running dictation.
    /// </summary>
    sealed class Hotkey : IDisposable
    {
        const int TapMs = 250, DoubleTapMs = 400, VK_ESCAPE = 0x1B;
        readonly HookProc proc;
        readonly SynchronizationContext ui;
        IntPtr hook;
        bool down, swallowed, passThrough, startedByThisPress;
        int swallowUpOf;
        readonly Stopwatch held = new Stopwatch();
        readonly Stopwatch sinceTap = new Stopwatch();

        public int Key { get; set; }
        public Trigger Mode { get; set; }
        /// <summary>A dictation is running (set false by the app when it ends on its own).</summary>
        public bool Active { get; set; }
        public bool AcceptInjected { get; set; } // self-test only
        public event Action Pressed, Released, Cancelled;
        Action<int> capture;

        public Hotkey(int vk, Trigger mode)
        {
            Key = vk; Mode = mode;
            ui = SynchronizationContext.Current;
            proc = Callback;
            hook = SetWindowsHookEx(WH_KEYBOARD_LL, proc, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) throw new InvalidOperationException("Could not install the keyboard hook.");
        }

        /// <summary>The next key pressed becomes the new hotkey (Esc = keep the old one).</summary>
        public void CaptureNext(Action<int> done) => capture = done;

        void Post(Action a) { if (a != null) ui.Post(_ => a(), null); }
        void Start() { Active = true; startedByThisPress = true; Post(Pressed); }
        void Stop() { Active = false; Post(Released); }
        void Cancel() { Active = false; Post(Cancelled); }
        static void SendKeys(params INPUT[] keys) => SendInput((uint)keys.Length, keys, Marshal.SizeOf<INPUT>());

        IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code < 0) return CallNextHookEx(hook, code, wParam, lParam);
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int msg = (int)wParam, vk = k.vkCode;
            bool isDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN, isUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;
            if (k.extra == Marker || ((k.flags & LLKHF_INJECTED) != 0 && !AcceptInjected)) return CallNextHookEx(hook, code, wParam, lParam);
            var block = (IntPtr)1;
            IntPtr Pass() => CallNextHookEx(hook, code, wParam, lParam);

            if (capture != null && isDown)
            {
                var c = capture; capture = null;
                Post(() => c(vk == VK_ESCAPE ? 0 : vk));
                swallowUpOf = vk;
                return block;
            }
            if (isUp && vk == swallowUpOf) { swallowUpOf = 0; return block; }

            if (vk == Key)
            {
                if (isDown)
                {
                    if (down) return swallowed && !passThrough ? block : Pass(); // auto-repeat
                    down = true; passThrough = false; startedByThisPress = false;
                    held.Restart();
                    switch (Mode)
                    {
                        case Trigger.Hold:
                            Start(); swallowed = true; break;
                        case Trigger.Tap:
                            if (Active) Stop(); else Start();
                            swallowed = true; break;
                        default: // DoubleTap
                            if (Active) { Stop(); swallowed = true; }
                            else if (sinceTap.IsRunning && sinceTap.ElapsedMilliseconds < DoubleTapMs) { sinceTap.Reset(); Start(); swallowed = true; }
                            else swallowed = false; // normal key press – may be the first of a double tap
                            break;
                    }
                    return swallowed ? block : Pass();
                }
                if (isUp && down)
                {
                    down = false;
                    if (!swallowed || passThrough)
                    {
                        if (!swallowed && held.ElapsedMilliseconds < TapMs) sinceTap.Restart();
                        return Pass();
                    }
                    if (Mode == Trigger.Hold && Active)
                    {
                        if (held.ElapsedMilliseconds < TapMs)
                        {
                            // just a tap: no dictation, give Windows its key press back
                            Cancel();
                            Post(() => SendKeys(Native.Key((ushort)vk, false), Native.Key((ushort)vk, true)));
                        }
                        else Stop();
                    }
                    return block;
                }
                return Pass();
            }

            if (isDown && Active && vk == VK_ESCAPE) { Cancel(); swallowUpOf = vk; return block; }

            if (isDown && down && swallowed && !passThrough && startedByThisPress)
            {
                // a shortcut like Right Ctrl + C: no dictation, the hotkey becomes a normal key again
                passThrough = true;
                Cancel();
                int hk = Key;
                Post(() => SendKeys(Native.Key((ushort)hk, false), Native.Key((ushort)vk, false)));
                return block;
            }
            return Pass();
        }

        public void Dispose()
        {
            if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
        }

        public static string Name(int vk)
        {
            switch (vk)
            {
                case 0xA3: return "Right Ctrl";
                case 0xA2: return "Left Ctrl";
                case 0xA1: return "Right Shift";
                case 0xA0: return "Left Shift";
                case 0xA5: return "Right Alt";
                case 0xA4: return "Left Alt";
                case 0x5B: return "Left Win";
                case 0x5C: return "Right Win";
                case 0x14: return "Caps Lock";
                case 0x09: return "Tab";
                case 0x20: return "Space";
                case 0x2D: return "Insert";
                case 0x91: return "Scroll Lock";
                case 0x13: return "Pause";
                case 0x5D: return "Menu";
            }
            var s = ((System.Windows.Forms.Keys)vk).ToString();
            return s.StartsWith("Oem") ? "key " + vk : s;
        }
    }
}
