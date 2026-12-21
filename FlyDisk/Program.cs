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
        /// <param name="args">
        /// 命令行参数。用户手动双击启动时为空；计划任务 <c>\FlyDisk\AutoStart</c> 登录触发时会带
        /// <c>--autostart</c>（<see cref="AutoStartService.AutoStartSwitch"/>）：进入"自动等盘 + 自动加速"流程。
        /// </param>
        [STAThread]
        static void Main(string[] args)
        {
            // ===== 后台服务相关入口（必须在 UI / 单实例初始化之前分流）=====
            // --service：由 SCM 拉起，无界面引擎宿主（开机即跑，不等登录）
            if (Array.Exists(args, a => string.Equals(a, FlyDisk.Service.SvcConst.ServiceArg, StringComparison.OrdinalIgnoreCase)))
            {
                FlyDisk.Service.ServiceRuntime.RunAsService();
                return;
            }
            // --install-service / --uninstall-service：命令行安装/卸载（界面菜单走同一套 ServiceManager）
            if (Array.Exists(args, a => string.Equals(a, FlyDisk.Service.SvcConst.InstallArg, StringComparison.OrdinalIgnoreCase)))
            {
                RunServiceCli(install: true);
                return;
            }
            if (Array.Exists(args, a => string.Equals(a, FlyDisk.Service.SvcConst.UninstallArg, StringComparison.OrdinalIgnoreCase)))
            {
                RunServiceCli(install: false);
                return;
            }
            // --sync-tasks：按当前配置与服务安装状态同步登录计划任务（AutoStart / Tray），无界面、写完日志即退出
            if (Array.Exists(args, a => string.Equals(a, "--sync-tasks", StringComparison.OrdinalIgnoreCase)))
            {
                DiskConfig cfgs = ConfigService.Load();
                bool synced = AutoStartService.Ensure(cfgs.AutoStartEnabled, out string syncError);
                LogService.DebugFile("命令行同步登录任务：" + (synced ? "ok" : syncError));
                Environment.ExitCode = synced ? 0 : 1;
                return;
            }

            bool autoStart = Array.Exists(args,
                a => string.Equals(a, AutoStartService.AutoStartSwitch, StringComparison.OrdinalIgnoreCase));
            // --tray：登录后由 \FlyDisk\Tray 任务拉起，服务模式下只留托盘图标、不弹主窗口
            bool trayOnly = Array.Exists(args,
                a => string.Equals(a, AutoStartService.TraySwitch, StringComparison.OrdinalIgnoreCase));

            // 单实例：已经有本程序在跑（**不管它是哪个路径下的 exe**）⇒ 请它把主窗口叫到前台，
            // 本进程什么都不做直接退出。放在所有初始化之前——第二个实例不该碰配置、日志或任何盘。
            // 自动启动（--autostart）/ 托盘自启（--tray）遇到已有实例时**不要抢前台**：用户可能正开着窗口，直接退出即可。
            using var singleInstance = new Mutex(initiallyOwned: false, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                if (!autoStart && !trayOnly)
                {
                    // 先给"下一个抢前台的调用者"预授权：否则已有实例作为后台进程调 SetForegroundWindow
                    // 只会闪一下任务栏、窗口不会真到前面来（Windows 的前台抢占限制）。
                    AllowSetForegroundWindow(ASFW_ANY);
                    PostMessage(HWND_BROADCAST, ActivateWindowMessage, IntPtr.Zero, IntPtr.Zero);
                }
                return;
            }

            // 后台服务已安装可用 ⇒ 界面以「客户端模式」运行（只渲染/转发，不再自己碰磁盘引擎）
            bool serviceAvailable = FlyDisk.Service.ServiceIpcClient.IsServiceAvailable();
            if (autoStart && serviceAvailable)
            {
                LogService.DebugFile("自动启动：后台服务已在运行并接管加速，登录任务无需重复拉起。");
                return;
            }
            bool serviceClient = !autoStart && serviceAvailable;
            // 托盘任务残留但服务已不存在（例如服务被手工卸载）：回退为正常显示主窗口，别让用户找不到入口
            bool startInTray = trayOnly && serviceClient;
            if (trayOnly)
            {
                LogService.DebugFile($"托盘自启：serviceClient={serviceClient} startInTray={startInTray} exe={Environment.ProcessPath}");
            }
            if (trayOnly && !serviceClient)
            {
                LogService.DebugFile("托盘自启：后台服务不可用，回退为普通窗口启动。");
            }

            ApplicationConfiguration.Initialize();

            // 兜底：本程序占着用户的整块盘（脱机 + 独占），一旦有未捕获异常带着进程死掉，
            // 那块盘就留在"看不见"的状态里。所以要把异常留痕并明确告知恢复路径，而不是静默退出。
            // **必须早于任何控件创建**：WinForms 规定线程上一旦创建过控件，就不能再改异常模式
            // （首次启动的 WarningForm 会创建控件）。
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => ReportCrash(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ReportCrash(e.ExceptionObject as Exception);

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

            // 主题：**必须在任何窗体构造之前**定下初始调色板，否则第一个窗体拿到的是默认浅色。
            ThemeManager.Initialize();

            // 桌面快捷方式图标：用户在**自己桌面**放了指向本 exe 的快捷方式时，把图标换成当前主题那枚
            //（没有就什么都不做，快捷方式由用户自建）。要主题先定下来才知道用哪枚，故放在 Initialize 之后。
            // 自动启动（--autostart）走快速路径：快捷方式图标是纯外观、不挡加速，跳过（下次手动启动会补刷）。
            if (!autoStart) ShortcutIcon.Update();

            // 帮助文档：把嵌进 exe 的那份写一份到数据目录（每次启动覆盖写，保证与当前版本一致，见 HelpDocument）。
            // 自动启动同样跳过：打开帮助时 HelpDocument.Open() 本来就会先刷一份最新的，不必挡在等盘前面。
            if (!autoStart) HelpDocument.EnsureExtracted();

            // 语言：**只在首次打开时**按系统语言检测一次，结果写入配置，之后以配置为准（见 后续待办.md 第八节第 8 条）。
            // 必须赶在任何窗体构造之前定下来——窗体是在构造时取词的。
            DiskConfig config = ConfigService.Load();
            AppState state = StateService.Load();
            StateService.ApplySnapshots(config, state);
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

            // 出厂重置必须让用户看见：不能静默把配置 / 状态清掉。
            // 自动启动（--autostart）串里不弹模态框（会卡住登录桌面）——只写诊断日志并退出，
            // 让用户下次手动打开程序时再处理。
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
                if (autoStart)
                {
                    LogService.DebugFile("自动启动：检测到配置 / 状态出厂重置，已中止本次自动启动（请手动打开程序处理）。");
                    return;
                }
                Dialogs.Notice(null, Locale.T("dialog.factoryReset"),
                    Locale.T("main.msg.factoryReset", details.TrimEnd()));
            }

            // 首次打开：使用前风险确认。只有「同意并继续」才进入主界面；
            // 「不同意，退出」/ 关窗 = 直接退出，不触碰任何磁盘状态。
            // 自动启动时用户尚未同意条款 ⇒ 不弹窗、不自动启动，直接退出。
            if (!state.WarningAccepted)
            {
                if (autoStart)
                {
                    LogService.DebugFile("自动启动：尚未确认使用前提示，已中止本次自动启动。");
                    return;
                }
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
                    if (autoStart)
                    {
                        // 风险开关开着但尚未确认：自动启动不替他确认，也不擅自改配置，直接退出
                        LogService.DebugFile("自动启动：AllowRiskBypass 尚未确认，已中止本次自动启动。");
                        return;
                    }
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
            // 自动启动时走无交互版本：存在旧缓存 ⇒ 不弹窗、不删除，直接退出本次自动启动。
            if (!L2Manage.PromptRemoveLegacyCaches(config, interactive: !autoStart))
            {
                if (autoStart) LogService.DebugFile("自动启动：发现旧布局 L2 缓存，已中止本次自动启动。");
                return;
            }

            // 旧版本的 L2 账本格式：不迁移，直接问「清空 / 退出」。
            if (!L2Manage.PromptRemoveIncompatibleLedgers(config, interactive: !autoStart))
            {
                if (autoStart) LogService.DebugFile("自动启动：发现旧版本 L2 账本，已中止本次自动启动。");
                return;
            }

            // 崩溃 / 强杀残留：上次进程被杀时，iSCSI 会话与发现门户还留在系统里。启动期幂等清理一次
            // （服务没在跑时内部直接跳过；任何失败都只记日志、不拦启动）。
            // 后台服务客户端模式**不能做**：正在运行的服务的本地 iSCSI 会话/target 正是我们要连的东西，
            // 清理会把服务的会话登出、门户删掉。
            if (!serviceClient)
            {
                IscsiInitiator.CleanupStale(config.TargetIqn, config.ListenAddress, config.ListenPort);
            }

            Application.Run(new Form1(autoStart, serviceHost: false, serviceClient: serviceClient, startInTray: startInTray));
            LogService.DebugFile("界面：消息循环结束，进程退出。");
        }

        /// <summary>--install-service / --uninstall-service：命令行安装/卸载后台服务（结果写入 service-cli.log，退出码 0/1）</summary>
        private static void RunServiceCli(bool install)
        {
            bool ok;
            string result;
            try
            {
                if (install)
                {
                    string exePath = Environment.ProcessPath ?? string.Empty;
                    ok = FlyDisk.Service.ServiceManager.Install(exePath, out string error);
                    result = ok ? "install ok" : "install failed: " + error;
                    if (ok)
                    {
                        // 服务接管开机加速：把登录计划任务清掉（AutoStartService 检测到服务已安装会删除它）
                        DiskConfig cfg = ConfigService.Load();
                        AutoStartService.Ensure(cfg.AutoStartEnabled, out _);
                    }
                }
                else
                {
                    ok = FlyDisk.Service.ServiceManager.Uninstall(out string error);
                    result = ok ? "uninstall ok" : "uninstall failed: " + error;
                    if (ok)
                    {
                        // 卸载后回退到登录计划任务方式
                        DiskConfig cfg = ConfigService.Load();
                        if (cfg.AutoStartEnabled) AutoStartService.Apply(true, out _);
                    }
                }
            }
            catch (Exception ex)
            {
                ok = false;
                result = "exception: " + ex.Message;
            }

            try
            {
                Directory.CreateDirectory(ServiceConstants.DataDirectory);
                File.AppendAllText(Path.Combine(ServiceConstants.DataDirectory, "service-cli.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {result}{Environment.NewLine}");
            }
            catch { /* 结果文件写不了也不影响退出码 */ }
            LogService.DebugFile("命令行：" + result);
            Environment.ExitCode = ok ? 0 : 1;
        }

        private static void ReportCrash(Exception? ex)
        {
            string text = ex?.ToString() ?? "未知异常";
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

            MessageBox.Show(
                Locale.T("crash.body",
                    Path.Combine(ServiceConstants.DataDirectory, "crash.log"),
                    ex?.Message ?? string.Empty),
                Locale.T("crash.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
