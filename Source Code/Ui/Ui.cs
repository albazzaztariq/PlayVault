using System.Windows;

namespace PlayVault
{
    // Method: two switches a button can carry for its template (Controls.xaml):
    //   MenuOpen   - true while the drop-down menu that this button opened is showing (set by MainWindow.OpenMenu). Windows 95 draws such a button
    //                sunken, with its label one pixel down and right, until the menu closes.
    //   IsDropdown - this button opens a menu; a theme that wants it (Windows 95) shows a small triangle after the label.
    public static class Ui
    {
        public static readonly DependencyProperty MenuOpenProperty =
            DependencyProperty.RegisterAttached("MenuOpen", typeof(bool), typeof(Ui), new PropertyMetadata(false));
        public static bool GetMenuOpen(DependencyObject d) => (bool)d.GetValue(MenuOpenProperty);
        public static void SetMenuOpen(DependencyObject d, bool v) => d.SetValue(MenuOpenProperty, v);

        public static readonly DependencyProperty IsDropdownProperty =
            DependencyProperty.RegisterAttached("IsDropdown", typeof(bool), typeof(Ui), new PropertyMetadata(false));
        public static bool GetIsDropdown(DependencyObject d) => (bool)d.GetValue(IsDropdownProperty);
        public static void SetIsDropdown(DependencyObject d, bool v) => d.SetValue(IsDropdownProperty, v);
    }
}
