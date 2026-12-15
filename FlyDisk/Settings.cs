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
        /// - 高级：iSCSI 端点与自动登录、L1 调参、L2 调参。
    ///
    /// **L2 的盘与容量不在这里配**：每块盘各自的 L2 卷 / 上限统一在「L2 管理」里维护（阶段 3/4）。
    /// 配置在**启动那一刻**被读取，所以主界面在运行时会锁住入口。
    /// </summary>
    public partial class Settings : ThemedForm, ILocalizable
    {
        private readonly DiskConfig _config;
        /// <summary>「L2 管理」确认后的回调：把该列表立即并入全局配置并落盘；返回 null = 成功，否则为错误信息</summary>
        private readonly Func<IReadOnlyList<L2DiskConfig>, string?>? _onL2Committed;
        /// <summary>「模式管理」确认后的回调：和 L2 管理一样立即并入全局配置；返回 null = 成功</summary>
        private readonly Func<IReadOnlyList<DiskModeConfig>, string?>? _onModesCommitted;
        /// <summary>「校验 L2」回调（由宿主页面注入；独立构造时为 null，按钮隐藏）</summary>
        private readonly Action? _onVerifyL2;
        /// <summary>外观模式变更回调（由宿主立即落盘；独立构造时为 null，只预览）</summary>
        private readonly Action<string>? _onThemeModeChanged;
        private readonly ToolTip _tips = new();
        private bool _syncingTheme;

        /// <summary>显式像素布局的基线左坐标；窗口变宽时整体居中，避免右侧大片空白。</summary>
        private readonly Dictionary<Control, int> _baseLefts = new();
        private bool _layoutReady;

        /// <summary>控件登记表（见 <see cref="ILocalizable"/>）：静态文本键 → 控件</summary>
        public Dictionary<string, List<Control>> TextBindings { get; } = new();

        public Settings(DiskConfig config,
            Func<IReadOnlyList<L2DiskConfig>, string?>? onL2Committed = null,
            Func<IReadOnlyList<DiskModeConfig>, string?>? onModesCommitted = null,
            Action? onVerifyL2 = null,
            Action<string>? onThemeModeChanged = null)
        {
            InitializeComponent();
            _config = config;
            _onL2Committed = onL2Committed;
            _onModesCommitted = onModesCommitted;
            _onVerifyL2 = onVerifyL2;
            _onThemeModeChanged = onThemeModeChanged;

            // 界面开关：主页「机械硬盘小知识」（需求 5）
            chkShowTrivia.Checked = _config.ShowTrivia;

            // 开机自启（需求 6）：状态在系统任务计划里，不在 config.json 里，所以现场查一次
            chkAutoStart.Checked = AutostartService.IsEnabled();

            // 外观下拉：跟随系统 / 浅色 / 深色
            FillThemeItems();
            _syncingTheme = true;
            try { comboTheme.SelectedIndex = ThemeModeToIndex(_config.ThemeMode); }
            finally { _syncingTheme = false; }
            comboTheme.SelectedIndexChanged += (s, e) =>
            {
                if (_syncingTheme) return;
                string mode = IndexToThemeMode(e.Value);
                _config.ThemeMode = mode;
                if (_onThemeModeChanged != null) _onThemeModeChanged(mode);
                else UIThemeHelper.ApplyThemeMode(mode);
            };

            // 「校验 L2」由宿主注入；没有宿主时隐藏，避免独立构造的窗体出现死按钮
            btnVerifyL2.Visible = _onVerifyL2 != null;
            btnVerifyL2.Click += (s, e) => _onVerifyL2?.Invoke();

            // 静态文本全部登记在这里（Designer 里的中文初值随后被覆盖）；动态文本走 ApplyDynamicText
            Bind("settings.basicHeader", lblBasicHeader);
            Bind("settings.advancedHeader", lblAdvancedHeader);
            Bind("settings.enableMemoryCache", chkEnableCache);
            Bind("settings.eviction", lblEviction);
            Bind("settings.stop", lblStop);
            Bind("settings.l1Max", lblL1Max);
            Bind("settings.l1NoCap", chkL1NoCap);
            Bind("settings.preheat", chkPreheat);
            Bind("settings.groupUi", cardUi);
            Bind("settings.showTrivia", chkShowTrivia);
            Bind("settings.autoStart", chkAutoStart);
            Bind("settings.theme", lblTheme);
            Bind("settings.save", btnSave);
            Bind("settings.docs", btnDocs);
            Bind("menu.verifyL2", btnVerifyL2);
            Bind("settings.groupDisk", cardDisk);
            Bind("settings.listenAddress", label2);
            Bind("settings.listenPort", lblListenPort);
            Bind("settings.autoIscsiLogin", chkAutoIscsiLogin);
            Bind("settings.groupCache", cardCache);
            Bind("settings.groupSsd", cardSsd);
            Bind("settings.l2Manage", btnL2Manage);
            Bind("settings.modeManage", btnModeManage);
            Bind("settings.groupAdvancedL1", cardAdvancedL1);
            Bind("settings.evictionWindow", lblEvictionWindow);
            Bind("settings.evictionGrace", lblEvictionGrace);
            Bind("settings.evictionBatch", lblEvictionBatch);
            Bind("settings.groupAdvancedL2", cardAdvancedL2);
            Bind("settings.ssdConservative", lblSsdConservative);
            Bind("settings.ghostFraction", lblGhostFraction);

            LocalizationManager.Apply(this);
            ApplyTooltips();
            UIThemeHelper.ApplyDpiScale(this);
            CenterContent();
            Resize += (s, e) => CenterContent();
        }

        /// <summary>
        /// 900px 设计宽度在 125% DPI 下会变成 1500px 的宿主，控件会全部挤在左边。
        /// 这里按窗口宽度把整块内容水平居中（不缩放子控件，避免字号/文字再次变化）。
        /// </summary>
        private void CenterContent()
        {
            if (!_layoutReady)
            {
                foreach (Control control in Controls) _baseLefts[control] = control.Left;
                _layoutReady = true;
                if (ClientSize.Width <= 0) return;
            }

            int contentWidth = (int)Math.Round(900 * DeviceDpi / 96.0);
            int offset = Math.Max(0, (ClientSize.Width - contentWidth) / 2);
            foreach ((Control control, int left) in _baseLefts)
            {
                if (control.IsDisposed) continue;
                control.Left = left + offset;
            }
        }

        /// <summary>跨屏 DPI 变化：WinForms 已按新 DPI 缩放控件，这里重新按新宽度水平居中。</summary>
        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            CenterContent();
        }

        private void FillThemeItems()
        {
            int selected = comboTheme.SelectedIndex;
            _syncingTheme = true;
            try
            {
                comboTheme.Items.Clear();
                comboTheme.Items.Add(Locale.T("settings.theme.system"));
                comboTheme.Items.Add(Locale.T("settings.theme.light"));
                comboTheme.Items.Add(Locale.T("settings.theme.dark"));
                comboTheme.SelectedIndex = selected < 0 ? ThemeModeToIndex(_config.ThemeMode) : Math.Clamp(selected, 0, 2);
            }
            finally
            {
                _syncingTheme = false;
            }
        }

        private static int ThemeModeToIndex(string? mode) => ThemeManager.NormalizeThemeMode(mode) switch
        {
            ThemeManager.ThemeModeLight => 1,
            ThemeManager.ThemeModeDark => 2,
            _ => 0,
        };

        private static string IndexToThemeMode(int index) => index switch
        {
            1 => ThemeManager.ThemeModeLight,
            2 => ThemeManager.ThemeModeDark,
            _ => ThemeManager.ThemeModeSystem,
        };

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
            FillThemeItems();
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
            _tips.SetToolTip(chkPreheat, Locale.T("settings.tip.preheat"));
            _tips.SetToolTip(chkAutoStart, Locale.T("settings.tip.autoStart"));
            _tips.SetToolTip(label2, Locale.T("settings.tip.listenAddress"));
            _tips.SetToolTip(txtListenAddress, Locale.T("settings.tip.listenAddress"));
            _tips.SetToolTip(lblListenPort, Locale.T("settings.tip.listenPort"));
            _tips.SetToolTip(numListenPort, Locale.T("settings.tip.listenPort"));
            _tips.SetToolTip(chkAutoIscsiLogin, Locale.T("settings.tip.autoIscsiLogin"));
            _tips.SetToolTip(lblL2Summary, Locale.T("settings.tip.l2Summary"));
            _tips.SetToolTip(btnL2Manage, Locale.T("settings.tip.l2Manage"));
            _tips.SetToolTip(btnModeManage, Locale.T("settings.tip.modeManage"));
            _tips.SetToolTip(lblTheme, Locale.T("settings.theme.tip"));
            _tips.SetToolTip(comboTheme, Locale.T("settings.theme.tip"));
        }

        private void Settings_Load(object sender, EventArgs e)
        {
            // 设置页全部换成 AntdUI 控件：加载时统一上色 / 圆角 / 字体（见 UIThemeHelper.cs）。
            UIThemeHelper.Apply(this);
            CenterContent();

            txtListenAddress.Text = _config.ListenAddress;
            numListenPort.Value = ClampDecimal(_config.ListenPort, numListenPort.Minimum ?? 1m, numListenPort.Maximum ?? 65535m);
            chkAutoIscsiLogin.Checked = _config.EnableAutoIscsiLogin;

            chkEnableCache.Checked = _config.EnableMemoryCache;
            chkPreheat.Checked = _config.EnablePreheat;

            // 手改过 config.json 时阈值可能越界 / 两条水位互相颠倒：夹到滑块范围内并保证"淘汰线 < 停止线"
            int evictionPercent = Math.Clamp((int)Math.Round(_config.EvictionThreshold * 100),
                trackEviction.MinValue, trackEviction.MaxValue - 1);
            int stopPercent = Math.Clamp((int)Math.Round(_config.StopCachingThreshold * 100),
                trackStop.MinValue + 1, trackStop.MaxValue);
            if (evictionPercent >= stopPercent) evictionPercent = stopPercent - 1;

            trackEviction.Value = evictionPercent;
            trackStop.Value = stopPercent;

            // L1 硬上限：-1 = 按水位；0 = 自动 25%；正数 = 用户指定 GiB。
            chkL1NoCap.Checked = _config.L1MaxBytes < 0;
            decimal maxGiB = _config.L1MaxBytes > 0
                ? (decimal)_config.L1MaxBytes / (1024m * 1024 * 1024)
                : 0m;
            numL1Max.Value = ClampDecimal(maxGiB, numL1Max.Minimum ?? 0m, numL1Max.Maximum ?? 1024m);
            numL1Max.Enabled = !chkL1NoCap.Checked;

            numEvictionWindow.Value = ClampDecimal(_config.EvictionWindowSeconds,
                numEvictionWindow.Minimum ?? 1m, numEvictionWindow.Maximum ?? 86400m);
            numEvictionGrace.Value = ClampDecimal(_config.EvictionGraceSeconds,
                numEvictionGrace.Minimum ?? 0m, numEvictionGrace.Maximum ?? 3600m);
            numEvictionBatch.Value = ClampDecimal(_config.EvictionBatchBlocks,
                numEvictionBatch.Minimum ?? 1m, numEvictionBatch.Maximum ?? 65536m);

            int conservative = (int)Math.Round(_config.SsdConservativeThreshold * 100);
            trackSsdConservative.Value = Math.Clamp(conservative,
                trackSsdConservative.MinValue, trackSsdConservative.MaxValue);
            numGhostFraction.Value = ClampDecimal((decimal)_config.SsdCacheGhostFraction,
                numGhostFraction.Minimum ?? 0m, numGhostFraction.Maximum ?? 4m);


            RefreshL2Summary();
            UpdateValueLabels();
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

        /// <summary>L2 摘要：有几块盘配了 L2、合计上限多少（具体行在「L2 管理」里改）</summary>
        private void RefreshL2Summary()
        {
            List<L2DiskConfig> configured = _config.L2Disks
                .Where(e => e.Enabled && !string.IsNullOrWhiteSpace(e.CacheVolume))
                .ToList();
            long total = configured.Sum(e => e.MaxBytes);
            lblL2Summary.Text = configured.Count == 0
                ? Locale.T("settings.l2SummaryNone")
                : Locale.T("settings.l2Summary", configured.Count, FormatCapacity(total));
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
            long l2Bytes = _config.L2Disks
                .Where(e => e.Enabled && !string.IsNullOrWhiteSpace(e.CacheVolume))
                .Sum(L2IndexBytes);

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

        /// <summary>一份 L2 的索引内存估算（按它自己的块大小；扇区快照缺失时按 512 B 估）</summary>
        private static long L2IndexBytes(L2DiskConfig entry)
        {
            int sector = entry.BytesPerSector > 0 ? entry.BytesPerSector : 512;
            int sectors = entry.SectorsPerBlock > 0
                ? entry.SectorsPerBlock : BlockGeometry.PreferredMinSectorsFor(sector);
            long blockBytes = (long)sectors * sector;
            if (blockBytes <= 0) return 0;
            return entry.MaxBytes / blockBytes * SsdCacheService.MetadataBytesPerBlock;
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

        /// <summary>
        /// 「L2 管理」：维护**每块盘**的 L2 卷与上限（见 <see cref="L2Manage"/>）。
        /// 与 L2 是否正在运行无关；它的「确定」**立即生效并落盘**（不随本窗口的「取消」回滚）。
        /// </summary>
        private void btnL2Manage_Click(object sender, EventArgs e)
        {
            if (!L2Manage.Run(this, _config)) return;
            RefreshL2Summary();
            UpdateMemoryEstimate();

            // L2 管理有自己的「确定」⇒ 立即落盘并同步到全局配置，不依赖本窗口的「保存」
            string? error = _onL2Committed?.Invoke(_config.L2Disks);
            if (error != null)
            {
                Dialogs.Fail(this, Locale.T("dialog.fail.configSave"),
                    Locale.T("main.msg.configSaveFailed", error, ServiceConstants.ConfigFilePath));
            }
        }

        /// <summary>
        /// 「模式管理」：与「L2 管理」同口径——它自己的「确定」立即生效并落盘，
        /// 不随本窗口的「取消」回滚（避免用户改完模式、关掉设置后被静默丢弃）。
        /// </summary>
        private void btnModeManage_Click(object sender, EventArgs e)
        {
            if (!ModeManage.Run(this, _config)) return;

            string? error = _onModesCommitted?.Invoke(_config.DiskModes);
            if (error != null)
            {
                Dialogs.Fail(this, Locale.T("dialog.fail.configSave"),
                    Locale.T("main.msg.configSaveFailed", error, ServiceConstants.ConfigFilePath));
            }
        }

        /// <summary>打开随程序落盘的帮助文档（不在就先补一份）。</summary>
        private void btnDocs_Click(object sender, EventArgs e)
        {
            if (HelpDocument.Open()) return;

            Dialogs.Fail(this, Locale.T("dialog.fail.openDocs"),
                string.Format(Locale.T("settings.msg.docsOpenFailed"), HelpDocument.FilePath));
        }

        /// <summary>
        /// 供「快速设置」页宿主调用：等同于点本窗体的「确定并保存」。
        /// 页内空间比独立对话框矮，底部按钮可能落在滚动区外，宿主在页面顶部另给一个保存入口。
        /// </summary>
        internal void ApplyAndClose() => btnSave_Click(this, EventArgs.Empty);

        private void btnSave_Click(object sender, EventArgs e)
        {
            _config.ListenAddress = string.IsNullOrWhiteSpace(txtListenAddress.Text)
                ? "127.0.0.1"
                : txtListenAddress.Text.Trim();
            _config.ListenPort = (int)numListenPort.Value;
            _config.EnableAutoIscsiLogin = chkAutoIscsiLogin.Checked;

            _config.EnableMemoryCache = chkEnableCache.Checked;
            _config.EnablePreheat = chkPreheat.Checked;
            _config.ShowTrivia = chkShowTrivia.Checked;

            // 开机自启：与系统任务计划对齐（失败就停在这里，不关闭窗口）
            bool wantAutostart = chkAutoStart.Checked;
            if (wantAutostart != AutostartService.IsEnabled())
            {
                bool applied = wantAutostart
                    ? AutostartService.TryEnable(out string autostartError)
                    : AutostartService.TryDisable(out autostartError);
                if (!applied)
                {
                    Dialogs.Fail(this, Locale.T("settings.autoStartFailedTitle"),
                        Locale.T("settings.autoStartFailed", autostartError));
                    chkAutoStart.Checked = AutostartService.IsEnabled();
                    return;
                }
            }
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


            // L2 的每盘条目由「L2 管理」直接改在 _config.L2Disks 上；这里不覆盖。
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
