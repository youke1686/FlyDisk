/* Copyright (C) 2012-2016 Tal Aloni <tal.aloni.il@gmail.com>. All rights reserved.
 * 
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 */
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Utilities;

namespace SCSI
{
    public abstract class SCSITarget : SCSITargetInterface
    {
        private class SCSICommand
        {
            public byte[] CommandBytes;
            public LUNStructure LUN;
            public byte[] Data;
            public object Task;
            public OnCommandCompleted OnCommandCompleted;
        }

        private BlockingQueue<SCSICommand> m_commandQueue = new BlockingQueue<SCSICommand>();
        private readonly Thread m_workerThread;

        public event EventHandler<StandardInquiryEventArgs> OnStandardInquiry;

        public event EventHandler<UnitSerialNumberInquiryEventArgs> OnUnitSerialNumberInquiry;

        public event EventHandler<DeviceIdentificationInquiryEventArgs> OnDeviceIdentificationInquiry;

        public SCSITarget()
        {
            m_workerThread = new Thread(ProcessCommandQueue);
            m_workerThread.IsBackground = true;
            m_workerThread.Name = "SCSITarget.ProcessCommandQueue";
            m_workerThread.Start();
        }

        private void ProcessCommandQueue()
        {
            while (true)
            {
                SCSICommand command;
                bool stopping = !m_commandQueue.TryDequeue(out command);
                if (stopping)
                {
                    return;
                }

                byte[] responseBytes = Array.Empty<byte>();
                SCSIStatusCodeName status = SCSIStatusCodeName.CheckCondition;
                try
                {
                    status = ExecuteCommand(command.CommandBytes, command.LUN, command.Data, out responseBytes);
                }
                catch
                {
                    // FlyDisk 增量（W8.2-7）：worker 异常不带走线程/进程，按错误完成当前命令
                    status = SCSIStatusCodeName.CheckCondition;
                    responseBytes = Array.Empty<byte>();
                }
                try
                {
                    command.OnCommandCompleted(status, responseBytes, command.Task);
                }
                catch
                {
                    // 回调异常同样隔离
                }
            }
        }

        /// <summary>停止命令队列并等待后台 worker 退出（FlyDisk 增量 W8.2-7，补原库无收尾的缺陷）</summary>
        public void Stop()
        {
            m_commandQueue.Stop();
            try
            {
                m_workerThread.Join(2000);
            }
            catch
            {
            }
        }

        /// <summary>后台 worker 是否仍存活（诊断/测试用）</summary>
        public bool WorkerAlive => m_workerThread.IsAlive;

        public void QueueCommand(byte[] commandBytes, LUNStructure lun, byte[] data, object task, OnCommandCompleted OnCommandCompleted)
        {
            SCSICommand command = new SCSICommand();
            command.CommandBytes = commandBytes;
            command.LUN = lun;
            command.Data = data;
            command.OnCommandCompleted = OnCommandCompleted;
            command.Task = task;
            m_commandQueue.Enqueue(command);
        }

        public abstract SCSIStatusCodeName ExecuteCommand(byte[] commandBytes, LUNStructure lun, byte[] data, out byte[] response);

        protected void NotifyStandardInquiry(object sender, StandardInquiryEventArgs args)
        {
            // To be thread-safe we must capture the delegate reference first
            EventHandler<StandardInquiryEventArgs> handler = OnStandardInquiry;
            if (handler != null)
            {
                handler(sender, args);
            }
        }

        protected void NotifyUnitSerialNumberInquiry(object sender, UnitSerialNumberInquiryEventArgs args)
        {
            // To be thread-safe we must capture the delegate reference first
            EventHandler<UnitSerialNumberInquiryEventArgs> handler = OnUnitSerialNumberInquiry;
            if (handler != null)
            {
                handler(sender, args);
            }
        }

        protected void NotifyDeviceIdentificationInquiry(object sender, DeviceIdentificationInquiryEventArgs args)
        {
            // To be thread-safe we must capture the delegate reference first
            EventHandler<DeviceIdentificationInquiryEventArgs> handler = OnDeviceIdentificationInquiry;
            if (handler != null)
            {
                handler(sender, args);
            }
        }
    }
}
