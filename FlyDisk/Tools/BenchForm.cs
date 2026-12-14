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
// 新增（2026-12-09，施工计划第 3 批）：快速测速窗口（需求 1 的快捷工具）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk
{
    /// <summary>
    /// 「快速测速」窗口（需求 1）：顺序读写 + 4K 随机读写，**绕开 Windows 文件缓存**，
    /// 用来在同一台机器上对比"加速前 / 加速后"的差异（需求里的"快捷对比测试结果"）。
    ///
    /// 口径（与项目其它地方一致）：
    /// - 顺序：1 MiB 块、QD1，报 MB/s（10 进制）；
    /// - 4K 随机：QD1、固定次数（机械盘单次寻道毫秒级，次数太多会让一次测试拖到几十秒），报 IOPS；
    /// - 文件建在目标卷的临时目录里，测完删除；
    /// - **必须用 FILE_FLAG_NO_BUFFERING**：否则读的是系统缓存，测出来是内存速度、对比毫无意义。
    ///
    /// 为什么直接 P/Invoke 而不用 FileStream：.NET 的 FileStream 不暴露 NO_BUFFERING；
    /// 而 NO_BUFFERING 要求缓冲区按扇区对齐、长度是扇区整数倍，所以这里自己分配对齐缓冲区。
    /// </summary>
    public sealed class BenchForm : AntdUI.Window
    {
        /// <summary>顺序块大小（1 MiB）</summary>
        private const int SequentialBlockBytes = 1024 * 1024;

        /// <summary>随机块大小（4 KiB）</summary>
        private const int RandomBlockBytes = 4096;

        /// <summary>4K 随机读/写各做多少次（QD1；机械盘 400 次约 6–10 秒）</summary>
        private const int RandomOperations = 400;

        /// <summary>提交大小（512 MiB）的候选，单位 MiB</summary>
        private static readonly int[] SizeChoicesMiB = { 128, 256, 512, 1024 };

        private readonly AntdUI.Select _volumeBox = new();
        private readonly AntdUI.Select _sizeBox = new();
        private readonly AntdUI.Button _start = new();
        private readonly AntdUI.Input _results = new();
        private readonly ProgressBar _progress = new();
        private readonly AntdUI.Label _status = new();
        private readonly AntdUI.PageHeader _header = new();

        /// <summary>上一次测试的结果（用于对比；关窗口即丢）</summary>
        private BenchResult? _lastResult;

        private CancellationTokenSource? _cts;

        public BenchForm()
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(800, 650);
            MinimumSize = new Size(660, 540);
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = true;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            Text = Locale.T("bench.title");
            Icon = AppIcon.Current;

            BuildLayout();
            ThemeManager.Apply(this);
            UIThemeHelper.Apply(this);
            UIThemeHelper.ApplyDpiScale(this);
            LoadVolumes();
        }

        private void BuildLayout()
        {
            _header.Dock = DockStyle.Top;
            _header.Height = 54;
            _header.Text = Locale.T("bench.title");
            _header.ShowButton = true;
            _header.ShowIcon = true;
            _header.MaximizeBox = true;
            _header.MinimizeBox = false;
            _header.DragMove = true;
            try { _header.Icon = AppIcon.Current.ToBitmap(); } catch { /* 图标失败不影响窗口 */ }

            var top = new Panel { Dock = DockStyle.Top, Height = 132, Padding = new Padding(12, 14, 12, 8) };

            var volumeLabel = new AntdUI.Input
            {
                Text = Locale.T("bench.volume"),
                Size = new Size(140, 30),
                Location = new Point(0, 36),
                ReadOnly = true,
                BorderWidth = 0f,
                TabStop = false,
                Tag = "ui:field-label",
            };

            _volumeBox.Location = new Point(0, 70);
            _volumeBox.Size = new Size(300, 36);

            var sizeLabel = new AntdUI.Input
            {
                Text = Locale.T("bench.size"),
                Size = new Size(120, 30),
                Location = new Point(320, 36),
                ReadOnly = true,
                BorderWidth = 0f,
                TabStop = false,
                Tag = "ui:field-label",
            };

            _sizeBox.Location = new Point(320, 70);
            _sizeBox.Size = new Size(120, 36);
            foreach (int size in SizeChoicesMiB) _sizeBox.Items.Add(size + " MiB");
            _sizeBox.SelectedIndex = Array.IndexOf(SizeChoicesMiB, 512);

            _start.AutoSize = false;
            _start.Size = new Size(140, 40);
            _start.Location = new Point(470, 68);
            _start.Text = Locale.T("bench.start");
            _start.Click += async (s, e) => await RunBenchAsync();

            top.Controls.Add(volumeLabel);
            top.Controls.Add(_volumeBox);
            top.Controls.Add(sizeLabel);
            top.Controls.Add(_sizeBox);
            top.Controls.Add(_start);

            _results.Dock = DockStyle.Fill;
            _results.Multiline = true;
            _results.ReadOnly = true;
            _results.AutoScroll = true;
            _results.WordWrap = false;
            _results.Tag = "ui:log";

            _progress.Dock = DockStyle.Bottom;
            _progress.Height = 18;
            _progress.Style = ProgressBarStyle.Continuous;

            _status.Dock = DockStyle.Bottom;
            _status.Height = 72;
            _status.AutoSize = false;
            _status.TextMultiLine = true;
            _status.TextAlign = ContentAlignment.TopLeft;
            _status.Padding = new Padding(6, 8, 6, 0);
            _status.Tag = "ui:secondary";
            _status.Text = Locale.T("bench.idle");

            Controls.Add(_results);
            Controls.Add(_status);
            Controls.Add(_progress);
            Controls.Add(top);
            Controls.Add(_header);
        }

        private void AppendResults(string text)
        {
            _results.Text = (_results.Text ?? string.Empty) + text;
            _results.SelectionStart = (_results.Text ?? string.Empty).Length;
            _results.SelectionLength = 0;
        }

        /// <summary>列出可测的固定卷（临时文件建在卷根下，不需要已有文件）</summary>
        private void LoadVolumes()
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    _volumeBox.Items.Add(drive.Name + "  " + ServiceConstants.FormatBytes(drive.TotalSize));
                }
                catch (Exception)
                {
                    // 个别卷读信息会抛（盘刚拔掉等），跳过即可
                }
            }

            if (_volumeBox.Items.Count > 0) _volumeBox.SelectedIndex = 0;
        }

        /// <summary>一次测试的结果（关窗口即丢；只用于"与上一次对比"）</summary>
        private sealed class BenchResult
        {
            public DateTime At { get; set; }
            public string Volume { get; set; } = string.Empty;
            public int SizeMiB { get; set; }
            public double SeqWriteMBps { get; set; }
            public double SeqReadMBps { get; set; }
            public double RandomReadIops { get; set; }
            public double RandomWriteIops { get; set; }
        }

        private async Task RunBenchAsync()
        {
            if (_volumeBox.SelectedIndex < 0 || _sizeBox.SelectedIndex < 0)
            {
                _status.Text = Locale.T("bench.pickVolume");
                return;
            }

            string root = _volumeBox.Items[_volumeBox.SelectedIndex].ToString()!.Split(' ')[0] + "\\";
            int sizeMiB = SizeChoicesMiB[_sizeBox.SelectedIndex];
            long totalBytes = (long)sizeMiB * 1024 * 1024;

            // 空间检查：文件本身 + 512 MiB 余量，不够就直说，不写到一半失败
            try
            {
                var drive = new DriveInfo(root);
                if (drive.AvailableFreeSpace < totalBytes + (512L * 1024 * 1024))
                {
                    _status.Text = Locale.T("bench.noSpace", ServiceConstants.FormatBytes(drive.AvailableFreeSpace));
                    return;
                }
            }
            catch (Exception)
            {
                // 读不到剩余空间就继续（写失败会走下面的异常分支）
            }

            string path = Path.Combine(root, "FlyDisk-bench-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
            _start.Enabled = false;
            _status.Text = Locale.T("bench.running");
            AppendResults(Locale.T("bench.started", path) + Environment.NewLine);
            _cts = new CancellationTokenSource();

            try
            {
                BenchResult result = await Task.Run(() => RunCore(path, totalBytes, sizeMiB, _cts.Token));
                result.Volume = root;
                AppendResult(result);
                _lastResult = result;
            }
            catch (OperationCanceledException)
            {
                _status.Text = Locale.T("bench.cancelled");
            }
            catch (Exception ex)
            {
                _status.Text = Locale.T("bench.failed", ex.Message);
                AppendResults(Locale.T("bench.failed", ex.Message) + Environment.NewLine);
            }
            finally
            {
                _start.Enabled = true;
                _cts?.Dispose();
                _cts = null;
                _progress.Value = 0;
                TryDelete(path);
            }
        }

        /// <summary>真正跑测试的地方（后台线程；只碰文件，不碰界面）</summary>
        private BenchResult RunCore(string path, long totalBytes, int sizeMiB, CancellationToken token)
        {
            var result = new BenchResult { At = DateTime.Now, SizeMiB = sizeMiB };

            using RawFile file = RawFile.Create(path);
            using var buffer = new AlignedBuffer(SequentialBlockBytes);
            var sw = new Stopwatch();

            // ① 顺序写（1 MiB 块）
            sw.Restart();
            for (long offset = 0; offset < totalBytes; offset += SequentialBlockBytes)
            {
                token.ThrowIfCancellationRequested();
                file.Write(offset, buffer.Pointer, SequentialBlockBytes);
            }
            sw.Stop();
            result.SeqWriteMBps = PerSecond(totalBytes, sw.Elapsed);

            // ② 顺序读（同一文件、同一块大小）
            sw.Restart();
            for (long offset = 0; offset < totalBytes; offset += SequentialBlockBytes)
            {
                token.ThrowIfCancellationRequested();
                file.Read(offset, buffer.Pointer, SequentialBlockBytes);
            }
            sw.Stop();
            result.SeqReadMBps = PerSecond(totalBytes, sw.Elapsed);

            // ③ 4K 随机读（QD1，固定次数）
            long blocks = totalBytes / RandomBlockBytes;
            var random = new Random(20261209);   // 固定种子：每次跑的随机序列一致，结果才可比
            sw.Restart();
            for (int i = 0; i < RandomOperations; i++)
            {
                token.ThrowIfCancellationRequested();
                long block = random.NextInt64(blocks);
                file.Read(block * RandomBlockBytes, buffer.Pointer, RandomBlockBytes);
            }
            sw.Stop();
            result.RandomReadIops = RandomOperations / sw.Elapsed.TotalSeconds;

            // ④ 4K 随机写（QD1，固定次数）
            sw.Restart();
            for (int i = 0; i < RandomOperations; i++)
            {
                token.ThrowIfCancellationRequested();
                long block = random.NextInt64(blocks);
                file.Write(block * RandomBlockBytes, buffer.Pointer, RandomBlockBytes);
            }
            sw.Stop();
            result.RandomWriteIops = RandomOperations / sw.Elapsed.TotalSeconds;

            return result;
        }

        private void AppendResult(BenchResult result)
        {
            var sb = new StringBuilder();
            sb.AppendLine(Locale.T("bench.resultHeader", result.At.ToString("HH:mm:ss"), result.Volume, result.SizeMiB));
            sb.AppendLine("  " + Locale.T("bench.seqWrite") + ": " + result.SeqWriteMBps.ToString("0.0") + " MB/s");
            sb.AppendLine("  " + Locale.T("bench.seqRead") + ": " + result.SeqReadMBps.ToString("0.0") + " MB/s");
            sb.AppendLine("  " + Locale.T("bench.randRead") + ": " + result.RandomReadIops.ToString("0") + " IOPS");
            sb.AppendLine("  " + Locale.T("bench.randWrite") + ": " + result.RandomWriteIops.ToString("0") + " IOPS");

            if (_lastResult != null)
            {
                sb.AppendLine("  " + Locale.T("bench.diff",
                    Percent(result.SeqWriteMBps, _lastResult.SeqWriteMBps),
                    Percent(result.SeqReadMBps, _lastResult.SeqReadMBps),
                    Percent(result.RandomReadIops, _lastResult.RandomReadIops),
                    Percent(result.RandomWriteIops, _lastResult.RandomWriteIops)));
            }

            AppendResults(sb.ToString() + Environment.NewLine);
            _status.Text = Locale.T("bench.done");
        }

        /// <summary>相对上一次的百分比变化（+12.3% / -4.5%）</summary>
        private static string Percent(double current, double previous)
        {
            if (previous <= 0) return "—";
            double delta = (current - previous) * 100.0 / previous;
            return (delta >= 0 ? "+" : string.Empty) + delta.ToString("0.0") + "%";
        }

        private static double PerSecond(long bytes, TimeSpan elapsed)
            => elapsed.TotalSeconds <= 0 ? 0 : bytes / 1024.0 / 1024.0 / elapsed.TotalSeconds;

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
                // 删不掉只是留个临时文件，不影响测试结果
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _cts?.Cancel();
            base.OnFormClosing(e);
        }

        #region 对齐缓冲区

        /// <summary>
        /// 按 4096 字节对齐的原生缓冲区：NO_BUFFERING 要求"缓冲区地址与长度都按扇区对齐"，
        /// 而 AllocHGlobal 只保证 8/16 字节对齐，所以多申请 4 KiB 再手动对齐。
        /// </summary>
        private sealed class AlignedBuffer : IDisposable
        {
            private readonly IntPtr _raw;

            public IntPtr Pointer { get; }

            public AlignedBuffer(int bytes)
            {
                _raw = Marshal.AllocHGlobal(bytes + 4096);
                long address = _raw.ToInt64();
                Pointer = new IntPtr((address + 4095) & ~4095L);
            }

            public void Dispose() => Marshal.FreeHGlobal(_raw);
        }

        #endregion

        #region 原始文件 IO（绕过系统缓存）

        /// <summary>裸文件：打开时带 NO_BUFFERING + WRITE_THROUGH，读写都按偏移直接发下去</summary>
        private sealed class RawFile : IDisposable
        {
            private readonly SafeFileHandle _handle;

            private RawFile(SafeFileHandle handle) => _handle = handle;

            public static RawFile Create(string path)
            {
                SafeFileHandle handle = CreateFileW(path,
                    GENERIC_READ | GENERIC_WRITE,
                    0,   // 不共享
                    IntPtr.Zero,
                    CREATE_ALWAYS,
                    FILE_ATTRIBUTE_NORMAL | FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                {
                    throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
                }
                return new RawFile(handle);
            }

            public void Read(long offset, IntPtr buffer, int count)
            {
                Seek(offset);
                if (!ReadFile(_handle, buffer, (uint)count, out uint read, IntPtr.Zero) || read != (uint)count)
                {
                    ThrowLastError();
                }
            }

            public void Write(long offset, IntPtr buffer, int count)
            {
                Seek(offset);
                if (!WriteFile(_handle, buffer, (uint)count, out uint written, IntPtr.Zero) || written != (uint)count)
                {
                    ThrowLastError();
                }
            }

            private void Seek(long offset)
            {
                if (!SetFilePointerEx(_handle, offset, out _, FILE_BEGIN)) ThrowLastError();
            }

            private static void ThrowLastError()
                => throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);

            public void Dispose() => _handle.Dispose();
        }

        #endregion

        #region Win32 API

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint CREATE_ALWAYS = 2;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
        private const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;
        private const uint FILE_BEGIN = 0;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, uint bytesToRead,
            out uint bytesRead, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(SafeFileHandle handle, IntPtr buffer, uint bytesToWrite,
            out uint bytesWritten, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFilePointerEx(SafeFileHandle handle, long distanceToMove,
            out long newFilePointer, uint moveMethod);

        #endregion
    }
}
