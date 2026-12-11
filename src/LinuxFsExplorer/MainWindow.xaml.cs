using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LinuxFsExplorer.Core;
using LinuxFsExplorer.Dialogs;
using Microsoft.Win32;

namespace LinuxFsExplorer;

public partial class MainWindow : Window
{
    private const string ClipFormat = "LinuxFsExplorer.Items";

    private readonly Settings _settings = Settings.Load();
    private DeviceManager? _dm;
    private LinuxFileSystem? _fs;
    private List<WinDisk> _disks = new();

    private string? _path;                      // null = Home
    private readonly Stack<string?> _back = new();
    private readonly Stack<string?> _forward = new();
    private List<FsEntry> _entries = new();
    private string _sortKey = "Name";
    private bool _sortDesc;

    private List<string> _clip = new();
    private bool _clipCut;

    private CancellationTokenSource? _busyCts;
    private bool _busy;
    private bool _closingConfirmed;
    private bool _suppressDistroChange;
    private bool _suppressTreeNav;

    private readonly Dictionary<string, (string linuxPath, FileSystemWatcher watcher, DispatcherTimer timer)> _openFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _deviceTimer;

    public MainWindow()
    {
        InitializeComponent();
        _deviceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _deviceTimer.Tick += async (_, _) => { _deviceTimer.Stop(); await RefreshDisksAsync(); };
        HiddenToggle.IsChecked = _settings.ShowHidden;
        AdminText.Text = DiskEnumerator.IsElevated ? "Administrator" : "";
        ElevationBanner.Visibility = DiskEnumerator.IsElevated ? Visibility.Collapsed : Visibility.Visible;
        Loaded += OnLoaded;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
        UpdateChrome();
    }

    // ==================================================================================
    // Startup / backend
    // ==================================================================================

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource src) src.AddHook(WndProc);

        var distros = Wsl.GetDistros().Where(d => d.Version == 2).ToList();
        _suppressDistroChange = true;
        DistroBox.ItemsSource = distros;
        var pick = distros.FirstOrDefault(d => d.Name == _settings.Distro) ?? distros.FirstOrDefault();
        DistroBox.SelectedItem = pick;
        _suppressDistroChange = false;

        _ = RefreshDisksAsync();

        if (pick == null)
        {
            ShowError("No WSL 2 Linux distribution was found.\n\nGUI Linux Filesystem Explorer for Windows uses the Linux kernel inside WSL 2 to read and write Linux filesystems. " +
                      "Install one from an administrator terminal:\n\n    wsl --install -d Ubuntu\n\nthen restart this app.");
            Status("WSL 2 is not available");
            return;
        }
        await StartBackendAsync(pick.Name);

        // LinuxFsExplorer.exe [--ro] image.img  ("Open with…" on an image file)
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        var ro = args.Remove("--ro");
        foreach (var a in args.Where(a => !a.StartsWith("--") && File.Exists(a)))
            await MountImagePathAsync(Path.GetFullPath(a), ro);
    }

    private void HomeView_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _dm != null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    private async void HomeView_Drop(object sender, DragEventArgs e)
    {
        if (_busy || _dm == null || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        foreach (var f in files.Where(File.Exists))
            await MountImagePathAsync(f, _settings.MountReadOnlyByDefault);
    }

    private async Task StartBackendAsync(string distro)
    {
        await RunBusy($"Starting WSL ({distro})…", async _ =>
        {
            _dm?.Dispose();
            _dm = null;
            _fs = null;
            var dm = await DeviceManager.StartAsync(distro);
            dm.Devices.CollectionChanged += (_, _) => Dispatcher.Invoke(OnDevicesChanged);
            dm.DeviceLost += (dev, reason) => Dispatcher.InvokeAsync(() => OnDeviceLost(dev, reason));
            dm.Shell.Exited += (_, _) => Dispatcher.InvokeAsync(OnShellExited);
            _dm = dm;
            _fs = new LinuxFileSystem(dm);
            _settings.Distro = distro;
            _settings.Save();
        }, cancellable: false);
        OnDevicesChanged();
        Status(_dm != null ? $"Ready · WSL distro {distro}" : "WSL backend not running");
    }

    private void OnShellExited()
    {
        if (_closingConfirmed || _dm == null) return;
        var lost = _dm.Devices.Count > 0;
        _dm = null;
        _fs = null;
        OnDevicesChanged();
        NavigateTo(null);
        ShowError("The WSL session ended unexpectedly" + (lost ? " and all volumes were unmounted" : "") +
                  ".\nChoose a distro in the status bar to restart it.");
    }

    private async void DistroBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDistroChange || DistroBox.SelectedItem is not WslDistro d) return;
        if (_dm != null && d.Name == _dm.Distro) return;
        if (_dm != null && _dm.Devices.Count > 0)
        {
            if (!await UnmountAllAsync()) { RestoreDistroSelection(); return; }
        }
        NavigateTo(null);
        await StartBackendAsync(d.Name);
    }

    private void RestoreDistroSelection()
    {
        _suppressDistroChange = true;
        DistroBox.SelectedItem = (DistroBox.ItemsSource as IEnumerable<WslDistro>)?.FirstOrDefault(x => x.Name == _dm?.Distro);
        _suppressDistroChange = false;
    }

    // ==================================================================================
    // Disks / devices
    // ==================================================================================

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_DEVICECHANGE = 0x0219;
        if (msg == WM_DEVICECHANGE)
        {
            var ev = wParam.ToInt64();
            if (ev is 0x8000 or 0x8004 or 0x0007) // arrival, remove complete, devnodes changed
            {
                _deviceTimer.Stop();
                _deviceTimer.Start();
            }
        }
        return IntPtr.Zero;
    }

    private async Task RefreshDisksAsync()
    {
        try
        {
            var disks = await Task.Run(DiskEnumerator.GetDisks);
            // hide disks that are our own attached VHDs
            var vhdDisks = _dm?.Devices.Where(d => d.VhdPath != null).Select(d => d.DiskNumber).ToHashSet() ?? new();
            _disks = disks.Where(d => !vhdDisks.Contains(d.Number)).ToList();
            MarkAttachedDisks();
            DisksList.ItemsSource = _disks
                .OrderBy(d => d.IsProtected)
                .ThenByDescending(d => d.HasLinuxPartition)
                .ThenBy(d => d.Number).ToList();
        }
        catch (Exception ex)
        {
            Status("Could not list disks: " + ex.Message);
        }
    }

    private void MarkAttachedDisks()
    {
        var attached = _dm?.Devices.Where(d => d.DiskNumber != null).Select(d => d.DiskNumber!.Value).ToHashSet() ?? new();
        foreach (var d in _disks) d.IsAttached = attached.Contains(d.Number);
    }

    private void OnDevicesChanged()
    {
        var vols = _dm?.Volumes.ToList() ?? new List<MountedVolume>();
        VolumesList.ItemsSource = vols;
        NoVolumesText.Visibility = vols.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MarkAttachedDisks();
        RebuildTree();
        if (_path != null && VolumeFor(_path) == null) NavigateTo(null, addHistory: false);
    }

    private async void DiskMount_Click(object sender, RoutedEventArgs e) => await MountDiskAsync((WinDisk)((FrameworkElement)sender).Tag, false);
    private async void DiskMountRo_Click(object sender, RoutedEventArgs e) => await MountDiskAsync((WinDisk)((FrameworkElement)sender).Tag, true);

    private async Task MountDiskAsync(WinDisk disk, bool ro)
    {
        if (_dm == null) { ShowError("The WSL backend is not running."); return; }
        if (!DiskEnumerator.IsElevated)
        {
            if (Ask("Accessing USB sticks and hard drives requires administrator rights.\n\nRestart GUI Linux Filesystem Explorer for Windows as administrator?"))
                await RestartElevatedAsync();
            return;
        }
        var winVols = disk.Partitions.Where(p => p.DriveLetter != null).Select(p => p.DriveLetter + ":").ToList();
        if (!ro && winVols.Count > 0 && !Ask($"This disk also has partitions Windows is using ({string.Join(", ", winVols)}). " +
                                             "Those stay with Windows; only the Linux partitions are mounted.\n\nContinue?"))
            return;

        AttachedDevice? dev = null;
        await RunBusy($"Mounting {disk.FriendlyName}…", async _ =>
        {
            dev = await _dm.AttachDiskAsync(disk, ro, new Progress<string>(BusyProgress));
        });
        if (dev != null) AfterAttach(dev);
    }

    private void MountImageMenu_Click(object sender, RoutedEventArgs e) => OpenButtonMenu((Button)sender);
    private async void MountImageRw_Click(object sender, RoutedEventArgs e) => await MountImageAsync(_settings.MountReadOnlyByDefault);
    private async void MountImageRo_Click(object sender, RoutedEventArgs e) => await MountImageAsync(true);

    private async Task MountImageAsync(bool ro)
    {
        if (_dm == null) { ShowError("The WSL backend is not running."); return; }
        var dlg = new OpenFileDialog
        {
            Title = ro ? "Mount disk image (read-only)" : "Mount disk image (read & write)",
            Filter = "Disk images|*.img;*.raw;*.bin;*.dd;*.iso;*.ext2;*.ext3;*.ext4;*.btrfs;*.xfs;*.f2fs;*.squashfs;*.sqfs;*.vhd;*.vhdx;*.image|All files|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        await MountImagePathAsync(dlg.FileName, ro);
    }

    private async Task MountImagePathAsync(string path, bool ro)
    {
        if (_dm == null) return;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".vhd" or ".vhdx" && !DiskEnumerator.IsElevated)
        {
            if (Ask("Attaching VHD/VHDX images requires administrator rights.\n\nRestart GUI Linux Filesystem Explorer for Windows as administrator?"))
                await RestartElevatedAsync();
            return;
        }
        if (_dm.Devices.Any(d => string.Equals(d.SourcePath, path, StringComparison.OrdinalIgnoreCase)))
        {
            ShowError("This image is already mounted.");
            return;
        }
        AttachedDevice? dev = null;
        await RunBusy($"Mounting {Path.GetFileName(path)}…", async _ =>
        {
            dev = await _dm.AttachImageAsync(path, ro, new Progress<string>(BusyProgress));
        });
        if (dev != null) AfterAttach(dev);
    }

    private void AfterAttach(AttachedDevice dev)
    {
        OnDevicesChanged();
        var notes = dev.Notes.Count > 0 ? "\n\n" + string.Join("\n", dev.Notes) : "";
        if (dev.Volumes.Count == 0)
        {
            var name = dev.Name;
            _ = DetachQuietAsync(dev);
            ShowError($"No mountable Linux filesystem was found on \"{name}\".{notes}");
            return;
        }
        Status($"Mounted {dev.Volumes.Count} volume(s) from {dev.Name}");
        if (notes.Length > 0) ShowInfo($"Mounted {dev.Volumes.Count} volume(s) from \"{dev.Name}\".{notes}");
        NavigateTo(dev.Volumes[0].MountPoint);
    }

    private async Task DetachQuietAsync(AttachedDevice dev)
    {
        try { if (_dm != null) await _dm.DetachAsync(dev, force: true); } catch { }
        OnDevicesChanged();
    }

    private void VolumeOpen_Click(object sender, RoutedEventArgs e) => NavigateTo(((MountedVolume)((FrameworkElement)sender).Tag).MountPoint);

    private async void VolumeEject_Click(object sender, RoutedEventArgs e) => await EjectAsync(((MountedVolume)((FrameworkElement)sender).Tag).Owner);

    private async Task<bool> EjectAsync(AttachedDevice dev, bool confirm = true)
    {
        if (_dm == null) return false;
        if (confirm && dev.Volumes.Count > 1 && !Ask($"\"{dev.Name}\" has {dev.Volumes.Count} mounted volumes. Unmount all of them?"))
            return false;
        CloseOpenFilesUnder(dev);
        var ok = await RunBusy($"Unmounting {dev.Name}…", _ => _dm.DetachAsync(dev, force: false), cancellable: false, handleErrors: false,
            onError: async ex =>
            {
                if (ex is VolumeBusyException && Ask(ex.Message + "\n\nForce unmount now?", MessageBoxImage.Warning))
                    return await RunBusy($"Unmounting {dev.Name}…", _ => _dm.DetachAsync(dev, force: true), cancellable: false);
                if (ex is not VolumeBusyException) ShowError(ex.Message);
                return false;
            });
        OnDevicesChanged();
        if (ok) Status($"\"{dev.Name}\" was unmounted. It is now safe to remove.");
        return ok;
    }

    private async Task<bool> UnmountAllAsync()
    {
        if (_dm == null) return true;
        foreach (var d in _dm.Devices.ToList())
            if (!await EjectAsync(d, confirm: false)) return false;
        return true;
    }

    private async void OnDeviceLost(AttachedDevice dev, string reason)
    {
        if (_dm == null) return;
        try { await _dm.DetachAsync(dev, force: true); } catch { }
        OnDevicesChanged();
        ShowError($"\"{dev.Name}\" was disconnected unexpectedly ({reason}).\nUnsaved changes on it may be lost. Always unmount before unplugging.");
        _ = RefreshDisksAsync();
    }

    private async void RescanDisks_Click(object sender, RoutedEventArgs e) => await RefreshDisksAsync();

    private async void Elevate_Click(object sender, RoutedEventArgs e) => await RestartElevatedAsync();

    private async Task RestartElevatedAsync()
    {
        if (!await UnmountAllAsync()) return;
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--elevated-restart") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception)
        {
            return; // user declined UAC
        }
        _closingConfirmed = true;
        Close();
    }

    // ==================================================================================
    // Navigation
    // ==================================================================================

    private MountedVolume? VolumeFor(string path)
        => _dm?.Volumes.Where(v => path == v.MountPoint || path.StartsWith(v.MountPoint + "/", StringComparison.Ordinal))
            .OrderByDescending(v => v.MountPoint.Length).FirstOrDefault();

    private MountedVolume? CurrentVolume => _path == null ? null : VolumeFor(_path);
    private bool CanWrite => CurrentVolume is { ReadOnly: false };

    private async void NavigateTo(string? path, bool addHistory = true)
    {
        await NavigateAsync(path, addHistory);
    }

    private async Task NavigateAsync(string? path, bool addHistory = true)
    {
        if (path != null)
        {
            path = path.Length > 1 ? path.TrimEnd('/') : path;
            if (VolumeFor(path) == null)
            {
                ShowError("Only folders on mounted Linux volumes can be opened here.\n" + path);
                return;
            }
        }
        if (addHistory && path != _path)
        {
            _back.Push(_path);
            _forward.Clear();
        }
        _path = path;
        SearchBox.Text = "";
        await ReloadAsync();
        SyncTreeSelection();
    }

    private async Task ReloadAsync(IEnumerable<string>? reselect = null)
    {
        UpdateChrome();
        if (_path == null)
        {
            HomeView.Visibility = Visibility.Visible;
            FileList.Visibility = Visibility.Collapsed;
            FileList.ItemsSource = null;
            EmptyText.Visibility = Visibility.Collapsed;
            UpdateSelectionButtons();
            Title = "Home - GUI Linux Filesystem Explorer for Windows";
            Status(_dm == null ? "WSL backend not running" : $"{_dm.Volumes.Count()} volume(s) mounted · WSL distro {_dm.Distro}");
            foreach (var v in _dm?.Volumes ?? Enumerable.Empty<MountedVolume>()) _ = _dm!.RefreshSpaceAsync(v);
            return;
        }
        HomeView.Visibility = Visibility.Collapsed;
        FileList.Visibility = Visibility.Visible;
        Title = $"{LinuxFileSystem.NameOf(_path)} - GUI Linux Filesystem Explorer for Windows";
        if (_fs == null) return;
        try
        {
            var list = await _fs.ListAsync(_path);
            foreach (var en in list) ShellIcons.Apply(en);
            _entries = list;
            ApplyView(reselect);
            SyncTreeChildren(_path, list.Where(x => x.IsDirectory).Select(x => x.Name).ToList());
            var vol = CurrentVolume;
            if (vol != null) _ = _dm!.RefreshSpaceAsync(vol);
        }
        catch (Exception ex)
        {
            _entries = new();
            ApplyView();
            ShowError(ex.Message);
        }
    }

    private void ApplyView(IEnumerable<string>? reselect = null)
    {
        IEnumerable<FsEntry> q = _entries;
        if (HiddenToggle.IsChecked != true) q = q.Where(e => !e.IsHidden);
        var filter = SearchBox.Text.Trim();
        if (filter.Length > 0) q = q.Where(e => e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

        Func<FsEntry, object> key = _sortKey switch
        {
            "Modified" => e => e.Modified,
            "Type" => e => e.TypeName,
            "Size" => e => e.Size,
            "Mode" => e => e.Mode,
            "Owner" => e => e.OwnerText,
            _ => e => e.Name,
        };
        var cmp = _sortKey is "Modified" or "Size" ? Comparer<object>.Default : (IComparer<object>)new NaturalComparer();
        var dirsFirst = q.OrderByDescending(e => e.IsDirectory);
        var items = (_sortDesc ? dirsFirst.ThenByDescending(key, cmp) : dirsFirst.ThenBy(key, cmp)).ToList();

        FileList.ItemsSource = items;
        EmptyText.Text = filter.Length > 0 ? "No items match your search." : "This folder is empty.";
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (reselect != null)
        {
            var set = reselect.ToHashSet();
            foreach (var it in items.Where(i => set.Contains(i.FullPath))) FileList.SelectedItems.Add(it);
            if (FileList.SelectedItem != null) FileList.ScrollIntoView(FileList.SelectedItem);
        }
        UpdateStatus();
    }

    private void UpdateChrome()
    {
        BackButton.IsEnabled = _back.Count > 0;
        ForwardButton.IsEnabled = _forward.Count > 0;
        UpButton.IsEnabled = _path != null;
        var inFolder = _path != null && _fs != null;
        var rw = inFolder && CanWrite;
        NewFolderBtn.IsEnabled = rw;
        ImportBtn.IsEnabled = rw;
        PasteBtn.IsEnabled = rw;
        OpenInExplorerBtn.IsEnabled = inFolder;
        UpdateSelectionButtons();
        BuildCrumbs();
    }

    private void UpdateSelectionButtons()
    {
        var sel = FileList.Visibility == Visibility.Visible && FileList.SelectedItems.Count > 0;
        var rw = sel && CanWrite;
        ExportBtn.IsEnabled = sel;
        CopyBtn.IsEnabled = sel;
        CutBtn.IsEnabled = rw;
        DeleteBtn.IsEnabled = rw;
        RenameBtn.IsEnabled = rw && FileList.SelectedItems.Count == 1;
        PropertiesBtn.IsEnabled = sel && FileList.SelectedItems.Count == 1;
    }

    private void BuildCrumbs()
    {
        CrumbPanel.Children.Clear();
        void Add(string text, string? target, bool isLast)
        {
            var b = new Button
            {
                Content = text,
                Style = (Style)FindResource("NavButton"),
                Padding = new Thickness(6, 3, 6, 3),
                Tag = target,
                FontWeight = isLast ? FontWeights.SemiBold : FontWeights.Normal,
                Cursor = Cursors.Arrow,
            };
            b.Click += (_, _) => NavigateTo(target);
            CrumbPanel.Children.Add(b);
            if (!isLast)
                CrumbPanel.Children.Add(new TextBlock { Text = "\uE76C", Style = (Style)FindResource("Glyph"), FontSize = 10, Margin = new Thickness(2, 0, 2, 0), Opacity = 0.6 });
        }

        if (_path == null)
        {
            Add("Home", null, true);
            return;
        }
        var vol = CurrentVolume;
        Add("Home", null, false);
        if (vol == null) return;
        var rel = _path.Length > vol.MountPoint.Length ? _path[(vol.MountPoint.Length + 1)..] : "";
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        Add(vol.DisplayName, vol.MountPoint, parts.Length == 0);
        var acc = vol.MountPoint;
        for (int i = 0; i < parts.Length; i++)
        {
            acc += "/" + parts[i];
            Add(parts[i], acc, i == parts.Length - 1);
        }
        CrumbScroll.ScrollToRightEnd();
    }

    private void Address_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<Button>(d) != null) return;
        if (_path == null) return;
        AddressBox.Text = _path;
        AddressBox.Visibility = Visibility.Visible;
        CrumbScroll.Visibility = Visibility.Hidden;
        AddressBox.Focus();
        AddressBox.SelectAll();
    }

    private void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var target = AddressBox.Text.Trim();
            EndAddressEdit();
            if (target.Length > 0) NavigateTo(target);
            FileList.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            EndAddressEdit();
            FileList.Focus();
            e.Handled = true;
        }
    }

    private void AddressBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => EndAddressEdit();

    private void EndAddressEdit()
    {
        AddressBox.Visibility = Visibility.Collapsed;
        CrumbScroll.Visibility = Visibility.Visible;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();
    private void Forward_Click(object sender, RoutedEventArgs e) => GoForward();
    private void Up_Click(object sender, RoutedEventArgs e) => GoUp();
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private async Task RefreshAllAsync()
    {
        if (_path == null) await RefreshDisksAsync();
        await ReloadAsync(SelectedPaths());
    }

    // History entries on volumes that have since been unmounted are skipped.
    private string? PopValid(Stack<string?> s)
    {
        while (s.Count > 0)
        {
            var p = s.Pop();
            if (p == null || VolumeFor(p) != null) return p;
        }
        return null;
    }

    private void GoBack()
    {
        if (_back.Count == 0) return;
        _forward.Push(_path);
        NavigateTo(PopValid(_back), addHistory: false);
    }

    private void GoForward()
    {
        if (_forward.Count == 0) return;
        _back.Push(_path);
        NavigateTo(PopValid(_forward), addHistory: false);
    }

    private void GoUp()
    {
        if (_path == null) return;
        var vol = CurrentVolume;
        NavigateTo(vol == null || _path == vol.MountPoint ? null : LinuxFileSystem.Parent(_path));
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_path != null) ApplyView();
    }

    private void HiddenToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowHidden = HiddenToggle.IsChecked == true;
        _settings.Save();
        if (_path != null) ApplyView(SelectedPaths());
    }

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not GridViewColumnHeader h || h.Tag is not string key) return;
        if (_sortKey == key) _sortDesc = !_sortDesc;
        else { _sortKey = key; _sortDesc = false; }
        ApplyView(SelectedPaths());
    }

    // ==================================================================================
    // Navigation tree
    // ==================================================================================

    private void RebuildTree()
    {
        _suppressTreeNav = true;
        NavTree.Items.Clear();
        var home = MakeTreeItem("\uE80F", "Home", "home");
        NavTree.Items.Add(home);
        foreach (var v in _dm?.Volumes ?? Enumerable.Empty<MountedVolume>())
        {
            var item = MakeTreeItem(v.Icon, v.DisplayName, v.MountPoint);
            item.Items.Add(new TreeViewItem { Header = "Loading…", Tag = null });
            item.Expanded += TreeItem_Expanded;
            item.IsExpanded = false;
            var eject = new MenuItem { Header = "Unmount" };
            eject.Click += async (_, _) => await EjectAsync(v.Owner);
            var cm = new ContextMenu();
            cm.Items.Add(eject);
            item.ContextMenu = cm;
            NavTree.Items.Add(item);
        }
        _suppressTreeNav = false;
        SyncTreeSelection();
    }

    private TreeViewItem MakeTreeItem(string glyph, string text, string? tag)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph == "folder")
            sp.Children.Add(new Image { Source = ShellIcons.Folder, Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) });
        else
            sp.Children.Add(new TextBlock { Text = glyph, Style = (Style)FindResource("Glyph"), Margin = new Thickness(0, 0, 8, 0) });
        sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return new TreeViewItem { Header = sp, Tag = tag, Padding = new Thickness(2, 3, 2, 3) };
    }

    private async void TreeItem_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem item || item.Tag is not string path || path == "home") return;
        if (item.Items.Count != 1 || item.Items[0] is not TreeViewItem { Tag: null }) return;
        if (_fs == null) return;
        try
        {
            var subs = await _fs.ListSubfoldersAsync(path);
            item.Items.Clear();
            foreach (var s in subs)
            {
                if (s.StartsWith('.') && HiddenToggle.IsChecked != true) continue;
                var child = MakeTreeItem("folder", s, LinuxFileSystem.Combine(path, s));
                child.Items.Add(new TreeViewItem { Header = "Loading…", Tag = null });
                child.Expanded += TreeItem_Expanded;
                item.Items.Add(child);
            }
        }
        catch { item.Items.Clear(); }
    }

    private static TreeViewItem? FindTreeItem(ItemsControl parent, string path)
    {
        foreach (var o in parent.Items)
        {
            if (o is not TreeViewItem it || it.Tag is not string tag || tag == "home") continue;
            if (tag == path) return it;
            if (path.StartsWith(tag + "/", StringComparison.Ordinal) && FindTreeItem(it, path) is { } found) return found;
        }
        return null;
    }

    /// <summary>Keeps an already-loaded tree node in step with the folder list (after create/rename/delete).</summary>
    private void SyncTreeChildren(string path, List<string> folders)
    {
        var node = FindTreeItem(NavTree, path);
        if (node == null || node.Items.Count == 1 && node.Items[0] is TreeViewItem { Tag: null }) return; // not loaded yet
        if (HiddenToggle.IsChecked != true) folders = folders.Where(f => !f.StartsWith('.')).ToList();
        var existing = node.Items.OfType<TreeViewItem>().Select(i => LinuxFileSystem.NameOf((string)i.Tag)).ToList();
        folders.Sort(StringComparer.OrdinalIgnoreCase);
        if (existing.SequenceEqual(folders)) return;
        _suppressTreeNav = true;
        try
        {
            foreach (var stale in node.Items.OfType<TreeViewItem>().Where(i => !folders.Contains(LinuxFileSystem.NameOf((string)i.Tag))).ToList())
                node.Items.Remove(stale);
            for (int i = 0; i < folders.Count; i++)
            {
                var have = node.Items.OfType<TreeViewItem>().FirstOrDefault(t => LinuxFileSystem.NameOf((string)t.Tag) == folders[i]);
                if (have != null) continue;
                var child = MakeTreeItem("folder", folders[i], LinuxFileSystem.Combine(path, folders[i]));
                child.Items.Add(new TreeViewItem { Header = "Loading…", Tag = null });
                child.Expanded += TreeItem_Expanded;
                node.Items.Insert(Math.Min(i, node.Items.Count), child);
            }
        }
        finally { _suppressTreeNav = false; }
    }

    private void NavTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressTreeNav || e.NewValue is not TreeViewItem { Tag: string tag }) return;
        var target = tag == "home" ? null : tag;
        if (target != _path) NavigateTo(target);
    }

    private void SyncTreeSelection()
    {
        _suppressTreeNav = true;
        try
        {
            var tag = _path == null ? "home" : CurrentVolume?.MountPoint;
            foreach (TreeViewItem it in NavTree.Items)
            {
                if ((string?)it.Tag == tag && _path == (tag == "home" ? null : tag)) { it.IsSelected = true; return; }
            }
            if (NavTree.SelectedItem is TreeViewItem sel && (string?)sel.Tag != (_path ?? "home")) sel.IsSelected = false;
        }
        finally { _suppressTreeNav = false; }
    }

    // ==================================================================================
    // File list interaction
    // ==================================================================================

    private List<FsEntry> Selected => FileList.SelectedItems.Cast<FsEntry>().ToList();
    private List<string> SelectedPaths() => Selected.Select(e => e.FullPath).ToList();

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectionButtons();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_path == null) return;
        var items = (FileList.ItemsSource as IList<FsEntry>)?.Count ?? 0;
        var sel = Selected;
        var text = $"{items} item{(items == 1 ? "" : "s")}";
        if (sel.Count > 0)
        {
            text += $"   ·   {sel.Count} selected";
            var files = sel.Where(s => !s.IsDirectory).ToList();
            if (files.Count > 0) text += $"  {Format.Size(files.Sum(f => f.Size))}";
        }
        var vol = CurrentVolume;
        if (vol != null) text += $"   ·   {vol.DisplayName} ({vol.FsType}{(vol.ReadOnly ? ", read-only" : "")}) {vol.SpaceText}";
        Status(text);
    }

    private void FileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<ListViewItem>(d) is { DataContext: FsEntry en })
            _ = OpenEntryAsync(en);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Selected.FirstOrDefault() is { } en) _ = OpenEntryAsync(en);
    }

    private async Task OpenEntryAsync(FsEntry en)
    {
        if (en.IsDirectory) { await NavigateAsync(en.FullPath); return; }
        if (_fs == null) return;
        if (!en.IsRegular) { ShowError($"\"{en.Name}\" is a {en.TypeName.ToLowerInvariant()} and cannot be opened."); return; }
        if (en.Size > 1L << 30 && !Ask($"\"{en.Name}\" is {Format.Size(en.Size)}. It has to be copied to a temporary folder to open it. Continue?"))
            return;
        string? winFile = null;
        await RunBusy($"Opening {en.Name}…", async ct => winFile = await _fs.ExportToTempAsync(en.FullPath, ct));
        if (winFile == null) return;
        try
        {
            Process.Start(new ProcessStartInfo(winFile) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            Process.Start(new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {winFile}"));
        }
        if (CanWrite) WatchForChanges(winFile, en.FullPath);
    }

    /// <summary>Files opened from a writable volume are synced back when the Windows app saves them.</summary>
    private void WatchForChanges(string winFile, string linuxPath)
    {
        var w = new FileSystemWatcher(Path.GetDirectoryName(winFile)!, Path.GetFileName(winFile))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            if (_fs == null || VolumeFor(linuxPath) == null) return;
            try
            {
                await _fs.WriteBackAsync(winFile, linuxPath);
                Status($"Saved changes to {LinuxFileSystem.NameOf(linuxPath)} on the Linux volume");
                if (_path == LinuxFileSystem.Parent(linuxPath)) await ReloadAsync(SelectedPaths());
            }
            catch (Exception ex) { ShowError("Could not save changes back:\n" + ex.Message); }
        };
        FileSystemEventHandler h = (_, _) => Dispatcher.InvokeAsync(() => { timer.Stop(); timer.Start(); });
        w.Changed += h;
        w.Created += h;
        w.Renamed += (_, _) => Dispatcher.InvokeAsync(() => { timer.Stop(); timer.Start(); });
        w.EnableRaisingEvents = true;
        _openFiles[winFile] = (linuxPath, w, timer);
    }

    private void CloseOpenFilesUnder(AttachedDevice dev)
    {
        foreach (var kv in _openFiles.ToList())
        {
            if (dev.Volumes.Any(v => kv.Value.linuxPath.StartsWith(v.MountPoint + "/", StringComparison.Ordinal)))
            {
                kv.Value.watcher.Dispose();
                kv.Value.timer.Stop();
                _openFiles.Remove(kv.Key);
            }
        }
    }

    private void FileList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var cm = FileList.ContextMenu;
        var sel = Selected.Count;
        var rw = CanWrite;
        foreach (var item in cm.Items.OfType<MenuItem>())
        {
            item.IsEnabled = (item.Header as string) switch
            {
                "Open" => sel == 1,
                "Copy to Windows…" or "Copy" => sel > 0,
                "Cut" or "Delete" => sel > 0 && rw,
                "Rename" => sel == 1 && rw,
                "Properties" => sel == 1,
                "Paste" or "New folder" or "New text file" => rw,
                _ => true,
            };
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (AddressBox.IsKeyboardFocused || SearchBox.IsKeyboardFocused && e.Key is not (Key.F5 or Key.Escape)) return;
        if (_busy) { e.Handled = true; return; }
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var inList = _path != null;
        switch (key)
        {
            case Key.Left when alt: GoBack(); break;
            case Key.Right when alt: GoForward(); break;
            case Key.Up when alt: GoUp(); break;
            case Key.Back when inList && FileList.IsKeyboardFocusWithin: GoUp(); break;
            case Key.F5: _ = RefreshAllAsync(); break;
            case Key.L when ctrl: Address_MouseUp(this, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)); break;
            case Key.F when ctrl: SearchBox.Focus(); break;
            case Key.Escape when SearchBox.IsKeyboardFocused: SearchBox.Text = ""; FileList.Focus(); break;
            case Key.Enter when alt && inList: Properties_Click(this, e); break;
            case Key.Enter when inList && FileList.IsKeyboardFocusWithin && Selected.Count >= 1:
                if (Selected.Count == 1) _ = OpenEntryAsync(Selected[0]);
                break;
            case Key.F2 when inList: Rename_Click(this, e); break;
            case Key.Delete when inList && FileList.IsKeyboardFocusWithin: Delete_Click(this, e); break;
            case Key.C when ctrl && inList && FileList.IsKeyboardFocusWithin: Copy_Click(this, e); break;
            case Key.X when ctrl && inList && FileList.IsKeyboardFocusWithin: Cut_Click(this, e); break;
            case Key.V when ctrl && inList: Paste_Click(this, e); break;
            case Key.A when ctrl && inList && FileList.IsKeyboardFocusWithin: FileList.SelectAll(); break;
            case Key.N when ctrl && shift && inList: NewFolder_Click(this, e); break;
            default: return;
        }
        e.Handled = true;
    }

    // ==================================================================================
    // Commands
    // ==================================================================================

    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_fs == null || _path == null || !CanWrite) return;
        var name = InputDialog.Show(this, "New folder", "Folder name:", UniqueName("New folder"));
        if (name == null) return;
        string? created = null;
        await RunBusy("Creating folder…", async _ => created = await _fs.CreateFolderAsync(_path, name), cancellable: false);
        if (created != null) await ReloadAsync(new[] { created });
    }

    private async void NewFile_Click(object sender, RoutedEventArgs e)
    {
        if (_fs == null || _path == null || !CanWrite) return;
        var name = InputDialog.Show(this, "New text file", "File name:", UniqueName("New text file.txt"), selectStem: true);
        if (name == null) return;
        string? created = null;
        await RunBusy("Creating file…", async _ => created = await _fs.CreateFileAsync(_path, name), cancellable: false);
        if (created != null) await ReloadAsync(new[] { created });
    }

    private string UniqueName(string name)
    {
        var names = _entries.Select(x => x.Name).ToHashSet();
        if (!names.Contains(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 2; ; i++)
        {
            var n = $"{stem} ({i}){ext}";
            if (!names.Contains(n)) return n;
        }
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_fs == null || !CanWrite || Selected.Count != 1) return;
        var en = Selected[0];
        var name = InputDialog.Show(this, "Rename", "New name:", en.Name, selectStem: !en.IsDirectory);
        if (name == null || name == en.Name) return;
        string? renamed = null;
        await RunBusy("Renaming…", async _ => renamed = await _fs.RenameAsync(en.FullPath, name), cancellable: false);
        if (renamed != null) await ReloadAsync(new[] { renamed });
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_fs == null || !CanWrite) return;
        var sel = Selected;
        if (sel.Count == 0) return;
        var what = sel.Count == 1 ? $"\"{sel[0].Name}\"" : $"these {sel.Count} items";
        if (!Ask($"Permanently delete {what}?\n\nLinux volumes have no Recycle Bin. This cannot be undone.", MessageBoxImage.Warning))
            return;
        await RunBusy($"Deleting {sel.Count} item(s)…", ct => _fs.DeleteAsync(sel.Select(s => s.FullPath).ToList(), ct));
        await ReloadAsync();
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => SetClip(cut: false);
    private void Cut_Click(object sender, RoutedEventArgs e) { if (CanWrite) SetClip(cut: true); }

    private void SetClip(bool cut)
    {
        var paths = SelectedPaths();
        if (paths.Count == 0) return;
        _clip = paths;
        _clipCut = cut;
        try
        {
            var data = new DataObject();
            data.SetData(ClipFormat, string.Join("\n", paths));
            Clipboard.SetDataObject(data, copy: true);
        }
        catch { /* clipboard busy */ }
        Status($"{paths.Count} item(s) {(cut ? "cut" : "copied")}. Paste in a folder on a Linux volume.");
    }

    private async void Paste_Click(object sender, RoutedEventArgs e)
    {
        if (_fs == null || _path == null || !CanWrite) return;
        bool ours = false;
        string[]? winFiles = null;
        try
        {
            ours = Clipboard.ContainsData(ClipFormat);
            if (!ours && Clipboard.ContainsFileDropList())
                winFiles = Clipboard.GetFileDropList().Cast<string>().ToArray();
        }
        catch { ours = _clip.Count > 0; }

        if (ours && _clip.Count > 0)
        {
            var src = _clip.ToList();
            var move = _clipCut;
            var mode = await AskConflictsAsync(src.Where(s => LinuxFileSystem.Parent(s) != _path).Select(LinuxFileSystem.NameOf));
            if (mode == null) return;
            var ok = await RunBusy($"{(move ? "Moving" : "Copying")} {src.Count} item(s)…",
                ct => _fs.CopyWithinAsync(src, _path, move, mode.Value, ct));
            if (move && ok) { _clip.Clear(); try { Clipboard.Clear(); } catch { } }
            await ReloadAsync(src.Select(s => LinuxFileSystem.Combine(_path, LinuxFileSystem.NameOf(s))));
        }
        else if (winFiles is { Length: > 0 })
        {
            await ImportAsync(winFiles);
        }
    }

    private async Task<ConflictMode?> AskConflictsAsync(IEnumerable<string> names)
    {
        if (_fs == null || _path == null) return null;
        var list = names.ToList();
        if (list.Count == 0) return ConflictMode.Replace;
        var conflicts = await _fs.FindConflictsAsync(list, _path);
        if (conflicts.Count == 0) return ConflictMode.Replace;
        var shown = string.Join("\n", conflicts.Take(8).Select(c => "  • " + c)) + (conflicts.Count > 8 ? $"\n  … and {conflicts.Count - 8} more" : "");
        var r = MessageBox.Show(this,
            $"The destination already has {conflicts.Count} item(s) with the same name:\n{shown}\n\n" +
            "Yes = replace them (folders are merged)\nNo = skip them\nCancel = do nothing",
            "Replace or skip files", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return r switch { MessageBoxResult.Yes => ConflictMode.Replace, MessageBoxResult.No => ConflictMode.Skip, _ => null };
    }

    private void ImportMenu_Click(object sender, RoutedEventArgs e) => OpenButtonMenu((Button)sender);

    private async void ImportFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_path == null || !CanWrite) return;
        var dlg = new OpenFileDialog { Title = "Add files to the Linux volume", Multiselect = true };
        if (dlg.ShowDialog(this) == true) await ImportAsync(dlg.FileNames);
    }

    private async void ImportFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_path == null || !CanWrite) return;
        var dlg = new OpenFolderDialog { Title = "Add folders to the Linux volume", Multiselect = true };
        if (dlg.ShowDialog(this) == true) await ImportAsync(dlg.FolderNames);
    }

    private async Task ImportAsync(IReadOnlyList<string> winPaths)
    {
        if (_fs == null || _path == null || !CanWrite || winPaths.Count == 0) return;
        var dest = _path;
        var mode = await AskConflictsAsync(winPaths.Select(p => Path.GetFileName(p.TrimEnd('\\'))));
        if (mode == null) return;
        long bytes = 0;
        try { bytes = winPaths.Sum(p => File.Exists(p) ? new FileInfo(p).Length : 0); } catch { }
        var vol = CurrentVolume;
        if (vol != null && bytes > 0 && vol.Size > 0 && bytes > vol.Free)
        {
            ShowError($"Not enough free space: {Format.Size(bytes)} needed, {Format.Size(vol.Free)} free.");
            return;
        }
        var ok = await RunBusy($"Copying {winPaths.Count} item(s) to {LinuxFileSystem.NameOf(dest)}…",
            ct => _fs.ImportAsync(winPaths, dest, mode.Value, ct));
        if (_path == dest) await ReloadAsync(winPaths.Select(p => LinuxFileSystem.Combine(dest, Path.GetFileName(p.TrimEnd('\\')))));
        if (ok) Status($"Copied {winPaths.Count} item(s) from Windows");
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_fs == null) return;
        var sel = SelectedPaths();
        if (sel.Count == 0) return;
        var dlg = new OpenFolderDialog { Title = "Copy to Windows folder" };
        if (dlg.ShowDialog(this) != true) return;
        var dest = dlg.FolderName;
        var ok = await RunBusy($"Copying {sel.Count} item(s) to {dest}…", ct => _fs.ExportAsync(sel, dest, ct));
        if (ok)
        {
            Status($"Copied {sel.Count} item(s) to {dest}");
            if (Ask($"Copied {sel.Count} item(s) to:\n{dest}\n\nOpen that folder?", MessageBoxImage.Information))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dest}\"") { UseShellExecute = true });
        }
    }

    private async void Properties_Click(object sender, RoutedEventArgs e)
    {
        if (_fs == null || Selected.Count != 1) return;
        var en = Selected[0];
        var changed = await PropertiesDialog.ShowAsync(this, _fs, en, CanWrite);
        if (changed) await ReloadAsync(new[] { en.FullPath });
    }

    private void OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (_dm == null || _path == null) return;
        var unc = $@"\\wsl.localhost\{_dm.Distro}{_path.Replace('/', '\\')}";
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{unc}\"") { UseShellExecute = true });
    }

    // ---- Drag & drop from Windows Explorer ----

    private void FileList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && _path != null && CanWrite ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void FileList_Drop(object sender, DragEventArgs e)
    {
        if (_busy || _path == null || !CanWrite || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        // Dropping on a folder row copies into that folder
        if (e.OriginalSource is DependencyObject d && FindParent<ListViewItem>(d) is { DataContext: FsEntry { IsDirectory: true } target })
        {
            await NavigateAsync(target.FullPath);
        }
        await ImportAsync(files);
    }

    // ==================================================================================
    // Close
    // ==================================================================================

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingConfirmed || _dm == null || _dm.Devices.Count == 0)
        {
            Cleanup();
            return;
        }
        e.Cancel = true;
        if (_busy) return;
        if (await UnmountAllAsync())
        {
            _closingConfirmed = true;
            Cleanup();
            Close();
        }
    }

    private void Cleanup()
    {
        foreach (var f in _openFiles.Values) { f.watcher.Dispose(); f.timer.Stop(); }
        _openFiles.Clear();
        try { _dm?.Dispose(); } catch { }
        _dm = null;
        try { Directory.Delete(Path.Combine(Path.GetTempPath(), "LinuxFsExplorer", "open"), true); } catch { }
    }

    // ==================================================================================
    // Helpers
    // ==================================================================================

    private async Task<bool> RunBusy(string text, Func<CancellationToken, Task> work, bool cancellable = true,
        bool handleErrors = true, Func<Exception, Task<bool>>? onError = null)
    {
        if (_busy) return false;
        _busy = true;
        _busyCts = new CancellationTokenSource();
        BusyText.Text = text;
        BusyDetail.Text = "";
        BusyCancel.Visibility = cancellable ? Visibility.Visible : Visibility.Collapsed;
        var showTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        showTimer.Tick += (_, _) => { showTimer.Stop(); BusyOverlay.Visibility = Visibility.Visible; };
        showTimer.Start();
        Exception? error = null;
        try
        {
            await work(_busyCts.Token);
        }
        catch (OperationCanceledException)
        {
            Status("Cancelled");
            return false;
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            showTimer.Stop();
            BusyOverlay.Visibility = Visibility.Collapsed;
            _busy = false;
            _busyCts.Dispose();
            _busyCts = null;
            UpdateChrome();
        }
        if (error == null) return true;
        if (onError != null) return await onError(error);
        if (handleErrors) ShowError(error.Message);
        return false;
    }

    private void BusyProgress(string s) => BusyDetail.Text = s;

    private void BusyCancel_Click(object sender, RoutedEventArgs e) => _busyCts?.Cancel();

    private static void OpenButtonMenu(Button b)
    {
        if (b.ContextMenu == null) return;
        b.ContextMenu.PlacementTarget = b;
        b.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        b.ContextMenu.IsOpen = true;
    }

    private void Status(string s) => StatusText.Text = s;

    private void ShowError(string message) =>
        MessageBox.Show(this, message, "GUI Linux Filesystem Explorer for Windows", MessageBoxButton.OK, MessageBoxImage.Error);

    private void ShowInfo(string message) =>
        MessageBox.Show(this, message, "GUI Linux Filesystem Explorer for Windows", MessageBoxButton.OK, MessageBoxImage.Information);

    private bool Ask(string message, MessageBoxImage icon = MessageBoxImage.Question) =>
        MessageBox.Show(this, message, "GUI Linux Filesystem Explorer for Windows", MessageBoxButton.YesNo, icon) == MessageBoxResult.Yes;

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T)
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    /// <summary>Explorer-like "natural" ordering: file2 &lt; file10.</summary>
    private sealed class NaturalComparer : IComparer<object>
    {
        [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string a, string b);
        public int Compare(object? x, object? y) => StrCmpLogicalW(x?.ToString() ?? "", y?.ToString() ?? "");
    }
}
