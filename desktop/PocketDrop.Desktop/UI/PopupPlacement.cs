using System;
using Avalonia;
using Avalonia.Controls;

namespace PocketDrop.UI
{
    internal static class PopupPlacement
    {
        // The popups already have a 12px transparent margin for their shadow.
        public const double Margin = 4;

        /// <summary>Puts a window in the top-right corner of the screen's work area (next to the panel/taskbar).</summary>
        public static void TopRight(Window w)
        {
            var screen = w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary;
            if (screen == null) return;
            var area = screen.WorkingArea; // physical pixels
            var scale = screen.Scaling;
            var width = (int)Math.Ceiling(w.Bounds.Width * scale);
            var margin = (int)(Margin * scale);
            w.Position = new PixelPoint(area.Right - width - margin, area.Y + margin);
        }
    }
}
