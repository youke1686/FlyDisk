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
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace FlyDisk
{
    /// <summary>
    /// 整个界面共用的动画时钟（2026-12-15，借鉴 Velt 的动画调度方式）。
    ///
    /// 规则：
    /// * 只有一个 WinForms Timer；没有订阅者时立即停止，不常驻空转；
    /// * 用 Stopwatch 计算真实 dt，并限制在 1–50 ms，掉帧时不会跳变；
    /// * 动画期间 timeBeginPeriod(1)，停止后 timeEndPeriod(1)；
    /// * 回调返回 false 即自动退订，平时不创建每帧临时对象。
    /// </summary>
    internal sealed class UiAnimationClock : IDisposable
    {
        private sealed class Subscription : IDisposable
        {
            private readonly UiAnimationClock _owner;
            public readonly Func<double, bool> Callback;
            public bool Active = true;

            public Subscription(UiAnimationClock owner, Func<double, bool> callback)
            {
                _owner = owner;
                Callback = callback;
            }

            public void Dispose()
            {
                if (!Active) return;
                Active = false;
                _owner.Remove(this);
            }
        }

        private static readonly Lazy<UiAnimationClock> LazyInstance = new(() => new UiAnimationClock());
        private const int FrameIntervalMs = 15;

        private readonly Timer _timer;
        private readonly Stopwatch _stopwatch = new();
        private readonly List<Subscription> _subscriptions = new();
        private long _lastTicks;
        private bool _periodActive;

        public static UiAnimationClock Shared => LazyInstance.Value;

        private UiAnimationClock()
        {
            _timer = new Timer { Interval = FrameIntervalMs };
            _timer.Tick += OnTick;
        }

        public bool IsRunning => _timer.Enabled;

        public IDisposable Subscribe(Func<double, bool> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            var subscription = new Subscription(this, callback);
            _subscriptions.Add(subscription);
            if (!_timer.Enabled) StartTimer();
            return subscription;
        }

        /// <summary>指数趋近的步进比例：rate 越大越快，dt 越大这一步越大。</summary>
        public static double Decay(double rate, double dt) => 1d - Math.Exp(-rate * dt);

        private void StartTimer()
        {
            if (!_periodActive)
            {
                _periodActive = true;
                _ = TimeBeginPeriod(1);
            }
            _stopwatch.Restart();
            _lastTicks = 0;
            _timer.Start();
        }

        private void StopTimer()
        {
            _timer.Stop();
            _stopwatch.Stop();
            if (_periodActive)
            {
                _periodActive = false;
                _ = TimeEndPeriod(1);
            }
        }

        private void OnTick(object? sender, EventArgs e)
        {
            long now = _stopwatch.ElapsedTicks;
            double dt = _lastTicks == 0
                ? 1d / 60d
                : (now - _lastTicks) / (double)Stopwatch.Frequency;
            _lastTicks = now;
            dt = Math.Clamp(dt, 0.001d, 0.05d);

            // 倒序遍历，允许回调在内部退订自己；回调抛异常时只退订该订阅，不拖垮整个 UI。
            for (int i = _subscriptions.Count - 1; i >= 0; i--)
            {
                if (i >= _subscriptions.Count) continue;
                Subscription sub = _subscriptions[i];
                if (!sub.Active) continue;
                bool keep;
                try
                {
                    keep = sub.Callback(dt);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("UiAnimationClock callback failed: " + ex);
                    keep = false;
                }
                if (!keep && sub.Active) sub.Dispose();
            }

            if (_subscriptions.Count == 0) StopTimer();
        }

        private void Remove(Subscription subscription)
        {
            _subscriptions.Remove(subscription);
            if (_subscriptions.Count == 0 && _timer.Enabled) StopTimer();
        }

        public void Dispose()
        {
            StopTimer();
            _timer.Tick -= OnTick;
            _timer.Dispose();
        }

        #region Win32 API

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint milliseconds);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint milliseconds);

        #endregion
    }
}
