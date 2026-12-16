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
using System.Windows.Forms;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 设置页 / 工具页用的"卡片容器"：AntdUI.Panel + 左上角标题。
    ///
    /// 之所以不用原生 GroupBox：GroupBox 的方角边框在 AntdUI 界面里非常突兀。
    /// 这里只画标题，不画方框；圆角/描边/底色由 <see cref="UIThemeHelper"/> 统一给
    /// （Tag = "ui:card"）。子控件仍然绝对定位，设计师里改坐标即可。
    /// </summary>
    internal sealed class UiCard : AntdUI.Panel
    {
        /// <summary>卡片标题字体（构造一次，避免每次 OnPaint 新建字体句柄）</summary>
        private readonly Font _titleFont = UIThemeHelper.UiFont(14.5f, FontStyle.Bold);

        public UiCard()
        {
            Radius = UIThemeHelper.ControlRadius;
            BorderWidth = 1f;
            Back = ThemeManager.Palette.CardBg;
            // 原生 BackColor 用透明：圆角之外的小三角直接透出父容器，不会露出白色直角；
            // 同时卡片内部的子控件仍按 AntdUI.Panel 的自绘内容取底，不会变灰。
            BackColor = Color.Transparent;
            BorderColor = ThemeManager.Palette.Border;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (string.IsNullOrEmpty(Text)) return;

            // 标题矩形按 DPI 放大，并按字体实际行高算高度：
            // 以前写死 (16,10,W-32,26)，125% 下 14.5pt 的行高已经 ~30px，上下会被裁掉一条。
            int pad = DpiScale.S(this, 16);
            int top = DpiScale.S(this, 10);
            int width = Math.Max(DpiScale.S(this, 10), Width - pad * 2);
            int height = Math.Max(DpiScale.S(this, 26), DpiScale.TextHeight(this, _titleFont, Text, width));

            TextRenderer.DrawText(
                e.Graphics,
                Text,
                _titleFont,
                new Rectangle(pad, top, width, height),
                ThemeManager.Palette.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _titleFont.Dispose();
            base.Dispose(disposing);
        }
    }
}
