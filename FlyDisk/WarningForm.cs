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

using System.Drawing;
using System.Windows.Forms;
using FlyDisk.Localization;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// **首次打开时的使用前确认**（`Program.Main` 在语言确定后、旧 L2 检查前弹出）。
    ///
    /// 文案是帮助文档「使用前请知悉」的软件内副本；**只有点「同意并继续」才会进入主界面**，
    /// 「不同意，退出」/ Esc / Alt+F4 一律直接退出进程。同意后由调用方写入
    /// <c>DiskConfig.WarningAccepted</c>，之后不再显示。
    /// </summary>
    public sealed class WarningForm : AntdUI.Window
    {
        private readonly AntdUI.PageHeader _header = new();
        private readonly AntdUI.Input _body = new();
        private readonly AntdUI.Button _agree = new();
        private readonly AntdUI.Button _decline = new();

        public WarningForm()
        {
            Text = Locale.T("warn.title");
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            FormBorderStyle = FormBorderStyle.None;
            MinimizeBox = false;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(600, 470);
            ShowInTaskbar = true;
            Icon = AppIcon.Current;

            _header.Dock = DockStyle.Top;
            _header.Height = 54;
            _header.Text = Text;
            _header.ShowButton = false;   // 把选择收敛到下面两个按钮；Esc = 不同意
            _header.ShowIcon = true;
            _header.DragMove = true;
            try { _header.Icon = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响 */ }

            _body.Location = new Point(18, 70);
            _body.Size = new Size(564, 300);
            _body.Multiline = true;
            _body.ReadOnly = true;
            _body.AutoScroll = true;
            _body.WordWrap = true;
            _body.TabStop = false;
            _body.Tag = "ui:detail";
            _body.Text = Locale.T("warn.body");

            _agree.Text = Locale.T("warn.agree");
            _agree.Location = new Point(330, 414);
            _agree.Size = new Size(124, 40);
            _agree.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _agree.DialogResult = DialogResult.OK;
            _agree.Type = AntdUI.TTypeMini.Primary;

            _decline.Text = Locale.T("warn.decline");
            _decline.Location = new Point(462, 414);
            _decline.Size = new Size(120, 40);
            _decline.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _decline.DialogResult = DialogResult.Cancel;

            Controls.AddRange(new Control[] { _body, _agree, _decline, _header });
            AcceptButton = _agree;
            CancelButton = _decline;
            UIThemeHelper.ApplyDpiScale(this);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            ThemeManager.Apply(this);
            UIThemeHelper.Apply(this);
        }
    }
}
