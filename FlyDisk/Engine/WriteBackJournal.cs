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

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FlyDisk.Localization;

namespace FlyDisk.Engine
{
    /// <summary>写回日志里的一段连续块（W8.2-1：重放范围用于启动时作废 L1/L2）。</summary>
    public readonly record struct BlockRange(long FirstBlock, int BlockCount);

    /// <summary>写回日志头（W8.2-1，v2 64 B；v1 仅兼容读取）。</summary>
    public sealed class JournalHeaderInfo
    {
        public string Path { get; set; } = string.Empty;
        public bool Exists { get; set; }
        public long Length { get; set; }
        public bool HeaderValid { get; set; }
        public int Version { get; set; }
        public int HeaderSize { get; set; }
        public int BlockSize { get; set; }
        public long DiskSize { get; set; }
        public long IdentityHash { get; set; }
        public int BytesPerSector { get; set; }
        public long SessionId { get; set; }
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>只读检查结果（不写盘、不改日志）。</summary>
    public sealed class JournalInspection
    {
        public JournalHeaderInfo Header { get; set; } = new();
        public int RecordCount { get; set; }
        public int BlockCount { get; set; }
        public long FirstBlock { get; set; } = -1;
        public long LastBlock { get; set; } = -1;
        public bool TailCorrupt { get; set; }
        public string TailReason { get; set; } = string.Empty;
        public long ValidLength { get; set; }
        public List<BlockRange> Ranges { get; set; } = new();

        /// <summary>有需要用户处理的已确认写/损坏尾巴/无法解析的日志（空头不算）。</summary>
        public bool RequiresAttention =>
            Header.Exists && (!Header.HeaderValid || RecordCount > 0 || TailCorrupt || Header.Length > Header.HeaderSize);
    }

    /// <summary>一次重放的结果。</summary>
    public sealed class JournalReplayResult
    {
        public bool Success { get; set; }
        public int ReplayedBlocks { get; set; }
        public int RecordCount { get; set; }
        public long FailedFirstBlock { get; set; } = -1;
        public long FailedLastBlock { get; set; } = -1;
        public string Error { get; set; } = string.Empty;
        public List<BlockRange> Ranges { get; set; } = new();
    }

    /// <summary>重放日志失败（引擎保留日志，界面据此让用户在再试/忽略/先终止里选择）。</summary>
    [Serializable]
    public sealed class JournalReplayException : IOException
    {
        public string Path { get; }
        public JournalReplayResult Result { get; }

        public JournalReplayException(string path, JournalReplayResult result)
            : base(Locale.T("engine.journal.replayFailed", path,
                result.FailedFirstBlock, result.FailedLastBlock, result.Error))
        {
            Path = path;
            Result = result;
        }
    }

    /// <summary>发现非空日志，但启动前没有用户作出明确选择（fail-closed）。</summary>
    [Serializable]
    public sealed class JournalDirectiveRequiredException : InvalidOperationException
    {
        public int PendingBlocks { get; }

        public JournalDirectiveRequiredException(int pendingBlocks)
            : base(Locale.T("engine.journal.directiveRequired", pendingBlocks))
        {
            PendingBlocks = pendingBlocks;
        }
    }

    /// <summary>
    /// W6-3 的写回日志（每盘一个 `wb.journal`，放在该盘 L2 缓存目录里）。
    ///
    /// **W8.2-1（v2）**：头由 32 B 扩为 64 B，写入 64 位盘身份散列、磁盘几何（块大小/容量/扇区大小）
    /// 与可选会话标识；v1 头仅兼容**读取**（不迁移、不静默信任，一律走 T6 强警告）。
    /// 重放不再是构造 <see cref="CachedPhysicalDisk"/> 的副作用，而是启动链的显式步骤
    /// （见 <see cref="WriteBackJournal.ReplayFile"/>）。
    /// L2「清空」永不删除/修改日志；只有重放成功自截断，或用户在 T6 二次强确认后选择忽略才删除。
    ///
    /// 文件布局（小端）：
    /// <code>
    /// Header v2 (64 B): "FDWB" | version=2 | blockSize | diskSize | headerSize=64 |
    ///                   identityHash(8) | bytesPerSector(4) | reserved(4) | sessionId(8) | reserved(24)
    /// Header v1 (32 B): "FDWB" | version=1 | blockSize | diskSize | headerSize=32 | reserved(8)
    /// Record (24 B + data): firstBlock(8) | blockCount(4) | dataLength(4) | crc32(4) | reserved(4)
    /// </code>
    ///
    /// 记录只在**尾部**追加。崩溃留下的半条记录/CRC 不符/字段非法视为日志终点。
    ///
    /// **性能口径（2026-12-07 修正）**：一条记录 = 若干次 Write + **一次** Flush(true)。
    /// 文件**绝不能**用 `FileOptions.WriteThrough` 打开（实测 4 MB/s 封顶）。
    /// </summary>
    internal sealed class WriteBackJournal : IDisposable
    {
        public const string FileName = "wb.journal";

        public const int HeaderSizeV1 = 32;
        public const int HeaderSizeV2 = 64;
        public const int HeaderSize = HeaderSizeV2;
        public const int VersionV1 = 1;
        public const int VersionV2 = 2;
        public const int CurrentVersion = VersionV2;
        internal const int RecordHeaderSize = 24;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("FDWB");

        /// <summary>单条记录上限（防止坏头导致一次性分配过大）。</summary>
        /// <summary>W8.2-10（C-3）：单条记录硬上限 8 MiB（超限视为日志终点，防重放超大分配）。</summary>
        public const int MaxRecordBytes = 8 * 1024 * 1024;

        /// <summary>日志文件软上限；超过时先刷源盘、截断日志，再继续追加。</summary>
        public const long MaxJournalBytes = 256L * 1024 * 1024;

        /// <summary>
        /// 测试用软上限覆盖（默认 0 = 用 <see cref="MaxJournalBytes"/>）。仅内部测试注入，不暴露给用户配置。
        /// </summary>
        internal static long SoftLimitOverrideBytes;

        /// <summary>当前生效的日志软上限。</summary>
        public static long EffectiveMaxJournalBytes
            => SoftLimitOverrideBytes > 0 ? SoftLimitOverrideBytes : MaxJournalBytes;

        /// <summary>
        /// 故障注入钩子（默认 null = no-op）：参数为操作名与序号/偏移；测试可抛出 IOException 模拟
        /// 写到一半失败、fsync 失败、SetLength 失败（W8.2-2）。不暴露给用户配置。
        /// </summary>
        internal static Action<string, long>? StreamFaultHook;

        private static void TriggerFault(string operation, long value)
            => StreamFaultHook?.Invoke(operation, value);

        private readonly FileStream _stream;
        private readonly int _blockSize;
        private readonly long _diskSize;
        private readonly long _identityHash;
        private readonly int _bytesPerSector;
        private readonly long _sessionId;
        private bool _faulted;
        private bool _disposed;

        public WriteBackJournal(string path, int blockSize, long diskSizeBytes)
            : this(path, blockSize, diskSizeBytes, 0, 0, 0)
        {
        }

        public WriteBackJournal(string path, int blockSize, long diskSizeBytes,
            long identityHash, int bytesPerSector, long sessionId = 0)
        {
            if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));
            _blockSize = blockSize;
            _diskSize = diskSizeBytes;
            _identityHash = identityHash;
            _bytesPerSector = bytesPerSector;
            _sessionId = sessionId != 0 ? sessionId : DateTime.UtcNow.Ticks;

            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // **刻意不用 FileOptions.WriteThrough**（2026-12-07 真机实测）。耐久性由 Append 末尾的 Flush(true) 保证。
            _stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096,
                FileOptions.None);
            try
            {
                OpenOrCreateHeader();
            }
            catch
            {
                _stream.Dispose();
                throw;
            }
        }

        /// <summary>当前文件长度（字节）。</summary>
        public long Length
        {
            get
            {
                if (_faulted) throw new IOException(Locale.T("engine.journal.faulted"));
                return _stream.Length;
            }
        }

        /// <summary>当前头长度（v2 固定 64 B；打开旧 v1 空日志会先升级为 v2）。</summary>
        public int CurrentHeaderSize => HeaderSizeV2;

        /// <summary>路径（诊断用）。</summary>
        public string FilePath => _stream.Name;

        private void OpenOrCreateHeader()
        {
            long length = _stream.Length;
            if (length < HeaderSizeV1)
            {
                // 新建 / 创建到一半就断电：没有完整头，也不可能有记录，直接写一份干净 v2 空头。
                _stream.SetLength(0);
                WriteHeader();
                return;
            }

            var header = new JournalHeaderInfo { Path = _stream.Name, Exists = true, Length = length };
            if (!TryParseHeader(_stream, length, header, out int headerSize))
                throw new InvalidDataException(Locale.T("engine.journal.badHeader", _stream.Name));

            bool geometryMatch = header.BlockSize == _blockSize && header.DiskSize == _diskSize;
            if (header.Version == VersionV1)
            {
                if (!geometryMatch)
                    throw new InvalidDataException(Locale.T("engine.journal.badHeader", _stream.Name));
                if (length == headerSize)
                {
                    // 空 v1 头：没有数据需要保护，直接升级为 v2 头。
                    _stream.SetLength(0);
                    WriteHeader();
                    return;
                }
                // 非空 v1 日志必须先经启动链的 T6 处理（重放或明确忽略），不能在追加构造器里静默续写。
                throw new InvalidDataException(Locale.T("engine.journal.badHeader", _stream.Name));
            }

            bool identityMatch = header.IdentityHash == _identityHash &&
                                 (_bytesPerSector <= 0 || header.BytesPerSector == _bytesPerSector);
            if (length == headerSize)
            {
                if (!geometryMatch || !identityMatch)
                {
                    // 空日志头（无记录）：重写为当前盘/几何的 v2 头是安全的。
                    _stream.SetLength(0);
                    WriteHeader();
                    return;
                }
            }
            else if (!geometryMatch || !identityMatch)
            {
                throw new InvalidDataException(Locale.T("engine.journal.badHeader", _stream.Name));
            }

            _stream.Position = length;
        }

        private void WriteHeader()
        {
            WriteHeaderBytes(_stream, _blockSize, _diskSize, _identityHash, _bytesPerSector, _sessionId);
            _stream.SetLength(HeaderSizeV2);
            _stream.Position = HeaderSizeV2;
            _stream.Flush(true);
        }

        internal static void WriteHeaderBytes(Stream stream, int blockSize, long diskSize,
            long identityHash, int bytesPerSector, long sessionId)
        {
            byte[] header = new byte[HeaderSizeV2];
            Array.Copy(Magic, header, Magic.Length);
            BitConverter.TryWriteBytes(header.AsSpan(4, 4), VersionV2);
            BitConverter.TryWriteBytes(header.AsSpan(8, 4), blockSize);
            BitConverter.TryWriteBytes(header.AsSpan(12, 8), diskSize);
            BitConverter.TryWriteBytes(header.AsSpan(20, 4), HeaderSizeV2);
            BitConverter.TryWriteBytes(header.AsSpan(24, 8), identityHash);
            BitConverter.TryWriteBytes(header.AsSpan(32, 4), bytesPerSector);
            BitConverter.TryWriteBytes(header.AsSpan(40, 8), sessionId != 0 ? sessionId : DateTime.UtcNow.Ticks);
            stream.Position = 0;
            stream.Write(header, 0, header.Length);
        }

        /// <summary>只读解析日志头与记录（不修改文件；失败/尾巴只作为检查结果返回）。</summary>
        public static JournalInspection Inspect(string path)
        {
            var result = new JournalInspection();
            var header = new JournalHeaderInfo { Path = path };
            result.Header = header;
            try
            {
                if (!File.Exists(path)) return result;
                header.Exists = true;

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                header.Length = fs.Length;
                if (!TryParseHeader(fs, fs.Length, header, out int headerSize))
                {
                    result.TailCorrupt = true;
                    result.TailReason = string.IsNullOrEmpty(header.Error) ? "bad-header" : header.Error;
                    result.ValidLength = 0;
                    return result;
                }
                header.HeaderValid = true;
                result.ValidLength = headerSize;

                long pos = headerSize;
                long total = fs.Length;
                long capacityBlocks = (header.DiskSize + header.BlockSize - 1) / header.BlockSize;
                byte[] recordHeader = new byte[RecordHeaderSize];
                byte[] buffer = new byte[64 * 1024];

                while (pos + RecordHeaderSize <= total)
                {
                    long recordStart = pos;
                    fs.Position = pos;
                    if (!ReadExactly(fs, recordHeader, 0, RecordHeaderSize))
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "truncated-record";
                        break;
                    }

                    long firstBlock = BitConverter.ToInt64(recordHeader, 0);
                    int blockCount = BitConverter.ToInt32(recordHeader, 8);
                    int dataLength = BitConverter.ToInt32(recordHeader, 12);
                    uint expectedCrc = BitConverter.ToUInt32(recordHeader, 16);

                    if (firstBlock < 0 || blockCount <= 0 || dataLength <= 0 ||
                        dataLength != (long)blockCount * header.BlockSize ||
                        dataLength > MaxRecordBytes ||
                        firstBlock + blockCount > capacityBlocks)
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "bad-record-header";
                        break;
                    }
                    if (recordStart + RecordHeaderSize + (long)dataLength > total)
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "truncated-record";
                        break;
                    }

                    uint crc = Crc32.Start();
                    crc = Crc32.Update(crc, recordHeader, 0, 16);
                    long remaining = dataLength;
                    bool readOk = true;
                    while (remaining > 0)
                    {
                        int want = (int)Math.Min(buffer.Length, remaining);
                        int n = fs.Read(buffer, 0, want);
                        if (n != want)
                        {
                            readOk = false;
                            break;
                        }
                        crc = Crc32.Update(crc, buffer, 0, n);
                        remaining -= n;
                    }
                    if (!readOk)
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "truncated-record";
                        break;
                    }
                    crc = Crc32.Finish(crc);
                    if (crc != expectedCrc)
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "crc-mismatch";
                        break;
                    }

                    result.RecordCount++;
                    result.BlockCount += blockCount;
                    if (result.FirstBlock < 0) result.FirstBlock = firstBlock;
                    result.LastBlock = firstBlock + blockCount - 1;
                    result.Ranges.Add(new BlockRange(firstBlock, blockCount));
                    pos = recordStart + RecordHeaderSize + (long)dataLength;
                    result.ValidLength = pos;
                }

                if (pos < total && !result.TailCorrupt)
                {
                    result.TailCorrupt = true;
                    result.TailReason = "truncated-record";
                }
            }
            catch (Exception ex)
            {
                header.Error = ex.Message;
                result.TailCorrupt = true;
                result.TailReason = "read-error";
            }
            return result;
        }

        /// <summary>
        /// 独立重放入口（启动链显式调用，不依赖本次模式/是否启用 L2）：
        /// 校验头与几何/身份后，把有效记录按顺序写到源盘；全部成功后才截回文件头（v1 头同时升级为 v2）。
        /// 源写失败返回失败结果（含失败块号区间）且**不截断**；重试是幂等的。
        /// </summary>
        public static JournalReplayResult ReplayFile(string path, IBlockSource source,
            long expectedIdentityHash, int expectedBytesPerSector, Action<long, int>? invalidateCache = null)
        {
            var result = new JournalReplayResult();
            try
            {
                if (!File.Exists(path))
                {
                    result.Error = Locale.T("engine.journal.badHeader", path);
                    return result;
                }

                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var header = new JournalHeaderInfo { Path = path, Exists = true, Length = fs.Length };
                if (!TryParseHeader(fs, fs.Length, header, out int headerSize))
                {
                    result.Error = Locale.T("engine.journal.badHeader", path);
                    return result;
                }
                if (header.DiskSize != source.SizeBytes || header.BlockSize <= 0)
                {
                    result.Error = Locale.T("engine.journal.badHeader", path);
                    return result;
                }
                if (expectedBytesPerSector > 0 && source.BytesPerSector != expectedBytesPerSector)
                {
                    result.Error = Locale.T("engine.journal.badHeader", path);
                    return result;
                }
                if (header.Version == VersionV2)
                {
                    if (expectedIdentityHash != 0 && header.IdentityHash != expectedIdentityHash)
                    {
                        result.Error = Locale.T("engine.journal.badHeader", path);
                        return result;
                    }
                    if (expectedBytesPerSector > 0 && header.BytesPerSector != expectedBytesPerSector)
                    {
                        result.Error = Locale.T("engine.journal.badHeader", path);
                        return result;
                    }
                }
                else if (header.Version != VersionV1)
                {
                    result.Error = Locale.T("engine.journal.badHeader", path);
                    return result;
                }

                long pos = headerSize;
                long total = fs.Length;
                long capacityBlocks = (header.DiskSize + header.BlockSize - 1) / header.BlockSize;
                byte[] recordHeader = new byte[RecordHeaderSize];

                while (pos + RecordHeaderSize <= total)
                {
                    long recordStart = pos;
                    fs.Position = pos;
                    if (!ReadExactly(fs, recordHeader, 0, RecordHeaderSize)) break;

                    long firstBlock = BitConverter.ToInt64(recordHeader, 0);
                    int blockCount = BitConverter.ToInt32(recordHeader, 8);
                    int dataLength = BitConverter.ToInt32(recordHeader, 12);
                    uint expectedCrc = BitConverter.ToUInt32(recordHeader, 16);

                    if (firstBlock < 0 || blockCount <= 0 || dataLength <= 0 ||
                        dataLength != (long)blockCount * header.BlockSize ||
                        dataLength > MaxRecordBytes ||
                        firstBlock + blockCount > capacityBlocks)
                    {
                        break;
                    }
                    if (recordStart + RecordHeaderSize + (long)dataLength > total) break;

                    byte[] data = new byte[dataLength];
                    if (!ReadExactly(fs, data, 0, dataLength)) break;

                    uint crc = Crc32.Start();
                    crc = Crc32.Update(crc, recordHeader, 0, 16);
                    crc = Crc32.Update(crc, data, 0, data.Length);
                    crc = Crc32.Finish(crc);
                    if (crc != expectedCrc) break;

                    try
                    {
                        for (int i = 0; i < blockCount; i++)
                        {
                            long blockIndex = firstBlock + i;
                            long offset = blockIndex * (long)header.BlockSize;
                            int valid = (int)Math.Min(header.BlockSize, source.SizeBytes - offset);
                            if (valid <= 0) continue;
                            source.Write(offset, data, i * header.BlockSize, valid);
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Success = false;
                        result.FailedFirstBlock = firstBlock;
                        result.FailedLastBlock = firstBlock + blockCount - 1;
                        result.Error = ex.Message;
                        return result;
                    }

                    invalidateCache?.Invoke(firstBlock, blockCount);
                    result.RecordCount++;
                    result.ReplayedBlocks += blockCount;
                    result.Ranges.Add(new BlockRange(firstBlock, blockCount));
                    pos = recordStart + RecordHeaderSize + (long)dataLength;
                }

                // 有效记录已全部写进源盘（尾部坏记录/半条丢弃）。重放成功后自截断；v1 升级为 v2 头。
                if (header.Version == VersionV1)
                {
                    WriteHeaderBytes(fs, header.BlockSize, header.DiskSize,
                        expectedIdentityHash, expectedBytesPerSector, header.SessionId);
                    fs.SetLength(HeaderSizeV2);
                    fs.Position = HeaderSizeV2;
                }
                else
                {
                    fs.SetLength(headerSize);
                    fs.Position = headerSize;
                }
                fs.Flush(true);
                result.Success = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Error = ex.Message;
                return result;
            }
        }

        /// <summary>
        /// 追加一条记录：<paramref name="blocks"/> 必须是**连续块号升序**、每块一整块数据。
        /// 写失败会抛 IOException；调用方此时还没有修改 RAM 缓冲，可以把 SCSI 写判失败。
        /// </summary>
        public void Append(IReadOnlyList<(long BlockIndex, byte[] Data)> blocks)
        {
            if (_faulted) throw new IOException(Locale.T("engine.journal.faulted"));
            if (blocks.Count == 0) return;
            if (blocks.Count > int.MaxValue / Math.Max(1, _blockSize)) throw new IOException("写回日志记录过大");

            long dataLength = (long)blocks.Count * _blockSize;
            if (dataLength > MaxRecordBytes) throw new IOException("写回日志单条记录超过 8 MiB");

            long firstBlock = blocks[0].BlockIndex;
            for (int i = 0; i < blocks.Count; i++)
            {
                if (blocks[i].BlockIndex != firstBlock + i)
                    throw new ArgumentException("写回日志要求连续块号", nameof(blocks));
                if (blocks[i].Data.Length != _blockSize)
                    throw new ArgumentException("写回日志块大小不一致", nameof(blocks));
            }

            byte[] header = new byte[RecordHeaderSize];
            BitConverter.TryWriteBytes(header.AsSpan(0, 8), firstBlock);
            BitConverter.TryWriteBytes(header.AsSpan(8, 4), blocks.Count);
            BitConverter.TryWriteBytes(header.AsSpan(12, 4), (int)dataLength);

            // CRC 覆盖“块号 + 块数 + 数据长度”和整块数据。
            uint crc = Crc32.Start();
            crc = Crc32.Update(crc, header, 0, 16);
            foreach ((long _, byte[] data) in blocks)
            {
                crc = Crc32.Update(crc, data, 0, data.Length);
            }
            crc = Crc32.Finish(crc);
            BitConverter.TryWriteBytes(header.AsSpan(16, 4), crc);

            long recordStart = _stream.Length;
            try
            {
                TriggerFault("append-write", 0);
                _stream.Position = recordStart;
                _stream.Write(header, 0, header.Length);
                long writeIndex = 1;
                foreach ((long _, byte[] data) in blocks)
                {
                    TriggerFault("append-write", writeIndex++);
                    _stream.Write(data, 0, data.Length);
                }
                TriggerFault("append-flush", 0);
                _stream.Flush(true);
            }
            catch
            {
                // W8.2-2（A-5）：只截掉这一次写入的半条记录，保留此前所有已确认记录。
                // 截断本身失败 ⇒ 关闭流、保留文件、置故障态（后续新写全部拒绝），旧写仍可恢复。
                try
                {
                    TriggerFault("append-setlength", recordStart);
                    _stream.SetLength(recordStart);
                    _stream.Position = recordStart;
                    TriggerFault("append-truncate-flush", recordStart);
                    _stream.Flush(true);
                }
                catch (Exception truncError)
                {
                    _faulted = true;
                    LogService.DebugFile($"写回日志截断失败（保留文件，拒绝新写）：{truncError.Message}");
                    try { _stream.Dispose(); } catch { /* 已故障 */ }
                }
                throw;
            }
        }

        /// <summary>
        /// W8.3：追加一组记录，整组只做一次 Flush(true)。
        /// 组内任意记录写入/校验失败或 fsync 失败时，只把文件截回 <c>groupStart</c>（尚未确认的尾部），
        /// 保留此前已经通过 Append/AppendGroup 确认的记录；截断失败才进入故障态（拒绝新写）。
        /// 进组前先完成全部参数校验，避免参数错误写出半组数据。
        /// </summary>
        public void AppendGroup(IReadOnlyList<IReadOnlyList<(long BlockIndex, byte[] Data)>> records)
        {
            if (_faulted) throw new IOException(Locale.T("engine.journal.faulted"));
            if (records == null) throw new ArgumentNullException(nameof(records));
            if (records.Count == 0) return;

            var prepared = new List<(byte[] Header, IReadOnlyList<(long BlockIndex, byte[] Data)> Blocks)>(
                records.Count);
            foreach (IReadOnlyList<(long BlockIndex, byte[] Data)> blocks in records)
            {
                if (blocks == null) throw new ArgumentNullException(nameof(records));
                if (blocks.Count == 0) continue;
                if (blocks.Count > int.MaxValue / Math.Max(1, _blockSize))
                    throw new IOException("写回日志记录过大");

                long dataLength = (long)blocks.Count * _blockSize;
                if (dataLength > MaxRecordBytes) throw new IOException("写回日志单条记录超过 8 MiB");

                long firstBlock = blocks[0].BlockIndex;
                for (int i = 0; i < blocks.Count; i++)
                {
                    if (blocks[i].BlockIndex != firstBlock + i)
                        throw new ArgumentException("写回日志要求连续块号", nameof(records));
                    if (blocks[i].Data.Length != _blockSize)
                        throw new ArgumentException("写回日志块大小不一致", nameof(records));
                }

                byte[] header = new byte[RecordHeaderSize];
                BitConverter.TryWriteBytes(header.AsSpan(0, 8), firstBlock);
                BitConverter.TryWriteBytes(header.AsSpan(8, 4), blocks.Count);
                BitConverter.TryWriteBytes(header.AsSpan(12, 4), (int)dataLength);

                uint crc = Crc32.Start();
                crc = Crc32.Update(crc, header, 0, 16);
                foreach ((long _, byte[] data) in blocks)
                {
                    crc = Crc32.Update(crc, data, 0, data.Length);
                }
                crc = Crc32.Finish(crc);
                BitConverter.TryWriteBytes(header.AsSpan(16, 4), crc);
                prepared.Add((header, blocks));
            }

            if (prepared.Count == 0) return;
            long groupStart = _stream.Length;
            try
            {
                TriggerFault("append-group-write", 0);
                _stream.Position = groupStart;
                long writeIndex = 1;
                foreach ((byte[] header, IReadOnlyList<(long BlockIndex, byte[] Data)> blocks) in prepared)
                {
                    _stream.Write(header, 0, header.Length);
                    foreach ((long _, byte[] data) in blocks)
                    {
                        TriggerFault("append-group-write", writeIndex++);
                        _stream.Write(data, 0, data.Length);
                    }
                }
                TriggerFault("append-group-flush", 0);
                _stream.Flush(true);
            }
            catch
            {
                // 未 fsync 的整组都不可信：整组截回 groupStart，保留之前已确认的记录。
                try
                {
                    TriggerFault("append-group-setlength", groupStart);
                    _stream.SetLength(groupStart);
                    _stream.Position = groupStart;
                    TriggerFault("append-group-truncate-flush", groupStart);
                    _stream.Flush(true);
                }
                catch (Exception truncError)
                {
                    _faulted = true;
                    LogService.DebugFile($"写回日志组截断失败（保留文件，拒绝新写）：{truncError.Message}");
                    try { _stream.Dispose(); } catch { /* 已故障 */ }
                }
                throw;
            }
        }

        /// <summary>清空日志（源盘已全部落盘后调用）。返回 false 时 <paramref name="error"/> 给出原因。</summary>
        public bool Reset(out string error)
        {
            error = string.Empty;
            if (_faulted || _disposed)
            {
                error = Locale.T("engine.journal.faulted");
                return false;
            }
            try
            {
                TriggerFault("reset-setlength", 0);
                _stream.SetLength(HeaderSizeV2);
                _stream.Position = HeaderSizeV2;
                TriggerFault("reset-flush", 0);
                _stream.Flush(true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                _faulted = true;
                LogService.DebugFile($"写回日志截断失败（下次启动会重放；旧日志保留可恢复）：{ex.Message}");
                try { _stream.Dispose(); } catch { /* 已故障 */ }
                return false;
            }
        }

        /// <summary>兼容旧调用：忽略失败原因（需要检查失败请用 <see cref="Reset(out string)"/>）。</summary>
        public bool Reset() => Reset(out _);

        private static bool TryParseHeader(Stream stream, long length, JournalHeaderInfo header, out int headerSize)
        {
            headerSize = 0;
            if (length < HeaderSizeV1)
            {
                header.Error = "short-header";
                return false;
            }
            stream.Position = 0;
            byte[] first = new byte[HeaderSizeV1];
            if (!ReadExactly(stream, first, 0, HeaderSizeV1))
            {
                header.Error = "short-header";
                return false;
            }
            for (int i = 0; i < Magic.Length; i++)
            {
                if (first[i] != Magic[i])
                {
                    header.Error = "bad-magic";
                    return false;
                }
            }

            int version = BitConverter.ToInt32(first, 4);
            int headerSizeField = BitConverter.ToInt32(first, 20);
            if (version == VersionV1 && headerSizeField == HeaderSizeV1)
            {
                header.Version = VersionV1;
                header.HeaderSize = HeaderSizeV1;
                header.BlockSize = BitConverter.ToInt32(first, 8);
                header.DiskSize = BitConverter.ToInt64(first, 12);
                header.IdentityHash = 0;
                header.BytesPerSector = 0;
                header.SessionId = 0;
                headerSize = HeaderSizeV1;
            }
            else if (version == VersionV2 && headerSizeField == HeaderSizeV2)
            {
                if (length < HeaderSizeV2)
                {
                    header.Error = "short-header";
                    return false;
                }
                byte[] rest = new byte[HeaderSizeV2 - HeaderSizeV1];
                if (!ReadExactly(stream, rest, 0, rest.Length))
                {
                    header.Error = "short-header";
                    return false;
                }
                header.Version = VersionV2;
                header.HeaderSize = HeaderSizeV2;
                header.BlockSize = BitConverter.ToInt32(first, 8);
                header.DiskSize = BitConverter.ToInt64(first, 12);
                header.IdentityHash = BitConverter.ToInt64(first, 24);
                header.BytesPerSector = BitConverter.ToInt32(rest, 0);
                header.SessionId = BitConverter.ToInt64(rest, 8);
                headerSize = HeaderSizeV2;
            }
            else
            {
                header.Error = "bad-version";
                return false;
            }

            if (header.BlockSize <= 0 || header.DiskSize <= 0)
            {
                header.Error = "bad-geometry";
                return false;
            }
            return true;
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, int offset, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, offset + read, count - read);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        public void Dispose()
        {
            _disposed = true;
            _stream.Dispose();
        }

        /// <summary>小型 CRC-32（IEEE 802.3），避免为了日志再引第三方实现。</summary>
        private static class Crc32
        {
            private static readonly uint[] Table = BuildTable();

            private static uint[] BuildTable()
            {
                var table = new uint[256];
                for (uint i = 0; i < 256; i++)
                {
                    uint value = i;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
                    }
                    table[i] = value;
                }
                return table;
            }

            public static uint Start() => 0xFFFFFFFFu;

            public static uint Update(uint crc, byte[] data, int offset, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    crc = Table[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
                }
                return crc;
            }

            public static uint Finish(uint crc) => ~crc;
        }
    }
}
