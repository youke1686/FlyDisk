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
// 2026-12-10 AntdUI 美化副本（主框架）：
//   - 主窗体改为无边框 AntdUI.Window + PageHeader（可拖动标题栏、最小化/最大化/关闭）；
//   - 左导航改成大号 AntdUI.Button（56px 高、整行可点），语言下拉改 AntdUI.Select；
//   - 主按钮改成 96px 高的 AntdUI.Button；日志改 AntdUI.Input（等宽字体、自动滚动）；
//   - 状态栏改成 AntdUI.Panel + AntdUI.Label；卡片/小知识改 AntdUI.Panel；
//   - 日志与卡片之间加可拖动的 SplitterBar（双击复位）。
//   **业务逻辑一行没动**：控件名保持原样，Form1.cs 只改类型相关调用。

using System.Drawing;
using System.Windows.Forms;

namespace FlyDisk
{
    partial class Form1
    {
        /// <summary>左侧导航栏宽度（px）。内容区 = 窗口宽 - 本值。</summary>
        private const int NavWidth = 216;

        /// <summary>
        ///  Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        ///  Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        /// <summary>
        ///  Required method for Designer support - do not modify
        ///  the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            pageHeader = new AntdUI.PageHeader();
            navRail = new AntdUI.Panel();
            navItems = new FlowLayoutPanel();
            btnNavHome = new AntdUI.Button();
            btnNavSettings = new AntdUI.Button();
            btnNavMode = new AntdUI.Button();
            btnNavReonline = new AntdUI.Button();
            btnNavTools = new AntdUI.Button();
            btnNavAbout = new AntdUI.Button();
            navBottom = new AntdUI.Panel();
            comboLanguage = new AntdUI.Select();
            pageHost = new Panel();
            pageHome = new Panel();
            heroHost = new Panel();
            btnStartStop = new AntdUI.Button();
            txtLog = new AntdUI.Input();
            splitterLogCards = new SplitterBar();
            panelCards = new AntdUI.Panel();
            lblCardsTitle = new AntdUI.Label();
            cardsFlow = new FlowLayoutPanel();
            triviaHost = new Panel();
            panelTrivia = new AntdUI.Panel();
            lblTriviaCaption = new AntdUI.Label();
            lblTriviaBody = new AntdUI.Input();
            statusPanel = new AntdUI.Panel();
            lblTargetStatus = new AntdUI.Label();
            lblModeStatus = new AntdUI.Label();
            navRail.SuspendLayout();
            navItems.SuspendLayout();
            navBottom.SuspendLayout();
            pageHost.SuspendLayout();
            pageHome.SuspendLayout();
            heroHost.SuspendLayout();
            panelCards.SuspendLayout();
            triviaHost.SuspendLayout();
            panelTrivia.SuspendLayout();
            statusPanel.SuspendLayout();
            SuspendLayout();
            // 
            // pageHeader（无边框标题栏：拖动 / 最小化 / 最大化 / 关闭都由 AntdUI 负责）
            // 
            pageHeader.BackColor = Color.White;
            pageHeader.DividerShow = true;
            pageHeader.Dock = DockStyle.Top;
            pageHeader.DragMove = true;
            pageHeader.Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold, GraphicsUnit.Point, 134);
            pageHeader.Location = new Point(0, 0);
            pageHeader.MaximizeBox = false;   // 右上角让位给语言下拉；保留最小化/关闭
            pageHeader.MinimizeBox = true;
            pageHeader.Name = "pageHeader";
            pageHeader.ShowButton = true;
            pageHeader.ShowIcon = true;
            pageHeader.Size = new Size(1180, 62);
            pageHeader.SubText = "机械硬盘块级加速器";
            pageHeader.TabIndex = 0;
            pageHeader.Text = "FlyDisk";
            pageHeader.Controls.Add(comboLanguage);
            // 
            // navRail（左侧导航栏）
            // 
            navRail.Dock = DockStyle.Left;
            navRail.Name = "navRail";
            navRail.Padding = new Padding(14, 12, 14, 12);
            navRail.Radius = 0;
            navRail.Size = new Size(NavWidth, 660);
            navRail.TabIndex = 1;
            navRail.Tag = "ui:sidebar";
            navRail.Controls.Add(navItems);
            navRail.Controls.Add(navBottom);
            // 
            // navItems（导航项：大号按钮，整行可点）
            // 
            navItems.BackColor = Color.Transparent;
            navItems.Dock = DockStyle.Fill;
            navItems.FlowDirection = FlowDirection.TopDown;
            navItems.WrapContents = false;
            navItems.AutoScroll = true;
            navItems.Name = "navItems";
            navItems.Padding = new Padding(0, 8, 0, 0);
            navItems.Size = new Size(184, 8 + 6 * 56);
            navItems.TabIndex = 0;
            navItems.Tag = "ui:transparent";
            navItems.Controls.Add(btnNavHome);
            navItems.Controls.Add(btnNavSettings);
            navItems.Controls.Add(btnNavMode);
            navItems.Controls.Add(btnNavReonline);
            navItems.Controls.Add(btnNavTools);
            navItems.Controls.Add(btnNavAbout);
            // 
            // 五个导航项：宽度铺满、高 56、间距 8；选中态在 UpdateNavSelection 里切 Primary
            // 
            foreach (AntdUI.Button nav in new[] { btnNavHome, btnNavSettings, btnNavMode, btnNavReonline, btnNavTools, btnNavAbout })
            {
                nav.AutoSize = false;
                // 52（逻辑）+ 4 间距：给底部"机械硬盘小知识"卡片让出更多高度（2026-12-11 用户反馈），
                // 同时 6 项总高仍小于侧栏可用高度，FlowLayoutPanel 不会弹滚动条。
                nav.Size = new Size(184, 52);
                nav.Margin = new Padding(0, 0, 0, 4);
                nav.Radius = 12;
                nav.BorderWidth = 0;
                nav.TextAlign = ContentAlignment.MiddleLeft;
                nav.Padding = new Padding(22, 0, 12, 0);
                nav.Tag = "ui:nav";
            }
            btnNavHome.Name = "btnNavHome";
            btnNavHome.TabIndex = 0;
            btnNavHome.Text = "机械增压";
            btnNavSettings.Name = "btnNavSettings";
            btnNavSettings.TabIndex = 1;
            btnNavSettings.Text = "快速设置";
            btnNavMode.Name = "btnNavMode";
            btnNavMode.TabIndex = 2;
            btnNavMode.Text = "模式选择";
            btnNavReonline.Name = "btnNavReonline";
            btnNavReonline.TabIndex = 3;
            btnNavReonline.Text = "重联硬盘";
            btnNavTools.Name = "btnNavTools";
            btnNavTools.TabIndex = 4;
            btnNavTools.Text = "快捷工具";
            btnNavAbout.Name = "btnNavAbout";
            btnNavAbout.TabIndex = 5;
            btnNavAbout.Text = "关于";
            // 
            // navBottom（侧栏底部：star 提示 + 语言）
            // 
            navBottom.Dock = DockStyle.Bottom;
            navBottom.Name = "navBottom";
            // 小知识卡片加高：180 → 240（逻辑），125% 下从 225 变成 300 设备像素
            navBottom.Size = new Size(188, 240);
            navBottom.Padding = new Padding(8, 8, 8, 10);
            navBottom.Radius = 0;
            navBottom.TabIndex = 1;
            navBottom.Tag = "ui:sidebar";
            navBottom.Controls.Add(triviaHost);
            // 
            // comboLanguage（语言：右上角，标题栏按钮左侧）
            // 
            comboLanguage.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            comboLanguage.Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Regular, GraphicsUnit.Point, 134);
            comboLanguage.Name = "comboLanguage";
            comboLanguage.Radius = 12;
            comboLanguage.Size = new Size(188, 42);
            comboLanguage.TabIndex = 1;
            comboLanguage.Location = new Point(0, 10);
            // 
            // pageHost（右侧内容区：页面都挂在这里）
            // 
            pageHost.Dock = DockStyle.Fill;
            pageHost.Name = "pageHost";
            pageHost.Size = new Size(864, 660);
            pageHost.TabIndex = 2;
            pageHost.Controls.Add(pageHome);
            // 
            // pageHome（主页：大按钮 + 日志 + 硬盘卡片 + 小知识）
            // 
            pageHome.Dock = DockStyle.Fill;
            pageHome.Name = "pageHome";
            pageHome.Padding = new Padding(20, 14, 20, 14);
            pageHome.Size = new Size(864, 660);
            pageHome.TabIndex = 0;
            pageHome.Controls.Add(txtLog);
            pageHome.Controls.Add(splitterLogCards);
            pageHome.Controls.Add(panelCards);
            pageHome.Controls.Add(heroHost);
            // 
            // heroHost（主按钮：96px 高，整块可点）
            // 
            heroHost.Dock = DockStyle.Top;
            heroHost.Name = "heroHost";
            heroHost.Padding = new Padding(0, 0, 0, 14);
            heroHost.Size = new Size(824, 116);
            heroHost.TabIndex = 0;
            heroHost.Tag = "ui:transparent";
            heroHost.Controls.Add(btnStartStop);
            // 
            // btnStartStop（主按钮；大字号 + 大圆角）
            // 
            btnStartStop.Dock = DockStyle.Fill;
            btnStartStop.Font = new Font("Microsoft YaHei UI", 25F, FontStyle.Bold, GraphicsUnit.Point, 134);
            btnStartStop.Name = "btnStartStop";
            btnStartStop.Radius = 12;
            btnStartStop.Size = new Size(824, 100);
            btnStartStop.TabIndex = 0;
            btnStartStop.Tag = "ui:hero";
            btnStartStop.Text = "启动加速";
            btnStartStop.Click += btnStartStop_Click;
            // 
            // txtLog（日志：等宽字体、只读、自动滚动到底）
            // 
            txtLog.AutoScroll = true;
            txtLog.BackColor = Color.White;
            txtLog.Dock = DockStyle.Fill;
            txtLog.Font = new Font("Consolas", 10.5F, FontStyle.Regular, GraphicsUnit.Point, 134);
            txtLog.Multiline = true;
            txtLog.Name = "txtLog";
            txtLog.PaddingLR = 14;
            txtLog.Radius = 12;
            txtLog.ReadOnly = true;
            txtLog.Size = new Size(448, 522);
            txtLog.TabIndex = 1;
            txtLog.Tag = "ui:log";
            // 
            // splitterLogCards（可拖动分隔条：左右拖日志/卡片宽度，双击复位 360）
            // 
            splitterLogCards.Cursor = Cursors.VSplit;
            splitterLogCards.Dock = DockStyle.Right;
            splitterLogCards.Name = "splitterLogCards";
            splitterLogCards.Size = new Size(10, 522);
            splitterLogCards.TabIndex = 2;
            splitterLogCards.Tag = "ui:splitter";
            splitterLogCards.Target = panelCards;
            splitterLogCards.DefaultTargetWidth = 380;
            splitterLogCards.MinTargetWidth = 300;
            splitterLogCards.MaxTargetWidth = 520;
            // 
            // panelCards（主页右列：已加速硬盘的状态卡片）
            // 
            panelCards.Dock = DockStyle.Right;
            panelCards.Name = "panelCards";
            panelCards.Padding = new Padding(16, 12, 16, 12);
            panelCards.Size = new Size(380, 522);
            panelCards.TabIndex = 3;
            panelCards.Tag = "ui:card ui:shadow";
            panelCards.Controls.Add(cardsFlow);
            panelCards.Controls.Add(lblCardsTitle);
            // 
            // lblCardsTitle
            // 
            lblCardsTitle.AutoSize = false;
            lblCardsTitle.Dock = DockStyle.Top;
            lblCardsTitle.Font = new Font("Microsoft YaHei UI", 12.5F, FontStyle.Bold, GraphicsUnit.Point, 134);
            lblCardsTitle.Location = new Point(16, 14);
            lblCardsTitle.Name = "lblCardsTitle";
            lblCardsTitle.Size = new Size(328, 28);
            lblCardsTitle.TabIndex = 0;
            lblCardsTitle.Tag = "ui:section";
            lblCardsTitle.Text = "正在加速的硬盘";
            lblCardsTitle.TextAlign = ContentAlignment.MiddleLeft;
            // 
            // cardsFlow（每块盘一张卡片；会话变化时由 Form1.UpdateSessionCards 重建）
            // 
            cardsFlow.BackColor = Color.Transparent;
            cardsFlow.Dock = DockStyle.Fill;
            cardsFlow.FlowDirection = FlowDirection.TopDown;
            cardsFlow.WrapContents = false;
            cardsFlow.AutoScroll = true;
            cardsFlow.Name = "cardsFlow";
            cardsFlow.Padding = new Padding(0, 6, 0, 0);
            cardsFlow.TabIndex = 1;
            cardsFlow.Tag = "ui:transparent";
            // 
            // triviaHost（小知识：底部卡片）
            // 
            triviaHost.Dock = DockStyle.Fill;
            triviaHost.Name = "triviaHost";
            triviaHost.Padding = new Padding(0);
            triviaHost.Size = new Size(824, 112);
            triviaHost.TabIndex = 4;
            triviaHost.Tag = "ui:transparent";
            triviaHost.Controls.Add(panelTrivia);
            // 
            // panelTrivia（主页底部：机械硬盘小知识）
            // 
            panelTrivia.Dock = DockStyle.Fill;
            panelTrivia.Name = "panelTrivia";
            panelTrivia.Padding = new Padding(16, 10, 16, 10);
            panelTrivia.Size = new Size(824, 98);
            panelTrivia.TabIndex = 0;
            panelTrivia.Tag = "ui:card";
            panelTrivia.Controls.Add(lblTriviaBody);
            panelTrivia.Controls.Add(lblTriviaCaption);
            // 
            // lblTriviaCaption
            // 
            lblTriviaCaption.AutoSize = false;
            lblTriviaCaption.Dock = DockStyle.Top;
            lblTriviaCaption.ForeColor = Color.Gray;
            lblTriviaCaption.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Regular, GraphicsUnit.Point, 134);
            lblTriviaCaption.Location = new Point(18, 12);
            lblTriviaCaption.Name = "lblTriviaCaption";
            lblTriviaCaption.Size = new Size(788, 22);
            lblTriviaCaption.TabIndex = 0;
            lblTriviaCaption.Tag = "ui:caption";
            lblTriviaCaption.Text = "机械硬盘小知识";
            lblTriviaCaption.TextAlign = ContentAlignment.MiddleLeft;
            // 
            // lblTriviaBody
            // 
            lblTriviaBody.Dock = DockStyle.Fill;
            lblTriviaBody.Multiline = true;
            lblTriviaBody.ReadOnly = true;
            lblTriviaBody.AutoScroll = true;
            lblTriviaBody.WordWrap = true;
            lblTriviaBody.TabStop = false;
            lblTriviaBody.Name = "lblTriviaBody";
            lblTriviaBody.Size = new Size(152, 52);
            lblTriviaBody.TabIndex = 1;
            lblTriviaBody.Tag = "ui:trivia";
            lblTriviaBody.Text = string.Empty;
            lblTriviaBody.TextAlign = HorizontalAlignment.Left;
            // 
            // statusPanel（底部状态：iSCSI 状态 + 模式计数）
            // 
            statusPanel.Dock = DockStyle.Bottom;
            statusPanel.Name = "statusPanel";
            statusPanel.Padding = new Padding(22, 0, 22, 0);
            statusPanel.Size = new Size(1180, 44);
            statusPanel.TabIndex = 3;
            statusPanel.Tag = "ui:chrome";
            statusPanel.Controls.Add(lblTargetStatus);
            statusPanel.Controls.Add(lblModeStatus);
            // 
            // lblTargetStatus
            // 
            lblTargetStatus.AutoSize = false;
            lblTargetStatus.Dock = DockStyle.Fill;
            lblTargetStatus.Font = new Font("Consolas", 9.5F, FontStyle.Regular, GraphicsUnit.Point, 134);
            lblTargetStatus.Location = new Point(22, 0);
            lblTargetStatus.Name = "lblTargetStatus";
            lblTargetStatus.Size = new Size(820, 44);
            lblTargetStatus.TabIndex = 0;
            lblTargetStatus.Tag = "ui:mono";
            lblTargetStatus.Text = "iSCSI 未监听";
            lblTargetStatus.TextAlign = ContentAlignment.MiddleLeft;
            // 
            // lblModeStatus
            // 
            lblModeStatus.AutoSize = false;
            lblModeStatus.Dock = DockStyle.Right;
            lblModeStatus.Font = new Font("Consolas", 9.5F, FontStyle.Regular, GraphicsUnit.Point, 134);
            lblModeStatus.Location = new Point(842, 0);
            lblModeStatus.Name = "lblModeStatus";
            lblModeStatus.Size = new Size(316, 44);
            lblModeStatus.TabIndex = 1;
            lblModeStatus.Tag = "ui:mono";
            lblModeStatus.Text = "未加速";
            lblModeStatus.TextAlign = ContentAlignment.MiddleRight;
            // 
            // Form1
            // 
            // 全项目统一：Dpi + 96 DPI 设计基准。
            // 旧的 Font/(7,17) 在 125% 下会按"字体高度比"把控件放大 1.588 倍，
            // 而字体本身又已被系统按 1.25 放大——两种比例叠加，文字与控件就对不上了。
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1180, 762);
            MinimumSize = new Size(1120, 710);
            Controls.Add(pageHost);
            Controls.Add(navRail);
            Controls.Add(statusPanel);
            Controls.Add(pageHeader);
            ForeColor = SystemColors.ControlText;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = true;
            MinimumSize = new Size(1120, 710);
            Name = "Form1";
            StartPosition = FormStartPosition.CenterScreen;
            Text = "FlyDisk - 机械硬盘加速器";
            Load += Form1_Load;
            statusPanel.ResumeLayout(false);
            pageHome.ResumeLayout(false);
            heroHost.ResumeLayout(false);
            panelCards.ResumeLayout(false);
            triviaHost.ResumeLayout(false);
            panelTrivia.ResumeLayout(false);
            pageHost.ResumeLayout(false);

            navBottom.ResumeLayout(false);
            navItems.ResumeLayout(false);
            navRail.ResumeLayout(false);
            ResumeLayout(false);
            PerformLayout();
        }

        #endregion

        private AntdUI.PageHeader pageHeader;
        private AntdUI.Panel navRail;
        private FlowLayoutPanel navItems;
        private AntdUI.Button btnNavHome;
        private AntdUI.Button btnNavSettings;
        private AntdUI.Button btnNavMode;
        private AntdUI.Button btnNavReonline;
        private AntdUI.Button btnNavTools;
        private AntdUI.Button btnNavAbout;
        private AntdUI.Panel navBottom;
        private AntdUI.Select comboLanguage;
        private Panel pageHost;
        private Panel pageHome;
        private Panel heroHost;
        private AntdUI.Input txtLog;
        private SplitterBar splitterLogCards;
        private AntdUI.Panel panelCards;
        private AntdUI.Label lblCardsTitle;
        private FlowLayoutPanel cardsFlow;
        private Panel triviaHost;
        private AntdUI.Panel panelTrivia;
        private AntdUI.Label lblTriviaCaption;
        private AntdUI.Input lblTriviaBody;
        private AntdUI.Button btnStartStop;
        private AntdUI.Panel statusPanel;
        private AntdUI.Label lblTargetStatus;
        private AntdUI.Label lblModeStatus;
    }
}
