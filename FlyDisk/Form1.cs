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
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Engine.HandleScan;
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

        /// <summary>一次「启动加速」的会话：一块盘 = 一个引擎实例。</summary>
        private sealed class Session
        {
            public required PhysicalDiskInfo Disk { get; init; }
            public required DiskConfig Config { get; init; }
            public required TargetService Engine { get; init; }
        }

        /// <summary>当前会话（未加速时为 null）</summary>
        private Session? _session;

        private bool _targetOperationPending;
        private bool _targetOperationStarting;

        /// <summary>上一次成功读到的引擎快照：读失败时用它继续刷新，避免按钮/菜单/状态栏整块停更。</summary>
        private CacheStats? _lastStats;

        /// <summary>当前会话正在运行</summary>
        private bool IsAnyTargetRunning => _session?.Engine.IsRunning == true;

        /// <summary>当前会话在收尾（用来禁设置/禁重入）</summary>
        private bool IsAnyTargetStopping => _session?.Engine.IsStopping == true;

        private bool HasTargetWork => _targetOperationPending || IsAnyTargetStopping;

        private readonly Timer _statusTimer;
        private readonly ToolStripMenuItem _reonlineMenuItem;
        private readonly ToolStripMenuItem _occupancyMenuItem;
        private readonly ToolStripMenuItem _languageMenuItem;
        private readonly ToolStripMenuItem _zhLanguageMenuItem;
        private readonly ToolStripMenuItem _enLanguageMenuItem;

        // ===== 托盘（加速期间关闭主窗口只是"缩到托盘"，程序与加速照常跑）=====
        /// <summary>
        /// 通知区图标（见 <see cref="OnFormClosing"/>）：**只在主窗口缩到托盘时可见**，左键单击把主窗口叫回来。
        /// 它**不是**退出入口——真正的退出是"先停止加速、再关窗口"。
        /// </summary>
        private readonly NotifyIcon _tray;

        /// <summary>本窗体的控件文本登记表（见 <see cref="ILocalizable"/>；主窗体的文本几乎都是动态的，这里主要先留骨架）</summary>
        public Dictionary<string, List<Control>> TextBindings { get; } = new();

        public Form1()
        {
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
            JournalLocator.PopulateRuntimeVolumes(_config, _state);

            设置ToolStripMenuItem.Click += 设置ToolStripMenuItem_Click;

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

            // 「语言」入口：**直接放在菜单栏**（不塞进设置窗的犄角旮旯），切换**即时生效**并持久化。
            _zhLanguageMenuItem = new ToolStripMenuItem(Locale.T("menu.language.zh"));
            _zhLanguageMenuItem.Click += (s, e) => SwitchLanguage("zh-CN");
            _enLanguageMenuItem = new ToolStripMenuItem(Locale.T("menu.language.en"));
            _enLanguageMenuItem.Click += (s, e) => SwitchLanguage("en-US");
            _languageMenuItem = new ToolStripMenuItem(Locale.T("menu.language"));
            _languageMenuItem.DropDownItems.Add(_zhLanguageMenuItem);
            _languageMenuItem.DropDownItems.Add(_enLanguageMenuItem);
            menuStrip1.Items.Add(_languageMenuItem);

            // 顶栏按钮统一加大内边距（语言项此时也已加入）
            StyleMenuItems();

            // 托盘：加速期间关闭主窗口**不退出**，只是把窗口缩到通知区（见 OnFormClosing）；
            // 真正退出的路径只有一条——**先点「停止加速」再关窗口**（那时 IsRunning 为假，走正常关闭），
            // 所以这里不需要"退出"菜单项，只要能把窗口叫回来。
            // **只在主窗口藏起来时才有这个图标**：窗口还在屏幕上时不占通知区，叫回窗口后立刻撤掉。
            _tray = new NotifyIcon
            {
                Icon = AppIcon.Current,   // 应用图标，随系统深浅主题（启动时定，见 Theming\AppIcon.cs）
                Text = Locale.T("app.title", UpdateService.CurrentVersion),   // 与窗口标题同源（含版本号）
                Visible = false,   // 开关交给 OnFormClosing / RestoreFromTray：窗口在哪，图标就在哪
            };
            // 左键单击即把主窗口叫回来（右键无动作，也就不需要 ContextMenuStrip）
            _tray.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) RestoreFromTray();
            };

            ApplyDynamicText();   // 菜单文案 / 勾选状态按当前语言就位（状态栏首次刷新由 Load 负责）

            _statusTimer = new Timer { Interval = 1000 };
            _statusTimer.Tick += (s, e) => RefreshStatus();
            _statusTimer.Start();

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
            _reonlineMenuItem.Text = Locale.T("menu.reonline");
            _languageMenuItem.Text = Locale.T("menu.language");
            _zhLanguageMenuItem.Text = Locale.T("menu.language.zh");
            _enLanguageMenuItem.Text = Locale.T("menu.language.en");

            _zhLanguageMenuItem.Checked = Locale.Current == "zh-CN";
            _enLanguageMenuItem.Checked = Locale.Current == "en-US";

            Text = Locale.T("app.title");
            _tray.Text = Text;   // 通知区的悬停提示与窗口标题同源（切语言时一起刷）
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
        /// 给主标题与副标题装上**嵌入的**像素字体（见 <see cref="EmbeddedFont"/>）。
        ///
        /// **只有这两个控件用它**：这是 12px 点阵字体，比同字号的普通字体更难读，正文一律不用
        /// （Designer 里按名字构造字体的那两行已删，源头收到这里）。
        ///
        /// **字号要取 12px 的整数倍才清晰**：字体按 12px（= 9pt @96 DPI）设计，
        /// 主标题用 27pt（= 36px，正好 3 倍），副标题沿用原来的 12pt。
        ///
        /// **刻意不碰位置**：主标题的尺寸与居中由 Designer 定，副标题的整宽居中归
        /// <see cref="PlaceSubtitle"/> 管，这里只换字体。
        /// </summary>
        private void ApplyTitleFont()
        {
            FontFamily family = EmbeddedFont.Family;
            labelTitle.Font = new Font(family, 27F, FontStyle.Regular, GraphicsUnit.Point, 254);
            labelSubtitle.Font = new Font(family, 12F, FontStyle.Regular, GraphicsUnit.Point, 254);
        }

        #region 菜单

        /// <summary>顶栏按钮统一加大内边距；子菜单同样处理。字体在 Designer 里设成 10.5pt。</summary>
        private void StyleMenuItems()
        {
            foreach (ToolStripItem item in menuStrip1.Items)
            {
                item.Padding = new Padding(8, 4, 8, 4);
                if (item is ToolStripMenuItem menuItem)
                {
                    foreach (ToolStripItem child in menuItem.DropDownItems)
                    {
                        child.Padding = new Padding(8, 3, 8, 3);
                    }
                }
            }
        }

        private void 设置ToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            // 加速运行中时菜单项已被置灰（见 RefreshStatus），这里不再重复判断。

            // 在**副本**上编辑：设置窗口里点「取消」不能改到正在使用的配置对象。
            DiskConfig working = _config.Clone();
            using (var settingsForm = new Settings(working))
            {
                if (settingsForm.ShowDialog() != DialogResult.OK) return;
            }

            _config = working;

            // 配置写入 %ProgramData%\FlyDisk\config.json；写失败必须如实报错——
            // 不能说"已保存"却什么都没写进去（用户会以为配置生效了，见 未解决的疑点.md TD-10）
            if (ConfigService.Save(_config, out string error))
            {
                JournalLocator.PopulateRuntimeVolumes(_config, _state);
                StateService.Save(_state, out _);
                Log(Locale.T("main.log.configSaved", ServiceConstants.ConfigFilePath));
            }
            else
            {
                Log(Locale.T("main.log.configSaveFailed", error));
                Dialogs.Fail(this, Locale.T("dialog.fail.configSave"),
                    Locale.T("main.msg.configSaveFailed", error, ServiceConstants.ConfigFilePath));
            }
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
            TargetService reonlineEngine = _session?.Engine ?? new TargetService(_config);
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

            // 加速中的盘 = 当前会话记录的克隆盘号
            var accelerated = new List<int>();
            if (_session is { Engine.IsRunning: true } running)
            {
                accelerated.AddRange(running.Engine.CloneDiskNumbers);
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

        #endregion

        #region 启停

        private void Form1_Load(object sender, EventArgs e)
        {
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
                string? latest = await UpdateService.FetchRemoteVersionAsync();
                if (latest == null) return;   // 取不到：静默

                string current = UpdateService.CurrentVersion;
                if (string.Equals(latest, current, StringComparison.OrdinalIgnoreCase)) return;   // 版本一致：静默

                // 只比"是否不同"，不比大小：本地比远端新（如从源码自己编译）时也会走到这里，这没问题。
                Log(Locale.T("main.log.updateAvailable", current, latest, UpdateService.RepoUrl));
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
        /// 主按钮：**两个形态共用一个按钮、就地换文案**（启动加速 / 停止加速）。
        /// 按钮永远只表达"按下去会发生什么"——过程信息走日志，不占按钮文案。
        /// </summary>
        private void btnStartStop_Click(object? sender, EventArgs e)
        {
            if (HasTargetWork) return;
            if (IsAnyTargetRunning) StopTarget();
            else StartTarget();
        }

        private async void StartTarget()
        {
            // 每次启动都选盘：所见即所选。
            PhysicalDiskInfo picked;
            try
            {
                List<PhysicalDiskInfo> disks = PhysicalDiskHandle.Enumerate();
                if (disks.Count == 0)
                {
                    Dialogs.Notice(this, Locale.T("dialog.notice.noDisks"), Locale.T("main.msg.noDisks"));
                    return;
                }

                int l2CacheDisk = -1;
                if (_config.EnableSsdCache && !string.IsNullOrWhiteSpace(_config.SsdCacheVolume))
                {
                    l2CacheDisk = PhysicalDiskHandle.GetL2CacheDiskNumber(true, _config.SsdCacheVolume);
                }

                using var pick = new PickerForm(disks, _state.PhysicalDiskIdentity,
                    l2CacheDiskNumber: l2CacheDisk, okTextKey: "selectDisk.ok.start");
                if (pick.ShowDialog(this) != DialogResult.OK || pick.SelectedDisk == null) return;
                picked = pick.SelectedDisk;
            }
            catch (Exception ex)
            {
                Dialogs.Fail(this, Locale.T("dialog.fail.enumerateDisk"), Locale.T("main.msg.enumerateFailed", ex.Message));
                return;
            }

            if (!ValidateL2ConfigForStart()) return;

            // W4：L2 元数据常驻内存预算（槽数组 + 主索引 + ghost）；极端配置在分配大数组前拒绝。
            if (!ValidateL2MemoryForStart(picked)) return;

            // **脱机之前**先查占用：占用状态下脱机有概率失败。用户终止时盘还没被脱机。
            if (!ConfirmOccupancyBeforeStart(new List<PhysicalDiskInfo> { picked })) return;

            _state.PhysicalDiskIdentity = PhysicalDiskHandle.DescribeIdentity(picked);
            StateService.Save(_state, out _);

            _targetOperationPending = true;
            _targetOperationStarting = true;
            RefreshStatus();

            try
            {
                var failures = new List<string>();
                (StartFailKind kind, Session? session) = await StartSingleAsync(picked, runL2Preflight: true, failures);

                if (kind == StartFailKind.CloneDisk)
                {
                    // 克隆盘类失败可重试一次（不再重跑 L2 预检，用户刚才已经拍过板）。
                    Log(Locale.T("main.log.cloneRetry"));
                    await Task.Delay(CloneRetryDelayMs);
                    failures.Clear();
                    (kind, session) = await StartSingleAsync(picked, runL2Preflight: false, failures);
                }

                if (kind != StartFailKind.None || session == null)
                {
                    Log(Locale.T("main.log.startAborted"));
                    if (kind != StartFailKind.Cancelled || failures.Count > 0) ShowStartFailure(failures);
                    return;
                }

                _session = session;
            }
            finally
            {
                _targetOperationPending = false;
                _targetOperationStarting = false;
                RefreshStatus();
            }
        }

        /// <summary>
        /// 启动前的占用检查（**任何盘脱机之前**执行）：逐盘串行扫描，查到占用 / 扫描失败时
        /// 由 <see cref="OccupancyQuery.RunForStart"/> 当场问用户“继续启动还是终止启动”，选继续才查下一块。
        ///
        /// 原本就脱机的盘**跳过**：它没有挂载卷可定位，别人也打不开它上面的文件。
        /// 返回 false = 用户终止，调用方直接放弃本次启动（此刻没有任何盘被脱机）。
        /// </summary>
        private bool ConfirmOccupancyBeforeStart(IReadOnlyList<PhysicalDiskInfo> disks)
        {
            var checkable = new List<PhysicalDiskInfo>(disks.Count);
            foreach (PhysicalDiskInfo disk in disks)
            {
                if (IsDiskOnlineNow(disk))
                {
                    checkable.Add(disk);
                }
                else
                {
                    Log(Locale.T("main.log.occupySkipOffline", DiskText.Short(disk.DiskNumber)));
                }
            }

            if (checkable.Count == 0)
            {
                Log(Locale.T("main.log.occupySkippedAll"));
                return true;
            }

            OccupancyGateResult result = OccupancyQuery.RunForStart(this, checkable);
            if (result == OccupancyGateResult.Aborted)
            {
                Log(Locale.T("main.log.occupyAborted"));
                return false;
            }

            if (result == OccupancyGateResult.Continued)
                Log(Locale.T("main.log.occupyContinued"));
            else
                Log(Locale.T("main.log.occupyPassed", checkable.Count));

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
        /// 会话的唯一创建点：**所有盘（包括第一块）都走这里**。
        /// 每块盘拿一份配置副本、一个独立引擎，回调也在这里统一挂。
        /// </summary>
        private Session CreateSession(PhysicalDiskInfo disk)
        {
            DiskConfig config = BuildSessionConfig(disk);
            var engine = new TargetService(config);

            // 发起程序登录（iSCSI 连接成功）：引擎在工作线程上抛事件，这里直接交给 Log——
            // Log 自身会切回 UI 线程（InvokeRequired），且文案在 UI 侧现取（Locale.T），跟随当前语言。
            engine.OnInitiatorConnected += (initiator, endpoint) =>
                Log(Locale.T("main.log.iscsiConnected", initiator, endpoint));
            // 预热开始 / 10% 进度 / 完成 / 取消：直接写主日志；状态栏另显示百分比。
            engine.OnPreheatStatus += message => Log(message);

            // 双写守卫：引擎已在后台冻结写路径；这里负责把“立即停止加速”明确告诉用户。
            // 事件来自 2 秒守卫线程，必须切回 UI 线程再弹窗。
            engine.OnSourceGuardFault += message =>
            {
                Log(message);
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (IsDisposed) return;
                        Dialogs.Fail(this, Locale.T("dialog.sourceGuard"), message);
                    }));
                }
            };

            return new Session { Disk = disk, Config = config, Engine = engine };
        }

        /// <summary>启动前的 L2 配置完整性检查：启用 L2 时缓存卷与容量上限必须有效。</summary>
        private bool ValidateL2ConfigForStart()
        {
            if (!_config.EnableSsdCache) return true;
            if (!string.IsNullOrWhiteSpace(_config.SsdCacheVolume) && _config.SsdCacheMaxBytes > 0) return true;

            Log(Locale.T("main.log.l2IncompleteConfig"));
            Dialogs.Notice(this, Locale.T("dialog.l2IncompleteConfig"),
                Locale.T("main.msg.l2IncompleteConfigSimple"));
            return false;
        }

        /// <summary>
        /// W4：按本次实际槽数估算 L2 元数据常驻内存（58 B/槽 + ghost 40 B/条），
        /// 超过物理内存 10% 就拒绝启动并给出调整建议。读不到物理内存时不拦（由引擎侧兜底）。
        /// </summary>
        private bool ValidateL2MemoryForStart(PhysicalDiskInfo disk)
        {
            try
            {
                if (!SystemMemory.TryRead(out MemoryStatus mem) || mem.TotalPhysicalBytes == 0) return true;
                long budget = (long)(mem.TotalPhysicalBytes * SsdCacheService.MemoryBudgetFraction);
                if (budget <= 0) return true;

                if (!ResolveL2(disk, out string cacheDir, out long maxBytes, out int l2Sectors)) return true;

                BlockGeometry geometry = BlockGeometry.Clamped(disk.BytesPerSector, l2Sectors, disk.SizeBytes);
                int slots = SsdCacheService.ComputeSlotCount(cacheDir, maxBytes, geometry);
                long estimate = SsdCacheService.EstimateMemoryBytesFor(slots, _config.SsdCacheGhostFraction);
                if (estimate <= budget) return true;

                string detail = Locale.T("main.msg.l2MemoryOvercommitItem", DiskText.Full(disk),
                    ServiceConstants.FormatBytes(estimate), ServiceConstants.FormatBytes(budget),
                    slots);
                Log(Locale.T("main.log.l2MemoryOvercommit", detail));
                Dialogs.Notice(this, Locale.T("dialog.l2MemoryOvercommit"),
                    Locale.T("main.msg.l2MemoryOvercommit", detail));
                return false;
            }
            catch (Exception ex)
            {
                Log(Locale.T("main.log.l2PreflightFailed", ex.Message));
                Dialogs.Fail(this, Locale.T("dialog.fail.l2Preflight"),
                    Locale.T("main.msg.l2PreflightFailed", ex.Message));
                return false;
            }
        }

        /// <summary>
        /// 启动单盘会话。成功返回新建的会话；任何失败返回失败类型与已本地化的原因（写入 <paramref name="failures"/>）。
        /// </summary>
        private async Task<(StartFailKind Kind, Session? Session)> StartSingleAsync(
            PhysicalDiskInfo disk, bool runL2Preflight, List<string> failures)
        {
            Session? session = null;
            try
            {
                session = CreateSession(disk);

                // W8.2-1：写回日志预检（任何盘脱机之前）：非空日志一律强警告。
                if (!JournalUi.PrepareBeforeStart(this, session.Config, disk, Log))
                {
                    Log(Locale.T("main.log.startCancelledAtJournal", DiskText.Full(disk)));
                    return (StartFailKind.Cancelled, null);
                }

                // L2 预检只在第一轮做；重试时不再问用户（他刚才已经对 L2 拍过板）
                if (runL2Preflight && !RunL2Preflight(session.Config, disk))
                {
                    Log(Locale.T("main.log.startCancelledAtL2", DiskText.Full(disk)));
                    return (StartFailKind.Cancelled, null);
                }

                bool ok = false;
                string failure = string.Empty;
                while (true)
                {
                    try
                    {
                        (ok, failure) = await StartTargetCore(session.Engine, disk);
                        break;
                    }
                    catch (JournalReplayException replayFailure)
                    {
                        // W8.2-1 重放失败三选：再试 / 忽略（二次确认）/ 先终止
                        Log(Locale.T("main.log.journalReplayFailedDetail", DiskText.Full(disk),
                            replayFailure.Result.FailedFirstBlock, replayFailure.Result.FailedLastBlock,
                            replayFailure.Result.Error));
                        if (!JournalUi.HandleReplayFailure(this, session.Config, disk, replayFailure, Log))
                        {
                            Log(Locale.T("main.log.startCancelledAtJournal", DiskText.Full(disk)));
                            return (StartFailKind.Cancelled, null);
                        }
                    }
                }
                if (!ok)
                {
                    failures.Add(Locale.T("main.log.startAttemptFailed", DiskText.Full(disk), failure));
                    return (StartFailKind.Other, null);
                }
                if (session.Engine.JournalReplayedBlocks > 0)
                {
                    Log(Locale.T("main.log.journalReplayed", session.Engine.JournalReplayedBlocks,
                        session.Engine.JournalReplayElapsedMs));
                }
                if (session.Engine.JournalIgnoredBlocks > 0)
                {
                    Log(Locale.T("main.log.journalIgnored", session.Engine.JournalIgnoredBlocks));
                }
            }
            catch (IscsiCloneCheckException ex)
            {
                failures.Add(Locale.T("main.log.startAttemptFailed", DiskText.Full(disk), ex.Message));
                return (StartFailKind.CloneDisk, null);
            }
            catch (Exception ex)
            {
                Log(Locale.T("main.log.startFailed", ex.Message));
                failures.Add(Locale.T("main.log.startAttemptFailed", DiskText.Full(disk), ex.Message));
                return (StartFailKind.Other, null);
            }

            if (session == null) return (StartFailKind.Other, null);

            Log(Locale.T("main.log.targetReady", session.Engine.ListenEndpoint, session.Config.TargetIqn));
            LogAutoMountResult(session.Engine);
            return (StartFailKind.None, session);
        }

        /// <summary>
        /// 启动前的 L2 预检（**唯一一处**判定并询问 L2 账本该怎么办的地方）。
        /// 返回 false = 用户中止（本次启动按失败处理，整体终止）。
        /// </summary>
        private bool RunL2Preflight(DiskConfig config, PhysicalDiskInfo disk)
        {
            // 本次**不启用 L2**、但缓存目录里还留着**这块盘**的 L2 账本时，先问用户
            // （此刻还没脱机、系统状态一点没动；详细理由见 ConfirmL2LedgerUnused）。
            if (!ConfirmL2LedgerUnused(config, disk)) return false;

            // **联机状态必须取"此刻"的**：`disk` 是选盘那一刻的快照，用户可能刚刚联机/脱机过。
            bool wasOnlineNow = PhysicalDiskHandle.Probe(disk.DiskNumber).IsOnline;
            return PrepareL2BeforeStart(config, BlockSourceInfo.FromDisk(disk, wasOnlineNow), disk);
        }

        /// <summary>把失败原因聚合成**一次**弹窗。</summary>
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
        /// 解析 L2 配置：启用且缓存卷 / 上限有效时返回该盘的缓存目录。
        /// 盘身份散列由当前源盘现算（目录名 = &lt;卷根&gt;\FlyDisk.Cache\&lt;身份散列&gt;\）。
        /// </summary>
        private bool ResolveL2(PhysicalDiskInfo disk, out string cacheDir, out long maxBytes, out int sectorsPerBlock)
        {
            cacheDir = string.Empty;
            maxBytes = _config.SsdCacheMaxBytes > 0 ? _config.SsdCacheMaxBytes : DiskConfig.DefaultL2MaxBytes;
            sectorsPerBlock = 0;

            if (!_config.EnableSsdCache) return false;
            if (string.IsNullOrWhiteSpace(_config.SsdCacheVolume) || _config.SsdCacheMaxBytes <= 0) return false;

            long hash = SsdCacheService.ComputeIdentity(BlockSourceInfo.FromDisk(disk, disk.IsOnline));
            cacheDir = SsdCacheService.GetDiskCacheDirectory(_config.SsdCacheVolume, hash);
            return true;
        }

        /// <summary>为本次会话派生运行时配置副本。</summary>
        private DiskConfig BuildSessionConfig(PhysicalDiskInfo disk)
        {
            bool l2Enabled = ResolveL2(disk, out string l2Path, out long l2Max, out int l2Sectors);

            DiskConfig config = _config.Clone();
            config.EnableSsdCache = l2Enabled;
            config.SsdCachePath = l2Path;
            config.SsdCacheMaxBytes = l2Max;
            config.RuntimeGeometry = BlockGeometry.Clamped(disk.BytesPerSector, l2Sectors, disk.SizeBytes);

            // 减法版：写回 / 极速档不对外发布 —— 一律按安全模式（写透传）解析。
            string modeIdentity = PhysicalDiskHandle.DescribeIdentity(disk);
            CachePolicy policy = CachePolicy.For(null, config);
            config.RuntimePolicy = policy;
            config.JournalDirective = JournalDirective.None;
            config.RuntimeJournalVolumes = JournalLocator.CandidateVolumes(_config);
            config.RuntimeJournalCacheDirectories = new List<string>(_config.RuntimeJournalCacheDirectories);
            LogService.DebugFile(
                $"双模式解析：磁盘 {disk.DiskNumber}（{disk.Model}）identity=[{modeIdentity}] " +
                $"强制安全模式 Mode={policy.Mode} Write={policy.Write} " +
                $"Journal={policy.JournalEnabled} Window={policy.DeferredWindowMs}ms " +
                $"L2={(config.EnableSsdCache ? "on" : "off")}");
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
        /// <returns>true = 可以继续启动；false = 用户选择中止</returns>
        private bool ConfirmL2LedgerUnused(DiskConfig config, PhysicalDiskInfo target)
        {
            if (config.EnableSsdCache) return true;   // 本次用 L2，账本归引擎自己管

            List<L2CacheInfo> owned = new();
            try
            {
                owned = SsdCacheService.FindCacheDirectoriesForDisk(
                    _config, BlockSourceInfo.FromDisk(target, target.IsOnline));
            }
            catch
            {
                return true;   // 看一眼失败一律当作"没有可用的 L2"，不拦启动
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
            bool invalidated = false;
            foreach (L2CacheInfo cache in trusted)
            {
                if (SsdCacheService.InvalidateLedgerAt(cache.Directory)) invalidated = true;
            }
            if (invalidated) Log(Locale.T("main.log.l2UnusedLedgerInvalidated"));
            return true;
        }

        /// <summary>
        /// 【L2 启动前预检】**唯一一处**判定并询问"要不要清掉 L2 账本"的地方。
        ///
        /// 为什么全部集中在这里（见 AGENTS.md §2.3 的职责边界）：**引擎只负责加速**，任何"要用户先拍板"
        /// 的事都由 UI 在**脱机之前**问完——用户中止或这里报错时，系统状态一点没动。引擎那边因此不再返回
        /// 任何"要你去问"的结果；它在装载期遇到不自洽会**直接报错终止**（不再静默重建）。
        ///
        /// 口径（减法版，只按基础判据）：
        /// ① 账本格式 / 完整性 / 归属盘不符 / 块大小不符 / 槽数（容量）与本次配置不符 → 清空重建 或 中止；
        /// ② 账本脏 / 失效、或盘启动时联机 → 不可采信 → 清空重建 或 中止（不再读 SMART 计数，也没有风险绕过）；
        /// ③ 容量超过缓存卷可用空间 → 阻止启动。
        /// 每一步选"清空"都 = **删掉账本文件**（引擎随后会新建一份空的）。
        /// </summary>
        /// <param name="source">目标块源（本机这块盘）——设备身份探测要用</param>
        /// <param name="disk">本地这块盘的快照（用于文案）</param>
        /// <returns>true = 可以继续启动；false = 用户中止或预检失败</returns>
        private bool PrepareL2BeforeStart(DiskConfig config, BlockSourceInfo source, PhysicalDiskInfo disk)
        {
            try
            {
                // 所有"清空"类提示都要**精确到盘**，并统一走 DiskText
                string diskText = DiskText.Full(disk);

                if (!config.EnableSsdCache || string.IsNullOrWhiteSpace(config.SsdCachePath)) return true;

                // ① 账本状态（不读内容、只读头部）：没有账本 ⇒ 引擎会新建一份空的
                if (!SsdCacheService.TryReadLedgerStatus(config, out L2LedgerProbe probe)) return true;

                if (probe.Status == L2LedgerStatus.NoLedger) return true;

                if (probe.Status == L2LedgerStatus.Incompatible)
                {
                    return HandleUnsuitableLedger(config, diskText, "main.msg.l2LedgerIncompatible");
                }

                if (probe.Status == L2LedgerStatus.Corrupt)
                {
                    return HandleUnsuitableLedger(config, diskText, "main.msg.l2LedgerCorrupt");
                }

                // 容器不属于这块盘（目录被复用 / 换了盘）⇒ 同样只能清空
                long expectedIdentity = SsdCacheService.ComputeIdentity(source);
                if (probe.OwnerIdentity != expectedIdentity)
                {
                    LogService.DebugFile(
                        $"L2 预检：缓存目录归属 0x{probe.OwnerIdentity:X16} 与当前盘 0x{expectedIdentity:X16} 不符");
                    return HandleUnsuitableLedger(config, diskText, "main.msg.l2LedgerCorrupt");
                }

                // 块大小必须与容器一致；不一致只能清空重建或中止。
                if (!HandleBlockSizeMismatch(config, diskText)) return false;

                // 容量（槽数）必须与容器头一致；本版本不保留缩放，改过上限就是清空重建。
                if (!HandleSlotCountMismatch(config, diskText)) return false;

                // ② 可信判据：账本干净（上次正常关服）且盘原本脱机，缺一不可。
                string? untrustedKey = null;
                if (probe.Status == L2LedgerStatus.Dirty) untrustedKey = "main.msg.l2LedgerDirty";
                else if (probe.Status == L2LedgerStatus.Stale) untrustedKey = "main.msg.l2LedgerStale";
                else if (probe.Status != L2LedgerStatus.Clean) untrustedKey = "main.msg.l2LedgerCorrupt";
                else if (source.WasOnline) untrustedKey = "main.msg.l2LedgerOnline";

                if (untrustedKey != null)
                {
                    return HandleUntrustedLedger(config, diskText, untrustedKey);
                }

                // ③ 超过缓存盘可用空间了吗
                return ConfirmCapacityChange(config, diskText);
            }
            catch (Exception ex)
            {
                // 约定：不静默。预检本身出意外 ⇒ **报错中止**（并告诉用户从哪手动清掉）
                Log(Locale.T("main.log.l2PreflightFailed", ex.Message));
                Dialogs.Fail(this, Locale.T("dialog.fail.l2Preflight"), Locale.T("main.msg.l2PreflightFailed", ex.Message));
                return false;
            }
        }

        /// <summary>账本不可采信（脏 / 失效 / 盘原本联机）：只能「清空重建 / 中止」。</summary>
        private bool HandleUntrustedLedger(DiskConfig config, string diskText, string reasonKey)
        {
            int choice = Dialogs.Choose(this, Locale.T("dialog.l2NeedsHandle"),
                Locale.T(reasonKey, diskText),
                Locale.T("l2.choose.clearAndStart"), Locale.T("l2.choose.abort"));
            if (choice != 0)
            {
                Log(Locale.T("main.log.abortedL2Ledger"));
                return false;
            }

            Log(Locale.T("main.log.l2Cleared", Locale.T(reasonKey, diskText)));
            return ClearLedgerForStart(config);
        }

        /// <summary>账本格式不兼容 / 损坏：只能「清空重建 / 中止」。</summary>
        private bool HandleUnsuitableLedger(DiskConfig config, string diskText, string reasonKey)
        {
            int choice = Dialogs.Choose(this, Locale.T("dialog.l2NeedsHandle"),
                Locale.T(reasonKey, diskText),
                Locale.T("l2.choose.clearAndStart"), Locale.T("l2.choose.abort"));
            if (choice != 0)
            {
                Log(Locale.T("main.log.abortedL2Ledger"));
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
            if (L2Maintenance.TryClear(cache, out string error)) return true;

            Dialogs.Fail(this, Locale.T("dialog.l2Mismatch"), error);
            return false;
        }

        /// <summary>
        /// 块大小与盘上容器不一致时（手改 config.json / 搬过目录 / 回滚旧版本）询问「清空重建 / 中止」。
        /// 返回 true = 可以继续（没有容器 / 没有冲突 / 用户选择清空并已删掉）；false = 用户中止。
        /// </summary>
        private bool HandleBlockSizeMismatch(DiskConfig config, string diskText)
        {
            if (!config.EnableSsdCache || string.IsNullOrWhiteSpace(config.SsdCachePath)) return true;
            if (config.RuntimeGeometry is not { } geometry) return true;
            if (!SsdCacheService.TryPeekContainerSlotCount(config, out _, out int storedBlockBytes)) return true;
            if (storedBlockBytes <= 0 || storedBlockBytes == geometry.BlockSize) return true;

            int choice = Dialogs.Choose(this, Locale.T("dialog.l2BlockMismatch"),
                Locale.T("main.msg.l2BlockMismatch", diskText, storedBlockBytes, geometry.BlockSize),
                Locale.T("l2.choose.clearAndStart"), Locale.T("l2.choose.abort"));
            if (choice != 0)
            {
                Log(Locale.T("main.log.abortedL2Ledger"));
                return false;
            }

            Log(Locale.T("main.log.l2Cleared", Locale.T("main.reason.mismatchUserReset")));
            return ClearLedgerForStart(config);
        }

        /// <summary>
        /// 容器头的槽数（容量）与本次配置不同：本版本不保留缩放，只能「清空重建 / 中止」。
        /// 返回 true = 没有容器 / 槽数一致 / 用户选择清空并已删掉；false = 用户中止。
        /// </summary>
        private bool HandleSlotCountMismatch(DiskConfig config, string diskText)
        {
            if (!config.EnableSsdCache || string.IsNullOrWhiteSpace(config.SsdCachePath)) return true;
            if (config.RuntimeGeometry is not { } geometry) return true;

            int effectiveSlots = SsdCacheService.ComputeSlotCountFor(config);
            if (effectiveSlots <= 0) return true;
            if (!SsdCacheService.TryPeekContainerSlotCount(config, out int storedSlots, out _)) return true;
            if (storedSlots <= 0 || storedSlots == effectiveSlots) return true;

            string storedText = CapacityText(storedSlots, geometry);
            string effectiveText = CapacityText(effectiveSlots, geometry);
            int choice = Dialogs.Choose(this, Locale.T("dialog.l2CapacityChanged"),
                Locale.T("main.msg.l2CapacityChanged", diskText, storedText, effectiveText),
                Locale.T("l2.choose.clearAndStart"), Locale.T("l2.choose.abort"));
            if (choice != 0)
            {
                Log(Locale.T("main.log.abortedL2Ledger"));
                return false;
            }

            Log(Locale.T("main.log.l2Cleared", Locale.T("main.reason.capacityChanged")));
            return ClearLedgerForStart(config);
        }

        /// <summary>
        /// 【容量检查】启动前预检的最后一步：**容量超过缓存盘可用空间** ⇒ **阻止启动**，
        /// 提示该卷最多还能用多少（不再静默夹取）。
        /// </summary>
        /// <returns>true = 可以继续启动；false = 容量超限</returns>
        private bool ConfirmCapacityChange(DiskConfig config, string diskText)
        {
            if (!config.EnableSsdCache) return true;                    // 本次不用 L2：没有容量可谈
            if (config.RuntimeGeometry is not { } geometry) return true; // 未解析（没有 L2 条目）：不做本地容量预检

            int configuredSlots = SsdCacheService.ConfiguredSlotCountFor(config);   // 标称（不夹取）
            int effectiveSlots = SsdCacheService.ComputeSlotCountFor(config);       // 实际（可用空间上限）
            if (configuredSlots <= 0 || effectiveSlots <= 0) return true;

            string configuredText = CapacityText(configuredSlots, geometry);
            string effectiveText = CapacityText(effectiveSlots, geometry);
            string reserveText = ServiceConstants.FormatBytes(SsdCacheService.KeepFreeBytes);

            // 超限：**阻止启动**，让用户去「L2 管理」把上限调小——不再替用户静默夹取。
            if (effectiveSlots < configuredSlots)
            {
                Dialogs.Notice(this, Locale.T("dialog.l2OverCapacity"),
                    Locale.T("main.msg.l2OverCapacity", configuredText, effectiveText, reserveText));
                Log(Locale.T("main.log.l2OverCapacity", configuredText, effectiveText));
                return false;
            }

            return true;
        }

        /// <summary>槽数 → 容量文本（附槽数）；容量按该会话的实际块大小折算</summary>
        private static string CapacityText(int slots, BlockGeometry geometry)
            => $"{ServiceConstants.FormatBytes((long)slots * geometry.BlockSize)}（{slots:N0} 槽）";

        /// <summary>
        /// 启动（本地形态）。**L2 账本的一切已经在 <see cref="PrepareL2BeforeStart"/> 里问完了**，
        /// 所以这里只剩"起引擎 + 处理返回值"——引擎不再返回任何"要你去问用户"的结果（见 AGENTS.md §2.3）。
        ///
        /// **不弹窗**：失败原因交给启动编排层聚合（见 <see cref="StartSingleAsync"/>）；
        /// 真异常（例如 L2 初始化失败、克隆盘检查不通过）直接上抛，由编排层按类型分流。
        /// </summary>
        private async Task<(bool ok, string failure)> StartTargetCore(
            TargetService engine, PhysicalDiskInfo target)
        {
            EngineResult result = await Task.Run(() => engine.Start(target));
            if (result.Ok) return (true, string.Empty);

            // Rejected：预期内的拒绝（选错盘 / 参数不对）
            Log(Locale.T("main.log.startFailed", result.Message));
            return (false, result.Message);
        }

        /// <summary>整套重试前等多久（毫秒）：既让刚建立的 iSCSI 会话稳定下来，也让系统把设备栈收拾干净</summary>
        private const int CloneRetryDelayMs = 1000;

        /// <summary>
        /// <c>ISDSC_DEVICE_BUSY_ON_SESSION</c>：Windows 拒绝登出，因为这块设备上还有程序打开着文件。
        /// 这是 Windows 的保护，不是 iSCSI 会话坏了；遇到它才值得去扫“到底是谁占着”。
        /// </summary>
        private const uint IscsiDeviceBusyOnSession = 0xEFFF0040;

        /// <summary>停止加速最多试几次（每次之间等 <see cref="CloneRetryDelayMs"/>）</summary>
        private const int CloneRetryStopAttempts = 3;

        /// <summary>
        /// 停止加速（带重试）：**最多试 <see cref="CloneRetryStopAttempts"/> 次**，每次之间等 1 秒。
        ///
        /// 为什么要试多次：刚建立起来的 iSCSI 会话**没法立刻登出**（实测第一次 Stop 会被"还有 iSCSI 连接挂着"
        /// 拒掉）。<c>Disconnect</c> 本身是幂等的（登出没成功就留着会话，下次调用再试），所以这里只要按节拍
        /// 把"再试一次"做够次数，登出通常在下一次就成功了。
        /// </summary>
        /// <param name="verifyVolumes">
        /// 是否跑 W8.0 的"克隆卷写空确认"。**启动失败清理传 false**：那时用户还没开始用这块盘，
        /// 清理不能被"卷上还在写"挡住（否则"全成或全不成"会退化成"停不下来"）。
        /// </param>
        /// <returns>停下来了返回 (true, 空串)；否则 (false, 最后一次错误)</returns>
        private async Task<(bool ok, string error)> StopEngineWithRetryAsync(TargetService engine,
            bool verifyVolumes = true)
        {
            string error = string.Empty;
            for (int attempt = 1; attempt <= CloneRetryStopAttempts; attempt++)
            {
                EngineResult stopped = await Task.Run(() => engine.Stop(verifyVolumes));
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
                Session? session = _session;
                if (session == null || !session.Engine.IsRunning) return;

                Log(Locale.T("main.log.stopChecking", DiskText.Short(session.Disk.DiskNumber)));

                EngineResult stopped = await Task.Run(() => session.Engine.Stop());
                if (!stopped.Ok)
                {
                    string failure = DescribeStopFailure(stopped);
                    Log(Locale.T("main.log.stopFailedWithDisk",
                        DiskText.Full(session.Disk, forceOffline: true), failure));
                    bool forced = await HandleStopFailureAsync(session, stopped);
                    if (forced)
                    {
                        _session = null;
                        Log(Locale.T("main.log.releaseDiskHint"));
                    }
                    return;
                }

                if (session.Engine.LastStopFlushMs > 0)
                {
                    Log(Locale.T("main.log.stopQuiet", DiskText.Short(session.Disk.DiskNumber),
                        session.Engine.LastStopFlushMs));
                }
                Log(Locale.T("main.log.stopLedger", DiskText.Full(session.Disk, forceOffline: true),
                    LedgerText(session.Engine.LastLedgerCommit)));
                _session = null;
                bool anyLeftOffline;
                if (session.Config.EnableSsdCache)
                {
                    anyLeftOffline = true;
                    Log(Locale.T("main.log.stoppedDiskOffline", DiskText.Short(session.Disk.DiskNumber)));
                }
                else
                {
                    // 没用 L2：停止成功就还给系统（只试一次；失败只落主界面日志）。
                    int diskNumber = session.Disk.DiskNumber;
                    string onlineError = string.Empty;
                    bool online = await Task.Run(() =>
                        session.Engine.TryReonlineDisk(diskNumber, out onlineError));
                    anyLeftOffline = !online;
                    if (online)
                    {
                        Log(Locale.T("main.log.stoppedDiskAutoOnline", DiskText.Short(diskNumber)));
                    }
                    else
                    {
                        Log(Locale.T("main.log.stoppedDiskAutoOnlineFailed", DiskText.Short(diskNumber), onlineError));
                    }
                }

                if (anyLeftOffline) Log(Locale.T("main.log.releaseDiskHint"));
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
            }
        }

        /// <summary>
        /// 停止失败后的三分支：<c>检查占用</c> / <c>强制停止</c> / <c>确认</c>（最右 = 什么都不做）。
        ///
        /// 返回 <c>true</c> = 用户选了强制停止且执行成功（调用方据此把会话移出并记"保持脱机"）。
        /// 关闭对话框（X / Esc）等同「确认」：会话继续运行，盘还在加速。
        /// </summary>
        private async Task<bool> HandleStopFailureAsync(Session session, EngineResult failed)
        {
            string reason = DescribeStopFailure(failed);

            // 0xEFFF0040 = Windows 说"设备还在使用"。先扫一次是谁打开着克隆盘上的文件：
            // 进程名既写诊断日志，也塞进分支框，用户不用再点「检查占用」猜。
            string holders = string.Empty;
            if (failed.FailureKind == StopFailureKind.InitiatorLogoutFailed &&
                failed.LogoutRc == IscsiDeviceBusyOnSession)
            {
                Log(Locale.T("main.log.stopOccupancyScan"));
                holders = await DescribeCloneOccupantsAsync(session);
            }

            string head = Dialogs.DiskLine(DiskText.Full(session.Disk, forceOffline: true), reason);
            if (holders.Length > 0) head += "\r\n" + holders;

            // W8.0：卷还没写完 / 写不完时，「强制停止」会丢掉尚未写进盘的数据——必须在用户选之前说清楚。
            if (failed.FailureKind == StopFailureKind.VolumeBusy)
            {
                head += "\r\n" + Locale.T("stop.fail.volumeBusyForceWarn");
            }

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
                    : session.Disk.DiskNumber;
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

            _session = null;
            Log(Locale.T("main.log.stopForced", DiskText.Full(session.Disk, forceOffline: true),
                LedgerText(session.Engine.LastLedgerCommit)));
            return true;
        }

        /// <summary>
        /// 停止失败（设备忙）时扫一次克隆盘：把"谁打开着这块盘上的文件"写进诊断日志，
        /// 并把最多 3 个进程名交给分支框。3 秒拿不到就放弃，绝不拖住停止失败的提示。
        ///
        /// 只做诊断：不关任何进程、不改任何系统状态——真正让盘"空出来"只能由用户关程序。
        /// </summary>
        private async Task<string> DescribeCloneOccupantsAsync(Session session)
        {
            int cloneDisk = session.Engine.CloneDiskNumbers.Count > 0
                ? session.Engine.CloneDiskNumbers[0]
                : -1;
            if (cloneDisk < 0) return string.Empty;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            OccupancyScanResult? scan = null;
            try
            {
                // includeSelf=true：如果是本程序自己的句柄，也要在诊断里现形；UI 展示时再过滤掉。
                scan = await Task.Run(() => VolumeOccupancy.Scan(cloneDisk, null, cts.Token, includeSelf: true),
                    cts.Token);
            }
            catch (OperationCanceledException)
            {
                LogService.DebugFile($"停止占用诊断：扫描磁盘 {cloneDisk} 超时（3 秒）");
                return string.Empty;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"停止占用诊断：扫描磁盘 {cloneDisk} 失败（{ex.GetType().Name}）：{ex.Message}");
                return string.Empty;
            }

            if (scan == null) return string.Empty;
            if (scan.Processes.Count == 0)
            {
                string detail = string.IsNullOrEmpty(scan.Error) ? string.Empty : $"（{scan.Error}）";
                LogService.DebugFile($"停止占用诊断：磁盘 {cloneDisk} 上未发现打开文件的进程{detail}");
                return Locale.T("stop.fail.deviceBusyNoHolder");
            }

            int selfPid = Environment.ProcessId;
            var display = new List<string>();
            var logParts = new List<string>();
            foreach (OccupantInfo occupant in scan.Processes)
            {
                bool isSelf = occupant.Pids.Contains(selfPid);
                string paths = string.Join("；", occupant.Paths.Keys.Take(3));
                string suffix = paths.Length == 0 ? string.Empty : $"：{paths}";
                logParts.Add($"{occupant.Name}（PID {string.Join("/", occupant.Pids)}，" +
                             $"{occupant.HandleCount} 句柄{suffix}）" + (isSelf ? "（本程序）" : string.Empty));

                if (isSelf) continue;
                string pid = occupant.Pids.Count > 0 ? occupant.Pids[0].ToString() : "?";
                if (display.Count < 3) display.Add($"{occupant.Name}（PID {pid}）");
            }

            // 把扫描口径也落盘：不可读进程/句柄说明“没扫到”可能只是权限不够，不是真的没人占用。
            LogService.DebugFile($"停止占用诊断：磁盘 {cloneDisk} 扫描 {scan.ScannedProcesses} 个进程，" +
                                 $"不可读进程 {scan.UnreadableProcesses}，不可读句柄 {scan.UnreadableHandles}" +
                                 (scan.Cancelled ? "（已取消）" : string.Empty) +
                                 $"，占用者 {scan.Processes.Count} 个：{string.Join("、", logParts)}");

            if (display.Count == 0)
            {
                return scan.Processes.Count == 0
                    ? Locale.T("stop.fail.deviceBusyNoHolder")
                    : Locale.T("stop.fail.deviceBusySelfOnly");
            }
            return Locale.T("stop.fail.deviceBusyHolders", string.Join("、", display));
        }

        /// <summary>把停止失败的原因翻成一句可读的话（分支框正文用）</summary>
        private static string DescribeStopFailure(EngineResult failed)
        {
            return failed.FailureKind switch
            {
                StopFailureKind.InitiatorLogoutFailed when failed.LogoutRc == IscsiDeviceBusyOnSession =>
                    Locale.T("stop.fail.deviceBusyDetail"),
                StopFailureKind.InitiatorLogoutFailed =>
                    Locale.T("stop.fail.logoutDetail", failed.LogoutRc),
                StopFailureKind.ExternalConnections =>
                    Locale.T("stop.fail.connectionsDetail", failed.Connections),
                StopFailureKind.InFlightBusy => Locale.T("stop.fail.inflightDetail"),
                // W8.0：原因里已经带着"哪块盘 / 多快 / 为什么"，界面不必再翻一遍
                StopFailureKind.VolumeBusy => failed.Message,
                _ => failed.Message,
            };
        }

        /// <summary>账本类型的中文说法（日志用）</summary>
        private static string LedgerText(LedgerCommit kind) => kind == LedgerCommit.Dirty
            ? Locale.T("stop.ledger.dirty")
            : Locale.T("stop.ledger.clean");

        /// <summary>
        /// 副标题：本地加速形态下的当前说法（见 后续待办.md 第一节的主界面表）。
        ///
        /// 主标题已移除，副标题直接占满窗体宽度并居中；位置只在真的变化时才写。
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

        /// <summary>状态栏：每秒读一次引擎快照（单进程直连）。</summary>
        private void RefreshStatus()
        {
            CacheStats? stats;
            try
            {
                stats = _session?.Engine.CreateSnapshot();
                if (stats != null) _lastStats = stats;
            }
            catch
            {
                // 读快照失败：用上一次成功的快照继续刷新（否则按钮文案、菜单置灰会整块停更）。
                stats = _lastStats;
            }

            bool anyRunning = IsAnyTargetRunning;
            bool sourceGuardFault = stats?.SourceGuardFaulted == true;
            lblTargetStatus.ForeColor = sourceGuardFault
                ? ThemeManager.Palette.DangerText
                : ThemeManager.Palette.TextPrimary;

            设置ToolStripMenuItem.Enabled = !anyRunning && !HasTargetWork;

            // 「重新联机源盘」同样只在非运行时可点：运行中那块盘是本程序的块源，联机 = 同签名双盘 + 双写
            _reonlineMenuItem.Enabled = !anyRunning && !HasTargetWork;

            lblModeStatus.Text = BuildModeStatusText();

            if (HasTargetWork)
            {
                btnStartStop.Enabled = false;
                btnStartStop.Text = Locale.T(_targetOperationPending && _targetOperationStarting
                    ? "main.button.starting" : "main.button.stopping");
                lblTargetStatus.Text = IsAnyTargetStopping ? Locale.T("engine.stop.pending") : btnStartStop.Text;
                return;
            }

            // 本地加速（唯一形态）
            SetSubtitle(Locale.T("main.subtitle.local"));
            btnStartStop.Enabled = true;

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
                lblTargetStatus.Text = sourceGuardFault
                    ? stats.SourceGuardMessage
                    : Locale.T("main.status.iscsiListening", stats.ListenEndpoint, linkState);
                btnStartStop.Text = Locale.T("main.button.stop");
            }
            else
            {
                lblTargetStatus.Text = Locale.T("main.status.iscsiNotListening");
                btnStartStop.Text = Locale.T("main.button.start");
            }
        }

        #endregion

        /// <summary>状态栏右侧：运行中按会话策略显示“安全 / 极速”；无会话 = 未加速。</summary>
        private string BuildModeStatusText()
        {
            int safe = 0;
            int speed = 0;
            if (_session != null)
            {
                CacheMode mode = _session.Config.RuntimePolicy?.Mode ?? CacheMode.Safe;
                if (mode == CacheMode.Speed) speed++;
                else safe++;
            }

            string text = safe + speed == 0
                ? Locale.T("mode.status.none")
                : Locale.T("mode.status.running", safe, speed);

            CacheStats? stats = _lastStats;
            if (stats?.PreheatActive == true && stats.PreheatTotalBlocks > 0)
            {
                int percent = (int)Math.Clamp(
                    (long)stats.PreheatDoneBlocks * 100 / stats.PreheatTotalBlocks, 0, 100);
                text += Locale.T("mode.status.preheat", percent);
            }
            if (stats?.WriteBackEnabled == true && stats.PendingWriteBlocks > 0)
            {
                text += Locale.T("mode.status.writeBack", stats.PendingWriteBlocks);
            }
            return text;
        }

        /// <summary>
        /// 目标起来后给用户一句话：盘已自动挂上（登录失败已在引擎里按启动失败处理，走不到这里），
        /// 并补一句位置说明：盘不会出现在系统「网络」位置。
        /// </summary>
        private void LogAutoMountResult(TargetService engine)
        {
            _ = engine;
            Log(Locale.T("main.log.iscsiAutoMounted"));
            Log(Locale.T("main.log.diskPlacementHint"));
        }

        private void Log(string message)
        {
            if (txtLog.InvokeRequired)
            {
                // **必须异步**（BeginInvoke 而非 Invoke）：日志的调用方有 iSCSI 目标端的登录线程——
                // 它在登录握手中间回调（Target_OnAuthorizationRequest → OnInitiatorConnected → 这里），
                // 而"启动加速"是同步跑在 UI 线程上的：UI 线程正卡在 LoginIScsiTargetW 等登录应答。
                // 用同步 Invoke 会让登录线程等 UI 线程、UI 线程等登录应答 —— 双向死锁，
                // 直到发起端内部登录超时（rc=0xEFFF0012）才解开（现象：卡很久 + 看不到盘）。
                txtLog.BeginInvoke(new Action<string>(Log), message);
                return;
            }

            // 日志框是**普通 TextBox**：它只认 \r\n 为换行，单独一个 \n 会被吞掉（文字挤在一行）。
            // 而语言字典里的多行文案写作 "\n"（JSON 转义），所以在这里统一归一化到 Environment.NewLine。
            string normalized = message.Replace("\r\n", "\n").Replace('\r', '\n')
                                       .Replace("\n", Environment.NewLine);
            txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {normalized}{Environment.NewLine}");
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // 加速期间**关闭主窗口 = 缩到托盘**（不退出）：程序与加速都继续跑，窗口只是藏起来，
            // 这样"手滑关掉"再也不会把盘留在脱机状态。
            // 真正退出的路径只有一条：**先点「停止加速」，再关窗口**（那时 IsRunning 为假，走正常关闭）。
            if (e.CloseReason == CloseReason.UserClosing && (IsAnyTargetRunning || HasTargetWork))
            {
                e.Cancel = true;
                _tray.Visible = true;
                Hide();
                return;
            }

            _statusTimer.Stop();   // 先停状态节拍，避免收尾途中排队的刷新读到已释放的引擎对象

            base.OnFormClosing(e);
        }

        /// <summary>把主窗口从托盘叫回来（单击托盘图标；或第二个实例请我们到前台）</summary>
        private void RestoreFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            _tray.Visible = false;   // 窗口回到屏幕上，通知区图标随即撤掉
            Activate();
            BringToFront();
            // Activate/BringToFront 对一个"后台进程"未必真能把窗口提到最前（Windows 的前台抢占限制），
            // 再补一次 SetForegroundWindow——第二个实例已经用 AllowSetForegroundWindow 替我们预授权了。
            SetForegroundWindow(Handle);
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
            _tray.Dispose();   // Dispose 会一并把图标从通知区撤掉：进程退出后不该残留一个点不动的死图标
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
