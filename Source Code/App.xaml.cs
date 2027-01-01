using System;
using System.Collections.Generic;
using System.Windows;

namespace PlayVault
{
    public partial class App : Application
    {
        // theme file name -> text shown in the Theme menu
        public static readonly List<(string File, string Name)> Themes = new List<(string, string)>
        {
            ("Modern", "Ambient"), ("Light", "Light"), ("Terminal", "Terminal (UNIX)"), ("Win95", "Windows 95"), ("WinXP", "Windows XP"),      // Ambient (file "Modern", the default) first, then Light, then oldest to newest
        };

        internal static AppSettings Settings;

        private void OnStartup(object sender, StartupEventArgs e)
        {
            DispatcherUnhandledException += (s, ex) => { Log.Write("unhandled: " + ex.Exception); ex.Handled = true; };
            Settings = Store.Load<AppSettings>("settings.json");
            ApplyTheme(Settings.Theme);
            new MainWindow().Show();
        }

        /// <summary>Swaps the active theme dictionary (index 0). Everything uses DynamicResource, so open windows restyle immediately.</summary>
        public static void ApplyTheme(string file)
        {
            if (!Themes.Exists(t => t.File == file)) file = "Modern";       // also covers a saved theme that no longer exists (Japan, Windows 98)
            var d = new ResourceDictionary { Source = new Uri($"/PlayVault;component/Themes/{file}.xaml", UriKind.Relative) };
            Current.Resources.MergedDictionaries[0] = d;
            if (Settings != null && Settings.Theme != file) { Settings.Theme = file; Store.Save("settings.json", Settings); }
        }
    }
}
