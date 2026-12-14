using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LinuxFsExplorer.Core;
using LinuxFsExplorer.Core.Clone;
using Microsoft.Win32;

namespace LinuxFsExplorer.Dialogs;

/// <summary>Clone a disk or image to a disk or image, choosing a new size for each volume.</summary>
public sealed partial class CloneWindow : Window
{
    /// <summary>An entry of the source/target lists: a disk, an image file, or "choose a file".</summary>
    private sealed record Choice(WinDisk? Disk, string? Image)
    {
        public override string ToString() =>
            Disk != null ? Loc.F("Disk {0}", Disk.Number) + $" · {Disk.FriendlyName} · {Format.Size(Disk.Size)}"
            : Image != null ? $"{Path.GetFileName(Image)} · {Path.GetDirectoryName(Image)}" : Loc.T("Image file…");
    }

    private sealed record Row(CloneVolume Volume, TextBox Size, Slider Slider, Button Max, TextBlock Allowed);

    private const string AppName = "GUI Linux Filesystem Explorer for Windows";
    private static readonly Choice Browse = new(null, null);
    private static readonly Color[] BarColors =
    {
        Color.FromRgb(0x2E, 0x7D, 0xD1), Color.FromRgb(0x2B, 0x8A, 0x5C), Color.FromRgb(0xB5, 0x6A, 0x14),
        Color.FromRgb(0x8E, 0x5B, 0xC0), Color.FromRgb(0xC0, 0x4A, 0x5A),
    };

    private readonly DeviceManager? _dm;
    private readonly List<WinDisk> _disks;
    private readonly Func<AttachedDevice, Task<bool>> _eject;
    private GrowTools? _tools;

    private readonly ComboBox _sourceBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _targetBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _inputs = new();
    private readonly StackPanel _compressionRow = new() { Margin = new Thickness(0, 14, 0, 0), Visibility = Visibility.Collapsed };
    private readonly ComboBox _compressionBox = new() { Width = 430, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _compressionHint = new() { Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Grid _imageSizeRow = new() { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBox _imageSize = new() { Width = 110, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _imageSizeHint = new() { Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly Grid _bar = new() { Height = 26, Margin = new Thickness(0, 18, 0, 10) };
    private readonly Grid _table = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _spare = new() { Margin = new Thickness(0, 10, 0, 0), FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _message = new() { Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { Height = 6, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button _start = new() { Content = Loc.T("Start cloning"), MinWidth = 120, IsEnabled = false, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _close = new() { Content = Loc.T("Close"), MinWidth = 100 };

    private readonly List<Row> _rows = new();
    private Choice? _source, _target;
    private ClonePlan? _plan;
    private long _maxImage;
    private string? _replace; // the file the save dialog has already asked about
    private CancellationTokenSource? _running;
    private int _loadId;
    private bool _syncing;

    public CloneWindow(DeviceManager? dm, IEnumerable<WinDisk> disks, WinDisk? source, Func<AttachedDevice, Task<bool>> eject)
    {
        _dm = dm;
        _eject = eject;
        // Reading a disk needs administrator rights; the caller offers to restart.
        _disks = DiskEnumerator.IsElevated ? disks.Where(d => d.CanClone).ToList() : new();

        Title = Loc.T("Clone disk or image");
        Width = 880;
        MinWidth = 740;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 20;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var ends = new Grid();
        ends.ColumnDefinitions.Add(new ColumnDefinition());
        ends.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        ends.ColumnDefinitions.Add(new ColumnDefinition());
        Put(ends, Labeled("Copy from", _sourceBox), 0, 0);
        Put(ends, new TextBlock
        {
            Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 9),
        }, 0, 1);
        Put(ends, Labeled("Copy to", _targetBox), 0, 2);
        _inputs.Children.Add(ends);

        _imageSizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _imageSizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _imageSizeRow.ColumnDefinitions.Add(new ColumnDefinition());
        Put(_imageSizeRow, new TextBlock { Text = Loc.T("Image size"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) }, 0, 0);
        Put(_imageSizeRow, _imageSize, 0, 1);
        Put(_imageSizeRow, _imageSizeHint, 0, 2);
        System.Windows.Automation.AutomationProperties.SetName(_imageSize, Loc.T("Image size"));
        System.Windows.Automation.AutomationProperties.SetName(_sourceBox, Loc.T("Copy from"));
        System.Windows.Automation.AutomationProperties.SetName(_targetBox, Loc.T("Copy to"));
        // In the order of ImageCompression. The name of the image always says the same as this list.
        _compressionBox.Items.Add(Loc.T("None: volumes can be enlarged, and the app can open it"));
        _compressionBox.Items.Add(Loc.T("zstd: fast, good for most backups"));
        _compressionBox.Items.Add(Loc.T("gzip: fast, opens in most programs"));
        _compressionBox.Items.Add(Loc.T("xz: smallest file, slower"));
        _compressionBox.SelectedIndex = 0;
        System.Windows.Automation.AutomationProperties.SetName(_compressionBox, Loc.T("Compression"));
        _compressionRow.Children.Add(Labeled("Compression", _compressionBox));
        _compressionRow.Children.Add(_compressionHint);
        _inputs.Children.Add(_compressionRow);
        _inputs.Children.Add(_imageSizeRow);
        _inputs.Children.Add(_bar);
        _inputs.Children.Add(_table);
        _inputs.Children.Add(_spare);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(_start);
        buttons.Children.Add(_close);

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(_inputs);
        root.Children.Add(_message);
        root.Children.Add(_progress);
        root.Children.Add(buttons);
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };

        foreach (var d in _disks) _sourceBox.Items.Add(new Choice(d, null));
        _sourceBox.Items.Add(Browse);
        FillTargets();

        _sourceBox.SelectionChanged += async (_, _) => await SourceChosenAsync();
        _targetBox.SelectionChanged += (_, _) => TargetChosen();
        _compressionBox.SelectionChanged += (_, _) => CompressionChosen();
        OnCommit(_imageSize, CommitImageSize);
        _start.Click += async (_, _) => await StartAsync();
        _close.Click += (_, _) => { if (_running != null) _running.Cancel(); else Close(); };
        Closing += OnClosing;
        Loaded += (_, _) =>
        {
            if (source != null) _sourceBox.SelectedItem = _sourceBox.Items.OfType<Choice>().FirstOrDefault(c => c.Disk?.Number == source.Number);
        };
        Refresh();
    }

    private static StackPanel Labeled(string key, UIElement control)
    {
        var p = new StackPanel();
        p.Children.Add(new TextBlock { Text = Loc.T(key), Margin = new Thickness(0, 0, 0, 6) });
        p.Children.Add(control);
        return p;
    }

    private static void Put(Grid g, UIElement e, int row, int col)
    {
        Grid.SetRow(e, row);
        Grid.SetColumn(e, col);
        g.Children.Add(e);
    }

    /// <summary>Applies an edited text box on Enter and when leaving it.</summary>
    private static void OnCommit(TextBox box, Action commit)
    {
        box.LostKeyboardFocus += (_, _) => commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            commit();
            box.SelectAll();
            e.Handled = true;
        };
    }

    // ---- source and target -----------------------------------------------------------------

    private async Task SourceChosenAsync()
    {
        if (_syncing || _sourceBox.SelectedItem is not Choice c) return;
        if (c == Browse)
        {
            var dlg = new OpenFileDialog
            {
                Title = Loc.T("Choose the image to copy"),
                Filter = Loc.T("Disk images") + "|*.img;*.raw;*.bin;*.dd;*.iso;*.ext2;*.ext3;*.ext4;*.btrfs;*.xfs;*.f2fs;*.image;*.zst;*.gz;*.xz|" + Loc.T("All files") + "|*.*",
            };
            var chosen = dlg.ShowDialog(this) == true ? new Choice(null, dlg.FileName) : _source;
            Select(_sourceBox, chosen);
            if (chosen == null || chosen == _source) return;
            c = chosen;
        }
        _source = c;
        FillTargets();

        _plan = null;
        BuildRows();
        Refresh();
        Say(Loc.T("Reading the source…"));
        var id = ++_loadId;
        try
        {
            if (c.Image != null) DeviceManager.RequireRawImage(c.Image, allowCompressed: true);
            var tools = _tools ??= _dm != null ? await _dm.GetGrowToolsAsync() : GrowTools.Nothing;
            var layout = await Task.Run(() =>
            {
                try
                {
                    using var dev = CloneEngine.OpenForLayout(c.Disk, c.Image, _dm?.Distro);
                    return CloneSource.Read(dev, tools);
                }
                finally { if (c.Image != null) CloneEngine.ReturnMemory(); }
            });
            if (id != _loadId) return; // another source was chosen meanwhile
            _plan = new ClonePlan(layout, layout.Length);
            Say(c.Disk is { IsProtected: true }
                ? Loc.T("Windows can stay in use while this disk is copied. The copy shows the disk as it is when you press Start cloning. Avoid large downloads and updates until it is finished.") : "");
            BuildRows();
            ApplyTarget();
        }
        catch (Exception ex)
        {
            if (id == _loadId) Say(ex.Message, error: true);
        }
    }

    /// <summary>Every disk but the source and the one Windows is running from, so neither can be chosen as the target.</summary>
    private void FillTargets()
    {
        var keep = _target;
        if (keep?.Disk != null && keep.Disk.Number == _source?.Disk?.Number) keep = null;
        _syncing = true;
        _targetBox.Items.Clear();
        foreach (var d in _disks.Where(d => d.CanCloneTo && d.Number != _source?.Disk?.Number)) _targetBox.Items.Add(new Choice(d, null));
        _targetBox.Items.Add(Browse);
        _syncing = false;
        _target = keep;
        Select(_targetBox, keep);
    }

    private void Select(ComboBox box, Choice? c)
    {
        _syncing = true;
        if (c != null && !box.Items.Contains(c)) box.Items.Insert(box.Items.Count - 1, c);
        box.SelectedItem = c;
        box.ToolTip = c?.Image;
        _syncing = false;
    }

    private void TargetChosen()
    {
        if (_syncing || _targetBox.SelectedItem is not Choice c) return;
        if (c == Browse)
        {
            var name = _source?.Disk?.FriendlyName ?? Path.GetFileNameWithoutExtension(WithCompression(_source?.Image ?? "disk", ImageCompression.None));
            // Copying a disk to an image is a backup; from image to image more often a way to change sizes.
            var compression = _target?.Image != null ? Compression : _source?.Disk != null ? ImageCompression.Zstd : ImageCompression.None;
            foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
            var dlg = new SaveFileDialog
            {
                Title = Loc.T("Save the copy as an image"),
                Filter = Loc.T("Disk images") + "|*.img;*.zst;*.gz;*.xz|" + Loc.T("All files") + "|*.*",
                FileName = name + "-clone.img" + compression.Extension(),
            };
            var chosen = dlg.ShowDialog(this) == true ? new Choice(null, dlg.FileName) : _target;
            Select(_targetBox, chosen);
            if (chosen == null) return;
            _replace = chosen.Image;
            if (chosen == _target) return;
            c = chosen;
        }
        _target = c;
        if (c.Image != null)
        {
            _syncing = true;
            _compressionBox.SelectedIndex = (int)ImageCompressionInfo.FromName(c.Image);
            _syncing = false;
        }
        Say("");
        ApplyTarget();
    }

    private ImageCompression Compression => (ImageCompression)Math.Max(0, _compressionBox.SelectedIndex);
    private bool Compressing => _target?.Image != null && Compression != ImageCompression.None;

    private static string WithCompression(string path, ImageCompression c) =>
        path[..^ImageCompressionInfo.FromName(path).Extension().Length] + c.Extension();

    private void CompressionChosen()
    {
        if (_syncing || _target?.Image == null) return;
        var old = _target;
        _target = new Choice(null, WithCompression(old.Image!, Compression));
        _syncing = true;
        _targetBox.Items.Remove(old);
        _syncing = false;
        Select(_targetBox, _target);
        Say("");
        ApplyTarget();
    }

    private void ApplyTarget()
    {
        _compressionRow.Visibility = _target?.Image != null ? Visibility.Visible : Visibility.Collapsed;
        _imageSizeRow.Visibility = _target?.Image != null && !Compressing ? Visibility.Visible : Visibility.Collapsed;
        if (_plan != null) _plan.ToDisk = _target?.Disk != null;
        if (_plan != null && _target?.Disk != null) _plan.SetTarget(_target.Disk.Size);
        if (_plan != null && _target?.Image != null)
        {
            _maxImage = LargestImage(_target.Image);
            if (Compressing) _plan.KeepLayout();
            else _plan.SetTarget(Math.Max(_plan.RequiredLength, Math.Min(_plan.Source.Length, _maxImage)));
        }
        Refresh();
    }

    private static long LargestImage(string path)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);
            var max = drive.AvailableFreeSpace - 64 * ClonePlan.MiB;
            if (drive.DriveFormat == "FAT32") max = Math.Min(max, (4L << 30) - ClonePlan.MiB); // file size limit
            return Math.Max(0, max / ClonePlan.MiB * ClonePlan.MiB);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private void CommitImageSize()
    {
        if (_plan == null || _target?.Image == null || Compressing || (string?)_imageSize.Tag == _imageSize.Text) return;
        if (ParseSize(_imageSize.Text) is { } asked)
        {
            var size = Math.Max(_plan.RequiredLength, Math.Min(CloneSource.RoundUp(asked, ClonePlan.MiB), _maxImage));
            _plan.SetTarget(size);
            Say(asked > size ? Loc.F("The largest image that fits on this drive is {0}.", Precise(size))
                : asked < size - ClonePlan.MiB ? Loc.F("The volumes need at least {0}.", Precise(size)) : "");
        }
        Refresh();
    }

    // ---- volumes ---------------------------------------------------------------------------

    private void BuildRows()
    {
        _rows.Clear();
        _table.Children.Clear();
        _table.RowDefinitions.Clear();
        _table.ColumnDefinitions.Clear();
        if (_plan == null) return;
        foreach (var w in new[]
                 {
                     new GridLength(2.1, GridUnitType.Star), new GridLength(80), new GridLength(110),
                     new GridLength(1.4, GridUnitType.Star), GridLength.Auto, new GridLength(1.8, GridUnitType.Star),
                 })
            _table.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        _table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void Header(string text, int column) =>
            Put(_table, new TextBlock { Text = text, Opacity = 0.7, Margin = new Thickness(0, 0, 12, 6) }, 0, column);
        Header(Loc.T("Volume"), 0);
        Header(Loc.T("Now"), 1);
        Header(Loc.T("New size"), 2);
        Header(Loc.T("Allowed"), 5);

        foreach (var v in _plan.Volumes)
        {
            var r = _table.RowDefinitions.Count;
            _table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 40 });

            var title = (v.Number > 0 ? $"#{v.Number}  " : "") + (Letter(v) is { } letter ? letter + "  " : "") + (v.Fs ?? Loc.T(v.TypeName))
                        + (!string.IsNullOrEmpty(v.Label) ? $"  \"{v.Label}\"" : v.Fs != null && v.TypeName == "Windows recovery" ? "  " + Loc.T(v.TypeName) : "");
            var name = new DockPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            name.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Background = BarBrush(r - 1), Margin = new Thickness(0, 0, 8, 0) });
            name.Children.Add(new TextBlock { Text = title, ToolTip = title, TextTrimming = TextTrimming.CharacterEllipsis });
            Put(_table, name, r, 0);
            Put(_table, new TextBlock { Text = Format.Size(v.Length), VerticalAlignment = VerticalAlignment.Center }, r, 1);

            var allowed = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
            Put(_table, allowed, r, 5);
            if (!v.CanGrow)
            {
                allowed.Text = Loc.T(v.FixedReason!);
                Put(_table, new TextBlock { Text = Loc.T("unchanged"), Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center }, r, 2);
                continue;
            }
            var size = new TextBox { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            var slider = new Slider { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), IsMoveToPointEnabled = true };
            var max = new Button
            {
                Content = Loc.T("Max"), ToolTip = Loc.T("Give this volume all the free space"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0), Padding = new Thickness(10, 3, 10, 3),
            };
            System.Windows.Automation.AutomationProperties.SetName(size, Loc.T("New size") + " " + title);
            System.Windows.Automation.AutomationProperties.SetName(slider, Loc.T("New size") + " " + title);
            var row = new Row(v, size, slider, max, allowed);
            _rows.Add(row);
            Put(_table, size, r, 2);
            Put(_table, slider, r, 3);
            Put(_table, max, r, 4);
            OnCommit(size, () => CommitRow(row));
            slider.ValueChanged += (_, _) =>
            {
                if (_syncing || _plan == null) return;
                Say("");
                // The right end stands for the exact maximum, which rarely is a round number.
                Resize(row, slider.Value >= slider.Maximum ? long.MaxValue : (long)slider.Value);
            };
            max.Click += (_, _) => { Say(""); Resize(row, long.MaxValue); };
        }
    }

    /// <summary>"C:" when the volume has a drive letter in this Windows.</summary>
    private string? Letter(CloneVolume v) =>
        _source?.Disk?.Partitions.Find(p => p.Offset == v.SourceOffset)?.DriveLetter is { } c ? c + ":" : null;

    private void CommitRow(Row row)
    {
        if (_plan == null || (string?)row.Size.Tag == row.Size.Text) return;
        if (ParseSize(row.Size.Text) is not { } asked)
        {
            Refresh(); // not a size: show the current one again
            return;
        }
        var max = _plan.MaxLength(row.Volume);
        // Compare as displayed, so typing the maximum that is shown is not called too large.
        Say(asked > max && Precise(asked) != Precise(max) ? Loc.F("That does not fit. The largest size for this volume is {0}.", Precise(max))
            : asked < row.Volume.Length && Precise(asked) != Precise(row.Volume.Length) ? Loc.T("Volumes can be made larger, not smaller.") : "");
        Resize(row, asked);
    }

    private void Resize(Row row, long bytes)
    {
        _plan!.SetLength(row.Volume, bytes);
        Refresh();
    }

    private static Brush BarBrush(int i) => new SolidColorBrush(BarColors[i % BarColors.Length]);

    private static string Precise(long bytes) =>
        bytes >= 1L << 40 ? $"{bytes / (double)(1L << 40):0.###} TB"
        : bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.##} GB"
        : $"{bytes / (double)(1L << 20):0.#} MB";

    /// <summary>"12.5", "12,5 GB", "800 MB"; GB when no unit is given. Null when it is not a size.</summary>
    internal static long? ParseSize(string text)
    {
        var m = SizePattern().Match(text.Trim());
        if (!m.Success || !double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)) return null;
        var unit = m.Groups[2].Value.ToUpperInvariant() switch { "T" => 1L << 40, "M" => 1L << 20, _ => 1L << 30 };
        return (long)Math.Min(n * unit, 1L << 60);
    }

    [GeneratedRegex(@"^(\d+(?:[.,]\d+)?)\s*(?:([TGM])I?B?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SizePattern();

    /// <summary>Shows the plan. The controls never hold a state of their own.</summary>
    private void Refresh()
    {
        _syncing = true;
        var ready = _plan is { Fits: true } && _target != null;
        foreach (var row in _rows)
        {
            var max = _plan!.MaxLength(row.Volume);
            var growable = ready && max > row.Volume.Length;
            row.Size.Text = Precise(row.Volume.NewLength);
            row.Size.Tag = row.Size.Text;
            row.Slider.Minimum = row.Volume.Length;
            row.Slider.Maximum = Math.Max(max, row.Volume.Length + 1);
            row.Slider.SmallChange = 64 * ClonePlan.MiB;
            row.Slider.LargeChange = Math.Max(ClonePlan.MiB, (max - row.Volume.Length) / 10);
            row.Slider.Value = row.Volume.NewLength;
            row.Size.IsEnabled = row.Slider.IsEnabled = row.Max.IsEnabled = growable;
            row.Allowed.Text = !ready ? "" : growable
                ? Loc.F("{0} to {1}", Precise(row.Volume.Length), Precise(max))
                : Loc.T(Compressing || row.Volume.NeedsDisk && _target?.Disk == null ? "Can be enlarged when the image is copied back" : "No free space left for it");
        }

        _bar.Children.Clear();
        _bar.ColumnDefinitions.Clear();
        _bar.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        _spare.Visibility = ready && !Compressing ? Visibility.Visible : Visibility.Collapsed;
        if (ready)
        {
            for (int i = 0; i < _plan!.Volumes.Count; i++)
                AddBar(_plan.Volumes[i].NewLength, BarBrush(i), $"#{_plan.Volumes[i].Number} {Letter(_plan.Volumes[i]) ?? _plan.Volumes[i].Label ?? _plan.Volumes[i].Fs}", Brushes.White);
            AddBar(_plan.Spare, new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)), Loc.T("Unused"), null);
            _spare.Text = Loc.F("Unused: {0} of {1}", _plan.Spare < ClonePlan.MiB ? "0 MB" : Precise(_plan.Spare), Precise(_plan.TargetLength));
        }

        if (_plan != null && _target?.Image != null)
        {
            _imageSize.Text = Precise(_plan.TargetLength);
            _imageSize.Tag = _imageSize.Text;
            _imageSizeHint.Text = Loc.F("{0} to {1} (free space where it is saved)", Precise(_plan.RequiredLength), Precise(_maxImage));
        }
        _compressionHint.Visibility = Compressing && _plan != null ? Visibility.Visible : Visibility.Collapsed;
        if (Compressing && _plan != null)
        {
            var most = Precise(_plan.TargetLength);
            _compressionHint.Text = _maxImage >= _plan.TargetLength ? Loc.F("The size is only known afterwards: at most about {0}, usually less. The drive has room for it.", most)
                // 0 also stands for network folders, where the free space is not known.
                : _maxImage > 0 ? Loc.F("The size is only known afterwards: at most about {0}, usually less. The drive only has room for {1}: if that is not enough, copying stops and the unfinished image is deleted.", most, Precise(_maxImage))
                : Loc.F("The size is only known afterwards: at most about {0}, usually less.", most);
        }
        var noXz = Compressing && Compression == ImageCompression.Xz && (_dm == null || _tools is { Xz: false });
        if (noXz) Say(Loc.T("xz is not installed in WSL. Choose zstd or gzip, or install it in WSL with: sudo apt install xz-utils"), error: true);
        var imageFits = _target?.Image == null || _plan == null || Compressing || _plan.TargetLength <= _maxImage;
        if (_plan != null && _target != null && (!_plan.Fits || !imageFits))
            Say(Loc.F("The target is too small: {0} needed, {1} available.", Precise(_plan.RequiredLength),
                Precise(_target.Image != null ? _maxImage : _plan.TargetLength)), error: true);
        _start.IsEnabled = ready && imageFits && !noXz && _running == null;
        _syncing = false;
    }

    private void AddBar(long length, Brush background, string text, Brush? foreground)
    {
        if (length < ClonePlan.MiB) return;
        _bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(length, GridUnitType.Star), MinWidth = 3 });
        var label = new TextBlock { Text = text, FontSize = 11, Margin = new Thickness(6, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (foreground != null) label.Foreground = foreground;
        if (length < _plan!.TargetLength / 16) label.Text = ""; // no room for a name; the tooltip has it
        Put(_bar, new Border
        {
            Background = background,
            Margin = new Thickness(0, 0, 1, 0),
            CornerRadius = new CornerRadius(2),
            ToolTip = $"{text} · {Precise(length)}",
            Child = label,
        }, 0, _bar.ColumnDefinitions.Count - 1);
    }

    private void Say(string text, bool error = false)
    {
        _message.Text = text;
        if (error) _message.Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0x3B, 0x3B));
        else _message.ClearValue(TextBlock.ForegroundProperty);
    }

    // ---- run -------------------------------------------------------------------------------

    private async Task StartAsync()
    {
        // A size still being typed counts, after the same limits as any other.
        CommitImageSize();
        foreach (var row in _rows) CommitRow(row);
        if (_plan is not { Fits: true } || _source == null || _target == null || _running != null || !_start.IsEnabled) return;
        if (!Confirm()) return;

        var request = new CloneRequest(_source.Disk, _source.Image, _target.Disk, _target.Image, _plan)
        {
            Compression = Compressing ? Compression : ImageCompression.None,
        };
        _running = new CancellationTokenSource();
        _inputs.IsEnabled = false;
        _start.IsEnabled = false;
        _close.Content = Loc.T("Cancel");
        _progress.Visibility = Visibility.Visible;
        Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED); // no sleep while copying
        var done = false;
        try
        {
            // The app's own mounts of either side have to go first.
            foreach (var dev in _dm?.Devices.Where(d => Uses(d, _source) || Uses(d, _target)).ToList() ?? new())
                if (!await _eject(dev)) return;

            var progress = new Progress<CloneProgress>(p =>
            {
                if (_running is not { IsCancellationRequested: false }) return;
                Say(p.Text);
                _progress.IsIndeterminate = p.Fraction == null;
                _progress.Value = (p.Fraction ?? 0) * 100;
            });
            CloneResult result;
            try { result = await CloneEngine.RunAsync(request, _dm, progress, _running.Token); }
            catch (VolumeBusyException busy)
            {
                // Nothing has been written yet. WSL alone can cause this: it keeps hard drives open while it runs.
                if (MessageBox.Show(this, busy.Message + "\n\n" + Loc.T("For hard drives this is normal: WSL keeps them open. If you have files open from this drive, save and close them first. In WSL the drive disappears from /mnt until WSL is restarted.\n\nRelease the drive now and continue?"),
                        AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    Say(busy.Message + " " + Loc.T("Nothing was written."), error: true);
                    return;
                }
                request = request with { Force = true };
                result = await CloneEngine.RunAsync(request, _dm, progress, _running.Token);
            }
            done = true;
            Finish(request, result);
        }
        catch (OperationCanceledException)
        {
            Say(_target.Disk != null
                ? Loc.T("Cancelled. The target is incomplete: clone to it again before using it. The source was not changed.")
                : Loc.T("Cancelled. The unfinished image was deleted. The source was not changed."));
        }
        catch (Exception ex)
        {
            Say(Loc.T("Cloning failed:") + " " + ex.Message, error: true);
        }
        finally
        {
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
            _running.Dispose();
            _running = null;
            _progress.Visibility = Visibility.Collapsed;
            _close.Content = Loc.T("Close");
            _inputs.IsEnabled = _start.IsEnabled = !done; // after success only Close is left, so a second click cannot start over
        }
    }

    private static bool Uses(AttachedDevice d, Choice c) =>
        c.Disk != null ? d.DiskNumber == c.Disk.Number : string.Equals(d.SourcePath, c.Image, StringComparison.OrdinalIgnoreCase);

    /// <summary>What the user has to know before copying the disk Windows is running from.</summary>
    internal static string LiveNotes(WinDisk? source, ClonePlan plan)
    {
        if (source is not { IsProtected: true }) return "";
        var notes = new List<string>();
        if (plan.Source.Decrypted.Count > 0)
            notes.Add(Loc.F("{0} is protected by BitLocker, but the copy will NOT be encrypted: anyone who gets hold of it can read your files. You can turn BitLocker on again after starting Windows from the copy.",
                string.Join(", ", plan.Source.Decrypted)));
        if (source is { IsBoot: true, IsSystem: false })
            notes.Add(Loc.T("This disk holds Windows, but the files that start it are on another disk. The copy will not start by itself."));
        return string.Join("\n\n", notes);
    }

    private bool Confirm()
    {
        var notes = LiveNotes(_source?.Disk, _plan!);
        if (_target!.Disk is not { } disk)
        {
            if (notes.Length > 0 && MessageBox.Show(this, notes + "\n\n" + Loc.T("Start cloning?"), AppName,
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
            // The save dialog asks about replacing a file, but the compression may have changed the name since.
            if (string.Equals(_target.Image, _replace, StringComparison.OrdinalIgnoreCase) || !File.Exists(_target.Image)) return true;
            return MessageBox.Show(this, Loc.F("This file already exists:\n\n{0}\n\nReplace it?", _target.Image!), AppName,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        var text = Loc.F("Everything on this disk will be erased:\n\n{0}\n{1}\n{2}\n\nThis cannot be undone. Erase it and start cloning?",
            disk.Title, disk.Subtitle, disk.PartitionSummary + "\n\n" + SizeSummary(_plan!));
        if (notes.Length > 0) text = notes + "\n\n" + text;
        return MessageBox.Show(this, text, AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    /// <summary>What the target will look like, so forgotten or mistyped sizes are noticed before anything is erased.</summary>
    internal static string SizeSummary(ClonePlan plan)
    {
        var grown = plan.Volumes.Where(v => v.IsGrown).Select(v => $"#{v.Number} {v.Label ?? v.Fs}: {Precise(v.Length)} → {Precise(v.NewLength)}").ToList();
        var text = grown.Count > 0
            ? Loc.T("New volume sizes:") + "\n" + string.Join("\n", grown)
            : Loc.T("All volumes keep their current size.");
        return plan.Spare < ClonePlan.MiB ? text : text + "\n" + Loc.F("Unused: {0} of {1}", Precise(plan.Spare), Precise(plan.TargetLength));
    }

    private void Finish(CloneRequest request, CloneResult result)
    {
        var text = Loc.T("Cloning finished. The copy was read back and matches the source.")
                   + "\n" + Loc.F("Copied from: {0}\nCopied to: {1}", _source!, _target!);
        if (result.CompressedSize is { } size)
            text += "\n" + Loc.F("Compressed from {0} to {1} ({2}%).", Format.Size(request.Plan.TargetLength), Format.Size(size),
                (100.0 * size / request.Plan.TargetLength).ToString("0.#"));
        var live = request.SourceDisk is { IsProtected: true };
        if (live)
            text += "\n" + (request.TargetDisk != null
                ? Loc.T("To start Windows from the copy: shut down, disconnect the old disk and start the PC. Do not start it for the first time with both connected.")
                : Loc.T("To put Windows back from this image: connect the new disk to another Windows PC, open this app there and clone the image to it."));
        if (request.TargetDisk != null && !live)
            text += "\n" + Loc.T("If Windows offers to format the new disk, choose Cancel: it does not recognise Linux volumes.");
        if (request.SourceDisk != null && request.TargetDisk != null)
            text += "\n" + Loc.T("Both disks now have the same ID, so Windows may show only one of them while both are plugged in.");
        if (result.Warnings.Count > 0) text += "\n\n" + string.Join("\n\n", result.Warnings);
        Say(text, error: result.Warnings.Count > 0);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_running == null) return;
        e.Cancel = true;
        if (MessageBox.Show(this, Loc.T("Cloning is still running. Cancel it?"), AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            _running?.Cancel();
    }
}
