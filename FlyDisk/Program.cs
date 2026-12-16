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
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk
{
    internal static class Program
    {
        /// <summary>
        /// 单实例互斥体名。**刻意是一个与 exe 路径无关的常量**——所以"把 exe 复制/下载成两份、
        /// 分别双击"也会被认成同一个程序。这正是要的：两份各跑一份会撞 iSCSI 的 3260 端口、
        /// L2 的 cache.lock 与目标盘独占，只会留下更难懂的报错。
        ///
        /// 不带 <c>Global\</c> 前缀 ⇒ 作用域是**当前登录会话**：同一台机器上另一个用户各跑一份是允许的
        /// （两人各用各的盘，本就不该互相打断）。
        /// </summary>
        private const string SingleInstanceMutexName = "FlyDisk.SingleInstance";

        /// <summary>
        /// 自定义窗口消息：第二个实例用它请已有实例把主窗口叫到前台（见 <c>Form1.WndProc</c>）。
        /// 用 <see cref="RegisterWindowMessage"/> 取 id，保证只有本程序认识这条消息。
        /// </summary>
        internal static readonly uint ActivateWindowMessage = RegisterWindowMessage("FlyDisk.ActivateMainWindow");

        private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
        /// <summary><c>AllowSetForegroundWindow</c> 的 <c>ASFW_ANY</c>：允许任何进程接下来抢前台</summary>
        private const int ASFW_ANY = -1;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string message);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // 顶层兜底：覆盖异常事件注册之前、以及 Application.Run 之外抛出的异常。
            // 绝不能让启动阶段（尤其 UI 初始化）的异常静默带走进程——本程序会接管整块物理盘，
            // 用户至少需要一份 crash.log / debug-security.log 和一条明确的错误提示。
            try
            {
                Run();
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                ReportCrash(ex);
            }
        }

        private static void Run()
        {
            // 高 DPI：**必须在创建任何窗口之前**。PerMonitorV2 才能让窗口在 100%→200% 的
            // 不同缩放显示器之间移动时逐屏重排；SystemAware 会被系统位图拉伸，字必然发虚/被裁。
            // csproj 的 <ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode> 会让下面的
            // ApplicationConfiguration.Initialize() 再设一次；重复调用是幂等的（返回 false 表示已生效）。
            if (!Application.SetHighDpiMode(HighDpiMode.PerMonitorV2))
            {
                // 返回 false = 同一模式已经设置过（正常路径：csproj 属性优先生效）。
                // 真正要注意的是"根本没设成 PerMonitorV2"，那需要在清单/项目属性里查，而不是在这里重试。
                LogService.DebugFile("高 DPI：SetHighDpiMode(PerMonitorV2) 返回 false（模式已由项目属性/系统设定，属正常）。");
            }

            // 单实例：已经有本程序在跑（**不管它是哪个路径下的 exe**）⇒ 请它把主窗口叫到前台，
            // 本进程什么都不做直接退出。放在所有初始化之前——第二个实例不该碰配置、日志或任何盘。
            using var singleInstance = new Mutex(initiallyOwned: false, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                // 先给"下一个抢前台的调用者"预授权：否则已有实例作为后台进程调 SetForegroundWindow
                // 只会闪一下任务栏、窗口不会真到前面来（Windows 的前台抢占限制）。
                AllowSetForegroundWindow(ASFW_ANY);
                PostMessage(HWND_BROADCAST, ActivateWindowMessage, IntPtr.Zero, IntPtr.Zero);
                return;
            }

            ApplicationConfiguration.Initialize();

            // 兜底：本程序占着用户的整块盘（脱机 + 独占），一旦有未捕获异常带着进程死掉，
            // 那块盘就留在"看不见"的状态里。所以要把异常留痕并明确告知恢复路径，而不是静默退出。
            // **必须在 UIThemeHelper.Initialize() 之前**：WinForms 规定线程上一旦创建过窗口句柄，
            // 就不能再改异常模式；而 UIThemeHelper 的全局字体/AntdUI 初始化在部分机器上会提前建出
            // 窗口句柄（2026-12-17 实测本机必现，导致 SetUnhandledExceptionMode 在启动阶段抛异常）。
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => ReportCrash(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ReportCrash(e.ExceptionObject as Exception);

            // AntdUI 美化副本的全局外观：默认字体 + AntdUI 深浅色 / 字体。
            // **必须在任何窗体/控件创建之前**（WarningForm 也在后面才建）。
            // 注意：这里只走 AntdUI.Config.IsDark，不调用 Application.SetColorMode，
            // 否则原生控件颜色会和 AntdUI 主题打架（见 UIThemeHelper.cs）。
            UIThemeHelper.Initialize();

            // 启动版权/授权声明（GPL 建议交互式程序启动时给出提示；本程序不弹窗，改为写诊断日志，
            // 见 THIRD-PARTY-NOTICES.md 第六节）。放在最前，保证每次运行开头都有一份、且不依赖后续初始化是否成功。
            LogService.DebugFile("FlyDisk - Copyright (C) 2026 youke1686 (https://github.com/youke1686)");
            LogService.DebugFile("FlyDisk is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version.");
            LogService.DebugFile("FlyDisk is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU General Public License for more details.");
            LogService.DebugFile("You should have received a copy of the GNU General Public License along with FlyDisk.  If not, see <https://www.gnu.org/licenses/>.");

            // 32 位进程警示：L1 的非托管池受 32 位地址空间限制（约 4GB，**与物理内存水位无关**），
            // 会过早撞上"无法分配新的 Slab" ⇒ 性能骤降。发布配置一旦退回 win-x86（32 位，别被名字骗了：
            // x86 = 32 位、x64 才是 64 位）就会踩到，这里在诊断日志里留痕，便于排查。
            // 主界面另有一条同样的警示，见 Form1_Load。
            if (!Environment.Is64BitProcess)
            {
                LogService.DebugFile(
                    "警告：当前以 32 位进程运行。L1 非托管内存受 32 位地址空间限制（约 4GB，与物理内存无关），" +
                    "会过早出现“无法分配新的 Slab”导致性能骤降。请改用 64 位发布：RID 用 win-x64（win-x86 是 32 位）。");
            }

            // 帮助文档：把嵌进 exe 的那份写一份到数据目录（每次启动覆盖写，保证与当前版本一致，见 HelpDocument）。
            HelpDocument.EnsureExtracted();

            // 语言：**只在首次打开时**按系统语言检测一次，结果写入配置，之后以配置为准（见 后续待办.md 第八节第 8 条）。
            // 必须赶在任何窗体构造之前定下来——窗体是在构造时取词的。
            DiskConfig config = ConfigService.Load();
            AppState state = StateService.Load();
            StateService.ApplySnapshots(config, state);
            JournalLocator.PopulateRuntimeVolumes(config, state);
            if (ConfigService.LastResetReason.Length > 0)
            {
                LogService.DebugFile($"config.json 已出厂重置：{ConfigService.LastResetReason}（旧文件保留为 config.json.old）");
            }
            if (StateService.LastResetReason.Length > 0)
            {
                LogService.DebugFile($"state.json 已重置：{StateService.LastResetReason}（旧文件保留为 state.json.old）");
            }
            if (string.IsNullOrWhiteSpace(config.Language))
            {
                config.Language = Locale.DetectSystemLanguage();
                ConfigService.Save(config, out _);   // 写失败也无妨：下次启动再检测一次
            }
            Locale.SetLanguage(config.Language);

            // 外观模式（system/light/dark）：配置读出来后、任何窗体构造之前生效。
            // 旧配置没有字段 ⇒ system；未知值归一化后写回。
            string themeMode = ThemeManager.NormalizeThemeMode(config.ThemeMode);
            if (!string.Equals(config.ThemeMode, themeMode, StringComparison.Ordinal))
            {
                config.ThemeMode = themeMode;
                ConfigService.Save(config, out _);
            }
            UIThemeHelper.ApplyThemeMode(themeMode);

            // 桌面快捷方式图标：用户在**自己桌面**放了指向本 exe 的快捷方式时，把图标换成当前主题那枚
            // （没有就什么都不做，快捷方式由用户自建）。要主题先定下来才知道用哪枚，故放在 ApplyThemeMode 之后。
            ShortcutIcon.Update();

            // 出厂重置必须让用户看见：不能静默把配置 / 状态清掉
            if (ConfigService.LastResetReason.Length > 0 || StateService.LastResetReason.Length > 0)
            {
                string details = string.Empty;
                if (ConfigService.LastResetReason.Length > 0)
                {
                    details += Locale.T("main.msg.factoryResetConfig", ConfigService.LastResetReason) + "\r\n";
                }
                if (StateService.LastResetReason.Length > 0)
                {
                    details += Locale.T("main.msg.factoryResetState", StateService.LastResetReason);
                }
                Dialogs.Notice(null, Locale.T("dialog.factoryReset"),
                   Locale.T("main.msg.factoryReset", details.TrimEnd()));
            }
            else if (ConfigService.LastMigrationNotice.Length > 0)
            {
                LogService.DebugFile(ConfigService.LastMigrationNotice);
                Dialogs.Notice(null, Locale.T("dialog.configUpgraded"),
                    Locale.T("main.msg.configUpgraded"));
            }

            // 首次打开：使用前风险确认。只有「同意并继续」才进入主界面；
            // 「不同意，退出」/ 关窗 = 直接退出，不触碰任何磁盘状态。
            if (!state.WarningAccepted)
            {
                using var warning = new WarningForm();
                if (warning.ShowDialog() != DialogResult.OK) return;
                state.WarningAccepted = true;
                StateService.Save(state, out _);   // 写失败只会在下次启动再问一次
            }

            // 隐藏的风险绕过开关：开启后首次启动必须确认；关掉再手动打开会重新确认。
            if (config.AllowRiskBypass)
            {
                if (!state.RiskBypassAccepted)
                {
                    using var risk = new RiskBypassForm();
                    if (risk.ShowDialog() != DialogResult.OK)
                    {
                        // 「恢复关闭」/ Esc / 关窗 = 把开关写回 false，最保守
                        config.AllowRiskBypass = false;
                        state.RiskBypassAccepted = false;
                        ConfigService.Save(config, out _);
                        StateService.Save(state, out _);
                    }
                    else
                    {
                        state.RiskBypassAccepted = true;
                        StateService.Save(state, out _);
                    }
                }
            }
            else if (state.RiskBypassAccepted)
            {
                state.RiskBypassAccepted = false;
                StateService.Save(state, out _);
            }

            // 旧布局 L2 缓存：新版不再支持、也不再迁移。启动时先问用户是否删除；
            // 选「否」= 直接退出（不在带着旧缓存的情况下继续跑）。
            if (!L2Manage.PromptRemoveLegacyCaches(config)) return;

            // 旧版本的 L2 账本格式：不迁移，直接问「清空 / 退出」。
            if (!L2Manage.PromptRemoveIncompatibleLedgers(config)) return;

            // 崩溃 / 强杀残留：上次进程被杀时，iSCSI 会话与发现门户还留在系统里。启动期幂等清理一次
            // （服务没在跑时内部直接跳过；任何失败都只记日志、不拦启动）。
            // 先把启动遮罩完整画出来，再构造主窗体：避免用户看到 Form1 的控件一块一块刷新。
            using var splash = new SplashForm();
            splash.SetStatus(Locale.T("splash.starting"));
            splash.Show();
            Application.DoEvents();

            IscsiInitiator.CleanupStale(config.TargetIqn, config.ListenAddress, config.ListenPort);
            splash.SetStatus(Locale.T("splash.loading"));

            var main = new Form1 { Opacity = 0 };
            main.Shown += (s, e) =>
            {
                // 先强制处理一次首帧，再开始淡入；遮罩仍然盖在上面，用户看不到半成品。
                try { main.Update(); } catch { /* 首帧失败不阻塞启动 */ }
                // 给主窗体首帧留 220ms，再用 200ms 交叉淡入；都由同一个动画时钟按真实时间驱动。
                DateTime shownAt = DateTime.UtcNow;
                IDisposable? fade = null;
                fade = UiAnimationClock.Shared.Subscribe(dt =>
                {
                    if (splash.IsDisposed)
                    {
                        fade?.Dispose();
                        return false;
                    }
                    double elapsedMs = (DateTime.UtcNow - shownAt).TotalMilliseconds;
                    double progress = Math.Clamp((elapsedMs - 220d) / 200d, 0d, 1d);
                    main.Opacity = progress;
                    splash.Opacity = 1d - progress;   // 交叉淡出，避免主窗体在遮罩周围先露一半
                    if (progress < 1d) return true;
                    fade?.Dispose();
                    if (!splash.IsDisposed) splash.Close();
                    main.Activate();
                    return false;
                });
            };
            main.FormClosed += (s, e) => { if (!splash.IsDisposed) splash.Close(); };

            Application.Run(main);
        }

        private static void ReportCrash(Exception? ex)
        {
            string text = ex?.ToString() ?? "未知异常";
            try
            {
                LogService.DebugFile($"崩溃：{text}");
            }
            catch
            {
                // LogService 内部已吞异常；这里再兜一层，保证崩溃报告本身不二次抛
            }
            try
            {
                Directory.CreateDirectory(ServiceConstants.DataDirectory);
                File.AppendAllText(Path.Combine(ServiceConstants.DataDirectory, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}{Environment.NewLine}");
            }
            catch
            {
                // 写不进崩溃日志也不能再抛（此时已经在异常处理里）
            }

            try
            {
                MessageBox.Show(
                    Locale.T("crash.body",
                        Path.Combine(ServiceConstants.DataDirectory, "crash.log"),
                        ex?.Message ?? string.Empty),
                    Locale.T("crash.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch
            {
                // 连 MessageBox 都弹不出来时也不能再抛（此时已经在异常处理里）
            }
        }
    }
}
