// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DiskAccessLibrary.Win32;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk.Rescue
{
    internal sealed class RescueDisk
    {
        public int Number { get; init; }
        public string VendorId { get; set; } = string.Empty;
        public string ProductId { get; set; } = string.Empty;
        public string SerialNumber { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public int BytesPerSector { get; set; }
        public bool OnlineKnown { get; set; }
        public bool IsOnline { get; set; }
        public bool IsReadOnly { get; set; }
        public string Error { get; set; } = string.Empty;
        public List<string> DriveLetters { get; } = new();

        public string Model
        {
            get
            {
                string vendor = VendorId.Trim();
                string product = ProductId.Trim();
                if (vendor.Length == 0) return product;
                if (product.Length == 0) return vendor;
                return vendor + " " + product;
            }
        }

        /// <summary>与主程序 PhysicalDiskHandle.DescribeIdentity 同口径：型号|序列号；无序列号为空</summary>
        public string Identity => SerialNumber.Length > 0 ? $"{Model}|{SerialNumber}" : string.Empty;

        public string SizeText
        {
            get
            {
                if (SizeBytes <= 0) return "容量未知";
                double gib = SizeBytes / 1024.0 / 1024 / 1024;
                return gib >= 1 ? $"{gib:F1} GiB" : $"{SizeBytes / 1024.0 / 1024:F0} MiB";
            }
        }
    }

    /// <summary>
    /// 救援工具的磁盘只读探测与联机操作。与主程序保持同一套 IOCTL 语义（persist=true），
    /// 但**绝不**调用会脱机/独占的打开路径——救援工具只改“联机”这一个磁盘属性。
    /// </summary>
    internal static class RescueDiskAccess
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        private static SafeFileHandle CreateProbeHandle(int diskNumber)
            => CreateFile($@"\\.\PhysicalDrive{diskNumber}", GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);

        private static SafeFileHandle CreateAttributeHandle(int diskNumber)
            => CreateFile($@"\\.\PhysicalDrive{diskNumber}", GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);

        private static SafeFileHandle CreateVolumeHandle(string root)
            => CreateFile(@"\\.\" + root.TrimEnd('\\', '/'), GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);

        public static List<RescueDisk> Enumerate()
        {
            var disks = new List<RescueDisk>();
            List<int> numbers;
            try
            {
                numbers = PhysicalDiskControl.GetPhysicalDiskIndexList();
            }
            catch (Exception ex)
            {
                var fallback = new List<RescueDisk>
                {
                    new() { Number = -1, Error = $"枚举物理磁盘失败：{ex.Message}" },
                };
                return fallback;
            }

            foreach (int number in numbers)
            {
                RescueDisk disk = Probe(number);
                disks.Add(disk);
            }

            FillDriveLetters(disks);
            return disks;
        }

        public static RescueDisk Probe(int diskNumber)
        {
            var disk = new RescueDisk { Number = diskNumber };
            try
            {
                using SafeFileHandle probe = CreateProbeHandle(diskNumber);
                if (probe.IsInvalid)
                {
                    disk.Error = $"打开磁盘失败：{LastErrorText()}";
                    return disk;
                }

                try
                {
                    var geometry = PhysicalDiskControl.GetDiskGeometryAndSize(probe, out long size);
                    disk.BytesPerSector = (int)geometry.BytesPerSector;
                    disk.SizeBytes = size;
                }
                catch (Exception ex)
                {
                    disk.Error = $"读取容量/扇区失败：{ex.Message}";
                }

                try
                {
                    disk.IsOnline = PhysicalDiskControl.GetOnlineStatus(probe, out bool isReadOnly);
                    disk.IsReadOnly = isReadOnly;
                    disk.OnlineKnown = true;
                }
                catch (Exception ex)
                {
                    if (disk.Error.Length == 0) disk.Error = $"读取在线状态失败：{ex.Message}";
                }

                try
                {
                    STORAGE_DEVICE_DESCRIPTOR descriptor = PhysicalDiskControl.GetDeviceDescriptor(probe);
                    disk.VendorId = ReadDescriptorString(descriptor, descriptor.VendorIdOffset);
                    disk.ProductId = ReadDescriptorString(descriptor, descriptor.ProductIdOffset);
                    disk.SerialNumber = ReadDescriptorString(descriptor, descriptor.SerialNumberOffset);
                }
                catch
                {
                    // 设备身份读不到时仍显示磁盘，只是不能按身份匹配
                }
            }
            catch (Exception ex)
            {
                disk.Error = $"探测异常：{ex.Message}";
            }
            return disk;
        }

        private static string ReadDescriptorString(STORAGE_DEVICE_DESCRIPTOR descriptor, uint fieldOffset)
        {
            if (fieldOffset == 0 || fieldOffset == 0xFFFFFFFF) return string.Empty;
            byte[]? raw = descriptor.RawDeviceProperties;
            if (raw == null || raw.Length == 0) return string.Empty;

            int offset = (int)fieldOffset - Marshal.SizeOf(typeof(STORAGE_DEVICE_DESCRIPTOR));
            if (offset < 0 || offset >= raw.Length) return string.Empty;

            int end = offset;
            while (end < raw.Length && raw[end] != 0) end++;
            if (end == offset) return string.Empty;
            return Encoding.Latin1.GetString(raw, offset, end - offset).Trim();
        }

        private static void FillDriveLetters(List<RescueDisk> disks)
        {
            var byDisk = new Dictionary<int, List<string>>();
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!drive.IsReady) continue;
                        if (!TryGetDiskNumberOfVolume(drive.Name, out int diskNumber)) continue;
                        if (!byDisk.TryGetValue(diskNumber, out List<string>? letters))
                            byDisk[diskNumber] = letters = new List<string>();
                        letters.Add(drive.Name.TrimEnd('\\', '/'));
                    }
                    catch
                    {
                        // 单个卷读取失败不影响其它卷
                    }
                }
            }
            catch
            {
                // DriveInfo 枚举失败不影响磁盘列表
            }

            foreach (RescueDisk disk in disks)
            {
                if (!byDisk.TryGetValue(disk.Number, out List<string>? letters)) continue;
                letters.Sort(StringComparer.OrdinalIgnoreCase);
                disk.DriveLetters.AddRange(letters);
            }
        }

        public static bool TryGetDiskNumberOfVolume(string volumeRoot, out int diskNumber)
        {
            diskNumber = -1;
            try
            {
                string root = (volumeRoot ?? string.Empty).TrimEnd('\\', '/');
                if (root.Length == 0) return false;
                using SafeFileHandle handle = CreateVolumeHandle(root);
                if (handle.IsInvalid) return false;
                diskNumber = (int)PhysicalDiskControl.GetDeviceNumber(handle).DeviceNumber;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static int GetSystemDiskNumber()
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            return TryGetDiskNumberOfVolume(root, out int disk) ? disk : -1;
        }

        public static int GetProgramDiskNumber()
        {
            string root = Path.GetPathRoot(AppContext.BaseDirectory) ?? @"C:\";
            return TryGetDiskNumberOfVolume(root, out int disk) ? disk : -1;
        }

        /// <summary>
        /// 把被 FlyDisk 脱机的物理盘重新联机。与主程序 PhysicalDiskHandle.TryOnline 同口径：
        /// persist=true（否则重启后又会变回脱机），随后触发一次 IOCTL_DISK_UPDATE_PROPERTIES。
        /// 只改 OFFLINE 位，不清 READ_ONLY 位。返回 false 时 error 给出可读原因。
        /// </summary>
        public static bool TryOnline(int diskNumber, out string error)
        {
            error = string.Empty;
            try
            {
                using SafeFileHandle probe = CreateAttributeHandle(diskNumber);
                if (probe.IsInvalid)
                {
                    error = $"打开磁盘属性句柄失败：{LastErrorText()}";
                    return false;
                }

                if (!PhysicalDiskControl.SetOnlineStatus(probe, online: true, persist: true))
                {
                    error = $"设置联机状态失败：{LastErrorText()}";
                    return false;
                }

                try
                {
                    if (!PhysicalDiskControl.UpdateDiskProperties(probe))
                    {
                        // 非致命：盘已联机，只是重新枚举失败
                    }
                }
                catch
                {
                    // 非致命
                }

                return true;
            }
            catch (Exception ex)
            {
                error = $"联机异常：{ex.Message}";
                return false;
            }
        }

        private static string LastErrorText()
        {
            int code = Marshal.GetLastWin32Error();
            try
            {
                return $"{code}（{new Win32Exception(code).Message}）";
            }
            catch
            {
                return code.ToString();
            }
        }
    }
}
