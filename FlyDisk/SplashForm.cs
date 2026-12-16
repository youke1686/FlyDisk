// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// FlyDisk is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with FlyDisk.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using FlyDisk.Localization;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 启动遮罩：先把这一层完整画出来，再在它下面创建主窗体；主窗体 Shown 后淡入并关闭遮罩。
    /// 目的不是"装饰"，而是避免用户看到 Form1 的控件一块一块刷新。
    /// </summary>
    public sealed class SplashForm : AntdUI.Window
    {
        private const int WM_NCLBUTTONDOWN = 0xA1;
        private const int HTCAPTION = 0x2;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private readonly AntdUI.Progress _progress;
        private readonly AntdUI.Label _status;
        private readonly DateTime _started = DateTime.UtcNow;
        private IDisposable? _animation;
        private Pen? _borderPen;
        private GraphicsPath? _borderPath;
        private Size _borderSize;
        private bool _closing;

        public SplashForm()
        {
            Text = "FlyDisk";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            TopMost = true;
            Resizable = false;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            ClientSize = new Size(560, 300);
            BackColor = ThemeManager.Palette.WindowBg;
            ForeColor = ThemeManager.Palette.TextPrimary;
            DoubleBuffered = true;
            Icon = AppIcon.Current;

            var logo = new PictureBox
            {
                Location = new Point(36, 34),
                Size = new Size(64, 64),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.Transparent,
            };
            try { logo.Image = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响启动 */ }

            var title = new AntdUI.Label
            {
                Text = "FlyDisk",
                Location = new Point(118, 34),
                Size = new Size(360, 40),
                AutoSize = false,
                Font = UIThemeHelper.UiFont(26f, FontStyle.Bold),
                ForeColor = ThemeManager.Palette.TextPrimary,
                BackColor = Color.Transparent,
            };
            var subtitle = new AntdUI.Label
            {
                Text = "机械硬盘块级加速器",
                Location = new Point(120, 76),
                Size = new Size(360, 24),
                AutoSize = false,
                Font = UIThemeHelper.UiFont(11f),
                ForeColor = ThemeManager.Palette.TextSecondary,
                BackColor = Color.Transparent,
            };

            _status = new AntdUI.Label
            {
                Text = "正在启动…",
                Location = new Point(36, 218),
                Size = new Size(480, 24),
                AutoSize = false,
                Font = UIThemeHelper.UiFont(11f),
                ForeColor = ThemeManager.Palette.TextSecondary,
                BackColor = Color.Transparent,
            };

            _progress = new AntdUI.Progress
            {
                Location = new Point(36, 252),
                Size = new Size(488, 8),
                Radius = 4,
                Fill = ThemeManager.Palette.Accent,
                Back = ThemeManager.Palette.Border,
                Value = 0.08f,
                Animation = 0,
                UseSystemText = true,
                Text = " ",
            };

            Controls.Add(logo);
            Controls.Add(title);
            Controls.Add(subtitle);
            Controls.Add(_status);
            Controls.Add(_progress);
            UIThemeHelper.ApplyDpiScale(this);

            Shown += (s, e) => _animation = UiAnimationClock.Shared.Subscribe(OnAnimationFrame);
            FormClosing += (s, e) =>
            {
                if (_closing) return;
                _closing = true;
                _animation?.Dispose();
                _animation = null;
            };
            MouseDown += DragWindow;
            foreach (Control child in Controls) child.MouseDown += DragWindow;
        }

        private bool OnAnimationFrame(double dt)
        {
            if (_closing || IsDisposed) return false;
            double seconds = (DateTime.UtcNow - _started).TotalSeconds;
            float value = (float)Math.Min(0.92, 0.08 + seconds / 1.6 * 0.84);
            if (value > _progress.Value) _progress.Value = value;
            return true;
        }

        public void SetStatus(string text)
        {
            if (IsDisposed) return;
            _status.Text = text;
        }

        private void DragWindow(object? sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (_borderPath == null || _borderPen == null || _borderSize != ClientSize)
            {
                _borderPath?.Dispose();
                _borderPen?.Dispose();
                _borderPen = new Pen(ThemeManager.Palette.Border, 1f);
                _borderPath = Rounded(ClientRectangle, 18);
                _borderSize = ClientSize;
            }
            e.Graphics.DrawPath(_borderPen, _borderPath);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _borderPath?.Dispose();
                _borderPen?.Dispose();
                _borderPath = null;
                _borderPen = null;
            }
            base.Dispose(disposing);
        }

        private static GraphicsPath Rounded(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            var arc = new Rectangle(bounds.X, bounds.Y, d, d);
            path.AddArc(arc, 180, 90);
            arc.X = bounds.Right - d;
            path.AddArc(arc, 270, 90);
            arc.Y = bounds.Bottom - d;
            path.AddArc(arc, 0, 90);
            arc.X = bounds.X;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
