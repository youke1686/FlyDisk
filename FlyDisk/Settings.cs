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
using System.Linq;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 设置对话框：**基础（左）/ 高级（右）两栏**。
    ///
    /// - 基础：L1（启用 / 两条水位）、L2 摘要 + 「L2 管理」入口、预计额外内存；
    /// - 高级：iSCSI 端点与自动登录、L1 调参、L2 调参、远程。
    ///
    /// **L2 的盘与容量不在这里配**：每块盘各自的 L2 卷 / 上限统一在「L2 管理」里维护（阶段 3/4）。
    /// 配置在**启动那一刻**被读取，所以主界面在运行时会锁住入口。
    /// </summary>
    public partial class Settings : ThemedForm, ILocalizable
    {
        private readonly DiskConfig _config;
        private readonly ToolTip _tips = new();

        /// <summary>控件登记表（见 <see cref="ILocalizable"/>）：静态文本键 → 控件</summary>
        public Dictionary<string, List<Control>> TextBindings { get; } = new();

        public Settings(DiskConfig config)
        {
            InitializeComponent();
            _config = config;
            chkEnableSsd.CheckedChanged += (s, e) => UpdateSsdUi();
            cmbL2Volume.SelectedIndexChanged += (s, e) => UpdateSsdUi();
            numL2Max.ValueChanged += (s, e) => UpdateSsdUi();

            // 静态文本全部登记在这里（Designer 里的中文初值随后被覆盖）；动态文本走 ApplyDynamicText
            Bind("settings.basicHeader", lblBasicHeader);
            Bind("settings.advancedHeader", lblAdvancedHeader);
            Bind("settings.enableMemoryCache", chkEnableCache);
            Bind("settings.eviction", lblEviction);
            Bind("settings.stop", lblStop);
            Bind("settings.l1Max", lblL1Max);
            Bind("settings.l1NoCap", chkL1NoCap);
            Bind("settings.save", btnSave);
            Bind("settings.docs", btnDocs);
            Bind("settings.groupDisk", groupBoxDisk);
            Bind("settings.listenAddress", label2);
            Bind("settings.listenPort", lblListenPort);
            Bind("settings.groupCache", groupBoxCache);
            Bind("settings.groupSsd", groupBoxSsd);
            Bind("settings.enableSsdCache", chkEnableSsd);
            Bind("settings.l2Volume", lblL2Volume);
            Bind("settings.l2Max", lblL2Max);
            Bind("settings.groupAdvancedL1", groupBoxAdvancedL1);
            Bind("settings.evictionWindow", lblEvictionWindow);
            Bind("settings.evictionGrace", lblEvictionGrace);
            Bind("settings.evictionBatch", lblEvictionBatch);
            Bind("settings.groupAdvancedL2", groupBoxAdvancedL2);
            Bind("settings.ssdConservative", lblSsdConservative);
            Bind("settings.ghostFraction", lblGhostFraction);

            LocalizationManager.Apply(this);
            ApplyTooltips();
        }

        /// <summary>登记一条「键 → 控件」（一条键可绑多个控件）</summary>
        private void Bind(string key, params Control[] controls)
        {
            if (!TextBindings.TryGetValue(key, out List<Control>? list))
            {
                list = new List<Control>();
                TextBindings[key] = list;
            }
            list.AddRange(controls);
        }

        /// <summary>动态文本：窗体标题不是控件，单独刷（见 <see cref="ILocalizable"/>）</summary>
        public void ApplyDynamicText()
        {
            Text = Locale.T("settings.title");
            // 底部估算与 L2 摘要都含数字，不在 TextBindings 里；切语言时跟着重刷
            RefreshL2Summary();
            UpdateMemoryEstimate();
            ApplyTooltips();
        }

        /// <summary>把“看不懂的设置”用一句通俗解释挂在标题/控件上；中英切换时重刷。</summary>
        private void ApplyTooltips()
        {
            _tips.SetToolTip(chkEnableCache, Locale.T("settings.tip.enableMemoryCache"));
            _tips.SetToolTip(lblEviction, Locale.T("settings.tip.eviction"));
            _tips.SetToolTip(trackEviction, Locale.T("settings.tip.eviction"));
            _tips.SetToolTip(lblStop, Locale.T("settings.tip.stop"));
            _tips.SetToolTip(trackStop, Locale.T("settings.tip.stop"));
            _tips.SetToolTip(lblEvictionWindow, Locale.T("settings.tip.evictionWindow"));
            _tips.SetToolTip(lblEvictionGrace, Locale.T("settings.tip.evictionGrace"));
            _tips.SetToolTip(lblEvictionBatch, Locale.T("settings.tip.evictionBatch"));
            _tips.SetToolTip(lblSsdConservative, Locale.T("settings.tip.ssdConservative"));
            _tips.SetToolTip(trackSsdConservative, Locale.T("settings.tip.ssdConservative"));
            _tips.SetToolTip(lblGhostFraction, Locale.T("settings.tip.ghostFraction"));
            _tips.SetToolTip(lblL1Max, Locale.T("settings.tip.l1Max"));
            _tips.SetToolTip(numL1Max, Locale.T("settings.tip.l1Max"));
            _tips.SetToolTip(chkL1NoCap, Locale.T("settings.tip.l1Max"));
            _tips.SetToolTip(label2, Locale.T("settings.tip.listenAddress"));
            _tips.SetToolTip(txtListenAddress, Locale.T("settings.tip.listenAddress"));
            _tips.SetToolTip(lblListenPort, Locale.T("settings.tip.listenPort"));
            _tips.SetToolTip(numListenPort, Locale.T("settings.tip.listenPort"));
            _tips.SetToolTip(chkEnableSsd, Locale.T("settings.tip.l2Enable"));
            _tips.SetToolTip(cmbL2Volume, Locale.T("settings.tip.l2Volume"));
            _tips.SetToolTip(numL2Max, Locale.T("settings.tip.l2Max"));
            _tips.SetToolTip(lblL2Summary, Locale.T("settings.tip.l2Summary"));
        }

        private void Settings_Load(object sender, EventArgs e)
        {
            txtListenAddress.Text = _config.ListenAddress;
            numListenPort.Value = ClampDecimal(_config.ListenPort, numListenPort.Minimum, numListenPort.Maximum);

            chkEnableCache.Checked = _config.EnableMemoryCache;

            cmbL2Volume.Items.Clear();
            foreach (System.IO.DriveInfo drive in System.IO.DriveInfo.GetDrives())
            {
                if (drive.DriveType != System.IO.DriveType.Fixed || !drive.IsReady) continue;
                string root = drive.Name.TrimEnd('\\');
                if (root.Length > 0) cmbL2Volume.Items.Add(root);
            }
            string configuredVolume = (_config.SsdCacheVolume ?? string.Empty).Trim();
            if (configuredVolume.Length > 0 && !cmbL2Volume.Items.Contains(configuredVolume))
                cmbL2Volume.Items.Add(configuredVolume);
            if (configuredVolume.Length > 0) cmbL2Volume.SelectedItem = configuredVolume;
            else if (cmbL2Volume.Items.Count > 0) cmbL2Volume.SelectedIndex = 0;

            chkEnableSsd.Checked = _config.EnableSsdCache;
            decimal l2GiB = (decimal)(_config.SsdCacheMaxBytes > 0 ? _config.SsdCacheMaxBytes : DiskConfig.DefaultL2MaxBytes)
                / (1024m * 1024 * 1024);
            numL2Max.Value = ClampDecimal(l2GiB, numL2Max.Minimum, numL2Max.Maximum);
            UpdateSsdUi();

            // 手改过 config.json 时阈值可能越界 / 两条水位互相颠倒：夹到滑块范围内并保证"淘汰线 < 停止线"
            int evictionPercent = Math.Clamp((int)Math.Round(_config.EvictionThreshold * 100),
                trackEviction.Minimum, trackEviction.Maximum - 1);
            int stopPercent = Math.Clamp((int)Math.Round(_config.StopCachingThreshold * 100),
                trackStop.Minimum + 1, trackStop.Maximum);
            if (evictionPercent >= stopPercent) evictionPercent = stopPercent - 1;

            trackEviction.Value = evictionPercent;
            trackStop.Value = stopPercent;

            // L1 硬上限：-1 = 按水位；0 = 自动 25%；正数 = 用户指定 GiB。
            chkL1NoCap.Checked = _config.L1MaxBytes < 0;
            decimal maxGiB = _config.L1MaxBytes > 0
                ? (decimal)_config.L1MaxBytes / (1024m * 1024 * 1024)
                : 0m;
            numL1Max.Value = ClampDecimal(maxGiB, numL1Max.Minimum, numL1Max.Maximum);
            numL1Max.Enabled = !chkL1NoCap.Checked;

            numEvictionWindow.Value = ClampDecimal(_config.EvictionWindowSeconds,
                numEvictionWindow.Minimum, numEvictionWindow.Maximum);
            numEvictionGrace.Value = ClampDecimal(_config.EvictionGraceSeconds,
                numEvictionGrace.Minimum, numEvictionGrace.Maximum);
            numEvictionBatch.Value = ClampDecimal(_config.EvictionBatchBlocks,
                numEvictionBatch.Minimum, numEvictionBatch.Maximum);

            int conservative = (int)Math.Round(_config.SsdConservativeThreshold * 100);
            trackSsdConservative.Value = Math.Clamp(conservative,
                trackSsdConservative.Minimum, trackSsdConservative.Maximum);
            numGhostFraction.Value = ClampDecimal((decimal)_config.SsdCacheGhostFraction,
                numGhostFraction.Minimum, numGhostFraction.Maximum);


            UpdateValueLabels();
        }

        private void UpdateSsdUi()
        {
            bool enabled = chkEnableSsd.Checked;
            cmbL2Volume.Enabled = enabled;
            numL2Max.Enabled = enabled;
            RefreshL2Summary();
            UpdateMemoryEstimate();
        }

        private static decimal ClampDecimal(decimal value, decimal min, decimal max)
            => value < min ? min : (value > max ? max : value);

        private void trackEviction_Scroll(object sender, EventArgs e)
        {
            if (trackEviction.Value >= trackStop.Value)
            {
                trackEviction.Value = trackStop.Value - 1;
            }
            UpdateValueLabels();
        }

        private void trackStop_Scroll(object sender, EventArgs e)
        {
            if (trackStop.Value <= trackEviction.Value)
            {
                trackStop.Value = trackEviction.Value + 1;
            }
            UpdateValueLabels();
        }

        private void trackSsdConservative_Scroll(object sender, EventArgs e) => UpdateValueLabels();

        private void chkL1NoCap_CheckedChanged(object? sender, EventArgs e)
        {
            numL1Max.Enabled = !chkL1NoCap.Checked;
            UpdateMemoryEstimate();
        }

        private void numL1Max_ValueChanged(object? sender, EventArgs e) => UpdateMemoryEstimate();

        private void chkCacheToggle_CheckedChanged(object sender, EventArgs e) => UpdateMemoryEstimate();

        private void UpdateValueLabels()
        {
            lblEvictionVal.Text = $"{trackEviction.Value}%";
            lblStopVal.Text = $"{trackStop.Value}%";
            lblSsdConservativeVal.Text = $"{trackSsdConservative.Value}%";

            // L1 的估算取决于「开始淘汰阈值」，所以这两个滑块一动就要重算
            UpdateMemoryEstimate();
        }

        /// <summary>L2 摘要：是否启用、缓存卷与上限</summary>
        private void RefreshL2Summary()
        {
            if (chkEnableSsd.Checked == false)
            {
                lblL2Summary.Text = Locale.T("settings.l2SummaryNone");
                return;
            }

            string volume = cmbL2Volume.SelectedItem as string ?? string.Empty;
            if (volume.Length == 0)
            {
                lblL2Summary.Text = Locale.T("settings.l2SummaryIncomplete");
                return;
            }

            long maxBytes = (long)Math.Round(numL2Max.Value * 1024m * 1024 * 1024);
            lblL2Summary.Text = Locale.T("settings.l2Summary", volume, FormatCapacity(maxBytes));
        }

        /// <summary>
        /// 刷新窗口底部的「预计额外内存」提示。
        ///
        /// 口径（与引擎同源，见 Engine/SystemMemory.cs）：
        /// - **L2 索引**：按**每份 L2 自己的块大小**折算（块大小见「L2 管理」），约 58 字节/块；
        /// - **L1 索引**：按"当前内存到开始淘汰水位的差距"估，块大小按最小值 4 KiB 算（偏保守）；
        ///   读不到系统内存时该项显示"—"。
        /// </summary>
        private void UpdateMemoryEstimate()
        {
            long maxL2Bytes = chkEnableSsd.Checked && cmbL2Volume.SelectedItem != null
                ? (long)Math.Round(numL2Max.Value * 1024m * 1024 * 1024)
                : 0;
            long l2Bytes = maxL2Bytes / ServiceConstants.DefaultBlockSize * SsdCacheService.MetadataBytesPerBlock;

            long l1Bytes = 0;
            bool l1Known = true;
            if (chkEnableCache.Checked)
            {
                if (SystemMemory.TryRead(out MemoryStatus mem))
                {
                    long total = (long)mem.TotalPhysicalBytes;
                    long used = (long)(mem.MemoryLoadPercent / 100.0 * total);
                    long headroom = (long)(trackEviction.Value / 100.0 * total) - used;
                    long configured = chkL1NoCap.Checked
                        ? -1
                        : (long)Math.Round(numL1Max.Value * 1024m * 1024 * 1024);
                    long l1Cap = CacheService.ResolveL1MaxBytes(configured, total);
                    if (l1Cap > 0 && headroom > l1Cap) headroom = l1Cap;
                    if (headroom > 0)
                    {
                        l1Bytes = headroom / ServiceConstants.DefaultBlockSize * CacheService.MetadataBytesPerBlock;
                    }
                }
                else
                {
                    l1Known = false;
                }
            }

            string l1Text = l1Known ? FormatCapacity(l1Bytes) : "—";
            string totalText = l1Known ? FormatCapacity(l2Bytes + l1Bytes) : "≥ " + FormatCapacity(l2Bytes);
            lblMemEstimate.Text = string.Format(Locale.T("settings.memEstimate"),
                totalText, FormatCapacity(l2Bytes), l1Text);
        }

        /// <summary>容量按 1024 进制显示（MiB/GiB）</summary>
        private static string FormatCapacity(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024)
            {
                return string.Format("{0:0.##} GiB", bytes / 1024.0 / 1024 / 1024);
            }
            return string.Format("{0:0.#} MiB", bytes / 1024.0 / 1024);
        }

        /// <summary>打开随程序落盘的帮助文档（不在就先补一份）。</summary>
        private void btnDocs_Click(object sender, EventArgs e)
        {
            if (HelpDocument.Open()) return;

            Dialogs.Fail(this, Locale.T("dialog.fail.openDocs"),
                string.Format(Locale.T("settings.msg.docsOpenFailed"), HelpDocument.FilePath));
        }

        private void btnSave_Click(object sender, EventArgs e)
        {
            _config.ListenAddress = string.IsNullOrWhiteSpace(txtListenAddress.Text)
                ? "127.0.0.1"
                : txtListenAddress.Text.Trim();
            _config.ListenPort = (int)numListenPort.Value;

            _config.EnableMemoryCache = chkEnableCache.Checked;
            _config.EvictionThreshold = trackEviction.Value / 100.0;
            _config.StopCachingThreshold = trackStop.Value / 100.0;
            _config.L1MaxBytes = chkL1NoCap.Checked
                ? -1
                : (long)Math.Round(numL1Max.Value * 1024m * 1024 * 1024);

            _config.EvictionWindowSeconds = (int)numEvictionWindow.Value;
            _config.EvictionGraceSeconds = (int)numEvictionGrace.Value;
            _config.EvictionBatchBlocks = (int)numEvictionBatch.Value;

            _config.SsdConservativeThreshold = trackSsdConservative.Value / 100.0;
            _config.SsdCacheGhostFraction = (double)numGhostFraction.Value;

            string l2Volume = cmbL2Volume.SelectedItem as string ?? string.Empty;
            if (chkEnableSsd.Checked && l2Volume.Length == 0)
            {
                Dialogs.Notice(this, Locale.T("settings.title"), Locale.T("settings.msg.l2VolumeRequired"));
                return;
            }
            _config.EnableSsdCache = chkEnableSsd.Checked;
            _config.SsdCacheVolume = l2Volume;
            _config.SsdCacheMaxBytes = (long)Math.Round(numL2Max.Value * 1024m * 1024 * 1024);

            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
