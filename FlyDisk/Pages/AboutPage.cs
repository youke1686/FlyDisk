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
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 「关于」页（2026-12-10 新增）：软件介绍 + 主仓库 / 原项目地址。
    ///
    /// 2026-12-11 高 DPI 改造：
    /// * 页面是 UserControl，**WinForms 不会自动缩放它的子控件** ⇒ AutoScaleMode 统一声明为 Dpi，
    ///   实际排版在 <see cref="Relayout"/> 里按 <see cref="DpiScale"/> 从 96 DPI 逻辑值换算；
    /// * 行高不再写死，而是按字体量出来的实际文本高度 + 间距排（TableLayoutPanel + AutoSize 行），
    ///   所以 100%–200% 都不会出现"文字上下被裁"；
    /// * 卡片用 <see cref="UiCard"/>（AntdUI.Panel）：圆角 12（按 DPI 放大），原生 BackColor 由
    ///   UIThemeHelper 取父容器底色，四角不会露直角。
    /// </summary>
    public sealed class AboutPage : UserControl
    {
        private const string CurrentRepoUrl = "https://github.com/XuanJade/FlyDisk-next";
        private const string OriginalRepoUrl = "https://github.com/youke1686/FlyDisk";

        // ===== 96 DPI 逻辑尺寸 =====
        private const int PagePaddingX = 24;
        private const int PagePaddingY = 18;
        private const int CardPaddingX = 20;
        private const int CardPaddingTop = 46;     // 让出 UiCard 自绘的标题
        private const int CardPaddingBottom = 18;
        private const int RowGap = 8;
        private const int CardMaxWidth = 1100;
        private const int CaptionWidth = 84;

        private readonly FlowLayoutPanel _flow = new();
        private readonly UiCard _card = new();
        private readonly TableLayoutPanel _grid = new();
        private readonly TableLayoutPanel _repoRow = new();
        private readonly TableLayoutPanel _originalRow = new();

        private readonly AntdUI.Label _version = new();
        private readonly AntdUI.Label _desc = new();
        private readonly AntdUI.Label _repoCaption = new();
        private readonly AntdUI.Label _repoLink = new();
        private readonly AntdUI.Label _originalCaption = new();
        private readonly AntdUI.Label _originalLink = new();
        private readonly AntdUI.Label _license = new();
        private readonly AntdUI.Label _placeholder = new();
        private bool _relayouting;
        private int _layoutWidth = -1;
        private int _layoutDpi = -1;

        public AboutPage()
        {
            // 统一基准（WinForms 不会缩放 UserControl 子控件，真正排版在 Relayout）
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(DpiScale.DesignDpi, DpiScale.DesignDpi);

            Dock = DockStyle.Fill;
            BackColor = ThemeManager.Palette.WindowBg;
            Padding = DpiScale.Pad(this, PagePaddingX, PagePaddingY, PagePaddingX, PagePaddingY);

            _flow.Dock = DockStyle.Fill;
            _flow.FlowDirection = FlowDirection.TopDown;
            _flow.WrapContents = false;
            _flow.AutoScroll = true;
            _flow.BackColor = ThemeManager.Palette.WindowBg;
            _flow.Padding = Padding.Empty;
            Controls.Add(_flow);

            _card.Margin = Padding.Empty;
            _card.Text = Locale.T("about.title");
            _flow.Controls.Add(_card);

            // 竖向内容：每一行都由字体实际高度决定，不写死行高
            _grid.ColumnCount = 1;
            _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            _grid.Dock = DockStyle.Top;
            _grid.AutoSize = true;
            _grid.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _grid.Margin = Padding.Empty;
            _grid.Padding = Padding.Empty;
            _grid.BackColor = Color.Transparent;
            _card.Controls.Add(_grid);

            ConfigureText(_version, "ui:secondary");
            ConfigureText(_desc, "ui:body");
            ConfigureText(_repoCaption, "ui:secondary");
            ConfigureText(_originalCaption, "ui:secondary");
            ConfigureText(_license, "ui:caption");
            ConfigureText(_placeholder, "ui:caption");
            ConfigureLink(_repoLink, CurrentRepoUrl);
            ConfigureLink(_originalLink, OriginalRepoUrl);

            ConfigurePairRow(_repoRow, _repoCaption, _repoLink);
            ConfigurePairRow(_originalRow, _originalCaption, _originalLink);

            _grid.Controls.Add(_version, 0, 0);
            _grid.Controls.Add(_desc, 0, 1);
            _grid.Controls.Add(_repoRow, 0, 2);
            _grid.Controls.Add(_originalRow, 0, 3);
            _grid.Controls.Add(_license, 0, 4);
            _grid.Controls.Add(_placeholder, 0, 5);
            for (int i = 0; i < 6; i++)
            {
                _grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            }

            _version.Text = Locale.T("about.version", UpdateService.CurrentVersion);
            _desc.Text = Locale.T("about.desc");
            _repoCaption.Text = Locale.T("about.repo.current");
            _originalCaption.Text = Locale.T("about.repo.original");
            _license.Text = Locale.T("about.license");
            _placeholder.Text = Locale.T("about.placeholder");

            _flow.Resize += (s, e) => Relayout();
            UIThemeHelper.Apply(this);
            Relayout();
        }

        /// <summary>逻辑尺寸 → 当前 DPI（页面没有句柄时用宿主窗口的 DPI）。</summary>
        private int S(int logical) => DpiScale.S(this, logical);

        private void ConfigureText(AntdUI.Label label, string role)
        {
            label.AutoSize = false;
            label.TextMultiLine = true;
            label.Tag = role;
            label.Dock = DockStyle.Top;
        }

        private static void ConfigureLink(AntdUI.Label label, string url)
        {
            label.AutoSize = false;
            label.Tag = "ui:link";
            label.Cursor = Cursors.Hand;
            label.Text = url;
            label.Dock = DockStyle.Fill;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.Click += (s, e) => OpenUrl(url);
        }

        private void ConfigurePairRow(TableLayoutPanel row, AntdUI.Label caption, AntdUI.Label link)
        {
            row.ColumnCount = 2;
            row.ColumnStyles.Clear();
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(CaptionWidth)));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            row.RowCount = 1;
            row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            row.Dock = DockStyle.Top;
            row.AutoSize = true;
            row.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            row.Margin = new Padding(0, 0, 0, S(RowGap));
            row.Padding = Padding.Empty;
            row.BackColor = Color.Transparent;
            caption.Margin = Padding.Empty;
            link.Margin = Padding.Empty;
            row.Controls.Add(caption, 0, 0);
            row.Controls.Add(link, 1, 0);
        }

        /// <summary>
        /// 按当前宽度/DPI 重排：每行高度 = 实际文本高度；卡片高度 = 内容高度 + 标题区 + 内边距。
        /// 全程没有"写死的行高"，因此 100%–200% 都不会裁字。
        /// </summary>
        private void Relayout(bool force = false)
        {
            if (_relayouting) return;
            int width = _flow.ClientSize.Width;
            int dpi = DeviceDpi;
            if (!force && width == _layoutWidth && dpi == _layoutDpi) return;
            _relayouting = true;
            _layoutWidth = width;
            _layoutDpi = dpi;
            try
            {
                RelayoutCore();
            }
            finally
            {
                _relayouting = false;
            }
        }

        private void RelayoutCore()
        {
            Padding desired = DpiScale.Pad(this, PagePaddingX, PagePaddingY, PagePaddingX, PagePaddingY);
            if (Padding != desired) Padding = desired;
            int available = _flow.ClientSize.Width - _flow.Padding.Horizontal - S(8);
            int cardWidth = Math.Max(S(420), Math.Min(S(CardMaxWidth), available));
            int inner = cardWidth - S(CardPaddingX) * 2;

            // 批量改尺寸时挂起布局，避免 TableLayoutPanel 每改一个高度就整套重排一次。
            _flow.SuspendLayout();
            _card.SuspendLayout();
            _grid.SuspendLayout();
            _repoRow.SuspendLayout();
            _originalRow.SuspendLayout();
            try
            {
                _card.Width = cardWidth;
                _card.Padding = new Padding(S(CardPaddingX), S(CardPaddingTop), S(CardPaddingX), S(CardPaddingBottom));

                // 每一行都按"当前字体 + 当前宽度"量高度（设备像素）
                _version.Height = DpiScale.LineHeight(this, _version.Font) + S(6);
                _desc.Height = DpiScale.TextHeight(this, _desc.Font, _desc.Text, inner) + S(4);

                int linkHeight = Math.Max(DpiScale.LineHeight(this, _repoCaption.Font), DpiScale.LineHeight(this, _repoLink.Font)) + S(4);
                _repoCaption.Height = linkHeight;
                _repoLink.Height = linkHeight;
                _originalCaption.Height = linkHeight;
                _originalLink.Height = linkHeight;
                _repoRow.ColumnStyles[0].Width = S(CaptionWidth);
                _originalRow.ColumnStyles[0].Width = S(CaptionWidth) + S(24);

                _license.Height = DpiScale.LineHeight(this, _license.Font) + S(4);
                _placeholder.Height = DpiScale.TextHeight(this, _placeholder.Font, _placeholder.Text, inner) + S(2);

                _grid.Width = inner;

                int gridHeight = _grid.GetPreferredSize(new Size(inner, 0)).Height;
                _card.Height = S(CardPaddingTop) + gridHeight + S(CardPaddingBottom);
            }
            finally
            {
                _originalRow.ResumeLayout(true);
                _repoRow.ResumeLayout(true);
                _grid.ResumeLayout(true);
                _card.ResumeLayout(true);
                _flow.ResumeLayout(true);
            }

            // 卡片宽度 ≈ 内容宽度，滚动区宽度变化时重新按比例拿到新的可用宽度
            _flow.PerformLayout();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // UIThemeHelper.Apply 已在构造阶段执行；这里只按真实页面宽度重排一次。
            Relayout(force: true);
        }

        /// <summary>跨屏拖到另一个缩放的显示器：UserControl 的子控件不会被 WinForms 重排，这里自己来。</summary>
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            UIThemeHelper.Apply(this);
            Relayout(force: true);
        }

        private static void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
                // 打不开浏览器不是致命问题：页面上的地址仍可选中复制
            }
        }
    }
}
