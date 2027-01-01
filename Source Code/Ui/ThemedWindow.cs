using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace PlayVault
{
    // Method: a window whose frame (title bar, border, caption buttons) is drawn by the active theme instead of by Windows. The look lives in the
    //         ThemedWindow style in Controls.xaml. Dragging and resizing are still done by Windows through WindowChrome.
    //         A borderless window that is maximised normally overshoots the screen by the width of the invisible frame, so this class answers
    //         Windows' "how big may you be when maximised" question (WM_GETMINMAXINFO) with the work area of the screen the window is on.
    // Properties: ShowMinMax (false for small dialogs).
    public class ThemedWindow : Window
    {
        static ThemedWindow()
        {
            DefaultStyleKeyProperty.OverrideMetadata(typeof(ThemedWindow), new FrameworkPropertyMetadata(typeof(ThemedWindow)));
        }

        // the app icon, loaded once from the embedded "App Icon.ico" (window icon, and the icon in front of each video in the list)
        public static readonly System.Windows.Media.ImageSource AppIconSource = LoadAppIcon();

        private static System.Windows.Media.ImageSource LoadAppIcon()
        {
            try
            {
                var f = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/App Icon.ico", UriKind.Absolute),
                    System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                f.Freeze();
                return f;
            }
            catch (Exception ex) { Log.Write("icon: " + ex.Message); return null; }
        }

        public static readonly DependencyProperty InsetProperty =
            DependencyProperty.Register(nameof(Inset), typeof(Thickness), typeof(ThemedWindow), new PropertyMetadata(new Thickness(0)));
        public static readonly DependencyProperty ShowMinMaxProperty =
            DependencyProperty.Register(nameof(ShowMinMax), typeof(bool), typeof(ThemedWindow), new PropertyMetadata(true));

        public Thickness Inset { get => (Thickness)GetValue(InsetProperty); set => SetValue(InsetProperty, value); }
        public bool ShowMinMax { get => (bool)GetValue(ShowMinMaxProperty); set => SetValue(ShowMinMaxProperty, value); }

        public ThemedWindow()
        {
            // implicit styles match one exact type, so MainWindow and the dialogs (subclasses) would not get the ThemedWindow style on their own
            SetResourceReference(StyleProperty, typeof(ThemedWindow));
            Icon = AppIconSource;                              // taskbar + title bar icon
            CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (s, e) => SystemCommands.CloseWindow(this)));
            CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand, (s, e) => SystemCommands.MinimizeWindow(this)));
            CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, (s, e) => SystemCommands.MaximizeWindow(this)));
            CommandBindings.Add(new CommandBinding(SystemCommands.RestoreWindowCommand, (s, e) => SystemCommands.RestoreWindow(this)));
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ((HwndSource)PresentationSource.FromVisual(this))?.AddHook(Hook);
        }

        private const int WM_GETMINMAXINFO = 0x0024, MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct MINMAXINFO { public POINT Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int Size; public RECT Monitor, Work; public int Flags; }
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

        private static IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
            IntPtr mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref mi)) return IntPtr.Zero;
            var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            info.MaxPosition = new POINT { X = mi.Work.Left - mi.Monitor.Left, Y = mi.Work.Top - mi.Monitor.Top };
            info.MaxSize = new POINT { X = mi.Work.Right - mi.Work.Left, Y = mi.Work.Bottom - mi.Work.Top };
            Marshal.StructureToPtr(info, lParam, true);
            handled = true;
            return IntPtr.Zero;
        }
    }
}
