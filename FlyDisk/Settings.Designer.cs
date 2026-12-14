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
// 2026-12-10 AntdUI 美化（设置页，第二批）：
//   - 去掉页面顶部标题/按钮：校验 L2 移到下方「帮助文档」和「确定并保存」之间；
//   - L1 上限的数值框紧贴标签，右侧「按水位」复选框加宽，不再被挤掉；
//   - 界面区两个复选框统一成"大勾选框 + 可换行文案"的两行布局；
//   - 新增「外观」下拉（跟随系统/浅色/深色）；
//   - 所有按钮/输入框/卡片统一 12px 圆角（由 UIThemeHelper 统一设置）。

using System;
using System.Drawing;
using System.Windows.Forms;

namespace FlyDisk
{
    partial class Settings
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        private void InitializeComponent()
        {
            chkEnableCache = new RoundedCheckbox();
            lblBasicHeader = new AntdUI.Label();
            lblAdvancedHeader = new AntdUI.Label();
            lblEviction = new AntdUI.Label();
            trackEviction = new AntdUI.Slider();
            lblStop = new AntdUI.Label();
            trackStop = new AntdUI.Slider();
            btnSave = new AntdUI.Button();
            btnDocs = new AntdUI.Button();
            btnVerifyL2 = new AntdUI.Button();
            cardUi = new UiCard();
            chkShowTrivia = new RoundedCheckbox();
            chkAutoStart = new RoundedCheckbox();
            lblTheme = new AntdUI.Label();
            comboTheme = new AntdUI.Select();
            lblEvictionVal = new AntdUI.Label();
            lblStopVal = new AntdUI.Label();
            lblL1Max = new AntdUI.Label();
            numL1Max = new AntdUI.InputNumber();
            chkL1NoCap = new RoundedCheckbox();
            cardCache = new UiCard();
            cardSsd = new UiCard();
            lblL2Summary = new AntdUI.Label();
            btnL2Manage = new AntdUI.Button();
            btnModeManage = new AntdUI.Button();
            chkPreheat = new RoundedCheckbox();
            lblMemEstimate = new AntdUI.Label();
            cardDisk = new UiCard();
            label2 = new AntdUI.Label();
            txtListenAddress = new AntdUI.Input();
            lblListenPort = new AntdUI.Label();
            numListenPort = new AntdUI.InputNumber();
            chkAutoIscsiLogin = new RoundedCheckbox();
            cardAdvancedL1 = new UiCard();
            lblEvictionWindow = new AntdUI.Label();
            numEvictionWindow = new AntdUI.InputNumber();
            lblEvictionGrace = new AntdUI.Label();
            numEvictionGrace = new AntdUI.InputNumber();
            lblEvictionBatch = new AntdUI.Label();
            numEvictionBatch = new AntdUI.InputNumber();
            cardAdvancedL2 = new UiCard();
            lblSsdConservative = new AntdUI.Label();
            trackSsdConservative = new AntdUI.Slider();
            lblSsdConservativeVal = new AntdUI.Label();
            lblGhostFraction = new AntdUI.Label();
            numGhostFraction = new AntdUI.InputNumber();
            cardCache.SuspendLayout();
            cardSsd.SuspendLayout();
            cardUi.SuspendLayout();
            cardDisk.SuspendLayout();
            cardAdvancedL1.SuspendLayout();
            cardAdvancedL2.SuspendLayout();
            SuspendLayout();
            // 
            // lblBasicHeader / lblAdvancedHeader
            // 
            lblBasicHeader.AutoSize = false;
            lblBasicHeader.Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold, GraphicsUnit.Point, 134);
            lblBasicHeader.Location = new Point(20, 2);
            lblBasicHeader.Name = "lblBasicHeader";
            lblBasicHeader.Size = new Size(220, 28);
            lblBasicHeader.TabIndex = 0;
            lblBasicHeader.Tag = "ui:section";
            lblBasicHeader.Text = "基础";
            lblBasicHeader.TextAlign = ContentAlignment.MiddleLeft;
            lblAdvancedHeader.AutoSize = false;
            lblAdvancedHeader.Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold, GraphicsUnit.Point, 134);
            lblAdvancedHeader.Location = new Point(460, 2);
            lblAdvancedHeader.Name = "lblAdvancedHeader";
            lblAdvancedHeader.Size = new Size(220, 28);
            lblAdvancedHeader.TabIndex = 1;
            lblAdvancedHeader.Tag = "ui:section";
            lblAdvancedHeader.Text = "高级";
            lblAdvancedHeader.TextAlign = ContentAlignment.MiddleLeft;
            // 
            // cardCache（内存缓存 L1）
            // 
            cardCache.Controls.Add(chkEnableCache);
            cardCache.Controls.Add(lblEviction);
            cardCache.Controls.Add(lblEvictionVal);
            cardCache.Controls.Add(trackEviction);
            cardCache.Controls.Add(lblStop);
            cardCache.Controls.Add(lblStopVal);
            cardCache.Controls.Add(trackStop);
            cardCache.Controls.Add(lblL1Max);
            cardCache.Controls.Add(numL1Max);
            cardCache.Controls.Add(chkL1NoCap);
            cardCache.Location = new Point(20, 30);
            cardCache.Name = "cardCache";
            cardCache.Size = new Size(420, 236);
            cardCache.TabIndex = 0;
            cardCache.Tag = "ui:card";
            cardCache.Text = "内存缓存（L1）";
            // 
            chkEnableCache.AutoSize = false;
            chkEnableCache.Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Regular, GraphicsUnit.Point, 134);
            chkEnableCache.Location = new Point(18, 40);
            chkEnableCache.Name = "chkEnableCache";
            chkEnableCache.Size = new Size(260, 34);
            chkEnableCache.TabIndex = 0;
            chkEnableCache.Text = "启用内存缓存";
            chkEnableCache.CheckedChanged += (s, e) => chkCacheToggle_CheckedChanged(s, EventArgs.Empty);
            // 
            lblEviction.AutoSize = false;
            lblEviction.Location = new Point(18, 74);
            lblEviction.Name = "lblEviction";
            lblEviction.Size = new Size(300, 24);
            lblEviction.TabIndex = 1;
            lblEviction.Text = "开始淘汰阈值 (内存):";
            lblEviction.TextAlign = ContentAlignment.MiddleLeft;
            // 
            trackEviction.Location = new Point(18, 96);
            trackEviction.Name = "trackEviction";
            trackEviction.Size = new Size(320, 38);
            trackEviction.TabIndex = 2;
            trackEviction.MaxValue = 100;
            trackEviction.MinValue = 0;
            trackEviction.Value = 80;
            trackEviction.Dots = true;
            trackEviction.ValueChanged += (s, e) => trackEviction_Scroll(s, EventArgs.Empty);
            // 
            lblEvictionVal.AutoSize = false;
            lblEvictionVal.Font = new Font("Consolas", 12F, FontStyle.Bold, GraphicsUnit.Point, 134);
            lblEvictionVal.Location = new Point(346, 96);
            lblEvictionVal.Name = "lblEvictionVal";
            lblEvictionVal.Size = new Size(58, 38);
            lblEvictionVal.TabIndex = 3;
            lblEvictionVal.Text = "80%";
            lblEvictionVal.TextAlign = ContentAlignment.MiddleLeft;
            // 
            lblStop.AutoSize = false;
            lblStop.Location = new Point(18, 136);
            lblStop.Name = "lblStop";
            lblStop.Size = new Size(300, 24);
            lblStop.TabIndex = 4;
            lblStop.Text = "停止缓存阈值 (内存):";
            lblStop.TextAlign = ContentAlignment.MiddleLeft;
            // 
            trackStop.Location = new Point(18, 158);
            trackStop.Name = "trackStop";
            trackStop.Size = new Size(320, 38);
            trackStop.TabIndex = 5;
            trackStop.MaxValue = 100;
            trackStop.MinValue = 0;
            trackStop.Value = 90;
            trackStop.Dots = true;
            trackStop.ValueChanged += (s, e) => trackStop_Scroll(s, EventArgs.Empty);
            // 
            lblStopVal.AutoSize = false;
            lblStopVal.Font = new Font("Consolas", 12F, FontStyle.Bold, GraphicsUnit.Point, 134);
            lblStopVal.Location = new Point(346, 158);
            lblStopVal.Name = "lblStopVal";
            lblStopVal.Size = new Size(58, 38);
            lblStopVal.TabIndex = 6;
            lblStopVal.Text = "90%";
            lblStopVal.TextAlign = ContentAlignment.MiddleLeft;
            // 
            lblL1Max.AutoSize = false;
            lblL1Max.Location = new Point(18, 200);
            lblL1Max.Name = "lblL1Max";
            lblL1Max.Size = new Size(112, 30);
            lblL1Max.TabIndex = 7;
            lblL1Max.Text = "L1 上限 (GiB):";
            lblL1Max.TextAlign = ContentAlignment.MiddleLeft;
            // 
            numL1Max.DecimalPlaces = 1;
            numL1Max.Increment = new decimal(new int[] { 1, 0, 0, 0 });
            numL1Max.Location = new Point(132, 196);
            numL1Max.Maximum = new decimal(new int[] { 1024, 0, 0, 0 });
            numL1Max.Minimum = new decimal(new int[] { 0, 0, 0, 0 });
            numL1Max.Name = "numL1Max";
            numL1Max.Size = new Size(100, 38);
            numL1Max.TabIndex = 8;
            numL1Max.Value = new decimal(new int[] { 0, 0, 0, 0 });
            numL1Max.ValueChanged += (s, e) => numL1Max_ValueChanged(s, EventArgs.Empty);
            // 
            chkL1NoCap.AutoSize = false;
            chkL1NoCap.Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Regular, GraphicsUnit.Point, 134);
            chkL1NoCap.Location = new Point(242, 199);
            chkL1NoCap.Name = "chkL1NoCap";
            chkL1NoCap.Size = new Size(164, 32);
            chkL1NoCap.TabIndex = 9;
            chkL1NoCap.Text = "按水位（不限）";
            chkL1NoCap.CheckedChanged += (s, e) => chkL1NoCap_CheckedChanged(s, EventArgs.Empty);
            // 
            // cardSsd（SSD 二级缓存 L2）
            // 
            cardSsd.Controls.Add(lblL2Summary);
            cardSsd.Controls.Add(btnL2Manage);
            cardSsd.Controls.Add(btnModeManage);
            cardSsd.Controls.Add(chkPreheat);
            cardSsd.Location = new Point(20, 274);
            cardSsd.Name = "cardSsd";
            cardSsd.Size = new Size(420, 150);
            cardSsd.TabIndex = 1;
            cardSsd.Tag = "ui:card";
            cardSsd.Text = "SSD 二级缓存（L2，每盘独立配置）";
            // 
            lblL2Summary.AutoSize = false;
            lblL2Summary.Location = new Point(18, 42);
            lblL2Summary.Name = "lblL2Summary";
            lblL2Summary.Size = new Size(384, 32);
            lblL2Summary.TabIndex = 0;
            lblL2Summary.Tag = "ui:secondary";
            lblL2Summary.Text = "尚未配置 L2";
            lblL2Summary.TextAlign = ContentAlignment.MiddleLeft;
            // 
            chkPreheat.AutoSize = false;
            chkPreheat.Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Regular, GraphicsUnit.Point, 134);
            chkPreheat.Location = new Point(18, 76);
            chkPreheat.Name = "chkPreheat";
            chkPreheat.Size = new Size(384, 34);
            chkPreheat.TabIndex = 3;
            chkPreheat.Text = "启动后预热（仅极速盘，只读 L2）";
            // 
            btnL2Manage.Location = new Point(18, 108);
            btnL2Manage.Name = "btnL2Manage";
            btnL2Manage.Size = new Size(180, 40);
            btnL2Manage.TabIndex = 1;
            btnL2Manage.Text = "L2 管理";
            btnL2Manage.Click += btnL2Manage_Click;
            // 
            btnModeManage.Location = new Point(210, 108);
            btnModeManage.Name = "btnModeManage";
            btnModeManage.Size = new Size(180, 40);
            btnModeManage.TabIndex = 2;
            btnModeManage.Text = "模式管理";
            btnModeManage.Click += btnModeManage_Click;
            // 
            // cardUi（界面：小知识 / 开机自启 / 外观）
            // 
            cardUi.Controls.Add(chkShowTrivia);
            cardUi.Controls.Add(chkAutoStart);
            cardUi.Controls.Add(lblTheme);
            cardUi.Controls.Add(comboTheme);
            cardUi.Location = new Point(20, 428);
            cardUi.Name = "cardUi";
            cardUi.Size = new Size(420, 172);
            cardUi.TabIndex = 9;
            cardUi.Tag = "ui:card";
            cardUi.Text = "界面";
            // 
            chkShowTrivia.AutoSize = false;
            chkShowTrivia.Checked = true;
            chkShowTrivia.CheckState = CheckState.Checked;
            chkShowTrivia.Location = new Point(18, 38);
            chkShowTrivia.Name = "chkShowTrivia";
            chkShowTrivia.Size = new Size(384, 50);
            chkShowTrivia.TabIndex = 0;
            // 
            chkAutoStart.Location = new Point(18, 90);
            chkAutoStart.Name = "chkAutoStart";
            chkAutoStart.Size = new Size(384, 42);
            chkAutoStart.TabIndex = 2;
            // 
            lblTheme.AutoSize = false;
            lblTheme.Location = new Point(18, 136);
            lblTheme.Name = "lblTheme";
            lblTheme.Size = new Size(70, 32);
            lblTheme.TabIndex = 4;
            lblTheme.Text = "外观:";
            lblTheme.TextAlign = ContentAlignment.MiddleLeft;
            // 
            comboTheme.Location = new Point(92, 132);
            comboTheme.Name = "comboTheme";
            comboTheme.Size = new Size(310, 38);
            comboTheme.TabIndex = 5;
            // 
            // cardDisk（iSCSI 端点）
            // 
            cardDisk.Controls.Add(label2);
            cardDisk.Controls.Add(txtListenAddress);
            cardDisk.Controls.Add(lblListenPort);
            cardDisk.Controls.Add(numListenPort);
            cardDisk.Controls.Add(chkAutoIscsiLogin);
            cardDisk.Location = new Point(460, 30);
            cardDisk.Name = "cardDisk";
            cardDisk.Size = new Size(420, 146);
            cardDisk.TabIndex = 3;
            cardDisk.Tag = "ui:card";
            cardDisk.Text = "iSCSI 端点";
            // 
            label2.AutoSize = false;
            label2.Location = new Point(18, 42);
            label2.Name = "label2";
            label2.Size = new Size(100, 30);
            label2.TabIndex = 0;
            label2.Text = "监听地址:";
            label2.TextAlign = ContentAlignment.MiddleLeft;
            // 
            txtListenAddress.Location = new Point(130, 40);
            txtListenAddress.Name = "txtListenAddress";
            txtListenAddress.Size = new Size(270, 36);
            txtListenAddress.TabIndex = 1;
            // 
            lblListenPort.AutoSize = false;
            lblListenPort.Location = new Point(18, 86);
            lblListenPort.Name = "lblListenPort";
            lblListenPort.Size = new Size(100, 30);
            lblListenPort.TabIndex = 2;
            lblListenPort.Text = "监听端口:";
            lblListenPort.TextAlign = ContentAlignment.MiddleLeft;
            // 
            numListenPort.Location = new Point(130, 82);
            numListenPort.Maximum = new decimal(new int[] { 65535, 0, 0, 0 });
            numListenPort.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
            numListenPort.Name = "numListenPort";
            numListenPort.Size = new Size(110, 36);
            numListenPort.TabIndex = 3;
            numListenPort.Value = new decimal(new int[] { 3260, 0, 0, 0 });
            // 
            chkAutoIscsiLogin.AutoSize = false;
            chkAutoIscsiLogin.Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Regular, GraphicsUnit.Point, 134);
            chkAutoIscsiLogin.Location = new Point(18, 114);
            chkAutoIscsiLogin.Name = "chkAutoIscsiLogin";
            chkAutoIscsiLogin.Size = new Size(384, 32);
            chkAutoIscsiLogin.TabIndex = 4;
            chkAutoIscsiLogin.Text = "启用自动 iSCSI 登录（关闭后需手动挂载）";
            // 
            // cardAdvancedL1（L1 调参）
            // 
            cardAdvancedL1.Controls.Add(lblEvictionWindow);
            cardAdvancedL1.Controls.Add(numEvictionWindow);
            cardAdvancedL1.Controls.Add(lblEvictionGrace);
            cardAdvancedL1.Controls.Add(numEvictionGrace);
            cardAdvancedL1.Controls.Add(lblEvictionBatch);
            cardAdvancedL1.Controls.Add(numEvictionBatch);
            cardAdvancedL1.Location = new Point(460, 182);
            cardAdvancedL1.Name = "cardAdvancedL1";
            cardAdvancedL1.Size = new Size(420, 150);
            cardAdvancedL1.TabIndex = 4;
            cardAdvancedL1.Tag = "ui:card";
            cardAdvancedL1.Text = "L1 调参";
            // 
            lblEvictionWindow.AutoSize = false;
            lblEvictionWindow.Location = new Point(18, 42);
            lblEvictionWindow.Name = "lblEvictionWindow";
            lblEvictionWindow.Size = new Size(150, 30);
            lblEvictionWindow.TabIndex = 0;
            lblEvictionWindow.Text = "淘汰窗口 (秒):";
            lblEvictionWindow.TextAlign = ContentAlignment.MiddleLeft;
            numEvictionWindow.Location = new Point(180, 38);
            numEvictionWindow.Maximum = new decimal(new int[] { 86400, 0, 0, 0 });
            numEvictionWindow.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
            numEvictionWindow.Name = "numEvictionWindow";
            numEvictionWindow.Size = new Size(110, 36);
            numEvictionWindow.TabIndex = 1;
            numEvictionWindow.Value = new decimal(new int[] { 3600, 0, 0, 0 });
            lblEvictionGrace.AutoSize = false;
            lblEvictionGrace.Location = new Point(18, 80);
            lblEvictionGrace.Name = "lblEvictionGrace";
            lblEvictionGrace.Size = new Size(150, 30);
            lblEvictionGrace.TabIndex = 2;
            lblEvictionGrace.Text = "淘汰宽限 (秒):";
            lblEvictionGrace.TextAlign = ContentAlignment.MiddleLeft;
            numEvictionGrace.Location = new Point(180, 76);
            numEvictionGrace.Maximum = new decimal(new int[] { 3600, 0, 0, 0 });
            numEvictionGrace.Minimum = new decimal(new int[] { 0, 0, 0, 0 });
            numEvictionGrace.Name = "numEvictionGrace";
            numEvictionGrace.Size = new Size(110, 36);
            numEvictionGrace.TabIndex = 3;
            numEvictionGrace.Value = new decimal(new int[] { 2, 0, 0, 0 });
            lblEvictionBatch.AutoSize = false;
            lblEvictionBatch.Location = new Point(18, 118);
            lblEvictionBatch.Name = "lblEvictionBatch";
            lblEvictionBatch.Size = new Size(150, 30);
            lblEvictionBatch.TabIndex = 4;
            lblEvictionBatch.Text = "单次淘汰块数:";
            lblEvictionBatch.TextAlign = ContentAlignment.MiddleLeft;
            numEvictionBatch.Location = new Point(180, 114);
            numEvictionBatch.Maximum = new decimal(new int[] { 65536, 0, 0, 0 });
            numEvictionBatch.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
            numEvictionBatch.Name = "numEvictionBatch";
            numEvictionBatch.Size = new Size(110, 36);
            numEvictionBatch.TabIndex = 5;
            numEvictionBatch.Value = new decimal(new int[] { 256, 0, 0, 0 });
            // 
            // cardAdvancedL2（L2 调参）
            // 
            cardAdvancedL2.Controls.Add(lblSsdConservative);
            cardAdvancedL2.Controls.Add(trackSsdConservative);
            cardAdvancedL2.Controls.Add(lblSsdConservativeVal);
            cardAdvancedL2.Controls.Add(lblGhostFraction);
            cardAdvancedL2.Controls.Add(numGhostFraction);
            cardAdvancedL2.Location = new Point(460, 340);
            cardAdvancedL2.Name = "cardAdvancedL2";
            cardAdvancedL2.Size = new Size(420, 150);
            cardAdvancedL2.TabIndex = 5;
            cardAdvancedL2.Tag = "ui:card";
            cardAdvancedL2.Text = "L2 调参";
            // 
            lblSsdConservative.AutoSize = false;
            lblSsdConservative.Location = new Point(18, 42);
            lblSsdConservative.Name = "lblSsdConservative";
            lblSsdConservative.Size = new Size(220, 24);
            lblSsdConservative.TabIndex = 0;
            lblSsdConservative.Text = "保守线 (占用率):";
            lblSsdConservative.TextAlign = ContentAlignment.MiddleLeft;
            trackSsdConservative.Location = new Point(18, 66);
            trackSsdConservative.Name = "trackSsdConservative";
            trackSsdConservative.Size = new Size(320, 38);
            trackSsdConservative.TabIndex = 1;
            trackSsdConservative.MaxValue = 99;
            trackSsdConservative.MinValue = 50;
            trackSsdConservative.Value = 80;
            trackSsdConservative.Dots = true;
            trackSsdConservative.ValueChanged += (s, e) => trackSsdConservative_Scroll(s, EventArgs.Empty);
            lblSsdConservativeVal.AutoSize = false;
            lblSsdConservativeVal.Font = new Font("Consolas", 12F, FontStyle.Bold, GraphicsUnit.Point, 134);
            lblSsdConservativeVal.Location = new Point(346, 66);
            lblSsdConservativeVal.Name = "lblSsdConservativeVal";
            lblSsdConservativeVal.Size = new Size(58, 38);
            lblSsdConservativeVal.TabIndex = 2;
            lblSsdConservativeVal.Text = "80%";
            lblSsdConservativeVal.TextAlign = ContentAlignment.MiddleLeft;
            lblGhostFraction.AutoSize = false;
            lblGhostFraction.Location = new Point(18, 112);
            lblGhostFraction.Name = "lblGhostFraction";
            lblGhostFraction.Size = new Size(150, 26);
            lblGhostFraction.TabIndex = 3;
            lblGhostFraction.Text = "ghost 倍率:";
            lblGhostFraction.TextAlign = ContentAlignment.MiddleLeft;
            numGhostFraction.DecimalPlaces = 2;
            numGhostFraction.Increment = new decimal(new int[] { 1, 0, 0, 65536 });
            numGhostFraction.Location = new Point(180, 108);
            numGhostFraction.Maximum = new decimal(new int[] { 4, 0, 0, 0 });
            numGhostFraction.Minimum = new decimal(new int[] { 0, 0, 0, 0 });
            numGhostFraction.Name = "numGhostFraction";
            numGhostFraction.Size = new Size(110, 36);
            numGhostFraction.TabIndex = 4;
            numGhostFraction.Value = new decimal(new int[] { 1, 0, 0, 0 });
            // 
            // lblMemEstimate（预计额外内存，放在右侧按钮下方）
            // 
            lblMemEstimate.AutoSize = false;
            lblMemEstimate.ForeColor = SystemColors.GrayText;
            lblMemEstimate.Location = new Point(460, 552);
            lblMemEstimate.Name = "lblMemEstimate";
            lblMemEstimate.Size = new Size(420, 40);
            lblMemEstimate.TabIndex = 2;
            lblMemEstimate.Tag = "ui:secondary";
            lblMemEstimate.TextAlign = ContentAlignment.MiddleLeft;
            // 
            // 底部按钮：帮助文档 / 校验 L2 / 确定并保存
            // 
            btnDocs.Location = new Point(540, 502);
            btnDocs.Name = "btnDocs";
            btnDocs.Size = new Size(110, 42);
            btnDocs.TabIndex = 7;
            btnDocs.Text = "帮助文档";
            btnDocs.Click += btnDocs_Click;
            // 
            btnVerifyL2.Location = new Point(660, 502);
            btnVerifyL2.Name = "btnVerifyL2";
            btnVerifyL2.Size = new Size(110, 42);
            btnVerifyL2.TabIndex = 8;
            btnVerifyL2.Text = "校验 L2";
            btnVerifyL2.Visible = false;
            // 
            btnSave.Location = new Point(780, 502);
            btnSave.Name = "btnSave";
            btnSave.Size = new Size(110, 42);
            btnSave.TabIndex = 9;
            btnSave.Text = "确定并保存";
            btnSave.Type = AntdUI.TTypeMini.Primary;
            btnSave.Click += btnSave_Click;
            // 
            // Settings
            // 
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            // 高度留出 20（逻辑）底部余量：原来 600 刚好等于内容底边，
            // 圆角卡片的下边框会贴在窗口边缘上被裁掉。
            ClientSize = new Size(900, 620);
            Controls.Add(lblBasicHeader);
            Controls.Add(lblAdvancedHeader);
            Controls.Add(cardCache);
            Controls.Add(cardSsd);
            Controls.Add(cardUi);
            Controls.Add(cardDisk);
            Controls.Add(cardAdvancedL1);
            Controls.Add(cardAdvancedL2);
            Controls.Add(btnDocs);
            Controls.Add(btnVerifyL2);
            Controls.Add(btnSave);
            Controls.Add(lblMemEstimate);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            Name = "Settings";
            StartPosition = FormStartPosition.CenterParent;
            Text = "软件设置";
            Load += Settings_Load;
            cardCache.ResumeLayout(false);
            cardSsd.ResumeLayout(false);
            cardUi.ResumeLayout(false);
            cardDisk.ResumeLayout(false);
            cardAdvancedL1.ResumeLayout(false);
            cardAdvancedL2.ResumeLayout(false);
            ResumeLayout(false);
        }

        #endregion

        private RoundedCheckbox chkEnableCache;
        private AntdUI.Label lblBasicHeader;
        private AntdUI.Label lblAdvancedHeader;
        private AntdUI.Label lblEviction;
        private AntdUI.Slider trackEviction;
        private AntdUI.Label lblStop;
        private AntdUI.Slider trackStop;
        private AntdUI.Button btnSave;
        private AntdUI.Button btnDocs;
        private AntdUI.Button btnVerifyL2;
        private UiCard cardUi;
        private RoundedCheckbox chkShowTrivia;
        private RoundedCheckbox chkAutoStart;
        private AntdUI.Label lblTheme;
        private AntdUI.Select comboTheme;
        private AntdUI.Label lblEvictionVal;
        private AntdUI.Label lblStopVal;
        private AntdUI.Label lblL1Max;
        private AntdUI.InputNumber numL1Max;
        private RoundedCheckbox chkL1NoCap;
        private UiCard cardCache;
        private UiCard cardSsd;
        private AntdUI.Label lblL2Summary;
        private AntdUI.Button btnL2Manage;
        private AntdUI.Button btnModeManage;
        private RoundedCheckbox chkPreheat;
        private AntdUI.Label lblMemEstimate;
        private UiCard cardDisk;
        private AntdUI.Label label2;
        private AntdUI.Input txtListenAddress;
        private AntdUI.Label lblListenPort;
        private AntdUI.InputNumber numListenPort;
        private RoundedCheckbox chkAutoIscsiLogin;
        private UiCard cardAdvancedL1;
        private AntdUI.Label lblEvictionWindow;
        private AntdUI.InputNumber numEvictionWindow;
        private AntdUI.Label lblEvictionGrace;
        private AntdUI.InputNumber numEvictionGrace;
        private AntdUI.Label lblEvictionBatch;
        private AntdUI.InputNumber numEvictionBatch;
        private UiCard cardAdvancedL2;
        private AntdUI.Label lblSsdConservative;
        private AntdUI.Slider trackSsdConservative;
        private AntdUI.Label lblSsdConservativeVal;
        private AntdUI.Label lblGhostFraction;
        private AntdUI.InputNumber numGhostFraction;
    }
}
