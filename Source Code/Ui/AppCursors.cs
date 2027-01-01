using System;
using System.Windows;
using System.Windows.Input;

namespace PlayVault
{
    // The mouse pointers the app draws itself. Grab = an open hand, shown over the hamburger grips (the pointing hand stays for the video rows).
    // The picture is the embedded "Grab Hand.cur"; if it cannot be loaded the normal four-arrow "move" pointer is used instead.
    public static class AppCursors
    {
        public static readonly Cursor Grab = Load();

        private static Cursor Load()
        {
            try { return new Cursor(Application.GetResourceStream(new Uri("pack://application:,,,/Grab Hand.cur", UriKind.Absolute)).Stream); }
            catch (Exception ex) { Log.Write("cursor: " + ex.Message); return Cursors.SizeAll; }
        }
    }
}
