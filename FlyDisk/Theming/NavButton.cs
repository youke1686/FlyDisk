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
//
// 新增（2026-12-09，UI 左导航重构）：见 docs/UI导航重构与主页改版_施工计划_20261209.md

using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace FlyDisk.Theming
{
    /// <summary>
    /// 左侧导航项：扁平、自绘、**文字居中**（施工计划 §3）。
    ///
    /// 选中态 = 左侧 3 px 强调竖条 + 悬停底色 + 正文色文字；未选中 = 侧栏底色 + 次要文字色。
    /// 颜色全部取 <see cref="ThemeManager.Palette"/>，深浅色两套都跟主题走（实现 <see cref="IThemedSurface"/>）。
    /// </summary>
    public sealed class NavButton : Button, IThemedSurface
    {
        /// <summary>选中态左侧强调竖条宽度（px）</summary>
        private const int AccentWidth = 3;

        /// <summary>当前调色板；<see cref="ThemeManager.Apply"/> 遍历到本控件时由 <see cref="ApplyTheme"/> 更新</summary>
        private ThemePalette _palette = ThemePalette.Light;

        private bool _selected;
        private bool _hovered;

        public NavButton()
        {
            // 自绘：不要系统按钮的边框 / 视觉样式，文字与底色都由 OnPaint 负责
            SetStyle(ControlStyles.UserPaint
                   | ControlStyles.AllPaintingInWmPaint
                   | ControlStyles.OptimizedDoubleBuffer
                   | ControlStyles.ResizeRedraw, true);

            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            TextAlign = ContentAlignment.MiddleCenter;
            Cursor = Cursors.Hand;
            TabStop = false;
            Height = 44;
            Margin = new Padding(0, 0, 0, 2);
        }

        /// <summary>是否当前页（由主窗体在切换页面时设置；不是设计器属性，见下方两个 Attribute）</summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool IsSelected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                Invalidate();
            }
        }

        public void ApplyTheme(ThemePalette palette)
        {
            _palette = palette;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hovered = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            ThemePalette p = _palette;
            Graphics g = e.Graphics;

            // 底：侧栏底色（与 NavRailPanel.RailColor 同口径）；选中 / 悬停（且可用）时换成悬停底色
            Color rail = p.IsDark ? p.MenuBg : Color.White;
            Color back = _selected || (_hovered && Enabled) ? p.ControlHover : rail;
            using (var brush = new SolidBrush(back)) g.FillRectangle(brush, ClientRectangle);

            // 选中：左侧强调竖条（用系统高亮色，深色下同样醒目）
            if (_selected)
            {
                using var accent = new SolidBrush(p.SelectionBg);
                g.FillRectangle(accent, new Rectangle(0, 0, AccentWidth, Height));
            }

            Color text = !Enabled ? p.TextDisabled : _selected ? p.TextPrimary : p.TextSecondary;
            TextRenderer.DrawText(
                g, Text, Font, ClientRectangle, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }
}
