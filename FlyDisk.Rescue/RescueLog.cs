// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.IO;

namespace FlyDisk.Rescue
{
    /// <summary>
    /// 救援工具自己的操作日志（%ProgramData%\FlyDisk\rescue.log）。
    /// 只记录用户触发的检查/恢复/修复动作及其结果，不改主程序的 debug-security.log / crash.log。
    /// </summary>
    internal static class RescueLog
    {
        private static readonly object Gate = new object();

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(RescueSettings.DataDirectory);
                    File.AppendAllText(
                        RescueSettings.RescueLogPath,
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
                }
            }
            catch
            {
                // 日志失败不影响救援动作
            }
        }
    }
}
