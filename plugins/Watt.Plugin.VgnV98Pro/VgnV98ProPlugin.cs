using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Watt.Models;
using Watt.Plugins.Support;

namespace Watt.Plugins.Vgn
{
    /// <summary>
    /// VGN V98 PRO（2.4G 接收器）：读取电量，并在面板上提供“灯光”开关和“灯效”下拉。
    ///
    /// 协议依据：仓库根目录《键盘-VGN-V98PRO-链接规格.md》。
    ///   - 设备：VID 0x320F / PID 0x5088（7 种型号共用），必须再按 usagePage 0xFF1C 过滤；
    ///   - 通道：Output report 4 发请求，Input report 4 收应答（见 VgnLink）；
    ///   - 本插件发出的帧：
    ///       1A  读电量（应答第 7 字节，0–100）                          只读
    ///       05  读配置块（48 字节，偏移 0 / 24 两包）                   只读
    ///       06  写配置块（整表写回，两包）——只在用户操作面板控件时发送   写
    ///
    /// 灯效下拉：配置块偏移 1 的灯效模式，取值 1–20。名称、顺序和取值来自官方驱动 VGN HUB
    /// （drive.vgnlab.com.cn）的灯效数组 dynamicLight 和中文语言包 lightModeName，见 LightModes。
    /// 其中 20 就是官方的“关闭”。
    ///
    /// 灯光开关：照官方驱动的做法——它关灯用的是 closedLighting()，即把模式写成 20；配置块
    /// 偏移 28 虽然被读作“灯效总开关”，但官方界面从不写它，这里也不碰。所以：
    ///   关 = 把模式写成 20，并记住原来的模式（内存 + 插件数据目录的 light-mode.txt）；
    ///   开 = 把模式写回记住的值，没有记录时用 DefaultLightMode（常亮）。
    /// 两个控件改的都只是模式这一个字节，亮度、速度、颜色等其余字节原样写回。
    ///
    /// 写入保护（规格没有给出证据等级；下面的做法来自 2026-11-29 在本机的一次试写）：
    ///   - 写之前先读整表，模式 / 亮度 / 回报率三个已知字段不在规格范围内就拒绝写；
    ///   - 第一次写之前把原始配置块存到插件数据目录的 config-backup.hex；
    ///   - 每包等键盘的应答，写完整表回读、逐字节比对，不一致就补写（见 WriteConfigVerified）。
    ///     只睡 20 ms 就发第二包、只比对亮度字节的写法在实机上丢过第二包，后 24 字节被擦成了 FF。
    ///
    /// 已知限制：
    ///   - 规格没有充电状态字段，不上报充电；
    ///   - 键盘关机时接收器回什么（不应答，还是回 0）规格没有说明；
    ///   - 不要和厂商驱动同时使用，两边会读到对方的应答帧。
    /// </summary>
    public sealed class VgnV98ProPlugin : BatteryPluginBase, IPanelComponentPlugin
    {
        private const string KeyboardId = "vgn:v98pro:2g4";
        private const string KeyboardName = "VGN V98 PRO";
        private const string LightComponentId = "lighting";
        private const string ModeComponentId = "light-mode";

        private const ushort VendorId = 0x320F;
        private const ushort ProductId = 0x5088;
        private const ushort VendorUsagePage = 0xFF1C;
        private const ushort VendorUsage = 0x92;

        private const byte CommandReadConfig = 0x05;
        private const byte CommandWriteConfig = 0x06;
        private const byte CommandBattery = 0x1A;
        private const byte BatteryLength = 6;        // 规格 4.1：00 00 1A 06 00 00 00
        private const int BatteryIndex = 7;
        private const int BatteryAttempts = 2;

        private const int ConfigLength = 48;
        private const byte ChunkLength = 24;         // 接收器模式每包固定 24 字节
        private const int OffsetLightMode = 1;       // 1–20
        private const int OffsetBrightness = 2;      // 0–10
        private const int OffsetPollingRate = 22;    // 0–3
        private const int MaxLightMode = 20;
        private const int MaxBrightness = 10;
        private const int MaxPollingRate = 3;

        private const int LightModeOff = 20;         // 官方“关闭”
        private const int DefaultLightMode = 6;      // 常亮：没有记录时“开”用的灯效

        /// <summary>
        /// 官方驱动的灯效表，顺序与官方界面一致（dynamicLight 数组）。
        /// 每项：{ 模式取值, 中文语言包里的名称 }。
        /// </summary>
        private static readonly KeyValuePair<int, string>[] LightModes =
        {
            new KeyValuePair<int, string>(6, "常亮"),
            new KeyValuePair<int, string>(1, "随波逐流"),
            new KeyValuePair<int, string>(2, "彩云纷飞"),
            new KeyValuePair<int, string>(3, "峰回路转"),
            new KeyValuePair<int, string>(4, "光之审判"),
            new KeyValuePair<int, string>(5, "呼吸"),
            new KeyValuePair<int, string>(7, "踏雪无痕"),
            new KeyValuePair<int, string>(8, "泛起涟漪"),
            new KeyValuePair<int, string>(9, "奔逸绝尘"),
            new KeyValuePair<int, string>(10, "暗流涌动"),
            new KeyValuePair<int, string>(11, "百花齐放"),
            new KeyValuePair<int, string>(12, "流星赶月"),
            new KeyValuePair<int, string>(13, "大鹏展翅"),
            new KeyValuePair<int, string>(14, "川流不息"),
            new KeyValuePair<int, string>(15, "雨落纷纷"),
            new KeyValuePair<int, string>(16, "左右逢源"),
            new KeyValuePair<int, string>(17, "众志成城"),
            new KeyValuePair<int, string>(18, "速度激情"),
            new KeyValuePair<int, string>(19, "自定义"),
            new KeyValuePair<int, string>(LightModeOff, "关闭")
        };

        private const int ReplyTimeoutMs = 500;      // 规格 5.3
        private const int ChunkGapMs = 25;           // 规格 4.3：包间间隔 20 ms（在等到应答之后再留）
        private const int ChunkAttempts = 2;         // 一包没等到应答时重发
        private const int SettleMs = 150;            // 写完到回读
        private const int WriteRounds = 3;           // 写 + 整表回读，不一致就补写
        private const int BlockCacheMs = 1500;       // 同一轮刷新里两个组件共用一次配置块读取
        private const int LockWaitMs = 2000;

        private const string ModeFile = "light-mode.txt";
        private const string BackupFile = "config-backup.hex";

        private enum LinkStatus
        {
            Absent,     // 没有匹配的 HID 接口：接收器没插
            Silent,     // 接口在，但对读电量没有应答
            Ready
        }

        // 设备 I/O 串行化：电量扫描和面板组件的读写可能落在不同线程上（docs/plugins.md 14.4）。
        private readonly object _io = new object();
        private HidInterfaceInfo _known;             // 上一次应答成功的接口
        private bool? _lastLight;
        private int _lastMode = -1;
        private byte[] _block;                       // 最近一次读到并校验过的配置块
        private int _blockTick;
        private bool _badBlockLogged;
        private int _savedMode;                      // 关灯前的灯效；0 = 还没有记录
        private string _lastNote;

        public override string Id
        {
            get { return "vgn-v98pro-2g4"; }
        }

        public override string DisplayName
        {
            get { return "VGN V98 PRO 2.4G"; }
        }

        public override string Description
        {
            get
            {
                return "Reads battery from a VGN V98 PRO keyboard through its 2.4G dongle and lets the " +
                       "panel switch the lighting on/off and pick a lighting effect.";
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

        /// <summary>查询帧也算写设备；另外面板开关会写配置块。</summary>
        public override bool WritesToDevice
        {
            get { return true; }
        }

        // ------------------------------------------------------------ 电量

        public override Task<PluginReadResult> ReadAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            // 等应答是阻塞的，放到线程池上，不占用宿主的调度线程。
            return Task.Run(() => Scan(context, cancellationToken));
        }

        private PluginReadResult Scan(IPluginContext context, CancellationToken cancellationToken)
        {
            try
            {
                if (cancellationToken.IsCancellationRequested) return PluginReadResult.Empty();

                // 面板命令正占着设备：这一轮不读，交给宿主用缓存补全。
                if (!Monitor.TryEnter(_io, LockWaitMs))
                    return PluginReadResult.Observed(Keyboard(null, null));

                try
                {
                    VgnLink link;
                    int? percent;
                    var status = Connect(cancellationToken, out link, out percent);
                    if (link != null) link.Dispose();

                    if (status == LinkStatus.Absent)
                    {
                        Note(context, "no VGN V98 PRO dongle interface present");
                        return PluginReadResult.Absent();
                    }

                    if (status == LinkStatus.Silent)
                    {
                        // 接收器在、键盘不应答（休眠 / 关机）：继续报告这一行，电量交给宿主缓存。
                        Note(context, "dongle present, keyboard is not answering");
                        return PluginReadResult.Observed(Keyboard(null, false));
                    }

                    Note(context, "connected");
                    return PluginReadResult.Observed(Keyboard(percent, true));
                }
                finally
                {
                    Monitor.Exit(_io);
                }
            }
            catch (Exception ex)
            {
                SafeError(context, "battery scan failed", ex);
                return PluginReadResult.Empty();
            }
        }

        private static PeripheralDevice Keyboard(int? percent, bool? connected)
        {
            return Device(KeyboardId, KeyboardName, DeviceKind.Keyboard, percent, false, null, connected);
        }

        // ------------------------------------------------------------ 连接

        /// <summary>
        /// 找到并打开能应答的接口，用读电量（1A）确认。调用方必须持有 _io，并负责释放 link。
        /// percent 是这次读到的电量；应答里的值不在 0–100 内时为 null。
        /// </summary>
        private LinkStatus Connect(CancellationToken cancellationToken, out VgnLink link, out int? percent)
        {
            link = null;
            percent = null;

            if (_known != null)
            {
                var known = VgnLink.Open(_known);
                if (known != null)
                {
                    if (TryReadBattery(known, cancellationToken, out percent))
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

                var opened = VgnLink.Open(candidate);
                if (opened == null) continue;

                if (TryReadBattery(opened, cancellationToken, out percent))
                {
                    _known = candidate;
                    link = opened;
                    return LinkStatus.Ready;
                }

                opened.Dispose();
            }

            return LinkStatus.Silent;
        }

        private static bool TryReadBattery(VgnLink link, CancellationToken cancellationToken, out int? percent)
        {
            percent = null;

            // 实测：空闲一段时间后的第一帧偶尔收不到应答，紧接着重发就正常（应答约 25 ms 到）。
            // 所以超时后再发一次，不让一次丢帧把在线的键盘判成“不应答”。
            for (var attempt = 0; attempt < BatteryAttempts; attempt++)
            {
                if (cancellationToken.IsCancellationRequested) return false;

                var reply = link.Request(CommandBattery, BatteryLength, 0, ReplyTimeoutMs, cancellationToken);
                if (reply == null || reply.Length <= BatteryIndex) continue;

                var value = reply[BatteryIndex];
                if (value <= 100) percent = value;
                return true;
            }
            return false;
        }

        private static List<HidInterfaceInfo> FindCandidates()
        {
            var result = new List<HidInterfaceInfo>(2);
            foreach (var info in HidNative.EnumerateAllPresentCollections())
            {
                if (info == null || info.VendorId != VendorId || info.ProductId != ProductId) continue;
                if (info.UsagePage != VendorUsagePage) continue;
                result.Add(info);
            }

            // usage 0x92 的集合排前面。
            result.Sort(delegate(HidInterfaceInfo left, HidInterfaceInfo right)
            {
                return (left.Usage == VendorUsage ? 0 : 1).CompareTo(right.Usage == VendorUsage ? 0 : 1);
            });
            return result;
        }

        // ------------------------------------------------------------ 配置块

        /// <summary>读 48 字节配置块（05，偏移 0 / 24 两包）。任何一包没有应答都返回 null。</summary>
        private static byte[] ReadConfig(VgnLink link, CancellationToken cancellationToken)
        {
            var block = new byte[ConfigLength];
            for (var offset = 0; offset < ConfigLength; offset += ChunkLength)
            {
                var reply = link.Request(CommandReadConfig, ChunkLength, offset, ReplyTimeoutMs, cancellationToken);
                if (reply == null || reply.Length < VgnLink.HeaderLength + ChunkLength) return null;
                Array.Copy(reply, VgnLink.HeaderLength, block, offset, ChunkLength);
            }
            return block;
        }

        /// <summary>
        /// 把 want 写进键盘，直到整表回读一致为止（最多 WriteRounds 轮）。
        ///
        /// 实测（规格里没有）：
        ///   - 键盘对 06 有应答帧，回显命令码、长度和偏移，几毫秒内到；
        ///   - 第二包没写进去时，后 24 字节读回来是全 FF，而前 24 字节是新值。由此推断偏移 0
        ///     那一包会把整张表擦掉；单独补写第二包可以恢复（实测过一次）。
        /// 所以每包都等应答（没等到就重发同一包），写完整表回读；不一致就补写：
        /// 前半段不对 → 两包都重写；只有后半段不对 → 只补第二包。
        ///
        /// 一旦开始写就不响应取消：写到一半停下会把键盘留在后半段被擦空的状态。
        /// </summary>
        private static bool WriteConfigVerified(VgnLink link, byte[] want, out byte[] after)
        {
            after = null;
            if (link.MaxDataLength < ChunkLength) return false;

            for (var round = 0; round < WriteRounds; round++)
            {
                var firstHalfOk = after != null && SameBytes(after, want, 0, ChunkLength);
                if (!firstHalfOk)
                {
                    WriteChunk(link, want, 0);
                    Thread.Sleep(ChunkGapMs);
                }
                WriteChunk(link, want, ChunkLength);

                Thread.Sleep(SettleMs);
                after = ReadConfig(link, CancellationToken.None);
                if (after != null && SameBytes(after, want, 0, ConfigLength)) return true;
            }
            return false;
        }

        /// <summary>写一包并等应答；没有应答就重发同一包（内容相同，重复写是幂等的）。</summary>
        private static bool WriteChunk(VgnLink link, byte[] block, int offset)
        {
            for (var attempt = 0; attempt < ChunkAttempts; attempt++)
            {
                if (!link.Send(CommandWriteConfig, ChunkLength, offset, block, offset)) continue;
                if (link.WaitReply(CommandWriteConfig, offset, ReplyTimeoutMs, CancellationToken.None) != null)
                    return true;
            }
            return false;
        }

        /// <summary>三个已知字段都在规格给出的范围内，才认为读到的确实是配置块。</summary>
        private static bool LooksLikeConfig(byte[] block)
        {
            return block[OffsetLightMode] >= 1 && block[OffsetLightMode] <= MaxLightMode &&
                   block[OffsetBrightness] <= MaxBrightness &&
                   block[OffsetPollingRate] <= MaxPollingRate;
        }

        // ------------------------------------------------------------ 面板：灯光开关 + 灯效

        public void AttachPanel(IPanelHost panel, IPluginContext context)
        {
            // 灯光开关：亮度 0 <-> 记住的亮度。
            panel.Register(
                new PanelComponent
                {
                    Id = LightComponentId,
                    DeviceId = KeyboardId,
                    Label = "灯光",
                    Kind = PanelComponentKind.Toggle,
                    Order = 10,
                    RefreshDelayMs = 1000
                },
                PanelChannel.Create(
                    (request, token) => Task.Run(() => ReadLight(request, token)),
                    (request, data, token) => Task.Run(() => WriteLight(request, data, token))));

            // 灯效：配置块偏移 1 的模式号，选项用官方名称和官方顺序。
            var modes = new List<PanelOption>(LightModes.Length);
            foreach (var mode in LightModes)
            {
                modes.Add(new PanelOption(PanelData.FromInt32(mode.Key), mode.Value));
            }

            panel.Register(
                new PanelComponent
                {
                    Id = ModeComponentId,
                    DeviceId = KeyboardId,
                    Label = "灯效",
                    Kind = PanelComponentKind.Select,
                    Options = modes,
                    Order = 20,
                    RefreshDelayMs = 1000
                },
                PanelChannel.Create(
                    (request, token) => Task.Run(() => ReadMode(request, token)),
                    (request, data, token) => Task.Run(() => WriteMode(request, data, token))));
        }

        private PanelComponentState ReadLight(PanelComponentRequest request, CancellationToken cancellationToken)
        {
            try
            {
                bool busy;
                var block = ReadBlock(request.Context, cancellationToken, out busy);
                if (busy) return null;
                if (block == null) return UnavailableLight();
                return new PanelComponentState(PanelData.FromBoolean(block[OffsetLightMode] != LightModeOff));
            }
            catch (Exception ex)
            {
                SafeError(request.Context, "lighting read failed", ex);
                return null;
            }
        }

        private PanelComponentState ReadMode(PanelComponentRequest request, CancellationToken cancellationToken)
        {
            try
            {
                bool busy;
                var block = ReadBlock(request.Context, cancellationToken, out busy);
                if (busy) return null;
                if (block == null) return UnavailableMode();
                return new PanelComponentState(PanelData.FromInt32(block[OffsetLightMode]));
            }
            catch (Exception ex)
            {
                SafeError(request.Context, "light mode read failed", ex);
                return null;
            }
        }

        private PanelCommandResult WriteLight(PanelComponentRequest request, string data,
            CancellationToken cancellationToken)
        {
            try
            {
                // 不相信传进来的数据：开关只接受 "true" / "false"。
                if (!string.Equals(data, PanelData.True, StringComparison.Ordinal) &&
                    !string.Equals(data, PanelData.False, StringComparison.Ordinal))
                    return PanelCommandResult.Fail("无效的开关值");
                var turnOn = PanelData.ToBoolean(data);

                return ChangeConfig(request, cancellationToken, turnOn ? "lighting on" : "lighting off",
                    delegate(byte[] block)
                    {
                        if (turnOn == (block[OffsetLightMode] != LightModeOff)) return null;

                        // 只改模式字节。关之前的灯效已经在 ChangeConfig 里（Keep）记下了。
                        var updated = (byte[])block.Clone();
                        updated[OffsetLightMode] = (byte)(turnOn ? LoadMode(request.Context) : LightModeOff);
                        return updated;
                    });
            }
            catch (Exception ex)
            {
                SafeError(request.Context, "lighting write failed", ex);
                return PanelCommandResult.Fail("写入失败");
            }
        }

        private PanelCommandResult WriteMode(PanelComponentRequest request, string data,
            CancellationToken cancellationToken)
        {
            try
            {
                // 不相信传进来的数据：只接受规格给出的模式号 1–20。
                var mode = PanelData.ToInt32(data, -1);
                if (mode < 1 || mode > MaxLightMode) return PanelCommandResult.Fail("不支持的灯效");

                return ChangeConfig(request, cancellationToken,
                    "light mode " + mode.ToString(CultureInfo.InvariantCulture),
                    delegate(byte[] block)
                    {
                        if (block[OffsetLightMode] == mode) return null;

                        // 只改模式字节；选“关闭”（20）就是关灯，选其他灯效就是开灯。
                        var updated = (byte[])block.Clone();
                        updated[OffsetLightMode] = (byte)mode;
                        return updated;
                    });
            }
            catch (Exception ex)
            {
                SafeError(request.Context, "light mode write failed", ex);
                return PanelCommandResult.Fail("写入失败");
            }
        }

        /// <summary>
        /// 读一份校验过的配置块给组件显示用。宿主一轮刷新里会挨个读两个组件，所以
        /// BlockCacheMs 之内复用同一次读取，不重复发帧。返回的数组只读，不要改。
        /// busy = true：设备正被别的操作占着（返回 null，界面保持原样）。
        /// </summary>
        private byte[] ReadBlock(IPluginContext context, CancellationToken cancellationToken, out bool busy)
        {
            busy = false;
            if (!Monitor.TryEnter(_io, LockWaitMs))
            {
                busy = true;
                return null;
            }

            try
            {
                if (_block != null)
                {
                    var age = unchecked(Environment.TickCount - _blockTick);
                    if (age >= 0 && age < BlockCacheMs) return _block;
                    _block = null;
                }

                VgnLink link;
                int? percent;
                if (Connect(cancellationToken, out link, out percent) != LinkStatus.Ready) return null;

                using (link)
                {
                    var block = ReadConfig(link, cancellationToken);
                    if (block == null) return null;

                    if (!LooksLikeConfig(block))
                    {
                        if (!_badBlockLogged)
                        {
                            _badBlockLogged = true;
                            SafeWarn(context, "config block looks wrong, lighting controls disabled: " + Hex(block));
                        }
                        return null;
                    }

                    Keep(context, block);
                    return block;
                }
            }
            finally
            {
                Monitor.Exit(_io);
            }
        }

        /// <summary>记下一份刚从键盘读到、校验过的配置块。调用方持有 _io。</summary>
        private void Keep(IPluginContext context, byte[] block)
        {
            _block = block;
            _blockTick = Environment.TickCount;
            _badBlockLogged = false;
            _lastLight = block[OffsetLightMode] != LightModeOff;
            _lastMode = block[OffsetLightMode];
            if (block[OffsetLightMode] != LightModeOff) RememberMode(context, block[OffsetLightMode]);
        }

        /// <summary>
        /// 改配置块的公共流程：读原值并校验 → edit 给出新表（返回 null = 已经是目标值，不用写）
        /// → 第一次写之前备份 → 写入并整表回读比对（见 WriteConfigVerified）。
        /// </summary>
        private PanelCommandResult ChangeConfig(PanelComponentRequest request, CancellationToken cancellationToken,
            string what, Func<byte[], byte[]> edit)
        {
            if (!Monitor.TryEnter(_io, LockWaitMs)) return PanelCommandResult.Fail("设备忙，请稍后再试");
            try
            {
                _block = null;   // 不管成败，下一次显示都以键盘里的实际内容为准

                VgnLink link;
                int? percent;
                var status = Connect(cancellationToken, out link, out percent);
                if (status == LinkStatus.Absent) return PanelCommandResult.Fail("未找到接收器");
                if (status != LinkStatus.Ready) return PanelCommandResult.Fail("键盘未响应");

                using (link)
                {
                    // 1) 读原值，并确认读到的确实是配置块。
                    var block = ReadConfig(link, cancellationToken);
                    if (block == null) return PanelCommandResult.Fail("键盘未响应");
                    if (!LooksLikeConfig(block))
                    {
                        SafeWarn(request.Context, what + " refused, config block looks wrong: " + Hex(block));
                        return PanelCommandResult.Fail("配置内容异常，已取消写入");
                    }
                    Keep(request.Context, block);

                    // 2) 只改需要改的字节，其余原样写回。
                    var updated = edit(block);
                    if (updated == null) return PanelCommandResult.Ok();

                    BackupOnce(request.Context, block);

                    // 3) 写入并整表回读比对（不一致会自动补写）。
                    byte[] after;
                    if (!WriteConfigVerified(link, updated, out after))
                    {
                        _block = null;
                        if (after != null && LooksLikeConfig(after))
                        {
                            _lastLight = after[OffsetLightMode] != LightModeOff;
                            _lastMode = after[OffsetLightMode];
                        }

                        SafeWarn(request.Context, what + " NOT verified. wanted: " + Hex(updated) +
                                                  " device has: " + (after == null ? "(no reply)" : Hex(after)) +
                                                  " original: " + Hex(block));
                        return PanelCommandResult.Fail("写入未通过校验，键盘配置可能不完整（详见日志）");
                    }

                    Keep(request.Context, after);
                    SafeInfo(request.Context, what + ": mode " + block[OffsetLightMode] + " -> " +
                                              after[OffsetLightMode] + ", brightness " + block[OffsetBrightness] +
                                              " -> " + after[OffsetBrightness]);
                    return PanelCommandResult.Ok();
                }
            }
            finally
            {
                Monitor.Exit(_io);
            }
        }

        /// <summary>键盘不应答时：有上一次的值就置灰显示，没有就先不显示这一行。</summary>
        private PanelComponentState UnavailableLight()
        {
            var last = _lastLight;
            if (!last.HasValue) return new PanelComponentState { Visible = false };
            return new PanelComponentState(PanelData.FromBoolean(last.Value)) { Enabled = false };
        }

        private PanelComponentState UnavailableMode()
        {
            var last = _lastMode;
            if (last < 1) return new PanelComponentState { Visible = false };
            return new PanelComponentState(PanelData.FromInt32(last)) { Enabled = false };
        }

        // ------------------------------------------------------------ 插件数据目录

        /// <summary>“开”时要恢复的灯效：内存 → light-mode.txt → 默认值。调用方持有 _io。</summary>
        private int LoadMode(IPluginContext context)
        {
            if (_savedMode > 0) return _savedMode;

            try
            {
                var path = DataPath(context, ModeFile);
                if (path != null && File.Exists(path))
                {
                    int value;
                    if (int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out value) &&
                        value >= 1 && value <= MaxLightMode && value != LightModeOff)
                        _savedMode = value;
                }
            }
            catch
            {
                // 读不到就用默认值
            }

            return _savedMode > 0 ? _savedMode : DefaultLightMode;
        }

        private void RememberMode(IPluginContext context, int mode)
        {
            if (mode < 1 || mode > MaxLightMode || mode == LightModeOff || mode == _savedMode) return;
            _savedMode = mode;

            try
            {
                var path = DataPath(context, ModeFile);
                if (path != null)
                    AtomicFile.WriteAllText(path, mode.ToString(CultureInfo.InvariantCulture), null);
            }
            catch
            {
                // 存不下来只影响重启后的恢复值
            }
        }

        /// <summary>第一次写设备之前，把原始配置块留一份，出问题时可以照着写回去。</summary>
        private static void BackupOnce(IPluginContext context, byte[] block)
        {
            try
            {
                var path = DataPath(context, BackupFile);
                if (path == null || File.Exists(path)) return;
                AtomicFile.WriteAllText(path, Hex(block), null);
            }
            catch
            {
                // 备份失败不阻止用户的操作
            }
        }

        private static string DataPath(IPluginContext context, string fileName)
        {
            if (context == null || string.IsNullOrEmpty(context.DataDirectory)) return null;
            return Path.Combine(context.DataDirectory, fileName);
        }

        // ------------------------------------------------------------ 辅助

        private static bool SameBytes(byte[] left, byte[] right, int offset, int count)
        {
            if (left.Length < offset + count || right.Length < offset + count) return false;
            for (var i = offset; i < offset + count; i++)
            {
                if (left[i] != right[i]) return false;
            }
            return true;
        }

        private static string Hex(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 3);
            for (var i = 0; i < bytes.Length; i++)
            {
                if (i > 0) text.Append(' ');
                text.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
            }
            return text.ToString();
        }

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
