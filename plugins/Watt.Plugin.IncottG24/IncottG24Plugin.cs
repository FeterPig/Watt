using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Watt.Models;
using Watt.Plugins.Support;

namespace Watt.Plugins.Incott
{
    /// <summary>
    /// Incott G24 / G23 鼠标：读取电量，并在面板上提供“回报率”下拉。
    ///
    /// 协议依据：仓库根目录《鼠标-Incott-G24-链接规格.md》（复核版）。
    ///   - 设备：VID 0x093A；PID 0x522C（1K / 8K 接收器）、0x622C（USB 有线）；usagePage 0xFF05；
    ///   - 通道：Feature report 9，8 字节请求 / 8 字节应答，应答首字节回显命令码；
    ///   - 本插件发出的帧：
    ///       8F  读型号（[2] 2 = G23、3 = G24；[3] 2 = 8K 接收器）      只读
    ///       89  读状态（[1] 电量）                                      只读
    ///       81  读回报率（[1] 下标）                                    只读
    ///       01  写回报率（01 idx）——只在用户操作面板下拉时发送          写
    ///     其余命令（DPI、按键、宏、LOD……）一概不发。
    ///
    /// 已知限制（都来自规格里标为未知 / 未验证的部分，没有靠猜补上）：
    ///   - 规格 0.4 / 8.1：写命令在 1K 接收器链路上没有实机验证过。所以写回报率走
    ///     “读原值 → 写 → 回读比对”，回读不一致就报失败，界面回到设备的真实值；
    ///   - 规格 5.6 / 5.7：充电状态枚举未定（两路上报互相矛盾），本插件不上报充电状态；
    ///   - 规格 5 的 8E（在线状态）语义未知，无法单独判断鼠标是否在线。每次都先读 8F 再读
    ///     其他命令：接收器若只是原样返回上一帧，回显对不上，就按“设备不响应”处理；
    ///   - USB 有线和 8K 接收器在本机没有数据；有线机型只提供 125–1000 Hz（规格 5.1）；
    ///   - 不要和原厂网页驱动同时使用，两边会互相读到对方的应答帧。
    /// </summary>
    public sealed class IncottG24Plugin : BatteryPluginBase, IPanelComponentPlugin
    {
        private const string MouseId = "incott:g24";
        private const string RateComponentId = "polling-rate";

        private const ushort VendorId = 0x093A;
        private const ushort ReceiverProductId = 0x522C;
        private const ushort WiredProductId = 0x622C;
        private const ushort VendorUsagePage = 0xFF05;
        private const ushort VendorUsage = 1;

        private const byte CommandSetRate = 0x01;
        private const byte CommandGetRate = 0x81;
        private const byte CommandStatus = 0x89;
        private const byte CommandModel = 0x8F;

        private const byte ModelG23 = 2;
        private const byte ModelG24 = 3;
        private const byte ReceiverType8K = 2;

        // 规格 5.1：下标即设备里的 idx。
        private static readonly int[] RateTable = { 1000, 500, 250, 125, 8000, 4000, 2000 };

        // 面板上的显示顺序（从高到低）。非 8K 链路只给前四个下标。
        private static readonly int[] StandardRateOrder = { 0, 1, 2, 3 };
        private static readonly int[] WideRateOrder = { 4, 5, 6, 0, 1, 2, 3 };

        private const int LockWaitMs = 2000;
        private const int WriteSendAttempts = 3;     // 原厂 sendData：3 次
        private const int WriteGapMs = 200;          // 原厂 apply：连续写命令间隔 200 ms
        private const int VerifyAttempts = 4;
        private const int VerifyFirstDelayMs = 60;
        private const int VerifyRetryDelayMs = 150;

        private enum LinkStatus
        {
            Absent,     // 没有匹配的 HID 接口：接收器 / 数据线都没插
            Silent,     // 接口在，但鼠标没有给出有效应答
            Ready
        }

        // 设备 I/O 串行化：电量扫描和面板组件的读写可能落在不同线程上（docs/plugins.md 14.4）。
        private readonly object _io = new object();
        private HidInterfaceInfo _known;             // 上一次应答成功的接口
        private string _name = "Incott G24";
        private int _lastRate = -1;
        private int _lastWriteTick;
        private bool _hasWritten;
        private string _lastNote;

        private readonly object _panelSync = new object();
        private IPanelHost _panel;
        private bool _wideRates;

        public override string Id
        {
            get { return "incott-g24"; }
        }

        public override string DisplayName
        {
            get { return "Incott G24 / G23"; }
        }

        public override string Description
        {
            get
            {
                return "Reads battery from an Incott G24/G23 mouse (receiver or USB) over HID feature " +
                       "report 9 and lets the panel change its polling rate.";
            }
        }

        public override string Version
        {
            get { return "1.0.0"; }
        }

        public override int Priority
        {
            get { return 60; }
        }

        public override int SuggestedTimeoutMs
        {
            get { return 4000; }
        }

        /// <summary>查询帧也算写设备；另外面板下拉会写回报率。</summary>
        public override bool WritesToDevice
        {
            get { return true; }
        }

        // ------------------------------------------------------------ 电量

        public override Task<PluginReadResult> ReadAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            // HidD_SetFeature / GetFeature 是同步调用，放到线程池上，不占用宿主的调度线程。
            return Task.Run(() => Scan(context, cancellationToken));
        }

        private PluginReadResult Scan(IPluginContext context, CancellationToken cancellationToken)
        {
            try
            {
                if (cancellationToken.IsCancellationRequested) return PluginReadResult.Empty();

                // 面板命令正占着设备：这一轮不读，交给宿主用缓存补全。
                if (!Monitor.TryEnter(_io, LockWaitMs))
                    return PluginReadResult.Observed(Mouse(null, null));

                bool wideRates;
                PluginReadResult result;
                try
                {
                    IncottLink link;
                    byte[] model;
                    var status = Connect(cancellationToken, out link, out model);
                    if (status == LinkStatus.Absent)
                    {
                        Note(context, "no Incott HID interface present");
                        return PluginReadResult.Absent();
                    }

                    if (status == LinkStatus.Silent)
                    {
                        Note(context, "interface present, mouse is not answering");
                        return PluginReadResult.Observed(Mouse(null, false));
                    }

                    using (link)
                    {
                        _name = model[2] == ModelG23 ? "Incott G23" : "Incott G24";
                        wideRates = _known != null && _known.ProductId == ReceiverProductId &&
                                    model[3] == ReceiverType8K;

                        var state = link.Query(CommandStatus, 0, 0, 1);
                        if (state == null)
                        {
                            Note(context, "interface present, status query got no valid answer");
                            result = PluginReadResult.Observed(Mouse(null, false));
                        }
                        else
                        {
                            // 规格 5.6：rdata[1] = 电量。超出 0–100 的值不当电量用。
                            var percent = state[1] <= 100 ? (int?)state[1] : null;
                            Note(context, "connected: " + _name);
                            result = PluginReadResult.Observed(Mouse(percent, true));
                        }
                    }
                }
                finally
                {
                    Monitor.Exit(_io);
                }

                EnsureRateOptions(wideRates);
                return result;
            }
            catch (Exception ex)
            {
                SafeError(context, "battery scan failed", ex);
                return PluginReadResult.Empty();
            }
        }

        private PeripheralDevice Mouse(int? percent, bool? connected)
        {
            // 充电状态枚举未定（规格 5.6 / 5.7），不上报。
            return Device(MouseId, _name, DeviceKind.Mouse, percent, false, null, connected);
        }

        // ------------------------------------------------------------ 连接

        /// <summary>
        /// 找到并打开能应答的接口，并用 8F（读型号）确认对面确实是 G23 / G24。调用方必须持有 _io。
        /// Windows 下接收器的 MI_02 有两个 usagePage 0xFF05 的顶层集合，只有一个能用（规格 9），
        /// 所以首次要逐个试；之后只用记住的那一个。
        /// </summary>
        private LinkStatus Connect(CancellationToken cancellationToken, out IncottLink link, out byte[] model)
        {
            link = null;
            model = null;

            if (_known != null)
            {
                var known = IncottLink.Open(_known);
                if (known != null)
                {
                    model = ReadModel(known);
                    if (model != null)
                    {
                        link = known;
                        return LinkStatus.Ready;
                    }

                    known.Dispose();
                    return LinkStatus.Silent;
                }

                // 打不开：接收器被拔掉或换了口，重新枚举。
                _known = null;
            }

            var candidates = FindCandidates();
            if (candidates.Count == 0) return LinkStatus.Absent;

            foreach (var candidate in candidates)
            {
                if (cancellationToken.IsCancellationRequested) break;

                var opened = IncottLink.Open(candidate);
                if (opened == null) continue;

                model = ReadModel(opened);
                if (model != null)
                {
                    _known = candidate;
                    link = opened;
                    return LinkStatus.Ready;
                }

                opened.Dispose();
            }

            model = null;
            return LinkStatus.Silent;
        }

        private static byte[] ReadModel(IncottLink link)
        {
            var model = link.Query(CommandModel, 0, 0, 1);
            if (model == null) return null;

            // 规格 5.5：其它型号值原厂直接判连接失败，这里同样不当作本插件的设备。
            return model[2] == ModelG23 || model[2] == ModelG24 ? model : null;
        }

        private static List<HidInterfaceInfo> FindCandidates()
        {
            var result = new List<HidInterfaceInfo>(2);
            foreach (var info in HidNative.EnumerateAllPresentCollections())
            {
                if (info == null || info.VendorId != VendorId) continue;
                if (info.ProductId != ReceiverProductId && info.ProductId != WiredProductId) continue;
                if (info.UsagePage != VendorUsagePage) continue;
                result.Add(info);
            }

            // 最像目标的排前面：usage 1、Feature 长度正好是 report ID + 8。
            result.Sort(delegate(HidInterfaceInfo left, HidInterfaceInfo right)
            {
                return CandidateRank(left).CompareTo(CandidateRank(right));
            });
            return result;
        }

        private static int CandidateRank(HidInterfaceInfo info)
        {
            var rank = 0;
            if (info.FeatureReportByteLength != IncottLink.PayloadLength + 1) rank += 2;
            if (info.Usage != VendorUsage) rank += 1;
            return rank;
        }

        // ------------------------------------------------------------ 面板：回报率

        public void AttachPanel(IPanelHost panel, IPluginContext context)
        {
            lock (_panelSync)
            {
                _panel = panel;
                _wideRates = false;
            }
            RegisterRateComponent(panel, false);
        }

        /// <summary>接的是 8K 接收器时才提供 2000 / 4000 / 8000 Hz；链路变了就重新注册选项。</summary>
        private void EnsureRateOptions(bool wideRates)
        {
            IPanelHost panel;
            lock (_panelSync)
            {
                panel = _panel;
                if (panel == null || _wideRates == wideRates) return;
                _wideRates = wideRates;
            }
            RegisterRateComponent(panel, wideRates);
        }

        private void RegisterRateComponent(IPanelHost panel, bool wideRates)
        {
            var order = wideRates ? WideRateOrder : StandardRateOrder;
            var options = new List<PanelOption>(order.Length);
            foreach (var index in order)
            {
                options.Add(new PanelOption(PanelData.FromInt32(index), RateLabel(index)));
            }

            panel.Register(
                new PanelComponent
                {
                    Id = RateComponentId,
                    DeviceId = MouseId,
                    Label = "回报率",
                    Kind = PanelComponentKind.Select,
                    Options = options,
                    Order = 10,
                    RefreshDelayMs = 1000
                },
                PanelChannel.Create(
                    (request, token) => Task.Run(() => ReadRate(request, token)),
                    (request, data, token) => Task.Run(() => WriteRate(request, data, token))));
        }

        private PanelComponentState ReadRate(PanelComponentRequest request, CancellationToken cancellationToken)
        {
            try
            {
                if (!Monitor.TryEnter(_io, LockWaitMs)) return null;
                try
                {
                    IncottLink link;
                    byte[] model;
                    if (Connect(cancellationToken, out link, out model) != LinkStatus.Ready)
                        return UnavailableRate(request);

                    using (link)
                    {
                        var reply = link.Query(CommandGetRate, 0, 0, 1);
                        if (reply == null || reply[1] >= RateTable.Length) return UnavailableRate(request);

                        _lastRate = reply[1];
                        return RateState(request, _lastRate, true);
                    }
                }
                finally
                {
                    Monitor.Exit(_io);
                }
            }
            catch (Exception ex)
            {
                SafeError(request.Context, "polling rate read failed", ex);
                return null;
            }
        }

        private PanelCommandResult WriteRate(PanelComponentRequest request, string data,
            CancellationToken cancellationToken)
        {
            try
            {
                // 不相信传进来的数据：必须是当前注册的选项之一，且在规格的下标表里。
                var index = PanelData.ToInt32(data, -1);
                if (index < 0 || index >= RateTable.Length || !IsOffered(request, index))
                    return PanelCommandResult.Fail("不支持的回报率");

                if (!Monitor.TryEnter(_io, LockWaitMs)) return PanelCommandResult.Fail("设备忙，请稍后再试");
                try
                {
                    IncottLink link;
                    byte[] model;
                    var status = Connect(cancellationToken, out link, out model);
                    if (status == LinkStatus.Absent) return PanelCommandResult.Fail("未找到接收器");
                    if (status != LinkStatus.Ready) return PanelCommandResult.Fail("鼠标未响应");

                    using (link)
                    {
                        // 1) 读原值。
                        var before = link.Query(CommandGetRate, 0, 0, 1);
                        if (before == null || before[1] >= RateTable.Length)
                            return PanelCommandResult.Fail("鼠标未响应");
                        if (before[1] == index)
                        {
                            _lastRate = index;
                            return PanelCommandResult.Ok();
                        }

                        // 2) 写：01 idx。
                        WaitWriteGap();
                        var sent = link.Send(CommandSetRate, (byte)index, 0, WriteSendAttempts);
                        _lastWriteTick = Environment.TickCount;
                        _hasWritten = true;
                        if (!sent) return PanelCommandResult.Fail("写入失败");

                        // 3) 回读比对。切换回报率时链路可能要重新同步，多读几次。
                        var actual = -1;
                        for (var attempt = 0; attempt < VerifyAttempts; attempt++)
                        {
                            if (cancellationToken.IsCancellationRequested) break;
                            Thread.Sleep(attempt == 0 ? VerifyFirstDelayMs : VerifyRetryDelayMs);

                            var after = link.Query(CommandGetRate, 0, 0, 1);
                            if (after == null || after[1] >= RateTable.Length) continue;
                            actual = after[1];
                            if (actual == index) break;
                        }

                        if (actual == index)
                        {
                            _lastRate = index;
                            SafeInfo(request.Context, "polling rate " + RateLabel(before[1]) + " -> " + RateLabel(index));
                            return PanelCommandResult.Ok();
                        }

                        if (actual < 0)
                        {
                            SafeWarn(request.Context, "polling rate write to " + RateLabel(index) +
                                                      ": no valid read-back");
                            return PanelCommandResult.Fail("写入后鼠标未响应");
                        }

                        _lastRate = actual;
                        SafeWarn(request.Context, "polling rate write to " + RateLabel(index) +
                                                  " not applied, device reports " + RateLabel(actual));
                        return PanelCommandResult.Fail("回报率未生效，当前为 " + RateLabel(actual));
                    }
                }
                finally
                {
                    Monitor.Exit(_io);
                }
            }
            catch (Exception ex)
            {
                SafeError(request.Context, "polling rate write failed", ex);
                return PanelCommandResult.Fail("写入失败");
            }
        }

        private void WaitWriteGap()
        {
            if (!_hasWritten) return;
            var elapsed = unchecked(Environment.TickCount - _lastWriteTick);
            if (elapsed >= 0 && elapsed < WriteGapMs) Thread.Sleep(WriteGapMs - elapsed);
        }

        /// <summary>鼠标不应答时：有上一次的值就置灰显示，没有就先不显示这一行。</summary>
        private PanelComponentState UnavailableRate(PanelComponentRequest request)
        {
            if (_lastRate < 0) return new PanelComponentState { Visible = false };
            return RateState(request, _lastRate, false);
        }

        private static PanelComponentState RateState(PanelComponentRequest request, int index, bool enabled)
        {
            return new PanelComponentState
            {
                Value = PanelData.FromInt32(index),
                // 设备当前值不在下拉选项里时（例如换过接收器），至少把真实值显示出来。
                Text = IsOffered(request, index) ? null : RateLabel(index),
                Enabled = enabled
            };
        }

        private static bool IsOffered(PanelComponentRequest request, int index)
        {
            var options = request == null || request.Component == null ? null : request.Component.Options;
            if (options == null) return false;

            var value = PanelData.FromInt32(index);
            foreach (var option in options)
            {
                if (option != null && string.Equals(option.Value, value, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static string RateLabel(int index)
        {
            return index >= 0 && index < RateTable.Length
                ? RateTable[index].ToString(CultureInfo.InvariantCulture) + " Hz"
                : "idx " + index.ToString(CultureInfo.InvariantCulture);
        }

        // ------------------------------------------------------------ 日志

        /// <summary>只在状态变化时记一行，避免每 60 秒刷一遍日志。调用方持有 _io。</summary>
        private void Note(IPluginContext context, string message)
        {
            if (string.Equals(_lastNote, message, StringComparison.Ordinal)) return;
            _lastNote = message;
            SafeInfo(context, message);
        }

        private static void SafeInfo(IPluginContext context, string message)
        {
            try
            {
                if (context != null && context.Logger != null) context.Logger.Info(message);
            }
            catch
            {
                // 日志失败不能影响扫描
            }
        }

        private static void SafeWarn(IPluginContext context, string message)
        {
            try
            {
                if (context != null && context.Logger != null) context.Logger.Warn(message);
            }
            catch
            {
                // 同上
            }
        }

        private static void SafeError(IPluginContext context, string message, Exception exception)
        {
            try
            {
                if (context != null && context.Logger != null) context.Logger.Error(message, exception);
            }
            catch
            {
                // 同上
            }
        }
    }
}
