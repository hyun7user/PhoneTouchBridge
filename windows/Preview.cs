using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PhoneTouchBridge
{
    // The phone screen as seen from the emulator: the captured emulator image is laid out in
    // phone coordinates (band cut out, sides joined), ignored parts are hatched, and fingers on
    // the phone are drawn live. Drag to move the band, mouse wheel to change its width.
    internal sealed class PhonePreview : Control
    {
        private MapResult map;
        private Bitmap capture;
        private Contact[] contacts = new Contact[0];
        private double bandStart;
        private double bandEnd;
        private bool bandEnabled;
        private bool dragging;

        // Band center in percent while dragging.
        public event Action<double> BandCenterDragged;
        // +1 / -1 per wheel notch.
        public event Action<int> BandWidthWheel;

        public PhonePreview()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Color.Black;
            Cursor = Cursors.SizeWE;
        }

        public void SetState(MapResult newMap, MappingSettings settings, Contact[] live)
        {
            map = newMap;
            bandEnabled = settings.BandEnabled;
            AreaLayout.GetBand(settings, out bandStart, out bandEnd);
            contacts = live ?? new Contact[0];
            Invalidate();
        }

        // Captures the emulator's target area. PrintWindow reads the window itself even when this
        // settings window covers it; GPU-rendered windows can come back black, then the visible
        // screen is copied instead.
        public void CaptureEmulator()
        {
            if (map == null) return;
            Native.RECT b = map.Base;
            Native.RECT t = map.Target;
            int baseWidth = b.Right - b.Left, baseHeight = b.Bottom - b.Top;
            int width = t.Right - t.Left, height = t.Bottom - t.Top;
            if (width <= 0 || height <= 0 || baseWidth > 8192 || baseHeight > 8192) return;

            Bitmap whole = new Bitmap(baseWidth, baseHeight);
            bool printed = false;
            using (Graphics g = Graphics.FromImage(whole))
            {
                IntPtr hdc = g.GetHdc();
                try { printed = Native.PrintWindow(map.Surface, hdc, Native.PW_RENDERFULLCONTENT); }
                finally { g.ReleaseHdc(hdc); }
            }
            if (!printed || LooksBlank(whole))
            {
                try
                {
                    using (Graphics g = Graphics.FromImage(whole))
                        g.CopyFromScreen(b.Left, b.Top, 0, 0, new Size(baseWidth, baseHeight));
                }
                catch (System.ComponentModel.Win32Exception) { }
            }

            Bitmap cropped = new Bitmap(width, height);
            using (Graphics g = Graphics.FromImage(cropped))
                g.DrawImage(whole, new Rectangle(0, 0, width, height),
                    new Rectangle(t.Left - b.Left, t.Top - b.Top, width, height), GraphicsUnit.Pixel);
            whole.Dispose();
            if (capture != null) capture.Dispose();
            capture = cropped;
            Invalidate();
        }

        private static bool LooksBlank(Bitmap image)
        {
            for (int i = 1; i <= 7; i++)
            {
                for (int j = 1; j <= 7; j++)
                {
                    Color c = image.GetPixel(image.Width * i / 8, image.Height * j / 8);
                    if (c.R > 8 || c.G > 8 || c.B > 8) return false;
                }
            }
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && capture != null) capture.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            Focus(); // so the wheel reaches this control
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !bandEnabled) return;
            dragging = true;
            RaiseDrag(e.X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging) RaiseDrag(e.X);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragging = false;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!bandEnabled || e.Delta == 0) return;
            Action<int> handler = BandWidthWheel;
            if (handler != null) handler(e.Delta > 0 ? 1 : -1);
        }

        private void RaiseDrag(int x)
        {
            double center = Math.Max(0, Math.Min(100, x * 100.0 / Math.Max(1, Width - 1)));
            Action<double> handler = BandCenterDragged;
            if (handler != null) handler(center);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Color.Black);
            float w = Width;
            float h = Height;

            if (map != null && capture != null) DrawEmulatorImage(g, w, h);

            using (HatchBrush ignored = new HatchBrush(HatchStyle.WideDownwardDiagonal,
                Color.FromArgb(120, 120, 120), Color.FromArgb(150, 0, 0, 0)))
            {
                if (map != null && !map.UsesWholePhone) DrawOutsideCrop(g, ignored, w, h);
            }
            if (bandEnd > bandStart)
            {
                using (HatchBrush band = new HatchBrush(HatchStyle.WideUpwardDiagonal,
                    Color.FromArgb(220, 255, 70, 70), Color.FromArgb(110, 120, 0, 0)))
                    g.FillRectangle(band, (float)(bandStart * w), 0, (float)((bandEnd - bandStart) * w), h);
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            foreach (Contact c in contacts)
            {
                bool used = map == null ? !(c.X > bandStart && c.X < bandEnd) : map.IsInsidePhoneArea(c.X, c.Y);
                using (Pen pen = new Pen(used ? Color.FromArgb(0, 229, 255) : Color.FromArgb(255, 80, 80), 2f))
                    g.DrawEllipse(pen, c.X * (w - 1) - 8, c.Y * (h - 1) - 8, 16, 16);
            }
            g.SmoothingMode = SmoothingMode.None;

            string hint = bandEnabled ? "드래그: 띠 이동 · 휠: 폭 조절"
                : map == null ? "대상 창을 고르면 폰에서 보이는 모습이 나옵니다" : "띠를 켜면 여기서 위치를 조절할 수 있습니다";
            using (Brush shadow = new SolidBrush(Color.FromArgb(170, 0, 0, 0)))
            using (Brush text = new SolidBrush(Color.FromArgb(230, 230, 230)))
            {
                SizeF size = g.MeasureString(hint, Font);
                g.FillRectangle(shadow, 4, h - size.Height - 6, size.Width + 6, size.Height + 2);
                g.DrawString(hint, Font, text, 7, h - size.Height - 5);
            }
            using (Pen border = new Pen(Color.FromArgb(90, 90, 90)))
                g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        }

        // Each phone segment (left/right of the band) shows the part of the emulator it touches.
        private void DrawEmulatorImage(Graphics g, float w, float h)
        {
            List<double[]> segments = new List<double[]>();
            if (map.HasBand)
            {
                segments.Add(new[] { 0.0, map.BandStart });
                segments.Add(new[] { map.BandEnd, 1.0 });
            }
            else
            {
                segments.Add(new[] { 0.0, 1.0 });
            }

            double y0 = map.PhoneY;
            double y1 = map.PhoneY + map.PhoneH;
            g.InterpolationMode = InterpolationMode.Bilinear;
            foreach (double[] segment in segments)
            {
                double s0 = segment[0], s1 = segment[1];
                if (s1 <= s0) continue;
                double j0 = map.RemoveBand(s0), j1 = map.RemoveBand(s1);
                // Part of the segment that lands inside the used phone area.
                double lo = Math.Max(j0, map.PhoneX);
                double hi = Math.Min(j1, map.PhoneX + map.PhoneW);
                if (hi <= lo || j1 <= j0) continue;
                double raw0 = s0 + (lo - j0) * (s1 - s0) / (j1 - j0);
                double raw1 = s0 + (hi - j0) * (s1 - s0) / (j1 - j0);
                double src0 = (lo - map.PhoneX) / map.PhoneW * capture.Width;
                double src1 = (hi - map.PhoneX) / map.PhoneW * capture.Width;
                RectangleF dest = RectangleF.FromLTRB((float)(raw0 * w), (float)(y0 * h), (float)(raw1 * w), (float)(y1 * h));
                RectangleF src = RectangleF.FromLTRB((float)src0, 0, (float)src1, capture.Height);
                g.DrawImage(capture, dest, src, GraphicsUnit.Pixel);
            }
        }

        // Parts of the phone outside the used (aspect-cropped) area.
        private void DrawOutsideCrop(Graphics g, Brush brush, float w, float h)
        {
            if (map.PhoneY > 0)
            {
                g.FillRectangle(brush, 0, 0, w, (float)(map.PhoneY * h));
                g.FillRectangle(brush, 0, (float)((map.PhoneY + map.PhoneH) * h), w, h);
            }
            if (map.PhoneX > 0 || map.PhoneW < 1)
            {
                // Convert the joined-surface limits back to raw phone x on each side of the band.
                double left = RawFromJoined(map.PhoneX);
                double right = RawFromJoined(map.PhoneX + map.PhoneW);
                g.FillRectangle(brush, 0, 0, (float)(left * w), h);
                g.FillRectangle(brush, (float)(right * w), 0, w, h);
            }
        }

        private double RawFromJoined(double joined)
        {
            if (!map.HasBand) return joined;
            double width = map.BandEnd - map.BandStart;
            double x = joined * (1 - width);
            return x <= map.BandStart ? x : x + width;
        }
    }
}
