using System.Threading;
using System.Threading.Tasks;
using Watt.Models;
using Watt.Plugins;

namespace Watt.Samples
{
    /// <summary>
    /// 最小可用的 Watt 电池插件：每次扫描都返回一台虚拟的 "Sample Keyboard"（42%）。
    ///
    /// 这个示例演示的是插件契约本身，不是真实设备的读取逻辑：
    ///   - 只继承 BatteryPluginBase，覆写 Id 与 ReadAsync；
    ///   - Id 必须稳定且全局唯一，宿主会把它写成设备行的 SourceId；
    ///   - Priority = 999 表示最低优先级（合并时数字越小越强）；
    ///   - ReadAsync 永不抛异常，用 PluginReadResult.Observed 返回观测结果；
    ///   - 不碰缓存 / UI / 文件，这些都由宿主负责。
    ///
    /// 安装方式：把 bin\Release\net48\Watt.Plugin.Sample.dll 复制到
    ///   %LOCALAPPDATA%\Watt\plugins\
    /// 然后重启 Watt.exe（或用 --selftest 验证）。
    ///
    /// 面板组件（Watt 2.4.0 / 契约 1.1 起）：本示例同时实现 IPanelComponentPlugin，
    /// 在 "Sample Keyboard" 这一行下面添加开关、下拉、滑块、按钮和只读文本各一个。
    /// 它们的“设备状态”只是内存里的几个字段，真实插件在 ReadAsync / WriteAsync 里读写设备。
    /// </summary>
    public sealed class SamplePlugin : BatteryPluginBase, IPanelComponentPlugin
    {
        private const string KeyboardId = "sample:keyboard-1";

        // 假装这是设备里的配置。面板组件的读写和电量扫描可能在不同线程上，所以加锁。
        private readonly object _sync = new object();
        private bool _backlight = true;
        private string _pollingRate = "1000";
        private int _brightness = 3;
        private int _resetCount;
        /// <summary>稳定的小写 kebab-case 标识；发布后不要再改，否则缓存/覆盖关系都会失效。</summary>
        public override string Id
        {
            get { return "sample-demo"; }
        }

        public override string DisplayName
        {
            get { return "Sample Demo Plugin"; }
        }

        public override string Description
        {
            get { return "Demo plugin: reports one fake keyboard at 42% for API testing."; }
        }

        public override string Version
        {
            get { return "1.0.0"; }
        }

        /// <summary>数值越小越强；真实插件建议 100 以上，内置插件是 10~50。</summary>
        public override int Priority
        {
            get { return 999; }
        }

        /// <summary>一次扫描的软预算，宿主会把它限制在 500~15000 ms。</summary>
        public override int SuggestedTimeoutMs
        {
            get { return 3000; }
        }

        /// <summary>本插件不向设备发任何报文（纯演示）。</summary>
        public override bool WritesToDevice
        {
            get { return false; }
        }

        public override Task<PluginReadResult> ReadAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            // 真实插件通常在这里：探测传输层是否存在 -> 枚举设备 -> 解析电量。
            // 传输层不在（接收器拔掉/没有蓝牙）时返回 PluginReadResult.Absent()；
            // 传输层在但没有要报告的设备时返回 PluginReadResult.Empty()。
            //
            // 这里每次都创建新的 PeripheralDevice 实例，避免宿主填充 SourceId 等字段时
            // 复用上一次扫描的对象（示例代码保持无状态，也便于理解）。
            var fakeKeyboard = Device(
                id: KeyboardId,
                name: "Sample Keyboard",
                kind: DeviceKind.Keyboard,
                percent: 42,
                charging: false,
                address: null,
                connected: true);

            return Task.FromResult(PluginReadResult.Observed(fakeKeyboard));
        }

        /// <summary>
        /// 宿主加载插件后调用一次：在这里“申请”把组件加到面板上。
        /// 这里只做注册，不要访问设备；需要的话可以把 panel 存起来，以后随时增删组件。
        ///
        /// 每个组件有一条双向数据通道：
        ///   read  宿主 -> 插件：“现在该显示什么？”宿主每次刷新（定时 / 手动 / 命令后的
        ///         延迟刷新）结束时都会调用，所以组件总是跟着主程序一起更新；
        ///   write 用户 -> 插件：用户操作了控件，data 是新值（开关 "true"/"false"、
        ///         下拉的选项 Value、滑块的整数文本、按钮则是组件当前的 Value）。
        /// write 返回后，宿主等 RefreshDelayMs 毫秒再自动刷新一次，用设备的真实状态校正界面。
        /// </summary>
        public void AttachPanel(IPanelHost panel, IPluginContext context)
        {
            // 开关：DeviceId 指向上面那台设备的 Id，组件就画在这台设备的那一行下面。
            panel.Register(
                new PanelComponent
                {
                    Id = "backlight",
                    DeviceId = KeyboardId,
                    Label = "背光",
                    Kind = PanelComponentKind.Toggle,
                    Order = 10
                },
                PanelChannel.Create(
                    (request, token) =>
                    {
                        lock (_sync)
                            return Task.FromResult(new PanelComponentState(PanelData.FromBoolean(_backlight)));
                    },
                    (request, data, token) =>
                    {
                        lock (_sync) _backlight = PanelData.ToBoolean(data);
                        return Task.FromResult(PanelCommandResult.Ok());
                    }));

            // 下拉：Options 的 Value 是发给插件的数据，Label 是给用户看的文字。
            panel.Register(
                new PanelComponent
                {
                    Id = "polling-rate",
                    DeviceId = KeyboardId,
                    Label = "回报率",
                    Kind = PanelComponentKind.Select,
                    Order = 20,
                    Options = new[]
                    {
                        new PanelOption("1000", "1000 Hz"),
                        new PanelOption("500", "500 Hz"),
                        new PanelOption("250", "250 Hz"),
                        new PanelOption("125", "125 Hz")
                    },
                    // 假设设备切换回报率要 1.5 秒才稳定：命令发出 1.5 秒后宿主再自动刷新。
                    RefreshDelayMs = 1500
                },
                PanelChannel.Create(
                    (request, token) =>
                    {
                        lock (_sync) return Task.FromResult(new PanelComponentState(_pollingRate));
                    },
                    (request, data, token) =>
                    {
                        // 永远不要相信传进来的数据：不认识的值直接拒绝，界面会回到原值，
                        // Message 会显示在面板标题栏。
                        if (data != "1000" && data != "500" && data != "250" && data != "125")
                            return Task.FromResult(PanelCommandResult.Fail("不支持的回报率"));

                        lock (_sync) _pollingRate = data;
                        return Task.FromResult(PanelCommandResult.Ok());
                    }));

            // 滑块：整数范围 + 步长。State.Text 可以给数值配一个显示文本。
            panel.Register(
                new PanelComponent
                {
                    Id = "brightness",
                    DeviceId = KeyboardId,
                    Label = "亮度",
                    Kind = PanelComponentKind.Slider,
                    Order = 30,
                    Minimum = 0,
                    Maximum = 4,
                    Step = 1
                },
                PanelChannel.Create(
                    (request, token) =>
                    {
                        lock (_sync)
                        {
                            return Task.FromResult(new PanelComponentState(
                                PanelData.FromInt32(_brightness), _brightness + " 档"));
                        }
                    },
                    (request, data, token) =>
                    {
                        var level = PanelData.ToInt32(data, -1);
                        if (level < 0 || level > 4)
                            return Task.FromResult(PanelCommandResult.Fail("亮度超出范围"));

                        lock (_sync) _brightness = level;
                        return Task.FromResult(PanelCommandResult.Ok());
                    }));

            // 只读文本：只有 read，没有 write。这里显示“恢复默认”被点了几次。
            panel.Register(
                new PanelComponent
                {
                    Id = "reset-count",
                    DeviceId = KeyboardId,
                    Label = "已恢复默认",
                    Kind = PanelComponentKind.Text,
                    Order = 40
                },
                PanelChannel.Create(
                    (request, token) =>
                    {
                        lock (_sync)
                            return Task.FromResult(new PanelComponentState(null, _resetCount + " 次"));
                    },
                    null));

            // 按钮：State.Text 是按钮上的文字。命令改了其他组件的状态，但这里不用自己去
            // 通知它们——命令之后的那次自动刷新会把所有组件重新读一遍。
            panel.Register(
                new PanelComponent
                {
                    Id = "reset",
                    DeviceId = KeyboardId,
                    Label = "示例设置",
                    Kind = PanelComponentKind.Button,
                    Order = 50,
                    RefreshDelayMs = 300
                },
                PanelChannel.Create(
                    (request, token) => Task.FromResult(new PanelComponentState(null, "恢复默认")),
                    (request, data, token) =>
                    {
                        lock (_sync)
                        {
                            _backlight = true;
                            _pollingRate = "1000";
                            _brightness = 3;
                            _resetCount++;
                        }
                        return Task.FromResult(PanelCommandResult.Ok());
                    }));
        }
    }
}
