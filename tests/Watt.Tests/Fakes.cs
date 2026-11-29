using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Watt.Battery;
using Watt.Models;
using Watt.Plugins;

namespace Watt.Tests
{
    internal sealed class FakePlugin : BatteryPluginBase
    {
        private readonly string _id;
        private int _calls;

        internal FakePlugin(string id, int priority = 100, int timeoutMs = 5000)
        {
            _id = id;
            Priority = priority;
            SuggestedTimeoutMs = timeoutMs;
        }

        public override string Id
        {
            get { return _id; }
        }

        public override string DisplayName
        {
            get { return _id; }
        }

        public override int Priority { get; }

        public override int SuggestedTimeoutMs { get; }

        internal Func<CancellationToken, Task<PluginReadResult>> Handler { get; set; }

        internal int Calls
        {
            get { return Volatile.Read(ref _calls); }
        }

        public override Task<PluginReadResult> ReadAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var handler = Handler;
            if (handler == null) return Task.FromResult(PluginReadResult.Empty());
            return handler(cancellationToken);
        }

        internal LoadedPlugin Loaded(string dataRoot = null)
        {
            return new LoadedPlugin
            {
                Plugin = this,
                Context = new FakeContext(dataRoot ?? TestEnv.DataRoot),
                AssemblyPath = "fake://" + _id
            };
        }
    }

    internal sealed class FakeContext : IPluginContext
    {
        internal FakeContext(string dataDirectory)
        {
            DataDirectory = dataDirectory;
            Logger = new NullLogger();
        }

        public string DataDirectory { get; private set; }
        public IPluginLogger Logger { get; private set; }

        private sealed class NullLogger : IPluginLogger
        {
            public void Info(string message) { }
            public void Warn(string message) { }
            public void Error(string message, Exception exception) { }
        }
    }

    /// <summary>A plugin that also asks the host for panel components.</summary>
    internal sealed class FakePanelPlugin : BatteryPluginBase, IPanelComponentPlugin
    {
        private readonly string _id;

        internal FakePanelPlugin(string id, int priority = 100)
        {
            _id = id;
            Priority = priority;
        }

        public override string Id
        {
            get { return _id; }
        }

        public override int Priority { get; }

        /// <summary>The panel the host handed over in AttachPanel.</summary>
        internal IPanelHost Panel { get; private set; }

        internal Action<IPanelHost> OnAttach { get; set; }

        internal Func<CancellationToken, Task<PluginReadResult>> Handler { get; set; }

        public void AttachPanel(IPanelHost panel, IPluginContext context)
        {
            Panel = panel;
            var attach = OnAttach;
            if (attach != null) attach(panel);
        }

        public override Task<PluginReadResult> ReadAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            var handler = Handler;
            if (handler == null) return Task.FromResult(PluginReadResult.Empty());
            return handler(cancellationToken);
        }

        internal LoadedPlugin Loaded()
        {
            return new LoadedPlugin
            {
                Plugin = this,
                Context = new FakeContext(TestEnv.DataRoot),
                AssemblyPath = "fake://" + _id
            };
        }
    }

    /// <summary>Records what the host reads from and writes to one component.</summary>
    internal sealed class FakeChannel : IPanelComponentChannel
    {
        private readonly object _sync = new object();
        private readonly List<string> _writes = new List<string>();
        private int _reads;

        /// <summary>Returned by every read (null = "keep the previous state").</summary>
        internal PanelComponentState State { get; set; }

        internal Func<PanelComponentState> ReadHandler { get; set; }

        internal Func<string, PanelCommandResult> WriteHandler { get; set; }

        internal int Reads
        {
            get { return Volatile.Read(ref _reads); }
        }

        internal List<string> Writes
        {
            get
            {
                lock (_sync) return new List<string>(_writes);
            }
        }

        public Task<PanelComponentState> ReadAsync(PanelComponentRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            var handler = ReadHandler;
            return Task.FromResult(handler != null ? handler() : State);
        }

        public Task<PanelCommandResult> WriteAsync(PanelComponentRequest request, string data,
            CancellationToken cancellationToken)
        {
            lock (_sync) _writes.Add(data);
            var handler = WriteHandler;
            return Task.FromResult(handler != null ? handler(data) : PanelCommandResult.Ok());
        }
    }

    internal static class Devices
    {
        internal static PeripheralDevice Device(string id, string name, DeviceKind kind, int? percent,
            bool charging = false, string address = null, bool? connected = null)
        {
            return new PeripheralDevice
            {
                Id = id,
                Name = name,
                Kind = kind,
                BatteryPercent = percent,
                IsCharging = charging,
                Address = address,
                IsConnected = connected
            };
        }

        internal static PluginReadResult Observed(params PeripheralDevice[] devices)
        {
            return PluginReadResult.Observed(devices);
        }

        internal static PluginReadResult Absent()
        {
            return PluginReadResult.Absent();
        }

        internal static PluginReadResult Empty()
        {
            return PluginReadResult.Empty();
        }
    }

    internal static class BatteryServiceFactory
    {
        internal static BatteryService Create(params LoadedPlugin[] plugins)
        {
            return new BatteryService(plugins);
        }

        internal static IReadOnlyList<PeripheralDevice> Scan(BatteryService service, bool manual = false)
        {
            var task = service.RefreshAsync(true, manual);
            task.GetAwaiter().GetResult();
            return service.Devices;
        }
    }
}
