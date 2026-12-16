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
    /// **风险绕过开关的确认框**：只有手动把 `config.json` 的 <c>AllowRiskBypass</c> 改成 true
    /// 才会在启动时出现。与 <see cref="WarningForm"/> 同样式，但两个选项是：
    /// 「确认了解风险」（左）/「恢复关闭」（右，关闭与 Esc 同义）。
    /// </summary>
    public sealed class RiskBypassForm : AntdUI.Window
    {
        private readonly AntdUI.PageHeader _header = new();
        private readonly AntdUI.Input _body = new();
        private readonly AntdUI.Button _confirm = new();
        private readonly AntdUI.Button _revert = new();

        public RiskBypassForm()
        {
            Text = Locale.T("riskBypass.title");
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            FormBorderStyle = FormBorderStyle.None;
            MinimizeBox = false;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(620, 450);
            ShowInTaskbar = true;
            Icon = AppIcon.Current;

            _header.Dock = DockStyle.Top;
            _header.Height = 54;
            _header.Text = Text;
            _header.ShowButton = false;
            _header.ShowIcon = true;
            _header.DragMove = true;
            try { _header.Icon = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响 */ }

            _body.Location = new Point(18, 70);
            _body.Size = new Size(584, 260);
            _body.Multiline = true;
            _body.ReadOnly = true;
            _body.AutoScroll = true;
            _body.WordWrap = true;
            _body.TabStop = false;
            _body.Tag = "ui:detail";
            _body.Text = Locale.T("riskBypass.body");

            _confirm.Text = Locale.T("riskBypass.confirm");
            _confirm.Location = new Point(280, 386);
            _confirm.Size = new Size(190, 40);
            _confirm.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _confirm.DialogResult = DialogResult.OK;

            _revert.Text = Locale.T("riskBypass.revert");
            _revert.Location = new Point(482, 386);
            _revert.Size = new Size(120, 40);
            _revert.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _revert.DialogResult = DialogResult.Cancel;

            Controls.AddRange(new Control[] { _body, _confirm, _revert, _header });
            AcceptButton = _confirm;
            CancelButton = _revert;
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
