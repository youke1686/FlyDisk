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
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FlyDisk.Theming
{
    /// <summary>
    /// 统一的 DPI 换算（2026-12-11，100%–200% + 跨屏）。
    ///
    /// 全项目只允许存在两种"尺寸"：
    ///
    /// 1. **设计尺寸（逻辑像素）**：所有常量、Designer 里写的坐标都按 **96 DPI** 记。
    ///    窗体/控件如果由 WinForms 的 <see cref="AutoScaleMode.Dpi"/> 负责（Form + Designer 里的子控件），
    ///    会在句柄创建时按 <c>DeviceDpi / 96</c> 自动放大，这里<b>不要</b>再手工乘一遍。
    ///
    /// 2. **运行时创建的控件**（页面在 Load 之后才 new 出来的卡片、行、勾选框）
    ///    和 **UserControl 里的代码布局**（WinForms 不会自动缩放 UserControl 的子控件）：
    ///    必须用本类的 <see cref="S(Control?, int)"/> 等把逻辑像素换成当前设备像素，
    ///    否则 125% 下字体已经放大、控件还是 96 DPI 的尺寸，文字就会上下被裁。
    ///
    /// 设计基准 96 是**唯一基准**：不要混用 Font 自动缩放（它会按字体高度比例把控件再放大一次，
    /// 与 Dpi 缩放叠加后比例就乱了——这正是 125% 下"字被裁 / 控件忽大忽小"的根源）。
    /// </summary>
    public static class DpiScale
    {
        /// <summary>设计基准 DPI。全项目统一 96。</summary>
        public const int DesignDpi = 96;

        /// <summary>
        /// 进程启动时的系统 DPI（PerMonitorV2 下就是主屏 DPI）。
        /// 只用于"控件还没进控件树、拿不到 DeviceDpi"的构造期。
        /// </summary>
        public static readonly float StartupDpi = ReadStartupDpi();

        private static float ReadStartupDpi()
        {
            // Windows 10 1607+：优先桌面窗口的 DPI（与 WinForms 字体缩放口径一致）；
            // 在部分远程/虚拟化会话里 GetDpiForSystem/Graphics 会报 96，而桌面窗口返回真实缩放。
            try
            {
                uint windowDpi = DpiNative.GetDpiForWindow(DpiNative.GetDesktopWindow());
                if (windowDpi > 0) return windowDpi;
                uint systemDpi = DpiNative.GetDpiForSystem();
                if (systemDpi > 0) return systemDpi;
            }
            catch
            {
                // 接口不可用：退回 Graphics 探测
            }
            try
            {
                using Graphics g = Graphics.FromHwnd(IntPtr.Zero);
                if (g.DpiX > 0) return g.DpiX;
            }
            catch
            {
                // 取不到就按 96 处理：宁可按 1:1 画，也不要把控件缩没
            }
            return DesignDpi;
        }

        /// <summary>该控件当前生效的 DPI：优先真实句柄，其次宿主窗口，最后主屏。</summary>
        public static int DpiOf(Control? control)
        {
            if (control == null) return (int)Math.Round(StartupDpi);
            if (control.IsHandleCreated) return control.DeviceDpi;

            Control? top = control.TopLevelControl;
            if (top != null && top.IsHandleCreated) return top.DeviceDpi;

            return (int)Math.Round(StartupDpi);
        }

        /// <summary>逻辑像素 → 当前设备像素。</summary>
        public static int S(Control? control, int logical)
            => (int)Math.Round(logical * (DpiOf(control) / (double)DesignDpi));

        /// <summary>逻辑像素 → 当前设备像素（浮点，用于字号/圆角等小数值）。</summary>
        public static float SF(Control? control, float logical)
            => (float)(logical * (DpiOf(control) / (double)DesignDpi));

        public static Size Sz(Control? control, int width, int height)
            => new(S(control, width), S(control, height));

        public static Size Sz(Control? control, Size logical)
            => new(S(control, logical.Width), S(control, logical.Height));

        public static Point Pt(Control? control, int x, int y)
            => new(S(control, x), S(control, y));

        public static Padding Pad(Control? control, int left, int top, int right, int bottom)
            => new(S(control, left), S(control, top), S(control, right), S(control, bottom));

        public static Padding Pad(Control? control, int all)
            => new(S(control, all));

        /// <summary>
        /// 一行文字需要的最小设备高度（含行距）。用于把"写死的高度"换成"按字体量出来的高度"。
        /// </summary>
        public static int LineHeight(Control? control, Font font)
            => TextRenderer.MeasureText("国Ag", font).Height;

        /// <summary>
        /// 多行文字在给定宽度下需要的高度（设备像素）。
        /// <paramref name="width"/> 传设备像素；宽度 &lt;= 0 时按单行算。
        /// </summary>
        public static int TextHeight(Control? control, Font font, string? text, int width)
        {
            if (string.IsNullOrEmpty(text)) return LineHeight(control, font);
            Size proposed = width > 0 ? new Size(width, int.MaxValue) : new Size(int.MaxValue, int.MaxValue);
            return TextRenderer.MeasureText(
                text,
                font,
                proposed,
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl).Height;
        }
    }

    #region Win32 API
    internal static partial class DpiNative
    {
        [DllImport("user32.dll")]
        internal static extern uint GetDpiForSystem();
        [DllImport("user32.dll")]
        internal static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        internal static extern IntPtr GetDesktopWindow();
    }
    #endregion
}
