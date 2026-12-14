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
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using FlyDisk.Localization;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// T1/T2/T3 弹窗的 AntdUI 版本（替代系统 MessageBox，2026-12-10）。
    ///
    /// 语义与 <see cref="Dialogs"/> 的模板一致：
    /// * T1 告知 / T2 失败：一个「确定」；
    /// * T3 确认：默认「否」，Esc / 关闭 = 否；
    /// * T3 继续：默认「取消」，Esc / 关闭 = 取消。
    /// 正文可选中复制（AntdUI.Label 不支持选中，长正文用可滚动的只读 Input 时另说）。
    /// </summary>
    public sealed class MessageForm : AntdUI.Window
    {
        private readonly AntdUI.PageHeader _header;
        private readonly Panel _bodyPanel;
        private readonly AntdUI.Input _body;
        private readonly FlowLayoutPanel _actions;
        private readonly ButtonSpec[] _specs;
        private readonly DialogResult _defaultResult;
        private readonly DialogResult _cancelResult;
        private bool _closingByButton;

        public readonly record struct ButtonSpec(string Text, DialogResult Result, bool Primary, bool IsCancel);

        public MessageForm(string title, string body, ButtonSpec[] specs, DialogResult defaultResult,
            DialogResult cancelResult)
        {
            _specs = specs;
            _defaultResult = defaultResult;
            _cancelResult = cancelResult;

            Text = title;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            Resizable = false;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(560, 320);
            BackColor = ThemeManager.Palette.WindowBg;
            ForeColor = ThemeManager.Palette.TextPrimary;
            Icon = AppIcon.Current;

            _header = new AntdUI.PageHeader
            {
                Dock = DockStyle.Top,
                Height = 54,
                Text = title,
                ShowIcon = true,
                ShowButton = true,
                MaximizeBox = false,
                MinimizeBox = false,
                DragMove = true,
                DividerShow = true,
            };
            try { _header.Icon = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响弹窗 */ }

            _bodyPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(20, 14, 20, 10),
                BackColor = Color.Transparent,
                Tag = "ui:transparent",
            };
            _body = new AntdUI.Input
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                AutoScroll = true,
                WordWrap = true,
                BorderWidth = 0f,
                Text = body,
                Tag = "ui:readonly-text",
            };
            _bodyPanel.Controls.Add(_body);

            _actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 66,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Padding = new Padding(16, 10, 16, 10),
                BackColor = Color.Transparent,
                Tag = "ui:transparent",
            };

            Controls.Add(_bodyPanel);
            Controls.Add(_actions);
            Controls.Add(_header);

            // PageHeader 的三个系统按钮：对话框只保留关闭，避免用户把模态框最小化/最大化。
            _header.MaximizeBox = false;
            _header.MinimizeBox = false;

            BuildButtons();
            UIThemeHelper.ApplyDpiScale(this);
            FormClosing += (s, e) =>
            {
                if (!_closingByButton && DialogResult == DialogResult.None) DialogResult = _cancelResult;
            };
            UIThemeHelper.Apply(this);
        }

        private void BuildButtons()
        {
            foreach (ButtonSpec spec in _specs)
            {
                var button = new AntdUI.Button
                {
                    Text = spec.Text,
                    Width = 112,
                    Height = 40,
                    Margin = new Padding(10, 0, 0, 0),
                    Tag = spec.Primary ? "ui:primary" : "",
                };
                if (spec.Primary) button.Type = AntdUI.TTypeMini.Primary;
                button.Click += (s, e) => CloseWithResult(spec.Result);
                _actions.Controls.Add(button);
                if (spec.IsCancel) CancelButton = button;
                if (spec.Result == _defaultResult) AcceptButton = button;
            }
        }

        private void CloseWithResult(DialogResult result)
        {
            _closingByButton = true;
            DialogResult = result;
            Close();
        }
    }
}
