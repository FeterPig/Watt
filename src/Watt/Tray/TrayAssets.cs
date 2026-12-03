using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace Watt.Tray
{
    /// <summary>
    /// Loads the generated tray icons that are embedded into the executable. Falls back to a
    /// simple runtime-drawn battery glyph if the assets are missing (e.g. during development).
    /// </summary>
    public static class TrayAssets
    {
        public static Icon LoadTrayIcon(bool darkTaskbar)
        {
            return LoadTrayIcon(darkTaskbar, false);
        }

        /// <summary>
        /// Loads the tray icon for the given taskbar theme. <paramref name="noDevices"/> selects
        /// the "no device" mark (battery outline with a cross) shown while nothing is connected.
        /// </summary>
        public static Icon LoadTrayIcon(bool darkTaskbar, bool noDevices, int? fillLevel = null)
        {
            var ink = darkTaskbar ? Color.White : Color.Black;
            if (!noDevices && fillLevel.HasValue) return DrawBattery(ink, false, fillLevel);
            var name = noDevices
                ? (darkTaskbar ? "Watt.Assets.tray-error-dark.ico" : "Watt.Assets.tray-error-light.ico")
                : (darkTaskbar ? "Watt.Assets.tray-dark.ico" : "Watt.Assets.tray-light.ico");
            var icon = LoadEmbedded(name);
            if (icon != null) return icon;
            return DrawBattery(ink, noDevices, null);
        }

        public static Icon LoadAppIcon()
        {
            return LoadEmbedded("Watt.Assets.Watt.ico") ?? LoadTrayIcon(false);
        }

        private static Icon LoadEmbedded(string resourceName)
        {
            try
            {
                var assembly = typeof(TrayAssets).Assembly;
                using (var stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream == null) return null;
                    return new Icon(stream);
                }
            }
            catch
            {
                return null;
            }
        }

        private static Icon DrawBattery(Color color, bool noDevices, int? fillLevel)
        {
            using (var bitmap = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bitmap))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var pen = new Pen(color, 2f))
                    using (var cap = new SolidBrush(color))
                    {
                        pen.StartCap = LineCap.Round;
                        pen.EndCap = LineCap.Round;
                        pen.LineJoin = LineJoin.Round;
                        g.DrawRectangle(pen, 6, 8, 19, 15);
                        if (noDevices)
                        {
                            g.DrawLine(pen, 12, 12, 19, 19);
                            g.DrawLine(pen, 12, 19, 19, 12);
                        }
                        else
                        {
                            if (fillLevel.HasValue)
                            {
                                if (fillLevel.Value > 0) g.FillRectangle(cap, 9, 11, 3.25f * fillLevel.Value, 9);
                            }
                            else g.FillRectangle(cap, 8, 15, 8, 2);
                        }
                        g.FillRectangle(cap, 26, 13, 2, 5);
                    }
                }

                var handle = bitmap.GetHicon();
                try
                {
                    using (var icon = Icon.FromHandle(handle))
                    {
                        return (Icon)icon.Clone();
                    }
                }
                finally
                {
                    NativeMethods.DestroyIcon(handle);
                }
            }
        }

        private static class NativeMethods
        {
            [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
            public static extern bool DestroyIcon(IntPtr hIcon);
        }
    }
}
