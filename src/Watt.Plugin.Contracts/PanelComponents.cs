using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Watt.Plugins
{
    /// <summary>How the host draws a plugin component in the panel and what its data means.</summary>
    public enum PanelComponentKind
    {
        /// <summary>Read-only line: label on the left, <see cref="PanelComponentState.Text"/>
        /// (or Value) on the right. Never sends data.</summary>
        Text = 0,

        /// <summary>On/off switch. Data is "true" / "false" (see <see cref="PanelData"/>).</summary>
        Toggle = 1,

        /// <summary>Drop-down list. Data is the <see cref="PanelOption.Value"/> of one option.</summary>
        Select = 2,

        /// <summary>Integer slider. Data is the invariant integer text, e.g. "3".</summary>
        Slider = 3,

        /// <summary>Push button. Sends the component's current <see cref="PanelComponentState.Value"/>
        /// (may be null) back to the plugin.</summary>
        Button = 4
    }

    /// <summary>One entry of a <see cref="PanelComponentKind.Select"/> component.</summary>
    public sealed class PanelOption
    {
        public PanelOption()
        {
        }

        public PanelOption(string value, string label)
        {
            Value = value;
            Label = label;
        }

        /// <summary>Data sent to the plugin when the user picks this option.</summary>
        public string Value { get; set; }

        /// <summary>Text shown to the user; falls back to <see cref="Value"/> when empty.</summary>
        public string Label { get; set; }
    }

    /// <summary>
    /// Static description of one component a plugin asks the host to add to the panel. The host
    /// copies it at registration; to change it later, register the same <see cref="Id"/> again.
    /// </summary>
    public sealed class PanelComponent
    {
        /// <summary>Default wait between a command and the automatic refresh that follows it.</summary>
        public const int DefaultRefreshDelayMs = 1000;

        /// <summary>Use as <see cref="RefreshDelayMs"/> to skip the automatic refresh.</summary>
        public const int NoAutoRefresh = -1;

        public PanelComponent()
        {
            Maximum = 100;
            Step = 1;
            RefreshDelayMs = DefaultRefreshDelayMs;
        }

        /// <summary>Stable identifier, unique within the plugin, e.g. "polling-rate".</summary>
        public string Id { get; set; }

        /// <summary>
        /// <see cref="Watt.Models.PeripheralDevice.Id"/> of the device this component belongs
        /// to; it is drawn under that device's row and only while that row is shown. Null or
        /// empty = not tied to a device: drawn in a block below the device list.
        /// </summary>
        public string DeviceId { get; set; }

        /// <summary>Text on the left of the row.</summary>
        public string Label { get; set; }

        public PanelComponentKind Kind { get; set; }

        /// <summary>Choices of a <see cref="PanelComponentKind.Select"/> component.</summary>
        public IList<PanelOption> Options { get; set; }

        /// <summary>Slider range (inclusive) and step. Defaults: 0..100, step 1.</summary>
        public int Minimum { get; set; }

        public int Maximum { get; set; }

        public int Step { get; set; }

        /// <summary>Sort order among the same plugin's components; lower comes first.</summary>
        public int Order { get; set; }

        /// <summary>
        /// Milliseconds the host waits after a command before it refreshes automatically (the
        /// same refresh as the 60-second scan, so the device has time to apply the change).
        /// Clamped to 0..30000; <see cref="NoAutoRefresh"/> disables it.
        /// </summary>
        public int RefreshDelayMs { get; set; }
    }

    /// <summary>Custom data a component hands to the host: what to show right now.</summary>
    public sealed class PanelComponentState
    {
        public PanelComponentState()
        {
            Enabled = true;
            Visible = true;
        }

        public PanelComponentState(string value) : this()
        {
            Value = value;
        }

        public PanelComponentState(string value, string text) : this()
        {
            Value = value;
            Text = text;
        }

        /// <summary>The component's data. Its meaning depends on the kind: "true"/"false" for a
        /// toggle, an option value for a select, an integer for a slider, free text otherwise.</summary>
        public string Value { get; set; }

        /// <summary>Optional display text: the right-hand text of a Text component, the caption
        /// of a Button, or a formatted value next to a Slider (e.g. "1000 Hz").</summary>
        public string Text { get; set; }

        /// <summary>False greys the control out (device asleep, option not applicable).</summary>
        public bool Enabled { get; set; }

        /// <summary>False hides the row without unregistering the component.</summary>
        public bool Visible { get; set; }
    }

    /// <summary>What the host passes with every read/write of a component.</summary>
    public sealed class PanelComponentRequest
    {
        public PanelComponentRequest(PanelComponent component, IPluginContext context)
        {
            Component = component;
            Context = context;
        }

        /// <summary>The host's copy of the registered component.</summary>
        public PanelComponent Component { get; private set; }

        /// <summary>The plugin's own context (data directory, logger).</summary>
        public IPluginContext Context { get; private set; }
    }

    /// <summary>Outcome of a command the user triggered on a component.</summary>
    public sealed class PanelCommandResult
    {
        public bool Success { get; set; }

        /// <summary>Short text shown in the panel header when the command failed.</summary>
        public string Message { get; set; }

        /// <summary>Optional state to show immediately. Null keeps the value the user just set
        /// (success) or restores the previous one (failure).</summary>
        public PanelComponentState State { get; set; }

        /// <summary>Overrides <see cref="PanelComponent.RefreshDelayMs"/> for this command.</summary>
        public int? RefreshDelayMs { get; set; }

        public static PanelCommandResult Ok()
        {
            return new PanelCommandResult { Success = true };
        }

        public static PanelCommandResult Ok(PanelComponentState state)
        {
            return new PanelCommandResult { Success = true, State = state };
        }

        public static PanelCommandResult Fail(string message)
        {
            return new PanelCommandResult { Success = false, Message = message };
        }
    }

    /// <summary>
    /// The two-way data channel of one component. The host calls both methods on background
    /// threads and never calls two methods of the same plugin's components at the same time.
    /// </summary>
    public interface IPanelComponentChannel
    {
        /// <summary>
        /// Host -> plugin: "what should this component show now?". Called after every host
        /// refresh (timer, manual, and the delayed one after a command). Return null to keep
        /// the previous state. Must not throw; budget 3 seconds.
        /// </summary>
        Task<PanelComponentState> ReadAsync(PanelComponentRequest request, CancellationToken cancellationToken);

        /// <summary>
        /// User -> plugin: the user changed the control; <paramref name="data"/> is the new
        /// value (see <see cref="PanelComponentKind"/>). Must not throw; budget 5 seconds.
        /// </summary>
        Task<PanelCommandResult> WriteAsync(PanelComponentRequest request, string data,
            CancellationToken cancellationToken);
    }

    /// <summary>Returned by <see cref="IPanelHost.Register"/>; lets the plugin push data.</summary>
    public interface IPanelComponentHandle
    {
        string ComponentId { get; }

        /// <summary>Plugin -> host: show this state now, without waiting for the next refresh.</summary>
        void Publish(PanelComponentState state);

        /// <summary>Asks the host for a refresh after <paramref name="delayMs"/> milliseconds.</summary>
        void RequestRefresh(int delayMs);

        /// <summary>Removes the component from the panel.</summary>
        void Remove();
    }

    /// <summary>The panel as a plugin sees it. Thread-safe; the plugin may keep the reference
    /// and add or remove components at any time (for example when a dongle appears).</summary>
    public interface IPanelHost
    {
        /// <summary>
        /// Asks the host to add a component. Registering an <see cref="PanelComponent.Id"/>
        /// that this plugin already registered replaces the old component.
        /// <paramref name="channel"/> may be null for a component that is only fed through
        /// <see cref="IPanelComponentHandle.Publish"/>.
        /// </summary>
        IPanelComponentHandle Register(PanelComponent component, IPanelComponentChannel channel);
    }

    /// <summary>
    /// Optional. A plugin class that also implements this interface gets the panel once, right
    /// after it is loaded. Must return quickly and must not touch the device here.
    /// </summary>
    public interface IPanelComponentPlugin
    {
        void AttachPanel(IPanelHost panel, IPluginContext context);
    }

    /// <summary>Builds an <see cref="IPanelComponentChannel"/> from two delegates.</summary>
    public static class PanelChannel
    {
        /// <summary>Either delegate may be null: a null <paramref name="read"/> keeps whatever
        /// was last shown, a null <paramref name="write"/> rejects commands.</summary>
        public static IPanelComponentChannel Create(
            Func<PanelComponentRequest, CancellationToken, Task<PanelComponentState>> read,
            Func<PanelComponentRequest, string, CancellationToken, Task<PanelCommandResult>> write)
        {
            return new DelegateChannel(read, write);
        }

        private sealed class DelegateChannel : IPanelComponentChannel
        {
            private readonly Func<PanelComponentRequest, CancellationToken, Task<PanelComponentState>> _read;
            private readonly Func<PanelComponentRequest, string, CancellationToken, Task<PanelCommandResult>> _write;

            internal DelegateChannel(
                Func<PanelComponentRequest, CancellationToken, Task<PanelComponentState>> read,
                Func<PanelComponentRequest, string, CancellationToken, Task<PanelCommandResult>> write)
            {
                _read = read;
                _write = write;
            }

            public Task<PanelComponentState> ReadAsync(PanelComponentRequest request,
                CancellationToken cancellationToken)
            {
                return _read == null
                    ? Task.FromResult<PanelComponentState>(null)
                    : _read(request, cancellationToken);
            }

            public Task<PanelCommandResult> WriteAsync(PanelComponentRequest request, string data,
                CancellationToken cancellationToken)
            {
                return _write == null
                    ? Task.FromResult(PanelCommandResult.Fail(null))
                    : _write(request, data, cancellationToken);
            }
        }
    }

    /// <summary>Text encoding of the built-in component values.</summary>
    public static class PanelData
    {
        public const string True = "true";
        public const string False = "false";

        public static string FromBoolean(bool value)
        {
            return value ? True : False;
        }

        /// <summary>"true", "1", "on" and "yes" (any case) are true; everything else is false.</summary>
        public static bool ToBoolean(string data)
        {
            if (string.IsNullOrWhiteSpace(data)) return false;
            var text = data.Trim();
            return string.Equals(text, True, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(text, "1", StringComparison.Ordinal) ||
                   string.Equals(text, "on", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase);
        }

        public static string FromInt32(int value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        public static int ToInt32(string data, int fallback)
        {
            int value;
            return int.TryParse(data, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                ? value
                : fallback;
        }
    }
}
