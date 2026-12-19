/* Copyright (C) 2012-2024 Tal Aloni <tal.aloni.il@gmail.com>. All rights reserved.
 * 
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 */
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using ISCSI.Logging;
using Utilities;

namespace ISCSI.Server
{
    /// <summary>
    /// an iSCSI server that can serve multiple iSCSI targets
    /// </summary>
    public partial class ISCSIServer
    {
        public const int DefaultPort = 3260;

        private Socket m_listenerSocket;
        private bool m_listening;
        private Thread m_keepAliveThread;
#if !NET20
        private CancellationTokenSource m_keepAliveCancellationTokenSource;
#endif
        private TargetList m_targets = new TargetList();
        private SessionManager m_sessionManager = new SessionManager();
        private ConnectionManager m_connectionManager = new ConnectionManager();

        public event EventHandler<LogEntry> OnLogEntry;

        // ===== FlyDisk 增量（W8.1）：热路径日志门禁 + 接收/发送计时 =====
        //
        // 为什么要有门禁：上游的 Log(severity, format, args) 是**先 String.Format 再发事件**，
        // 而每条 PDU 会打 2-3 条 Verbose/Debug。订阅方（FlyDisk）把这些级别全丢弃了，
        // 但格式化已经发生了——4K 命令路径上这是每命令几微秒的纯浪费。
        // 把阈值放在这里，低于它的连格式化都不做。
        /// <summary>低于此级别的日志连格式化都不做（上游默认把 Verbose/Debug 也算上去）。</summary>
        public Severity MinimumLogSeverity = Severity.Information;

        private long _receiveTicks;

        // FlyDisk 增量（W8.1 接收瘦身）：把接收路径拆成四段，回答"16.8 µs 花在哪"
        private long _parseTicks;      // DequeuePDU：解析 + 建 PDU 对象
        private long _validateTicks;   // ValidateCommandNumbering
        private long _dispatchTicks;   // GetReadyToTransferPDUs + RunningSCSICommands
        private long _queueTicks;      // target.QueueCommand
        private long _receiveCount;
        private long _sendTicks;

        // FlyDisk 增量（W8.1 发送瘦身）：把发送循环拆成四段，回答"19.7 µs 花在哪"
        private long _dequeueTicks;   // 从 SendQueue 取响应（含阻塞等待）
        private long _peekTicks;      // state.SendQueue.Count 的空判断
        private long _buildTicks;     // SetStatSN / ExpCmdSN + response.GetBytes()
        private long _sendCount;

        /// <summary>本服务器处理过的 PDU 数（含命令与数据）</summary>
        public long ReceivedPduCount => Interlocked.Read(ref _receiveCount);

        /// <summary>单个 PDU 从解析到分发完成的平均微秒数</summary>
        public double AverageReceiveMicroseconds => AverageMicroseconds(ref _receiveTicks, ReceivedPduCount);

        /// <summary>接收路径四段平均耗时（微秒/PDU）：解析、命令号校验、分发、入队</summary>
        public double AverageParseMicroseconds => AverageMicroseconds(ref _parseTicks, ReceivedPduCount);
        public double AverageValidateMicroseconds => AverageMicroseconds(ref _validateTicks, ReceivedPduCount);
        public double AverageDispatchMicroseconds => AverageMicroseconds(ref _dispatchTicks, ReceivedPduCount);
        public double AverageQueueMicroseconds => AverageMicroseconds(ref _queueTicks, ReceivedPduCount);

        /// <summary>本服务器发出的 PDU 数</summary>
        public long SentPduCount => Interlocked.Read(ref _sendCount);

        /// <summary>单条响应「组包 + socket.Send」的平均微秒数</summary>
        public double AverageSendMicroseconds => AverageMicroseconds(ref _sendTicks, SentPduCount);

        /// <summary>发送路径四段平均耗时（微秒/PDU）：取响应、空判断、组包、socket 发送</summary>
        public double AverageDequeueMicroseconds => AverageMicroseconds(ref _dequeueTicks, SentPduCount);
        public double AveragePeekMicroseconds => AverageMicroseconds(ref _peekTicks, SentPduCount);
        public double AverageBuildMicroseconds => AverageMicroseconds(ref _buildTicks, SentPduCount);

        private static double AverageMicroseconds(ref long ticksField, long count)
        {
            if (count <= 0) return 0;
            return Interlocked.Read(ref ticksField) * 1_000_000.0 / Stopwatch.Frequency / count;
        }

        /// <summary>
        /// Server needs to be started with Start()
        /// </summary>
        public ISCSIServer()
        {
        }

        public void AddTarget(ISCSITarget target)
        {
            m_targets.AddTarget(target);
        }

        public void AddTargets(List<ISCSITarget> targets)
        {
            foreach (ISCSITarget target in targets)
            {
                m_targets.AddTarget(target);
            }
        }

        public bool RemoveTarget(string targetName)
        {
            // We use m_targets.Lock to synchronize between the login logic and the target removal logic.
            // We must obtain the lock before calling IsTargetInUse() to prevent a successful login to a target followed by its removal.
            lock (m_targets.Lock)
            {
                if (!m_sessionManager.IsTargetInUse(targetName))
                {
                    return m_targets.RemoveTarget(targetName);
                }
            }
            return false;
        }

        /// <exception cref="System.Net.Sockets.SocketException"></exception>
        public void Start()
        {
            Start(DefaultPort);
        }

        /// <param name="listenerPort">The port on which the iSCSI server will listen</param>
        /// <exception cref="System.Net.Sockets.SocketException"></exception>
        public void Start(int listenerPort)
        {
            Start(new IPEndPoint(IPAddress.Any, listenerPort));
        }

        /// <exception cref="System.Net.Sockets.SocketException"></exception>
        public void Start(IPEndPoint listenerEndPoint)
        {
            Start(listenerEndPoint, TimeSpan.FromMinutes(5));
        }

        /// <param name="listenerEndPoint">The endpoint on which the iSCSI server will listen</param>
        /// <param name="keepAliveTime">The duration between keep-alive transmissions</param>        
        /// <exception cref="System.Net.Sockets.SocketException"></exception>
        public void Start(IPEndPoint listenerEndPoint, TimeSpan? keepAliveTime)
        {
            if (!m_listening)
            {
                Log(Severity.Information, "Starting Server");
                m_listenerSocket = new Socket(listenerEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                m_listenerSocket.Bind(listenerEndPoint);
                m_listenerSocket.Listen(1000);
                m_listenerSocket.BeginAccept(ConnectRequestCallback, m_listenerSocket);
                m_listening = true;

                if (keepAliveTime.HasValue)
                {
#if !NET20
                    m_keepAliveCancellationTokenSource = new CancellationTokenSource();
#endif
                    m_keepAliveThread = new Thread(delegate()
                    {
                        while (m_listening)
                        {
#if NET20
                            Thread.Sleep(keepAliveTime.Value);
#else
                            bool cancelled = m_keepAliveCancellationTokenSource.Token.WaitHandle.WaitOne(keepAliveTime.Value);
                            if (cancelled)
                            {
                                return;
                            }
#endif
                            m_connectionManager.SendKeepAlive();
                        }
                    });
                    m_keepAliveThread.IsBackground = true;
                    m_keepAliveThread.Start();
                }
            }
        }

        // This method accepts new connections
        private void ConnectRequestCallback(IAsyncResult ar)
        {
            Socket listenerSocket = (Socket)ar.AsyncState;

            Socket clientSocket;
            try
            {
                clientSocket = listenerSocket.EndAccept(ar);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            Log(Severity.Information, "New connection has been accepted");

            ConnectionState state = new ConnectionState();
            state.ConnectionParameters.InitiatorEndPoint = clientSocket.RemoteEndPoint as IPEndPoint;
            // Disable the Nagle Algorithm for this tcp socket:
            clientSocket.NoDelay = true;
            // FlyDisk 增量：加大收发缓冲。发送线程是单线程，缓冲太小会让它每条响应都在流控上等，
            // 真机实测每条 4K 响应 37.6 us，其中大头就是这次等待。
            if (SocketBufferBytes > 0)
            {
                try
                {
                    clientSocket.SendBufferSize = SocketBufferBytes;
                    clientSocket.ReceiveBufferSize = SocketBufferBytes;
                }
                catch (SocketException)
                {
                    // 设不上就用系统默认，不影响功能
                }
            }
            state.ClientSocket = clientSocket;
            Thread senderThread = new Thread(delegate()
            {
                ProcessSendQueue(state);
            });
            senderThread.IsBackground = true;
            senderThread.Start();

            ISCSIConnectionReceiveBuffer buffer = state.ReceiveBuffer;
            try
            {
                clientSocket.BeginReceive(buffer.Buffer, buffer.WriteOffset, buffer.AvailableLength, 0, ReceiveCallback, state);
            }
            catch (ObjectDisposedException)
            {
                Log(Severity.Debug, "[OnConnectRequest] BeginReceive ObjectDisposedException");
            }
            catch (SocketException ex)
            {
                Log(Severity.Debug, "[OnConnectRequest] BeginReceive SocketException: {0}", ex.Message);
            }
            m_listenerSocket.BeginAccept(ConnectRequestCallback, m_listenerSocket);
        }

        public void Stop()
        {
            Log(Severity.Information, "Stopping Server");
            m_listening = false;
            if (m_keepAliveThread != null)
            {
#if NET20
                m_keepAliveThread.Abort();
#else
                m_keepAliveCancellationTokenSource?.Cancel();
#endif
            }
            SocketUtils.ReleaseSocket(m_listenerSocket);
            lock (m_targets.Lock)
            {
                List<ISCSITarget> targets = m_targets.GetList();
                foreach (ISCSITarget target in targets)
                {
                    ResetTarget(target.TargetName);
                }
            }
        }

        /// <summary>
        /// Will terminate all TCP connections to all initiators (all sessions will be terminated)
        /// </summary>
        public void ResetTarget(string targetName)
        {
            List<ISCSISession> targetSessions = m_sessionManager.FindTargetSessions(targetName);
            foreach (ISCSISession session in targetSessions)
            {
                List<ConnectionState> sessionConnections = m_connectionManager.GetSessionConnections(session);
                foreach (ConnectionState sessionConnection in sessionConnections)
                {
                    m_connectionManager.ReleaseConnection(sessionConnection);
                }
                m_sessionManager.RemoveSession(session, SessionTerminationReason.TargetReset);
            }
        }

        private void ReceiveCallback(IAsyncResult result)
        {
            if (!m_listening)
            {
                return;
            }

            ConnectionState state = (ConnectionState)result.AsyncState;
            Socket clientSocket = state.ClientSocket;
            if (!clientSocket.Connected)
            {
                HandleConnectionTermination(state);
                return;
            }

            int numberOfBytesReceived;
            try
            {
                numberOfBytesReceived = clientSocket.EndReceive(result);
            }
            catch (ObjectDisposedException)
            {
                HandleConnectionTermination(state);
                Log(Severity.Debug, "[ReceiveCallback] EndReceive ObjectDisposedException");
                return;
            }
            catch (SocketException ex)
            {
                HandleConnectionTermination(state);
                Log(Severity.Debug, "[ReceiveCallback] EndReceive SocketException: {0}", ex.Message);
                return;
            }

            if (numberOfBytesReceived == 0)
            {
                // The other side has closed the connection
                Log(Severity.Verbose, "[{0}] The initiator has closed the connection", state.ConnectionIdentifier);
                HandleConnectionTermination(state);
                return;
            }

            ISCSIConnectionReceiveBuffer buffer = state.ReceiveBuffer;
            buffer.SetNumberOfBytesReceived(numberOfBytesReceived);
            ProcessConnectionBuffer(state);

            try
            {
                clientSocket.BeginReceive(buffer.Buffer, buffer.WriteOffset, buffer.AvailableLength, 0, ReceiveCallback, state);
            }
            catch (ObjectDisposedException)
            {
                HandleConnectionTermination(state);
                Log(Severity.Debug, "[ReceiveCallback] BeginReceive ObjectDisposedException");
            }
            catch (SocketException ex)
            {
                HandleConnectionTermination(state);
                Log(Severity.Debug, "[ReceiveCallback] BeginReceive SocketException: {0}", ex.Message);
            }
        }

        private void HandleConnectionTermination(ConnectionState state)
        {
            m_connectionManager.ReleaseConnection(state);
            if (state.Session != null)
            {
                List<ConnectionState> connections = m_connectionManager.GetSessionConnections(state.Session);
                if (connections.Count == 0)
                {
                    Thread timeoutThread = new Thread(delegate()
                    {
                        // Session timeout is an event defined to occur when the last connection [..] timeout expires
                        int timeout = state.Session.DefaultTime2Wait + state.Session.DefaultTime2Retain;
                        Thread.Sleep(timeout * 1000);
                        // Check if there are still no connections in this session
                        connections = m_connectionManager.GetSessionConnections(state.Session);
                        if (connections.Count == 0)
                        {
                            m_sessionManager.RemoveSession(state.Session, SessionTerminationReason.ConnectionFailure);
                        }
                    });
                    timeoutThread.IsBackground = true;
                    timeoutThread.Start();
                }
            }
        }

        private void ProcessConnectionBuffer(ConnectionState state)
        {
            Socket clientSocket = state.ClientSocket;

            ISCSIConnectionReceiveBuffer buffer = state.ReceiveBuffer;
            while (buffer.HasCompletePDU())
            {
                ISCSIPDU pdu = null;
                try
                {
                    long parseBegin = Stopwatch.GetTimestamp();
                    pdu = buffer.DequeuePDU();
                    Interlocked.Add(ref _parseTicks, Stopwatch.GetTimestamp() - parseBegin);
                }
                catch (Exception ex)
                {
                    byte[] pduBytes = buffer.DequeuePDUBytes();
                    Log(Severity.Error, "[{0}] Failed to read PDU (Exception: {1})", state.ConnectionIdentifier, ex.Message);
                    RejectPDU reject = new RejectPDU();
                    reject.Reason = RejectReason.InvalidPDUField;
                    reject.Data = ByteReader.ReadBytes(pduBytes, 0, 48);

                    state.SendQueue.Enqueue(reject);
                }

                if (pdu != null)
                {
                    if (pdu.GetType() == typeof(ISCSIPDU))
                    {
                        Log(Severity.Error, "[{0}][ProcessCurrentBuffer] Unsupported PDU (0x{1})", state.ConnectionIdentifier, pdu.OpCode.ToString("X"));
                        // Unsupported PDU
                        RejectPDU reject = new RejectPDU();
                        reject.InitiatorTaskTag = pdu.InitiatorTaskTag;
                        reject.Reason = RejectReason.CommandNotSupported;
                        reject.Data = ByteReader.ReadBytes(pdu.GetBytes(), 0, 48);
                        state.SendQueue.Enqueue(reject);
                    }
                    else
                    {
                        try
                        {
                            long validateBegin = Stopwatch.GetTimestamp();
                            bool valid = ValidateCommandNumbering(pdu, state);
                            Interlocked.Add(ref _validateTicks, Stopwatch.GetTimestamp() - validateBegin);
                            if (valid)
                            {
                                // FlyDisk 增量：把"解析 + 分发"这段单独计时，回答"每命令固定开销里
                                // 接收线程占多少"（此前只能靠外部推断：exec 12 µs、端到端 35-45 µs）。
                                long pduBegin = Stopwatch.GetTimestamp();
                                ProcessPDU(pdu, state);
                                Interlocked.Add(ref _receiveTicks, Stopwatch.GetTimestamp() - pduBegin);
                                Interlocked.Increment(ref _receiveCount);
                            }
                            else
                            {
                                // We ignore this PDU
                                Log(Severity.Warning, "[{0}] Ignoring PDU with CmdSN outside of expected range", state.ConnectionIdentifier);
                            }
                        }
                        catch (Exception ex)
                        {
                            // FlyDisk 安全加固：网络输入引发的任何异常都只能打掉这条连接，绝不能掀翻接收线程 / 进程。
                            Log(Severity.Error, "[{0}] Failed to process PDU (Exception: {1})", state.ConnectionIdentifier, ex.Message);
                            try
                            {
                                RejectPDU reject = new RejectPDU();
                                reject.InitiatorTaskTag = pdu.InitiatorTaskTag;
                                reject.Reason = RejectReason.InvalidPDUField;
                                reject.Data = ByteReader.ReadBytes(pdu.GetBytes(), 0, 48);
                                state.SendQueue.Enqueue(reject);
                            }
                            catch
                            {
                                // 发送 Reject 失败也要断连，不让坏连接继续占用资源
                            }
                            try { clientSocket.Close(); } catch { }
                            return;
                        }
                    }
                }

                if (!clientSocket.Connected)
                {
                    // Do not continue to process the buffer if the other side closed the connection
                    if (buffer.BytesInBuffer > 0)
                    {
                        Log(Severity.Debug, "[{0}] Buffer processing aborted, bytes left in receive buffer: {1}", state.ConnectionIdentifier, buffer.BytesInBuffer);
                    }
                    return;
                }
            }
        }

        /// <summary>
        /// FlyDisk 增量：一次 Send 最多捎带多少条响应（scatter-gather，省系统调用与流控往返）。
        /// **1 = 关闭攒批**（每条响应一次 Send），用来对照"攒批是否拖慢大块传输"。
        /// 可用环境变量 FLYDISK_SEND_BATCH 覆盖（不用重新编译就能做 A/B）。
        /// </summary>
        private static readonly int SendBatchSize = ReadEnvInt("FLYDISK_SEND_BATCH", 16);

        /// <summary>
        /// FlyDisk 增量：**一批的总字节上限**。真机 A/B 结论：
        /// 攒批对 4K 响应（一条 4 KiB）是净赚（QD32 98 → 158 MB/s），
        /// 但对 1 MiB 响应是净亏（一次 1 MiB 的 WSASend 让接收端无法流水，131 → 331 MB/s 差 2.8 倍）。
        /// 所以按字节封顶：小响应攒批，大响应切成 256 KiB 一批。
        /// </summary>
        private static readonly int SendBatchBytes = ReadEnvInt("FLYDISK_SEND_BATCH_BYTES", 64 * 1024);

        /// <summary>FlyDisk 增量：收发缓冲大小，环境变量 FLYDISK_SOCKBUF 可覆盖（0 = 用系统默认）。</summary>
        private static readonly int SocketBufferBytes = ReadEnvInt("FLYDISK_SOCKBUF", 1 << 20);

        private static int ReadEnvInt(string name, int fallback)
        {
            string? text = Environment.GetEnvironmentVariable(name);
            return int.TryParse(text, out int value) && value >= 0 ? value : fallback;
        }

        private void ProcessSendQueue(ConnectionState state)
        {
            LogTrace("Entering ProcessSendQueue");
            Socket clientSocket = state.ClientSocket;
            var buffers = new List<ArraySegment<byte>>(SendBatchSize);

            while (true)
            {
                ISCSIPDU response;
                long dequeueBegin = Stopwatch.GetTimestamp();
                bool gotFirst = state.SendQueue.TryDequeue(out response);
                Interlocked.Add(ref _dequeueTicks, Stopwatch.GetTimestamp() - dequeueBegin);
                if (!gotFirst)
                {
                    return;
                }

                buffers.Clear();
                bool closeConnection = false;
                int batchBytes = 0;

                while (true)
                {
                    long buildBegin = Stopwatch.GetTimestamp();
                    PDUHelper.SetStatSN(response, state.ConnectionParameters.StatSN);
                    if (state.Session != null)
                    {
                        PDUHelper.SetExpCmdSN(response, state.Session.ExpCmdSN, state.Session.ExpCmdSN + state.Session.CommandQueueSize);
                    }
                    if ((response is NOPInPDU && ((NOPInPDU)response).InitiatorTaskTag != 0xffffffff) ||
                        response is SCSIResponsePDU ||
                        response is LoginResponsePDU ||
                        response is TextResponsePDU ||
                        (response is SCSIDataInPDU && ((SCSIDataInPDU)response).StatusPresent) ||
                        response is RejectPDU)
                    {
                        state.ConnectionParameters.StatSN++;
                    }

                    byte[] pduBytes = response.GetBytes();
                    buffers.Add(new ArraySegment<byte>(pduBytes));
                    batchBytes += pduBytes.Length;
                    Interlocked.Add(ref _buildTicks, Stopwatch.GetTimestamp() - buildBegin);

                    if (response is LogoutResponsePDU)
                    {
                        closeConnection = true;
                        break;
                    }
                    if (response is LoginResponsePDU && ((LoginResponsePDU)response).Status != LoginResponseStatusName.Success)
                    {
                        // Login Response: If the Status Class is not 0, the initiator and target MUST close the TCP connection.
                        closeConnection = true;
                        break;
                    }

                    long peekBegin = Stopwatch.GetTimestamp();
                    bool queueEmpty = state.SendQueue.Count == 0;
                    Interlocked.Add(ref _peekTicks, Stopwatch.GetTimestamp() - peekBegin);

                    if (buffers.Count >= SendBatchSize || batchBytes >= SendBatchBytes || queueEmpty)
                    {
                        break;
                    }
                    dequeueBegin = Stopwatch.GetTimestamp();
                    bool gotNext = state.SendQueue.TryDequeue(out response);
                    Interlocked.Add(ref _dequeueTicks, Stopwatch.GetTimestamp() - dequeueBegin);
                    if (!gotNext)
                    {
                        break;
                    }
                }

                try
                {
                    // FlyDisk 增量：把攒下来的多条响应**一次** Send 出去（scatter-gather）。
                    // 单线程发送时，每条一次的 socket.Send（含流控等待）就是吞吐上限：
                    // 真机实测每条 4K 响应 37.6 us，正好等于 QD32/QD64 的天花板（约 26.6k IOPS）。
                    long sendBegin = Stopwatch.GetTimestamp();
                    if (buffers.Count == 1)
                    {
                        clientSocket.Send(buffers[0].Array!, buffers[0].Offset, buffers[0].Count, SocketFlags.None);
                    }
                    else
                    {
                        clientSocket.Send(buffers);
                    }
                    Interlocked.Add(ref _sendTicks, Stopwatch.GetTimestamp() - sendBegin);
                    Interlocked.Add(ref _sendCount, buffers.Count);
                }
                catch (SocketException ex)
                {
                    Log(Severity.Verbose, "[{0}] Failed to send response to initator. SocketException: {1}", state.ConnectionIdentifier, ex.Message);
                    LogTrace("Leaving ProcessSendQueue");
                    return;
                }
                catch (ObjectDisposedException)
                {
                    Log(Severity.Verbose, "[{0}] Failed to send response to initator. ObjectDisposedException", state.ConnectionIdentifier);
                    LogTrace("Leaving ProcessSendQueue");
                    return;
                }

                if (closeConnection)
                {
                    clientSocket.Close();
                    LogTrace("Leaving ProcessSendQueue");
                    return;
                }
            }
        }
        public void Log(Severity severity, string message)
        {
            // FlyDisk 增量：低于阈值的连事件都不发（订阅方本来也会丢弃）
            if (severity > MinimumLogSeverity) return;

            // To be thread-safe we must capture the delegate reference first
            EventHandler<LogEntry> handler = OnLogEntry;
            if (handler != null)
            {
                handler(this, new LogEntry(DateTime.Now, severity, "iSCSI Server", message));
            }
        }

        public void Log(Severity severity, string message, params object[] args)
        {
            // FlyDisk 增量：**先判级别再格式化**。上游是先 String.Format 再丢，
            // 每条 PDU 2-3 次、每次 1-3 µs，4K 命令路径上就是几微秒的净损失。
            if (severity > MinimumLogSeverity) return;
            Log(severity, String.Format(message, args));
        }

        [System.Diagnostics.Conditional("TRACE")]
        public void LogTrace(string message)
        {
            Log(Severity.Trace, message);
        }
    }
}
