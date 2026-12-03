using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Watt.Plugins.Support;

namespace Watt.Plugins.Vgn
{
    /// <summary>
    /// 一条打开的命令通道（规格 3）：Output report 4 发请求，Input report 4 收应答。
    ///
    /// 帧（不含 report ID）：
    ///   [0][1] 00 00   [2] 命令码   [3] 数据长度   [4][5] 偏移（小端）   [6] 00   [7..] 数据
    /// 应答的命令码和偏移必须与请求一致，否则丢弃继续等。
    ///
    /// 每次操作都重新打开句柄：HID 的输入队列是按句柄的，新句柄里不会有上一次操作留下的帧。
    /// </summary>
    internal sealed class VgnLink : IDisposable
    {
        internal const byte ReportId = 4;
        internal const int HeaderLength = 7;

        private const int WriteTimeoutMs = 500;

        private readonly byte[] _output;
        private readonly byte[] _input;
        private GCHandle _outputPin;
        private GCHandle _inputPin;
        private IntPtr _handle;

        private VgnLink(IntPtr handle, int outputLength, int inputLength)
        {
            _handle = handle;
            _output = new byte[outputLength];
            _input = new byte[inputLength];

            // 重叠 I/O 在调用返回后才由内核写缓冲区，期间数组不能被 GC 移动。
            _outputPin = GCHandle.Alloc(_output, GCHandleType.Pinned);
            _inputPin = GCHandle.Alloc(_input, GCHandleType.Pinned);
        }

        /// <summary>帧里最多能带多少字节数据（Output report 长度决定）。</summary>
        internal int MaxDataLength
        {
            get { return _output.Length - 1 - HeaderLength; }
        }

        internal static VgnLink Open(HidInterfaceInfo info)
        {
            if (info == null) return null;

            // 至少要放得下 report ID + 7 字节帧头；应答至少要读到第 7 字节（电量）。
            if (info.OutputReportByteLength < 1 + HeaderLength) return null;
            if (info.InputReportByteLength < 1 + HeaderLength + 1) return null;

            var handle = HidNative.OpenSharedOverlapped(info.DevicePath);
            if (handle == IntPtr.Zero) return null;
            return new VgnLink(handle, info.OutputReportByteLength, info.InputReportByteLength);
        }

        /// <summary>
        /// 发送一帧。data 为 null 时只发 7 字节帧头（读命令）；否则从 data[dataOffset] 起带 length 字节。
        /// Windows 要求写满整个 Output report，帧后面补 0。
        /// </summary>
        internal bool Send(byte command, byte length, int offset, byte[] data, int dataOffset)
        {
            if (_handle == IntPtr.Zero) return false;

            var dataLength = data == null ? 0 : length;
            if (dataLength > MaxDataLength) return false;

            Array.Clear(_output, 0, _output.Length);
            _output[0] = ReportId;
            _output[3] = command;
            _output[4] = length;
            _output[5] = (byte)(offset & 0xFF);
            _output[6] = (byte)((offset >> 8) & 0xFF);
            if (dataLength > 0) Array.Copy(data, dataOffset, _output, 1 + HeaderLength, dataLength);

            return HidNative.TryWriteReport(_handle, _output, WriteTimeoutMs);
        }

        /// <summary>
        /// 等待命令码和偏移都匹配的应答，返回去掉 report ID 后的帧；超时返回 null。
        /// </summary>
        internal byte[] WaitReply(byte command, int offset, int timeoutMs, CancellationToken cancellationToken)
        {
            if (_handle == IntPtr.Zero) return null;

            var clock = Stopwatch.StartNew();
            while (!cancellationToken.IsCancellationRequested)
            {
                var remaining = timeoutMs - (int)clock.ElapsedMilliseconds;
                if (remaining <= 0) return null;

                int read;
                if (!HidNative.TryReadInputReport(_handle, _input, remaining, out read)) return null;

                if (read < 1 + HeaderLength + 1 || _input[0] != ReportId) continue;
                if (_input[1] != 0 || _input[2] != 0 || _input[3] != command) continue;
                if (_input[5] != (byte)(offset & 0xFF) || _input[6] != (byte)((offset >> 8) & 0xFF)) continue;

                var frame = new byte[read - 1];
                Array.Copy(_input, 1, frame, 0, frame.Length);
                return frame;
            }
            return null;
        }

        /// <summary>发读命令（只有帧头）并等应答。</summary>
        internal byte[] Request(byte command, byte length, int offset, int timeoutMs,
            CancellationToken cancellationToken)
        {
            if (!Send(command, length, offset, null, 0)) return null;
            return WaitReply(command, offset, timeoutMs, cancellationToken);
        }

        public void Dispose()
        {
            // 先关句柄（取消未完成的 I/O），再放开缓冲区。
            var handle = _handle;
            _handle = IntPtr.Zero;
            HidNative.CloseHandleSafe(handle);

            if (_outputPin.IsAllocated) _outputPin.Free();
            if (_inputPin.IsAllocated) _inputPin.Free();
        }
    }
}
