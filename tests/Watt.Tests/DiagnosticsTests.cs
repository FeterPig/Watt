using System;
using System.IO;
using System.Linq;
using Watt.Battery;
using Watt.Diagnostics;
using Watt.Models;
using Watt.Plugins;
using Watt.Services;
using Watt.Tray;
using Watt.UI;

namespace Watt.Tests
{
    internal static class DiagnosticsTests
    {
        internal static void Register(TestRunner runner)
        {
            runner.Run("diagnostics/snapshot renders every panel state", SnapshotRendersAllStates);
            runner.Run("diagnostics/demo data is deterministic", DemoDataShapes);
            runner.Run("diagnostics/report writers fail loudly for an unusable path", ReportWritersFail);
            runner.Run("diagnostics/single instance acquires and releases", SingleInstanceGuard);
            runner.Run("diagnostics/tray icon assets load", TrayIcons);
            runner.Run("diagnostics/tray promotion does not throw for this process", TrayPromotionSafe);
            runner.Run("diagnostics/no-device tray icon assets load and differ from the normal ones", NoDeviceTrayIcons);
            runner.Run("diagnostics/tray icon switches to the no-device icon and back", TrayIconFollowsDeviceState);
            runner.Run("diagnostics/no-device tray icon follows the taskbar theme", NoDeviceIconFollowsTheme);
            runner.Run("diagnostics/tray battery fill follows percentage boundaries", TrayFillLevels);
            runner.Run("diagnostics/an empty list during a scan does not change the tray icon", ScanningKeepsTrayIcon);
        }

        private static void NoDeviceTrayIcons()
        {
            using (var light = TrayAssets.LoadTrayIcon(false, false))
            using (var dark = TrayAssets.LoadTrayIcon(true, false))
            using (var errorLight = TrayAssets.LoadTrayIcon(false, true))
            using (var errorDark = TrayAssets.LoadTrayIcon(true, true))
            {
                Assert.NotNull(errorLight, "light no-device icon");
                Assert.NotNull(errorDark, "dark no-device icon");
                Assert.True(errorLight.Width > 0, "light no-device icon has a width");
                Assert.True(errorDark.Width > 0, "dark no-device icon has a width");
                Assert.False(SamePixels(light, errorLight), "light no-device icon differs from the normal one");
                Assert.False(SamePixels(dark, errorDark), "dark no-device icon differs from the normal one");
                Assert.False(SamePixels(errorLight, errorDark), "no-device icon has a light and a dark version");
            }
        }

        private static void TrayIconFollowsDeviceState()
        {
            using (var tray = new TrayController())
            using (var normal = TrayAssets.LoadTrayIcon(true, false))
            using (var error = TrayAssets.LoadTrayIcon(true, true))
            {
                tray.SetTheme(false);
                Assert.False(tray.ShowsNoDevicesIcon, "normal icon before the first scan result");
                Assert.True(SamePixels(normal, tray.CurrentIcon), "starts with the normal icon");

                tray.UpdateDeviceState(0, false);
                Assert.True(tray.ShowsNoDevicesIcon, "finished scan without devices shows the no-device icon");
                Assert.True(SamePixels(error, tray.CurrentIcon), "no-device icon applied");
                Assert.Equal(TrayController.NoDevicesTooltip, tray.Tooltip, "tooltip explains the state");

                tray.UpdateDeviceState(2, false);
                Assert.False(tray.ShowsNoDevicesIcon, "a connected device restores the normal icon");
                Assert.True(SamePixels(normal, tray.CurrentIcon), "normal icon restored");
                Assert.Equal(TrayController.DefaultTooltip, tray.Tooltip, "tooltip restored");

                tray.UpdateDeviceState(0, false);
                Assert.True(tray.ShowsNoDevicesIcon, "losing the last device shows the no-device icon again");
            }
        }

        private static void NoDeviceIconFollowsTheme()
        {
            using (var tray = new TrayController())
            using (var errorLight = TrayAssets.LoadTrayIcon(false, true))
            using (var errorDark = TrayAssets.LoadTrayIcon(true, true))
            using (var normalLight = TrayAssets.LoadTrayIcon(false, false))
            {
                tray.SetTheme(true);
                tray.UpdateDeviceState(0, false);
                Assert.True(SamePixels(errorLight, tray.CurrentIcon), "black no-device icon on a light taskbar");

                tray.SetTheme(false);
                Assert.True(tray.ShowsNoDevicesIcon, "theme change keeps the no-device state");
                Assert.True(SamePixels(errorDark, tray.CurrentIcon), "white no-device icon on a dark taskbar");

                tray.SetTheme(true);
                tray.UpdateDeviceState(1, false);
                Assert.True(SamePixels(normalLight, tray.CurrentIcon), "normal icon keeps the current theme");
            }
        }

        private static void ScanningKeepsTrayIcon()
        {
            using (var tray = new TrayController())
            {
                tray.SetTheme(true);

                // Startup: the list is empty only because the first scan has not finished.
                tray.UpdateDeviceState(0, true);
                Assert.False(tray.ShowsNoDevicesIcon, "empty list while scanning is not an error yet");

                // A device that is asleep keeps its last-known row, so the list is not empty.
                tray.UpdateDeviceState(1, true);
                tray.UpdateDeviceState(1, false);
                Assert.False(tray.ShowsNoDevicesIcon, "a listed device never shows the no-device icon");

                tray.UpdateDeviceState(0, false);
                Assert.True(tray.ShowsNoDevicesIcon, "finished scan without devices");

                // Periodic rescans with nothing connected must not flicker back to normal.
                tray.UpdateDeviceState(0, true);
                Assert.True(tray.ShowsNoDevicesIcon, "rescan keeps the no-device icon");

                tray.UpdateDeviceState(1, true);
                Assert.False(tray.ShowsNoDevicesIcon, "a device found mid-scan restores the normal icon");
            }
        }

        private static void TrayFillLevels()
        {
            using (var tray = new TrayController())
            {
                tray.SetTheme(true);
                foreach (var percent in new[] { 0, 1, 25, 26, 50, 51, 75, 76, 100 })
                {
                    int level = percent == 0 ? 0 : percent <= 25 ? 1 : percent <= 50 ? 2 : percent <= 75 ? 3 : 4;
                    tray.UpdateDeviceState(2, false, percent);
                    using (var expected = TrayAssets.LoadTrayIcon(false, false, level))
                        Assert.True(SamePixels(expected, tray.CurrentIcon), "fill at " + percent);
                }
                tray.UpdateDeviceState(0, true);
                tray.SetTheme(false);
                using (var full = TrayAssets.LoadTrayIcon(true, false, 4))
                    Assert.True(SamePixels(full, tray.CurrentIcon), "scan and theme change preserve fill");
            }
        }

        private static bool SamePixels(System.Drawing.Icon left, System.Drawing.Icon right)
        {
            using (var a = left.ToBitmap())
            using (var b = right.ToBitmap())
            {
                if (a.Width != b.Width || a.Height != b.Height) return false;
                for (var y = 0; y < a.Height; y++)
                {
                    for (var x = 0; x < a.Width; x++)
                    {
                        if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb()) return false;
                    }
                }
                return true;
            }
        }

        private static void SnapshotRendersAllStates()
        {
            var directory = TestEnv.UniqueDirectory("snapshots");
            Snapshot.Render(directory);

            var files = Directory.GetFiles(directory, "*.png");
            Assert.Equal(8, files.Length, "eight panel states rendered");
            foreach (var file in files)
                Assert.True(new FileInfo(file).Length > 1000, Path.GetFileName(file) + " is a real image");
        }

        private static void DemoDataShapes()
        {
            Assert.Equal(3, DemoData.Three().Count, "three demo devices");
            Assert.Equal(2, DemoData.Two().Count, "two demo devices");
            Assert.Equal(1, DemoData.OneLow().Count, "one low device");
            Assert.Equal(0, DemoData.Empty().Count, "empty demo");
            Assert.Equal(DeviceKind.Headphone, DemoData.Three()[2].Kind, "headphone third");
            Assert.Equal(true, DemoData.Three()[2].IsCharging, "headphone charging");
            Assert.True(DemoData.OneLow()[0].BatteryPercent <= 15, "one low is low");
        }

        private static void ReportWritersFail()
        {
            var directory = TestEnv.UniqueDirectory("report-is-a-directory");
            Assert.False(BatterySelfTest.WritePluginList(directory, null), "plugins report write fails");
            Assert.False(BatterySelfTest.Run(directory, null), "selftest report write fails");
            Assert.False(BatterySelfTest.WritePluginList(null, null), "null plugins path fails");
        }

        private static void SingleInstanceGuard()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var guard = new SingleInstance(@"Local\Watt.Tests." + suffix, @"Local\Watt.Tests.Activate." + suffix);
            try
            {
                Assert.True(guard.TryAcquire(), "first acquire");
                Assert.True(guard.IsAcquired, "acquired state");
                Assert.True(guard.TryAcquire(), "re-acquire on the owning thread is a no-op success");
            }
            finally
            {
                guard.Dispose();
            }

            Assert.False(guard.IsAcquired, "released on dispose");
            Assert.False(guard.TryAcquire(), "cannot acquire after dispose");
        }

        private static void TrayIcons()
        {
            using (var light = TrayAssets.LoadTrayIcon(false))
            using (var dark = TrayAssets.LoadTrayIcon(true))
            using (var app = TrayAssets.LoadAppIcon())
            {
                Assert.NotNull(light, "light tray icon");
                Assert.NotNull(dark, "dark tray icon");
                Assert.NotNull(app, "app icon");
                Assert.True(light.Width > 0, "icon has a width");
                Assert.True(dark.Width > 0, "dark icon has a width");
            }
        }

        private static void TrayPromotionSafe()
        {
            Assert.NotNull(TrayPromotion.CurrentExecutablePath, "current executable path");
            Assert.True(Path.IsPathRooted(TrayPromotion.CurrentExecutablePath), "executable path is absolute");
            // This must never throw regardless of whether Explorer has an entry for the test exe.
            TrayPromotion.EnsurePromoted();
            TrayPromotion.HasCurrentEntry();
        }
    }
}
