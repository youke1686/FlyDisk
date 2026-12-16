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
using System.Drawing.Text;
using System.Linq;
using System.Windows.Forms;

namespace FlyDisk.Theming
{
    /// <summary>
    /// AntdUI 美化副本的统一外观入口（2026-12-10）。
    ///
    /// **只在加载时遍历一次控件树**：不重写 Designer、不逐个控件写样式，窗体自己在
    /// <c>Form_Load</c> / <c>OnLoad</c> 里调用 <see cref="Apply(Control)"/> 即可。
    ///
    /// 约定：
    /// * 颜色一律取自 <see cref="ThemeManager.Palette"/>（深浅色只在启动时定一次，和原主题层同源）；
    /// * 字体按"先装先用"的顺序挑：<c>Segoe UI Variable Text → Segoe UI → Microsoft YaHei UI</c>，
    ///   数字/日志用 <c>Cascadia Code → Consolas → Microsoft YaHei UI</c>；
    /// * 只给"最外层悬浮卡片"加阴影（<c>ui:shadow</c> 标记），表格行 / 高频刷新面板 / 小按钮一概不加；
    /// * 原生控件不在这里改（它们由 <see cref="ThemeManager"/> 负责），本类只碰 AntdUI 控件
    ///   与显式标了 <c>ui:*</c> 角色的原生容器。
    /// </summary>
    public static class UIThemeHelper
    {
        /// <summary>全局统一圆角（px）。菜单项、按钮、输入框、下拉、卡片、面板全部用它。</summary>
        public const int ControlRadius = 12;

        // ===== 字体 =====

        /// <summary>正文 / 标题字体族（启动时解析一次）</summary>
        public static readonly string UiFontFamily = PickFamily(
            "Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI", "Microsoft YaHei");

        /// <summary>数据 / 日志等宽字体族（启动时解析一次）</summary>
        public static readonly string MonoFontFamily = PickFamily(
            "Cascadia Code", "Consolas", "Microsoft YaHei UI", "Microsoft YaHei");

        /// <summary>按当前主题初始化全局字体与 AntdUI 深浅色。**必须早于任何窗体/控件创建**。</summary>
        public static void Initialize()
        {
            ThemeManager.Initialize();

            // 全局默认字体：AntdUI 控件与原生控件都从这里继承。
            // 用解析后的字体族而不是写死 "Microsoft YaHei UI"：Win11 优先 Segoe UI Variable Text，
            // Win10 自动回退 Segoe UI；中文仍由 Microsoft YaHei UI 兜底。
            //
            // ⚠ DPI 抵消（2026-12-11）：WinForms 的 Application.SetDefaultFont 会把传入字号
            //   再乘一次「系统 DPI / 96」（125% 下 9.5pt 会变成 11.875pt）。而 GDI+ 本来就会按
            //   设备 DPI 渲染磅值字号 —— 两次叠加 ⇒ 125% 下字比 96 DPI 设计大 1.5625 倍，
            //   控件却只按 AutoScaleMode.Dpi 放大了 1.25 倍，于是文字上下被裁。
            //   这里先除掉启动时的 DPI 系数，让生效后的默认字体恒为 9.5pt：
            //   100% → 9.5pt，125% → 9.5pt，200% → 9.5pt（磅值不变，GDI+ 自动按屏幕 DPI 放大）。
            float effectivePt = 9.5f;
            float compensate = DpiScale.DesignDpi / DpiScale.StartupDpi;
            Application.SetDefaultFont(UiFont(effectivePt * compensate));
            // 只走 AntdUI 自己的主题开关，**不调用 Application.SetColorMode**（原生颜色会和 AntdUI 打架）。
            AntdUI.Config.IsDark = ThemeManager.IsDark;
            // 不再写 AntdUI.Config.Font（2.4.22 已标 Obsolete）：AntdUI 控件会继承
            // Application.SetDefaultFont 设下的全局字体；这里只做字形修正。
            AntdUI.Config.SetCorrectionTextRendering(new[] { "Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI" });
        }

        /// <summary>
        /// 运行中切换外观：`system` / `light` / `dark`。
        /// 先换调色板与 AntdUI 主题，再把所有已打开窗体重新上色；主窗体另做导航/图标/卡片刷新。
        /// **不调用 Application.SetColorMode**。
        /// </summary>
        public static void ApplyThemeMode(string? mode)
        {
            bool dark = ThemeManager.SetThemeMode(mode);
            AntdUI.Config.IsDark = dark;

            // 复制一份，避免 Apply 过程中窗体集合变化
            Form[] forms = Application.OpenForms.Cast<Form>().ToArray();
            foreach (Form form in forms)
            {
                if (form.IsDisposed) continue;
                ThemeManager.Apply(form);
                Apply(form);
                form.Invalidate(true);
            }

            // 主窗体的导航选中态、Logo/托盘图标、卡片颜色不归控件树管，单独重刷。
            if (forms.OfType<FlyDisk.Form1>().FirstOrDefault() is FlyDisk.Form1 main)
            {
                main.OnThemeModeChanged();
            }
        }

        /// <summary>
        /// 统一缩放基准：<see cref="AutoScaleMode.Dpi"/> + 96 DPI 设计尺寸，并按当前 DPI 缩放一次。
        ///
        /// WinForms 的 Dpi 自动缩放**只对带 Designer 的 Suspend/ResumeLayout 序列、
        /// 或 AntdUI.Window 自己有缩放逻辑的窗体可靠**；本项目大量窗体是"构造函数里手搭控件树"，
        /// 不会被自动缩放。所以这里显式做一次：
        ///
        /// * 把设计基准钉回 96（手搭窗体在构造期可能已把 AutoScaleDimensions 读成当前 DPI）；
        /// * <see cref="ContainerControl.PerformAutoScale"/> 按 <c>当前DPI/96</c> 放大整棵控件树，
        ///   并把基准改写成当前 DPI；
        /// * 用 <see cref="System.Runtime.CompilerServices.ConditionalWeakTable{TKey,TValue}"/> 记住
        ///   "这个容器已经缩放过了"，重复调用（Load、切主题、页面重建）不会再放大一次。
        ///
        /// UserControl 例外：WinForms 不会缩放它的子控件，页面必须自己用 <see cref="DpiScale"/>
        /// 排版（见 AboutPage / ReonlinePage），这里只统一基准。
        /// </summary>
        public static void ApplyDpiScale(ContainerControl root)
        {
            if (root.AutoScaleMode != AutoScaleMode.Dpi)
            {
                root.AutoScaleMode = AutoScaleMode.Dpi;
            }

            // 只缩放一次（同一容器重复调用不再放大）
            if (!DpiScaledRoots.TryGetValue(root, out _))
            {
                DpiScaledRoots.Add(root, root);
                if (root is not UserControl)
                {
                    root.AutoScaleDimensions = new SizeF(DpiScale.DesignDpi, DpiScale.DesignDpi);
                    root.PerformAutoScale();
                }
            }

            // AntdUI.Window 在句柄创建的那一刻会把客户区再缩掉一圈（实测 125% 下横向 -18、纵向 -47），
            // 这是它给"阴影/边框"预留的：绝对定位在底部的按钮、状态栏因此被挤出可视区，
            // 用户必须手动把窗口拉大才看得到。这里在窗体首次显示后把客户区恢复成"缩放后的设计尺寸"。
            if (root is AntdUI.Window window && !RestoredClientSizes.TryGetValue(window, out _))
            {
                Form form = window;
                RestoredClientSizes.Add(form, new object());
                Size intended = root.ClientSize;
                // Load 在句柄创建之后、窗口首次可见之前触发：既能看到 AntdUI 缩小后的客户区，
                // 又不会让用户看到"按钮被裁一帧"的闪烁。
                form.Load += (s, e) =>
                {
                    if (form.IsDisposed) return;
                    if (form.ClientSize != intended) form.ClientSize = intended;
                };
            }
        }

        /// <summary>已经处理过"客户区恢复"的窗体（避免重复挂 Load）。</summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Form, object> RestoredClientSizes = new();

        /// <summary>已经显式缩放过的容器（防止同一窗体被放大两次）。</summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ContainerControl, object> DpiScaledRoots = new();

        /// <summary>正文/标题字体（按逻辑字号）</summary>
        public static Font UiFont(float size, FontStyle style = FontStyle.Regular)
            => new(UiFontFamily, size, style, GraphicsUnit.Point);

        /// <summary>数据/日志等宽字体（数字不跳动）</summary>
        public static Font MonoFont(float size, FontStyle style = FontStyle.Regular)
            => new(MonoFontFamily, size, style, GraphicsUnit.Point);

        private static string PickFamily(params string[] candidates)
        {
            try
            {
                using var installed = new InstalledFontCollection();
                HashSet<string> names = new(installed.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
                foreach (string candidate in candidates)
                {
                    if (names.Contains(candidate)) return candidate;
                }
            }
            catch
            {
                // 枚举字体失败不让程序起不来：退回第一个候选（GDI+ 自己也会做回退）
            }
            return candidates[0];
        }

        // ===== 主题色快捷方式 =====

        private static ThemePalette P => ThemeManager.Palette;
        private static Color WindowBg => P.WindowBg;
        private static Color CardBg => P.CardBg;
        private static Color SidebarBg => P.SidebarBg;
        private static Color TextPrimary => P.TextPrimary;
        private static Color TextSecondary => P.TextSecondary;
        private static Color BorderColor => P.Border;
        private static Color Accent => P.Accent;
        private static Color LogBg => P.LogBg;

        // ===== 控件树遍历 =====

        /// <summary>
        /// 给整棵控件树套上 AntdUI 外观。**幂等**，重复调用不会叠加状态。
        /// 建议在 <c>Form_Load</c>（或 <c>OnLoad</c>）里、控件树建好之后调用一次；
        /// 运行时新建的卡片/页面在创建后单独 <see cref="Apply(Control)"/> 一次即可。
        /// </summary>
        public static void Apply(Control root)
        {
            if (root is Form form)
            {
                form.BackColor = WindowBg;
                form.ForeColor = TextPrimary;
                // **不要在这里改 Form.Font**：全局字体已由 Application.SetDefaultFont 定好，
                // 在 Load 里改字体会让 AutoScaleMode.Font 的窗体再缩放一次子控件，导致底部被裁。
            }

            ApplyOne(root);

            foreach (Control child in root.Controls)
            {
                Apply(child);
            }
        }

        private static void ApplyOne(Control control)
        {
            // 角色可以组合（空格分隔）：例如 "ui:card ui:shadow"
            string role = control.Tag as string ?? string.Empty;
            bool Has(string token) => role.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(token);

            switch (control)
            {
                case AntdUI.PageHeader header:
                    StylePageHeader(header);
                    break;

                case AntdUI.Button button:
                    StyleButton(button, role, Has("ui:hero"), Has("ui:nav"), Has("ui:tool"));
                    break;

                case AntdUI.Select select:
                    StyleInput(select, role);
                    select.Radius = DpiScale.S(select, 10);
                    select.Font = UiFont(10.5f);
                    break;

                // InputNumber 派生自 Input，必须排在 Input 之前，否则永远匹配不到
                case AntdUI.InputNumber number:
                    StyleInput(number, role);
                    number.Font = UiFont(11f);
                    break;

                case AntdUI.Input input:
                    StyleInput(input, role);
                    break;

                // 裸 AntdUI.Checkbox（非 RoundedCheckbox）以前没有单独设字体，
                // 会继承 DefaultFont；统一成正文 11pt，保证和旁边的标签/输入框同高。
                case AntdUI.Checkbox checkbox:
                    checkbox.Font = UiFont(11f);
                    break;

                case AntdUI.Label label:
                    StyleLabel(label, role);
                    break;

                case AntdUI.Panel panel:
                    StylePanel(panel, role, Has("ui:sidebar"), Has("ui:chrome"), Has("ui:card"), Has("ui:shadow"));
                    break;

                // 原生容器只处理显式标记的透明背景，其余交给 ThemeManager。
                // 这里**不写 Color.Transparent**：透明的"穿透链"在 AntdUI.Panel 里不一定成立
                // （父容器透明时圆角面板的四个角会被涂成面板自身的白色）。统一解析成父容器的
                // 实际底色，视觉上一样，但圆角外的小三角一定和背景同色。
                case Panel nativePanel when role == "ui:transparent":
                    nativePanel.BackColor = SurfaceBackColor(nativePanel);
                    break;
                case FlowLayoutPanel flow when role == "ui:transparent":
                    flow.BackColor = SurfaceBackColor(flow);
                    break;
                case Label nativeLabel when role.Length > 0:
                    nativeLabel.BackColor = Color.Transparent;
                    break;
            }
        }

        private static void StylePageHeader(AntdUI.PageHeader header)
        {
            header.BackColor = WindowBg;
            header.ForeColor = TextPrimary;
            header.SubFont = UiFont(10f);
            header.Font = UiFont(14.5f, FontStyle.Bold);
            header.UseTitleFont = false;
            header.UseTextBold = true;
            header.DividerShow = true;
            header.DividerColor = BorderColor;
            header.DividerThickness = Math.Max(1f, DpiScale.SF(header, 1f));
            header.ShowIcon = true;
            // ShowButton / 最大/最小由各窗体自己决定：提示框可以完全没有标题栏按钮，
            // 主窗体和工具窗则显式打开；这里强制 true 会把 WarningForm 的“无关闭按钮”设计破坏。
            header.DragMove = true;
        }

        private static void StyleButton(AntdUI.Button button, string role, bool hero, bool nav, bool tool)
        {
            button.Radius = DpiScale.S(button, ControlRadius);
            button.BorderWidth = nav ? 0f : 1f;
            button.Font = hero ? UiFont(26f, FontStyle.Bold)
                : nav || tool ? UiFont(12f)
                : UiFont(11f);

            if (nav)
            {
                button.TextAlign = ContentAlignment.MiddleLeft;
                // 不要 Padding：AntdUI 的 Ghost 背景会按 Padding 内缩，大按钮的选中底色就变成一小条。
                // 文字由控件内部留白，整块 56px 都是可点/可高亮区域。
                button.Padding = new Padding(0);
                button.Ghost = true;
                button.BorderWidth = 0f;
                button.BackColor = Color.Transparent;
                button.ForeColor = TextPrimary;
            }
            else if (hero)
            {
                button.Type = AntdUI.TTypeMini.Primary;
                button.ForeColor = Color.White;
                button.TextAlign = ContentAlignment.MiddleCenter;
            }
            else if (tool)
            {
                // 工具入口是"看得见的大按钮"：白底 + 1px 描边 + 整行可点，而不是一行纯文字。
                button.Ghost = false;
                button.BorderWidth = 1f;
                button.TextAlign = ContentAlignment.MiddleLeft;
                button.Padding = new Padding(18, 0, 12, 0);
                button.ForeColor = TextPrimary;
            }
        }

        private static void StyleInput(AntdUI.Input input, string role)
        {
            input.Radius = DpiScale.S(input, ControlRadius);
            input.BackColor = role == "ui:log" ? LogBg : P.InputBg;
            input.ForeColor = TextPrimary;
            input.BorderColor = BorderColor;
            input.BorderWidth = 1f;

            if (role == "ui:log")
            {
                input.Font = MonoFont(11.5f);
                input.Multiline = true;
                input.ReadOnly = true;
                input.AutoScroll = true;
                input.WordWrap = false;
                input.PaddingLR = 14;
            }
            else if (role == "ui:detail")
            {
                input.Font = UiFont(11f);
                input.Multiline = true;
                input.ReadOnly = true;
                input.AutoScroll = true;
                input.WordWrap = true;
                input.PaddingLR = 14;
            }
            else if (role == "ui:trivia")
            {
                input.Font = UiFont(10.5f);
                input.Multiline = true;
                input.ReadOnly = true;
                input.AutoScroll = true;
                input.WordWrap = true;
                input.TabStop = false;
                input.BorderWidth = 0f;
                input.BackColor = CardBg;
                input.ForeColor = TextPrimary;
                input.PaddingLR = 0;
            }
            else if (role == "ui:field-label")
            {
                input.Font = UiFont(11f);
                input.ReadOnly = true;
                input.BorderWidth = 0f;
                input.TabStop = false;
                input.BackColor = WindowBg;
                input.ForeColor = TextSecondary;
            }
            else if (role == "ui:status-text")
            {
                input.Font = UiFont(11f);
                input.Multiline = true;
                input.ReadOnly = true;
                input.WordWrap = true;
                input.AutoScroll = false;
                input.TabStop = false;
                input.BorderWidth = 0f;
                input.BackColor = WindowBg;
                input.ForeColor = TextSecondary;
            }
            else if (role == "ui:readonly-text")
            {
                input.Font = UiFont(11f);
                input.Multiline = true;
                input.ReadOnly = true;
                input.AutoScroll = true;
                input.WordWrap = true;
                input.BorderWidth = 0f;
                input.BackColor = CardBg;
                input.ForeColor = TextPrimary;
            }
            else
            {
                input.Font = UiFont(11f);
            }
        }

        private static void StyleLabel(AntdUI.Label label, string role)
        {
            label.BackColor = Color.Transparent;
            bool Has(string token) => role.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(token);
            (Font font, Color color) = role switch
            {
                _ when Has("ui:title") => (UiFont(20f, FontStyle.Bold), TextPrimary),
                _ when Has("ui:section") => (UiFont(15f, FontStyle.Bold), TextPrimary),
                _ when Has("ui:card-title") => (UiFont(13f, FontStyle.Bold), TextPrimary),
                _ when Has("ui:card-value") => (MonoFont(20f, FontStyle.Bold), TextPrimary),
                _ when Has("ui:card-label") => (UiFont(11f), TextSecondary),
                _ when Has("ui:secondary") => (UiFont(11f), TextSecondary),
                _ when Has("ui:caption") => (UiFont(10.5f), TextSecondary),
                _ when Has("ui:mono") => (MonoFont(11.5f), TextPrimary),
                _ when Has("ui:link") => (UiFont(11f, FontStyle.Underline), Accent),
                _ when Has("ui:hero") => (UiFont(26f, FontStyle.Bold), Color.White),
                _ => (UiFont(11f), TextPrimary),
            };
            label.Font = font;
            label.ForeColor = color;
            if (Has("ui:card-value") || Has("ui:mono")) label.TextAlign = ContentAlignment.MiddleLeft;
        }

        private static void StylePanel(AntdUI.Panel panel, string role, bool sidebar, bool chrome, bool card, bool shadow)
        {
            // 圆角、描边、阴影都按当前 DPI 放大：AntdUI 只按逻辑像素画这些装饰，
            // 不随 AutoScaleMode.Dpi 变化，125% 下不加就会显得"边角比控件小一圈"。
            int radius = sidebar || chrome ? 0 : DpiScale.S(panel, ControlRadius);
            panel.Radius = radius;
            if (chrome) panel.RadiusAlign = AntdUI.TAlignRound.Top;

            Color back = sidebar ? SidebarBg
                : card ? CardBg
                : chrome ? WindowBg
                : CardBg;

            // **四角露底的根因**（2026-12-11）：AntdUI.Panel 只用 Radius 画"圆角填充 + 圆角描边"，
            // 控件矩形本身仍由 WinForms 用原生 BackColor 铺一遍。如果 BackColor 设成卡片白，
            // 圆角外侧那四个小三角就是白的直角，在浅灰底上非常明显。
            // 所以：Back（自绘图元色）= 卡片色；BackColor（原生底色）= **父容器的实际底色**。
            panel.Back = back;
            // 原生底色用"透明"而不是卡片白：AntdUI.Panel 自己会按 Radius 画圆角填充，
            // 透明的原生底色让圆角外的四个小三角直接透出父容器（不会露白直角），
            // 同时子控件（AntdUI 的"透明背景"）仍然拿父控件的自绘内容当底，不会被涂成灰块。
            panel.BackColor = Color.Transparent;

            panel.BorderColor = sidebar || chrome ? Color.Transparent : BorderColor;
            panel.BorderWidth = sidebar || chrome ? 0f : Math.Max(1f, DpiScale.SF(panel, 1f));

            // 阴影只允许出现在最外层悬浮卡片上；表格/高频面板/小按钮一律 0。
            panel.Shadow = shadow ? Math.Max(1, DpiScale.S(panel, 4)) : 0;
            panel.ShadowOpacity = shadow ? 0.14f : 0f;
            panel.ShadowOffsetY = shadow ? DpiScale.S(panel, 2) : 0;
        }

        /// <summary>
        /// 控件所在位置的"实际底色"——圆角面板要把原生 BackColor 设成它，
        /// 才能让圆角外的四个小三角和父容器完全同色（看不出直角）。
        /// 透明容器（FlowLayoutPanel/Dock=Fill 的宿主）继续向上找，直到拿到不透明的底色。
        /// </summary>
        public static Color SurfaceBackColor(Control control)
        {
            for (Control? parent = control.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is AntdUI.Panel surface && surface.Back is Color back && back.A == 255)
                {
                    return back;
                }

                Color color = parent.BackColor;
                if (color != Color.Transparent && color.A == 255) return color;
            }

            return WindowBg;
        }
    }
}
