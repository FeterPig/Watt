using System;
using System.Runtime.InteropServices;
using System.Threading;
using Watt.Plugins.Support;

namespace Watt.Plugins.Incott
{
    /// <summary>
    /// 一条打开的 Feature report 9 通道（规格 2.3 / 3）。
    ///
    ///   请求：8 字节，[0] 命令码，[1..7] 参数，未用补 0；
    ///   应答：b0 = report ID，随后 8 字节 rdata，rdata[0] 必须回显请求的命令码。
    ///
    /// 设备对不支持的命令、以及（推测）不在线时会原样返回上一帧，所以回显校验不能省：
    /// 回显不匹配一律当作“没有应答”。
    /// </summary>
    internal sealed class IncottLink : IDisposable
    {
        internal const byte ReportId = 9;
        internal const int PayloadLength = 8;

        // 原厂 readDevice：发送后等 25 ms 再读；sendData：发送失败重试，间隔 100 ms。
        private const int ReadDelayMs = 25;
        private const int SendRetryDelayMs = 100;

        private readonly int _reportLength;
        private IntPtr _handle;

        private IncottLink(IntPtr handle, int reportLength)
        {
            _handle = handle;
            _reportLength = reportLength;
        }

        internal static IncottLink Open(HidInterfaceInfo info)
        {
            if (info == null) return null;
            var handle = HidNative.OpenShared(info.DevicePath);
            if (handle == IntPtr.Zero) return null;

            // Windows 的 Feature 缓冲区 = report ID + 数据；描述符里是 8 字节数据。
            return new IncottLink(handle, Math.Max(PayloadLength + 1, info.FeatureReportByteLength));
        }

        /// <summary>发送一帧请求。attempts 次都失败返回 false。</summary>
        internal bool Send(byte command, byte parameter1, byte parameter2, int attempts)
        {
            if (_handle == IntPtr.Zero) return false;

            var buffer = new byte[_reportLength];
            buffer[0] = ReportId;
            buffer[1] = command;
            buffer[2] = parameter1;
            buffer[3] = parameter2;

            for (var attempt = 0; attempt < attempts; attempt++)
            {
                if (attempt > 0) Thread.Sleep(SendRetryDelayMs);
                if (HidD_SetFeature(_handle, buffer, (uint)buffer.Length)) return true;
            }
            return false;
        }

        /// <summary>
        /// 发送读命令并取回应答。返回 8 字节 rdata（[0] 为命令回显）；
        /// 发送失败、读取失败或回显不匹配时返回 null。
        /// </summary>
        internal byte[] Query(byte command, byte parameter1, byte parameter2, int sendAttempts)
        {
            if (!Send(command, parameter1, parameter2, sendAttempts)) return null;
            Thread.Sleep(ReadDelayMs);

            var buffer = new byte[_reportLength];
            buffer[0] = ReportId;
            if (!HidD_GetFeature(_handle, buffer, (uint)buffer.Length)) return null;
            if (buffer[1] != command) return null;

            var data = new byte[PayloadLength];
            Array.Copy(buffer, 1, data, 0, PayloadLength);
            return data;
        }

        public void Dispose()
        {
            var handle = _handle;
            _handle = IntPtr.Zero;
            HidNative.CloseHandleSafe(handle);
        }

        // HidD_* 返回 BOOLEAN（1 字节），必须按 U1 取返回值。
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_SetFeature(IntPtr hidDeviceObject, byte[] reportBuffer,
            uint reportBufferLength);

        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetFeature(IntPtr hidDeviceObject, [In, Out] byte[] reportBuffer,
            uint reportBufferLength);
    }
}
