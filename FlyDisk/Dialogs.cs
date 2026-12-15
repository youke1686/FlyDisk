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
using FlyDisk.Localization;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 全程序统一的弹窗外壳（见 docs/停机改造与占用查询_施工计划.md §8）。
    ///
    /// 五类模板对应用户要做的五种决定，避免同一个"操作没做成"在不同窗口里长出不同形状：
    /// * <see cref="Notice"/> —— T1 告知：操作**没有执行**（前提不满足），Warning + OK；
    /// * <see cref="Fail"/>   —— T2 失败：已尝试但未完成，Error + OK；
    /// * <see cref="Confirm"/>—— T3 确认：即将执行动作，Warning + YesNo，默认"否"；
    /// * <see cref="Proceed"/>—— T3 的"继续/取消"变体，Warning + OKCancel，默认"取消"；
    /// * <see cref="Choose"/> —— T4 分支：两个或三个选项**各有后果**，自绘按钮。
    ///
    /// 正文的排版约定（由调用方拼，见 <see cref="Body"/>）：结论一句 → 空行 → 明细 → 空行 →
    /// 以"请"打头的收尾句；后果段落以 ⚠️ 打头。
    ///
    /// **分支框的三条硬规则**（T4）：
    /// 1. 不设默认按钮，Enter 不触发任何分支；
    /// 2. 选项按"代价从低到高"从左到右排列，**最右固定是"什么都不做"**；
    /// 3. 关闭（X）与 Esc 都等于"什么都不做"，调用方永远拿得到一个确定的取消下标。
    /// </summary>
    internal static class Dialogs
    {
        #region T1 / T2 / T3

        /// <summary>T1 告知：操作没有执行。用户不需要决策，只需要知道原因与出口。</summary>
        public static void Notice(IWin32Window? owner, string title, string body)
        {
            Show(owner, body, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>T2 失败：操作已尝试但未完成。</summary>
        public static void Fail(IWin32Window? owner, string title, string body)
        {
            Show(owner, body, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        /// <summary>T3 确认：即将执行动作。<c>true</c> = 用户确认执行。</summary>
        public static bool Confirm(IWin32Window? owner, string title, string body)
        {
            return Show(owner, body, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }

        /// <summary>T3 的"继续 / 取消"变体（实验性、风险提示）。<c>true</c> = 继续。</summary>
        public static bool Proceed(IWin32Window? owner, string title, string body)
        {
            return Show(owner, body, title, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK;
        }

        /// <summary>
        /// 统一出口：owner 为空时退回无 owner 的 <c>MessageBox</c>（只有崩溃兜底会走到）。
        /// 确认类一律把默认按钮压在保守项上。
        /// </summary>
        private static DialogResult Show(IWin32Window? owner, string body, string title,
            MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            _ = icon;   // AntdUI 弹窗暂不画系统图标；保留参数与调用方兼容

            // 确认框把默认焦点压在"否 / 取消"上：误按回车不该替用户做决定。
            // FlowDirection=RightToLeft：数组第一项排最右，所以"否 / 取消"放最右。
            MessageForm.ButtonSpec[] specs;
            DialogResult defaultResult;
            DialogResult cancelResult;
            if (buttons == MessageBoxButtons.YesNo)
            {
                specs = new[]
                {
                    new MessageForm.ButtonSpec(Locale.T("dialog.no"), DialogResult.No, false, true),
                    new MessageForm.ButtonSpec(Locale.T("dialog.yes"), DialogResult.Yes, true, false),
                };
                defaultResult = DialogResult.No;
                cancelResult = DialogResult.No;
            }
            else if (buttons == MessageBoxButtons.OKCancel)
            {
                specs = new[]
                {
                    new MessageForm.ButtonSpec(Locale.T("dialog.cancel"), DialogResult.Cancel, false, true),
                    new MessageForm.ButtonSpec(Locale.T("dialog.ok"), DialogResult.OK, true, false),
                };
                defaultResult = DialogResult.Cancel;
                cancelResult = DialogResult.Cancel;
            }
            else
            {
                specs = new[]
                {
                    new MessageForm.ButtonSpec(Locale.T("dialog.ok"), DialogResult.OK, true, true),
                };
                defaultResult = DialogResult.OK;
                cancelResult = DialogResult.OK;
            }

            using var form = new MessageForm(title, body, specs, defaultResult, cancelResult);
            form.StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
            return owner == null ? form.ShowDialog() : form.ShowDialog(owner);
        }

        #endregion

        #region T4 分支

        /// <summary>
        /// 分支选择框：<paramref name="choices"/> 按"代价从低到高"排列，**最后一项必须是
        /// "什么都不做"**（确认、取消、中止启动、退出程序之类）。返回用户选中的下标；
        /// 点 X / 按 Esc / 无法显示时一律返回最后一项的下标。
        /// </summary>
        public static int Choose(IWin32Window? owner, string title, string body, params string[] choices)
        {
            if (choices.Length < 2)
                throw new ArgumentException("分支框至少需要两个选项（最后一项是\"什么都不做\"）。", nameof(choices));

            using var form = new ChoiceForm(title, body, choices);
            // 启动阶段（还没有主窗口）owner 为 null：CenterParent 会退化成默认位置，看起来没居中
            form.StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
            if (owner != null) form.ShowDialog(owner);
            else form.ShowDialog();
            return form.ChosenIndex;
        }

        /// <summary>
        /// W8.2-1 T6 强警告对话框：深红/浅红危险配色，仍然不设默认按钮、最右固定“先终止/什么都不做”，
        /// 关闭/Esc 同义。调用方必须按后果顺序传入选项，最后一项是保守/终止项。
        /// </summary>
        public static int ChooseDanger(IWin32Window? owner, string title, string body, params string[] choices)
        {
            if (choices.Length < 2)
                throw new ArgumentException("强警告框至少需要两个选项（最后一项是\"什么都不做\"）。", nameof(choices));

            using var form = new ChoiceForm(title, body, choices, danger: true);
            form.StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
            if (owner != null) form.ShowDialog(owner);
            else form.ShowDialog();
            return form.ChosenIndex;
        }

        /// <summary>
        /// W8.2-10（B-2）：红字强确认（危险配色、不设默认按钮、取消为最右保守项）。
        /// 返回 true = 用户明确选择继续。
        /// </summary>
        public static bool ConfirmDanger(IWin32Window? owner, string title, string body)
        {
            using var form = new ChoiceForm(title, body,
                new[] { Locale.T("dialog.continueAnyway"), Locale.T("dialog.cancel") }, danger: true);
            form.StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
            if (owner != null) form.ShowDialog(owner);
            else form.ShowDialog();
            return form.ChosenIndex == 0;
        }

        /// <summary>
        /// 自绘的分支框。正文用只读文本框（可选中复制，长原因不会撑爆窗口），
        /// 按钮从右往左排：最右是"什么都不做"。
        /// </summary>
        private sealed class ChoiceForm : AntdUI.Window
        {
            /// <summary>用户选择的下标；默认就是最后一项（关闭 = 什么都不做）</summary>
            public int ChosenIndex { get; private set; }

            private readonly AntdUI.PageHeader _header = new();
            private readonly AntdUI.Input _body = new();
            private AntdUI.Button? _cancelButton;

            public ChoiceForm(string title, string body, string[] choices, bool danger = false)
            {
                ChosenIndex = choices.Length - 1;

                Text = title;
                AutoScaleMode = AutoScaleMode.Dpi;
                AutoScaleDimensions = new SizeF(96F, 96F);
                ClientSize = new Size(600, 370);
                FormBorderStyle = FormBorderStyle.None;
                MaximizeBox = false;
                MinimizeBox = false;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.CenterParent;
                Icon = AppIcon.Current;

                _header.Dock = DockStyle.Top;
                _header.Height = 54;
                _header.Text = title;
                _header.ShowButton = true;
                _header.ShowIcon = true;
                _header.MaximizeBox = false;
                _header.MinimizeBox = false;
                _header.DragMove = true;
                try { _header.Icon = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响 */ }

                _body.Location = new Point(14, 70);
                _body.Size = new Size(572, 218);
                _body.Multiline = true;
                _body.ReadOnly = true;
                _body.WordWrap = true;
                _body.AutoScroll = true;
                _body.TabStop = false;
                _body.Tag = "ui:detail";
                _body.Text = body;
                Controls.Add(_body);
                Controls.Add(_header);

                // 从右往左排：最后一项固定在右下角
                const int gap = 10;
                const int width = 132;
                const int height = 40;
                int right = ClientSize.Width - 14;
                for (int i = choices.Length - 1; i >= 0; i--)
                {
                    var button = new AntdUI.Button
                    {
                        Text = choices[i],
                        Size = new Size(width, height),
                        Location = new Point(right - width, 310),
                        Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
                        Radius = UIThemeHelper.ControlRadius,
                    };
                    int index = i;
                    button.Click += (_, _) =>
                    {
                        ChosenIndex = index;
                        DialogResult = DialogResult.OK;
                        Close();
                    };
                    Controls.Add(button);
                    if (i == choices.Length - 1) _cancelButton = button;
                    right -= width + gap;
                }

                // 不设 AcceptButton（Enter 不选任何分支）；Esc 等价于"什么都不做"
                CancelButton = _cancelButton;
                UIThemeHelper.ApplyDpiScale(this);
                UIThemeHelper.Apply(this);
                if (danger)
                {
                    ThemePalette palette = ThemeManager.Palette;
                    BackColor = palette.DangerBackground;
                    _header.BackColor = palette.DangerBackground;
                    _header.ForeColor = palette.DangerForeground;
                    _body.BackColor = palette.DangerBackground;
                    _body.ForeColor = palette.DangerForeground;
                    _body.Tag = "ui:danger";
                }
            }

            protected override void OnShown(EventArgs e)
            {
                base.OnShown(e);
                // 不要默认全选：光标停在开头，焦点落在"什么都不做"那个按钮上
                _body.SelectionStart = 0;
                _body.SelectionLength = 0;
                if (_cancelButton != null) ActiveControl = _cancelButton;
            }
        }

        #endregion

        #region 正文拼装

        /// <summary>
        /// 拼正文：各段之间空一行。段内换行由调用方负责（明细行直接每行一条）。
        /// </summary>
        public static string Body(params string[] blocks) =>
            string.Join(Environment.NewLine + Environment.NewLine, blocks);

        /// <summary>
        /// 明细行：<c>磁盘 0（脱机，型号，111.8 GiB）：原因</c>。
        /// 盘名由 <see cref="DiskText"/> 统一生成，本方法只负责拼分隔符与原因。
        /// </summary>
        public static string DiskLine(string disk, string reason) =>
            Locale.T("dialog.diskLine", disk, reason);

        #endregion
    }
}
