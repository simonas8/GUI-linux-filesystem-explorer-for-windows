using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LinuxFsExplorer.Core;

namespace LinuxFsExplorer.Dialogs;

public sealed class InputDialog : Window
{
    private readonly TextBox _box;

    private InputDialog(string title, string prompt, string value, bool selectStem)
    {
        Title = title;
        SizeToContent = SizeToContent.Height;
        Width = 420;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 8) });
        _box = new TextBox { Text = value };
        root.Children.Add(_box);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var ok = new Button { Content = Loc.T("OK"), IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        ok.Click += (_, _) => { DialogResult = true; };
        var cancel = new Button { Content = Loc.T("Cancel"), IsCancel = true, MinWidth = 90 };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;

        Loaded += (_, _) =>
        {
            _box.Focus();
            var stemLen = selectStem ? Path.GetFileNameWithoutExtension(value).Length : value.Length;
            if (stemLen == 0) stemLen = value.Length;
            _box.Select(0, stemLen);
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) DialogResult = false; };
    }

    public static string? Show(Window owner, string title, string prompt, string value, bool selectStem = false)
    {
        var d = new InputDialog(title, prompt, value, selectStem) { Owner = owner };
        return d.ShowDialog() == true ? d._box.Text.Trim() : null;
    }
}
