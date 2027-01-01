using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace PlayVault
{
    // Method: the picture of the row you are dragging. While a drag runs, a small see-through window the size of the row follows the mouse, so
    //         it looks like you are holding the row itself (the real row stays in the list, dimmed, as the marker of where it will land).
    //         The window ignores the mouse and never takes the focus, so it cannot steal the drop.
    // Inputs: the window to take fonts / scale from, the row's text and size, and where inside the row the mouse grabbed it.
    internal sealed class DragGhost
    {
        private Window _w;
        private Point _grab;
        private Visual _ref;

        public void Show(Window reference, string text, double width, double height, Point grabOffset)
        {
            Close();
            Brush Res(string key, Brush fallback) => Application.Current.TryFindResource(key) as Brush ?? fallback;
            _ref = reference; _grab = grabOffset;
            var label = new TextBlock
            {
                Text = "☰   " + text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Res("SelectionFg", Brushes.White), FontFamily = reference.FontFamily, FontSize = reference.FontSize,
            };
            _w = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false, ShowActivated = false,
                Topmost = true, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight,
                Content = new Border
                {
                    Width = Math.Max(120, width), Height = Math.Max(22, height), Background = Res("SelectionBg", Brushes.SteelBlue),
                    BorderBrush = Res("Accent", Brushes.LightSkyBlue), BorderThickness = new Thickness(1), Padding = new Thickness(8, 0, 8, 0), Opacity = 0.92, Child = label,
                },
            };
            _w.SourceInitialized += (s, e) =>
            {
                IntPtr h = new WindowInteropHelper(_w).Handle;
                SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x20 /*click-through*/ | 0x08000000 /*no activate*/ | 0x80 /*tool window*/);
            };
            Move();
            _w.Show();
        }

        /// <summary>Puts the ghost under the mouse (called whenever the drag reports movement).</summary>
        public void Move()
        {
            if (_w == null || !GetCursorPos(out POINT pt)) return;
            var src = PresentationSource.FromVisual(_ref);
            Point p = src?.CompositionTarget != null ? src.CompositionTarget.TransformFromDevice.Transform(new Point(pt.X, pt.Y)) : new Point(pt.X, pt.Y);
            _w.Left = p.X - _grab.X; _w.Top = p.Y - _grab.Y;
        }

        public void Close() { _w?.Close(); _w = null; }

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    }
}
