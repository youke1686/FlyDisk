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
// 新增（2026-12-09，施工计划第 3 批）：读取 SMART 信息窗口（需求 1 的快捷工具）。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 「读取 SMART 信息」窗口（需求 1）：**只列机械硬盘的关键参数并加中文注释**，整表可复制。
    ///
    /// 数据通路：优先用会话引擎持有的独占句柄（加速中的盘也能读），否则临时开读写句柄探测
    /// （见 <see cref="PhysicalDiskHandle.TryProbeSmartPage"/>：SMART IOCTL 要写权限，只读句柄必失败）。
    /// 读不到（USB 桥不转发）就直说"该盘/桥不支持"，不猜、不兜底。
    /// </summary>
    public sealed class SmartInfoForm : AntdUI.Window
    {
        private readonly Func<int, TargetService?> _engineLookup;

        private readonly AntdUI.Select _diskBox = new();
        private readonly AntdUI.Button _refresh = new();
        private readonly AntdUI.Button _copy = new();
        private readonly AntdUI.Input _body = new();
        private readonly AntdUI.Label _status = new();
        private readonly AntdUI.PageHeader _header = new();

        private List<PhysicalDiskInfo> _disks = new();

        public SmartInfoForm(Func<int, TargetService?> engineLookup)
        {
            _engineLookup = engineLookup;

            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            ClientSize = new Size(780, 640);
            MinimumSize = new Size(660, 540);
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = true;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            Text = Locale.T("smart.title");
            Icon = AppIcon.Current;

            BuildLayout();
            ThemeManager.Apply(this);
            UIThemeHelper.Apply(this);
            // AntdUI.Window/全局字体下，构造期设置的 AutoScaleDimensions 会被当前字体度量覆盖；
            // 在控件树建好后显式恢复设计尺寸并强制缩放一次，保证 125%/150% 下控件与字体同比例。
            AutoScaleDimensions = new SizeF(96F, 96F);
            PerformAutoScale();
            ReloadDisks();
        }

        private void BuildLayout()
        {
            _header.Dock = DockStyle.Top;
            _header.Height = 54;
            _header.Text = Locale.T("smart.title");
            _header.ShowButton = true;
            _header.ShowIcon = true;
            _header.MaximizeBox = true;
            _header.MinimizeBox = false;
            _header.DragMove = true;
            try { _header.Icon = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响窗口 */ }

            var top = new Panel { Dock = DockStyle.Top, Height = 52, Padding = new Padding(12, 8, 12, 8) };

            _diskBox.Dock = DockStyle.Left;
            _diskBox.Width = 420;
            _diskBox.SelectedIndexChanged += (s, e) => ReadSelected();

            _refresh.Dock = DockStyle.Right;
            _refresh.Width = 110;
            _refresh.Text = Locale.T("smart.refresh");
            _refresh.Click += (s, e) => ReloadDisks();

            _copy.Dock = DockStyle.Right;
            _copy.Width = 120;
            _copy.Text = Locale.T("smart.copy");
            _copy.Click += (s, e) =>
            {
                if (string.IsNullOrEmpty(_body.Text)) return;
                Clipboard.SetText(_body.Text);
                _status.Text = Locale.T("smart.copied");
            };

            top.Controls.Add(_diskBox);
            top.Controls.Add(_copy);
            top.Controls.Add(_refresh);

            _body.Dock = DockStyle.Fill;
            _body.Multiline = true;
            _body.ReadOnly = true;
            _body.WordWrap = false;
            _body.AutoScroll = true;
            _body.Tag = "ui:log";

            _status.Dock = DockStyle.Bottom;
            _status.Height = 72;
            _status.AutoSize = false;
            _status.TextMultiLine = true;
            _status.TextAlign = ContentAlignment.TopLeft;
            _status.Padding = new Padding(6, 8, 6, 0);
            _status.Tag = "ui:secondary";
            _status.Text = string.Empty;

            Controls.Add(_body);
            Controls.Add(_status);
            Controls.Add(top);
            Controls.Add(_header);
        }

        /// <summary>重新枚举物理盘（只列机械盘：需求 1 明确"只读机械硬盘的"；识别不了的按未知列出来）</summary>
        private void ReloadDisks()
        {
            _disks = new List<PhysicalDiskInfo>();
            _diskBox.Items.Clear();

            try
            {
                foreach (PhysicalDiskInfo disk in PhysicalDiskHandle.Enumerate().OrderBy(d => d.DiskNumber))
                {
                    _disks.Add(disk);
                    _diskBox.Items.Add("#" + disk.DiskNumber + "  " + disk.Model + "  " +
                                       disk.SizeText + "  " + DescribeKind(disk));
                }
            }
            catch (Exception ex)
            {
                _status.Text = Locale.T("main.msg.enumerateFailed", ex.Message);
                return;
            }

            if (_disks.Count == 0)
            {
                _status.Text = Locale.T("main.msg.noDisks");
                _body.Text = string.Empty;
                return;
            }

            _diskBox.SelectedIndex = 0;
        }

        /// <summary>机械 / 固态 / 未知（靠"寻道惩罚"判断；查询失败就是未知，不猜）</summary>
        private static string DescribeKind(PhysicalDiskInfo disk)
        {
            if (!disk.SeekPenaltyKnown) return Locale.T("smart.kind.unknown");
            return disk.IncursSeekPenalty ? Locale.T("smart.kind.hdd") : Locale.T("smart.kind.ssd");
        }

        /// <summary>读当前选中盘并渲染</summary>
        private async void ReadSelected()
        {
            int index = _diskBox.SelectedIndex;
            if (index < 0 || index >= _disks.Count) return;

            PhysicalDiskInfo disk = _disks[index];
            _status.Text = Locale.T("smart.reading");
            _body.Text = string.Empty;

            try
            {
                (SmartInfo info, bool fromSession) = await Task.Run(() => ReadSmart(disk));
                _body.Text = BuildReport(disk, info, fromSession);
                _status.Text = info.Valid ? Locale.T("smart.ok") : Locale.T("smart.unreadable");
            }
            catch (Exception ex)
            {
                _body.Text = Locale.T("smart.readFailed", ex.Message);
                _status.Text = Locale.T("smart.unreadable");
            }
        }

        /// <summary>加速中的盘用会话句柄，其余用临时探测句柄</summary>
        private (SmartInfo Info, bool FromSession) ReadSmart(PhysicalDiskInfo disk)
        {
            TargetService? engine = _engineLookup(disk.DiskNumber);
            if (engine != null && engine.TryReadSmartPage(out byte[] page))
            {
                return (SmartInfoReader.Parse(page), true);
            }

            if (PhysicalDiskHandle.TryProbeSmartPage(disk.DiskNumber, out byte[] probePage))
            {
                return (SmartInfoReader.Parse(probePage), false);
            }

            return (SmartInfo.Empty, false);
        }

        private string BuildReport(PhysicalDiskInfo disk, SmartInfo info, bool fromSession)
        {
            var sb = new StringBuilder();
            sb.AppendLine(Locale.T("smart.heading"));
            sb.AppendLine(Locale.T("smart.diskLine", disk.DiskNumber, disk.Model));
            sb.AppendLine(Locale.T("smart.serialLine", disk.SerialNumber.Length == 0 ? "—" : disk.SerialNumber,
                disk.SizeText));
            sb.AppendLine(Locale.T("smart.busLine", disk.BusType, DescribeKind(disk),
                disk.IncursSeekPenalty ? Locale.T("smart.kind.hdd") : Locale.T("smart.kind.ssd")));
            string stateText = _engineLookup(disk.DiskNumber) != null
                ? Locale.T("smart.state.accelerating")
                : disk.IsOnline ? Locale.T("smart.state.online") : Locale.T("smart.state.offline");
            sb.AppendLine(Locale.T("smart.stateLine", stateText));
            sb.AppendLine(Locale.T("smart.sourceLine", fromSession ? Locale.T("smart.source.session")
                : Locale.T("smart.source.probe")));
            sb.AppendLine();

            if (!info.Valid)
            {
                sb.AppendLine(Locale.T("smart.unreadableDetail"));
                return sb.ToString();
            }

            sb.AppendLine(Locale.T("smart.tableHeader"));
            sb.AppendLine(new string('-', 78));
            foreach (SmartAttribute attribute in info.Attributes)
            {
                string name = Locale.T("smart.attr." + attribute.Id.ToString("X2"));
                if (name.StartsWith("smart.attr.", StringComparison.Ordinal))
                {
                    name = Locale.T("smart.attr.unknown", "0x" + attribute.Id.ToString("X2"));
                }
                sb.AppendLine(string.Format("0x{0:X2}  {1,-26}{2,6}{3,6}{4,14}",
                    attribute.Id, name, attribute.Current, attribute.Worst, attribute.Raw));
            }

            sb.AppendLine();
            sb.AppendLine(Locale.T("smart.notesTitle"));
            sb.AppendLine(Locale.T("smart.note.05", info.ReallocatedSectors));
            sb.AppendLine(Locale.T("smart.note.C5", info.PendingSectors));
            sb.AppendLine(Locale.T("smart.note.C6", info.UncorrectableSectors));
            sb.AppendLine(Locale.T("smart.note.temp",
                info.TemperatureCelsius is int celsius ? celsius.ToString() : "—"));
            sb.AppendLine(Locale.T("smart.note.09", info.PowerOnHours));
            if (info.HasBadSectors)
            {
                sb.AppendLine();
                sb.AppendLine(Locale.T("smart.badSectors"));
            }

            return sb.ToString();
        }
    }
}
