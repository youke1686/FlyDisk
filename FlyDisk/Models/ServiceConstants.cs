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

namespace FlyDisk.Models
{
    /// <summary>
    /// 全局常量：单进程形态下就是本程序自己的名称、路径与尺寸约定。
    /// （阶段一时它叫"服务常量"、由 UI 与服务两个进程共用；单进程后只剩路径与尺寸两类事实。）
    /// </summary>
    public static class ServiceConstants
    {
        /// <summary>
        /// 缓存块的**默认**字节数（4 KiB）。块大小现在是**每次会话按块几何推导**的实例属性
        /// （见 <see cref="BlockGeometry"/>），这里只是"没有 L2 时取最接近 4 KiB"与 UI 估算的基准值。
        /// </summary>
        public const int DefaultBlockSize = BlockGeometry.MinBlockBytes;

        /// <summary>块字节数下限（= 4 KiB），与 <see cref="BlockGeometry.MinBlockBytes"/> 同源</summary>
        public const int MinBlockSize = BlockGeometry.MinBlockBytes;

        /// <summary>块字节数上限（= 1 MiB），与 <see cref="BlockGeometry.MaxBlockBytes"/> 同源</summary>
        public const int MaxBlockSize = BlockGeometry.MaxBlockBytes;

        /// <summary>
        /// Slab 的**目标**大小（64 MiB）。**不特指某种介质**：L1 非托管内存池按它向系统申请 / 归还内存，
        /// L2 容器按它整块增长 / 截断（见 docs/L2容器按需增长与容量缩放_设计.md）。
        /// 实际 Slab 字节数 =「装得下的整数个块」（见 <see cref="BlockGeometry.SlabBytes"/>）：
        /// 非 2 幂块下会略小于 64 MiB，每个 Slab 浪费不足一个块。
        /// </summary>
        public const int TargetSlabSize = 64 * 1024 * 1024;

        /// <summary>
        /// SSD 二级缓存（L2）在缓存盘上的目录名。UI 用"缓存盘 + 该目录名"组合出 `SsdCachePath`，
        /// 引擎按该目录存放容器（cache.dat）与索引（index.bin）——见 关于内存缓存的进一步讨论.md §7.5。
        /// </summary>
        public const string SsdCacheDirectoryName = "FlyDisk.Cache";

        /// <summary>
        /// 共享数据目录（%ProgramData%\FlyDisk）：放配置文件与诊断日志。
        /// 仍在 ProgramData 而不是用户目录——它曾经是"UI 与服务两进程共享"的落点，
        /// 现在只有一个进程，但路径保持不变（避免老配置与诊断日志被遗落在别处）。
        /// </summary>
        public static readonly string DataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "FlyDisk");

        /// <summary>
        /// 配置格式版本（用户可手改的 config.json；不符就出厂重置）。
        /// W8.2-10（C-4）：2 -> 3，v2 配置由 ConfigService 保留迁移并给出一次性变更提示。
        /// 2026-12-17（L1 方案 A）：3 -> 4，迁移时默认关闭 L1 读缓存与预热，并给出一次性提示。
        /// </summary>
        public const int ConfigSchemaVersion = 4;

        /// <summary>状态格式版本（程序维护的 state.json；不符就重置状态）</summary>
        public const int StateSchemaVersion = 1;

        /// <summary>配置文件路径（用户可手动修改；本程序启动时读取）</summary>
        public static readonly string ConfigFilePath = Path.Combine(DataDirectory, "config.json");

        /// <summary>程序本地状态文件路径（确认标记、上次选盘、设备派生快照；不应手改）</summary>
        public static readonly string StateFilePath = Path.Combine(DataDirectory, "state.json");

        /// <summary>
        /// 展示用的容量串（**1024 进制**，标 GiB / MiB，见 AGENTS.md §4.4 的"标注必须与进制一致"）。
        /// 放在这里是为了让界面各处只有一份实现（选盘对话框、设置 / 管理 L2、启动日志）。
        /// </summary>
        public static string FormatBytes(long bytes)
            => bytes >= 1024L * 1024 * 1024
                ? $"{bytes / 1024.0 / 1024 / 1024:F1} GiB"
                : $"{bytes / 1024.0 / 1024:F0} MiB";
    }
}
