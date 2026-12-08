using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;
using static Blurt.Native;

namespace Blurt
{
    /// <summary>Small click-through pill at the bottom of the screen. Never takes focus.</summary>
    sealed class Overlay : Form
    {
        public enum Mode { Hidden, Recording, Working, Message }
        Mode mode = Mode.Hidden;
        string text = "";
        Func<float> level = () => 0;
        readonly Timer anim = new Timer { Interval = 33 };
        readonly Timer hide = new Timer();
        float smooth;
        int tick;

        public Overlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            anim.Tick += (s, e) => { tick++; Draw(); };
            hide.Tick += (s, e) => { hide.Stop(); Set(Mode.Hidden); };
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // layered | transparent (click-through) | toolwindow | topmost | noactivate
                cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8 | 0x8000000;
                return cp;
            }
        }

        public void Recording(Func<float> lvl) { level = lvl; Set(Mode.Recording); }
        public void Working() => Set(Mode.Working);
        public void Message(string msg, int ms = 0)
        {
            text = msg; Set(Mode.Message);
            hide.Stop();
            if (ms > 0) { hide.Interval = ms; hide.Start(); }
        }
        public void Hide2() => Set(Mode.Hidden);

        void Set(Mode m)
        {
            if (m != Mode.Message) hide.Stop();
            mode = m;
            if (m == Mode.Hidden) { anim.Stop(); if (Visible) Hide(); return; }
            if (!IsHandleCreated) CreateHandle();
            Draw();
            if (!Visible) { ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */); }
            SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x13 /* NOSIZE|NOMOVE|NOACTIVATE */);
            anim.Start();
        }

        void Draw()
        {
            if (mode == Mode.Hidden || !IsHandleCreated) return;
            float dpi = DeviceDpi / 96f;
            Font font = null;
            int w, h = (int)(30 * dpi);
            if (mode == Mode.Message)
            {
                font = new Font("Segoe UI", 9.5f * dpi, FontStyle.Regular, GraphicsUnit.Pixel);
                using (var g0 = Graphics.FromHwnd(IntPtr.Zero)) w = (int)(g0.MeasureString(text, font).Width + 28 * dpi);
            }
            else w = (int)(72 * dpi);

            var scr = Screen.FromPoint(Cursor.Position).WorkingArea;
            int x = scr.Left + (scr.Width - w) / 2, y = scr.Bottom - h - (int)(28 * dpi);

            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    using (var path = Pill(new RectangleF(0.5f, 0.5f, w - 1, h - 1)))
                    using (var bg = new SolidBrush(Color.FromArgb(235, 22, 22, 28)))
                    using (var edge = new Pen(Color.FromArgb(70, 255, 255, 255), 1))
                    {
                        g.FillPath(bg, path);
                        g.DrawPath(edge, path);
                    }
                    float cy = h / 2f;
                    if (mode == Mode.Recording)
                    {
                        smooth += (level() - smooth) * 0.35f;
                        float pulse = 0.75f + 0.25f * (float)Math.Sin(tick * 0.2);
                        float r = 4.5f * dpi;
                        using (var red = new SolidBrush(Color.FromArgb((int)(255 * pulse), 255, 72, 88)))
                            g.FillEllipse(red, 13 * dpi - r, cy - r, r * 2, r * 2);
                        using (var bar = new SolidBrush(Color.FromArgb(230, 255, 255, 255)))
                        {
                            for (int i = 0; i < 5; i++)
                            {
                                float wave = 0.55f + 0.45f * (float)Math.Sin(tick * 0.45 + i * 1.3);
                                float bh = Math.Max(3 * dpi, Math.Min(h - 12 * dpi, (h - 12 * dpi) * smooth * wave * 1.6f));
                                float bx = 27 * dpi + i * 7 * dpi;
                                using (var bp = Pill(new RectangleF(bx, cy - bh / 2, 3.5f * dpi, bh))) g.FillPath(bar, bp);
                            }
                        }
                    }
                    else if (mode == Mode.Working)
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            float a = 0.35f + 0.65f * Math.Max(0, (float)Math.Sin(tick * 0.25 - i * 0.9));
                            float r = 3.2f * dpi;
                            using (var b = new SolidBrush(Color.FromArgb((int)(255 * a), 140, 170, 255)))
                                g.FillEllipse(b, w / 2f + (i - 1) * 12 * dpi - r, cy - r, r * 2, r * 2);
                        }
                    }
                    else
                    {
                        using (var b = new SolidBrush(Color.FromArgb(240, 240, 240, 245)))
                        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                            g.DrawString(text, font, b, new RectangleF(0, 0, w, h), sf);
                    }
                }
                font?.Dispose();
                Push(bmp, x, y);
            }
        }

        static GraphicsPath Pill(RectangleF r)
        {
            var p = new GraphicsPath();
            float d = Math.Min(r.Width, r.Height);
            if (d <= 0) return p;
            p.AddArc(r.X, r.Y, d, d, 90, 180);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 180);
            p.CloseFigure();
            return p;
        }

        void Push(Bitmap bmp, int x, int y)
        {
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
            IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hbmp);
            var size = new SIZE { cx = bmp.Width, cy = bmp.Height };
            var src = new POINT(); var dst = new POINT { x = x, y = y };
            var blend = new BLENDFUNCTION { op = 0, alpha = 255, format = 1 /* AC_SRC_ALPHA */ };
            UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
            SelectObject(mem, old); DeleteObject(hbmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
