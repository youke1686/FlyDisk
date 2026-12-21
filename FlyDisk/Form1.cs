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
using System.Diagnostics;
using System.Drawing.Text;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;
using Timer = System.Windows.Forms.Timer;

namespace FlyDisk
{
    /// <summary>
    /// 主窗体：单进程形态下它同时是"管理界面"和"服务宿主"的控制器——
    /// 启停按钮直接驱动 <see cref="TargetService"/>（脱机 / 独占 / 起 iSCSI target），
    /// 状态栏每秒读一次引擎快照，日志窗口直接订阅进程内日志事件。**不再有 IPC、不再有 Windows 服务。**
    /// </summary>
    public partial class Form1 : ThemedForm, ILocalizable
    {
        private DiskConfig _config;
        private AppState _state;

        /// <summary>
        /// 一次「启动加速」里的单个会话：一块盘 = 一个引擎实例；远程形态是 `Disk == null` 的单会话。
        ///
        /// 为什么每块盘要独立实例（路线 A，见 AGENTS.md §2.1）：`TargetService` 的
        /// 设备 / 缓存 / LUN / target / server / 发起端全是单份字段，一个实例只能管一块盘；
        /// 而 iSCSI 是"一个 server 监听一个端点"，所以每块盘用**自己的端口**（配置里的端口 + 序号）
        /// 与**自己的 IQN**（配置里的 IQN + 后缀），互不干扰。
        ///
        /// **列表是所有会话的唯一真相**：第一块盘不再有特权，UI 的"主会话"只是列表里的第一项。
        /// </summary>
        private sealed class Session
        {
            public PhysicalDiskInfo? Disk { get; init; }   // null = 远程会话
            public required DiskConfig Config { get; init; }
            public required TargetService Engine { get; init; }
            public bool IsRemote => Disk == null;
        }

        /// <summary>本次已建立的会话（本地多盘按启动顺序；远程形态只有一项且 <see cref="Session.Disk"/> 为 null）</summary>
        private readonly List<Session> _sessions = new();

        /// <summary>UI 默认显示的会话（列表第一项）；没有会话时为 null</summary>
        private Session? PrimarySession => _sessions.Count > 0 ? _sessions[0] : null;

        private bool _targetOperationPending;
        private bool _targetOperationStarting;

        /// <summary>上一次成功读到的引擎快照：读失败时用它继续刷新，避免按钮/菜单/状态栏整块停更。</summary>
        private CacheStats? _lastStats;

        /// <summary>**任意**会话正在运行</summary>
        private bool IsAnyTargetRunning => _sessions.Exists(s => s.Engine.IsRunning);

        /// <summary>**任意**会话在收尾（用来禁设置/禁重入）</summary>
        private bool IsAnyTargetStopping => _sessions.Exists(s => s.Engine.IsStopping);

        /// <summary>已建立的会话数</summary>
        private int SessionCount => _sessions.Count;

        /// <summary>其中正在运行的会话数</summary>
        private int RunningCount => _sessions.FindAll(s => s.Engine.IsRunning).Count;

        private bool HasTargetWork => _targetOperationPending || IsAnyTargetStopping;

        /// <summary>
        /// 界面进程里是否有本地/远程引擎活动（配对、监听、远程启动中、本进程会话、启停中）。
        /// 服务客户端模式下：有它时界面临时按本地/远程形态渲染与响应主按钮，全部收尾后自动回到服务客户端渲染。
        /// </summary>
        private bool HasUiLocalActivity =>
            !_serviceHost && (_peer != null || _remoteListener != null || _remoteStartPending || _sessions.Count > 0 || HasTargetWork);

        private Inspector? _inspector;
        private readonly Timer _statusTimer;
        private readonly ToolStripMenuItem _verifyL2MenuItem;
        private readonly ToolStripMenuItem _reonlineMenuItem;
        private readonly ToolStripMenuItem _occupancyMenuItem;
        private readonly ToolStripMenuItem _remoteMenuItem;
        private readonly ToolStripMenuItem _languageMenuItem;
        private readonly ToolStripMenuItem _zhLanguageMenuItem;
        private readonly ToolStripMenuItem _enLanguageMenuItem;

        // ===== 托盘（界面进程常驻通知区；加速期间关闭主窗口只是"缩到托盘"，程序与加速照常跑）=====
        /// <summary>
        /// 通知区图标：界面进程（本地 / 服务客户端）**始终可见**，窗口开着时也在；
        /// 左键单击把主窗口叫回来，右键弹出「显示主窗口 / 退出 FlyDisk」菜单（见 <see cref="ExitFromTray"/>）。
        /// 无界面服务宿主不显示托盘。
        /// </summary>
        private readonly NotifyIcon _tray;
        private readonly ContextMenuStrip _trayMenu;
        private readonly ToolStripMenuItem _trayShowItem;
        private readonly ToolStripMenuItem _trayExitItem;

        /// <summary>托盘「退出 FlyDisk」或退出流程要求绕过"加速中关闭窗口 = 缩到托盘"的拦截</summary>
        private bool _forceExit;

        /// <summary>托盘退出先走安全停止：StopTarget 收尾完成后自动继续退出</summary>
        private bool _exitAfterStop;

        /// <summary>本窗体的控件文本登记表（见 <see cref="ILocalizable"/>；主窗体的文本几乎都是动态的，这里主要先留骨架）</summary>
        public Dictionary<string, List<Control>> TextBindings { get; } = new();

        // ===== 远程形态的运行期状态（见 后续待办.md 第一节）=====
        // **角色不是一个配置字段**：它由"谁开放监听 / 谁配对"协商产生，下面这两个引用就是它的全部体现。
        /// <summary>监听方：接受连接用的监听器（拨号方为 null）。断开配对后仍保留，可以继续等下一个对端</summary>
        private TcpListener? _remoteListener;

        /// <summary>监听循环是否已经在跑（0/1，用 Interlocked 保证只有一个 Accept 循环）</summary>
        private int _accepting;

        /// <summary>
        /// 当前配对的对端——**两端共用这一个类型**，差别只在"谁监听、谁拨号"（见 RemotePeer 的类注释）。
        /// 配对之后两端对等：本端既能被对方要盘，也能反过来要对方的盘。
        /// </summary>
        private RemotePeer? _peer;

        private string _remoteStatus = string.Empty;
        private bool _remoteStartPending;                    // 已发出选盘请求、正在等对端确认
        private string _remoteDiskIdentity = string.Empty;   // 上次用的那块对端盘（选盘对话框里默认选它）

        /// <summary>是否由计划任务以 <c>--autostart</c> 拉起（登录后自动等盘并加速，全程不弹模态框）</summary>
        private readonly bool _autoStartRequested;

        /// <summary>是否由 <c>--tray</c> 拉起（服务模式下登录自启：只显示托盘图标，不弹主窗口）</summary>
        private readonly bool _startInTray;

        /// <summary>--tray 启动后是否已允许显示主窗口：首次显示请求被 <see cref="SetVisibleCore"/> 吞掉，点托盘还原时置 true</summary>
        private bool _allowShow;

        /// <summary>--tray 启动时是否已记录过"保持隐藏"日志（只记一次）</summary>
        private bool _trayStartLogged;

        /// <summary>自动启动正在轮询等盘：用户任何手动操作（点主按钮 / 打开设置）会把它置 false，立刻让位</summary>
        private bool _autoStartWaiting;

        public Form1(bool autoStart = false, bool serviceHost = false, bool serviceClient = false, bool startInTray = false)
        {
            _autoStartRequested = autoStart;
            _serviceHost = serviceHost;
            _serviceClient = serviceClient;
            _startInTray = startInTray;
            InitializeComponent();
            ApplyTitleFont();

            // 日志框：终端造型，但**跟随主题**——浅色白底黑字、深色黑底白字。
            // 仍排除在换肤之外：换肤会给它刷上"输入框"的底色（InputBg，深色下是深灰而非纯黑），
            // 这里要的是纯白 / 纯黑的观感，所以登记 Exclude 后由下面两行自己定色。
            // 主题在启动时定死、运行中不变，构造时设一次即可。要在首次上色之前登记 Exclude。
            ThemeManager.Exclude(txtLog);
            txtLog.BackColor = ThemeManager.IsDark ? Color.Black : Color.White;
            txtLog.ForeColor = ThemeManager.IsDark ? Color.White : Color.Black;

            // 配置在启动那一刻被读进引擎；运行中改配置不生效 ⇒ 设置入口在运行时会锁住
            _config = ConfigService.Load();
            _state = StateService.Load();
            StateService.ApplySnapshots(_config, _state);
            // 手改 config.json 可能把列表写成 null：统一兜成空表，后续代码不必处处判空
            _config.AutoStartDiskIdentities ??= new List<string>();

            设置ToolStripMenuItem.Click += 设置ToolStripMenuItem_Click;
            检查器ToolStripMenuItem.Click += 检查器ToolStripMenuItem_Click;

            // 「校验 L2」入口：校验/修复的整个功能都收在 L2Verify.cs 里，这里只挂一个菜单项
            // （与设置/检查器平级；运行时置灰——它要独占 L2 容器与源盘）
            _verifyL2MenuItem = new ToolStripMenuItem(Locale.T("menu.verifyL2"));
            _verifyL2MenuItem.Click += 校验L2ToolStripMenuItem_Click;
            menuStrip1.Items.Add(_verifyL2MenuItem);

            // 「重新联机源盘」入口：加速停止后那块盘仍保持脱机（刻意口径），要还给系统就点这里——
            // 复用启动时的选盘对话框，只列脱机盘（见 后续待办.md 第十二节）。
            // 运行中置灰（盘此刻是本程序的块源，联机 = 同签名双盘 + 双写）。
            _reonlineMenuItem = new ToolStripMenuItem(Locale.T("menu.reonline"));
            _reonlineMenuItem.Click += 重新联机源盘ToolStripMenuItem_Click;
            menuStrip1.Items.Add(_reonlineMenuItem);

            // 「占用查询」入口：查出哪几个程序正占着某块联机盘。
            // **它与加速状态无关**——盘停不下来恰恰是最需要它的时候，所以不做任何置灰。
            _occupancyMenuItem = new ToolStripMenuItem(Locale.T("menu.occupy"));
            _occupancyMenuItem.Click += 占用查询ToolStripMenuItem_Click;
            menuStrip1.Items.Add(_occupancyMenuItem);

            // 「远程」入口：与「校验 L2」同构（一个顶层项 = 一个对话框）。
            // 本地加速运行中置灰（三职责互斥）；远程已配对 / 运行中时可用（用户要能查看与断开）。
            _remoteMenuItem = new ToolStripMenuItem(Locale.T("menu.remote"));
            _remoteMenuItem.Click += 远程ToolStripMenuItem_Click;
            menuStrip1.Items.Add(_remoteMenuItem);

            // 「语言」入口：**直接放在菜单栏**（不塞进设置窗的犄角旮旯），切换**即时生效**并持久化。
            _zhLanguageMenuItem = new ToolStripMenuItem(Locale.T("menu.language.zh"));
            _zhLanguageMenuItem.Click += (s, e) => SwitchLanguage("zh-CN");
            _enLanguageMenuItem = new ToolStripMenuItem(Locale.T("menu.language.en"));
            _enLanguageMenuItem.Click += (s, e) => SwitchLanguage("en-US");
            _languageMenuItem = new ToolStripMenuItem(Locale.T("menu.language"));
            _languageMenuItem.DropDownItems.Add(_zhLanguageMenuItem);
            _languageMenuItem.DropDownItems.Add(_enLanguageMenuItem);
            menuStrip1.Items.Add(_languageMenuItem);

            InitServiceMenu();   // 「安装/卸载后台服务」入口（见 Form1.Service.cs）
            StyleMenuItems();   // 顶栏菜单统一加大内边距（语言项此时也已加入）

            // 托盘：界面进程常驻通知区（窗口开着也在，不会消失）；加速期间关闭主窗口只是缩到托盘。
            // 左键单击还原窗口；右键菜单提供「显示主窗口」与「退出 FlyDisk」。
            // 无界面服务宿主不显示托盘图标。
            _trayMenu = new ContextMenuStrip();
            _trayShowItem = new ToolStripMenuItem(Locale.T("tray.show"));
            _trayShowItem.Click += (s, e) => RestoreFromTray();
            _trayExitItem = new ToolStripMenuItem(Locale.T("tray.exit"));
            _trayExitItem.Click += (s, e) => ExitFromTray();
            _trayMenu.Items.Add(_trayShowItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_trayExitItem);

            _tray = new NotifyIcon
            {
                Icon = AppIcon.Current,   // 应用图标，随系统深浅主题（启动时定，见 Theming\AppIcon.cs）
                Text = Locale.T("app.title", UpdateService.CurrentVersion),   // 与窗口标题同源（含版本号）
                ContextMenuStrip = _trayMenu,
                Visible = !_serviceHost,   // 界面进程常驻显示；服务宿主（无界面）不显示
            };
            _tray.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    LogService.DebugFile("托盘：左键点击 → 还原主窗口。");
                    RestoreFromTray();
                }
            };
            _tray.DoubleClick += (s, e) => RestoreFromTray();

            ApplyDynamicText();   // 菜单文案 / 勾选状态按当前语言就位（状态栏首次刷新由 Load 负责）

            _statusTimer = new Timer { Interval = 1000 };
            _statusTimer.Tick += (s, e) => RefreshStatus();
            // 服务宿主（--service）是无界面无消息循环的引擎线程，WinForms 定时器毫无意义（也不用建句柄）
            if (!_serviceHost) _statusTimer.Start();

            // --tray 隐藏启动时主窗口不会触发 Load（首次显示请求被 SetVisibleCore 吞掉），
            // 所以服务客户端轮询在构造期就启动，窗口首次还原时状态已是新鲜的，不会闪一下"未连接"。
            if (_serviceClient && _startInTray) StartServiceClientOnLoad();

            // 右下角那一行的位置是"算出来"的（见 PlaceBadgeRow）：最小化/恢复那一瞬 ClientSize 可能
            // 给出怪值（与副标题那次踩的坑同源），这里在尺寸变化后重摆一次兜住——还没显示时不动。
            ClientSizeChanged += (s, e) =>
            {
                if (lblStarHint.Visible) PlaceBadgeRow();
            };
        }

        /// <summary>
        /// 切换界面语言：即时生效（<see cref="LocalizationManager.ApplyAll"/> 重刷所有已开窗体）+ 持久化。
        /// **即时切换还需各窗体重跑状态渲染函数**，否则"已启动"这类当前句子会停留在旧语言——
        /// 主窗体的重刷在 <see cref="ApplyDynamicText"/> 里（它转调 <see cref="RefreshStatus"/>）。
        /// </summary>
        private void SwitchLanguage(string language)
        {
            Locale.SetLanguage(language);
            _config.Language = Locale.Current;
            ConfigService.Save(_config, out _);
            LocalizationManager.ApplyAll();
        }

        /// <summary>
        /// 语言变化后重刷主窗体上**不由控件 `Text` 直接承载**的文本：
        /// 菜单项（<see cref="ToolStripItem"/> 不继承 <see cref="Control"/>，摸不到）、勾选状态，
        /// 以及状态机驱动的当前句子（转调 <see cref="RefreshStatus"/>）。
        /// </summary>
        public void ApplyDynamicText()
        {
            设置ToolStripMenuItem.Text = Locale.T("menu.settings");
            检查器ToolStripMenuItem.Text = Locale.T("menu.inspector");
            _verifyL2MenuItem.Text = Locale.T("menu.verifyL2");
            _reonlineMenuItem.Text = Locale.T("menu.reonline");
            _remoteMenuItem.Text = Locale.T("menu.remote");
            _languageMenuItem.Text = Locale.T("menu.language");
            _zhLanguageMenuItem.Text = Locale.T("menu.language.zh");
            _enLanguageMenuItem.Text = Locale.T("menu.language.en");
            UpdateServiceMenuItemText();

            _zhLanguageMenuItem.Checked = Locale.Current == "zh-CN";
            _enLanguageMenuItem.Checked = Locale.Current == "en-US";

            Text = Locale.T("app.title", UpdateService.CurrentVersion);
            _tray.Text = Text;   // 通知区的悬停提示与窗口标题同源（切语言时一起刷）
            _trayShowItem.Text = Locale.T("tray.show");
            _trayExitItem.Text = Locale.T("tray.exit");
            btnStartStop.Text = Locale.T("main.button.start");
            SetSubtitle(Locale.T("main.subtitle.local"));

            // 右下角那一行：提示语 + "按钮"的默认文字，两者都随语言变、宽度也变
            // ⇒ 若已显示就重摆一次（见 PlaceBadgeRow）
            lblStarHint.Text = Locale.T("main.github.starHint");
            lblBadgePlaceholder.Text = Locale.T("main.github.placeholder");
            if (lblStarHint.Visible) PlaceBadgeRow();

            if (IsHandleCreated) RefreshStatus();
        }

        /// <summary>
        /// 给标题与副标题装上**嵌入的**像素字体（见 <see cref="EmbeddedFont"/>）。
        ///
        /// **只有这两个控件用它**：这是 12px 点阵字体，比同字号的普通字体更难读，正文一律不用
        /// （Designer 里那两行 `new Font("Fusion Pixel …")` 已删，源头收到这里）。
        /// 字号与字重沿用 Designer 原来的值（26.25pt 粗 / 12pt 常规），所以版式不变。
        ///
        /// **刻意不碰位置**：副标题的居中归 <see cref="SetSubtitle"/> 管（它在文案真正变化时居中），
        /// 这里只换字体。
        /// </summary>
        private void ApplyTitleFont()
        {
            FontFamily family = EmbeddedFont.Family;
            labelTitle.Font = new Font(family, 27F, FontStyle.Regular, GraphicsUnit.Point, 254);
            labelSubtitle.Font = new Font(family, 12F, FontStyle.Regular, GraphicsUnit.Point, 254);
        }

        /// <summary>顶栏按钮统一加大内边距；子菜单同样处理。字体在 Designer 里设成 10.5pt。</summary>
        private void StyleMenuItems()
        {
            foreach (ToolStripItem item in menuStrip1.Items)
            {
                item.Padding = new Padding(6, 4, 6, 4);
                if (item is ToolStripMenuItem menuItem)
                {
                    foreach (ToolStripItem child in menuItem.DropDownItems)
                    {
                        child.Padding = new Padding(8, 3, 8, 3);
                    }
                }
            }
        }

        #region 菜单

        private void 设置ToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            // 用户主动操作：取消正在等待的自动启动（避免与手动配置/启动互相打架）
            _autoStartWaiting = false;
            // 加速运行中时菜单项已被置灰（见 RefreshStatus），这里不再重复判断。

            // 在**副本**上编辑：设置窗口里点「取消」不能改到正在使用的配置对象。
            // L2Disks 是引用类型列表，必须逐项深拷贝（`L2DiskConfig.Clone`，**包含块大小与扇区快照**），
            // 否则 L2 管理里的修改会漏回全局配置，或者块大小在拷贝时被静默清成 0。
            DiskConfig working = _config.Clone();
            working.L2Disks = _config.L2Disks.Select(e => e.Clone()).ToList();
            // 开机自启的盘列表也是引用类型：同样深拷贝，设置窗口里点「取消」不能改到正在使用的配置对象
            working.AutoStartDiskIdentities = _config.AutoStartDiskIdentities.ToList();
            bool autoStartBefore = _config.AutoStartEnabled;

            // 「L2 管理」有自己的「确定」：它一确认就立即落到磁盘与全局配置，
            // 不随设置窗口的「取消」一起丢弃（否则用户改了块大小、关掉设置就静默失效）。
            using (var settingsForm = new Settings(working, entries =>
                {
                    _config.L2Disks = entries.Select(e => e.Clone()).ToList();
                    StateService.CaptureSnapshots(_config, _state);
                    if (!ConfigService.Save(_config, out string saveError)) return saveError;
                    StateService.Save(_state, out _);
                    return null;
                }))
            {
                if (settingsForm.ShowDialog() != DialogResult.OK) return;
            }

            _config = working;

            // 配置写入 %ProgramData%\FlyDisk\config.json；写失败必须如实报错——
            // 不能说"已保存"却什么都没写进去（用户会以为配置生效了，见 未解决的疑点.md TD-10）
            if (ConfigService.Save(_config, out string error))
            {
                StateService.CaptureSnapshots(_config, _state);
                StateService.Save(_state, out _);
                Log(Locale.T("main.log.configSaved", ServiceConstants.ConfigFilePath));

                if (_serviceClient) NotifyServiceReloadConfig();   // 后台服务模式：让服务重读 config.json

                // 「开机与自动化」开关变化 ⇒ 联动计划任务（开 = 创建，关 = 删除）。
                // 失败如实弹窗并**回滚开关**：不能出现"界面显示开着、任务却没建"的假象。
                if (autoStartBefore != _config.AutoStartEnabled &&
                    !AutoStartService.Apply(_config.AutoStartEnabled, out string taskError))
                {
                    _config.AutoStartEnabled = autoStartBefore;
                    ConfigService.Save(_config, out _);
                    Log(Locale.T("main.log.autoStartTaskFailed", taskError));
                    Dialogs.Fail(this, Locale.T("dialog.fail.autoStartTask"),
                        Locale.T("main.msg.autoStartTaskFailed", taskError));
                }
            }
            else
            {
                Log(Locale.T("main.log.configSaveFailed", error));
                Dialogs.Fail(this, Locale.T("dialog.fail.configSave"),
                    Locale.T("main.msg.configSaveFailed", error, ServiceConstants.ConfigFilePath));
            }
        }

        private void 检查器ToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            if (_inspector == null || _inspector.IsDisposed)
            {
                // 传"取当前数据源"的闭包：本地模式看本进程引擎，服务模式经 IPC 取服务端快照（见 Form1.Service.cs）
                _inspector = new Inspector(() => GetInspectorTargets());
            }
            _inspector.Show();
            _inspector.BringToFront();
        }

        /// <summary>
        /// 「校验 L2」：打开只读校验对话框（先校验、看到结果后再决定是否修复）。
        /// 目标运行中由状态栏刷新把它置灰，这里再兜一次——校验要独占 L2 容器与源盘，运行中必然抢不到锁。
        /// </summary>
        private void 校验L2ToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            // 服务模式且服务空闲时允许：由界面进程直接操作 L2 容器与源盘（服务在加速/启停中则提示先停止）
            if (BlockServiceClientWhenActive("service.msg.stopBeforeLocal")) return;
            if (IsAnyTargetRunning || HasTargetWork)
            {
                Dialogs.Notice(this, Locale.T("dialog.notice.accelerating"), Locale.T("main.msg.verifyRunningCannot"));
                return;
            }

            // 校验要针对**某一块具体的盘**。先扫出所有 L2 目录，按容器头里的归属散列
            // 把候选收窄到"身份匹配的那些盘"（按容器头的归属散列）。
            PhysicalDiskInfo? target = null;
            L2CacheInfo? cache = null;
            try
            {
                List<PhysicalDiskInfo> disks = PhysicalDiskHandle.Enumerate();
                if (disks.Count == 0)
                {
                    Dialogs.Notice(this, Locale.T("dialog.notice.noDisks"), Locale.T("main.msg.noDisks"));
                    return;
                }

                List<L2CacheInfo> caches = SsdCacheService.DescribeAllL2Caches(_config);
                var owners = new HashSet<long>(caches.Where(c => c.Recognized).Select(c => c.OwnerIdentity));
                if (owners.Count == 0)
                {
                    Dialogs.Notice(this, Locale.T("dialog.notice.noOwnerDisk"), Locale.T("main.msg.verifyNoOwnerDisk"));
                    return;
                }

                List<PhysicalDiskInfo> owned = disks.Where(d => owners.Contains(L2Verifier.Identify(d))).ToList();
                if (owned.Count == 0)
                {
                    // 容器在、但归属的那块盘不在本机：没接上 / 已在别处联机 / 远程形态（本地校验只支持本地盘）。
                    // 此时**不回退到完整清单**——本机没有任何正确的候选，让用户从盘堆里挑只会挑错。
                    Dialogs.Notice(this, Locale.T("dialog.notice.noOwnerDisk"), Locale.T("main.msg.verifyNoOwnerDisk"));
                    return;
                }

                using var pick = new PickerForm(owned, _state.PhysicalDiskIdentity,
                    okTextKey: "selectDisk.ok.verify");
                if (pick.ShowDialog(this) != DialogResult.OK || pick.SelectedDisk == null) return;
                target = pick.SelectedDisk;

                long owner = L2Verifier.Identify(target);
                cache = caches.Find(c => c.Recognized && c.OwnerIdentity == owner);
                if (cache == null)
                {
                    Dialogs.Notice(this, Locale.T("dialog.notice.noOwnerDisk"), Locale.T("main.msg.verifyNoOwnerDisk"));
                    return;
                }
            }
            catch (Exception ex)
            {
                Dialogs.Fail(this, Locale.T("dialog.fail.enumerateDisk"), Locale.T("main.msg.enumerateFailed", ex.Message));
                return;
            }

            if (target == null || cache == null) return;

            // 校验同样会把源盘脱机（L2Verifier.Open → PhysicalDiskHandle.OpenReadOnly），
            // 所以在打开校验窗口之前先查一遍占用（见 docs/启动前占用检查_设计与施工计划.md）。
            if (!ConfirmOccupancyBeforeVerify(target)) return;

            // L2Verifier 只读 config.SsdCachePath：给它一份指向"这块盘自己的目录"的副本
            DiskConfig verifyConfig = _config.Clone();
            verifyConfig.EnableSsdCache = true;
            verifyConfig.SsdCachePath = cache.Directory;
            using (var dialog = new L2VerifyForm(verifyConfig, target.DiskNumber))
            {
                dialog.ShowDialog(this);
            }
            RefreshStatus();
        }

        /// <summary>
        /// 「重新联机源盘」：把本程序脱机的那块盘交回系统（等价于「磁盘管理 → 联机」）。
        ///
        /// 为什么要有它：停止加速后盘**刻意保持脱机**（盘归本程序管 ⇒ 跨重启的 L2 账本才敢直接采信），
        /// 以前只能让用户自己去磁盘管理点。这里复用启动时的选盘对话框，**只列脱机盘**。
        ///
        /// 代价已当面说清（对话框的提示语就写着）：联机后该盘**脱离本程序控制**，
        /// 下次加速时 L2 缓存会被判为过期而要求校验——因为它可能已被别的程序写过。
        /// </summary>
        private void 重新联机源盘ToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            // 服务模式且服务空闲时允许：界面进程直接调 TryReonlineDisk（服务在加速/启停中则提示先停止）
            if (BlockServiceClientWhenActive("service.msg.stopBeforeLocal")) return;
            if (IsAnyTargetRunning || HasTargetWork)
            {
                Dialogs.Notice(this, Locale.T("dialog.notice.accelerating"), Locale.T("main.msg.reonlineRunningCannot"));
                return;
            }

            // 联机哪一块由用户定（与启动/校验共用同一个选盘对话框与同一份清单）
            PhysicalDiskInfo? picked;
            try
            {
                List<PhysicalDiskInfo> disks = PhysicalDiskHandle.Enumerate();
                if (disks.Count == 0)
                {
                    Dialogs.Notice(this, Locale.T("dialog.notice.noDisks"), Locale.T("main.msg.noDisks"));
                    return;
                }
                using var pick = new PickerForm(disks, _state.PhysicalDiskIdentity, offlineOnly: true,
                    okTextKey: "selectDisk.ok.reonline");
                if (pick.ShowDialog(this) != DialogResult.OK || pick.SelectedDisk == null) return;
                picked = pick.SelectedDisk;
            }
            catch (Exception ex)
            {
                Dialogs.Fail(this, Locale.T("dialog.fail.enumerateDisk"), Locale.T("main.msg.enumerateFailed", ex.Message));
                return;
            }

            // 会话可以没有（未启动）：此时随便用一个临时引擎做只读状态判断即可，
            // 真正的"能不能联机"判据在 TargetService 内部（未运行 + 没连接才允许）。
            TargetService reonlineEngine = PrimarySession?.Engine ?? new TargetService(_config);
            if (reonlineEngine.TryReonlineDisk(picked.DiskNumber, out string error))
            {
                // 联机成功后重新枚举一次：选盘时那块盘是脱机的（没有盘符），旧快照会把盘符槽写成「脱机」
                PhysicalDiskInfo? refreshed = null;
                try { refreshed = PhysicalDiskHandle.Enumerate().Find(d => d.DiskNumber == picked.DiskNumber); }
                catch { /* 取不到就退回简称 */ }
                Log(Locale.T("main.log.reonlineDone", refreshed != null
                    ? DiskText.Full(refreshed)
                    : DiskText.Short(picked.DiskNumber)));
                Log(Locale.T("main.log.reonlineCacheWarn"));
            }
            else
            {
                Log(Locale.T("main.log.reonlineFailed", error));
                Dialogs.Fail(this, Locale.T("dialog.fail.reonline"), error);
            }

            RefreshStatus();
        }

        /// <summary>
        /// 「占用查询」：选一块**联机**盘，查出谁正打开着它上面的文件。
        ///
        /// 入口有两处，走的是同一套界面：菜单栏（本方法），以及「停止失败」分支框的「检查占用」。
        /// 加速中的盘在选盘框里会带 `(加速中)` 标注——那其实是它的克隆盘，用户看到的盘符就挂在这块上。
        /// </summary>
        private void 占用查询ToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            BeginOccupancyQuery(null);
        }

        /// <summary>
        /// 打开占用查询的选盘框并执行。<paramref name="preselectDiskNumber"/> 非空时默认选中该盘
        /// （停止失败后跳过来用），**仍需用户自己点「开始检查」**。
        /// </summary>
        private void BeginOccupancyQuery(int? preselectDiskNumber)
        {
            List<PhysicalDiskInfo> disks;
            try
            {
                // 只查联机盘：脱机盘没有挂载点，卷映射定位不到，查了也只会得到"没有定位到这块盘的卷"
                disks = PhysicalDiskHandle.Enumerate().FindAll(d => d.IsOnline);
            }
            catch (Exception ex)
            {
                Dialogs.Fail(this, Locale.T("dialog.fail.enumerateDisk"),
                    Locale.T("main.msg.enumerateFailed", ex.Message));
                return;
            }

            if (disks.Count == 0)
            {
                Dialogs.Notice(this, Locale.T("dialog.notice.noOnlineDisk"),
                    Dialogs.Body(Locale.T("main.msg.noOnlineDisks"), Locale.T("occupy.enumerate.connect")));
                return;
            }

            // 加速中的盘 = 各会话记录的克隆盘号
            var accelerated = new List<int>();
            foreach (Session session in _sessions)
            {
                if (!session.Engine.IsRunning) continue;
                accelerated.AddRange(session.Engine.CloneDiskNumbers);
            }

            string? identity = null;
            if (preselectDiskNumber is int number)
            {
                PhysicalDiskInfo? target = disks.Find(d => d.DiskNumber == number);
                identity = target == null ? null : PhysicalDiskHandle.DescribeIdentity(target);
            }

            PhysicalDiskInfo? picked;
            using (var pick = new PickerForm(disks, identity ?? string.Empty,
                       occupancyMode: true, okTextKey: "selectDisk.ok.occupy",
                       acceleratedDiskNumbers: accelerated))
            {
                if (pick.ShowDialog(this) != DialogResult.OK || pick.SelectedDisk == null) return;
                picked = pick.SelectedDisk;
            }

            OccupancyQuery.Run(this, picked, accelerated.Contains(picked.DiskNumber));
        }

        /// <summary>
        /// 「远程」对话框：**配对关系与监听的唯一管理入口**。
        /// 它是**一次性的**——操作做完就关，长期状态由主界面那四处可变文本显示（见 后续待办.md 第一节的 UI 定稿）。
        ///
        /// 远程整体是**实验性特性**：进门前要先让用户在"不保证可用、不保证数据安全"上明确点头，
        /// 所以下面第一件事就是那道警告（**每次都弹**，不做"不再提示"）。
        /// </summary>
        private void 远程ToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            if (!EnsureRemoteAllowed()) return;
            if (HasTargetWork) return;
            if (!ConfirmExperimentalRemote()) return;

            using var dialog = new RemoteForm(
                _config,
                isActive: () => _peer != null || _remoteListener != null,
                statusText: () => _remoteStatus,
                canDisconnect: () => !IsAnyTargetRunning && !HasTargetWork && !_remoteStartPending,
                onOpenServer: OpenRemoteServer,
                onPair: PairRemoteClient,
                onDisconnect: DisconnectRemote);

            dialog.ShowDialog(this);
            ConfigService.Save(_config, out _);
            RefreshStatus();
        }

        /// <summary>
        /// 「远程」的实验性特性警告。
        ///
        /// 要挡住的是两类后果，必须写明白：
        /// ① **不保证可用**——配对/传输都可能失败或卡住，它是自研协议、只经过有限的联调；
        /// ② **不保证数据安全**——通道**不加密**，而且一旦同意对端要盘，本机会把**整块物理盘脱机后交出去**，
        ///    对方在其上写什么、程序出什么缺陷，都可能落到你的数据上。
        ///
        /// 返回 false = 用户没同意，**不进入远程界面**（不是"进去但不操作"）。
        /// </summary>
        private bool ConfirmExperimentalRemote()
        {
            return Dialogs.Proceed(this, Locale.T("dialog.experimental"),
                Locale.T("main.msg.experimentalRemote"));
        }

        /// <summary>【监听方】开放监听。**此时不脱机任何盘**——只有对端点名要某块盘、你点了同意之后才脱机</summary>
        private void OpenRemoteServer(int port)
        {
            try
            {
                _config.RemoteListenPort = port;
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                _remoteListener = listener;
                _remoteStatus = Locale.T("main.remote.listening", port);

                Log(Locale.T("main.log.remoteServiceOpened", port));
                Log(Locale.T("main.log.remoteNoEncryption"));

                EnsureAccepting();
            }
            catch (Exception ex)
            {
                _remoteListener = null;
                Dialogs.Fail(this, Locale.T("dialog.fail.openRemote"), Locale.T("main.msg.openRemoteFailed", ex.Message));
            }
            RefreshStatus();
        }

        /// <summary>
        /// 【监听方】在后台**循环**等对端连上来（直到监听器被关闭）。
        ///
        /// **必须循环**：只接一次的话，"断开后再配对"就没人接了——对端 TCP 连得上（backlog 收得下），
        /// 但没人跟它握手，它会**卡在"正在配对远程服务"**上。
        /// </summary>
        private void AcceptLoop(TcpListener listener)
        {
            try
            {
                while (true)
                {
                    RemotePeer? peer;
                    try
                    {
                        // 分派规则见 RemotePeer.Accept：新建实例 / 挂到旧实例 / 返回 null（拒绝）
                        peer = RemotePeer.Accept(listener, _peer);
                    }
                    catch (Exception ex)
                    {
                        // **只有"监听器真被关掉"才是正常退出**（用户在「远程」里点了关闭）。
                        // 其余异常一律是"这一条连接是垃圾"——连上却不发 Hello 的探针、扫端口的扫描器、
                        // 握手途中被掐断。**绝不能把循环带走**：循环一死，监听 socket 还在、内核照旧完成
                        // 三次握手，于是对端"连得上却永远等不到 HelloAck"，表现为配对长时间不响应（已实际踩到）。
                        // 判据是"字段里的引用还是不是我自己"——关闭服务时会先把它摘成 null。
                        if (!ReferenceEquals(_remoteListener, listener)) return;
                        Log(Locale.T("main.log.droppedHandshake", ex.Message));
                        continue;
                    }

                    if (peer == null)
                    {
                        Invoke(new Action(() =>
                        {
                            Log(Locale.T("main.log.rejectedNewConnection"));
                            RefreshStatus();
                        }));
                        continue;
                    }

                    // 用同步 Invoke：让"认领"在下一轮 Accept 之前完成
                    Invoke(new Action(() =>
                    {
                        if (ReferenceEquals(peer, _peer))
                        {
                            // 旧实例的链路接回来了（它可能在用对方的盘，本地 target 不受影响）
                            _remoteStatus = Locale.T("main.remote.pairedWith", peer.PeerName);
                            Log(Locale.T("main.log.connectionRestored", peer.PeerName));
                        }
                        else
                        {
                            _peer?.Dispose();
                            _peer = peer;
                            HookPeer(peer);
                            _remoteStatus = Locale.T("main.remote.pairedWith", peer.PeerName);
                            Log(Locale.T("main.log.paired", peer.PeerName));
                        }
                        RefreshStatus();
                    }));
                }
            }
            finally
            {
                Interlocked.Exchange(ref _accepting, 0);
            }
        }

        /// <summary>确保监听循环在跑（开放服务时、以及断开配对之后，都要重新开始等下一个对端）</summary>
        private void EnsureAccepting()
        {
            TcpListener? listener = _remoteListener;
            if (listener == null) return;
            if (Interlocked.CompareExchange(ref _accepting, 1, 0) != 0) return;

            Task.Run(() =>
            {
                try
                {
                    AcceptLoop(listener);
                }
                catch (Exception ex)
                {
                    Interlocked.Exchange(ref _accepting, 0);
                    Log(Locale.T("main.log.acceptLoopCrashed", ex.Message));
                }
            });
        }

        /// <summary>给新配对的对端挂回调（两端共用同一套）</summary>
        private void HookPeer(RemotePeer peer)
        {
            peer.OnAuthorize = AuthorizeRemoteDisk;
            peer.OnStateChanged += () => { if (IsHandleCreated) BeginInvoke(new Action(RefreshStatus)); };
            peer.OnServiceEnded += OnRemoteServiceEnded;

            // **对端主动断开**（不是掉线）：清掉它、回到"等待配对"，并重新开始等下一个对端。
            // 不处理的话，本端会一直停在"已配对·等待重连"——实际再也不会有人连回来。
            peer.OnPeerLeft += () =>
            {
                if (!IsHandleCreated) return;
                BeginInvoke(new Action(() =>
                {
                    if (ReferenceEquals(_peer, peer)) _peer = null;
                    _remoteStartPending = false;
                    _remoteStatus = _remoteListener != null ? Locale.T("main.remote.listeningWaiting") : string.Empty;
                    Log(Locale.T("main.log.peerLeft", peer.PeerName));
                    EnsureAccepting();
                    RefreshStatus();
                }));
            };
        }

        /// <summary>
        /// 【服务端】全流程**唯一的人工闸门**："是否信任并同意脱机"。
        /// 由协议服务端在它的连接线程上调用，这里 marshal 回 UI 线程等用户点击
        /// （是同步 Invoke：连接线程会一直等到你点完，期间 UI 本身是响应的）。
        /// </summary>
        private bool AuthorizeRemoteDisk(PhysicalDiskInfo target, string client)
        {
            if (InvokeRequired)
            {
                return (bool)Invoke(new Func<PhysicalDiskInfo, string, bool>(AuthorizeRemoteDisk), target, client);
            }

            if (IsAnyTargetRunning || HasTargetWork) return false;

            return Dialogs.Confirm(this, Locale.T("dialog.authorizeRemote"),
                Locale.T("main.msg.authorizeRemote", target.DiskNumber, target.Model,
                    target.SizeText, target.BytesPerSector, client));
        }

        /// <summary>【监听方】关闭远程服务（**还配对着时拒绝**，与"挂着 iSCSI 就拒绝停止"同源）</summary>
        private void CloseRemoteServer()
        {
            if (_remoteListener == null) return;

            if (_peer != null)
            {
                Dialogs.Notice(this, Locale.T("dialog.closeRejected"),
                    Locale.T("main.msg.stillPairedCannotClose", _peer.PeerName));
                return;
            }

            // **先摘引用、再 Stop**：AcceptLoop 靠"字段里的引用还是不是它自己"来区分
            // "我是被用户关掉的（正常退出）"与"刚才是某条垃圾连接（记条日志继续接）"。
            // 顺序反过来的话，Stop 触发的那次异常会被当成垃圾连接，循环就在一个死监听器上空转了。
            TcpListener? listener = _remoteListener;
            _remoteListener = null;
            try { listener?.Stop(); } catch { /* 已经停了 */ }
            _remoteStatus = string.Empty;
            Log(Locale.T("main.log.remoteServiceClosed"));
            RefreshStatus();
        }

        /// <summary>【客户端】发起配对（在后台线程做网络连接，**不阻塞 UI**）</summary>
        private void PairRemoteClient(string address)
        {
            if (!TryParseAddress(address, out string host, out int port))
            {
                Dialogs.Notice(this, Locale.T("dialog.notice.badAddress"), Locale.T("main.msg.badAddressFormat"));
                return;
            }

            _remoteStatus = Locale.T("main.remote.pairing", address);
            Log(Locale.T("main.log.pairingRemote", address));
            RefreshStatus();

            Task.Run(() =>
            {
                try
                {
                    RemotePeer peer = RemotePeer.Connect(host, port);
                    BeginInvoke(new Action(() =>
                    {
                        _peer = peer;
                        HookPeer(peer);
                        _remoteStatus = Locale.T("main.remote.pairedWithAddress", peer.PeerName, address);
                        Log(Locale.T("main.log.pairedWithAddress", peer.PeerName, address));
                        RefreshStatus();
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(() =>
                    {
                        _remoteStatus = string.Empty;
                        Log(Locale.T("main.log.pairFailed", ex.Message));
                        Dialogs.Fail(this, Locale.T("dialog.fail.pair"), Locale.T("main.msg.pairFailed", ex.Message));
                        RefreshStatus();
                    }));
                }
            });
        }

        private static bool TryParseAddress(string address, out string host, out int port)
        {
            host = string.Empty;
            port = 0;
            int colon = address.LastIndexOf(':');
            if (colon <= 0 || colon == address.Length - 1) return false;
            host = address[..colon].Trim();
            return int.TryParse(address[(colon + 1)..].Trim(), out port) && port > 0 && port <= 65535;
        }

        /// <summary>
        /// 【已配对】取消正在进行的"选盘 + 等对端授权"：**只放弃这次请求，配对与连接都保留**。
        /// 与「断开配对」是两回事——后者是解除连接层的动作（见 <see cref="DisconnectRemote"/>）。
        /// 之所以由主按钮承担：上一步就是这枚按钮按下去的（「启动加速」），在同一枚按钮上取消最符合直觉。
        /// </summary>
        private void CancelRemoteRequest()
        {
            _peer?.CancelPendingRequest();
            _remoteStartPending = false;
            _remoteStatus = Locale.T("main.remote.pairedWith", _peer?.PeerName);
            Log(Locale.T("main.log.requestCancelled"));
            RefreshStatus();
        }

        /// <summary>【已配对】断开配对（**只在加速停止时可用**——不能从正在跑的数据层脚下抽走连接）</summary>
        private void DisconnectRemote()
        {
            if (IsAnyTargetRunning || HasTargetWork)
            {
                Dialogs.Notice(this, Locale.T("dialog.notice.stopFirst"), Locale.T("main.msg.stopBeforeDisconnect"));
                return;
            }

            if (_peer != null)
            {
                _peer.Disconnect();   // 先告诉对端"我是主动走的"，它才会立刻回到"等待配对"而不是等重连
                _peer.Dispose();
                _peer = null;
            }
            _remoteStartPending = false;
            _remoteStatus = _remoteListener != null ? Locale.T("main.remote.listeningWaiting") : string.Empty;
            Log(Locale.T("main.log.remoteDisconnected"));
            EnsureAccepting();        // 监听方：重新开始等下一个对端
            RefreshStatus();
        }

        /// <summary>
        /// 【客户端】点「启动加速」：列对端磁盘 → 弹「选择硬盘」→ 请求对端脱机 → 成功后起本地 iSCSI target。
        /// 网络往返都在后台线程，主按钮在这期间显示「取消请求」
        /// （**取消走主按钮**，因为上一步就是它按下去的，在同一枚按钮上取消最符合直觉）。
        /// </summary>
        private void StartRemoteTarget()
        {
            RemotePeer peer = _peer!;

            // **列盘也要走后台线程**：它是同步网络往返，放在 UI 线程上会把界面钉死。
            // （而且"沉默等待"意味着它可能等很久——对端进程卡死时我们不设请求超时。）
            _remoteStatus = Locale.T("main.remote.fetchingDisks");
            RefreshStatus();

            Task.Run(() =>
            {
                IReadOnlyList<RemoteDiskInfo> disks;
                try
                {
                    disks = peer.ListDisks();
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(() =>
                    {
                        _remoteStatus = Locale.T("main.remote.pairedWith", peer.PeerName);
                        Log(Locale.T("main.log.fetchDisksFailed", ex.Message));
                        Dialogs.Fail(this, Locale.T("dialog.fail.fetchDisks"), Locale.T("main.msg.fetchDisksFailed", ex.Message));
                        RefreshStatus();
                    }));
                    return;
                }

                BeginInvoke(new Action(() => PickRemoteDisk(peer, disks)));
            });
        }

        /// <summary>列盘回来后（UI 线程）：弹「选择硬盘」→ 再在后台请求对端脱机</summary>
        private void PickRemoteDisk(RemotePeer peer, IReadOnlyList<RemoteDiskInfo> disks)
        {
            _remoteStatus = Locale.T("main.remote.pairedWith", peer.PeerName);
            RefreshStatus();

            if (disks.Count == 0)
            {
                Dialogs.Notice(this, Locale.T("dialog.notice.peerNoDisks"), Locale.T("main.msg.peerNoDisks"));
                return;
            }

            using var pick = new PickerForm(disks, _remoteDiskIdentity, "selectDisk.ok.start");
            if (pick.ShowDialog(this) != DialogResult.OK || pick.SelectedRemoteDisk == null) return;
            RemoteDiskInfo chosen = pick.SelectedRemoteDisk;

            _remoteStartPending = true;
            _remoteStatus = Locale.T("main.remote.diskSelected", chosen.DisplayName);
            Log(Locale.T("main.log.waitingServer"));   // 过程信息走日志，不占按钮文案
            RefreshStatus();

            Task.Run(() =>
            {
                try
                {
                    BlockSourceInfo info = peer.BeginService(chosen.Identity);
                    BeginInvoke(new Action(async () =>
                    {
                        try
                        {
                            await FinishRemoteStartAsync(peer, info, chosen.Identity);
                        }
                        catch (Exception ex)
                        {
                            // async void 回调：异常绝不能再往外抛（会走 Application.ThreadException）。
                            Log(Locale.T("main.log.startFailed", ex.Message));
                            Dialogs.Fail(this, Locale.T("dialog.startFailed"), ex.Message);
                        }
                    }));
                }
                catch (OperationCanceledException)
                {
                    // 用户点了「取消请求」：正常路径，不该报错——配对与连接都还在
                    BeginInvoke(new Action(() =>
                    {
                        _remoteStartPending = false;
                        RefreshStatus();
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(() =>
                    {
                        _remoteStartPending = false;
                        _remoteStatus = Locale.T("main.remote.pairedWith", peer.PeerName);
                        Log(Locale.T("main.log.peerRejected", ex.Message));
                        Dialogs.Fail(this, Locale.T("dialog.remoteStartFailed"), ex.Message);
                        RefreshStatus();
                    }));
                }
            });
        }

        /// <summary>
        /// 通知对端"我不再用这块盘了"。失败只落诊断日志——调用点处在 async void 的 UI 回调里，
        /// 异常再往外抛会直接进 Application.ThreadException，而"通知失败"本身不影响本地收尾。
        /// </summary>
        private static async Task EndRemoteServiceQuietly(RemotePeer peer)
        {
            try { await Task.Run(peer.EndService); }
            catch (Exception ex) { LogService.DebugFile($"通知对端收回盘失败（已忽略）：{ex.Message}"); }
        }

        /// <summary>
        /// 对端授权通过之后、在 UI 线程上完成的远程启动收尾。
        ///
        /// **独立成方法**是为了让上面那个 <c>BeginInvoke(async …)</c> 回调只剩一层 try/catch：
        /// async void 回调里逸出的异常会直接进 Application.ThreadException（表现为"程序出错"弹窗）。
        /// </summary>
        private async Task FinishRemoteStartAsync(RemotePeer peer, BlockSourceInfo info, string identity)
        {
            bool stillRequested = _remoteStartPending;
            _remoteStartPending = false;
            _remoteDiskIdentity = identity;
            // 选盘等授权期间仍可取消；起本地 target 后进入不可重入的启停阶段。
            if (HasTargetWork || IsAnyTargetRunning) return;
            if (!stillRequested || !ReferenceEquals(_peer, peer))
            {
                await EndRemoteServiceQuietly(peer);
                return;
            }

            // L2 启动前预检：本地 / 远程共用同一份本地 L2，所以口径完全一致
            // （差别只有两点：远程不判"盘原本是否联机"，也不支持逐块校验，见 PrepareL2BeforeStart）。
            if (!PrepareL2BeforeStart(_config, info, -1, localOnlineCheck: false, out _))
            {
                await EndRemoteServiceQuietly(peer);
                return;
            }

            _targetOperationPending = true;
            _targetOperationStarting = true;
            RefreshStatus();
            try
            {
                // 远程也是一个普通会话（Disk == null），与本地会话共用同一套启停/检查器逻辑
                Session session = CreateSession(disk: null, index: 0);
                if (await StartRemoteTargetCore(session, peer, info))
                {
                    _sessions.Add(session);
                    _remoteStatus = Locale.T("main.remote.accelerating", info.Model);
                    Log(Locale.T("main.log.remoteDiskReady", info.Model, ((double)info.SizeBytes / 1024 / 1024 / 1024).ToString("F1")));
                    LogAutoMountResult(session.Engine, isPrimary: true);
                }
                else
                {
                    await EndRemoteServiceQuietly(peer);
                }
            }
            finally
            {
                _targetOperationPending = false;
                RefreshStatus();
            }
        }

        /// <summary>
        /// 远程形态的启动。**L2 账本的一切已经在 <see cref="PrepareL2BeforeStart"/> 里问完了**
        /// （远程与本地共用同一份本地 L2，所以口径一致），这里只剩"起引擎 + 处理返回值"。
        /// </summary>
        private async Task<bool> StartRemoteTargetCore(Session session, RemotePeer peer, BlockSourceInfo info)
        {
            try
            {
                EngineResult result = await Task.Run(() => session.Engine.StartRemote(peer, info));
                if (result.Ok) return true;

                Log(Locale.T("main.log.startFailed", result.Message));
                Dialogs.Fail(this, Locale.T("dialog.remoteStartFailed"), result.Message);
                return false;
            }
            catch (Exception ex)
            {
                // 真异常（例如自动 iSCSI 登录失败、L2 初始化失败）：同样按"启动失败"处理，
                // 由调用方收回远端服务；异常消息里已带可读的处置建议。
                Log(Locale.T("main.log.startFailed", ex.Message));
                Dialogs.Fail(this, Locale.T("dialog.remoteStartFailed"), ex.Message);
                return false;
            }
        }

        /// <summary>对端宣告"我没法继续提供了"（盘被拔等）：**停掉本地 target**，让上层干净地看到设备消失</summary>
        private async void OnRemoteServiceEnded(string reason)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(OnRemoteServiceEnded), reason);
                return;
            }

            Log(Locale.T("main.log.peerStoppedServing", reason));
            // 启动期间的结束通知延后到当前操作完成，不能并发驱动同一个生命周期。
            while (_targetOperationPending)
            {
                await Task.Delay(100);
                if (IsDisposed) return;
            }
            _targetOperationPending = true;
            _targetOperationStarting = false;
            RefreshStatus();
            try
            {
                Session? session = _sessions.Find(s => s.IsRemote);
                if (session != null && session.Engine.IsRunning)
                {
                    EngineResult stopped = await Task.Run(session.Engine.Stop);
                    if (stopped.Ok) _sessions.Remove(session);
                    else Log(Locale.T("main.log.stopLocalFailed", stopped.Message));
                }
            }
            catch (Exception ex)
            {
                Log(Locale.T("main.log.stopLocalFailed", ex.Message));
            }
            finally { _targetOperationPending = false; }

            _remoteStartPending = false;
            _remoteStatus = Locale.T("main.remote.pairedWith", _peer?.PeerName);
            RefreshStatus();
        }

        #endregion

        #region 启停

        private void Form1_Load(object sender, EventArgs e)
        {
            // 后台服务模式的界面：先连上服务（轮询状态/日志），本进程不再直接碰磁盘引擎
            if (_serviceClient) StartServiceClientOnLoad();

            // 登录后自动启动（计划任务带 --autostart 拉起）：**抢在一切可延后的初始化之前**先把等盘/加速链路发出去。
            // 登录瞬间启动项扎堆（盘上的自启程序也在等 F: 出现），这里每省一点，F: 就早一点就绪：
            // 日志提示 / 状态刷新 / 检查更新 / GitHub 徽标 / 计划任务自校正都不挡在加速前面——
            // 状态与按钮文案由 1 秒定时器补刷，任务自校正改到后台线程（失败仍只落诊断日志）。
            if (_autoStartRequested)
            {
                _ = RunAutoStartSafelyAsync();
                bool autoStartEnabled = _config.AutoStartEnabled;
                _ = Task.Run(() =>
                {
                    if (!AutoStartService.Ensure(autoStartEnabled, out string autoStartTaskError))
                    {
                        LogService.DebugFile($"开机自启计划任务校正失败：{autoStartTaskError}");
                    }
                });
                return;
            }

            // 启动提示：**一次 AppendText 写入、三行文字**（文本里带 \n），只产生一次 UI 刷新。
            // 内容是 Beta 免责 + 脱机说明 + 帮助指路，替代原先散成三条的启动日志。
            Log(Locale.T("main.log.startupNotice"));

            // 32 位警示（与 Program.cs 那条同源：那里写诊断日志，这里写主界面日志框）。
            // 目的：别让后续开发者把 win-x86 当成 64 位发布出去——那是 32 位，L1 池会被地址空间卡死在 ~4GB，
            // 与物理内存水位无关（性能骤降、日志被"无法分配新的 Slab"刷爆）。
            if (!Environment.Is64BitProcess)
            {
                Log(Locale.T("main.log.bitnessWarning32"));
            }

            RefreshStatus();

            // 检查更新：后台拉一次仓库里的版本号，**只在它与当前版本号不同时**提一行（见 UpdateService）。
            // 与启动日志同处一处，是为了让"提示"落在用户启动后正好能看到的位置。
            CheckForUpdates();

            // 右下角的 GitHub 徽标：同样后台下载，失败就保持隐藏（见 LoadGitHubBadge）。
            LoadGitHubBadge();

            // 开机自启计划任务校正（幂等）：开关开着但任务丢了 / exe 路径变了 ⇒ 重建；开关关了但任务还在 ⇒ 删除。
            // 失败只落诊断日志，不打扰正常启动（设置窗口保存时会如实报错）。
            if (!AutoStartService.Ensure(_config.AutoStartEnabled, out string autoStartTaskError))
            {
                LogService.DebugFile($"开机自启计划任务校正失败：{autoStartTaskError}");
            }
        }

        /// <summary>
        /// 自动启动的总兜底：未观察的 Task 异常绝不抛到 UI 线程（那会弹崩溃框、卡住登录桌面）；
        /// 只落诊断日志 + 主界面日志，按"已中止"处理。
        /// </summary>
        private async Task RunAutoStartSafelyAsync()
        {
            try
            {
                await AutoStartAccelerationAsync();
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"自动启动异常：{ex}");
                try { Log(Locale.T("main.log.autostart.aborted")); } catch { /* 窗口可能已在关闭 */ }
            }
        }

        /// <summary>
        /// 启动时的静默检查更新：拉远端 csproj 里的版本号，**与当前版本号不同**才在日志区提一行；
        /// 相同、取不到、网络异常都**不输出任何东西**（见 <see cref="UpdateService"/>）。
        ///
        /// 跑在后台线程、不阻塞启动；`await` 默认捕获 UI 上下文，故回来写日志框时已在 UI 线程。
        /// </summary>
        private async void CheckForUpdates()
        {
            try
            {
                string? remote = await UpdateService.FetchRemoteVersionAsync();
                if (remote == null) return;   // 取不到：静默

                string current = UpdateService.CurrentVersion;
                if (string.Equals(remote, current, StringComparison.OrdinalIgnoreCase)) return;   // 版本一致：静默

                // 只比"是否不同"，不比大小：本地比远端新（如从源码自己编译）时也会走到这里，这没问题。
                Log(Locale.T("main.log.updateAvailable", current, remote, UpdateService.RepoUrl));
            }
            catch (Exception ex)
            {
                // async void 入口：异常不能再往外抛（会走 Application.ThreadException）。
                // 检查更新纯属锦上添花，出任何事都静默。
                LogService.DebugFile($"检查更新失败（已忽略）：{ex.Message}");
            }
        }

        /// <summary>
        /// 主页右下角那枚 GitHub 徽标（shields.io 的 star 数小图），点击跳到仓库。
        /// **URL 末尾必须带 `.png`**：shields.io 默认回的是 SVG，WinForms 的 <see cref="PictureBox"/> 显示不了。
        /// </summary>
        private const string GitHubBadgeUrl =
            "https://img.shields.io/github/stars/youke1686/FlyDisk.png?style=flat-square&logo=github&logoColor=white&color=blue";

        /// <summary>徽标下载用的客户端（与 <see cref="UpdateService"/> 那只分开：用途不同、互不影响）</summary>
        private static readonly HttpClient BadgeHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

        /// <summary>
        /// 徽标的磁盘缓存（**与帮助文档同一处**：<see cref="ServiceConstants.DataDirectory"/>，
        /// 即 `%ProgramData%\FlyDisk\`）：每次启动先用它把图显示出来（离线也有图），再联网取新的、
        /// 成功就替换并覆盖写回。写不进去（目录受限等）也不影响使用，只是下次还得联网。
        /// </summary>
        private static readonly string BadgeCachePath =
            Path.Combine(ServiceConstants.DataDirectory, "github-badge.png");

        /// <summary>
        /// 装好右下角那一行：**先摆默认态（提示语 + "（点击前往）"默认文字），读到卡片再换成图**
        /// （见 <see cref="BadgeCachePath"/>）。卡片来源有两处——先本地缓存、再联网，谁先拿到用谁。
        /// 两处都没拿到就停在默认文字上：它同样可点击，所以右下角任何时候都进得去仓库。
        /// </summary>
        private async void LoadGitHubBadge()
        {
            // ① 默认态：先把"按钮"的默认文字摆出来（此刻就能点进仓库）
            ShowBadgePlaceholder();

            // ② 本地缓存里有卡片就立刻换上（同步读盘，毫秒级，不联网也能看到图）
            if (TryShowCachedBadge())
            {
                LogService.DebugFile("GitHub 徽标：已用本地缓存显示，正在联网刷新…");
            }

            // ③ 再联网取新的；成功了才替换（失败/无网就留下 ② 的缓存图或 ① 的默认文字）
            try
            {
                byte[] bytes = await BadgeHttp.GetByteArrayAsync(GitHubBadgeUrl);
                ShowBadgeImage(DecodeImage(bytes));
                TrySaveBadgeCache(bytes);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"GitHub 徽标下载失败，沿用缓存（没有则只留默认文字）：{ex.Message}");
            }
        }

        /// <summary>
        /// 显示"按钮"的默认态：一行 = 提示语 + "（点击前往）"占位文字（占的就是卡片的位置）。
        /// 卡片（本地缓存或联网图）一到就由 <see cref="ShowBadgeImage"/> 把它换掉。
        /// </summary>
        private void ShowBadgePlaceholder()
        {
            picGitHub.Visible = false;
            lblBadgePlaceholder.Visible = true;
            lblStarHint.Visible = true;
            PlaceBadgeRow();
        }

        /// <summary>把缓存里的徽标显示出来；缓存不存在或读坏了就返回 false（只落诊断日志）。</summary>
        private bool TryShowCachedBadge()
        {
            try
            {
                if (!File.Exists(BadgeCachePath)) return false;

                ShowBadgeImage(DecodeImage(File.ReadAllBytes(BadgeCachePath)));
                return true;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"GitHub 徽标缓存读取失败，已忽略：{ex.Message}");
                return false;
            }
        }

        /// <summary>把刚下到的图覆盖写回缓存；失败只落日志（下次启动就没缓存可用，仅此而已）。</summary>
        private static void TrySaveBadgeCache(byte[] bytes)
        {
            try
            {
                // 数据目录由帮助文档在启动时建过，这里再兜一次（万一它落盘失败）
                Directory.CreateDirectory(ServiceConstants.DataDirectory);
                File.WriteAllBytes(BadgeCachePath, bytes);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"GitHub 徽标缓存写入失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 解码图片。<see cref="Image.FromStream"/> 要求流在图片的**整个生命周期**内保持打开，
        /// 所以先克隆一份脱离流再放行 using——否则流一关，用它的图就废了。
        /// </summary>
        private static Image DecodeImage(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            using Image raw = Image.FromStream(stream);
            return new Bitmap(raw);
        }

        /// <summary>换上新图并摆位（旧的图要释放）；首次显示与联网刷新走过同一条路。</summary>
        private void ShowBadgeImage(Image image)
        {
            Image? previous = picGitHub.Image;
            picGitHub.Image = image;
            previous?.Dispose();

            // 卡片就位：把"（点击前往）"默认文字换掉（两者占同一个位置）
            lblBadgePlaceholder.Visible = false;
            picGitHub.Visible = true;
            lblStarHint.Visible = true;
            PlaceBadgeRow();
        }

        /// <summary>
        /// 把"提示语 + 卡片"这一行贴到内容区右下角：**行尾右贴边、上贴状态栏**，提示紧挨其左
        /// （"→"正好指向它）。行尾就是卡片图或它的默认文字"（点击前往）"——两者占同一位置。
        ///
        /// 尺寸要等图片下完 / 文字量好才知道，故位置不在 Designer 里定，而在这一行显示之后在这里算。
        /// </summary>
        private void PlaceBadgeRow()
        {
            const int margin = 10;
            const int gap = 6;

            // 行尾：有卡片图就用它，否则是"（点击前往）"默认文字
            Control tail = picGitHub.Visible ? picGitHub : lblBadgePlaceholder;

            tail.Location = new Point(
                ClientSize.Width - tail.Width - margin,
                statusStrip1.Top - tail.Height - margin);

            // 提示贴在行尾左侧、与行尾垂直居中
            lblStarHint.Location = new Point(
                tail.Left - lblStarHint.Width - gap,
                tail.Top + (tail.Height - lblStarHint.Height) / 2);
        }

        /// <summary>
        /// 点"求 star 提示"或 GitHub 徽标：用系统默认浏览器打开仓库页。打不开不是大事，只落诊断日志。
        /// </summary>
        private void OpenGitHubRepo(object? sender, EventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(UpdateService.RepoUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"打开 GitHub 仓库失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 主按钮：**三个形态共用一个按钮、就地换文案**（启动加速 / 取消请求 / 停止加速 / 关闭远程服务 …）。
        /// 按钮永远只表达"按下去会发生什么"——过程信息（如"等待服务端操作"）走日志，不占按钮文案。
        /// </summary>
        private void btnStartStop_Click(object? sender, EventArgs e)
        {
            // 服务模式且界面进程没有本地/远程活动：启停经 IPC 交给后台服务。
            // 远程在界面进程里运行时（配对/监听/远程会话），主按钮走下面的远程分支（启动/停止/关闭远程服务）。
            if (_serviceClient && !HasUiLocalActivity) { ServiceClientStartStopClicked(); return; }
            if (HasTargetWork) return;
            // 用户主动操作：取消正在等待的自动启动（让位给手动启动/停止）
            _autoStartWaiting = false;
            // ① 已配对：**两端对等**——本端能点「启动加速」去用对方的盘
            if (_peer != null)
            {
                // 本端正在被对方用（或等对方重连）：主按钮是灰的，这里再兜一次
                if (_peer.IsServingPeer || _peer.ServiceHoldRemainSeconds > 0) return;
                if (_remoteStartPending) { CancelRemoteRequest(); return; }   // 「取消请求」
                if (IsAnyTargetRunning) { StopTarget(); return; }           // 「停止加速」
                StartRemoteTarget();                                        // 「启动加速」
                return;
            }

            // ② 只开着监听、还没配对
            if (_remoteListener != null)
            {
                CloseRemoteServer();
                return;
            }

            // ③ 本地（现状）
            if (IsAnyTargetRunning) StopTarget();
            else StartTarget();
        }

        private async void StartTarget()
        {
            // **每次启动都要选盘**（见 后续待办.md 第一节的"选盘时机"）：
            // 用户改过配置后可能隔几天才点启动，很容易忘了当时选的是哪块；把选择放在启动的同一刻，做到所见即所选。
            // **可以多选**（2026-10-13 起）：选几块就同时加速几块 —— 每块一个独立引擎实例，
            // 各用各的端口 / IQN（见 <see cref="Session"/> 与 <see cref="BuildSessionConfig"/>）。
            List<PhysicalDiskInfo> picked;
            try
            {
                List<PhysicalDiskInfo> disks = PhysicalDiskHandle.Enumerate();
                if (disks.Count == 0)
                {
                    Dialogs.Notice(this, Locale.T("dialog.notice.noDisks"), Locale.T("main.msg.noDisks"));
                    return;
                }

                // 每块盘各有自己的 L2 卷：记下"这块盘的 L2 落在哪个物理盘"。
                // 只有**本次勾选的盘**确实用到某块盘上的 L2 时，那块盘才不能同时被加速；
                // 配置里其它盘用 L2 不影响本次选择。
                var l2CacheDiskByTarget = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (L2DiskConfig entry in _config.L2Disks)
                {
                    if (!entry.Enabled) continue;   // 停用的 L2 本次不用，不构成冲突
                    if (string.IsNullOrWhiteSpace(entry.DiskIdentity)) continue;
                    if (string.IsNullOrWhiteSpace(entry.CacheVolume)) continue;
                    int number = PhysicalDiskHandle.GetL2CacheDiskNumber(true, entry.CacheVolume);
                    if (number >= 0) l2CacheDiskByTarget[entry.DiskIdentity] = number;
                }

                using var pick = new PickerForm(disks, _state.LastAcceleratedDiskIdentities, l2CacheDiskByTarget,
                    "selectDisk.ok.start");
                if (pick.ShowDialog(this) != DialogResult.OK || pick.SelectedDisks.Count == 0) return;
                picked = pick.SelectedDisks;
            }
            catch (Exception ex)
            {
                Dialogs.Fail(this, Locale.T("dialog.fail.enumerateDisk"), Locale.T("main.msg.enumerateFailed", ex.Message));
                return;
            }

            // 选中的盘若有"不完整"的 L2 配置（选了盘但卷 / 上限留空），直接拒绝整批启动：
            // 不能把它静默当成"这块盘不启用 L2"——那等于用户以为配了、实际没配。
            if (!ValidateL2ConfigForStart(picked)) return;

            // 同一缓存卷上多块盘的 L2 上限要合起来算一次（逐盘检查看不到彼此）
            if (!ValidateL2SpaceForStart(picked)) return;

            // 多盘时端口 = 配置端口 + 序号：确保最后一块盘的端口也不超过 65535
            if ((long)_config.ListenPort + picked.Count - 1 > 65535)
            {
                Dialogs.Notice(this, Locale.T("dialog.startFailed"),
                    Locale.T("main.msg.listenPortOverflow", picked.Count, _config.ListenPort,
                        65536 - picked.Count));
                return;
            }

            // 记住这次的选择（**全部**）：只用于下次在选盘框里默认勾中，绝不作为启动依据
            _state.LastAcceleratedDiskIdentities = new List<string>();
            foreach (PhysicalDiskInfo disk in picked)
            {
                _state.LastAcceleratedDiskIdentities.Add(PhysicalDiskHandle.DescribeIdentity(disk));
            }
            _state.PhysicalDiskIdentity = _state.LastAcceleratedDiskIdentities[0];
            StateService.Save(_state, out _);

            _targetOperationPending = true;
            _targetOperationStarting = true;
            RefreshStatus();

            try
            {
                var started = new List<Session>();
                var failures = new List<string>();
                StartFailKind kind = await StartAllAsync(picked, runL2Preflight: true, started, failures);

                if (kind == StartFailKind.CloneDisk)
                {
                    // 克隆盘类失败是"可恢复"的（已知 workaround：重启登录常能绕开"冗余路径"判定）：
                    // 整套停止 → 等 1 秒 → **不再重跑 L2 预检**（用户刚才已经拍过板）→ 再试一次。
                    Log(Locale.T("main.log.cloneRetry"));
                    int failuresBeforeStop = failures.Count;
                    await StopStartedAsync(started, failures);
                    if (failures.Count > failuresBeforeStop)
                    {
                        // 有会话停不下来：**不能整套重试**（否则等于拿同一个引擎再启一次），
                        // 如实终止并把"停不下来"的原因一起弹出来。
                        Log(Locale.T("main.log.startAborted"));
                        ShowStartFailure(failures);
                        return;
                    }

                    await Task.Delay(CloneRetryDelayMs);

                    started.Clear();
                    failures.Clear();
                    kind = await StartAllAsync(picked, runL2Preflight: false, started, failures);
                }

                if (kind != StartFailKind.None)
                {
                    // 全成或全不成：把本次已起来的会话全部停掉（**盘保持脱机，不自动联机**）。
                    await StopStartedAsync(started, failures);
                    Log(Locale.T("main.log.startAborted"));
                    // 用户主动中止（L2 预检）不弹"启动失败"——预检对话框已经把原因说清楚了；
                    // 但若还有"停不下来"的会话，必须如实弹出来（否则用户以为已经全停了）。
                    if (kind != StartFailKind.Cancelled || failures.Count > 0) ShowStartFailure(failures);
                    return;
                }

                // **整批成功之后**才把会话登记进列表：失败路径不能留下半套会话。
                _sessions.AddRange(started);

                Log(Locale.T("main.log.multiDiskSummary", picked.Count));
            }
            finally
            {
                _targetOperationPending = false;
                _targetOperationStarting = false;
                RefreshStatus();
            }
        }

        // ===== 开机自动启动（计划任务 \FlyDisk\AutoStart 登录触发，带 --autostart）=====

        /// <summary>自动启动等待目标盘出现的最长时间（毫秒）</summary>
        private const int AutoStartWaitTimeoutMs = 180_000;

        /// <summary>
        /// 自动启动等待目标盘出现时的轮询间隔（毫秒）。登录瞬间网络 / iSCSI 连接往往刚就绪，
        /// 轮询太快费 CPU、2.5 秒又可能让 F: 晚出现一截，取 500 ms 平衡（超时总窗口不变）。
        /// </summary>
        private const int AutoStartPollIntervalMs = 500;

        /// <summary>
        /// 【开机自动启动】登录后自动等目标盘出现，再走既有的启动链路自动加速。
        ///
        /// 全程**不弹任何模态框**（登录桌面可能还没人看着）：等待超时、L2 预检需要人工拍板、启动失败等
        /// 一律**中止本次自动启动**，只在主界面日志写明原因并弹托盘气泡；绝不自动"清空 / 校验 / 无视风险"。
        /// 目标盘只按配置里的盘身份（型号|序列号）匹配，不依赖盘号（重启后盘号可能变）；
        /// 必须等 Windows iSCSI 发起程序把目标盘连上并枚举出来之后才开始，所以是"轮询等盘"而不是"开机前预启动"。
        /// </summary>
        private async Task AutoStartAccelerationAsync()
        {
            if (!_config.AutoStartEnabled) return;

            List<string> wanted = (_config.AutoStartDiskIdentities ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (wanted.Count == 0)
            {
                Log(Locale.T("main.log.autostart.noneSelected"));
                return;
            }

            if (IsAnyTargetRunning || HasTargetWork) return;   // 已经有加速 / 操作在跑：不重复拉起

            Log(Locale.T("main.log.autostart.waiting", wanted.Count, AutoStartWaitTimeoutMs / 1000));

            _autoStartWaiting = true;
            try
            {
                List<PhysicalDiskInfo>? found = null;
                List<string> missing = new(wanted);
                var watch = Stopwatch.StartNew();
                while (true)
                {
                    // 期间用户手动启动 / 正在操作（打开了选盘框、设置窗口等）⇒ 让位，不再自动启动
                    if (!_autoStartWaiting || IsAnyTargetRunning || HasTargetWork) return;

                    try
                    {
                        List<PhysicalDiskInfo> all = await Task.Run(() => PhysicalDiskHandle.Enumerate());
                        var byIdentity = new Dictionary<string, PhysicalDiskInfo>(StringComparer.Ordinal);
                        foreach (PhysicalDiskInfo info in all)
                        {
                            string id = PhysicalDiskHandle.DescribeIdentity(info);
                            if (!string.IsNullOrEmpty(id)) byIdentity[id] = info;
                        }

                        missing = wanted.Where(id => !byIdentity.ContainsKey(id)).ToList();
                        if (missing.Count == 0)
                        {
                            found = wanted.ConvertAll(id => byIdentity[id]);
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        LogService.DebugFile($"自动启动：枚举磁盘失败（继续等待）：{ex.Message}");
                        missing = new List<string>(wanted);
                    }

                    if (watch.ElapsedMilliseconds >= AutoStartWaitTimeoutMs)
                    {
                        Log(Locale.T("main.log.autostart.timeout",
                            AutoStartWaitTimeoutMs / 1000,
                            string.Join(Locale.T("disk.attrSeparator"), missing.ConvertAll(FormatIdentityForDisplay))));
                        AbortAutoStart();
                        return;
                    }

                    await Task.Delay(AutoStartPollIntervalMs);
                }

                if (found == null || !_autoStartWaiting || IsAnyTargetRunning || HasTargetWork) return;
                _autoStartWaiting = false;
                await AutoStartAccelerateAsync(found);
            }
            finally
            {
                _autoStartWaiting = false;
            }
        }

        /// <summary>
        /// 【开机自动启动】对已经出现的这批盘执行自动加速：无交互预检 → 复用 <see cref="StartAllAsync"/>
        /// （全成或全不成 + 克隆盘类失败整套重试一次）。失败 / 中止只写日志 + 托盘气泡，不弹模态框。
        /// </summary>
        private async Task AutoStartAccelerateAsync(List<PhysicalDiskInfo> picked)
        {
            // 无交互预检：与手动启动同一套判据，但任何需要人工拍板的分支都中止（见各方法 interactive 参数）
            if (!ValidateL2ConfigForStart(picked, interactive: false) ||
                !ValidateL2SpaceForStart(picked, interactive: false))
            {
                AbortAutoStart();
                return;
            }

            // 多盘时端口 = 配置端口 + 序号：确保最后一块盘的端口也不超过 65535
            if ((long)_config.ListenPort + picked.Count - 1 > 65535)
            {
                Log(Locale.T("main.log.autostart.portOverflow", picked.Count, _config.ListenPort,
                    65536 - picked.Count));
                AbortAutoStart();
                return;
            }

            // 记住这次的选择（与手动启动一致：只用于下次选盘框默认勾中）
            _state.LastAcceleratedDiskIdentities = new List<string>();
            foreach (PhysicalDiskInfo disk in picked)
            {
                _state.LastAcceleratedDiskIdentities.Add(PhysicalDiskHandle.DescribeIdentity(disk));
            }
            _state.PhysicalDiskIdentity = _state.LastAcceleratedDiskIdentities[0];
            StateService.Save(_state, out _);

            _targetOperationPending = true;
            _targetOperationStarting = true;
            RefreshStatus();

            try
            {
                var started = new List<Session>();
                var failures = new List<string>();
                StartFailKind kind = await StartAllAsync(picked, runL2Preflight: true, started, failures, interactive: false, requireOffline: true);

                if (kind == StartFailKind.CloneDisk)
                {
                    // 克隆盘类失败：与手动启动同样整套重试一次（不再重跑 L2 预检）
                    Log(Locale.T("main.log.cloneRetry"));
                    int failuresBeforeStop = failures.Count;
                    await StopStartedAsync(started, failures);
                    if (failures.Count > failuresBeforeStop)
                    {
                        Log(Locale.T("main.log.startAborted"));
                        Log(Locale.T("main.log.autostart.failed", string.Join(Environment.NewLine, failures)));
                        AbortAutoStart();
                        return;
                    }

                    await Task.Delay(CloneRetryDelayMs);
                    started.Clear();
                    failures.Clear();
                    kind = await StartAllAsync(picked, runL2Preflight: false, started, failures, interactive: false, requireOffline: true);
                }

                if (kind != StartFailKind.None)
                {
                    // 全成或全不成：把本次已起来的会话全部停掉（盘保持脱机，不自动联机）
                    await StopStartedAsync(started, failures);
                    Log(Locale.T("main.log.startAborted"));
                    if (failures.Count > 0)
                    {
                        Log(Locale.T("main.log.autostart.failed", string.Join(Environment.NewLine, failures)));
                    }
                    AbortAutoStart();
                    return;
                }

                _sessions.AddRange(started);
                Log(Locale.T("main.log.multiDiskSummary", picked.Count));
                ShowAutoStartBalloon(Locale.T("autostart.notice.startedTitle"),
                    Locale.T("autostart.notice.started", picked.Count), ToolTipIcon.Info);
            }
            finally
            {
                _targetOperationPending = false;
                _targetOperationStarting = false;
                RefreshStatus();
            }
        }

        /// <summary>
        /// 【开机自动启动】中止：只写主界面日志 + 托盘气泡（不弹模态框）。
        /// 具体原因应由调用方在调用本方法之前写进主界面日志。
        /// </summary>
        private void AbortAutoStart()
        {
            Log(Locale.T("main.log.autostart.aborted"));
            ShowAutoStartBalloon(Locale.T("autostart.notice.abortedTitle"),
                Locale.T("autostart.notice.abortedBody"), ToolTipIcon.Warning);
        }

        /// <summary>
        /// 自动启动的结果提示：托盘气泡。托盘图标在界面进程里常驻可见，这里只负责弹气泡。
        /// </summary>
        private void ShowAutoStartBalloon(string title, string body, ToolTipIcon icon)
        {
            if (_serviceHost) return;   // 无界面服务宿主：没有托盘/气泡
            try
            {
                _tray.BalloonTipTitle = title;
                _tray.BalloonTipText = body;
                _tray.BalloonTipIcon = icon;
                _tray.ShowBalloonTip(10000);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"自动启动气泡提示失败：{ex.Message}");
            }
        }

        /// <summary>把盘身份串（`型号|序列号`）翻成可读文字，用于等待超时日志</summary>
        private static string FormatIdentityForDisplay(string identity) => DiskText.Identity(identity);

        /// <summary>
        /// 「校验 L2」前的占用检查：校验同样会把源盘脱机（`PhysicalDiskHandle.OpenReadOnly`），
        /// 所以与启动用同一套检查，只是文案 / 按钮换成“校验”口径。
        /// 返回 false = 用户终止，调用方不打开校验窗口。
        /// </summary>
        private bool ConfirmOccupancyBeforeVerify(PhysicalDiskInfo disk)
        {
            if (!IsDiskOnlineNow(disk))
            {
                Log(Locale.T("main.log.occupySkipOffline", DiskText.Short(disk.DiskNumber)));
                return true;
            }

            OccupancyGateResult result = OccupancyQuery.RunForVerify(this, disk);
            if (result == OccupancyGateResult.Aborted)
            {
                Log(Locale.T("main.log.occupyVerifyAborted"));
                return false;
            }

            if (result == OccupancyGateResult.Continued)
                Log(Locale.T("main.log.occupyVerifyContinued"));

            return true;
        }

        /// <summary>现取磁盘的联机状态——选盘那一刻的快照可能已经过期。</summary>
        private static bool IsDiskOnlineNow(PhysicalDiskInfo disk)
        {
            try
            {
                return PhysicalDiskHandle.Probe(disk.DiskNumber).IsOnline;
            }
            catch
            {
                // 探测失败就沿用快照：真正的失败会在扫描或启动时如实报出
                return disk.IsOnline;
            }
        }

        /// <summary>本次启动尝试的失败类型：只有 <see cref="CloneDisk"/> 允许整套重试一次。</summary>
        private enum StartFailKind
        {
            None,
            CloneDisk,
            Other,
            /// <summary>用户在 L2 预检里主动中止：不算"启动失败"，不弹聚合弹窗（预检自己已经说明过）。</summary>
            Cancelled,
        }

        /// <summary>
        /// 会话的唯一创建点：**所有盘（包括第一块）与远程都走这里**。
        /// 每块盘拿一份配置副本、一个独立引擎，回调也在这里统一挂。
        /// </summary>
        private Session CreateSession(PhysicalDiskInfo? disk, int index)
        {
            DiskConfig config = BuildSessionConfig(disk, index);

            // 克隆卷的盘符偏好：上次记忆的盘符 > 源盘当前盘符（交互启动时源盘还联机，能看到它）
            string preferredCloneLetter = string.Empty;
            if (disk != null)
            {
                string identity = PhysicalDiskHandle.DescribeIdentity(disk);
                _state.CloneDriveLetters ??= new Dictionary<string, string>(StringComparer.Ordinal);
                if (_state.CloneDriveLetters.TryGetValue(identity, out string? saved) && !string.IsNullOrWhiteSpace(saved))
                {
                    preferredCloneLetter = saved;
                }
                else if (disk.DriveLetters.Count > 0)
                {
                    preferredCloneLetter = disk.DriveLetters[0];
                }
            }

            var engine = new TargetService(config, preferredCloneLetter);

            // 发起程序登录（iSCSI 连接成功）：引擎在工作线程上抛事件，这里直接交给 Log——
            // Log 自身会切回 UI 线程（InvokeRequired），且文案在 UI 侧现取（Locale.T），跟随当前语言。
            engine.OnInitiatorConnected += (initiator, endpoint) =>
                Log(Locale.T("main.log.iscsiConnected", initiator, endpoint));

            return new Session { Disk = disk, Config = config, Engine = engine };
        }

        /// <summary>
        /// 启动前的 L2 配置完整性检查（**只针对本次要加速的盘**）。
        ///
        /// 「L2 管理」允许先把一行存成空配置（选了盘、卷 / 上限留空），但这种条目**不能**被当成
        /// "这块盘不启用 L2"静默跳过——那等于用户以为配了 L2、实际没配。发现不完整就拒绝整批启动，
        /// 并告诉用户去「L2 管理」补全或删掉该行。
        ///
        /// 没有条目的盘 = 合法的不启用 L2；其它盘的空条目不影响本次启动。
        /// </summary>
        private bool ValidateL2ConfigForStart(IReadOnlyList<PhysicalDiskInfo> disks, bool interactive = true)
        {
            var incomplete = new List<string>();
            foreach (PhysicalDiskInfo disk in disks)
            {
                L2DiskConfig? entry = L2DiskConfig.Find(_config.L2Disks, PhysicalDiskHandle.DescribeIdentity(disk));
                if (entry == null || !entry.Enabled) continue;   // 停用的行本次不参与，不拦启动
                if (!string.IsNullOrWhiteSpace(entry.CacheVolume) && entry.MaxBytes > 0) continue;

                incomplete.Add(DiskText.Full(disk));
            }

            if (incomplete.Count == 0) return true;

            Log(Locale.T("main.log.l2IncompleteConfig"));
            if (!interactive)
            {
                Log(Locale.T("main.log.autostart.l2Incomplete", string.Join(Locale.T("disk.attrSeparator"), incomplete)));
                return false;
            }
            Dialogs.Notice(this, Locale.T("dialog.l2IncompleteConfig"),
                Locale.T("main.msg.l2IncompleteConfig", string.Join(Environment.NewLine, incomplete)));
            return false;
        }

        /// <summary>
        /// 启动前的**整批** L2 容量校验：同一缓存卷上**多块选中盘**的 L2 上限合计必须放得下。
        ///
        /// 逐盘预检（<see cref="ConfirmCapacityChange"/>）只把"自己"的已占空间加回预算，
        /// 两块盘同卷时各自都能通过、合起来却放不下。这里只处理"同卷 ≥ 2 块盘"的情况；
        /// 单盘（或每盘各占一卷）仍由逐盘检查负责，行为与文案都不变。
        /// 在任何盘动手之前完成，放不下就整批拒绝。
        /// </summary>
        private bool ValidateL2SpaceForStart(IReadOnlyList<PhysicalDiskInfo> disks, bool interactive = true)
        {
            try
            {
                return ValidateL2SpaceForStartCore(disks, interactive);
            }
            catch (Exception ex)
            {
                // 约定：不静默。预检本身出意外 ⇒ 报错并中止（此刻还没动任何盘）
                Log(Locale.T("main.log.l2PreflightFailed", ex.Message));
                if (interactive)
                {
                    Dialogs.Fail(this, Locale.T("dialog.fail.l2Preflight"), Locale.T("main.msg.l2PreflightFailed", ex.Message));
                }
                return false;
            }
        }

        private bool ValidateL2SpaceForStartCore(IReadOnlyList<PhysicalDiskInfo> disks, bool interactive)
        {
            var volumes = new Dictionary<string, VolumeBudget>(StringComparer.OrdinalIgnoreCase);
            foreach (PhysicalDiskInfo disk in disks)
            {
                // 顺带把"配置丢失但容器还在"的条目恢复出来，否则汇总会漏掉这块盘。
                if (!ResolveL2(disk, out string cacheDir, out long maxBytes, out int l2Sectors)) continue;

                string root = Path.GetPathRoot(cacheDir) ?? string.Empty;
                if (root.Length == 0) continue;

                if (!volumes.TryGetValue(root, out VolumeBudget? budget))
                {
                    budget = new VolumeBudget();
                    volumes.Add(root, budget);
                }

                budget.Disks++;
                BlockGeometry geometry = BlockGeometry.Clamped(disk.BytesPerSector, l2Sectors, disk.SizeBytes);
                budget.PlannedBytes += SsdCacheService.ConfiguredBytesFor(maxBytes, geometry);

                // 同一目录只加一次（正常不会发生，防配置异常时重复计算）
                if (budget.Directories.Add(cacheDir))
                {
                    budget.ReclaimBytes += SsdCacheService.DescribeL2Cache(cacheDir, _config).TotalBytes;
                }
            }

            var over = new List<string>();
            foreach (KeyValuePair<string, VolumeBudget> pair in volumes)
            {
                if (pair.Value.Disks < 2) continue;   // 单盘由逐盘检查负责

                long free;
                try
                {
                    free = new DriveInfo(pair.Key).AvailableFreeSpace;
                }
                catch (Exception ex)
                {
                    // 读不到卷信息不拦启动：与逐盘检查保持一致（记日志、按配置值继续）
                    LogService.DebugFile($"L2 容量合计预检：读取 {pair.Key} 可用空间失败，按配置值继续：{ex.Message}");
                    continue;
                }

                long limit = free + pair.Value.ReclaimBytes - SsdCacheService.KeepFreeBytes;
                if (pair.Value.PlannedBytes <= limit) continue;

                over.Add(Locale.T("main.msg.l2SpaceOvercommitItem", pair.Key,
                    ServiceConstants.FormatBytes(pair.Value.PlannedBytes),
                    ServiceConstants.FormatBytes(Math.Max(0, limit))));
            }

            if (over.Count == 0) return true;

            string detail = string.Join(Environment.NewLine, over);
            Log(Locale.T("main.log.l2SpaceOvercommit", detail));
            if (interactive)
            {
                Dialogs.Notice(this, Locale.T("dialog.l2OverCapacity"),
                    Locale.T("main.msg.l2SpaceOvercommit", detail));
            }
            return false;
        }

        /// <summary>启动前容量汇总的中间结果（按缓存卷）</summary>
        private sealed class VolumeBudget
        {
            public int Disks;
            public long PlannedBytes;
            public long ReclaimBytes;
            public readonly HashSet<string> Directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 依次启动这一批盘。**任何一块失败就停止后续并返回失败类型**（全成或全不成）。
        ///
        /// 已成功的会话记录在 <paramref name="started"/>，由调用方在失败时统一停止、成功时登记。
        /// 失败原因逐条记录在 <paramref name="failures"/>（已本地化），由调用方聚合成一次弹窗。
        /// </summary>
        private async Task<StartFailKind> StartAllAsync(
            IReadOnlyList<PhysicalDiskInfo> picked, bool runL2Preflight,
            List<Session> started, List<string> failures, bool interactive = true, bool requireOffline = false,
            bool skipL2Preflight = false, IReadOnlyList<bool>? preflightAllowOnlineLedger = null)
        {
            for (int index = 0; index < picked.Count; index++)
            {
                PhysicalDiskInfo disk = picked[index];
                Session? session = null;

                try
                {
                    // 【自动启动安全守卫】目标盘此刻若处于联机状态（脱机属性未保留 / 被手动联机 /
                    // 刚接入的新盘等），说明系统可能已经挂载过它、甚至有程序正在使用；
                    // 自动启动不替用户把它从脚下抽走，直接中止，交由用户手动「启动加速」处理。
                    // 这样彻底排除「系统按源盘写一份、FlyDisk 按克隆盘写一份」的双写/缓存错位风险。
                    // （requireOffline 只在开机自动启动链路为 true；界面明确点选的启动不走这道守卫。）
                    if (requireOffline)
                    {
                        bool onlineNow = PhysicalDiskHandle.Probe(disk.DiskNumber).IsOnline;
                        if (onlineNow)
                        {
                            Log(Locale.T("main.log.autostart.online", DiskText.Full(disk)));
                            return StartFailKind.Cancelled;
                        }
                    }

                    // 创建会话本身也可能失败（L2 初始化失败 / 配置异常）——放在 try 里，
                    // 按"不可恢复"整体终止，而不是让异常冒到 ThreadException。
                    session = CreateSession(disk, index);

                    // L2 预检只在第一轮做；重试时不再问用户（他刚才已经对 L2 拍过板）。
                    // 服务模式手动启动：界面进程已经交互式预检过（含容量缩放确认 / 校验 / 清空 / 无视风险），
                    // 这里直接取界面给出的“允许联机账本”结果，不再用无交互模式重判一遍（否则会误中止）。
                    bool allowOnlineLedger = false;
                    if (skipL2Preflight)
                    {
                        allowOnlineLedger = preflightAllowOnlineLedger != null
                            && index < preflightAllowOnlineLedger.Count
                            && preflightAllowOnlineLedger[index];
                    }
                    else if (runL2Preflight && !RunL2Preflight(session.Config, disk, out allowOnlineLedger, interactive))
                    {
                        Log(Locale.T("main.log.startCancelledAtL2", DiskText.Full(disk)));
                        return StartFailKind.Cancelled;
                    }

                    (bool ok, string failure) = await StartTargetCore(session.Engine, disk, allowOnlineLedger);
                    if (!ok)
                    {
                        failures.Add(Locale.T("main.log.startAttemptFailed", DiskText.Full(disk), failure));
                        return StartFailKind.Other;
                    }
                }
                catch (IscsiCloneCheckException ex)
                {
                    // 克隆盘类：可重试（见 StartTarget 里的"整套重试一次"）
                    failures.Add(Locale.T("main.log.startAttemptFailed", DiskText.Full(disk), ex.Message));
                    return StartFailKind.CloneDisk;
                }
                catch (Exception ex)
                {
                    // 其余异常（例如 L2 初始化失败）一律不可恢复
                    Log(Locale.T("main.log.startFailed", ex.Message));
                    failures.Add(Locale.T("main.log.startAttemptFailed", DiskText.Full(disk), ex.Message));
                    return StartFailKind.Other;
                }

                if (session == null) return StartFailKind.Other;

                Log(Locale.T("main.log.targetReady", session.Engine.ListenEndpoint, session.Config.TargetIqn));
                LogAutoMountResult(session.Engine, isPrimary: index == 0);

                started.Add(session);
            }

            return StartFailKind.None;
        }

        /// <summary>
        /// 启动前的 L2 预检（**唯一一处**判定并询问 L2 账本该怎么办的地方）。
        /// 返回 false = 用户中止（本次启动按失败处理，整体终止）。
        /// </summary>
        /// <param name="allowOnlineLedger">
        /// 用户在热插拔盘的提示里选了「无视风险启动」⇒ true（透传给引擎，见 BlockSourceInfo.AllowOnlineLedger）。
        /// 其余情况一律 false。
        /// </param>
        private bool RunL2Preflight(DiskConfig config, PhysicalDiskInfo disk, out bool allowOnlineLedger, bool interactive = true)
        {
            allowOnlineLedger = false;

            // 本次**不启用 L2**、但缓存目录里还留着**这块盘**的 L2 账本时，先问用户
            // （此刻还没脱机、系统状态一点没动；详细理由见 ConfirmL2LedgerUnused）。
            if (!ConfirmL2LedgerUnused(config, disk, interactive)) return false;

            // **联机状态必须取"此刻"的**：`disk` 是选盘那一刻的快照，「校验 L2」跑完会把源盘脱机，
            // 紧随其后的启动若还看旧快照就会继续判"联机"、逼用户再点一次。
            bool wasOnlineNow = PhysicalDiskHandle.Probe(disk.DiskNumber).IsOnline;
            return PrepareL2BeforeStart(config, BlockSourceInfo.FromDisk(disk, wasOnlineNow),
                disk.DiskNumber, localOnlineCheck: true, out allowOnlineLedger, disk, interactive);
        }

        /// <summary>
        /// 停止本次尝试里已成功起来的会话。**盘保持脱机、不自动联机**（用户可用菜单「重新联机硬盘」恢复）。
        /// 复用"带重试的停止"：刚建立的 iSCSI 会话可能一下摘不干净。
        /// 停不下来的会话把原因追加到 <paramref name="failures"/>（调用方会聚合弹窗，不能让用户以为已经全停了）。
        /// </summary>
        private async Task StopStartedAsync(IReadOnlyList<Session> started, List<string> failures)
        {
            foreach (Session session in started)
            {
                (bool ok, string error) = await StopEngineWithRetryAsync(session.Engine);
                if (ok) continue;

                // 这块盘已经在启动流程里被脱机，停止失败时它仍是脱机的
                string text = session.Disk != null
                    ? Locale.T("main.log.stopFailedWithDisk", DiskText.Full(session.Disk, forceOffline: true), error)
                    : Locale.T("main.log.stopFailed", error);
                Log(text);
                failures.Add(text);
            }
        }

        /// <summary>把失败原因聚合成**一次**弹窗（不再逐块弹）。</summary>
        private void ShowStartFailure(IReadOnlyList<string> failures)
        {
            string body = failures.Count == 0
                ? Locale.T("main.msg.startAllFailed")
                : Dialogs.Body(Locale.T("main.msg.startFailedSummary"),
                    string.Join(Environment.NewLine, failures),
                    Locale.T("main.msg.startFailedClose"));

            Dialogs.Fail(this, Locale.T("dialog.startFailed"), body);
        }

        /// <summary>
        /// 解析一块盘的 L2：找配置条目 →（配置丢失时）从已存在的新结构目录恢复条目 → 返回目录与上限。
        /// 返回 false = 这块盘不启用 L2。
        ///
        /// **旧布局（`&lt;卷根&gt;\FlyDisk.Cache\cache.dat|index.bin`）不再支持、不再迁移**：
        /// 程序启动时会提示用户删除（见 <see cref="L2Manage.PromptRemoveLegacyCaches"/>）。
        /// </summary>
        private bool ResolveL2(PhysicalDiskInfo disk, out string cacheDir, out long maxBytes, out int sectorsPerBlock)
        {
            cacheDir = string.Empty;
            maxBytes = L2DiskConfig.DefaultMaxBytes;
            sectorsPerBlock = 0;

            string identity = PhysicalDiskHandle.DescribeIdentity(disk);
            L2DiskConfig? entry = L2DiskConfig.Find(_config.L2Disks, identity);
            if (entry == null)
            {
                // 上次已按新结构建过缓存、但配置没保存下来：靠现有容器恢复条目。
                // （旧布局不再参与这里：新版启动时已经提示删除。）
                BlockSourceInfo info = BlockSourceInfo.FromDisk(disk, disk.IsOnline);
                long hash = SsdCacheService.ComputeIdentity(info);
                List<L2CacheInfo> owned = SsdCacheService.FindCacheDirectoriesForDisk(_config, info);
                L2CacheInfo? existing = owned.Count > 0 ? owned[0] : null;
                if (existing == null) return false;

                int storedBlock = existing.StoredBlockBytes > 0
                    ? existing.StoredBlockBytes : ServiceConstants.DefaultBlockSize;
                entry = new L2DiskConfig
                {
                    DiskIdentity = identity,
                    OwnerHash = hash,
                    CacheVolume = existing.DriveRoot.TrimEnd('\\'),
                    MaxBytes = existing.StoredSlots > 0
                        ? (long)existing.StoredSlots * storedBlock
                        : L2DiskConfig.DefaultMaxBytes,
                    // 容器头记的是块字节数：按源盘扇区折回"每块扇区数"，保持配置口径统一
                    SectorsPerBlock = disk.BytesPerSector > 0 ? Math.Max(1, storedBlock / disk.BytesPerSector) : 0,
                    BytesPerSector = disk.BytesPerSector,
                };
                _config.L2Disks.Add(entry);
                SaveConfigAndStateQuietly();
                Log(Locale.T("main.log.l2Recovered", DiskText.Full(disk), entry.CacheVolume));
            }

            if (!entry.Enabled) return false;   // 本次只用 L1（缓存文件保留，预检会询问账本如何处置）

            if (entry.OwnerHash == 0)
            {
                entry.OwnerHash = SsdCacheService.ComputeIdentity(BlockSourceInfo.FromDisk(disk, disk.IsOnline));
                SaveConfigAndStateQuietly();
            }

            // 扇区大小快照：只在首次得知时写入（之后不更新）
            if (entry.BytesPerSector <= 0 && disk.BytesPerSector > 0)
            {
                entry.BytesPerSector = disk.BytesPerSector;
                SaveConfigAndStateQuietly();
            }

            if (string.IsNullOrWhiteSpace(entry.CacheVolume)) return false;

            cacheDir = SsdCacheService.GetDiskCacheDirectory(entry.CacheVolume, entry.OwnerHash);
            maxBytes = entry.MaxBytes;
            sectorsPerBlock = entry.SectorsPerBlock;
            return true;
        }

        /// <summary>
        /// 静默保存：配置写 config.json，每盘派生快照写 state.json。
        /// 失败只落诊断日志（这些调用都发生在"顺手补全配置"的路径上，不打断用户的启动流程）。
        /// </summary>
        private void SaveConfigAndStateQuietly()
        {
            if (!ConfigService.Save(_config, out string configError))
                LogService.DebugFile($"保存配置失败（下次启动会重试）：{configError}");

            StateService.CaptureSnapshots(_config, _state);
            if (!StateService.Save(_state, out string stateError))
                LogService.DebugFile($"保存本机状态失败（下次启动会重试）：{stateError}");
        }

        /// <summary>
        /// 为第 <paramref name="index"/> 个会话派生**运行时配置副本**（`disk == null` 为远程会话）：
        /// index 0 保持配置原端口/IQN；index &gt; 0 端口 = 配置端口 + 序号、IQN = 配置 IQN + 后缀。
        /// 其余字段全部由 <see cref="DiskConfig.Clone"/> 原样复制，新增字段不会漏。
        /// </summary>
        private DiskConfig BuildSessionConfig(PhysicalDiskInfo? disk, int index)
        {
            bool secondary = index > 0;

            // 每块盘各自解析 L2；远程形态没有本地盘配置，沿用旧版单盘字段作兜底
            bool l2Enabled;
            string l2Path;
            long l2Max;
            int l2Sectors = 0;
            if (disk != null)
            {
                l2Enabled = ResolveL2(disk, out l2Path, out l2Max, out l2Sectors);
            }
            else
            {
                l2Enabled = _state.EnableSsdCache;
                l2Path = _state.SsdCachePath;
                l2Max = _state.SsdCacheMaxBytes;
            }

            DiskConfig config = _config.Clone();
            config.TargetIqn = secondary ? $"{_config.TargetIqn}-{index + 1}" : _config.TargetIqn;
            config.ListenPort = _config.ListenPort + index;
            config.EnableSsdCache = l2Enabled;
            config.SsdCachePath = l2Path;
            config.SsdCacheMaxBytes = l2Max;
            // 本地：按该盘 L2 条目 + 源盘扇区推导块几何；远程没有本地条目，留给引擎按最小块推导
            config.RuntimeGeometry = disk != null
                ? BlockGeometry.Clamped(disk.BytesPerSector, l2Sectors, disk.SizeBytes)
                : null;
            return config;
        }

        /// <summary>
        /// 【本地形态】本次**不启用 L2**、但缓存目录里还留着**这块盘**的 L2 账本时，先问用户：
        /// 继续加速会让那份账本失效——加速期间盘会被写透传改写，账本随即与盘不一致；
        /// 而它下次被启用时可能因为"盘是脱机打开的"而被**直接采信** ⇒ 返回陈旧块。
        ///
        /// **只对当前仍可信的账本提示**：已经失效 / 不可判定（`LastShutdownClean != true`）的账本
        /// 继续被 L1-only 使用也不会更糟，下次启用时本来就要校验或重建，不再弹窗打扰。
        ///
        /// **刻意放在 UI 层、启动之前**（而不是让引擎抛异常）：这只是"看一眼 L2 文件 + 比身份 + 问用户"，
        /// 引擎没有交互能力；放在这里还能保证用户中止时系统状态一点都没动。
        /// </summary>
        /// <returns>true = 可以继续启动；false = 用户选择中止（或 <paramref name="interactive"/> 为 false 时需要人工拍板）</returns>
        private bool ConfirmL2LedgerUnused(DiskConfig config, PhysicalDiskInfo target, bool interactive = true)
        {
            if (config.EnableSsdCache) return true;   // 本次用 L2，账本归引擎自己管

            List<L2CacheInfo> owned = new();
            try
            {
                owned = SsdCacheService.FindCacheDirectoriesForDisk(
                    _config, BlockSourceInfo.FromDisk(target, target.IsOnline));
            }
            catch (Exception ex)
            {
                // 看一眼失败不能当作「没有 L2」：若实际存在干净账本而这里放行，
                // 本次仅 L1 写透传会改写源盘，下次启用 L2 可能误采信旧账本 —— 必须 fail-closed。
                LogService.DebugFile($"仅 L1 账本检查失败，中止启动：{ex.Message}");
                if (interactive)
                {
                    Dialogs.Fail(this, Locale.T("dialog.fail.l2Preflight"),
                        Locale.T("main.msg.l2PreflightFailed", ex.Message));
                }
                return false;
            }

            if (owned.Count == 0) return true;

            // 只对**当前仍可信**（索引里的戳 == 容器头里的戳）的账本提示。
            // 已经失效 / 不可判定的账本继续被 L1-only 使用也不会更糟——下次启用时本来就要校验或重建，
            // 再弹一次"它会失效"只会打扰用户。
            List<L2CacheInfo> trusted = owned.Where(c => c.LastShutdownClean == true).ToList();
            if (trusted.Count == 0)
            {
                LogService.DebugFile($"磁盘 {target.DiskNumber} 的 L2 账本已失效或不可判定，跳过“仅 L1”提示");
                return true;
            }

            // 无交互模式（自动启动）：需要用户拍板"继续并让账本失效 / 中止"⇒ 不替他选，中止
            if (!interactive)
            {
                Log(Locale.T("main.log.autostart.needManualL2", DiskText.Full(target)));
                return false;
            }

            int unusedChoice = Dialogs.Choose(this, Locale.T("dialog.l2UnusedLedger"),
                Locale.T("main.msg.l2UnusedLedger", DiskText.Full(target)),
                Locale.T("l2.choose.continue"), Locale.T("l2.choose.abort"));

            if (unusedChoice != 0)
            {
                Log(Locale.T("main.log.l2UnusedLedgerKept"));
                return false;
            }

            // 让账本失效：只改容器头的身份戳，索引原样不动 ⇒ 下次启用 L2 时判"需要校验"。
            // 同一块盘理论上只有一份新结构目录；逐份处理以防历史残留。
            foreach (L2CacheInfo cache in trusted)
            {
                if (!SsdCacheService.InvalidateLedgerAt(cache.Directory))
                {
                    LogService.DebugFile($"仅 L1 启动：无法让 L2 账本失效（{cache.Directory}），中止启动");
                    Dialogs.Fail(this, Locale.T("dialog.fail.l2Preflight"),
                        Locale.T("main.msg.l2InvalidateFailed", cache.Directory));
                    return false;
                }
            }
            Log(Locale.T("main.log.l2UnusedLedgerInvalidated"));
            return true;
        }

        /// <summary>
        /// 【L2 启动前预检】**唯一一处**判定并询问"要不要清掉 / 要不要校验 / 要不要缩放 L2 账本"的地方。
        ///
        /// 为什么全部集中在这里（见 AGENTS.md §2.3 的职责边界）：**引擎只负责加速**，任何"要用户先拍板"
        /// 的事都由 UI 在**脱机之前**问完——用户中止或这里报错时，系统状态一点没动。引擎那边因此不再返回
        /// 任何"要你去问"的结果；它在装载期遇到不自洽会**直接报错终止**（不再静默重建）。
        ///
        /// 顺序：① 账本格式 / 完整性 → ② 账本状态（脏 / 失效）→ ③ 块大小 → ④ 可信度 → ⑤ 容量变了吗 / 被夹取了吗。
        /// 每一步选"清空"都 = **删掉账本文件**（引擎随后会新建一份空的）。
        ///
        /// 第 ④ 步的口径（2026-11-21，**源盘写入计数**，详见 docs/L2可信判据改造_SMART写入计数与账本v4.md）：
        /// ① 盘启动时联机 ⇒ 不读计数，直接不可信（联机必然被系统挂载 / 修改）；
        /// ② 脱机时读源盘 SMART 累计写入计数（0xF1）：可读、已证明可靠、与账本基线相等 ⇒ **直接放行**（所有设备类型）；
        ///    变了 ⇒ 不可信；
        /// ③ 读不到 / 未证明可靠 / 没基线 ⇒ 回退原判据：内建盘放行；可移动 / 热插拔盘不可信。
        /// 不可信提示统一为「校验 / 清空 / 中止」；隐藏开关 `AllowRiskBypass` 打开时额外给「无视风险启动」。
        /// </summary>
        /// <param name="source">目标块源（本地 = 本机这块盘；远程 = 对端那块盘）——设备身份探测要用</param>
        /// <param name="diskNumber">本地形态的物理盘号（远程传 -1，只用于文案）</param>
        /// <param name="localOnlineCheck">
        /// 是否要判"盘原本是否联机"：**只有本地形态需要**——远程盘的联机状态是对方的事，
        /// 而且远程**不支持逐块校验**（见下）。
        /// </param>
        /// <param name="allowOnlineLedger">
        /// 只有当用户不可信提示里选了「无视风险启动」时才为 true（交给引擎放行联机账本）。
        /// </param>
        /// <returns>true = 可以继续启动；false = 用户中止或预检失败</returns>
        private bool PrepareL2BeforeStart(DiskConfig config, BlockSourceInfo source, int diskNumber,
            bool localOnlineCheck, out bool allowOnlineLedger, PhysicalDiskInfo? disk = null, bool interactive = true)
        {
            allowOnlineLedger = false;
            try
            {
                // 所有"清空"类提示都要**精确到盘**，并统一走 DiskText（远程没有本地盘时退回缓存目录）
                string diskText = disk != null
                    ? DiskText.Full(disk)
                    : diskNumber >= 0 ? DiskText.Short(diskNumber) : config.SsdCachePath;
                // 远程形态没有会话副本可携带几何：clone 一份并补上最小块，避免污染全局配置
                // （全局配置随后还会被「L2 校验」等流程 clone，若带上别的盘的几何会推导出错误的块大小）。
                if (config.RuntimeGeometry == null)
                {
                    config = config.Clone();
                    config.RuntimeGeometry = BlockGeometry.Minimal(source.BytesPerSector, source.SizeBytes);
                }

                if (!config.EnableSsdCache || string.IsNullOrWhiteSpace(config.SsdCachePath)) return true;

                // ⓪ 容量超限检查必须放在最前面：无账本 / 清空重建分支同样要拦住超限配置
                //    （旧版只在末尾 ConfirmCapacityChange 检查，无账本分支提前返回会漏掉）。
                if (config.RuntimeGeometry is { } earlyGeometry)
                {
                    int configuredSlots = SsdCacheService.ConfiguredSlotCountFor(config);
                    int effectiveSlots = SsdCacheService.ComputeSlotCountFor(config);
                    if (configuredSlots > 0 && effectiveSlots > 0 && effectiveSlots < configuredSlots)
                    {
                        string configuredText = CapacityText(configuredSlots, earlyGeometry);
                        string effectiveText = CapacityText(effectiveSlots, earlyGeometry);
                        string reserveText = ServiceConstants.FormatBytes(SsdCacheService.KeepFreeBytes);
                        Log(Locale.T("main.log.l2OverCapacity", configuredText, effectiveText));
                        if (!interactive)
                        {
                            Log(Locale.T("main.log.autostart.needManualL2", diskText));
                            return false;
                        }
                        Dialogs.Notice(this, Locale.T("dialog.l2OverCapacity"),
                            Locale.T("main.msg.l2OverCapacity", configuredText, effectiveText, reserveText));
                        return false;
                    }
                }

                // ① 账本状态（不读内容、只读头部）：没有账本 ⇒ 引擎会新建一份空的
                if (!SsdCacheService.TryReadLedgerStatus(config, out L2LedgerProbe probe)) return true;

                if (probe.Status == L2LedgerStatus.NoLedger) return true;

                if (probe.Status == L2LedgerStatus.Incompatible)
                {
                    return HandleUnsuitableLedger(config, diskText, "main.msg.l2LedgerIncompatible", interactive);
                }

                if (probe.Status == L2LedgerStatus.Corrupt)
                {
                    return HandleUnsuitableLedger(config, diskText, "main.msg.l2LedgerCorrupt", interactive);
                }

                // 容器不属于这块盘（目录被复用 / 换了盘）⇒ 同样只能清空
                long expectedIdentity = SsdCacheService.ComputeIdentity(source);
                if (probe.OwnerIdentity != expectedIdentity)
                {
                    LogService.DebugFile(
                        $"L2 预检：缓存目录归属 0x{probe.OwnerIdentity:X16} 与当前盘 0x{expectedIdentity:X16} 不符");
                    return HandleUnsuitableLedger(config, diskText, "main.msg.l2LedgerCorrupt", interactive);
                }

                // ①′ **块大小必须与容器一致**：不一致时连校验都跑不了，只能清空重建或中止。
                if (!HandleBlockSizeMismatch(config, diskText, interactive)) return false;

                // ② 判定可信度（详见 docs/L2可信判据改造_SMART写入计数与账本v4.md）
                bool bypassAllowed = localOnlineCheck && _config.AllowRiskBypass;
                bool bypassEligible = false;
                string untrusted;

                if (probe.Status == L2LedgerStatus.Stale)
                {
                    untrusted = Locale.T("engine.start.l2LedgerStale");
                    bypassAllowed = false;
                }
                else if (probe.Status == L2LedgerStatus.Dirty)
                {
                    untrusted = Locale.T("engine.l2.stampMismatch");
                    bypassAllowed = false;
                }
                else if (!localOnlineCheck)
                {
                    // 远程形态：读不到对端盘的计数，Clean 就放行（与旧行为一致）
                    untrusted = string.Empty;
                }
                else if (source.WasOnline)
                {
                    // 联机 = 系统必然挂载 / 写过它，不读计数，直接判不可信
                    untrusted = Locale.T("engine.start.l2OnlineNeedsVerify", diskNumber);
                    bypassEligible = true;
                }
                else
                {
                    untrusted = JudgeBySourceWriteCounters(probe, diskNumber, out bool evidenceUsable);
                    if (untrusted.Length == 0)
                    {
                        Log(Locale.T("main.log.l2WriteCountersUnchanged", diskText));
                    }
                    else if (!evidenceUsable && !source.IsRemovableDevice && !source.IsHotPlugDisk)
                    {
                        // 内建盘 + 读不到计数：**回退原判据**（脱机 + 戳一致 ⇒ 放行）
                        Log(Locale.T("main.log.l2CountersUnavailableInternal", diskText));
                        LogService.DebugFile($"L2 预检：磁盘 {diskNumber} 计数不可用，内建盘回退原判据（放行）");
                        untrusted = string.Empty;
                    }
                    else
                    {
                        bypassEligible = true;
                    }
                }

                if (untrusted.Length > 0)
                {
                    // 无交互模式（自动启动）：任何"不可信"都要用户拍板（校验 / 清空 / 无视风险 / 中止），
                    // 绝不替用户自动选任何一项，也不自动绕过 —— 直接中止。
                    if (!interactive)
                    {
                        Log(Locale.T("main.log.autostart.l2Untrusted", diskText, untrusted));
                        return false;
                    }

                    if (!localOnlineCheck)
                    {
                        // 远程形态**不支持逐块校验**（要把整个缓存大小的数据从对端传回来），只能清空重建
                        int remoteChoice = Dialogs.Choose(this, Locale.T("dialog.l2NeedsHandle"),
                            Locale.T("main.msg.l2NeedsVerifyRemote", untrusted),
                            Locale.T("l2.choose.clearAndStart"), Locale.T("l2.choose.abort"));
                        if (remoteChoice != 0)
                        {
                            Log(Locale.T("main.log.remoteL2MustClear"));
                            return false;
                        }

                        Log(Locale.T("main.log.l2Cleared", Locale.T("main.reason.userClearRemoteL2", untrusted)));
                        return ClearLedgerForStart(config);
                    }

                    int choice;
                    if (bypassAllowed)
                    {
                        // 隐藏开关打开时才有第四项：无视风险启动 / 校验 / 清空 / 中止
                        choice = Dialogs.Choose(this, Locale.T("dialog.l2NeedsVerify"),
                            Locale.T("main.msg.l2NeedsVerifyUnifiedBypass", untrusted),
                            Locale.T("l2.choose.startAnyway"), Locale.T("l2.choose.verify"),
                            Locale.T("l2.choose.clear"), Locale.T("l2.choose.abort"));

                        if (choice == 0)
                        {
                            allowOnlineLedger = true;
                            Log(Locale.T("main.log.l2BypassRisk", diskNumber));
                            return ConfirmCapacityChange(config, diskText, interactive);
                        }
                        if (choice == 3)
                        {
                            Log(Locale.T("main.log.abortedL2Verify"));
                            return false;
                        }
                        if (choice == 2)
                        {
                            Log(Locale.T("main.log.l2Cleared", Locale.T("main.reason.userDeclinedVerify", untrusted)));
                            return ClearLedgerForStart(config);
                        }
                        // choice == 1 ⇒ 落到下面的校验
                    }
                    else
                    {
                        string body = Locale.T("main.msg.l2NeedsVerifyUnified", untrusted);
                        if (bypassEligible)
                        {
                            // 隐藏开关未打开：告诉用户"可以看帮助文档打开跳过选项"，但不直接给出配置细节
                            body += "\r\n\r\n" + Locale.T("main.msg.l2BypassHint");
                        }

                        choice = Dialogs.Choose(this, Locale.T("dialog.l2NeedsVerify"), body,
                            Locale.T("l2.choose.verify"), Locale.T("l2.choose.clear"), Locale.T("l2.choose.abort"));

                        if (choice == 2)
                        {
                            // 关闭 / Esc 也落在这里：什么都不动，不启动
                            Log(Locale.T("main.log.abortedL2Verify"));
                            return false;
                        }

                        if (choice == 1)
                        {
                            Log(Locale.T("main.log.l2Cleared", Locale.T("main.reason.userDeclinedVerify", untrusted)));
                            return ClearLedgerForStart(config);
                        }
                    }

                    // 校验窗口是模态的：它自己脱机 + 独占源盘、并抢 cache.lock（此刻引擎还没打开盘），跑完保持脱机
                    bool consistent;
                    using (var dialog = new L2VerifyForm(config, diskNumber))
                    {
                        dialog.ShowDialog(this);
                        consistent = dialog.LedgerIsConsistent;
                    }

                    if (!consistent)
                    {
                        // 校验没跑干净（取消 / 中止 / 有没修完的不一致）⇒ **中止启动，不做任何补救动作**
                        Log(Locale.T("main.log.abortedL2Verify"));
                        return false;
                    }

                    Log(Locale.T("main.log.l2VerifyPassed"));
                }

                // ③ 容量变了吗 / 超过缓存盘可用空间了吗
                return ConfirmCapacityChange(config, diskText, interactive);
            }
            catch (Exception ex)
            {
                // 约定：不静默。预检本身出意外 ⇒ **报错中止**（并告诉用户从哪手动清掉）
                Log(Locale.T("main.log.l2PreflightFailed", ex.Message));
                if (interactive)
                {
                    Dialogs.Fail(this, Locale.T("dialog.fail.l2Preflight"), Locale.T("main.msg.l2PreflightFailed", ex.Message));
                }
                return false;
            }
        }

        /// <summary>
        /// 启动前预检的"源盘写入计数"判据：
        /// 返回空串 = 计数没变（账本可信）；返回非空 = 原因文案。
        /// <paramref name="evidenceUsable"/> = 这份证据是否可用于判定（读不到 / 未证明活性 / 没基线时为 false，
        /// 由调用方决定是否回退到内建盘的老判据）。
        /// </summary>
        private string JudgeBySourceWriteCounters(L2LedgerProbe probe, int diskNumber, out bool evidenceUsable)
        {
            evidenceUsable = false;

            if (!PhysicalDiskHandle.TryReadSmartCounters(diskNumber, out SmartCounterSnapshot current) ||
                !current.Valid)
            {
                LogService.DebugFile($"L2 预检：磁盘 {diskNumber} 读不到 SMART 写入计数");
                return Locale.T("engine.start.l2SourceWritesUnknown", diskNumber);
            }

            L2SourceState stored = probe.Source;
            LogService.DebugFile(
                $"L2 预检：磁盘 {diskNumber} SMART 写入 {current.Written}，账本基线 {unchecked((ulong)stored.LbaWritten)}" +
                $"（有效 {stored.Valid} / 活性 {stored.Live} / 有基线 {stored.HasBaseline}）");

            if (!stored.Valid || !stored.HasBaseline || !stored.Live)
            {
                LogService.DebugFile(
                    $"L2 预检：磁盘 {diskNumber} 计数不可用" +
                    $"（Valid={stored.Valid} / 活性={stored.Live} / 有基线={stored.HasBaseline}）");
                return Locale.T("engine.start.l2SourceWritesUnknown", diskNumber);
            }

            evidenceUsable = true;
            if (unchecked((long)current.Written) == stored.LbaWritten) return string.Empty;

            LogService.DebugFile(
                $"L2 预检：磁盘 {diskNumber} 计数变化 {unchecked((ulong)stored.LbaWritten)} -> {current.Written}");
            return Locale.T("engine.start.l2SourceWritesChanged",
                diskNumber, unchecked((ulong)stored.LbaWritten), current.Written);
        }

        /// <summary>账本格式不兼容 / 损坏：只能「清空重建 / 中止」。</summary>
        private bool HandleUnsuitableLedger(DiskConfig config, string diskText, string reasonKey, bool interactive = true)
        {
            if (!interactive)
            {
                Log(Locale.T("main.log.autostart.needManualL2", diskText));
                return false;
            }

            int choice = Dialogs.Choose(this, Locale.T("dialog.l2NeedsHandle"),
                Locale.T(reasonKey, diskText),
                Locale.T("l2.choose.clearAndStart"), Locale.T("l2.choose.abort"));
            if (choice != 0)
            {
                Log(Locale.T("main.log.abortedL2Verify"));
                return false;
            }

            Log(Locale.T("main.log.l2Cleared", Locale.T(reasonKey, diskText)));
            return ClearLedgerForStart(config);
        }

        /// <summary>
        /// 预检里用户选了"清空"：**直接删掉账本文件**（容器 + 索引）。
        ///
        /// 引擎随后会因为"没有账本"而新建一份空的——那是它的正常路径，所以**不需要任何"允许清空"的授权参数**
        /// （这正是引擎去掉 <c>allowL2Reset</c> 之后的样子）。删除动作与「L2 管理」共用一份实现，
        /// 因此同样带着"单实例锁"这道闸。
        /// </summary>
        /// <returns>true = 删掉了、可以继续；false = 删失败（已提示用户）</returns>
        private bool ClearLedgerForStart(DiskConfig config)
        {
            L2CacheInfo cache = SsdCacheService.DescribeL2Cache(config.SsdCachePath, config);
            if (L2Manage.TryClear(cache, out string error)) return true;

            Dialogs.Fail(this, Locale.T("dialog.l2Mismatch"), error);
            return false;
        }

        /// <summary>
        /// 块大小与盘上容器不一致时（手改 config.json / 搬过目录 / 回滚旧版本）询问「清空重建 / 中止」。
        /// 返回 true = 可以继续（没有容器 / 没有冲突 / 用户选择清空并已删掉）；false = 用户中止。
        /// </summary>
        private bool HandleBlockSizeMismatch(DiskConfig config, string diskText, bool interactive = true)
        {
            if (!config.EnableSsdCache || string.IsNullOrWhiteSpace(config.SsdCachePath)) return true;
            if (config.RuntimeGeometry is not { } geometry) return true;
            if (!SsdCacheService.TryPeekContainerSlotCount(config, out _, out int storedBlockBytes)) return true;
            if (storedBlockBytes <= 0 || storedBlockBytes == geometry.BlockSize) return true;

            if (!interactive)
            {
                Log(Locale.T("main.log.autostart.needManualL2", diskText));
                return false;
            }

            int choice = Dialogs.Choose(this, Locale.T("dialog.l2BlockMismatch"),
                Locale.T("main.msg.l2BlockMismatch", diskText, storedBlockBytes, geometry.BlockSize),
                Locale.T("l2.choose.clearAndStart"), Locale.T("l2.choose.abort"));
            if (choice != 0)
            {
                Log(Locale.T("main.log.abortedL2Verify"));
                return false;
            }

            Log(Locale.T("main.log.l2Cleared", Locale.T("main.reason.mismatchUserReset")));
            return ClearLedgerForStart(config);
        }

        /// <summary>
        /// 【容量检查 + 缩放确认】启动前预检的第三步。
        /// ① **容量超过缓存盘可用空间** ⇒ **阻止启动**（不再静默夹取），提示该卷最多还能用多少；
        /// ② **容量与上次不同**（用户改过上限）⇒ 说明将放大 / 缩小并保留缓存，由用户确认。
        /// </summary>
        /// <returns>true = 可以继续启动；false = 用户选择中止 / 容量超限</returns>
        private bool ConfirmCapacityChange(DiskConfig config, string diskText, bool interactive = true)
        {
            if (!config.EnableSsdCache) return true;                    // 本次不用 L2：没有容量可谈
            if (config.RuntimeGeometry is not { } geometry) return true; // 远程 / 未解析：不做本地容量预检

            // ①′ 块大小不符（预检前段已问过；这里兜底，避免绕过预检的调用路径）
            if (!HandleBlockSizeMismatch(config, diskText, interactive)) return false;

            int configuredSlots = SsdCacheService.ConfiguredSlotCountFor(config);   // 标称（不夹取）
            int effectiveSlots = SsdCacheService.ComputeSlotCountFor(config);       // 实际（可用空间上限）
            if (configuredSlots <= 0 || effectiveSlots <= 0) return true;

            string configuredText = CapacityText(configuredSlots, geometry);
            string effectiveText = CapacityText(effectiveSlots, geometry);
            string reserveText = ServiceConstants.FormatBytes(SsdCacheService.KeepFreeBytes);

            // ① 超限：**阻止启动**，让用户去「L2 管理」把上限调小——不再替用户静默夹取。
            //    必须放在"有没有账本"之前：新建缓存时同样要拦住超限配置。
            if (effectiveSlots < configuredSlots)
            {
                Log(Locale.T("main.log.l2OverCapacity", configuredText, effectiveText));
                if (!interactive)
                {
                    Log(Locale.T("main.log.autostart.needManualL2", diskText));
                    return false;
                }
                Dialogs.Notice(this, Locale.T("dialog.l2OverCapacity"),
                    Locale.T("main.msg.l2OverCapacity", configuredText, effectiveText, reserveText));
                return false;
            }

            if (!SsdCacheService.LedgerExists(config)) return true;      // 没有可保留的账本：重建即可
            if (!SsdCacheService.TryPeekContainerSlotCount(config, out int oldSlots, out _)) return true;

            // ② 容量变化：保留缓存、按新容量缩放（与之前一致）
            if (effectiveSlots == oldSlots) return true;

            string oldText = CapacityText(oldSlots, geometry);
            string messageKey = effectiveSlots < oldSlots ? "main.msg.l2ResizeShrink" : "main.msg.l2ResizeGrow";

            // 无交互模式（自动启动）：容量缩放要用户拍板 ⇒ 不替他确认，中止
            if (!interactive)
            {
                Log(Locale.T("main.log.autostart.needManualL2", diskText));
                return false;
            }

            int resizeChoice = Dialogs.Choose(this, Locale.T("dialog.l2Resize"),
                Locale.T(messageKey, configuredText, oldText, effectiveText, reserveText),
                Locale.T("l2.choose.zoom"), Locale.T("l2.choose.abort"));

            if (resizeChoice != 0)
            {
                Log(Locale.T("main.log.cancelledL2Resize"));
                return false;
            }

            Log(Locale.T("main.log.l2ResizeConfirmed", oldText, effectiveText));
            return true;
        }

        /// <summary>槽数 → 容量文本（附槽数）；容量按该会话的实际块大小折算</summary>
        private static string CapacityText(int slots, BlockGeometry geometry)
            => $"{ServiceConstants.FormatBytes((long)slots * geometry.BlockSize)}（{slots:N0} 槽）";

        /// <summary>
        /// 启动（本地形态）。**L2 账本的一切已经在 <see cref="PrepareL2BeforeStart"/> 里问完了**，
        /// 所以这里只剩"起引擎 + 处理返回值"——引擎不再返回任何"要你去问用户"的结果（见 AGENTS.md §2.3）。
        ///
        /// **不弹窗**：失败原因交给批量编排聚合（见 <see cref="StartAllAsync"/>）；
        /// 真异常（例如 L2 初始化失败、克隆盘检查不通过）直接上抛，由编排层按类型分流。
        /// </summary>
        private async Task<(bool ok, string failure)> StartTargetCore(
            TargetService engine, PhysicalDiskInfo target, bool allowOnlineLedger)
        {
            EngineResult result = await Task.Run(() => engine.Start(target, allowOnlineLedger));
            if (result.Ok)
            {
                RememberCloneDriveLetter(engine, target);
                return (true, string.Empty);
            }

            // Rejected：预期内的拒绝（选错盘 / 参数不对）
            Log(Locale.T("main.log.startFailed", result.Message));
            return (false, result.Message);
        }

        /// <summary>记下这次克隆卷实际拿到的盘符（下次启动若 Windows 未还原盘符，优先按它分配）</summary>
        private void RememberCloneDriveLetter(TargetService engine, PhysicalDiskInfo target)
        {
            string letter = engine.CloneDriveLetter;
            if (string.IsNullOrWhiteSpace(letter)) return;
            try
            {
                string identity = PhysicalDiskHandle.DescribeIdentity(target);
                _state.CloneDriveLetters ??= new Dictionary<string, string>(StringComparer.Ordinal);
                if (_state.CloneDriveLetters.TryGetValue(identity, out string? old) &&
                    string.Equals(old, letter, StringComparison.OrdinalIgnoreCase)) return;
                _state.CloneDriveLetters[identity] = letter;
                StateService.Save(_state, out _);
                LogService.DebugFile($"克隆盘盘符：已记住「{identity}」的克隆卷盘符 {letter}。");
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"克隆盘盘符：记录盘符失败（忽略）：{ex.Message}");
            }
        }

        /// <summary>整套重试前等多久（毫秒）：既让刚建立的 iSCSI 会话稳定下来，也让系统把设备栈收拾干净</summary>
        private const int CloneRetryDelayMs = 1000;

        /// <summary>停止加速最多试几次（每次之间等 <see cref="CloneRetryDelayMs"/>）</summary>
        private const int CloneRetryStopAttempts = 3;

        /// <summary>
        /// 停止加速（带重试）：**最多试 <see cref="CloneRetryStopAttempts"/> 次**，每次之间等 1 秒。
        ///
        /// 为什么要试多次：刚建立起来的 iSCSI 会话**没法立刻登出**（实测第一次 Stop 会被"还有 iSCSI 连接挂着"
        /// 拒掉）。<c>Disconnect</c> 本身是幂等的（登出没成功就留着会话，下次调用再试），所以这里只要按节拍
        /// 把"再试一次"做够次数，登出通常在下一次就成功了。
        /// </summary>
        /// <returns>停下来了返回 (true, 空串)；否则 (false, 最后一次错误)</returns>
        private async Task<(bool ok, string error)> StopEngineWithRetryAsync(TargetService engine)
        {
            string error = string.Empty;
            for (int attempt = 1; attempt <= CloneRetryStopAttempts; attempt++)
            {
                EngineResult stopped = await Task.Run(engine.Stop);
                if (stopped.Ok) return (true, string.Empty);

                error = stopped.Message;   // 被拒（例如会话还没登出去）⇒ 等一拍再来
                LogService.DebugFile($"停止加速第 {attempt}/{CloneRetryStopAttempts} 次失败：{error}");
                if (attempt < CloneRetryStopAttempts) await Task.Delay(CloneRetryDelayMs);
            }
            return (false, error);
        }

        private async void StopTarget()
        {
            _targetOperationPending = true;
            _targetOperationStarting = false;
            RefreshStatus();

            try
            {
                bool remoteSession = _peer != null;
                RemotePeer? peer = _peer;

                // 逐个停止会话（本地多盘时每块盘一个引擎；远程单会话）。
                // "还有 iSCSI 连接就拒绝停止"的守卫仍在各引擎内部（按自己的端口判连接）。
                int stoppedCount = 0;
                bool anyLeftOffline = false;

                foreach (Session session in _sessions.ToArray())
                {
                    if (!session.Engine.IsRunning) continue;

                    try
                    {
                        EngineResult stopped = await Task.Run(session.Engine.Stop);
                        if (!stopped.Ok)
                        {
                            // **每块失败盘各问一次**：能正常停的就正常停，用户还需要知道是哪块盘出了问题
                            string failure = DescribeStopFailure(stopped);
                            Log(session.Disk != null && !remoteSession
                                ? Locale.T("main.log.stopFailedWithDisk", DiskText.Full(session.Disk, forceOffline: true), failure)
                                : Locale.T("main.log.stopFailed", failure));
                            bool forced = await HandleStopFailureAsync(session, stopped, remoteSession);
                            if (forced)
                            {
                                stoppedCount++;
                                if (session.Disk != null && !remoteSession) anyLeftOffline = true;
                            }
                            continue;
                        }

                        stoppedCount++;
                        if (session.Disk != null && !remoteSession)
                        {
                            Log(Locale.T("main.log.stopLedger", DiskText.Full(session.Disk, forceOffline: true),
                                LedgerText(session.Engine.LastLedgerCommit)));
                        }
                        else
                        {
                            Log(Locale.T("main.log.stopRemote", LedgerText(session.Engine.LastLedgerCommit)));
                        }
                        _sessions.Remove(session);
                        if (session.Disk != null && !remoteSession)
                        {
                            if (session.Config.EnableSsdCache)
                            {
                                // 用了 L2：盘必须保持脱机，跨重启的账本才敢采信
                                anyLeftOffline = true;
                                Log(Locale.T("main.log.stoppedDiskOffline", DiskText.Short(session.Disk.DiskNumber)));
                            }
                            else
                            {
                                // 没用 L2：没有"保持脱机"的必要，停止成功就还给系统。
                                // 只试一次（停止路径的重试只留给 iSCSI 登出）；失败只落主界面日志。
                                int diskNumber = session.Disk.DiskNumber;
                                string onlineError = string.Empty;
                                bool online = await Task.Run(() =>
                                    session.Engine.TryReonlineDisk(diskNumber, out onlineError));
                                if (online)
                                {
                                    Log(Locale.T("main.log.stoppedDiskAutoOnline", DiskText.Short(diskNumber)));
                                }
                                else
                                {
                                    anyLeftOffline = true;
                                    Log(Locale.T("main.log.stoppedDiskAutoOnlineFailed", DiskText.Short(diskNumber), onlineError));
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // 单个会话的意外异常不能中断其余盘的停止（M-23）
                        string text = session.Disk != null && !remoteSession
                            ? Locale.T("main.log.stopFailedWithDisk", DiskText.Full(session.Disk, forceOffline: true), ex.Message)
                            : Locale.T("main.log.stopFailed", ex.Message);
                        Log(text);
                        LogService.DebugFile($"停止加速：会话异常（继续停止其余盘）：{ex}");
                    }
                }

                // 「把盘还给系统」这句只在**本地**形态有意义：远程形态下那块盘在对方机器上，
                // 脱机与否由对方管理，在本机提示"去联机"会误导用户。
                if (stoppedCount > 0 && !remoteSession && anyLeftOffline) Log(Locale.T("main.log.releaseDiskHint"));

                if (remoteSession && peer != null)
                {
                    // **必须通知对端"我不再用这块盘了"**：它会关掉盘句柄（盘保持脱机）。
                    // 不发的话对端会一直以为你还在用，那块盘就一直被它独占着。
                    // 注意**配对与连接保留**——用户可以立刻再选一块盘，不必重新配对。
                    await Task.Run(peer.EndService);
                    _remoteStatus = Locale.T("main.remote.pairedWith", peer.PeerName);
                    Log(Locale.T("main.log.remoteStopped"));
                }
            }
            catch (Exception ex)
            {
                // 停止会被"还有 iSCSI 连接"拒绝（见 TargetService.Stop），这类拒绝要弹出来，
                // 否则用户只看到按钮弹回来、以为程序卡了
                Log(Locale.T("main.log.stopFailed", ex.Message));
                Dialogs.Fail(this, Locale.T("dialog.stopRejected"), ex.Message);
            }
            finally
            {
                _targetOperationPending = false;
                RefreshStatus();
                if (_exitAfterStop)
                {
                    _exitAfterStop = false;
                    if (!IsAnyTargetRunning && !HasTargetWork)
                    {
                        _forceExit = true;
                        Close();
                    }
                }
            }
        }

        /// <summary>
        /// 停止失败后的三分支：<c>检查占用</c> / <c>强制停止</c> / <c>确认</c>（最右 = 什么都不做）。
        ///
        /// 返回 <c>true</c> = 用户选了强制停止且执行成功（调用方据此把会话移出并记"保持脱机"）。
        /// 关闭对话框（X / Esc）等同「确认」：会话继续运行，盘还在加速。
        /// </summary>
        private async Task<bool> HandleStopFailureAsync(Session session, EngineResult failed, bool remoteSession)
        {
            // 本地盘、且失败原因只是「本程序自己的 iSCSI 会话登不出去」（Windows 拒绝登出——通常还有程序
            // 打开着克隆盘 F: 上的文件/目录）⇒ 【自动安全停止】：不弹三分支框，先刷写并卸载克隆盘卷，
            // 再走强制收尾；成功则直接按"已停止"返回。只有自动安全停止本身出错/未成功时才回退到分支框。
            if (!remoteSession && failed.FailureKind == StopFailureKind.InitiatorLogoutFailed)
            {
                Log(Locale.T("stop.autoForce.begin"));
                try
                {
                    EngineResult safe = await Task.Run(session.Engine.ForceStopSafely);
                    if (safe.Ok)
                    {
                        _sessions.Remove(session);
                        string diskText = session.Disk != null
                            ? DiskText.Full(session.Disk, forceOffline: true)
                            : session.Engine.ListenEndpoint;
                        Log(Locale.T("main.log.stopForcedSafe", diskText, LedgerText(session.Engine.LastLedgerCommit)));
                        return true;
                    }
                    LogService.DebugFile($"自动安全停止未成功：{safe.Message}");
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"自动安全停止异常，回退到手动分支框：{ex}");
                }
                Log(Locale.T("stop.autoForce.failed"));
            }

            string reason = DescribeStopFailure(failed);
            string head = session.Disk == null || remoteSession
                ? Locale.T("stop.branch.remoteTarget", reason)
                : Dialogs.DiskLine(DiskText.Full(session.Disk, forceOffline: true), reason);

            int choice = Dialogs.Choose(this, Locale.T("stop.branch.title"),
                Dialogs.Body(head, Locale.T("stop.branch.options"), Locale.T("stop.branch.choose")),
                Locale.T("stop.branch.occupy"),
                Locale.T("stop.branch.force"),
                Locale.T("stop.branch.confirm"));

            if (choice == 0)
            {
                // 「检查占用」= 打开占用查询的选盘框，默认选中这块盘（加速中时是它的克隆盘）
                int? preselect = session.Engine.CloneDiskNumbers.Count > 0
                    ? session.Engine.CloneDiskNumbers[0]
                    : session.Disk?.DiskNumber;
                BeginOccupancyQuery(preselect);
                return false;
            }

            if (choice != 1) return false;   // 确认：保持现状

            // 强制停止开始时就把出口写进主界面日志：万一某条读写永不返回，用户知道可以结束进程
            Log(Locale.T("stop.force.logHint"));

            EngineResult forced = await Task.Run(session.Engine.ForceStop);
            if (!forced.Ok)
            {
                Dialogs.Fail(this, Locale.T("stop.fail.title"),
                    Dialogs.Body(forced.Message, Locale.T("stop.force.failed")));
                return false;
            }

            _sessions.Remove(session);
            if (session.Disk != null && !remoteSession)
            {
                Log(Locale.T("main.log.stopForced", DiskText.Full(session.Disk, forceOffline: true),
                    LedgerText(session.Engine.LastLedgerCommit)));
            }
            else
            {
                Log(Locale.T("main.log.stopForcedRemote", LedgerText(session.Engine.LastLedgerCommit)));
            }
            return true;
        }

        /// <summary>把停止失败的原因翻成一句可读的话（分支框正文用）</summary>
        private static string DescribeStopFailure(EngineResult failed)
        {
            return failed.FailureKind switch
            {
                StopFailureKind.InitiatorLogoutFailed =>
                    Locale.T("stop.fail.logoutDetail", failed.LogoutRc),
                StopFailureKind.ExternalConnections =>
                    Locale.T("stop.fail.connectionsDetail", failed.Connections),
                StopFailureKind.InFlightBusy => Locale.T("stop.fail.inflightDetail"),
                _ => failed.Message,
            };
        }

        /// <summary>账本类型的中文说法（日志用）</summary>
        private static string LedgerText(LedgerCommit kind) => kind == LedgerCommit.Dirty
            ? Locale.T("stop.ledger.dirty")
            : Locale.T("stop.ledger.clean");

        /// <summary>
        /// 副标题三态：本地加速、远程配对中、远程服务端 / 客户端（远程形态下按角色区分）。
        ///
        /// 主标题保留在上方居中；副标题横向铺满窗体宽度并居中。
        /// </summary>
        private void SetSubtitle(string text)
        {
            PlaceSubtitle();

            if (labelSubtitle.Text == text) return;
            labelSubtitle.Text = text;
        }

        /// <summary>把副标题横向铺满并居中；只在真的变化时才碰控件，避免最小化恢复时跳动。</summary>
        private void PlaceSubtitle()
        {
            if (labelSubtitle.Left != 0) labelSubtitle.Left = 0;
            if (labelSubtitle.Width != ClientSize.Width) labelSubtitle.Width = ClientSize.Width;
        }

        /// <summary>
        /// 状态栏：每秒读一次引擎快照（单进程直连，不再有 IPC 连接状态可显示）。
        /// 多盘同时加速时：快照取**列表第一项**（UI 默认显示的那块盘），
        /// 但"在不在跑""能不能点某个菜单"一律用**聚合**判据（任一会话在跑就算在跑）。
        /// </summary>
        private void RefreshStatus()
        {
            if (_serviceHost) return;   // 无界面服务宿主：没有状态栏要刷
            // 服务客户端模式：界面进程里没有本地/远程活动时只渲染服务快照；
            // 若远程在界面进程里活动（配对 / 监听 / 远程会话 / 启停中），临时按本地渲染分支显示与响应。
            if (_serviceClient && !HasUiLocalActivity) { RefreshStatusForServiceClient(); return; }
            RefreshStatusLocal();
        }

        /// <summary>
        /// 本地 / 远程形态的状态渲染（原 RefreshStatus 的主体）。
        /// 服务客户端模式下远程活动期间也走这里；此时与服务冲突的菜单入口统一置灰。
        /// </summary>
        private void RefreshStatusLocal()
        {
            CacheStats? stats;
            try
            {
                stats = PrimarySession?.Engine.CreateSnapshot();
                if (stats != null) _lastStats = stats;
            }
            catch
            {
                // 读快照失败：用上一次成功的快照继续刷新（否则按钮文案、菜单置灰、多盘计数会整块停更）。
                // 连一次都没成功过就保持 null —— 下面仍用聚合判据刷按钮与菜单，状态栏保持不动。
                stats = _lastStats;
            }

            bool anyRunning = IsAnyTargetRunning;
            bool multiSession = _sessions.Count > 1;

            // 校验要独占 L2 容器与源盘 ⇒ 目标运行中把入口置灰（弹出对话框前还会再兜一次）
            设置ToolStripMenuItem.Enabled = !anyRunning && !HasTargetWork;
            _verifyL2MenuItem.Enabled = !anyRunning && !HasTargetWork;

            // 「重新联机源盘」同样只在非运行时可点：运行中那块盘是本程序的块源，联机 = 同签名双盘 + 双写
            _reonlineMenuItem.Enabled = !anyRunning && !HasTargetWork;

            // 「远程」只在**本地加速运行中**置灰；远程形态下要能打开（查看状态、断开）
            _remoteMenuItem.Enabled = !HasTargetWork && !(anyRunning && _peer == null);

            // 服务客户端模式下远程活动期间：远程已由界面进程承载，与服务冲突的入口全部置灰
            if (_serviceClient)
            {
                UpdateServiceMenuItemText();
                bool remotePhase = _peer != null || _remoteListener != null || _remoteStartPending;
                if (remotePhase)
                {
                    设置ToolStripMenuItem.Enabled = false;
                    _verifyL2MenuItem.Enabled = false;
                    _reonlineMenuItem.Enabled = false;
                }
                if (_serviceMenuItem != null)
                {
                    _serviceMenuItem.Enabled = !remotePhase && !anyRunning && !HasTargetWork;
                }
            }

            if (HasTargetWork)
            {
                btnStartStop.Enabled = false;
                btnStartStop.Text = Locale.T(_targetOperationPending && _targetOperationStarting
                    ? "main.button.starting" : "main.button.stopping");
                lblTargetStatus.Text = IsAnyTargetStopping ? Locale.T("engine.stop.pending") : btnStartStop.Text;
                return;
            }

            // ① **已配对**：两端共用同一套文案（身份对等），差别只体现在"本端是被用还是用别人"
            if (_peer != null)
            {
                // 本端正在被对方用（或正在等对方重连）：主按钮灰掉——**行为完全由对方控制**
                if (_peer.IsServingPeer || _peer.ServiceHoldRemainSeconds > 0)
                {
                    SetSubtitle(Locale.T("main.subtitle.remoteServer"));
                    btnStartStop.Text = Locale.T("main.button.serving");
                    btnStartStop.Enabled = false;
                    lblTargetStatus.Text = _peer.ServiceHoldRemainSeconds > 0
                        ? Locale.T("main.status.servingPeerUsingWaiting", _peer.PeerName, _peer.ServingDisplay, _peer.ServiceHoldRemainSeconds)
                        : Locale.T("main.status.servingPeerUsing", _peer.PeerName, _peer.ServingDisplay);
                    return;
                }

                btnStartStop.Enabled = true;

                if (anyRunning)
                {
                    SetSubtitle(Locale.T("main.subtitle.remoteClient"));     // 只有"真正开始用"之后才按角色分端
                    btnStartStop.Text = Locale.T("main.button.stop");
                }
                else if (_remoteStartPending)
                {
                    SetSubtitle(Locale.T("main.subtitle.remote"));
                    btnStartStop.Text = Locale.T("main.button.cancelRequest");
                }
                else
                {
                    SetSubtitle(Locale.T("main.subtitle.remote"));     // 配对后、还没启动加速：**不区分端**
                    btnStartStop.Text = Locale.T("main.button.start");
                }

                lblTargetStatus.Text = _peer.IsLinkDown ? Locale.T("main.status.linkDown") : _remoteStatus;
                return;
            }

            // ② 只开着监听、还没配对
            if (_remoteListener != null)
            {
                SetSubtitle(Locale.T("main.subtitle.remote"));
                lblTargetStatus.Text = _remoteStatus;
                btnStartStop.Text = Locale.T("main.button.closeRemote");
                btnStartStop.Enabled = true;
                return;
            }

            // ③ 本地（现状）
            SetSubtitle(Locale.T("main.subtitle.local"));
            btnStartStop.Enabled = true;

            if (multiSession)
            {
                // **多盘同时加速**：状态栏说清"几块在跑 / 一共几块"，主按钮一律是"全部停止"
                lblTargetStatus.Text = Locale.T("main.status.multiRunning", RunningCount, SessionCount);
                btnStartStop.Text = Locale.T("main.button.stopAll", SessionCount);
                return;
            }

            if (stats == null)
            {
                // 从未读到过任何快照：只能按聚合判据更新按钮文案，状态栏保持不动（见方法注释）。
                // 但"没有任何会话"是确定的未运行状态，必须把停止过程中残留的状态文案刷掉。
                if (!anyRunning) lblTargetStatus.Text = Locale.T("main.status.iscsiNotListening");
                btnStartStop.Text = Locale.T(anyRunning ? "main.button.stop" : "main.button.start");
                return;
            }

            if (stats.IsRunning)
            {
                string linkState = stats.ActiveConnections switch
                {
                    > 0 => Locale.T("main.status.linkConnected", stats.ActiveConnections),
                    0 => Locale.T("main.status.linkConnectPrompt"),
                    _ => Locale.T("main.status.linkUnknown")
                };
                lblTargetStatus.Text = Locale.T("main.status.iscsiListening", stats.ListenEndpoint, linkState);
                btnStartStop.Text = Locale.T("main.button.stop");
            }
            else
            {
                lblTargetStatus.Text = Locale.T("main.status.iscsiNotListening");
                btnStartStop.Text = Locale.T("main.button.start");
            }
        }

        #endregion

        /// <summary>
        /// 目标起来后给用户一句话：自动登录开着就说盘已自动挂上（**登录失败已在引擎里按启动失败处理**，
        /// 走不到这里）；关着就提示到「iSCSI 发起程序」手动挂。
        /// 最后统一补一句**位置说明**：盘不会出现在系统「网络」位置——用户常去那儿找盘，找不到会以为加速失败。
        /// </summary>
        private void LogAutoMountResult(TargetService engine, bool isPrimary)
        {
            Log(engine.Config.EnableAutoIscsiLogin
                ? Locale.T("main.log.iscsiAutoMounted")
                : Locale.T("main.log.autoLoginDisabled", engine.Config.TargetIqn, engine.ListenEndpoint));

            // 位置说明只打一次（列表第一项）：多盘时不必重复 N 遍。
            // 本地与远程两种形态共用这一句：盘不会"搬"到系统「网络」位置（本地走的是回环 iSCSI，
            // 远程挂载后同样是一块普通本地盘），在那里找盘是找不到的。
            if (isPrimary) Log(Locale.T("main.log.diskPlacementHint"));
        }

        private void Log(string message)
        {
            if (_serviceHost)
            {
                // 服务宿主：不碰任何窗口控件，写进环形缓冲（供界面客户端拉取）并落诊断日志
                ServiceHostRecordLog(message);
                return;
            }
            if (txtLog.InvokeRequired)
            {
                // 窗口正在关闭 / 句柄已销毁：丢弃日志，避免后台线程向已销毁控件投递抛异常
                if (txtLog.IsDisposed || !txtLog.IsHandleCreated) return;

                // **必须异步**（BeginInvoke 而非 Invoke）：日志的调用方有 iSCSI 目标端的登录线程——
                // 它在登录握手中间回调（Target_OnAuthorizationRequest → OnInitiatorConnected → 这里），
                // 而"启动加速"是同步跑在 UI 线程上的：UI 线程正卡在 LoginIScsiTargetW 等登录应答。
                // 用同步 Invoke 会让登录线程等 UI 线程、UI 线程等登录应答 —— 双向死锁，
                // 直到发起端内部登录超时（rc=0xEFFF0012）才解开（现象：卡很久 + 看不到盘）。
                try { txtLog.BeginInvoke(new Action<string>(Log), message); }
                catch (InvalidOperationException) { /* 窗口正在关闭或已销毁（ObjectDisposedException 派生自它） */ }
                return;
            }
            if (txtLog.IsDisposed) return;

            // 日志框是**普通 TextBox**：它只认 \r\n 为换行，单独一个 \n 会被吞掉（文字挤在一行）。
            // 而语言字典里的多行文案写作 "\n"（JSON 转义），所以在这里统一归一化到 Environment.NewLine。
            string normalized = message.Replace("\r\n", "\n").Replace('\r', '\n')
                                       .Replace("\n", Environment.NewLine);
            txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {normalized}{Environment.NewLine}");
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            LogService.DebugFile($"界面：OnFormClosing reason={e.CloseReason} forceExit={_forceExit} visible={Visible}");
            _autoStartWaiting = false;   // 窗口要关了：取消仍在轮询的自动启动等待
            // 加速期间**关闭主窗口 = 缩到托盘**（不退出）：程序与加速都继续跑，窗口只是藏起来，
            // 这样"手滑关掉"再也不会把盘留在脱机状态。
            // 真正退出的路径只有一条：**先点「停止加速」，再关窗口**（那时 IsRunning 为假，走下面的正常关闭）。
            // 服务客户端模式：加速在后台服务里，远程在跑/忙时同理缩到托盘（关界面≠停加速）。
            bool serviceActive = _serviceClient && _svcLastStatus?.ServiceAvailable == true
                && (_svcLastStatus.RunningCount > 0 || _svcLastStatus.Busy);
            if (!_forceExit && e.CloseReason == CloseReason.UserClosing && (IsAnyTargetRunning || HasTargetWork || serviceActive))
            {
                e.Cancel = true;
                Hide();   // **只藏主窗口**：检查器是独立顶层窗口、悬浮方块归检查器自己管，都不跟着走；托盘图标常驻不变
                return;
            }

            _statusTimer.Stop();   // 先停状态节拍，避免收尾途中排队的刷新读到已释放的引擎对象

            // 关机 / 重启 / 注销：用户走不到"先点停止加速、再关窗口"那条路（Windows 直接关窗口），
            // 这里补一次收尾。发起程序登不出去时仍中止服务；只有在途 IO 已结束且 L2 无故障才提交账本，
            // 否则保留待校验状态（代价见 TargetService.TryStopForShutdown）。
            // **多盘时逐个会话收尾**（每个会话各落自己的账本、各摘自己的 iSCSI 会话）。
            // 界面此刻正在关闭，故不写日志框；过程细节由引擎落 debug-security.log。
            if (e.CloseReason == CloseReason.WindowsShutDown)
            {
                foreach (Session session in _sessions)
                {
                    session.Engine.TryStopForShutdown();
                }
                _sessions.Clear();
            }

            base.OnFormClosing(e);
        }

        /// <summary>
        /// --tray（服务模式登录托盘自启）：把首次显示请求吞掉，只创建句柄与消息循环，主窗口不显示也不闪一下；
        /// 点托盘还原时由 <see cref="RestoreFromTray"/> 置 <see cref="_allowShow"/> 再正常显示。
        /// 不用「构造时最小化 + OnShown 里 Hide + 改 ShowInTaskbar」：那套会重建窗口句柄，且登录时
        /// 窗口状态容易和 WinForms 的 Application.Run(mainForm) 生命周期打架（曾出现进程静默退出、托盘变幽灵图标）。
        /// </summary>
        protected override void SetVisibleCore(bool value)
        {
            if (_startInTray && !_allowShow)
            {
                if (!IsHandleCreated) CreateHandle();
                if (!_trayStartLogged)
                {
                    _trayStartLogged = true;
                    LogService.DebugFile("托盘自启：主窗口保持隐藏，仅显示通知区图标。");
                }
                base.SetVisibleCore(false);
                return;
            }
            base.SetVisibleCore(value);
        }

        /// <summary>
        /// 把主窗口从托盘叫回来（单击托盘图标；或第二个实例请我们到前台）；托盘图标常驻不撤
        /// </summary>
        private void RestoreFromTray()
        {
            if (IsDisposed) return;
            _allowShow = true;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            // Activate/BringToFront 对一个"后台进程"未必真能把窗口提到最前（Windows 的前台抢占限制），
            // 再补一次 SetForegroundWindow——第二个实例已经用 AllowSetForegroundWindow 替我们预授权了。
            SetForegroundWindow(Handle);
            LogService.DebugFile($"托盘：主窗口已还原（Visible={Visible}，State={WindowState}）。");
        }

        /// <summary>
        /// 托盘右键「退出 FlyDisk」：本地加速/远程仍在跑时先确认并走正常安全停止，收尾完成后退出；
        /// 后台服务模式下服务照常在后台运行（退出的是界面进程）。
        /// </summary>
        private void ExitFromTray()
        {
            if (_serviceHost || IsDisposed) return;
            LogService.DebugFile("托盘：点击「退出 FlyDisk」。");
            _autoStartWaiting = false;

            if (HasTargetWork)
            {
                Dialogs.Notice(this, Locale.T("tray.msg.title"), Locale.T("tray.msg.busy"));
                RestoreFromTray();
                return;
            }

            bool localActive = IsAnyTargetRunning || _sessions.Count > 0 ||
                _peer != null || _remoteListener != null || _remoteStartPending;
            if (localActive)
            {
                if (!Dialogs.Proceed(this, Locale.T("tray.exit.title"), Locale.T("tray.exit.body"))) return;
                if (IsAnyTargetRunning)
                {
                    _exitAfterStop = true;
                    StopTarget();
                    return;
                }
            }

            _forceExit = true;
            Close();
        }

        /// <summary>
        /// 第二个实例请求"把主窗口叫到前台"时走这里（见 <see cref="Program.ActivateWindowMessage"/>）。
        /// 窗口可能正藏在托盘里（加速期间关窗口 = 缩到托盘），所以复用 <see cref="RestoreFromTray"/>。
        /// </summary>
        protected override void WndProc(ref Message m)
        {
            if ((uint)m.Msg == Program.ActivateWindowMessage)
            {
                RestoreFromTray();
                return;
            }
            base.WndProc(ref m);
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            LogService.DebugFile($"界面：OnFormClosed reason={e.CloseReason}（消息循环即将结束）");
            _peer?.Dispose();
            // 先摘引用再 Stop：否则 AcceptLoop 会把这个已死的监听器当成"垃圾连接"，
            // 在退出过程里空转刷日志（每圈一次 Invoke + 一行字符串）。
            TcpListener? listener = _remoteListener;
            _remoteListener = null;
            try { listener?.Stop(); } catch { /* 已经停了 */ }
            _tray.Dispose();   // Dispose 会一并把图标从通知区撤掉：进程退出后不该残留一个点不动的死图标
            _trayMenu.Dispose();
            _inspector?.Dispose();
            base.OnFormClosed(e);
        }
    }

    /// <summary>
    /// 嵌进 exe 的像素字体（Fusion Pixel 12px Proportional）。
    ///
    /// **为什么嵌**：Designer 里原先按**名字**构造字体（`new Font("Fusion Pixel 12px Proportional ", …)`），
    /// 那要求机器上装过它——换台机器就静默退回默认字体，标题的观感随环境而变。改成
    /// `EmbeddedResource` + <see cref="PrivateFontCollection"/> 在运行期装载，就没有这个依赖。
    ///
    /// **只给标题与副标题用**（见 <see cref="Form1"/> 的 ApplyTitleFont）：它是 12px 点阵字体，
    /// 正文用反而更难读。
    /// </summary>
    internal static class EmbeddedFont
    {
        /// <summary>资源名由 csproj 的 &lt;LogicalName&gt; 钉死，与文件所在目录无关</summary>
        private const string ResourceName = "FlyDisk.fusion-pixel-12px-proportional-zh_hans.ttf";

        private static readonly PrivateFontCollection Collection = new();
        private static FontFamily? _family;

        /// <summary>
        /// 嵌入字体的字族；装载失败时退回系统默认族。
        /// **绝不因为少了个字体就让窗口起不来**——标题难看是小节，起不来不是。
        /// </summary>
        public static FontFamily Family
        {
            get
            {
                if (_family != null) return _family;

                try
                {
                    using Stream? stream = typeof(EmbeddedFont).Assembly.GetManifestResourceStream(ResourceName);
                    if (stream == null) throw new InvalidOperationException($"嵌入资源缺失：{ResourceName}");

                    byte[] bytes = new byte[stream.Length];
                    stream.ReadExactly(bytes);

                    // GDI+ **不复制**这段内存，字体集合活着它就一直在 ⇒ 分配后不释放（一份，进程生存期）
                    IntPtr buffer = Marshal.AllocCoTaskMem(bytes.Length);
                    Marshal.Copy(bytes, 0, buffer, bytes.Length);
                    Collection.AddMemoryFont(buffer, bytes.Length);

                    _family = Collection.Families.Length > 0 ? Collection.Families[0] : FontFamily.GenericSansSerif;
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"嵌入字体装载失败，标题/副标题改用系统默认字体：{ex.Message}");
                    _family = FontFamily.GenericSansSerif;
                }

                return _family;
            }
        }
    }
}
