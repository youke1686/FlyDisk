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
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 主页日志区 / 硬盘卡片之间的**可拖动分隔条**（2026-12-10 AntdUI 美化）。
    ///
    /// 只做一件事：按住左右拖，改变 <see cref="Target"/>（Dock=Right 的卡片列）的宽度；
    /// 双击回到 <see cref="DefaultTargetWidth"/>。宽度夹在 [Min, Max]，
    /// 窗口缩小时不会把日志区挤没。视觉上是一条 10px 的抓取带 + 居中三个小圆点。
    /// </summary>
    internal sealed class SplitterBar : Control
    {
        private bool _dragging;
        private int _startMouseX;
        private int _startTargetWidth;

        public SplitterBar()
        {
            SetStyle(ControlStyles.UserPaint
                | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.VSplit;
            TabStop = false;
        }

        /// <summary>被调整宽度的控件（Dock=Right；null 时只画不拖）。</summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal Control? Target { get; set; }

        // 三个宽度都按 **96 DPI 逻辑值**存，读写时换算成当前设备像素：
        // 这样 Designer 里写的 300/380/520 在 125%/150%/200% 下都会等比放大，
        // 不会出现"双击复位后卡片列比卡片本身还窄"的问题。
        private int _minTargetWidth = 280;
        private int _maxTargetWidth = 560;
        private int _defaultTargetWidth = 360;

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal int MinTargetWidth
        {
            get => DpiScale.S(this, _minTargetWidth);
            set => _minTargetWidth = value;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal int MaxTargetWidth
        {
            get => DpiScale.S(this, _maxTargetWidth);
            set => _maxTargetWidth = value;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal int DefaultTargetWidth
        {
            get => DpiScale.S(this, _defaultTargetWidth);
            set => _defaultTargetWidth = value;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_dragging) Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || Target == null) return;
            _dragging = true;
            _startMouseX = Control.MousePosition.X;
            _startTargetWidth = Target.Width;
            Capture = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging || Target == null) return;

            // 卡片列 Dock=Right：鼠标往左拖（dx < 0）应该让卡片变宽
            int dx = Control.MousePosition.X - _startMouseX;
            int width = Math.Clamp(_startTargetWidth - dx, MinTargetWidth, MaxTargetWidth);
            if (Target.Width != width) Target.Width = width;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_dragging) return;
            _dragging = false;
            Capture = false;
            Invalidate();
        }

        protected override void OnDoubleClick(EventArgs e)
        {
            base.OnDoubleClick(e);
            if (Target != null) Target.Width = DefaultTargetWidth;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            ThemePalette p = ThemeManager.Palette;
            e.Graphics.Clear(p.WindowBg);

            int cx = Width / 2;
            using var line = new Pen(Color.FromArgb(_dragging ? 120 : 55, p.Accent), Math.Max(1f, DpiScale.SF(this, 1f)));
            e.Graphics.DrawLine(line, cx, DpiScale.S(this, 10), cx, Height - DpiScale.S(this, 10));

            // 三个小圆点：拖动抓手的视觉提示
            using var dot = new SolidBrush(Color.FromArgb(_dragging || ClientRectangle.Contains(PointToClient(Control.MousePosition)) ? 230 : 140, p.TextSecondary));
            int dotSize = DpiScale.S(this, 4);
            int gap = DpiScale.S(this, 8);
            int startY = Height / 2 - gap;
            for (int i = 0; i < 3; i++)
            {
                e.Graphics.FillEllipse(dot, cx - dotSize / 2, startY + i * gap, dotSize, dotSize);
            }
        }
    }
}
