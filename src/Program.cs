using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace Blurt
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            Native.FullSpeed();
            if (args.Length > 0 && args[0] == "--transcribe") return Transcribe(args.Skip(1).ToArray());
            if (args.Length > 0 && args[0] == "--selftest") return SelfTest(args.Skip(1).ToArray());
            if (args.Length > 0 && args[0] == "--mictest") return MicTest(args.Skip(1).ToArray());

            using (var single = new Mutex(true, @"Local\Blurt.SingleInstance", out bool first))
            {
                if (!first) { MessageBox.Show("Blurt is already running – look for its icon in the tray.", "Blurt"); return 0; }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Write("crash: " + e.Exception);
                using (var app = new App()) Application.Run(app);
            }
            return 0;
        }

        static TextWriter Out(string[] args)
        {
            int i = Array.IndexOf(args, "--out");
            if (i >= 0 && i + 1 < args.Length) return new StreamWriter(args[i + 1]) { AutoFlush = true };
            Native.AttachConsole(-1);
            return new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        }

        /// <summary>Blurt.exe --transcribe a.wav [b.wav …] [--threads N] [--out result.txt] – prints text + timings.</summary>
        static int Transcribe(string[] args)
        {
            using (var o = Out(args))
            {
                try
                {
                    if (!Engine.Installed) { o.WriteLine("installing…"); Engine.Install((p, w) => { }, CancellationToken.None); }
                    using (var e = new Engine())
                    {
                        int t = Array.IndexOf(args, "--threads");
                        if (t >= 0) e.Threads = int.Parse(args[t + 1]);
                        var sw = Stopwatch.StartNew();
                        e.Load();
                        o.WriteLine($"load+warmup: {sw.ElapsedMilliseconds} ms");
                        for (int i = 0; i < args.Length; i++)
                        {
                            if (args[i] == "--threads" || args[i] == "--out") { i++; continue; }
                            var wav = Audio.ReadWav(args[i]);
                            var text = e.Transcribe(wav, out long ms);
                            o.WriteLine($"[{wav.Length / 16000.0:0.0}s audio, {ms} ms] {text}");
                        }
                    }
                    return 0;
                }
                catch (Exception ex) { o.WriteLine("ERROR: " + ex); return 1; }
            }
        }

        /// <summary>Blurt.exe --mictest – records 1.5 s from the default microphone and prints length + level.</summary>
        static int MicTest(string[] args)
        {
            using (var o = Out(args))
            {
                try
                {
                    var r = new MicRecorder();
                    var sw = Stopwatch.StartNew();
                    r.Start();
                    long open = sw.ElapsedMilliseconds;
                    Thread.Sleep(1500);
                    sw.Restart();
                    var s = r.Stop();
                    float peak = s.Length == 0 ? 0 : s.Max(x => Math.Abs(x));
                    o.WriteLine($"open {open} ms, stop {sw.ElapsedMilliseconds} ms, {s.Length} samples ({s.Length / 16000.0:0.00} s), peak {peak:0.000}");
                    return s.Length > 16000 ? 0 : 1;
                }
                catch (Exception ex) { o.WriteLine("ERROR: " + ex.Message); return 1; }
            }
        }

        /// <summary>
        /// End-to-end test without touching the real keyboard or microphone:
        /// fake mic (WAV) → injected F24 hold → recognition → Ctrl+V into a test text box → clipboard restored.
        /// Blurt.exe --selftest file.wav [--out result.txt]   (needs BLURT_FAKE_MIC=file.wav)
        /// </summary>
        static int SelfTest(string[] args)
        {
            var o = Out(args);
            const int F24 = 0x87;
            var wavLen = Audio.ReadWav(Environment.GetEnvironmentVariable("BLURT_FAKE_MIC")).Length / 16000.0;
            Application.EnableVisualStyles();
            var form = new Form { Text = "Blurt self-test", Width = 700, Height = 160, TopMost = true, StartPosition = FormStartPosition.CenterScreen };
            var box = new TextBox { Dock = DockStyle.Fill, Multiline = true, Font = new System.Drawing.Font("Segoe UI", 11) };
            form.Controls.Add(box);
            Paster.Diagnose = true;
            box.KeyDown += (s, e) => Log.Write($"selftest box key: {e.KeyCode} ctrl={e.Control}");
            box.TextChanged += (s, e) => Log.Write($"selftest box text: {box.Text}");
            Log.Write($"selftest form handle {(form.IsHandleCreated ? form.Handle : IntPtr.Zero)}");
            const string marker = "BLURT-CLIPBOARD-MARKER";
            int exit = 1;
            IntPtr previous = Native.GetForegroundWindow();
            int mi = Array.IndexOf(args, "--mode");
            var mode = mi >= 0 ? (Trigger)Enum.Parse(typeof(Trigger), args[mi + 1], true) : Trigger.Hold;
            o.WriteLine($"mode: {mode}");
            var app = new App(test: true, testKey: F24, testMode: mode);
            var watchdog = new System.Windows.Forms.Timer { Interval = 60000 };
            watchdog.Tick += (s, e) => { o.WriteLine("FAIL: timeout"); app.ExitThread(); };

            app.Pasted += (text, ms) =>
            {
                var t = new System.Windows.Forms.Timer { Interval = 700 }; // after clipboard restore
                t.Tick += (s, e) =>
                {
                    t.Stop();
                    string clip = Clipboard.ContainsText() ? Clipboard.GetText() : "(none)";
                    o.WriteLine($"foreground now: {Native.GetForegroundWindow()} (form {form.Handle}), box focused {box.Focused}");
                    o.WriteLine($"recognized: {text}");
                    o.WriteLine($"textbox:    {box.Text}");
                    o.WriteLine($"release-to-text: {ms} ms");
                    o.WriteLine($"clipboard restored: {clip == marker}");
                    exit = box.Text.Trim() == text.Trim() && text.Length > 0 && clip == marker ? 0 : 1;
                    o.WriteLine(exit == 0 ? "PASS" : "FAIL");
                    app.ExitThread();
                };
                t.Start();
            };

            form.Shown += (s, e) =>
            {
                Clipboard.SetText(marker);
                // wait for the engine (download on first run), then "hold" F24 for the length of the WAV
                var poll = new System.Windows.Forms.Timer { Interval = 300 };
                poll.Tick += (s2, e2) =>
                {
                    if (!Engine.Installed) return;
                    poll.Stop();
                    watchdog.Start();
                    // take focus without pressing keys (an Alt tap would put the window into menu mode)
                    Native.ForceForeground(form.Handle);
                    box.Focus();
                    o.WriteLine($"focus ok: {Native.GetForegroundWindow() == form.Handle} (form {form.Handle}, box focused {box.Focused})");
                    // Hold: press … release.  Tap: tap … tap.  Double-tap: tap tap … tap.
                    int size = System.Runtime.InteropServices.Marshal.SizeOf<Native.INPUT>();
                    void Press(bool up) => Native.SendInput(1, new[] { new Native.INPUT { type = 1, ki = new Native.KEYBDINPUT { vk = F24, flags = up ? Native.KEYEVENTF_KEYUP : 0 } } }, size);
                    void Tap() { Press(false); Thread.Sleep(40); Press(true); }
                    if (mode == Trigger.Hold) Press(false);
                    else if (mode == Trigger.Tap) Tap();
                    else { Tap(); Thread.Sleep(120); Tap(); }
                    var up = new System.Windows.Forms.Timer { Interval = (int)(wavLen * 1000) + 200 };
                    up.Tick += (s3, e3) =>
                    {
                        up.Stop();
                        if (mode == Trigger.Hold) Press(true); else Tap();
                    };
                    up.Start();
                };
                poll.Start();
            };
            form.Show();
            Application.Run(app);
            form.Close();
            if (previous != IntPtr.Zero) Native.SetForegroundWindow(previous);
            o.Dispose();
            return exit;
        }
    }
}
