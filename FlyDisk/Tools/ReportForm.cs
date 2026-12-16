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
// 新增（2026-12-09，施工计划第 3 批）：生成详细报告窗口（需求 1 的快捷工具）。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 「生成详细报告」窗口（需求 1）：把版本 / 系统 / 磁盘 / 配置 / 会话 / 日志尾部汇总成一份文本，
    /// 供用户反馈问题时直接贴出来。**序列号只留后 4 位、路径只留盘符**（施工计划决策 7）。
    /// </summary>
    public sealed class ReportForm : AntdUI.Window
    {
        /// <summary>日志尾部行数（够定位问题，又不至于让报告过长）</summary>
        private const int LogTailLines = 120;

        private readonly DiskConfig _config;
        private readonly Func<IReadOnlyList<CacheStats>> _snapshots;

        private readonly AntdUI.Input _body = new();
        private readonly AntdUI.Button _refresh = new();
        private readonly AntdUI.Button _copy = new();
        private readonly AntdUI.Button _save = new();
        private readonly AntdUI.Label _status = new();
        private readonly AntdUI.PageHeader _header = new();

        public ReportForm(DiskConfig config, Func<IReadOnlyList<CacheStats>> snapshots)
        {
            _config = config;
            _snapshots = snapshots;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(840, 650);
            MinimumSize = new Size(700, 580);
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = true;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            Text = Locale.T("report.title");
            Icon = AppIcon.Current;

            BuildLayout();
            ThemeManager.Apply(this);
            UIThemeHelper.Apply(this);
            UIThemeHelper.ApplyDpiScale(this);
            RefreshReport();
        }

        private void BuildLayout()
        {
            _header.Dock = DockStyle.Top;
            _header.Height = 54;
            _header.Text = Locale.T("report.title");
            _header.ShowButton = true;
            _header.ShowIcon = true;
            _header.MaximizeBox = true;
            _header.MinimizeBox = false;
            _header.DragMove = true;
            try { _header.Icon = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响窗口 */ }

            var top = new Panel { Dock = DockStyle.Top, Height = 52, Padding = new Padding(12, 8, 12, 8) };

            _refresh.Dock = DockStyle.Left;
            _refresh.Width = 110;
            _refresh.Text = Locale.T("report.refresh");
            _refresh.Click += (s, e) => RefreshReport();

            _copy.Dock = DockStyle.Right;
            _copy.Width = 120;
            _copy.Text = Locale.T("report.copy");
            _copy.Click += (s, e) =>
            {
                if (string.IsNullOrEmpty(_body.Text)) return;
                Clipboard.SetText(_body.Text);
                _status.Text = Locale.T("report.copied");
            };

            _save.Dock = DockStyle.Right;
            _save.Width = 120;
            _save.Text = Locale.T("report.save");
            _save.Click += (s, e) => SaveReport();

            top.Controls.Add(_refresh);
            top.Controls.Add(_save);
            top.Controls.Add(_copy);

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

            Controls.Add(_body);
            Controls.Add(_status);
            Controls.Add(top);
            Controls.Add(_header);
        }

        private void RefreshReport()
        {
            try
            {
                _body.Text = BuildReport();
                _status.Text = Locale.T("report.ready", (_body.Text ?? string.Empty).Length);
            }
            catch (Exception ex)
            {
                _body.Text = Locale.T("report.failed", ex.Message);
                _status.Text = Locale.T("report.failed", ex.Message);
            }
        }
        /// <summary>生成报告正文</summary>
        private string BuildReport()
        {
            var sb = new StringBuilder();
            IReadOnlyList<CacheStats> snapshots = _snapshots();

            sb.AppendLine(Locale.T("report.heading"));
            sb.AppendLine(Locale.T("report.generatedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
            sb.AppendLine(Locale.T("report.version", UpdateService.CurrentVersion));
            sb.AppendLine(Locale.T("report.runtime", Environment.Version.ToString(),
                Environment.Is64BitProcess ? "x64" : "x86", Environment.ProcessorCount));
            sb.AppendLine(Locale.T("report.os", Environment.OSVersion.VersionString));
            sb.AppendLine(Locale.T("report.configPath", ServiceConstants.ConfigFilePath));
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.cache"));
            sb.AppendLine(Locale.T("report.cache.memory", _config.EnableMemoryCache,
                _config.EvictionThreshold, _config.StopCachingThreshold,
                _config.L1MaxBytes == 0 ? Locale.T("report.cache.auto")
                    : _config.L1MaxBytes < 0 ? Locale.T("report.cache.watermark") : _config.L1MaxBytes.ToString()));
            sb.AppendLine(Locale.T("report.cache.preheat", _config.EnablePreheat,
                _config.PreheatDelaySeconds, _config.PreheatRateMBps));
            sb.AppendLine(Locale.T("report.cache.iscsi", _config.ListenAddress, _config.ListenPort,
                _config.EnableAutoIscsiLogin));
            sb.AppendLine(Locale.T("report.cache.ui", _config.Language, _config.ShowTrivia,
                _config.AutoReonlineAfterStop));
            sb.AppendLine(Locale.T("report.cache.ledger", _config.AllowRiskBypass));
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.l2"));
            if (_config.L2Disks.Count == 0)
            {
                sb.AppendLine(Locale.T("report.none"));
            }
            else
            {
                foreach (L2DiskConfig entry in _config.L2Disks)
                {
                    sb.AppendLine(Locale.T("report.l2Line", MaskIdentity(entry.DiskIdentity), entry.Enabled,
                        entry.CacheVolume, ServiceConstants.FormatBytes(entry.MaxBytes), entry.SectorsPerBlock));
                }
            }
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.modes"));
            if (_config.DiskModes.Count == 0)
            {
                sb.AppendLine(Locale.T("report.none"));
            }
            else
            {
                foreach (DiskModeConfig entry in _config.DiskModes)
                {
                    sb.AppendLine(Locale.T("report.modeLine", MaskIdentity(entry.DiskIdentity), entry.Mode,
                        entry.JournalEnabled, entry.DeferredWindowMs));
                }
            }
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.disks"));
            try
            {
                var disks = PhysicalDiskHandle.Enumerate().OrderBy(d => d.DiskNumber).ToList();
                if (disks.Count == 0) sb.AppendLine(Locale.T("report.none"));
                foreach (PhysicalDiskInfo disk in disks)
                {
                    string kind = !disk.SeekPenaltyKnown ? Locale.T("smart.kind.unknown")
                        : disk.IncursSeekPenalty ? Locale.T("smart.kind.hdd") : Locale.T("smart.kind.ssd");
                    sb.AppendLine(Locale.T("report.diskLine", disk.DiskNumber, disk.Model,
                        MaskSerial(disk.SerialNumber), disk.SizeText, disk.BusType, kind,
                        disk.IsOnline ? Locale.T("report.disk.online") : Locale.T("report.disk.offline")));
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine(Locale.T("report.failed", ex.Message));
            }
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.sessions"));
            if (snapshots.Count == 0)
            {
                sb.AppendLine(Locale.T("report.noneRunning"));
            }
            else
            {
                foreach (CacheStats stats in snapshots)
                {
                    long commands = stats.ReadCommandsTotal;
                    string hit = commands > 0
                        ? (stats.ReadFullHitCommandsTotal * 100.0 / commands).ToString("0.0") + "%"
                        : "—";
                    sb.AppendLine(Locale.T("report.sessionLine", stats.PhysicalDiskNumber, stats.DeviceModel,
                        stats.IsRunning, stats.Mode, stats.WriteStrategy, stats.JournalEnabled,
                        stats.TotalCacheSize / (1024 * 1024), stats.SsdCacheEnabled, hit,
                        stats.PendingWriteBlocks, stats.SourceGuardFaulted));
                }
            }
            sb.AppendLine();

            sb.AppendLine(Locale.T("report.section.log", LogService.DebugLogFilePath));
            sb.AppendLine(new string('-', 78));
            sb.AppendLine(ReadLogTail());
            sb.AppendLine();
            sb.AppendLine(Locale.T("report.footer"));

            return sb.ToString();
        }

        /// <summary>读诊断日志尾部；文件不存在/读不了就明说，不抛</summary>
        private static string ReadLogTail()
        {
            try
            {
                string path = LogService.DebugLogFilePath;
                if (!File.Exists(path)) return Locale.T("report.logMissing");

                string[] lines = File.ReadAllLines(path);
                IEnumerable<string> tail = lines.Length <= LogTailLines
                    ? lines
                    : lines.Skip(lines.Length - LogTailLines);
                return string.Join(Environment.NewLine, tail);
            }
            catch (Exception ex)
            {
                return Locale.T("report.failed", ex.Message);
            }
        }

        /// <summary>身份串脱敏：型号|序列号 ⇒ 型号保留、序列号只留后 4 位</summary>
        public static string MaskIdentity(string identity)
        {
            int bar = identity.IndexOf('|');
            if (bar < 0) return MaskSerial(identity);
            return identity.Substring(0, bar + 1) + MaskSerial(identity.Substring(bar + 1));
        }

        /// <summary>序列号脱敏：长度 ≤4 时全遮，否则只留后 4 位</summary>
        public static string MaskSerial(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return "—";
            serial = serial.Trim();
            if (serial.Length <= 4) return new string('*', serial.Length);
            return new string('*', serial.Length - 4) + serial.Substring(serial.Length - 4);
        }

        private void SaveReport()
        {
            using var dialog = new SaveFileDialog
            {
                Title = Locale.T("report.save"),
                FileName = "FlyDisk-report-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".txt",
                Filter = Locale.T("report.filter"),
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;

            try
            {
                File.WriteAllText(dialog.FileName, _body.Text, new UTF8Encoding(false));
                _status.Text = Locale.T("report.saved", dialog.FileName);
            }
            catch (Exception ex)
            {
                _status.Text = Locale.T("report.failed", ex.Message);
            }
        }
    }
}
