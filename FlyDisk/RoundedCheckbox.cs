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
    /// AntdUI.Checkbox 的统一圆角版本（2026-12-10）。
    ///
    /// AntdUI 自带 Checkbox 的圆角是"勾选框高度 × 20%"，无法跟菜单的 12px 对齐。
    /// 这里只重画外观：勾选框 22×22（逻辑像素，按 DPI 放大）、圆角 <see cref="UIThemeHelper.ControlRadius"/>（12），
    /// 文本用 TextRenderer 支持自动换行；勾选/事件/键盘仍然走 AntdUI.Checkbox 本身。
    /// </summary>
    public sealed class RoundedCheckbox : AntdUI.Checkbox
    {
        private const int BoxSize = 22;
        private bool _hover;

        public RoundedCheckbox()
        {
            AutoSize = false;
            Height = 30;
            Cursor = Cursors.Hand;
            Font = UIThemeHelper.UiFont(11f);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hover = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = false;
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Invalidate();
        }

        protected override void OnDraw(AntdUI.DrawEventArgs e)
        {
            if (e.Graphics is not Graphics g) return;
            ThemePalette p = ThemeManager.Palette;

            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle rect = ClientRectangle;
            // 勾选框按 DPI 放大：30px 是 96 DPI 的逻辑尺寸，125% 下应为 37.5≈38px；
            // 不缩放会出现"文字放大了、勾选框还是 30px"的错位（旧版就是这样）。
            // 描边是居中画在路径上的：路径贴到 (0,0) 时，左/上的一半线宽会被控件边界裁掉，
            // 看起来就是"勾选框显示不全"。这里按线宽内缩，保证四条边都完整。
            float borderWidth = Math.Max(1f, DpiScale.SF(this, 1.5f));
            int inset = (int)Math.Ceiling(borderWidth / 2f) + 1;
            int designBox = DpiScale.S(this, BoxSize);
            int box = Math.Min(designBox, Math.Max(18, rect.Height - inset * 2));
            Rectangle boxRect = new Rectangle(inset, Math.Max(inset, (rect.Height - box) / 2), box, box);

            Color fill;
            Color border;
            if (!Enabled)
            {
                fill = p.ControlBg;
                border = p.Border;
            }
            else if (Checked)
            {
                fill = p.Accent;
                border = p.Accent;
            }
            else if (Focused)
            {
                fill = p.CardBg;
                border = p.Accent;
            }
            else if (_hover)
            {
                fill = p.AccentSoft;
                border = p.Accent;
            }
            else
            {
                fill = p.CardBg;
                border = Color.FromArgb(170, p.TextSecondary);   // 未选中也要看得清边界
            }

            using (GraphicsPath path = RoundedRect(boxRect, DpiScale.S(this, UIThemeHelper.ControlRadius)))
            using (var brush = new SolidBrush(fill))
            using (var pen = new Pen(border, 1.5f))
            {
                g.FillPath(brush, path);
                g.DrawPath(pen, path);
            }

            if (Checked)
            {
                using var checkPen = new Pen(Color.White, Math.Max(2f, box / 12f))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                };
                Point[] points =
                {
                    new(boxRect.Left + box * 25 / 100, boxRect.Top + box * 52 / 100),
                    new(boxRect.Left + box * 43 / 100, boxRect.Top + box * 70 / 100),
                    new(boxRect.Left + box * 76 / 100, boxRect.Top + box * 32 / 100),
                };
                g.DrawLines(checkPen, points);
            }

            if (!string.IsNullOrEmpty(Text))
            {
                int gap = DpiScale.S(this, 8);
                Rectangle textRect = new(
                    boxRect.Right + gap,
                    0,
                    Math.Max(gap, rect.Width - boxRect.Right - gap),
                    rect.Height);
                TextRenderer.DrawText(
                    g,
                    Text,
                    Font,
                    textRect,
                    Enabled ? p.TextPrimary : p.TextDisabled,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
