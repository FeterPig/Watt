using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Watt.Models;
using Watt.Plugins;

namespace Watt.UI
{
    public partial class PanelView : UserControl
    {
        private readonly ObservableCollection<DeviceRow> _rows = new ObservableCollection<DeviceRow>();
        private readonly ObservableCollection<ComponentRow> _extraRows = new ObservableCollection<ComponentRow>();
        private readonly Dictionary<string, ComponentRow> _componentRows =
            new Dictionary<string, ComponentRow>(StringComparer.OrdinalIgnoreCase);
        private readonly List<ComponentRow> _componentOrder = new List<ComponentRow>();
        private readonly DispatcherTimer _feedbackTimer;
        private Theme _theme = Theme.Light;
        private bool _editMode;
        private IReadOnlyList<PeripheralDevice> _lastDevices = new PeripheralDevice[0];
        private bool _lastScanning;

        public PanelView()
        {
            InitializeComponent();
            DeviceList.ItemsSource = _rows;
            ExtraList.ItemsSource = _extraRows;
            var workAreaHeight = SystemParameters.WorkArea.Height;
            SetMaxContentHeight(workAreaHeight > 300 ? workAreaHeight - 160 : double.PositiveInfinity);
            _feedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
            _feedbackTimer.Tick += delegate
            {
                _feedbackTimer.Stop();
                RefreshFeedback.Visibility = Visibility.Collapsed;
            };
            ApplyTheme(Theme.Light);
        }

        /// <summary>
        /// Bounds the scrollable device list so a machine with many peripherals still shows a
        /// panel that fits on screen (the tray corner must not grow past the work area).
        /// </summary>
        public void SetMaxContentHeight(double maxHeight)
        {
            DeviceScroll.MaxHeight = Math.Max(120, maxHeight);
        }

        /// <summary>Raised when the user clicks the circular refresh button.</summary>
        public event EventHandler RefreshRequested;

        /// <summary>Raised when a device gets a new display name.</summary>
        public event EventHandler<DeviceActionEventArgs> DeviceRenameRequested;

        /// <summary>Raised when the user removes a device from the panel.</summary>
        public event EventHandler<DeviceActionEventArgs> DeviceDeleteRequested;

        /// <summary>Raised when edit mode turns on or off.</summary>
        public event EventHandler EditModeChanged;

        /// <summary>Raised when the user operates a plugin component (toggle, select, slider,
        /// button). The app forwards the data to the plugin that registered the component.</summary>
        public event EventHandler<ComponentCommandEventArgs> ComponentCommandRequested;

        /// <summary>Outer window width in DIPs (card width + shadow breathing room).</summary>
        public const double PanelWidth = 288;
        public const double ShadowMargin = 22;

        public static readonly DependencyProperty SkeletonBrushProperty =
            DependencyProperty.Register("SkeletonBrush", typeof(Brush), typeof(PanelView),
                new PropertyMetadata(Theme.Light.Skeleton));

        public Brush SkeletonBrush
        {
            get { return (Brush)GetValue(SkeletonBrushProperty); }
            set { SetValue(SkeletonBrushProperty, value); }
        }

        public Theme CurrentTheme { get { return _theme; } }

        public bool IsEditing { get { return _editMode; } }

        public void ApplyTheme(Theme theme)
        {
            if (theme == null) throw new ArgumentNullException("theme");
            _theme = theme;
            Card.Background = theme.Surface;
            Card.BorderBrush = theme.Border;
            EmptyText.Foreground = theme.TextSecondary;
            RefreshFeedback.Foreground = theme.TextSecondary;
            RefreshButton.Foreground = theme.TextSecondary;
            EditButton.Foreground = _editMode ? theme.TextPrimary : theme.TextSecondary;
            Resources["RefreshHoverBrush"] = theme.Skeleton;
            Resources["RefreshPressedBrush"] = theme.IsDark
                ? new SolidColorBrush(Color.FromRgb(48, 48, 54))
                : new SolidColorBrush(Color.FromRgb(242, 242, 245));

            // Plugin components stay monochrome like the rest of the panel: the "on" colour is
            // the primary text colour, so no accent hue has to be chosen per theme.
            Resources["ComponentLabelBrush"] = theme.TextSecondary;
            Resources["ComponentTextBrush"] = theme.TextPrimary;
            Resources["ComponentTrackBrush"] = theme.Border;
            Resources["ComponentAccentBrush"] = theme.TextPrimary;
            Resources["ComponentKnobBrush"] = theme.Surface;
            Resources["ComponentOffKnobBrush"] = theme.TextSecondary;
            SkeletonBrush = theme.Skeleton;
            foreach (var row in _rows)
            {
                row.GlyphBrush = theme.Glyph;
                row.NameBrush = theme.TextPrimary;
                row.PercentBrush = row.IsLow ? theme.Low : theme.TextSecondary;
            }
            RebuildRows();
        }

        public void SetDevices(IReadOnlyList<PeripheralDevice> devices, bool scanning)
        {
            var previous = _lastDevices;
            _lastDevices = devices ?? new PeripheralDevice[0];
            _lastScanning = scanning;

            // While editing, keep the text boxes stable. The app refreshes this snapshot when
            // edit mode ends, so a background scan cannot interrupt a rename.
            if (_editMode) return;

            // BatteryService raises Changed at scan start and scan end, and the preference layer
            // returns a fresh list each time. Rebuild only when a displayed value actually
            // changed; otherwise an unchanged background scan would tear down every row (and
            // lose focus/scroll position) twice per minute.
            if (ReferenceEquals(previous, _lastDevices) || MatchesRows(_lastDevices))
            {
                UpdateEmptyState();
                return;
            }

            RenderDevices();
        }

        private bool MatchesRows(IReadOnlyList<PeripheralDevice> devices)
        {
            var visible = 0;
            if (devices != null)
            {
                foreach (var device in devices)
                {
                    if (device != null && device.BatteryPercent.HasValue) visible++;
                }
            }

            if (visible != _rows.Count) return false;

            var index = 0;
            if (devices != null)
            {
                foreach (var device in devices)
                {
                    if (device == null || !device.BatteryPercent.HasValue) continue;
                    var current = _rows[index++].Device;
                    if (!string.Equals(current.Id, device.Id, StringComparison.Ordinal)) return false;
                    if (!string.Equals(current.Name ?? string.Empty, device.Name ?? string.Empty,
                            StringComparison.Ordinal)) return false;
                    if (current.Kind != device.Kind) return false;
                    if (current.BatteryPercent != device.BatteryPercent) return false;
                    if (current.IsCharging != device.IsCharging) return false;
                }
            }

            return true;
        }

        /// <summary>Disables the refresh button and shows transient "refreshing" feedback.</summary>
        public void SetRefreshing(bool refreshing)
        {
            RefreshButton.IsEnabled = !refreshing;
            if (refreshing) ShowFeedback("刷新中…", false);
        }

        /// <summary>Re-enables the button and shows a short result message.</summary>
        public void ShowRefreshResult(bool success)
        {
            RefreshButton.IsEnabled = true;
            ShowFeedback(success ? "已刷新" : "刷新失败", true);
        }

        /// <summary>Shows a short transient message in the header (e.g. a failed plugin command).</summary>
        public void ShowNotice(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            ShowFeedback(text.Trim(), true);
        }

        // ---------------------------------------------------------------- plugin components

        /// <summary>
        /// Shows the components plugins registered. A component with a DeviceId is drawn under
        /// that device's row (and only while the row is shown); the others go below the list.
        /// Existing rows are updated in place, so a refresh never interrupts a drag or a menu.
        /// </summary>
        internal void SetComponents(IReadOnlyList<PanelComponentSnapshot> components)
        {
            var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _componentOrder.Clear();

            if (components != null)
            {
                foreach (var snapshot in components)
                {
                    if (snapshot == null || string.IsNullOrEmpty(snapshot.Key) || !snapshot.Visible) continue;
                    if (!alive.Add(snapshot.Key)) continue;

                    ComponentRow row;
                    if (!_componentRows.TryGetValue(snapshot.Key, out row))
                    {
                        row = new ComponentRow(snapshot.Key, RaiseComponentCommand);
                        _componentRows[snapshot.Key] = row;
                    }

                    row.Apply(snapshot);
                    _componentOrder.Add(row);
                }
            }

            if (_componentRows.Count != alive.Count)
            {
                var dead = new List<string>();
                foreach (var key in _componentRows.Keys)
                {
                    if (!alive.Contains(key)) dead.Add(key);
                }
                foreach (var key in dead)
                {
                    _componentRows[key].Dispose();
                    _componentRows.Remove(key);
                }
            }

            DistributeComponents();
            UpdateEmptyState();
        }

        /// <summary>Hands every component row to the device row it belongs to. Called after the
        /// component set changed and after the device rows were rebuilt.</summary>
        private void DistributeComponents()
        {
            foreach (var deviceRow in _rows)
            {
                var wanted = new List<ComponentRow>();
                foreach (var component in _componentOrder)
                {
                    if (component.DeviceId != null &&
                        string.Equals(component.DeviceId, deviceRow.Device.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        wanted.Add(component);
                    }
                }
                deviceRow.SetComponents(wanted);
            }

            var extras = new List<ComponentRow>();
            foreach (var component in _componentOrder)
            {
                if (component.DeviceId == null) extras.Add(component);
            }
            DeviceRow.SyncRows(_extraRows, extras);

            ExtraHost.Visibility = _extraRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ExtraSeparator.Visibility = _rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RaiseComponentCommand(ComponentRow row, string data)
        {
            var handler = ComponentCommandRequested;
            if (handler != null) handler(this, new ComponentCommandEventArgs(row.Key, data));
        }

        private void ComponentButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var row = button == null ? null : button.Tag as ComponentRow;
            if (row != null) row.Press();
        }

        private void ComponentSelect_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var row = button == null ? null : button.Tag as ComponentRow;
            if (row == null || row.Options.Count == 0) return;

            var menu = BuildOptionMenu(row);
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.VerticalOffset = 4;
            menu.IsOpen = true;
        }

        /// <summary>Builds the option list of a select component. The menu lives in its own
        /// popup, outside this control's resources, so the theme brushes are set directly.</summary>
        internal ContextMenu BuildOptionMenu(ComponentRow row)
        {
            var menu = new ContextMenu
            {
                Style = (Style)Resources["ComponentMenuStyle"],
                Background = _theme.Surface,
                BorderBrush = _theme.Border,
                Foreground = _theme.TextPrimary,
                FontFamily = FontFamily
            };

            var itemStyle = (Style)Resources["ComponentMenuItemStyle"];
            foreach (var option in row.Options)
            {
                if (option == null) continue;
                var value = option.Value;
                var item = new MenuItem
                {
                    Style = itemStyle,
                    Header = string.IsNullOrEmpty(option.Label) ? (value ?? string.Empty) : option.Label,
                    IsChecked = string.Equals(value, row.Value, StringComparison.Ordinal),
                    Foreground = _theme.TextPrimary,
                    BorderBrush = _theme.Skeleton
                };
                item.Click += delegate { row.Choose(value); };
                menu.Items.Add(item);
            }

            return menu;
        }

        private void RenderDevices()
        {
            // A background scan refreshes the same rows every 60 seconds. Keep the user's scroll
            // position when the rebuilt list is still tall enough instead of jumping to the top.
            var scrollOffset = DeviceScroll == null ? 0 : DeviceScroll.VerticalOffset;

            _rows.Clear();

            foreach (var device in _lastDevices)
            {
                if (device == null || device.BatteryPercent == null) continue;
                var row = new DeviceRow(device)
                {
                    Glyph = Glyphs.ForKind(device.Kind),
                    Name = device.Name,
                    PercentText = device.BatteryPercent.Value + "%",
                    IsLow = device.BatteryPercent.Value <= 15,
                    GlyphBrush = _theme.Glyph,
                    NameBrush = _theme.TextPrimary,
                    PercentBrush = device.BatteryPercent.Value <= 15 ? _theme.Low : _theme.TextSecondary,
                    ChargingVisibility = device.IsCharging ? Visibility.Visible : Visibility.Collapsed
                };
                _rows.Add(row);
            }

            if (scrollOffset > 0 && DeviceScroll != null)
            {
                DeviceScroll.ScrollToVerticalOffset(scrollOffset);
                if (!Dispatcher.HasShutdownStarted)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
                    {
                        DeviceScroll.ScrollToVerticalOffset(scrollOffset);
                    }));
                }
            }

            // The rows are new objects: give them their plugin components back.
            DistributeComponents();
            UpdateEmptyState();
        }

        private void UpdateEmptyState()
        {
            var hasDevices = _rows.Count > 0;
            var showLoading = _lastScanning && !hasDevices;
            var showEmpty = !_lastScanning && !hasDevices;

            DeviceList.Visibility = hasDevices ? Visibility.Visible : Visibility.Collapsed;
            LoadingHost.Visibility = showLoading ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ShowFeedback(string text, bool autoHide)
        {
            _feedbackTimer.Stop();
            RefreshFeedback.Text = text;
            RefreshFeedback.Visibility = Visibility.Visible;
            if (autoHide) _feedbackTimer.Start();
        }

        private void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            var handler = RefreshRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private void EditButton_Click(object sender, RoutedEventArgs e)
        {
            if (_editMode)
            {
                EndEditing();
            }
            else
            {
                BeginEditing();
            }
        }

        private void BeginEditing()
        {
            if (_rows.Count == 0) return;
            _editMode = true;
            EditButton.Foreground = _theme.TextPrimary;
            foreach (var row in _rows) row.BeginEdit();
            RaiseEditModeChanged();
        }

        private void EndEditing()
        {
            if (!_editMode) return;
            foreach (var row in _rows)
            {
                CommitRow(row);
                row.EndEdit();
            }
            _editMode = false;
            EditButton.Foreground = _theme.TextSecondary;

            // The app refreshes the snapshot when edit mode ends, but a standalone preview (for
            // example --panel) has no such listener: render the snapshot we buffered while
            // editing so rows that changed in the background are not left stale.
            RenderDevices();
            RaiseEditModeChanged();
        }

        private void RaiseEditModeChanged()
        {
            var handler = EditModeChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private void CommitRow(DeviceRow row)
        {
            if (row == null) return;
            var name = (row.EditableName ?? string.Empty).Trim();
            if (name.Length == 0 || string.Equals(name, row.Name, StringComparison.Ordinal))
            {
                row.EditableName = row.Name;
                return;
            }

            row.Name = name;
            row.EditableName = name;
            row.Device.Name = name;
            var handler = DeviceRenameRequested;
            if (handler != null)
            {
                handler(this, new DeviceActionEventArgs(row.Device.Id, name));
            }
        }

        private void NameBox_KeyDown(object sender, KeyEventArgs e)
        {
            var box = sender as TextBox;
            var row = box == null ? null : box.DataContext as DeviceRow;
            if (row == null) return;

            if (e.Key == Key.Enter)
            {
                CommitRow(row);
                e.Handled = true;
                Keyboard.ClearFocus();
            }
            else if (e.Key == Key.Escape)
            {
                row.EditableName = row.Name;
                e.Handled = true;
            }
        }

        private void NameBox_LostFocus(object sender, RoutedEventArgs e)
        {
            var box = sender as TextBox;
            var row = box == null ? null : box.DataContext as DeviceRow;
            if (row == null) return;
            CommitRow(row);
        }

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var row = button == null ? null : button.Tag as DeviceRow;
            if (row == null) return;

            if (_editMode) EndEditing();
            var handler = DeviceDeleteRequested;
            if (handler != null) handler(this, new DeviceActionEventArgs(row.Device.Id, row.Name));
        }

        private void RebuildRows()
        {
            // Rebuild so theme brushes flow into every row without per-row change notification.
            var snapshot = new List<DeviceRow>(_rows);
            _rows.Clear();
            foreach (var row in snapshot)
            {
                row.GlyphBrush = _theme.Glyph;
                row.NameBrush = _theme.TextPrimary;
                row.PercentBrush = row.IsLow ? _theme.Low : _theme.TextSecondary;
                _rows.Add(row);
            }
        }
    }

    public sealed class DeviceActionEventArgs : EventArgs
    {
        public DeviceActionEventArgs(string deviceId, string name)
        {
            DeviceId = deviceId;
            Name = name;
        }

        public string DeviceId { get; private set; }
        public string Name { get; private set; }
    }

    public sealed class ComponentCommandEventArgs : EventArgs
    {
        public ComponentCommandEventArgs(string key, string data)
        {
            Key = key;
            Data = data;
        }

        /// <summary>Host key of the component ("pluginId/componentId").</summary>
        public string Key { get; private set; }

        /// <summary>The value the user set; its meaning depends on the component kind.</summary>
        public string Data { get; private set; }
    }

    /// <summary>
    /// View model of one plugin component. It is updated in place from host snapshots and
    /// turns user input into a command: a toggle, a select and a button send at once, a slider
    /// sends once the user stopped moving it.
    /// </summary>
    public sealed class ComponentRow : INotifyPropertyChanged
    {
        private const int SliderCommitDelayMs = 350;
        private static readonly Thickness DeviceMargin = new Thickness(52, 0, 14, 0);
        private static readonly Thickness ExtraMargin = new Thickness(18, 0, 14, 0);
        private static readonly IReadOnlyList<PanelOption> NoOptions = new PanelOption[0];

        private readonly Action<ComponentRow, string> _send;
        private DispatcherTimer _commitTimer;
        private bool _applying;
        private bool _sliderDirty;
        private PanelComponentKind _kind;
        private IReadOnlyList<PanelOption> _options = NoOptions;
        private string _deviceId;
        private string _label = string.Empty;
        private string _value;
        private string _text;
        private bool _isOn;
        private double _sliderValue;
        private int _minimum;
        private int _maximum = 100;
        private int _step = 1;
        private bool _enabled = true;
        private bool _busy;

        internal ComponentRow(string key, Action<ComponentRow, string> send)
        {
            Key = key;
            _send = send;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public string Key { get; private set; }
        public string DeviceId { get { return _deviceId; } }
        public string Label { get { return _label; } }
        public PanelComponentKind Kind { get { return _kind; } }
        public string Value { get { return _value; } }
        public IReadOnlyList<PanelOption> Options { get { return _options; } }
        public double Minimum { get { return _minimum; } }
        public double Maximum { get { return _maximum; } }
        public double Step { get { return _step; } }

        public bool IsEnabled
        {
            // A button stays disabled while its command runs so it cannot be fired twice.
            get { return _enabled && !(_kind == PanelComponentKind.Button && _busy); }
        }

        public Thickness RowMargin
        {
            get { return _deviceId == null ? ExtraMargin : DeviceMargin; }
        }

        public Visibility TextVisibility { get { return For(PanelComponentKind.Text); } }
        public Visibility ToggleVisibility { get { return For(PanelComponentKind.Toggle); } }
        public Visibility SelectVisibility { get { return For(PanelComponentKind.Select); } }
        public Visibility SliderVisibility { get { return For(PanelComponentKind.Slider); } }
        public Visibility ButtonVisibility { get { return For(PanelComponentKind.Button); } }

        /// <summary>The text next to (or on) the control, depending on the kind.</summary>
        public string DisplayText
        {
            get
            {
                switch (_kind)
                {
                    case PanelComponentKind.Toggle:
                        return string.Empty;

                    case PanelComponentKind.Select:
                        if (!string.IsNullOrEmpty(_text)) return _text;
                        foreach (var option in _options)
                        {
                            if (option == null || !string.Equals(option.Value, _value, StringComparison.Ordinal))
                                continue;
                            return string.IsNullOrEmpty(option.Label) ? (option.Value ?? string.Empty) : option.Label;
                        }
                        return _value ?? string.Empty;

                    case PanelComponentKind.Slider:
                        if (!_sliderDirty && !string.IsNullOrEmpty(_text)) return _text;
                        return ((int)_sliderValue).ToString(CultureInfo.InvariantCulture);

                    case PanelComponentKind.Button:
                        return string.IsNullOrEmpty(_text) ? "执行" : _text;

                    default:
                        return !string.IsNullOrEmpty(_text) ? _text : (_value ?? string.Empty);
                }
            }
        }

        /// <summary>Two-way bound to the switch. A change made by the user is sent at once.</summary>
        public bool IsOn
        {
            get { return _isOn; }
            set
            {
                if (_isOn == value) return;
                _isOn = value;
                OnPropertyChanged("IsOn");
                if (_applying) return;

                _value = PanelData.FromBoolean(value);
                Send(_value);
            }
        }

        /// <summary>Two-way bound to the slider. The value is snapped to the component's step
        /// and sent once the user has stopped moving the thumb for a moment.</summary>
        public double SliderValue
        {
            get { return _sliderValue; }
            set
            {
                var snapped = Snap(value);
                if (snapped == _sliderValue) return;
                _sliderValue = snapped;
                OnPropertyChanged("SliderValue");
                if (_applying) return;

                _sliderDirty = true;
                OnPropertyChanged("DisplayText");
                if (_commitTimer == null)
                {
                    _commitTimer = new DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(SliderCommitDelayMs)
                    };
                    _commitTimer.Tick += delegate { CommitPending(); };
                }
                _commitTimer.Stop();
                _commitTimer.Start();
            }
        }

        /// <summary>Takes over a host snapshot without sending anything back to the plugin.</summary>
        internal void Apply(PanelComponentSnapshot snapshot)
        {
            if (snapshot == null) return;

            _applying = true;
            try
            {
                _kind = snapshot.Kind;
                _label = snapshot.Label ?? string.Empty;
                _deviceId = string.IsNullOrWhiteSpace(snapshot.DeviceId) ? null : snapshot.DeviceId;
                _options = snapshot.Options ?? NoOptions;
                _minimum = snapshot.Minimum;
                _maximum = snapshot.Maximum > snapshot.Minimum ? snapshot.Maximum : snapshot.Minimum + 1;
                _step = snapshot.Step > 0 ? snapshot.Step : 1;
                _enabled = snapshot.Enabled;
                _busy = snapshot.Busy;

                // A slider the user is still moving keeps its own value: a refresh that lands
                // mid-drag must not pull the thumb back to what the device reported.
                if (!_sliderDirty)
                {
                    _value = snapshot.Value;
                    _text = snapshot.Text;
                    _isOn = _kind == PanelComponentKind.Toggle && PanelData.ToBoolean(_value);
                    _sliderValue = _kind == PanelComponentKind.Slider
                        ? Snap(PanelData.ToInt32(_value, _minimum))
                        : 0;
                }

                // Empty name = every property; the bindings re-read while _applying is set.
                OnPropertyChanged(string.Empty);
            }
            finally
            {
                _applying = false;
            }
        }

        /// <summary>The user picked an option of a select component.</summary>
        internal void Choose(string value)
        {
            _value = value;
            _text = null;
            OnPropertyChanged("Value");
            OnPropertyChanged("DisplayText");
            Send(value);
        }

        /// <summary>The user clicked a button component: its current value goes back to the plugin.</summary>
        internal void Press()
        {
            Send(_value);
        }

        /// <summary>Sends a slider value that is still waiting for the debounce timer.</summary>
        internal void CommitPending()
        {
            if (_commitTimer != null) _commitTimer.Stop();
            if (!_sliderDirty) return;

            _sliderDirty = false;
            _value = PanelData.FromInt32((int)_sliderValue);
            _text = null;
            Send(_value);
        }

        internal void Dispose()
        {
            if (_commitTimer != null) _commitTimer.Stop();
            _sliderDirty = false;
        }

        private double Snap(double raw)
        {
            if (double.IsNaN(raw) || raw < _minimum) raw = _minimum;
            if (raw > _maximum) raw = _maximum;

            var steps = Math.Round((raw - _minimum) / _step, MidpointRounding.AwayFromZero);
            var snapped = _minimum + steps * _step;
            return snapped > _maximum ? _maximum : snapped;
        }

        private Visibility For(PanelComponentKind kind)
        {
            return _kind == kind ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Send(string data)
        {
            if (_send != null) _send(this, data);
        }

        private void OnPropertyChanged(string propertyName)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    public sealed class DeviceRow : INotifyPropertyChanged
    {
        private readonly ObservableCollection<ComponentRow> _components = new ObservableCollection<ComponentRow>();
        private string _name;
        private string _editableName;
        private bool _isEditing;

        public DeviceRow(PeripheralDevice device)
        {
            if (device == null) throw new ArgumentNullException("device");
            Device = device;
            _name = device.Name;
            _editableName = device.Name;
            Glyph = Glyphs.ForKind(device.Kind);
            PercentText = device.BatteryPercent.HasValue ? device.BatteryPercent.Value + "%" : "--";
            IsLow = device.BatteryPercent.HasValue && device.BatteryPercent.Value <= 15;
            GlyphBrush = Theme.Light.Glyph;
            NameBrush = Theme.Light.TextPrimary;
            PercentBrush = Theme.Light.TextSecondary;
            ChargingVisibility = device.IsCharging ? Visibility.Visible : Visibility.Collapsed;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public PeripheralDevice Device { get; private set; }
        public string Glyph { get; set; }

        public string Name
        {
            get { return _name; }
            set
            {
                if (string.Equals(_name, value, StringComparison.Ordinal)) return;
                _name = value;
                OnPropertyChanged("Name");
            }
        }

        public string EditableName
        {
            get { return _editableName; }
            set
            {
                if (string.Equals(_editableName, value, StringComparison.Ordinal)) return;
                _editableName = value;
                OnPropertyChanged("EditableName");
            }
        }

        public bool IsEditing
        {
            get { return _isEditing; }
            private set
            {
                if (_isEditing == value) return;
                _isEditing = value;
                OnPropertyChanged("IsEditing");
                OnPropertyChanged("NameVisibility");
                OnPropertyChanged("EditVisibility");
            }
        }

        public Visibility NameVisibility
        {
            get { return _isEditing ? Visibility.Collapsed : Visibility.Visible; }
        }

        public Visibility EditVisibility
        {
            get { return _isEditing ? Visibility.Visible : Visibility.Collapsed; }
        }

        public string PercentText { get; set; }
        public bool IsLow { get; set; }
        public bool IsCharging { get { return ChargingVisibility == Visibility.Visible; } }
        public Brush GlyphBrush { get; set; }
        public Brush NameBrush { get; set; }
        public Brush PercentBrush { get; set; }
        public Visibility ChargingVisibility { get; set; }

        /// <summary>Plugin components drawn under this device row.</summary>
        public ObservableCollection<ComponentRow> Components
        {
            get { return _components; }
        }

        public Visibility ComponentsVisibility
        {
            get { return _components.Count > 0 ? Visibility.Visible : Visibility.Collapsed; }
        }

        internal void SetComponents(List<ComponentRow> wanted)
        {
            if (SyncRows(_components, wanted)) OnPropertyChanged("ComponentsVisibility");
        }

        /// <summary>Makes <paramref name="target"/> equal to <paramref name="wanted"/>; leaves it
        /// untouched (no container churn) when it already is. Returns true when it changed.</summary>
        internal static bool SyncRows(ObservableCollection<ComponentRow> target, List<ComponentRow> wanted)
        {
            var same = target.Count == wanted.Count;
            for (var i = 0; same && i < wanted.Count; i++)
            {
                same = ReferenceEquals(target[i], wanted[i]);
            }
            if (same) return false;

            target.Clear();
            foreach (var row in wanted) target.Add(row);
            return true;
        }

        public void BeginEdit()
        {
            EditableName = Name;
            IsEditing = true;
        }

        public void EndEdit()
        {
            IsEditing = false;
        }

        private void OnPropertyChanged(string propertyName)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
