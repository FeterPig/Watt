using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Watt.Battery;
using Watt.Models;
using Watt.Plugins;
using Watt.UI;

namespace Watt.Tests
{
    /// <summary>
    /// Plugin panel components: registration, the data channel in both directions, updating
    /// together with the host scan, the delayed refresh after a command, and the panel rows.
    /// </summary>
    internal static class PanelComponentTests
    {
        internal static void Register(TestRunner runner)
        {
            runner.Run("components/a registered component appears after its first read", RegisterAndRead);
            runner.Run("components/order follows plugin priority, Order and registration", Ordering);
            runner.Run("components/registering the same id again replaces the component", ReRegister);
            runner.Run("components/a failing read keeps the previous state", FailingReadKeepsState);
            runner.Run("components/a component without a reading becomes visible with defaults", NullReadDefaults);
            runner.Run("components/every battery scan refreshes the components", ScanRefreshesComponents);
            runner.Run("components/a command reaches the plugin and is followed by a delayed refresh", CommandThenRefresh);
            runner.Run("components/commands in a row share one delayed refresh", CommandsShareRefresh);
            runner.Run("components/a failed command restores the previous value", FailedCommandRollsBack);
            runner.Run("components/a command result can carry the new state and skip the refresh", CommandResultState);
            runner.Run("components/the handle publishes data and removes the component", PublishAndRemove);
            runner.Run("components/a plugin that throws in AttachPanel does not block the others", AttachFailureIsolated);
            runner.Run("components/data helpers round-trip toggle and slider values", DataHelpers);
            runner.Run("components/the delayed refresh starts a scan after the one in flight", RefreshAfterCurrent);
            runner.Run("components/simple mode reads and writes no component", DisabledInSimpleMode);
            runner.Run("ui/components render under their device and below the list", UiPlacement);
            runner.Run("ui/component input raises commands and snapshots do not", UiCommands);
            runner.Run("ui/select menu lists the options and checks the current one", UiSelectMenu);
        }

        private static PanelComponent Toggle(string id, string deviceId = null, int order = 0,
            int refreshDelayMs = PanelComponent.DefaultRefreshDelayMs)
        {
            return new PanelComponent
            {
                Id = id,
                DeviceId = deviceId,
                Label = id,
                Kind = PanelComponentKind.Toggle,
                Order = order,
                RefreshDelayMs = refreshDelayMs
            };
        }

        private static PanelComponentService Service(params FakePanelPlugin[] plugins)
        {
            var loaded = plugins.Select(plugin => plugin.Loaded()).ToArray();
            var service = new PanelComponentService(loaded, null);
            service.Attach();
            return service;
        }

        private static void Refresh(PanelComponentService service)
        {
            service.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        // ------------------------------------------------------------ service

        private static void RegisterAndRead()
        {
            var channel = new FakeChannel { State = new PanelComponentState(PanelData.True) };
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => panel.Register(Toggle("light", "d1"), channel);

            using (var service = Service(plugin))
            {
                var changes = 0;
                service.Changed += delegate { Interlocked.Increment(ref changes); };

                var before = service.Components;
                Assert.Equal(1, before.Count, "component registered in AttachPanel");
                Assert.Equal("p1/light", before[0].Key, "key is plugin id + component id");
                Assert.Equal("d1", before[0].DeviceId, "device id kept");
                Assert.False(before[0].Visible, "hidden until the plugin reported a state");

                Refresh(service);

                var after = service.Components;
                Assert.Equal(1, channel.Reads, "one read per refresh");
                Assert.True(after[0].Visible, "visible after the first read");
                Assert.True(after[0].Enabled, "enabled by default");
                Assert.Equal(PanelData.True, after[0].Value, "value from the plugin");
                Assert.Equal(1, changes, "one change notification for the refresh");

                Refresh(service);
                Assert.Equal(2, channel.Reads, "read again on the next refresh");
                Assert.Equal(1, changes, "an unchanged state raises no notification");
            }
        }

        private static void Ordering()
        {
            var low = new FakePanelPlugin("zeta", priority: 10);
            low.OnAttach = panel =>
            {
                panel.Register(Toggle("second", order: 20), new FakeChannel());
                panel.Register(Toggle("first", order: 10), new FakeChannel());
                panel.Register(Toggle("third", order: 20), new FakeChannel());
            };
            var high = new FakePanelPlugin("alpha", priority: 60);
            high.OnAttach = panel => panel.Register(Toggle("only"), new FakeChannel());

            using (var service = Service(high, low))
            {
                Assert.Sequence(
                    new[] { "zeta/first", "zeta/second", "zeta/third", "alpha/only" },
                    service.Components.Select(component => component.Key),
                    "priority, then Order, then registration order");
            }
        }

        private static void ReRegister()
        {
            var first = new FakeChannel { State = new PanelComponentState("1") };
            var second = new FakeChannel { State = new PanelComponentState("2") };
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => panel.Register(Toggle("a"), first);

            using (var service = Service(plugin))
            {
                Refresh(service);
                Assert.Equal("1", service.Components[0].Value, "first channel read");

                var replacement = Toggle("a");
                replacement.Label = "Renamed";
                plugin.Panel.Register(replacement, second);

                var components = service.Components;
                Assert.Equal(1, components.Count, "same id is not duplicated");
                Assert.Equal("Renamed", components[0].Label, "definition replaced");
                Assert.Equal("1", components[0].Value, "state kept until the next read");

                Refresh(service);
                Assert.Equal("2", service.Components[0].Value, "new channel is used");
                Assert.Equal(1, first.Reads, "old channel is no longer read");
            }
        }

        private static void FailingReadKeepsState()
        {
            var fail = false;
            var channel = new FakeChannel();
            channel.ReadHandler = delegate
            {
                if (fail) throw new InvalidOperationException("device gone");
                return new PanelComponentState("7");
            };
            var healthy = new FakeChannel { State = new PanelComponentState("ok") };
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel =>
            {
                panel.Register(Toggle("a", order: 1), channel);
                panel.Register(Toggle("b", order: 2), healthy);
            };

            using (var service = Service(plugin))
            {
                Refresh(service);
                fail = true;
                healthy.State = new PanelComponentState("still ok");
                Refresh(service);

                var components = service.Components;
                Assert.Equal("7", components[0].Value, "a throwing read keeps the last state");
                Assert.True(components[0].Visible, "and keeps the row");
                Assert.Equal("still ok", components[1].Value, "the plugin's other component still updates");
            }
        }

        private static void NullReadDefaults()
        {
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => panel.Register(Toggle("a"), new FakeChannel());

            using (var service = Service(plugin))
            {
                Refresh(service);
                var component = service.Components[0];
                Assert.True(component.Visible, "a null first read shows the component with defaults");
                Assert.True(component.Enabled, "enabled by default");
                Assert.Null(component.Value, "no value yet");
            }
        }

        private static void ScanRefreshesComponents()
        {
            var channel = new FakeChannel { State = new PanelComponentState("1") };
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => panel.Register(Toggle("a", "k1"), channel);
            plugin.Handler = token => Task.FromResult(Devices.Observed(
                Devices.Device("k1", "Keyboard", DeviceKind.Keyboard, 80)));

            var loaded = new[] { plugin.Loaded() };
            using (var components = new PanelComponentService(loaded, null))
            using (var battery = new BatteryService(loaded, null, components))
            {
                components.Attach();

                battery.RefreshAsync(true).GetAwaiter().GetResult();
                Assert.Equal(1, battery.Devices.Count, "device scanned");
                Assert.Equal(1, channel.Reads, "components are read by the same scan");
                Assert.Equal("1", components.Components[0].Value, "state available when the scan task ends");

                channel.State = new PanelComponentState("2");
                battery.RefreshAsync(true, true).GetAwaiter().GetResult();
                Assert.Equal(2, channel.Reads, "manual refresh reads them again");
                Assert.Equal("2", components.Components[0].Value, "updated with the host");
            }
        }

        private static void CommandThenRefresh()
        {
            var channel = new FakeChannel { State = new PanelComponentState(PanelData.False) };
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => panel.Register(Toggle("light", refreshDelayMs: 250), channel);

            using (var service = Service(plugin))
            using (var refreshed = new ManualResetEventSlim(false))
            {
                var refreshes = 0;
                service.RefreshHandler = delegate
                {
                    Interlocked.Increment(ref refreshes);
                    refreshed.Set();
                    return Task.FromResult(0);
                };

                Refresh(service);
                var started = DateTime.UtcNow;
                var result = service.SendAsync("p1/light", PanelData.True).GetAwaiter().GetResult();

                Assert.True(result.Success, "command succeeded");
                Assert.Sequence(new[] { PanelData.True }, channel.Writes, "data delivered to the plugin");
                Assert.Equal(PanelData.True, service.Components[0].Value, "the new value is shown at once");
                Assert.False(service.Components[0].Busy, "not busy after the command");

                Assert.True(refreshed.Wait(5000), "the delayed refresh ran");
                var waited = (DateTime.UtcNow - started).TotalMilliseconds;
                Assert.True(waited >= 200, "refresh waited for the delay (waited " + waited + " ms)");
                Assert.Equal(1, Volatile.Read(ref refreshes), "exactly one refresh");
            }
        }

        private static void CommandsShareRefresh()
        {
            var channel = new FakeChannel { State = new PanelComponentState("0") };
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => panel.Register(Toggle("light", refreshDelayMs: 200), channel);

            using (var service = Service(plugin))
            {
                var refreshes = 0;
                service.RefreshHandler = delegate
                {
                    Interlocked.Increment(ref refreshes);
                    return Task.FromResult(0);
                };

                Refresh(service);
                service.SendAsync("p1/light", "1").GetAwaiter().GetResult();
                service.SendAsync("p1/light", "2").GetAwaiter().GetResult();
                service.SendAsync("p1/light", "3").GetAwaiter().GetResult();

                Thread.Sleep(900);
                Assert.Sequence(new[] { "1", "2", "3" }, channel.Writes, "every command is delivered in order");
                Assert.Equal(1, Volatile.Read(ref refreshes), "three quick commands, one refresh");
            }
        }

        private static void FailedCommandRollsBack()
        {
            var channel = new FakeChannel { State = new PanelComponentState(PanelData.False) };
            channel.WriteHandler = data => PanelCommandResult.Fail("设备拒绝");
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => panel.Register(
                Toggle("light", refreshDelayMs: PanelComponent.NoAutoRefresh), channel);

            using (var service = Service(plugin))
            {
                Refresh(service);
                var result = service.SendAsync("p1/light", PanelData.True).GetAwaiter().GetResult();

                Assert.False(result.Success, "failure reported");
                Assert.Equal("设备拒绝", result.Message, "plugin message passed through");
                Assert.Equal(PanelData.False, service.Components[0].Value, "previous value restored");

                channel.WriteHandler = delegate { throw new InvalidOperationException("boom"); };
                var thrown = service.SendAsync("p1/light", PanelData.True).GetAwaiter().GetResult();
                Assert.False(thrown.Success, "a throwing plugin is a failed command, not a crash");
                Assert.Equal(PanelData.False, service.Components[0].Value, "value restored after an exception");

                var missing = service.SendAsync("p1/nope", "x").GetAwaiter().GetResult();
                Assert.False(missing.Success, "unknown component is rejected");
            }
        }

        private static void CommandResultState()
        {
            var channel = new FakeChannel { State = new PanelComponentState("1") };
            channel.WriteHandler = data => new PanelCommandResult
            {
                Success = true,
                State = new PanelComponentState("5", "五档"),
                RefreshDelayMs = PanelComponent.NoAutoRefresh
            };
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => panel.Register(Toggle("level", refreshDelayMs: 50), channel);

            using (var service = Service(plugin))
            {
                var refreshes = 0;
                service.RefreshHandler = delegate
                {
                    Interlocked.Increment(ref refreshes);
                    return Task.FromResult(0);
                };

                Refresh(service);
                service.SendAsync("p1/level", "4").GetAwaiter().GetResult();

                Assert.Equal("5", service.Components[0].Value, "state from the result wins over the sent value");
                Assert.Equal("五档", service.Components[0].Text, "text from the result");

                Thread.Sleep(300);
                Assert.Equal(0, Volatile.Read(ref refreshes), "the result disabled the automatic refresh");
            }
        }

        private static void PublishAndRemove()
        {
            IPanelComponentHandle handle = null;
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => handle = panel.Register(
                new PanelComponent { Id = "status", Label = "Status", Kind = PanelComponentKind.Text }, null);

            using (var service = Service(plugin))
            {
                var changes = 0;
                service.Changed += delegate { Interlocked.Increment(ref changes); };

                Assert.NotNull(handle, "register returns a handle");
                Assert.Equal("status", handle.ComponentId, "handle names its component");
                Assert.False(service.Components[0].Visible, "no state yet");

                handle.Publish(new PanelComponentState(null, "已连接"));
                Assert.True(service.Components[0].Visible, "published state shows the component");
                Assert.Equal("已连接", service.Components[0].Text, "published text");
                Assert.Equal(1, changes, "publish notifies the host");

                handle.Publish(new PanelComponentState(null, "已连接"));
                Assert.Equal(1, changes, "an identical state is not announced twice");

                // A component without a channel has nothing to read and rejects commands.
                Refresh(service);
                Assert.Equal("已连接", service.Components[0].Text, "refresh keeps a publish-only component");
                Assert.False(service.SendAsync("p1/status", "x").GetAwaiter().GetResult().Success,
                    "text component takes no commands");

                handle.Remove();
                Assert.Equal(0, service.Components.Count, "removed");
                Assert.Equal(2, changes, "removal notifies the host");
                handle.Publish(new PanelComponentState("late"));
                Assert.Equal(0, service.Components.Count, "publishing to a removed component is ignored");
            }
        }

        private static void AttachFailureIsolated()
        {
            var broken = new FakePanelPlugin("broken", priority: 1);
            broken.OnAttach = delegate { throw new InvalidOperationException("bad plugin"); };
            var invalid = new FakePanelPlugin("invalid", priority: 2);
            invalid.OnAttach = panel => panel.Register(new PanelComponent { Id = "  " }, null);
            var good = new FakePanelPlugin("good", priority: 3);
            good.OnAttach = panel => panel.Register(Toggle("a"), new FakeChannel());

            var plain = new FakePlugin("plain");
            var loaded = new[] { broken.Loaded(), invalid.Loaded(), plain.Loaded(), good.Loaded() };
            using (var service = new PanelComponentService(loaded, null))
            {
                service.Attach();
                Assert.Sequence(new[] { "good/a" }, service.Components.Select(component => component.Key),
                    "only the healthy plugin's component is registered");

                service.Attach();
                Assert.Equal(1, service.Components.Count, "attaching twice does not register twice");
            }
        }

        private static void DataHelpers()
        {
            Assert.True(PanelData.ToBoolean(PanelData.FromBoolean(true)), "true round-trips");
            Assert.False(PanelData.ToBoolean(PanelData.FromBoolean(false)), "false round-trips");
            Assert.True(PanelData.ToBoolean(" ON "), "on is true");
            Assert.True(PanelData.ToBoolean("1"), "1 is true");
            Assert.False(PanelData.ToBoolean(null), "null is false");
            Assert.False(PanelData.ToBoolean("maybe"), "unknown text is false");
            Assert.Equal(42, PanelData.ToInt32(PanelData.FromInt32(42), -1), "integer round-trips");
            Assert.Equal(-1, PanelData.ToInt32("x", -1), "fallback for junk");

            var state = new PanelComponentState();
            Assert.True(state.Enabled && state.Visible, "a new state is enabled and visible");
            var component = new PanelComponent();
            Assert.Equal(PanelComponent.DefaultRefreshDelayMs, component.RefreshDelayMs, "default refresh delay");
            Assert.Equal(100, component.Maximum, "default slider maximum");
            Assert.Equal(1, component.Step, "default slider step");
        }

        private static void RefreshAfterCurrent()
        {
            var release = new TaskCompletionSource<PluginReadResult>();
            var plugin = new FakePlugin("slow");
            var calls = 0;
            plugin.Handler = token =>
            {
                // The first scan blocks until released; later scans answer at once.
                return Interlocked.Increment(ref calls) == 1
                    ? release.Task
                    : Task.FromResult(Devices.Empty());
            };

            using (var battery = BatteryServiceFactory.Create(plugin.Loaded()))
            {
                var first = battery.RefreshAsync(false);
                SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, 5000);

                var shared = battery.RefreshAsync(false);
                var after = battery.RefreshAfterCurrentAsync();
                Assert.True(ReferenceEquals(first, shared), "a normal refresh shares the scan in flight");
                Assert.False(ReferenceEquals(first, after), "the delayed refresh does not");

                release.SetResult(Devices.Empty());
                after.GetAwaiter().GetResult();
                Assert.Equal(2, Volatile.Read(ref calls), "a second scan started after the first one finished");
            }
        }

        private static void DisabledInSimpleMode()
        {
            var channel = new FakeChannel { State = new PanelComponentState("1") };
            var plugin = new FakePanelPlugin("p1");
            plugin.OnAttach = panel => panel.Register(Toggle("a", "k1", refreshDelayMs: 50), channel);
            plugin.Handler = token => Task.FromResult(Devices.Observed(
                Devices.Device("k1", "Keyboard", DeviceKind.Keyboard, 80)));

            var loaded = new[] { plugin.Loaded() };
            using (var components = new PanelComponentService(loaded, null))
            using (var battery = new BatteryService(loaded, null, components))
            {
                Assert.True(components.Enabled, "enabled unless the app says otherwise");
                components.Enabled = false;
                components.Attach();
                Assert.Equal(1, components.Components.Count, "plugins still register in simple mode");

                var refreshes = 0;
                components.RefreshHandler = delegate
                {
                    Interlocked.Increment(ref refreshes);
                    return Task.FromResult(0);
                };

                battery.RefreshAsync(true).GetAwaiter().GetResult();
                Assert.Equal(1, battery.Devices.Count, "the battery scan itself is unchanged");
                Assert.Equal(0, channel.Reads, "no component is read in simple mode");

                var result = components.SendAsync("p1/a", "2").GetAwaiter().GetResult();
                Assert.False(result.Success, "commands are rejected in simple mode");
                Assert.Equal(0, channel.Writes.Count, "nothing is written to the plugin");

                components.ScheduleRefresh(0);
                Thread.Sleep(250);
                Assert.Equal(0, Volatile.Read(ref refreshes), "no delayed refresh in simple mode");

                // Back to detailed mode: the next scan reads the components again.
                components.Enabled = true;
                battery.RefreshAsync(true).GetAwaiter().GetResult();
                Assert.Equal(1, channel.Reads, "read again once detailed mode is on");
                Assert.Equal("1", components.Components[0].Value, "state available");
            }
        }

        // ------------------------------------------------------------ panel

        private static readonly PanelOption[] Rates =
        {
            new PanelOption("1000", "1000 Hz"),
            new PanelOption("500", "500 Hz"),
            new PanelOption("250", null)
        };

        private static PanelComponentSnapshot Component(string key, string deviceId, PanelComponentKind kind,
            string value, string text = null, bool visible = true)
        {
            return new PanelComponentSnapshot
            {
                Key = key,
                PluginId = "p",
                ComponentId = key,
                DeviceId = deviceId,
                Label = "Label " + key,
                Kind = kind,
                Options = Rates,
                Minimum = 0,
                Maximum = 4,
                Step = 2,
                Value = value,
                Text = text,
                Enabled = true,
                Visible = visible
            };
        }

        private static IReadOnlyList<PeripheralDevice> TwoDevices(int keyboardPercent = 86)
        {
            return new[]
            {
                new PeripheralDevice
                {
                    Id = "k1", Name = "Keyboard", Kind = DeviceKind.Keyboard, BatteryPercent = keyboardPercent
                },
                new PeripheralDevice
                {
                    Id = "m1", Name = "Mouse", Kind = DeviceKind.Mouse, BatteryPercent = 40
                }
            };
        }

        private static PanelView CreateView()
        {
            var view = new PanelView();
            view.ApplyTheme(Theme.Light);
            return view;
        }

        private static List<DeviceRow> DeviceRows(PanelView view)
        {
            return ((ItemsControl)view.FindName("DeviceList")).Items.Cast<DeviceRow>().ToList();
        }

        private static List<ComponentRow> ExtraRows(PanelView view)
        {
            return ((ItemsControl)view.FindName("ExtraList")).Items.Cast<ComponentRow>().ToList();
        }

        private static void UiPlacement()
        {
            var view = CreateView();
            var extraHost = (FrameworkElement)view.FindName("ExtraHost");
            Assert.Equal(Visibility.Collapsed, extraHost.Visibility, "no extra block without components");

            view.SetDevices(TwoDevices(), false);
            view.SetComponents(new[]
            {
                Component("p/light", "k1", PanelComponentKind.Toggle, PanelData.True),
                Component("p/rate", "K1", PanelComponentKind.Select, "500"),
                Component("p/global", null, PanelComponentKind.Text, null, "v1.2"),
                Component("p/orphan", "not-shown", PanelComponentKind.Toggle, PanelData.True),
                Component("p/hidden", "k1", PanelComponentKind.Toggle, PanelData.True, visible: false)
            });

            var rows = DeviceRows(view);
            Assert.Sequence(new[] { "p/light", "p/rate" }, rows[0].Components.Select(row => row.Key),
                "device components sit under their device, in host order (id match ignores case)");
            Assert.Equal(Visibility.Visible, rows[0].ComponentsVisibility, "component block shown");
            Assert.Equal(0, rows[1].Components.Count, "the other device has none");
            Assert.Equal(Visibility.Collapsed, rows[1].ComponentsVisibility, "and no empty block");

            Assert.Sequence(new[] { "p/global" }, ExtraRows(view).Select(row => row.Key),
                "components without a device go below the list; orphans and hidden ones are not shown");
            Assert.Equal(Visibility.Visible, extraHost.Visibility, "extra block shown");
            Assert.Equal("v1.2", ExtraRows(view)[0].DisplayText, "text component shows its text");
            Assert.Equal(Visibility.Visible, ExtraRows(view)[0].TextVisibility, "text control visible");
            Assert.Equal(Visibility.Collapsed, ExtraRows(view)[0].ToggleVisibility, "other controls hidden");

            // A changed battery value rebuilds the device rows; the component rows move along.
            var light = rows[0].Components[0];
            view.SetDevices(TwoDevices(keyboardPercent: 85), false);
            var rebuilt = DeviceRows(view);
            Assert.False(ReferenceEquals(rows[0], rebuilt[0]), "device row was rebuilt");
            Assert.True(ReferenceEquals(light, rebuilt[0].Components[0]), "component row is kept");

            // The panel still measures with every control kind in it.
            view.SetComponents(new[]
            {
                Component("p/light", "k1", PanelComponentKind.Toggle, PanelData.True),
                Component("p/rate", "k1", PanelComponentKind.Select, "500"),
                Component("p/level", "k1", PanelComponentKind.Slider, "2"),
                Component("p/reset", "k1", PanelComponentKind.Button, null, "恢复默认"),
                Component("p/global", null, PanelComponentKind.Text, null, "v1.2")
            });
            view.Width = PanelView.PanelWidth + PanelView.ShadowMargin * 2;
            view.Measure(new Size(view.Width, double.PositiveInfinity));
            view.Arrange(new Rect(0, 0, view.Width, view.DesiredSize.Height));
            view.UpdateLayout();
            Assert.True(view.DesiredSize.Height > 200, "components add height (actual " +
                                                       view.DesiredSize.Height + ")");

            // Removing every component clears both places.
            view.SetComponents(new PanelComponentSnapshot[0]);
            Assert.Equal(0, DeviceRows(view)[0].Components.Count, "device components removed");
            Assert.Equal(Visibility.Collapsed, extraHost.Visibility, "extra block hidden again");
        }

        private static void UiCommands()
        {
            var view = CreateView();
            var commands = new List<ComponentCommandEventArgs>();
            view.ComponentCommandRequested += (sender, args) => commands.Add(args);

            view.SetDevices(TwoDevices(), false);
            view.SetComponents(new[]
            {
                Component("p/light", "k1", PanelComponentKind.Toggle, PanelData.True),
                Component("p/rate", "k1", PanelComponentKind.Select, "500"),
                Component("p/level", "k1", PanelComponentKind.Slider, "2", "中"),
                Component("p/reset", "k1", PanelComponentKind.Button, "factory", "恢复默认")
            });
            Assert.Equal(0, commands.Count, "showing components sends nothing");

            var rows = DeviceRows(view)[0].Components;
            var light = rows[0];
            var rate = rows[1];
            var level = rows[2];
            var reset = rows[3];

            // Toggle: the two-way bound property sends at once.
            Assert.True(light.IsOn, "toggle shows the plugin's value");
            light.IsOn = false;
            Assert.Equal(1, commands.Count, "toggle sends a command");
            Assert.Equal("p/light", commands[0].Key, "component key");
            Assert.Equal(PanelData.False, commands[0].Data, "toggle data");

            // A host snapshot (for example the delayed refresh) updates the row silently.
            view.SetComponents(new[]
            {
                Component("p/light", "k1", PanelComponentKind.Toggle, PanelData.True),
                Component("p/rate", "k1", PanelComponentKind.Select, "500"),
                Component("p/level", "k1", PanelComponentKind.Slider, "2", "中"),
                Component("p/reset", "k1", PanelComponentKind.Button, "factory", "恢复默认")
            });
            Assert.True(ReferenceEquals(light, DeviceRows(view)[0].Components[0]), "row updated in place");
            Assert.True(light.IsOn, "snapshot value applied");
            Assert.Equal(1, commands.Count, "applying a snapshot sends nothing");

            // Select: label lookup and command.
            Assert.Equal("500 Hz", rate.DisplayText, "select shows the option label");
            rate.Choose("250");
            Assert.Equal("250", commands[1].Data, "select data is the option value");
            Assert.Equal("250", rate.DisplayText, "an option without a label shows its value");

            // Slider: snapped to the step, sent only once the user stopped moving it.
            Assert.Equal(2.0, level.SliderValue, "slider shows the plugin's value");
            Assert.Equal("中", level.DisplayText, "slider shows the plugin's text");
            level.SliderValue = 3.4;
            Assert.Equal(4.0, level.SliderValue, "snapped to step 2");
            level.SliderValue = 9;
            Assert.Equal(4.0, level.SliderValue, "clamped to the maximum");
            Assert.Equal("4", level.DisplayText, "the number is shown while dragging");
            Assert.Equal(2, commands.Count, "nothing sent while the slider moves");

            // A refresh that lands mid-drag must not pull the thumb back.
            view.SetComponents(new[]
            {
                Component("p/light", "k1", PanelComponentKind.Toggle, PanelData.True),
                Component("p/rate", "k1", PanelComponentKind.Select, "250"),
                Component("p/level", "k1", PanelComponentKind.Slider, "2", "中"),
                Component("p/reset", "k1", PanelComponentKind.Button, "factory", "恢复默认")
            });
            Assert.Equal(4.0, level.SliderValue, "pending slider value survives a refresh");

            level.CommitPending();
            Assert.Equal(3, commands.Count, "slider sends once");
            Assert.Equal("p/level", commands[2].Key, "slider key");
            Assert.Equal("4", commands[2].Data, "slider data is the integer value");
            level.CommitPending();
            Assert.Equal(3, commands.Count, "nothing pending, nothing sent");

            // Button: caption from the state text, current value as data.
            Assert.Equal("恢复默认", reset.DisplayText, "button caption");
            reset.Press();
            Assert.Equal("p/reset", commands[3].Key, "button key");
            Assert.Equal("factory", commands[3].Data, "button sends its current value");
        }

        private static void UiSelectMenu()
        {
            var view = CreateView();
            view.SetDevices(TwoDevices(), false);
            view.SetComponents(new[] { Component("p/rate", "k1", PanelComponentKind.Select, "500") });
            var commands = new List<ComponentCommandEventArgs>();
            view.ComponentCommandRequested += (sender, args) => commands.Add(args);

            var row = DeviceRows(view)[0].Components[0];
            var menu = view.BuildOptionMenu(row);
            var items = menu.Items.Cast<MenuItem>().ToList();

            Assert.Equal(3, items.Count, "one item per option");
            Assert.Equal("1000 Hz", (string)items[0].Header, "label shown");
            Assert.Equal("250", (string)items[2].Header, "value shown when there is no label");
            Assert.False(items[0].IsChecked, "other option unchecked");
            Assert.True(items[1].IsChecked, "current option checked");
            Assert.Equal(Theme.Light.Surface, menu.Background, "menu follows the theme");

            items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(1, commands.Count, "picking an option sends a command");
            Assert.Equal("1000", commands[0].Data, "option value sent");
        }
    }
}
