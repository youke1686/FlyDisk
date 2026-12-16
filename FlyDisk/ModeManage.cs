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
using System.Linq;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 「模式管理」：按盘设置 安全 / 极速（P0 收尾）。
    ///
    /// 表：盘 | 身份 | 模式 | 掉电保护 | 写回窗口 | 状态。
    /// 未配置的盘默认安全模式；编辑在副本上完成，窗口返回 OK 后才写回调用方的 DiskConfig。
    ///
    /// **当前仍是写透传**：极速模式只启用读侧（L2 激进准入 + 顺序流采样 + read-around），
    /// 写回窗口（W6-2）与掉电保护（W6-3）均已生效，窗口顶部有明确提示。
    /// </summary>
    internal static class ModeManage
    {
        public static bool Run(IWin32Window owner, DiskConfig config)
        {
            using var form = new ModeManageForm(config);
            if (form.ShowDialog(owner) != DialogResult.OK) return false;

            config.DiskModes = form.Result.Select(e => e.Clone()).ToList();
            return true;
        }
    }

    internal sealed class ModeManageForm : ThemedForm, ILocalizable
    {
        private const int RowHeight = 54;

        /// <summary>行最小宽度：列布局见 <see cref="BuildRow"/>（三档下拉比原来的两档宽）</summary>
        private const int RowWidthMin = 800;

        private readonly DiskConfig _config;
        private readonly List<ModeRow> _modeRows = new();
        private readonly List<PhysicalDiskInfo> _disks = new();
        private readonly Panel _header = new();
        private readonly Panel _rowsPanel = new();
        private readonly FlowLayoutPanel _rowsFlow = new();
        private readonly AntdUI.Label _banner = new();
        private readonly AntdUI.Label _hdrDisk = new();
        private readonly AntdUI.Label _hdrIdentity = new();
        private readonly AntdUI.Label _hdrMode = new();
        private readonly AntdUI.Label _hdrWindow = new();
        private readonly AntdUI.Label _hdrStatus = new();
        private readonly AntdUI.Button _allSafe = new();
        private readonly AntdUI.Button _allSpeed = new();
        private readonly AntdUI.Button _help = new();
        private readonly AntdUI.Button _cancel = new();
        private readonly AntdUI.Button _ok = new();
        private readonly ToolTip _tips = new();

        /// <summary>窗口 OK 后的结果（只含极速条目；安全/未配置不写配置）。</summary>
        public List<DiskModeConfig> Result { get; private set; } = new();

        public Dictionary<string, List<Control>> TextBindings { get; } = new();

        private sealed class ModeRow
        {
            public string Identity = string.Empty;
            public string DiskText = string.Empty;
            public string IdentityText = string.Empty;
            public bool Connected;
            public bool HasL2;
            public DiskModeConfig? Existing;

            public AntdUI.Panel Container = new();
            public AntdUI.Label Disk = new();
            public AntdUI.Label IdentityLabel = new();
            /// <summary>三档下拉（需求 7：安全 / 极速 / 极速·断电保护）</summary>
            public AntdUI.Select Tier = new();
            public AntdUI.InputNumber Window = new();
            public AntdUI.Label Status = new();
        }

        public ModeManageForm(DiskConfig config)
        {
            _config = config;

            // 行/按钮都是显式像素布局：按 DPI 缩放，不跟随字体行高。
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            MaximizeBox = true;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            // 860×580：嵌入「模式选择」页时刚好放进内容区（不再出现横向滚动条）
            ClientSize = new Size(860, 580);
            MinimumSize = new Size(800, 520);

            LoadDisks();
            BuildLayout();
            BuildRows();
            BuildButtons();
            BindStaticText();
            LocalizationManager.Apply(this);
            UIThemeHelper.ApplyDpiScale(this);
            UpdateBannerColor();
        }

        private void LoadDisks()
        {
            try
            {
                _disks.AddRange(PhysicalDiskHandle.Enumerate());
            }
            catch (Exception ex)
            {
                // 枚举失败（极少数非管理员/设备栈异常）时仍允许编辑已保存条目。
                LogService.DebugFile($"模式管理：枚举磁盘失败（仅显示已配置条目）：{ex.Message}");
            }

            _disks.Sort((a, b) => a.DiskNumber.CompareTo(b.DiskNumber));

            foreach (PhysicalDiskInfo disk in _disks)
            {
                string identity = PhysicalDiskHandle.DescribeIdentity(disk);
                if (identity.Length == 0) continue;
                DiskModeConfig? entry = DiskModeConfig.Find(_config.DiskModes, identity);
                _modeRows.Add(new ModeRow
                {
                    Identity = identity,
                    DiskText = DiskText.Full(disk),
                    IdentityText = identity,
                    Connected = true,
                    HasL2 = HasUsableL2(identity),
                    Existing = entry,
                });
            }

            // 已配置但当前没接上的盘：保留行，允许先改模式，避免换盘后配置丢失。
            foreach (DiskModeConfig entry in _config.DiskModes)
            {
                if (entry == null || entry.DiskIdentity.Length == 0) continue;
                if (_modeRows.Exists(r => string.Equals(r.Identity, entry.DiskIdentity, StringComparison.Ordinal))) continue;

                _modeRows.Add(new ModeRow
                {
                    Identity = entry.DiskIdentity,
                    DiskText = Locale.T("mode.offline"),
                    IdentityText = entry.DiskIdentity,
                    Connected = false,
                    HasL2 = HasUsableL2(entry.DiskIdentity),
                    Existing = entry,
                });
            }
        }

        private bool HasUsableL2(string identity)
        {
            L2DiskConfig? l2 = L2DiskConfig.Find(_config.L2Disks, identity);
            return l2 != null && l2.Enabled && !string.IsNullOrWhiteSpace(l2.CacheVolume) && l2.MaxBytes > 0;
        }

        private void BuildLayout()
        {
            _banner.Location = new Point(12, 10);
            _banner.Size = new Size(836, 44);
            _banner.AutoSize = false;
            _banner.TextMultiLine = true;
            _banner.TextAlign = ContentAlignment.MiddleLeft;
            _banner.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _banner.Tag = "ui:secondary";
            Controls.Add(_banner);

            _header.Location = new Point(12, 58);
            _header.Size = new Size(836, 24);
            _header.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            ConfigureHeader(_hdrDisk, 14, 160);
            ConfigureHeader(_hdrIdentity, 182, 168);
            ConfigureHeader(_hdrMode, 360, 182);
            ConfigureHeader(_hdrWindow, 550, 84);
            ConfigureHeader(_hdrStatus, 650, 200);
            _header.Controls.AddRange(new Control[]
            {
                _hdrDisk, _hdrIdentity, _hdrMode, _hdrWindow, _hdrStatus
            });
            Controls.Add(_header);

            _rowsPanel.Location = new Point(12, 84);
            _rowsPanel.Size = new Size(836, 418);
            _rowsPanel.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _rowsPanel.AutoScroll = true;
            _rowsPanel.ClientSizeChanged += (s, e) => ResizeRows();

            _rowsFlow.Location = new Point(0, 0);
            _rowsFlow.AutoSize = true;
            _rowsFlow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _rowsFlow.FlowDirection = FlowDirection.TopDown;
            _rowsFlow.WrapContents = false;
            _rowsPanel.Controls.Add(_rowsFlow);
            Controls.Add(_rowsPanel);
        }

        private static void ConfigureHeader(AntdUI.Label label, int x, int width)
        {
            label.Location = new Point(x, 2);
            label.Size = new Size(width, 22);
            label.AutoSize = false;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.Tag = "ui:secondary";
        }

        private void BuildRows()
        {
            foreach (ModeRow row in _modeRows)
            {
                BuildRow(row);
            }
            ResizeRows();
        }

        private void BuildRow(ModeRow row)
        {
            row.Container = new AntdUI.Panel
            {
                Height = RowHeight,
                Width = RowWidth,
                Margin = new Padding(0, 0, 0, 6),
                Radius = 10,
                BorderWidth = 1f,
                Tag = "ui:card",
            };

            row.Disk = new AntdUI.Label
            {
                Location = new Point(14, 16),
                Size = new Size(160, 24),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                Tag = "ui:card-title",
                Text = row.DiskText,
            };
            row.IdentityLabel = new AntdUI.Label
            {
                Location = new Point(182, 16),
                Size = new Size(170, 24),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                Tag = "ui:secondary",
                Text = row.IdentityText,
            };
            // 三选一档位（需求 7）：把原来「模式 + 掉电保护勾选框」两个正交控件合成一个下拉
            row.Tier = new AntdUI.Select
            {
                Location = new Point(360, 12),
                Size = new Size(182, 32),
                Radius = 8,
            };
            FillTierItems(row.Tier);
            ModeTier currentTier = row.Existing?.ResolveTier() ?? ModeTier.Safe;
            row.Tier.SelectedIndex = (int)currentTier;

            row.Window = new AntdUI.InputNumber
            {
                Location = new Point(550, 12),
                Size = new Size(90, 32),
                Minimum = CachePolicy.MinDeferredWindowMs,
                Maximum = CachePolicy.MaxDeferredWindowMs,
                Increment = 100,
                Value = Math.Clamp(row.Existing?.DeferredWindowMs ?? DiskModeConfig.DefaultDeferredWindowMs,
                    CachePolicy.MinDeferredWindowMs, CachePolicy.MaxDeferredWindowMs),
            };
            row.Status = new AntdUI.Label
            {
                Location = new Point(650, 16),
                Size = new Size(200, 24),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                Tag = "ui:secondary",
            };

            ApplyRowState(row);
            row.Tier.SelectedIndexChanged += (s, e) => ApplyRowState(row);

            row.Container.Controls.AddRange(new Control[]
            {
                row.Disk, row.IdentityLabel, row.Tier, row.Window, row.Status
            });
            _tips.SetToolTip(row.Disk, row.DiskText);
            _tips.SetToolTip(row.IdentityLabel, row.IdentityText);
            _tips.SetToolTip(row.Tier, Locale.T("mode.tier.help"));
            _tips.SetToolTip(row.Window, Locale.T("mode.col.window"));
            _rowsFlow.Controls.Add(row.Container);
        }

        private void ApplyRowState(ModeRow row)
        {
            ModeTier tier = (ModeTier)Math.Max(0, row.Tier.SelectedIndex);

            // 「极速·断电保护」必须该盘有可用 L2：没有就退回「极速」并在状态列说明原因（不静默改值）
            if (DiskModeConfig.RequiresL2(tier) && !row.HasL2)
            {
                tier = ModeTier.Speed;
                row.Tier.SelectedIndex = (int)tier;
            }

            row.Window.Enabled = tier != ModeTier.Safe;

            ThemePalette p = ThemeManager.Palette;
            if (tier == ModeTier.Safe)
            {
                row.Status.Text = Locale.T("mode.note.safe");
                row.Status.ForeColor = p.TextSecondary;
            }
            else if (!row.Connected)
            {
                row.Status.Text = Locale.T("mode.note.offline");
                row.Status.ForeColor = p.WarningText;
            }
            else if (!row.HasL2)
            {
                row.Status.Text = Locale.T("mode.note.noL2");
                row.Status.ForeColor = p.DangerForeground;
            }
            else if (tier == ModeTier.SpeedProtected)
            {
                row.Status.Text = Locale.T("mode.note.speedProtected");
                row.Status.ForeColor = p.Accent;
            }
            else
            {
                row.Status.Text = Locale.T("mode.note.speed");
                row.Status.ForeColor = p.SuccessText;
            }
            _tips.SetToolTip(row.Status, row.Status.Text);
        }

        /// <summary>三档下拉的选项（语言切换后要重建）</summary>
        private static void FillTierItems(AntdUI.Select combo)
        {
            combo.Items.Clear();
            combo.Items.Add(Locale.T("mode.tier.safe"));
            combo.Items.Add(Locale.T("mode.tier.speed"));
            combo.Items.Add(Locale.T("mode.tier.speedProtected"));
        }

        private int RowWidth => Math.Max(RowWidthMin, _rowsPanel.ClientSize.Width - 4);

        private void ResizeRows()
        {
            int width = RowWidth;
            foreach (ModeRow row in _modeRows)
            {
                row.Container.Width = width;
                // 状态列吃掉多出来的宽度；其余列保持可读的最小宽度。
                int statusWidth = Math.Max(180, width - 660);
                row.Status.Width = statusWidth;
                _hdrStatus.Width = statusWidth;
            }
        }

        private void BuildButtons()
        {
            void Place(AntdUI.Button button, int x, int width)
            {
                button.Location = new Point(x, 512);
                button.Size = new Size(width, 36);
                button.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
                Controls.Add(button);
            }

            Place(_allSafe, 12, 110);
            Place(_allSpeed, 130, 110);
            Place(_help, 248, 120);

            _cancel.Location = new Point(630, 512);
            _cancel.Size = new Size(100, 36);
            _cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            Controls.Add(_cancel);

            _ok.Location = new Point(740, 512);
            _ok.Size = new Size(108, 36);
            _ok.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _ok.Type = AntdUI.TTypeMini.Primary;
            Controls.Add(_ok);

            _allSafe.Click += (s, e) => SetAllTier(ModeTier.Safe);
            _allSpeed.Click += (s, e) => SetAllTier(ModeTier.Speed);
            _help.Click += (s, e) =>
            {
                if (!HelpDocument.Open())
                {
                    Dialogs.Fail(this, Locale.T("dialog.fail.openDocs"),
                        Locale.T("settings.msg.docsOpenFailed", HelpDocument.FilePath));
                }
            };
            _cancel.DialogResult = DialogResult.Cancel;
            _ok.Click += (s, e) =>
            {
                Result = BuildResult();
                DialogResult = DialogResult.OK;
                Close();
            };
            CancelButton = _cancel;
            AcceptButton = _ok;
        }

        private void SetAllTier(ModeTier tier)
        {
            foreach (ModeRow row in _modeRows)
            {
                // 「极速·断电保护」只对启用 L2 的盘可选，其余保持「极速」
                row.Tier.SelectedIndex = (int)(DiskModeConfig.RequiresL2(tier) && !row.HasL2 ? ModeTier.Speed : tier);
            }
        }

        private List<DiskModeConfig> BuildResult()
        {
            var result = new List<DiskModeConfig>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ModeRow row in _modeRows)
            {
                ModeTier tier = (ModeTier)Math.Max(0, row.Tier.SelectedIndex);
                if (tier == ModeTier.Safe) continue;   // 安全 = 不写条目（默认就是安全）
                if (!seen.Add(row.Identity)) continue;

                var entry = new DiskModeConfig
                {
                    DiskIdentity = row.Identity,
                    DeferredWindowMs = (int)row.Window.Value,
                    PreheatEnabled = row.Existing?.PreheatEnabled ?? true,
                };
                // 没有 L2 的盘不允许写"断电保护"（下拉已在 ApplyRowState 里挡住，这里再兜一次）
                entry.ApplyTier(tier == ModeTier.SpeedProtected && row.HasL2 ? ModeTier.SpeedProtected : ModeTier.Speed);
                result.Add(entry);
            }
            return result;
        }

        private void BindStaticText()
        {
            Bind("mode.title", this);
            Bind("mode.banner.speedReadOnly", _banner);
            Bind("mode.col.disk", _hdrDisk);
            Bind("mode.col.identity", _hdrIdentity);
            Bind("mode.col.mode", _hdrMode);
            Bind("mode.col.window", _hdrWindow);
            Bind("mode.col.status", _hdrStatus);
            Bind("mode.allSafe", _allSafe);
            Bind("mode.allSpeed", _allSpeed);
            Bind("mode.help", _help);
            Bind("mode.cancel", _cancel);
            Bind("mode.ok", _ok);
        }

        private void Bind(string key, params Control[] controls)
        {
            if (!TextBindings.TryGetValue(key, out List<Control>? list))
            {
                list = new List<Control>();
                TextBindings[key] = list;
            }
            list.AddRange(controls);
        }

        public void ApplyDynamicText()
        {
            Text = Locale.T("mode.title");

            foreach (ModeRow row in _modeRows)
            {
                int selected = row.Tier.SelectedIndex;
                FillTierItems(row.Tier);
                row.Tier.SelectedIndex = selected < 0 ? 0 : selected;
                _tips.SetToolTip(row.Tier, Locale.T("mode.tier.help"));
                _tips.SetToolTip(row.Window, Locale.T("mode.col.window"));
                ApplyRowState(row);
            }
        }

        private void UpdateBannerColor()
        {
            _banner.ForeColor = ThemeManager.Palette.WarningText;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // AntdUI 美化：统一给标题/行/按钮上色（原生主题层不碰 AntdUI 控件，见 ThemeManager）。
            UIThemeHelper.Apply(this);
            foreach (ModeRow row in _modeRows) ApplyRowState(row);
            UpdateBannerColor();
        }
    }
}
