using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace PlayVault
{
    // Method: connecting the app to your YouTube account. Google requires every app that reads or edits playlists to have its own OAuth client,
    //         so you create one (free, five minutes) in Google Cloud Console, paste its ID and secret here and press Sign in. Without it the
    //         app still works as a browser plus local folders, playlists and notes; only syncing and editing YouTube playlists needs it.
    internal sealed class SettingsWindow : ThemedWindow
    {
        private readonly YouTubeAuth _auth;
        private readonly TextBox _id = new TextBox(), _secret = new TextBox();
        private readonly TextBlock _state = new TextBlock { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        public bool SignedInChanged { get; private set; }

        public SettingsWindow(YouTubeAuth auth)
        {
            _auth = auth;
            Title = "Settings: YouTube account";
            Width = 560; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize; ShowMinMax = false; ShowInTaskbar = false;
            var s = App.Settings;
            _id.Text = s.ClientId; _secret.Text = s.ClientSecret;

            var p = new StackPanel { Margin = new Thickness(14) };
            p.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
                Text = "To sync and edit your YouTube playlists, Google needs this app to have its own key:\n" +
                       "1. Open Google Cloud Console and create a project.\n" +
                       "2. Under APIs & Services, enable \"YouTube Data API v3\".\n" +
                       "3. Under OAuth consent screen, choose External, and add your own Google account as a Test user.\n" +
                       "4. Under Credentials, create an OAuth client ID of type \"Desktop app\".\n" +
                       "5. Paste its Client ID and Client secret below and press Sign in.",
            });
            var open = new Button { Content = "Open Google Cloud Console", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
            open.Click += (a, b) => Process.Start(new ProcessStartInfo("https://console.cloud.google.com/apis/credentials") { UseShellExecute = true });
            p.Children.Add(open);
            p.Children.Add(new TextBlock { Text = "Client ID", Margin = new Thickness(0, 0, 0, 2) });
            p.Children.Add(_id);
            p.Children.Add(new TextBlock { Text = "Client secret", Margin = new Thickness(0, 8, 0, 2) });
            p.Children.Add(_secret);

            var signIn = new Button { Content = "Sign in", IsDefault = false, MinWidth = 90 };
            var signOut = new Button { Content = "Sign out", MinWidth = 90 };
            var close = new Button { Content = "Close", MinWidth = 90, Margin = new Thickness(0), IsCancel = true };
            signIn.Click += async (a, b) =>
            {
                Save();
                try { _state.Text = "Finish signing in in your browser..."; await _auth.SignInAsync(); SignedInChanged = true; }
                catch (Exception ex) { Log.Write("sign-in: " + ex.Message); _state.Text = "Sign-in failed: " + ex.Message; return; }
                ShowState();
            };
            signOut.Click += (a, b) => { _auth.SignOut(); SignedInChanged = true; ShowState(); };
            close.Click += (a, b) => Close();
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            row.Children.Add(signIn); row.Children.Add(signOut); row.Children.Add(close);
            p.Children.Add(row);
            p.Children.Add(_state);
            Content = p;
            ShowState();
            Closed += (a, b) => Save();
        }

        private void Save()
        {
            App.Settings.ClientId = _id.Text.Trim(); App.Settings.ClientSecret = _secret.Text.Trim();
            Store.Save("settings.json", App.Settings);
        }

        private void ShowState() => _state.Text = _auth.IsSignedIn ? "Signed in. Use Sync in the toolbar to load your playlists." : "Not signed in.";
    }
}
