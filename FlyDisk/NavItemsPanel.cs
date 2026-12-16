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
using System.Windows.Forms;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 左侧导航项容器：在透明按钮**下方**绘制一块移动的选中高亮胶囊。
    ///
    /// 按钮本身保持透明（Ghost），高亮由本面板统一绘制；切换页面时用
    /// <see cref="UiAnimationClock"/> 让胶囊从旧位置平滑移动到新位置，
    /// 不额外常驻计时器；窗口隐藏时停止动画并直接对齐目标。
    /// </summary>
    internal sealed class NavItemsPanel : FlowLayoutPanel
    {
        private const double EaseRate = 24d;

        private AntdUI.Button? _selected;
        private AntdUI.Button? _previous;
        private IDisposable? _animation;
        private float _y;
        private float _h;
        private float _targetY;
        private float _targetH;
        private bool _hasIndicator;

        public NavItemsPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }

        public void SelectButton(AntdUI.Button? button, bool animate = true)
        {
            if (ReferenceEquals(_selected, button) && _hasIndicator) return;

            AntdUI.Button? old = _selected;
            _selected = button;
            if (button == null || button.IsDisposed)
            {
                StopAnimation(snap: false);
                _previous = null;
                _hasIndicator = false;
                Invalidate();
                return;
            }

            _targetY = button.Top;
            _targetH = button.Height;
            if (!animate || !_hasIndicator || !Visible)
            {
                StopAnimation(snap: false);
                _y = _targetY;
                _h = _targetH;
                _hasIndicator = true;
                _previous = null;
                SetButtonTextColor(button, active: true);
                if (old != null && !old.IsDisposed) SetButtonTextColor(old, active: false);
                Invalidate();
                return;
            }

            // 高亮胶囊还在移动时，让新旧两项文字都保持可读：
            // 胶囊压住谁谁就用白字，离开后恢复正文色；动画结束再收口成新选中项白字。
            _previous = old;
            if (!ReferenceEquals(_previous, button)) SetButtonTextColor(button, active: false);
            _hasIndicator = true;
            UpdateTextColors();
            if (_animation == null) _animation = UiAnimationClock.Shared.Subscribe(OnFrame);
            Invalidate();
        }

        private void SetButtonTextColor(AntdUI.Button button, bool active)
        {
            Color color = active ? Color.White : ThemeManager.Palette.TextPrimary;
            if (button.ForeColor != color) button.ForeColor = color;
        }

        private void UpdateTextColors()
        {
            if (_selected == null || _selected.IsDisposed) return;
            float center = _y + _h / 2f;
            SetButtonTextColor(_selected, center >= _selected.Top && center <= _selected.Bottom);
            if (_previous != null && !_previous.IsDisposed && !ReferenceEquals(_previous, _selected))
            {
                SetButtonTextColor(_previous, center >= _previous.Top && center <= _previous.Bottom);
            }
        }

        private void FinishTextColors()
        {
            if (_selected is { IsDisposed: false }) SetButtonTextColor(_selected, active: true);
            if (_previous is { IsDisposed: false } old && !ReferenceEquals(old, _selected))
            {
                SetButtonTextColor(old, active: false);
            }
            _previous = null;
        }

        private bool OnFrame(double dt)
        {
            if (IsDisposed || !Visible || _selected == null || _selected.IsDisposed)
            {
                _animation = null;
                return false;
            }

            // 布局变化（例如侧栏宽度变化）时也跟随目标按钮。
            _targetY = _selected.Top;
            _targetH = _selected.Height;

            double step = UiAnimationClock.Decay(EaseRate, dt);
            _y += (float)((_targetY - _y) * step);
            _h += (float)((_targetH - _h) * step);
            if (Math.Abs(_targetY - _y) < 0.15f && Math.Abs(_targetH - _h) < 0.15f)
            {
                _y = _targetY;
                _h = _targetH;
                _animation = null;
                FinishTextColors();
                Invalidate();
                return false;
            }

            UpdateTextColors();
            Invalidate();
            return true;
        }

        private void StopAnimation(bool snap)
        {
            _animation?.Dispose();
            _animation = null;
            if (snap && _selected is { IsDisposed: false })
            {
                _y = _selected.Top;
                _h = _selected.Height;
                FinishTextColors();
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_selected is { IsDisposed: false } && _hasIndicator && _animation == null)
            {
                _y = _targetY = _selected.Top;
                _h = _targetH = _selected.Height;
            }
            Invalidate();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible)
            {
                StopAnimation(snap: true);
            }
            else if (_selected is { IsDisposed: false })
            {
                _y = _targetY = _selected.Top;
                _h = _targetH = _selected.Height;
                FinishTextColors();
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!_hasIndicator || _selected == null || _selected.IsDisposed) return;

            int x = _selected.Left;
            int y = (int)Math.Round(_y);
            int w = _selected.Width;
            int h = Math.Max(0, (int)Math.Round(_h));
            if (w <= 0 || h <= 0) return;

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using GraphicsPath path = RoundedRect(new Rectangle(x, y, w, h), DpiScale.S(this, 12));
            using var brush = new SolidBrush(ThemeManager.Palette.Accent);
            e.Graphics.FillPath(brush, path);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) StopAnimation(snap: false);
            base.Dispose(disposing);
        }

        private static GraphicsPath RoundedRect(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Min(Math.Max(0, radius) * 2, Math.Min(rect.Width, rect.Height));
            if (d <= 0)
            {
                path.AddRectangle(rect);
                return path;
            }
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
