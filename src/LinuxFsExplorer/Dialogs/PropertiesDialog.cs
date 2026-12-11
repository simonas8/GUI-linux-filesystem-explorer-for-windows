using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LinuxFsExplorer.Core;

namespace LinuxFsExplorer.Dialogs;

/// <summary>Properties of a Linux file: size, times, inode, and editable permissions / owner.</summary>
public sealed class PropertiesDialog : Window
{
    private readonly LinuxFileSystem _fs;
    private readonly FsEntry _entry;
    private readonly bool _writable;
    private readonly CancellationTokenSource _cts = new();
    private readonly TextBox _octal = new() { Width = 90 };
    private readonly TextBox _owner = new() { Width = 200 };
    private readonly CheckBox _recursive = new() { Content = Loc.T("Apply to all contained files and folders"), Margin = new Thickness(0, 8, 0, 0) };
    private readonly CheckBox[] _bits = new CheckBox[9];
    private readonly TextBlock _sizeText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Grid _grid = new();
    private string _origOctal = "", _origOwner = "";
    private bool _changed;
    private bool _syncing;

    private PropertiesDialog(LinuxFileSystem fs, FsEntry entry, bool writable)
    {
        _fs = fs;
        _entry = entry;
        _writable = writable;
        Title = Loc.F("{0} Properties", entry.Name);
        Width = 530;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Closed += (_, _) => _cts.Cancel();

        var root = new StackPanel { Margin = new Thickness(20) };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        head.Children.Add(new Image { Source = entry.Icon, Width = 32, Height = 32, Margin = new Thickness(0, 0, 12, 0) });
        head.Children.Add(new TextBlock { Text = entry.Name, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 380 });
        root.Children.Add(head);

        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(_grid);

        // permissions
        root.Children.Add(new Separator { Margin = new Thickness(0, 12, 0, 12) });
        root.Children.Add(new TextBlock { Text = Loc.T("Permissions"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        var perm = new Grid();
        for (int c = 0; c < 4; c++) perm.ColumnDefinitions.Add(new ColumnDefinition { Width = c == 0 ? new GridLength(150) : new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < 4; r++) perm.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string[] cols = { Loc.T("Read"), Loc.T("Write"), Loc.T("Execute") }, rows = { Loc.T("Owner"), Loc.T("Group"), Loc.T("Others") };
        for (int c = 0; c < 3; c++) Put(perm, new TextBlock { Text = cols[c], Opacity = 0.7 }, 0, c + 1);
        for (int r = 0; r < 3; r++)
        {
            Put(perm, new TextBlock { Text = rows[r], VerticalAlignment = VerticalAlignment.Center }, r + 1, 0);
            for (int c = 0; c < 3; c++)
            {
                var cb = new CheckBox { IsEnabled = writable, Margin = new Thickness(0, 2, 0, 2) };
                cb.Checked += (_, _) => BitsToOctal();
                cb.Unchecked += (_, _) => BitsToOctal();
                _bits[r * 3 + c] = cb;
                Put(perm, cb, r + 1, c + 1);
            }
        }
        root.Children.Add(perm);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        row.Children.Add(new TextBlock { Text = Loc.T("Octal"), Width = 150, VerticalAlignment = VerticalAlignment.Center });
        _octal.IsEnabled = writable;
        _octal.TextChanged += (_, _) => OctalToBits();
        row.Children.Add(_octal);
        root.Children.Add(row);

        var orow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        orow.Children.Add(new TextBlock { Text = Loc.T("Owner:group"), Width = 150, VerticalAlignment = VerticalAlignment.Center });
        _owner.IsEnabled = writable;
        orow.Children.Add(_owner);
        root.Children.Add(orow);

        if (entry.IsDirectory && !entry.IsLink && writable) root.Children.Add(_recursive);
        if (!writable)
            root.Children.Add(new TextBlock { Text = Loc.T("The volume is mounted read-only."), Opacity = 0.7, Margin = new Thickness(0, 8, 0, 0) });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var ok = new Button { Content = Loc.T("OK"), IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        ok.Click += async (_, _) => { if (await ApplyAsync()) DialogResult = true; };
        var cancel = new Button { Content = Loc.T("Cancel"), IsCancel = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var apply = new Button { Content = Loc.T("Apply"), MinWidth = 90, IsEnabled = writable };
        apply.Click += async (_, _) => await ApplyAsync();
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        root.Children.Add(buttons);

        Content = root;
    }

    private static void Put(Grid g, UIElement e, int row, int col)
    {
        Grid.SetRow(e, row);
        Grid.SetColumn(e, col);
        g.Children.Add(e);
    }

    private void AddRow(string label, UIElement value)
    {
        var r = _grid.RowDefinitions.Count;
        _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Put(_grid, new TextBlock { Text = label, Opacity = 0.7, Margin = new Thickness(0, 3, 8, 3) }, r, 0);
        if (value is FrameworkElement fe) fe.Margin = new Thickness(0, 3, 0, 3);
        Put(_grid, value, r, 1);
    }

    private void AddRow(string label, string value) =>
        AddRow(label, new TextBox { Text = value, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0), TextWrapping = TextWrapping.Wrap });

    private async Task LoadAsync()
    {
        var st = await _fs.StatAsync(_entry.FullPath);
        AddRow(Loc.T("Type"), _entry.TypeName.Length > 0 ? $"{_entry.TypeName} ({st["Type"]})" : st["Type"]);
        AddRow(Loc.T("Location"), LinuxFileSystem.Parent(_entry.FullPath));
        if (_entry.IsLink) AddRow(Loc.T("Link target"), _entry.LinkTarget);
        if (_entry.IsDirectory)
        {
            _sizeText.Text = Loc.T("Calculating…");
            AddRow(Loc.T("Size"), _sizeText);
            _ = Task.Run(async () =>
            {
                try
                {
                    var s = await _fs.DiskUsageAsync(_entry.FullPath, _cts.Token);
                    await Dispatcher.InvokeAsync(() => _sizeText.Text = s);
                }
                catch { }
            });
        }
        else if (long.TryParse(st["Size"], out var size))
        {
            AddRow(Loc.T("Size"), $"{Format.Size(size)} ({size:N0} {Loc.T("bytes")})");
        }
        AddRow(Loc.T("Modified"), Trim(st["Modified"]));
        AddRow(Loc.T("Accessed"), Trim(st["Accessed"]));
        AddRow(Loc.T("Changed"), Trim(st["Changed"]));
        AddRow(Loc.T("Owner"), $"uid {st["Uid"]}, gid {st["Gid"]}  " + Loc.F("(named \"{0}\" in WSL)", $"{st["Owner"]}:{st["Group"]}"));
        AddRow(Loc.T("Inode / links"), $"{st["Inode"]} / {st["Links"]}");

        _origOctal = st["Octal"].PadLeft(3, '0');
        _origOwner = $"{st["Uid"]}:{st["Gid"]}";
        _octal.Text = _origOctal;
        _owner.Text = _origOwner;
    }

    private static string Trim(string statTime)
    {
        // "2024-05-01 12:34:56.123456789 +0200" -> "2024-05-01 12:34:56 +0200"
        var dot = statTime.IndexOf('.');
        var sp = statTime.LastIndexOf(' ');
        return dot > 0 && sp > dot ? statTime[..dot] + statTime[sp..] : statTime;
    }

    private void OctalToBits()
    {
        if (_syncing) return;
        var t = _octal.Text.Trim();
        if (t.Length < 3 || t.Length > 4) return;
        try
        {
            var v = Convert.ToInt32(t, 8);
            _syncing = true;
            for (int i = 0; i < 9; i++) _bits[i].IsChecked = (v & (1 << (8 - i))) != 0;
        }
        catch { }
        finally { _syncing = false; }
    }

    private void BitsToOctal()
    {
        if (_syncing) return;
        int special = 0;
        var t = _octal.Text.Trim();
        if (t.Length == 4) try { special = Convert.ToInt32(t[..1], 8); } catch { }
        int v = 0;
        for (int i = 0; i < 9; i++) if (_bits[i].IsChecked == true) v |= 1 << (8 - i);
        _syncing = true;
        var s = Convert.ToString(v, 8).PadLeft(3, '0');
        _octal.Text = special > 0 ? special + s : s;
        _syncing = false;
    }

    private async Task<bool> ApplyAsync()
    {
        if (!_writable) return true;
        try
        {
            var rec = _recursive.IsChecked == true;
            var oct = _octal.Text.Trim();
            var own = _owner.Text.Trim();
            if (oct != _origOctal || rec)
            {
                await _fs.SetPermissionsAsync(_entry.FullPath, oct, rec);
                _origOctal = oct;
                _changed = true;
            }
            if (own != _origOwner || rec)
            {
                await _fs.SetOwnerAsync(_entry.FullPath, own, rec);
                _origOwner = own;
                _changed = true;
            }
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    public static async Task<bool> ShowAsync(Window owner, LinuxFileSystem fs, FsEntry entry, bool writable)
    {
        var d = new PropertiesDialog(fs, entry, writable) { Owner = owner };
        try { await d.LoadAsync(); }
        catch (Exception ex)
        {
            MessageBox.Show(owner, ex.Message, Loc.T("Properties"), MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        d.ShowDialog();
        return d._changed;
    }
}
