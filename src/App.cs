using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Blurt
{
    /// <summary>Tray app: hold the hotkey, talk, release – the text is typed into the active window.</summary>
    sealed class App : ApplicationContext
    {
        public static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        const int UnloadAfterSec = 120;

        readonly Engine engine = new Engine();
        readonly Overlay overlay = new Overlay();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ToolStripMenuItem header = new ToolStripMenuItem { Enabled = false };
        readonly System.Windows.Forms.Timer showTimer = new System.Windows.Forms.Timer { Interval = 200 };
        readonly System.Windows.Forms.Timer idleTimer = new System.Windows.Forms.Timer { Interval = 15000 };
        readonly Hotkey hotkey;
        readonly IRecorder recorder;
        readonly bool test;
        bool recording, installing;
        int busy;
        double installProgress;
        Task loading = Task.CompletedTask;
        Stopwatch releasedAt;
        readonly Stopwatch recordStart = new Stopwatch();

        /// <summary>Self-test hook: (text, ms from release to paste).</summary>
        public event Action<string, long> Pasted;

        public App(bool test = false, int testKey = 0, Trigger testMode = Trigger.Hold)
        {
            this.test = test;
            var fake = Environment.GetEnvironmentVariable("BLURT_FAKE_MIC");
            recorder = string.IsNullOrEmpty(fake) ? (IRecorder)new MicRecorder() : new WavRecorder(fake);
            engine.Threads = Settings.Int("threads", 0);

            hotkey = new Hotkey(test ? testKey : Settings.Int("hotkey", 0xA3 /* Right Ctrl */), test ? testMode : (Trigger)Settings.Int("trigger", 0)) { AcceptInjected = test };
            hotkey.Pressed += OnPressed;
            hotkey.Released += OnReleased;
            hotkey.Cancelled += OnCancelled;

            showTimer.Tick += (s, e) =>
            {
                showTimer.Stop();
                if (!recording) return;
                overlay.Recording(() => recorder.Level);
                // the model is only loaded when it is needed – in parallel while you talk
                if (!engine.Loaded && loading.IsCompleted) loading = Task.Run(() => engine.Load());
            };
            idleTimer.Tick += (s, e) =>
            {
                if (recording && recordStart.Elapsed.TotalMinutes >= 5) { hotkey.Active = false; OnReleased(); }
                if (engine.Loaded && busy == 0 && !recording && loading.IsCompleted && (DateTime.UtcNow - engine.LastUse).TotalSeconds > UnloadAfterSec)
                {
                    engine.Unload();
                    Native.Trim();
                }
            };
            idleTimer.Start();

            if (!test) BuildTray();
            if (!Engine.Installed) Install();
            Native.Trim();
        }

        void BuildTray()
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("blurt.ico")) tray.Icon = new Icon(s, SystemInformation.SmallIconSize);
            var menu = new ContextMenuStrip();
            var autostart = new ToolStripMenuItem("Start with Windows") { Checked = Autostart };
            autostart.Click += (s, e) => { Autostart = !Autostart; autostart.Checked = Autostart; };
            menu.Items.Add(header);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Set hotkey…", null, (s, e) => SetHotkey());
            var modes = new ToolStripMenuItem("Trigger");
            foreach (var (m, label) in new[] { (Trigger.Hold, "Hold to talk"), (Trigger.Tap, "Tap to start / stop"), (Trigger.DoubleTap, "Double-tap to start, tap to stop") })
            {
                var item = new ToolStripMenuItem(label) { Checked = hotkey.Mode == m };
                item.Click += (s, e) =>
                {
                    hotkey.Mode = m; Settings.Set("trigger", ((int)m).ToString());
                    foreach (ToolStripMenuItem i in modes.DropDownItems) i.Checked = i == item;
                    UpdateStatus();
                };
                modes.DropDownItems.Add(item);
            }
            menu.Items.Add(modes);
            menu.Items.Add(autostart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit", null, (s, e) => ExitThread());
            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(tray, null); };
            UpdateStatus();
            tray.Visible = true;
        }

        void UpdateStatus()
        {
            if (test) return;
            string how = HowTo();
            header.Text = installing ? $"Downloading speech model… {installProgress:P0}" : how;
            var tip = installing ? $"Blurt – downloading {installProgress:P0}" : "Blurt – " + how;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        string HowTo()
        {
            string key = Hotkey.Name(hotkey.Key);
            return hotkey.Mode == Trigger.Hold ? $"Hold {key} and talk" : hotkey.Mode == Trigger.Tap ? $"Tap {key} to talk" : $"Double-tap {key} to talk";
        }

        void SetHotkey()
        {
            overlay.Message("Press the key you want to use for dictation  (Esc = cancel)");
            hotkey.CaptureNext(vk =>
            {
                if (vk != 0)
                {
                    hotkey.Key = vk;
                    Settings.Set("hotkey", vk.ToString());
                }
                overlay.Message($"Hotkey: {Hotkey.Name(hotkey.Key)}", 1500);
                UpdateStatus();
            });
        }

        // ---------- first start: download engine + model ----------
        void Install()
        {
            if (installing) return;
            installing = true;
            if (!test) tray.ShowBalloonTip(5000, "Blurt", "Downloading the speech model once (≈ 680 MB). Everything runs locally on your PC afterwards.", ToolTipIcon.Info);
            var ui = SynchronizationContext.Current;
            long last = 0;
            Task.Run(() =>
            {
                try
                {
                    Engine.Install((p, what) =>
                    {
                        installProgress = p;
                        if (Environment.TickCount - last > 500) { last = Environment.TickCount; ui.Post(_ => UpdateStatus(), null); }
                    }, CancellationToken.None);
                    ui.Post(_ =>
                    {
                        installing = false; UpdateStatus();
                        Log.Write("install complete");
                        if (!test) tray.ShowBalloonTip(5000, "Blurt is ready", HowTo() + " – the text appears where your cursor is.", ToolTipIcon.Info);
                    }, null);
                }
                catch (Exception ex)
                {
                    Log.Write("install failed: " + ex.Message);
                    ui.Post(_ =>
                    {
                        installing = false; UpdateStatus();
                        if (!test) tray.ShowBalloonTip(8000, "Blurt – download failed", ex.Message + " Press the hotkey to try again.", ToolTipIcon.Error);
                    }, null);
                }
            });
        }

        // ---------- hotkey ----------
        void OnPressed()
        {
            if (!Engine.Installed)
            {
                if (!installing) Install();
                hotkey.Active = false;
                overlay.Message($"Getting ready… {installProgress:P0}", 1500);
                return;
            }
            try
            {
                recorder.Start();
                recording = true;
                recordStart.Restart();
                showTimer.Start();
            }
            catch (Exception ex)
            {
                recording = false; hotkey.Active = false;
                overlay.Message(ex.Message, 2500);
            }
        }

        void OnCancelled()
        {
            showTimer.Stop();
            if (!recording) return;
            recording = false;
            recorder.Cancel();
            overlay.Hide2();
        }

        void OnReleased()
        {
            showTimer.Stop();
            if (!recording) return;
            recording = false;
            releasedAt = Stopwatch.StartNew();
            var samples = recorder.Stop();
            overlay.Working();
            var saved = Paster.Save(); // while the model works
            Interlocked.Increment(ref busy);
            var ui = SynchronizationContext.Current;
            var start = releasedAt;
            Task.Run(() =>
            {
                string text = null, error = null; long ms = 0;
                try { loading.Wait(); } catch { }
                try { text = engine.Transcribe(samples, out ms); }
                catch (Exception ex) { error = ex.Message; Log.Write("error: " + ex); }
                ui.Post(_ =>
                {
                    Interlocked.Decrement(ref busy);
                    if (error != null) { overlay.Message(error, 3500); return; }
                    if (string.IsNullOrEmpty(text)) { overlay.Message("Didn't catch that", 900); return; }
                    overlay.Hide2();
                    Paster.Paste(text, saved);
                    long total = start.ElapsedMilliseconds;
                    Log.Write($"dictation {samples.Length / (double)Audio.Rate:0.0}s audio -> recognition {ms} ms, release-to-text {total} ms, {text.Length} chars");
                    Pasted?.Invoke(text, total);
                }, null);
            });
        }

        // ---------- autostart ----------
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static bool Autostart
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k?.GetValue("Blurt") != null; }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("Blurt", $"\"{Application.ExecutablePath}\"");
                    else k.DeleteValue("Blurt", false);
                }
            }
        }

        protected override void ExitThreadCore()
        {
            hotkey.Dispose();
            recorder.Cancel();
            tray.Visible = false;
            tray.Dispose();
            overlay.Dispose();
            engine.Dispose();
            base.ExitThreadCore();
        }
    }

    /// <summary>Tiny key=value settings file next to the model.</summary>
    static class Settings
    {
        static string[] Lines() => File.Exists(Paths.Settings) ? File.ReadAllLines(Paths.Settings) : new string[0];
        public static int Int(string key, int def)
        {
            var l = Lines().FirstOrDefault(x => x.StartsWith(key + "="));
            return l != null && int.TryParse(l.Substring(key.Length + 1), out var v) ? v : def;
        }
        public static void Set(string key, string value)
        {
            Directory.CreateDirectory(Paths.Data);
            var l = Lines().Where(x => !x.StartsWith(key + "=")).Concat(new[] { key + "=" + value });
            File.WriteAllLines(Paths.Settings, l);
        }
    }
}
