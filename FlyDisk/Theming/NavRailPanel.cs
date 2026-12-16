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
using System.Drawing;
using System.Windows.Forms;

namespace FlyDisk.Theming
{
    /// <summary>
    /// 左侧导航栏容器：**菜单栏底色 + 右侧一条分隔线**，其余交给子控件自绘。
    ///
    /// 为什么单独一个类：<see cref="ThemeManager"/> 对普通 <see cref="Panel"/> 一律刷成窗体底色
    /// （WindowBg），而导航栏要的是菜单栏底色（MenuBg）；本类实现 <see cref="IThemedSurface"/>，
    /// 在递归上色之后再把自己的底色改回来。
    /// </summary>
    public sealed class NavRailPanel : Panel, IThemedSurface
    {
        private ThemePalette _palette = ThemePalette.Light;

        public NavRailPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
        }

        /// <summary>
        /// 侧栏底色：深色用菜单底色；浅色用**白色**——浅色调色板里 MenuBg 与窗体底色是同一个系统色，
        /// 不换成白色就看不出"左导航 / 右内容"两块（需求 1 的视觉重点）。
        /// </summary>
        internal static Color RailColor(ThemePalette palette)
            => palette.IsDark ? palette.MenuBg : Color.White;

        public void ApplyTheme(ThemePalette palette)
        {
            _palette = palette;
            BackColor = RailColor(palette);
            ForeColor = palette.TextPrimary;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            // 右侧分隔线：与内容区分开（深色下这条线是唯一的边界）
            using var pen = new Pen(_palette.Border);
            e.Graphics.DrawLine(pen, Width - 1, 0, Width - 1, Height);
        }
    }
}
