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
// 新增（2026-12-09，施工计划第 3 批）：重联硬盘页（需求 2）。
// 2026-12-10 AntdUI 美化：CheckedListBox/Button/TextBox/Label 全换成 AntdUI 控件；
// 每块脱机盘是一行 48px 高的卡片，整行可点（点击行 = 切换勾选）。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 「重联硬盘」页（需求 2）：**多选联机 + 全部联机 + 「停止加速后自动联机」开关**。
    ///
    /// 背景（不可忘记的设计口径）：用了 L2 的盘停止后**刻意保持脱机**——盘归本程序管，
    /// 跨重启的 L2 账本才敢直接采信。所以：
    /// - 默认仍然只有"未使用 L2 的盘"在停止后自动联机；
    /// - 打开「停止加速后自动联机」会**对所有盘**生效（含 L2 盘），并明确警告：
    ///   该盘下次加速时 L2 账本会被判不可信，需要先校验（或清空）。
    ///
    /// 联机动作复用 <see cref="TargetService.TryReonlineDisk"/>（未运行时会话用临时引擎兜底）。
    /// </summary>
    public sealed class ReonlinePage : UserControl
    {
        private readonly DiskConfig _config;
        private readonly Func<TargetService?> _engineProvider;
        private readonly Action _configChanged;
        private readonly Action<string> _log;

        private readonly AntdUI.Label _hint = new();
        private readonly FlowLayoutPanel _list = new();
        private readonly AntdUI.Button _refresh = new();
        private readonly AntdUI.Button _onlineSelected = new();
        private readonly AntdUI.Button _onlineAll = new();
        private readonly RoundedCheckbox _autoAfterStop = new();
        private readonly AntdUI.Label _autoWarning = new();
        private readonly AntdUI.Input _result = new();
        private readonly FlowLayoutPanel _buttons = new();
        private readonly Panel _bottom = new();
        private readonly Panel _autoPanel = new();

        /// <summary>脱机盘清单（与 <see cref="_checks"/> 的下标一一对应）</summary>
        private List<PhysicalDiskInfo> _disks = new();

        /// <summary>每块脱机盘一个勾选框（与 <see cref="_disks"/> 同序）</summary>
        private readonly List<AntdUI.Checkbox> _checks = new();

        /// <summary>会话全停后没有引擎可借时用的临时实例（首次联机时创建）</summary>
        private TargetService? _fallbackEngine;

        public ReonlinePage(DiskConfig config,
            Func<TargetService?> engineProvider,
            Action configChanged,
            Action<string> log)
        {
            _config = config;
            _engineProvider = engineProvider;
            _configChanged = configChanged;
            _log = log;

            // UserControl 不会被 WinForms 自动缩放子控件 ⇒ 声明 Dpi 基准，实际尺寸全部走 DpiScale。
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(DpiScale.DesignDpi, DpiScale.DesignDpi);

            Dock = DockStyle.Fill;

            BuildLayout();
            BindStaticText();
            RefreshDisks();
            UIThemeHelper.Apply(this);
            ApplyDpi();
        }

        /// <summary>
        /// 按当前 DPI 重排"写死的逻辑高度"（底栏、按钮行、提示行、每行卡片）。
        /// 这些值原来都是 96 DPI 的像素常量，125% 下不变、字体却放大了 1.25 倍，文字就会贴边/被裁。
        /// </summary>
        private void ApplyDpi()
        {
            Padding = DpiScale.Pad(this, 20, 14, 20, 14);

            _list.Padding = DpiScale.Pad(this, 0, 4, 0, 0);
            _buttons.Height = DpiScale.S(this, 54);

            // 提示/警告都是"两行说明文字"：高度按字体实际行高量，不再写死 52/46
            int hintWidth = Math.Max(DpiScale.S(this, 200), ClientSize.Width - Padding.Horizontal);
            _hint.Height = DpiScale.TextHeight(this, _hint.Font, _hint.Text, hintWidth) + DpiScale.S(this, 6);
            _autoWarning.Height = Math.Max(DpiScale.S(this, 42),
                DpiScale.TextHeight(this, _autoWarning.Font, _autoWarning.Text, hintWidth) + DpiScale.S(this, 4));
            _autoAfterStop.Height = Math.Max(DpiScale.S(this, 34), DpiScale.LineHeight(this, _autoAfterStop.Font) + DpiScale.S(this, 10));

            // 底栏高度跟着内容走：勾选框 + 警告 + 至少 90（结果框）。
            // 写死 230 在 150%/200% 下会不够，警告最后一行会被底栏裁掉。
            _autoPanel.Height = _autoAfterStop.Height + _autoWarning.Height + DpiScale.S(this, 4);
            _bottom.Height = Math.Max(DpiScale.S(this, 230),
                _buttons.Height + _autoPanel.Height + DpiScale.S(this, 90));

            foreach ((AntdUI.Button button, int logical) in new[]
                     {
                         (_refresh, ButtonRefreshWidth),
                         (_onlineSelected, ButtonSelectedWidth),
                         (_onlineAll, ButtonAllWidth),
                     })
            {
                button.Size = DpiScale.Sz(this, logical, 40);
                button.Margin = DpiScale.Pad(this, 0, 4, 10, 0);
                button.Radius = DpiScale.S(this, 10);
            }

            foreach (Control row in _list.Controls)
            {
                row.Height = DpiScale.S(this, 48);
                row.Margin = DpiScale.Pad(this, 0, 0, 0, 8);
                row.Padding = DpiScale.Pad(this, 14, 0, 14, 0);
            }
            ResizeRows();
        }

        #region 布局

        private void BuildLayout()
        {
            // 列表（Fill 先加 ⇒ 最后铺满剩余空间）
            _list.Dock = DockStyle.Fill;
            _list.FlowDirection = FlowDirection.TopDown;
            _list.WrapContents = false;
            _list.AutoScroll = true;
            _list.BackColor = Color.Transparent;
            _list.Padding = new Padding(0, 4, 0, 0);
            _list.Name = "reonlineList";
            _list.ClientSizeChanged += (s, e) => ResizeRows();
            _list.Tag = "ui:transparent";

            // 底部：自动联机开关 + 警告 + 结果 + 按钮
            _bottom.Dock = DockStyle.Bottom;
            _bottom.Name = "reonlineBottom";
            _bottom.Tag = "ui:transparent";

            _result.Dock = DockStyle.Fill;
            _result.Multiline = true;
            _result.ReadOnly = true;
            _result.AutoScroll = true;
            _result.WordWrap = true;
            _result.Name = "reonlineResult";
            _result.Tag = "ui:log";
            _result.Font = UIThemeHelper.MonoFont(10f);

            _buttons.Dock = DockStyle.Bottom;
            _buttons.FlowDirection = FlowDirection.LeftToRight;
            _buttons.WrapContents = false;
            _buttons.Name = "reonlineButtons";
            _buttons.Tag = "ui:transparent";
            ConfigureButton(_refresh, 120);
            ConfigureButton(_onlineSelected, 160);
            ConfigureButton(_onlineAll, 140);
            _buttons.Controls.Add(_refresh);
            _buttons.Controls.Add(_onlineSelected);
            _buttons.Controls.Add(_onlineAll);
            _refresh.Click += (s, e) => RefreshDisks();
            _onlineSelected.Click += (s, e) => OnlineChecked();
            _onlineAll.Click += (s, e) => OnlineAll();

            _autoPanel.Dock = DockStyle.Top;
            _autoPanel.Name = "reonlineAuto";
            _autoPanel.Tag = "ui:transparent";

            _autoWarning.Dock = DockStyle.Top;
            _autoWarning.AutoSize = false;
            _autoWarning.TextMultiLine = true;
            _autoWarning.ForeColor = Color.Gray;
            _autoWarning.Name = "lblAutoWarning";
            _autoWarning.Tag = "ui:secondary";

            _autoAfterStop.Dock = DockStyle.Top;
            _autoAfterStop.AutoSize = false;
            _autoAfterStop.Name = "chkAutoAfterStop";
            _autoAfterStop.Checked = _config.AutoReonlineAfterStop;
            _autoAfterStop.Font = UIThemeHelper.UiFont(10.5f);
            _autoAfterStop.CheckedChanged += (s, e) =>
            {
                _config.AutoReonlineAfterStop = _autoAfterStop.Checked;
                _configChanged();
                UpdateAutoWarning();
            };

            _autoPanel.Controls.Add(_autoWarning);
            _autoPanel.Controls.Add(_autoAfterStop);

            _bottom.Controls.Add(_result);
            _bottom.Controls.Add(_buttons);
            _bottom.Controls.Add(_autoPanel);

            Controls.Add(_list);
            Controls.Add(_bottom);
            Controls.Add(_hint);
        }

        // 96 DPI 逻辑宽度：ApplyDpi 时统一换算成设备像素
        private const int ButtonRefreshWidth = 120;
        private const int ButtonSelectedWidth = 160;
        private const int ButtonAllWidth = 140;

        private void ConfigureButton(AntdUI.Button button, int width)
        {
            button.AutoSize = false;
            button.Size = DpiScale.Sz(this, width, 40);
            button.Margin = DpiScale.Pad(this, 0, 4, 10, 0);
            button.Radius = DpiScale.S(this, 10);
        }

        /// <summary>一行 = 一张圆角卡片 + 一个勾选框；点击整行也切换勾选（大目标）。</summary>
        private AntdUI.Checkbox AddRow(PhysicalDiskInfo disk, string text)
        {
            var row = new AntdUI.Panel
            {
                Height = DpiScale.S(this, 48),
                Width = Math.Max(DpiScale.S(this, 320), _list.ClientSize.Width - DpiScale.S(this, 4)),
                Margin = DpiScale.Pad(this, 0, 0, 0, 8),
                Padding = DpiScale.Pad(this, 14, 0, 14, 0),
                Radius = DpiScale.S(this, 10),
                BorderWidth = MathF.Max(1f, DpiScale.SF(this, 1f)),
                Tag = "ui:card",
            };
            var check = new RoundedCheckbox
            {
                Dock = DockStyle.Fill,
                Text = text,
                Font = UIThemeHelper.UiFont(11f),
            };
            row.Controls.Add(check);
            row.Click += (s, e) => check.Checked = !check.Checked;
            _list.Controls.Add(row);
            return check;
        }

        private void ResizeRows()
        {
            int width = Math.Max(DpiScale.S(this, 320), _list.ClientSize.Width - DpiScale.S(this, 4));
            foreach (Control row in _list.Controls) row.Width = width;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UIThemeHelper.Apply(this);
            ApplyDpi();
        }

        /// <summary>跨屏 DPI 变化：UserControl 子控件不会被 WinForms 重排，这里手工重算。</summary>
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            ApplyDpi();
        }

        /// <summary>
        /// 页内静态文本。**页面不是 Form**，不在 <see cref="LocalizationManager"/> 的刷新范围里，
        /// 所以这里按当前语言直接取词；切换语言后由主窗体重建本页（见 Form1.ApplyDynamicText）。
        /// </summary>
        private void BindStaticText()
        {
            // 页面标题由左导航表达，这里不再放「重联硬盘」大标题（用户明确要求去掉）。

            _hint.Dock = DockStyle.Top;
            _hint.AutoSize = false;
            _hint.Height = 52;
            _hint.Tag = "ui:secondary";
            _hint.Text = Locale.T("page.reonline.desc");
            _hint.TextMultiLine = true;

            _refresh.Text = Locale.T("reonline.refresh");
            _onlineSelected.Text = Locale.T("reonline.selected");
            _onlineAll.Text = Locale.T("reonline.all");
            _autoAfterStop.Text = Locale.T("reonline.autoAfterStop");

            Text = Locale.T("nav.reonline");
            UpdateAutoWarning();
        }

        #endregion

        /// <summary>「停止加速后自动联机」的影响提示：L2 盘会被标成红色警告</summary>
        private void UpdateAutoWarning()
        {
            bool hasL2 = _config.L2Disks.Any(entry => entry.Enabled);
            if (!_autoAfterStop.Checked)
            {
                _autoWarning.Text = Locale.T("reonline.autoOffHint");
                _autoWarning.ForeColor = Color.Gray;
                return;
            }

            _autoWarning.Text = hasL2 ? Locale.T("reonline.l2Warning") : Locale.T("reonline.autoOnHint");
            _autoWarning.ForeColor = hasL2 ? ThemeManager.Palette.DangerText : ThemeManager.Palette.TextSecondary;
        }

        /// <summary>重新枚举脱机盘（联机动作后盘会从清单里消失，所以每次动作完都刷一次）</summary>
        private void RefreshDisks()
        {
            _list.SuspendLayout();
            try
            {
                foreach (Control row in _list.Controls.Cast<Control>().ToList()) row.Dispose();
                _list.Controls.Clear();
                _checks.Clear();
                _disks = new List<PhysicalDiskInfo>();

                try
                {
                    foreach (PhysicalDiskInfo disk in PhysicalDiskHandle.Enumerate())
                    {
                        if (disk.IsOnline) continue;   // 联机盘没什么可"重新联机"的
                        _disks.Add(disk);
                        _checks.Add(AddRow(disk, DescribeDisk(disk)));
                    }

                    if (_disks.Count == 0)
                    {
                        _result.Text = Locale.T("reonline.none");
                    }
                }
                catch (Exception ex)
                {
                    _result.Text = Locale.T("main.msg.enumerateFailed", ex.Message);
                }
            }
            finally
            {
                _list.ResumeLayout();
            }

            UpdateAutoWarning();
        }

        private static string DescribeDisk(PhysicalDiskInfo disk)
        {
            return "#" + disk.DiskNumber + "  " + disk.Model + "  " + disk.SizeText + "  " +
                   Locale.T("disk.offline");
        }

        private bool AnyChecked()
        {
            return _checks.Any(c => c.Checked);
        }

        private TargetService CurrentEngine()
        {
            TargetService? engine = _engineProvider();
            if (engine != null) return engine;
            return _fallbackEngine ??= new TargetService(_config);
        }

        private void OnlineChecked()
        {
            if (!AnyChecked())
            {
                _result.Text = Locale.T("reonline.pickFirst");
                return;
            }

            var picked = _checks.Select((check, index) => (check, index))
                .Where(pair => pair.check.Checked)
                .Select(pair => _disks[pair.index])
                .ToList();
            OnlineDisks(picked);
        }

        private void OnlineAll()
        {
            if (_disks.Count == 0)
            {
                _result.Text = Locale.T("reonline.none");
                return;
            }
            OnlineDisks(_disks.ToList());
        }

        private void OnlineDisks(IReadOnlyList<PhysicalDiskInfo> disks)
        {
            var lines = new List<string>();
            int ok = 0, failed = 0;

            foreach (PhysicalDiskInfo disk in disks)
            {
                try
                {
                    // W8.2-1：带非空写回日志的盘默认拒绝联机；强警告 + 二次确认后才给逃生口。
                    if (!JournalUi.ConfirmReonline(this, _config, disk, out int journalBlocks))
                    {
                        failed++;
                        string blocked = Locale.T("reonline.journalBlocked", disk.DiskNumber, journalBlocks);
                        lines.Add(blocked);
                        _log(blocked);
                        continue;
                    }
                    bool online = CurrentEngine().TryReonlineDisk(disk.DiskNumber, allowNonEmptyJournal: true,
                        out string error);
                    if (online)
                    {
                        ok++;
                        string line = Locale.T("reonline.ok", disk.DiskNumber, disk.Model);
                        lines.Add(line);
                        _log(line);
                    }
                    else
                    {
                        failed++;
                        string line = Locale.T("reonline.failed", disk.DiskNumber, error);
                        lines.Add(line);
                        _log(line);
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    lines.Add(Locale.T("reonline.failed", disk.DiskNumber, ex.Message));
                }
            }

            lines.Add(Locale.T("reonline.summary", ok, failed));
            _result.Text = string.Join(Environment.NewLine, lines);

            // 联机成功的盘已不在脱机清单里，刷新一次让列表与事实一致
            RefreshDisks();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // TargetService 不是 IDisposable：它没启动过，直接放引用即可（没有句柄/线程要收）
                _fallbackEngine = null;
            }
            base.Dispose(disposing);
        }
    }
}
