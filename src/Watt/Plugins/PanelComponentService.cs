using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Watt.Plugins.Support;

namespace Watt.Plugins
{
    /// <summary>Immutable view of one plugin component, as the panel draws it.</summary>
    internal sealed class PanelComponentSnapshot
    {
        internal string Key;
        internal string PluginId;
        internal string ComponentId;
        internal string DeviceId;
        internal string Label;
        internal PanelComponentKind Kind;
        internal IReadOnlyList<PanelOption> Options;
        internal int Minimum;
        internal int Maximum;
        internal int Step;
        internal string Value;
        internal string Text;
        internal bool Enabled;
        internal bool Visible;
        internal bool Busy;
    }

    /// <summary>
    /// Host side of the plugin panel components:
    ///   - plugins that implement <see cref="IPanelComponentPlugin"/> register components here;
    ///   - <see cref="RefreshAsync"/> pulls every component's state (called by BatteryService at
    ///     the end of each scan, so components update whenever the host updates);
    ///   - <see cref="SendAsync"/> delivers a user command to the plugin and then schedules one
    ///     delayed refresh so the panel shows what the device actually applied.
    /// A plugin that throws, hangs or returns garbage only affects its own components.
    /// </summary>
    internal sealed class PanelComponentService : IDisposable
    {
        internal const int ReadTimeoutMs = 3000;
        internal const int WriteTimeoutMs = 5000;
        internal const int MaxRefreshDelayMs = 30000;

        private sealed class Entry
        {
            internal string Key;
            internal LoadedPlugin Loaded;
            internal PanelComponent Definition;
            internal IPanelComponentChannel Channel;
            internal PanelComponentState State;
            internal int Busy;
            internal long Sequence;
            internal bool Removed;
        }

        private readonly object _sync = new object();
        private readonly IReadOnlyList<LoadedPlugin> _plugins;
        private readonly Action<string> _log;
        private readonly Dictionary<string, Entry> _entries =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SemaphoreSlim> _gates =
            new Dictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly Timer _refreshTimer;

        private long _sequence;
        private DateTime _refreshDueUtc = DateTime.MinValue;
        private bool _refreshPending;
        private bool _attached;
        private bool _disposed;
        private volatile bool _enabled = true;

        internal PanelComponentService(IReadOnlyList<LoadedPlugin> plugins, Action<string> log)
        {
            _plugins = plugins ?? new LoadedPlugin[0];
            _log = log;
            _refreshTimer = new Timer(OnRefreshTimer, null, Timeout.Infinite, Timeout.Infinite);
        }

        /// <summary>Raised (on any thread) when a component was added, removed or changed.</summary>
        internal event EventHandler Changed;

        /// <summary>
        /// What the delayed refresh after a command runs. The app points it at the battery
        /// service so the whole host refreshes; when null only the components are re-read.
        /// </summary>
        internal Func<Task> RefreshHandler { get; set; }

        /// <summary>
        /// False while the panel is in simple mode. The host then talks to no component at
        /// all: nothing is read at the end of a scan, no command is delivered and no delayed
        /// refresh runs, so a scan does exactly what it did before components existed.
        /// Registrations and the last known states are kept, so switching back to detailed
        /// mode shows the components again without restarting. Default: true.
        /// </summary>
        internal bool Enabled
        {
            get { return _enabled; }
            set { _enabled = value; }
        }

        /// <summary>Gives every <see cref="IPanelComponentPlugin"/> its panel. Call once.</summary>
        internal void Attach()
        {
            lock (_sync)
            {
                if (_attached || _disposed) return;
                _attached = true;
            }

            foreach (var loaded in _plugins)
            {
                if (loaded == null || loaded.Plugin == null) continue;
                var source = loaded.Plugin as IPanelComponentPlugin;
                if (source == null) continue;

                try
                {
                    source.AttachPanel(new PluginPanel(this, loaded), loaded.Context);
                }
                catch (Exception ex)
                {
                    SafeLog("plugin " + loaded.Plugin.Id + " AttachPanel threw: " +
                            ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        /// <summary>Current components, ordered by plugin priority, plugin id, Order and
        /// registration order. Components that have no state yet are reported as invisible.</summary>
        internal IReadOnlyList<PanelComponentSnapshot> Components
        {
            get
            {
                List<Entry> entries;
                lock (_sync)
                {
                    entries = new List<Entry>(_entries.Values);
                }

                entries.Sort(CompareEntries);
                var result = new List<PanelComponentSnapshot>(entries.Count);
                lock (_sync)
                {
                    foreach (var entry in entries)
                    {
                        if (entry.Removed) continue;
                        result.Add(ToSnapshot(entry));
                    }
                }
                return result;
            }
        }

        // ------------------------------------------------------------ registration

        private IPanelComponentHandle Register(LoadedPlugin loaded, PanelComponent component,
            IPanelComponentChannel channel)
        {
            if (component == null) throw new ArgumentNullException("component");
            if (string.IsNullOrWhiteSpace(component.Id))
                throw new ArgumentException("PanelComponent.Id is required.", "component");

            var definition = CloneDefinition(component);
            var key = BuildKey(loaded.Plugin.Id, definition.Id);

            lock (_sync)
            {
                if (_disposed) return new Handle(this, key, definition.Id);

                Entry previous;
                PanelComponentState state = null;
                if (_entries.TryGetValue(key, out previous))
                {
                    // Re-registering replaces the definition/channel but keeps what is on screen
                    // until the next read, so a plugin can update its options without a flicker.
                    previous.Removed = true;
                    state = previous.State;
                }

                _entries[key] = new Entry
                {
                    Key = key,
                    Loaded = loaded,
                    Definition = definition,
                    Channel = channel,
                    State = state,
                    Sequence = ++_sequence
                };
            }

            RaiseChanged();
            return new Handle(this, key, definition.Id);
        }

        private void Publish(string key, PanelComponentState state)
        {
            if (state == null) return;
            lock (_sync)
            {
                Entry entry;
                if (_disposed || !_entries.TryGetValue(key, out entry) || entry.Removed) return;
                if (SameState(entry.State, state)) return;
                entry.State = CloneState(state);
            }
            RaiseChanged();
        }

        private void Remove(string key)
        {
            lock (_sync)
            {
                Entry entry;
                if (!_entries.TryGetValue(key, out entry)) return;
                entry.Removed = true;
                _entries.Remove(key);
            }
            RaiseChanged();
        }

        // ------------------------------------------------------------ host -> plugin (read)

        /// <summary>Reads every component's state. Plugins run in parallel; the components of
        /// one plugin are read one after another. Never faults.</summary>
        internal async Task RefreshAsync(CancellationToken cancellationToken)
        {
            Dictionary<string, List<Entry>> byPlugin;
            lock (_sync)
            {
                if (_disposed || !_enabled || _entries.Count == 0) return;
                byPlugin = new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in _entries.Values)
                {
                    List<Entry> list;
                    if (!byPlugin.TryGetValue(entry.Loaded.Plugin.Id, out list))
                    {
                        list = new List<Entry>();
                        byPlugin[entry.Loaded.Plugin.Id] = list;
                    }
                    list.Add(entry);
                }
            }

            var tasks = new List<Task<bool>>(byPlugin.Count);
            foreach (var list in byPlugin.Values)
            {
                list.Sort(CompareEntries);
                tasks.Add(ReadPluginAsync(list, cancellationToken));
            }

            var changed = false;
            try
            {
                foreach (var result in await Task.WhenAll(tasks).ConfigureAwait(false))
                {
                    changed |= result;
                }
            }
            catch
            {
                // ReadPluginAsync swallows plugin failures; this only guards cancellation.
                changed = true;
            }

            if (changed) RaiseChanged();
        }

        private async Task<bool> ReadPluginAsync(List<Entry> entries, CancellationToken cancellationToken)
        {
            var changed = false;
            foreach (var entry in entries)
            {
                if (cancellationToken.IsCancellationRequested) break;
                try
                {
                    changed |= await ReadEntryAsync(entry, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    SafeLog("component " + entry.Key + " read failed: " + ex.GetType().Name + ": " + ex.Message);
                }
            }
            return changed;
        }

        private async Task<bool> ReadEntryAsync(Entry entry, CancellationToken cancellationToken)
        {
            if (entry.Channel == null || entry.Removed) return false;

            var gate = GateFor(entry.Loaded.Plugin.Id);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (entry.Removed) return false;

                var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellation.Token);
                try
                {
                    var request = new PanelComponentRequest(CloneDefinition(entry.Definition), entry.Loaded.Context);
                    var task = entry.Channel.ReadAsync(request, linked.Token);
                    if (task == null) return ApplyRead(entry, null);

                    var completed = await Task.WhenAny(task, Task.Delay(ReadTimeoutMs, linked.Token))
                        .ConfigureAwait(false);
                    if (completed != task)
                    {
                        try { linked.Cancel(); } catch { }
                        ProviderUtil.Observe(task);
                        SafeLog("component " + entry.Key + " read timed out after " + ReadTimeoutMs + " ms");
                        return false;
                    }

                    return ApplyRead(entry, await task.ConfigureAwait(false));
                }
                finally
                {
                    try { linked.Dispose(); } catch { }
                }
            }
            finally
            {
                gate.Release();
            }
        }

        private bool ApplyRead(Entry entry, PanelComponentState state)
        {
            lock (_sync)
            {
                if (_disposed || entry.Removed) return false;

                // A command for this component is queued or running: the value the user just
                // set must not be replaced by a reading taken before the command was applied.
                if (entry.Busy > 0) return false;

                if (state == null)
                {
                    // "Keep what you have". A component that never had a state becomes visible
                    // with defaults, so a write-only component does not stay hidden forever.
                    if (entry.State != null) return false;
                    entry.State = new PanelComponentState();
                    return true;
                }

                if (SameState(entry.State, state)) return false;
                entry.State = CloneState(state);
                return true;
            }
        }

        // ------------------------------------------------------------ user -> plugin (write)

        /// <summary>Sends a user command to the component's plugin on a background thread, then
        /// schedules the delayed automatic refresh. Never faults.</summary>
        internal Task<PanelCommandResult> SendAsync(string key, string data)
        {
            return Task.Run(() => SendCoreAsync(key, data));
        }

        private async Task<PanelCommandResult> SendCoreAsync(string key, string data)
        {
            Entry entry;
            PanelComponentState previous;
            lock (_sync)
            {
                if (_disposed || key == null || !_entries.TryGetValue(key, out entry) || entry.Removed)
                    return PanelCommandResult.Fail("组件已不存在");
                if (!_enabled || entry.Channel == null || entry.Definition.Kind == PanelComponentKind.Text)
                    return PanelCommandResult.Fail(null);

                entry.Busy++;
                previous = entry.State;

                // Show the user's value right away; it is confirmed or rolled back below.
                if (HoldsValue(entry.Definition.Kind))
                {
                    var optimistic = CloneState(previous) ?? new PanelComponentState();
                    optimistic.Value = data;
                    optimistic.Text = null;
                    entry.State = optimistic;
                }
            }
            RaiseChanged();

            PanelCommandResult result;
            try
            {
                result = await WriteEntryAsync(entry, data).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = PanelCommandResult.Fail(null);
            }
            catch (Exception ex)
            {
                SafeLog("component " + key + " command failed: " + ex.GetType().Name + ": " + ex.Message);
                result = PanelCommandResult.Fail(ex.Message);
            }
            if (result == null) result = PanelCommandResult.Ok();

            lock (_sync)
            {
                entry.Busy--;
                if (!entry.Removed)
                {
                    if (result.State != null) entry.State = CloneState(result.State);
                    else if (!result.Success) entry.State = previous;
                }
            }
            RaiseChanged();

            // Refresh after a failure too: the device may have applied part of the command,
            // and only a fresh read tells what it is really set to.
            var delay = result.RefreshDelayMs.HasValue ? result.RefreshDelayMs.Value : entry.Definition.RefreshDelayMs;
            if (delay >= 0) ScheduleRefresh(delay);

            return result;
        }

        private async Task<PanelCommandResult> WriteEntryAsync(Entry entry, string data)
        {
            var gate = GateFor(entry.Loaded.Plugin.Id);
            await gate.WaitAsync(_cancellation.Token).ConfigureAwait(false);
            try
            {
                var linked = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
                try
                {
                    var request = new PanelComponentRequest(CloneDefinition(entry.Definition), entry.Loaded.Context);
                    var task = entry.Channel.WriteAsync(request, data, linked.Token);
                    if (task == null) return PanelCommandResult.Ok();

                    var completed = await Task.WhenAny(task, Task.Delay(WriteTimeoutMs, linked.Token))
                        .ConfigureAwait(false);
                    if (completed != task)
                    {
                        try { linked.Cancel(); } catch { }
                        ProviderUtil.Observe(task);
                        SafeLog("component " + entry.Key + " command timed out after " + WriteTimeoutMs + " ms");
                        return PanelCommandResult.Fail("设备未响应");
                    }

                    return await task.ConfigureAwait(false);
                }
                finally
                {
                    try { linked.Dispose(); } catch { }
                }
            }
            finally
            {
                gate.Release();
            }
        }

        // ------------------------------------------------------------ delayed refresh

        /// <summary>
        /// Arms the one-shot refresh timer. Several commands in a row (a dragged slider, two
        /// toggles) share one refresh: it runs once, after the longest requested delay.
        /// </summary>
        internal void ScheduleRefresh(int delayMs)
        {
            if (delayMs < 0) delayMs = 0;
            if (delayMs > MaxRefreshDelayMs) delayMs = MaxRefreshDelayMs;

            lock (_sync)
            {
                if (_disposed) return;

                var now = DateTime.UtcNow;
                var due = now.AddMilliseconds(delayMs);
                if (_refreshPending && _refreshDueUtc > due) due = _refreshDueUtc;

                _refreshPending = true;
                _refreshDueUtc = due;
                var wait = (int)Math.Max(0, Math.Ceiling((due - now).TotalMilliseconds));
                try
                {
                    _refreshTimer.Change(wait, Timeout.Infinite);
                }
                catch
                {
                    // a disposed timer must not break a command
                }
            }
        }

        private void OnRefreshTimer(object state)
        {
            lock (_sync)
            {
                if (_disposed) return;
                _refreshPending = false;
            }

            // The mode was switched to simple while the timer was armed.
            if (!_enabled) return;

            try
            {
                var handler = RefreshHandler;
                var task = handler != null ? handler() : RefreshAsync(_cancellation.Token);
                if (task != null) ProviderUtil.Observe(task);
            }
            catch (Exception ex)
            {
                SafeLog("component auto refresh failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ------------------------------------------------------------ helpers

        private SemaphoreSlim GateFor(string pluginId)
        {
            lock (_sync)
            {
                SemaphoreSlim gate;
                if (!_gates.TryGetValue(pluginId, out gate))
                {
                    gate = new SemaphoreSlim(1, 1);
                    _gates[pluginId] = gate;
                }
                return gate;
            }
        }

        private static bool HoldsValue(PanelComponentKind kind)
        {
            return kind == PanelComponentKind.Toggle ||
                   kind == PanelComponentKind.Select ||
                   kind == PanelComponentKind.Slider;
        }

        internal static string BuildKey(string pluginId, string componentId)
        {
            return (pluginId ?? string.Empty) + "/" + (componentId ?? string.Empty);
        }

        private static int CompareEntries(Entry left, Entry right)
        {
            var byPriority = left.Loaded.Plugin.Priority.CompareTo(right.Loaded.Plugin.Priority);
            if (byPriority != 0) return byPriority;

            var byPlugin = string.Compare(left.Loaded.Plugin.Id, right.Loaded.Plugin.Id,
                StringComparison.OrdinalIgnoreCase);
            if (byPlugin != 0) return byPlugin;

            var byOrder = left.Definition.Order.CompareTo(right.Definition.Order);
            if (byOrder != 0) return byOrder;

            return left.Sequence.CompareTo(right.Sequence);
        }

        private static PanelComponentSnapshot ToSnapshot(Entry entry)
        {
            var definition = entry.Definition;
            var state = entry.State;
            return new PanelComponentSnapshot
            {
                Key = entry.Key,
                PluginId = entry.Loaded.Plugin.Id,
                ComponentId = definition.Id,
                DeviceId = string.IsNullOrWhiteSpace(definition.DeviceId) ? null : definition.DeviceId,
                Label = definition.Label ?? string.Empty,
                Kind = definition.Kind,
                Options = (IReadOnlyList<PanelOption>)definition.Options,
                Minimum = definition.Minimum,
                Maximum = definition.Maximum,
                Step = definition.Step,
                Value = state == null ? null : state.Value,
                Text = state == null ? null : state.Text,
                Enabled = state != null && state.Enabled,
                // No state yet = the first read has not answered; do not flash an empty control.
                Visible = state != null && state.Visible,
                Busy = entry.Busy > 0
            };
        }

        private static PanelComponent CloneDefinition(PanelComponent source)
        {
            var options = new List<PanelOption>();
            if (source.Options != null)
            {
                foreach (var option in source.Options)
                {
                    if (option == null) continue;
                    options.Add(new PanelOption(option.Value, option.Label));
                }
            }

            var kind = Enum.IsDefined(typeof(PanelComponentKind), source.Kind)
                ? source.Kind
                : PanelComponentKind.Text;
            var minimum = source.Minimum;
            var maximum = source.Maximum > minimum ? source.Maximum : minimum + 1;

            return new PanelComponent
            {
                Id = source.Id.Trim(),
                DeviceId = source.DeviceId,
                Label = source.Label,
                Kind = kind,
                Options = options,
                Minimum = minimum,
                Maximum = maximum,
                Step = source.Step > 0 ? source.Step : 1,
                Order = source.Order,
                RefreshDelayMs = source.RefreshDelayMs
            };
        }

        private static PanelComponentState CloneState(PanelComponentState source)
        {
            if (source == null) return null;
            return new PanelComponentState
            {
                Value = source.Value,
                Text = source.Text,
                Enabled = source.Enabled,
                Visible = source.Visible
            };
        }

        private static bool SameState(PanelComponentState left, PanelComponentState right)
        {
            if (left == null || right == null) return left == right;
            return string.Equals(left.Value, right.Value, StringComparison.Ordinal) &&
                   string.Equals(left.Text, right.Text, StringComparison.Ordinal) &&
                   left.Enabled == right.Enabled &&
                   left.Visible == right.Visible;
        }

        private void RaiseChanged()
        {
            var handler = Changed;
            if (handler == null) return;
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch
            {
                // A closed window must not break a plugin's Publish or a running command.
            }
        }

        private void SafeLog(string message)
        {
            var log = _log;
            if (log == null) return;
            try
            {
                log(message);
            }
            catch
            {
                // ignore
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _refreshPending = false;
            }

            try { _refreshTimer.Dispose(); } catch { }
            try { _cancellation.Cancel(); } catch { }
        }

        private sealed class PluginPanel : IPanelHost
        {
            private readonly PanelComponentService _service;
            private readonly LoadedPlugin _loaded;

            internal PluginPanel(PanelComponentService service, LoadedPlugin loaded)
            {
                _service = service;
                _loaded = loaded;
            }

            public IPanelComponentHandle Register(PanelComponent component, IPanelComponentChannel channel)
            {
                return _service.Register(_loaded, component, channel);
            }
        }

        private sealed class Handle : IPanelComponentHandle
        {
            private readonly PanelComponentService _service;
            private readonly string _key;

            internal Handle(PanelComponentService service, string key, string componentId)
            {
                _service = service;
                _key = key;
                ComponentId = componentId;
            }

            public string ComponentId { get; private set; }

            public void Publish(PanelComponentState state)
            {
                _service.Publish(_key, state);
            }

            public void RequestRefresh(int delayMs)
            {
                _service.ScheduleRefresh(delayMs);
            }

            public void Remove()
            {
                _service.Remove(_key);
            }
        }
    }
}
