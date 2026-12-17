// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify it under the terms of
// the GNU General Public License as published by the Free Software Foundation,
// either version 3 of the License, or (at your option) any later version.
//
// FlyDisk is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with FlyDisk.  If not, see <https://www.gnu.org/licenses/>.

namespace FlyDisk.Engine
{
    /// <summary>源盘 SMART 写入计数证据（W8.2-3 fail-closed）。</summary>
    public enum L2CounterEvidence
    {
        /// <summary>读不到 / 未证明活性 / 无基线（一律视为不可信，不再按内建盘放行）。</summary>
        Unknown = 0,
        /// <summary>可读、可靠、与账本基线相等。</summary>
        Matching = 1,
        /// <summary>可读、可靠、但与账本基线不一致。</summary>
        Changed = 2,
    }

    /// <summary>L2 账本可信判定结果（可测试的纯逻辑）。</summary>
    public sealed class L2TrustDecision
    {
        public bool Trusted { get; init; }
        public string ReasonKey { get; init; } = string.Empty;
        public bool BypassEligible { get; init; }
        public ulong StoredWritten { get; init; }
        public ulong CurrentWritten { get; init; }
    }

    /// <summary>
    /// W8.2-3：L2 账本可信判据（fail-closed）。设备类型（内建/移动/热插拔）不再影响
    /// “读不到 SMART / 无基线 / 未证明可靠”的结论——一律不可信，进入校验 / 清空 / 中止；
    /// 风险接受只能由界面 T6 强警告后显式确认并审计。
    /// </summary>
    public static class L2TrustPolicy
    {
        public static L2TrustDecision Evaluate(L2LedgerStatus status, BlockSourceInfo source,
            L2CounterEvidence counters, ulong storedWritten = 0, ulong currentWritten = 0)
        {
            if (status == L2LedgerStatus.NoLedger)
                return new L2TrustDecision { Trusted = true };
            if (status == L2LedgerStatus.Stale)
                return new L2TrustDecision { ReasonKey = "engine.start.l2LedgerStale", BypassEligible = false };
            if (status == L2LedgerStatus.Dirty)
                return new L2TrustDecision { ReasonKey = "engine.l2.stampMismatch", BypassEligible = false };
            // W9：Recovered = 检查点+日志尾部完整但没有 Clean 提交；与 Clean 走同一套源盘证据门，
            // 盘原本联机 / SMART 计数 Unknown/Changed 仍 fail-closed（不绕过 W8.2-3）。
            if (status != L2LedgerStatus.Clean && status != L2LedgerStatus.Recovered)
                return new L2TrustDecision { ReasonKey = "engine.l2.ledgerInconsistent", BypassEligible = false };

            if (source.WasOnline)
                return new L2TrustDecision { ReasonKey = "engine.start.l2OnlineNeedsVerify", BypassEligible = true };

            switch (counters)
            {
                case L2CounterEvidence.Matching:
                    return new L2TrustDecision { Trusted = true };
                case L2CounterEvidence.Changed:
                    return new L2TrustDecision
                    {
                        ReasonKey = "engine.start.l2SourceWritesChanged",
                        BypassEligible = true,
                        StoredWritten = storedWritten,
                        CurrentWritten = currentWritten,
                    };
                default:
                    // 读不到 / 未证明可靠 / 无基线 / 可移动 / 热插拔 / 内建盘：一律不可信（fail-closed）。
                    return new L2TrustDecision { ReasonKey = "engine.start.l2SourceWritesUnknown", BypassEligible = true };
            }
        }
    }
}
