using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PlayVault
{
    // Method: small themed question / message windows (replace the grey Windows message box so dialogs match the chosen theme).
    internal static class Dialogs
    {
        /// <summary>Asks for one line of text. Returns null when cancelled.</summary>
        public static string Prompt(Window owner, string title, string label, string initial = "")
        {
            string result = null;
            var box = new TextBox { Text = initial, Margin = new Thickness(0, 6, 0, 12), MinWidth = 300 };
            var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 70 };
            var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 70, Margin = new Thickness(0) };
            var w = Make(owner, title, 380, out var panel);
            panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(box);
            panel.Children.Add(Buttons(ok, cancel));
            ok.Click += (s, e) => { result = box.Text.Trim(); w.Close(); };
            cancel.Click += (s, e) => w.Close();
            w.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            w.ShowDialog();
            return string.IsNullOrEmpty(result) ? null : result;
        }

        public static bool Confirm(Window owner, string title, string message, string yes = "Yes", string no = "Cancel")
        {
            bool answer = false;
            var ok = new Button { Content = yes, IsDefault = true, MinWidth = 70 };
            var cancel = new Button { Content = no, IsCancel = true, MinWidth = 70, Margin = new Thickness(0) };
            var w = Make(owner, title, 400, out var panel);
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
            panel.Children.Add(Buttons(ok, cancel));
            ok.Click += (s, e) => { answer = true; w.Close(); };
            cancel.Click += (s, e) => w.Close();
            w.ShowDialog();
            return answer;
        }

        /// <summary>Asks a question with several answers (plus Cancel). Returns the index of the button clicked, or -1 for Cancel / closed.</summary>
        public static int Choose(Window owner, string title, string message, params string[] labels)
        {
            int answer = -1;
            var w = Make(owner, title, 420, out var panel);
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
            var buttons = new Button[labels.Length + 1];
            for (int i = 0; i < labels.Length; i++)
            {
                int k = i;
                buttons[i] = new Button { Content = labels[i], IsDefault = i == 0, MinWidth = 80 };
                buttons[i].Click += (s, e) => { answer = k; w.Close(); };
            }
            buttons[labels.Length] = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80, Margin = new Thickness(0) };
            buttons[labels.Length].Click += (s, e) => w.Close();
            panel.Children.Add(Buttons(buttons));
            w.ShowDialog();
            return answer;
        }

        public static void Info(Window owner, string title, string message)
        {
            var ok = new Button { Content = "OK", IsDefault = true, IsCancel = true, MinWidth = 70, Margin = new Thickness(0) };
            var w = Make(owner, title, 420, out var panel);
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
            panel.Children.Add(Buttons(ok));
            ok.Click += (s, e) => w.Close();
            w.ShowDialog();
        }

        private static ThemedWindow Make(Window owner, string title, double width, out StackPanel panel)
        {
            panel = new StackPanel { Margin = new Thickness(14) };
            var w = new ThemedWindow
            {
                Title = title, Width = width, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowMinMax = false,
                ShowInTaskbar = false, Content = panel,
            };
            if (owner != null && owner.IsLoaded) { w.Owner = owner; w.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return w;
        }

        private static StackPanel Buttons(params Button[] buttons)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            foreach (var b in buttons) row.Children.Add(b);
            return row;
        }
    }
}
