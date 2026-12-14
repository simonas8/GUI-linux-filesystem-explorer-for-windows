using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LinuxFsExplorer.Core;
using LinuxFsExplorer.Core.Clone;
using LinuxFsExplorer.Dialogs;

namespace LinuxFsExplorer;

/// <summary>
/// Drives the real clone window through its own controls:
/// LinuxFsExplorer.exe --selftest-clone-window source.img target.img folder [language]
/// Saves a picture of each state to the folder, and clones source.img to target.img at the end.
/// With "windows" as the source, it chooses the disk Windows is running from (needs administrator rights, not WSL).
/// </summary>
internal static class CloneWindowTest
{
    public static async Task<int> RunAsync(string source, string target, string folder, string language)
    {
        Loc.SetLanguage(language);
        var log = new List<string>();
        var failures = 0;
        void Check(bool ok, string what)
        {
            log.Add((ok ? "ok    " : "FAIL  ") + what);
            if (!ok) failures++;
        }
        DeviceManager? dm = null;
        CloneWindow? w = null;
        try
        {
            if (source == "windows")
            {
                w = await WindowsDiskAsync(target, folder, language, Check);
                return failures == 0 ? 0 : 1;
            }
            dm = await DeviceManager.StartAsync(Wsl.GetDistros().First().Name);
            w = new CloneWindow(dm, Array.Empty<WinDisk>(), null, _ => Task.FromResult(true)) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 40, Top = 40 };
            w.Show();
            await Task.Delay(500);
            var start = Field<Button>(w, "_start");
            var message = Field<TextBlock>(w, "_message");
            Check(!start.IsEnabled, "Start is off until both sides are chosen");
            Picture(w, folder, language + "-1-empty.png");

            Choose(w, "_sourceBox", source);
            await Until(() => Plan(w) != null || message.Text.Length > 0 && !message.Text.EndsWith('…'));
            Check(Plan(w) != null, "source read: " + message.Text);
            Check(!start.IsEnabled, "Start is still off without a target");
            Picture(w, folder, language + "-2-source.png");

            Choose(w, "_targetBox", target);
            var plan = Plan(w)!;
            Check(start.IsEnabled, "Start is on once both are chosen");
            await Type(Field<TextBox>(w, "_imageSize"), "3 GB");
            Check(plan.TargetLength == 3L << 30, "image size 3 GB accepted");
            CompressionChoices(w, target, plan, Check);
            Picture(w, folder, language + "-2b-compressed.png");
            Field<ComboBox>(w, "_compressionBox").SelectedIndex = 0;
            Check(TargetName(w) == target, "back to no compression: " + Path.GetFileName(TargetName(w)));
            await Type(Field<TextBox>(w, "_imageSize"), "3 GB");
            Check(plan.TargetLength == 3L << 30, "image size 3 GB accepted again");

            // Every growable volume: ask for too much, then nonsense, then something sensible.
            var boxes = Controls<TextBox>(w).Where(b => b != Field<TextBox>(w, "_imageSize")).ToList();
            var growable = plan.Volumes.Where(v => v.CanGrow).ToList();
            Check(boxes.Count == growable.Count, $"{boxes.Count} size boxes for {growable.Count} growable volumes");
            for (int i = 0; i < boxes.Count; i++)
            {
                var v = growable[i];
                var max = plan.MaxLength(v);
                await Type(boxes[i], "9999 GB");
                Check(v.NewLength == max && message.Text.Length > 0, $"#{v.Number}: 9999 GB limited to {max >> 20} MiB, says: {message.Text}");
                if (i == 0) Picture(w, folder, language + "-3-too-large.png");
                Check(plan.Spare < ClonePlan.MiB && growable.Where(o => o != v).All(o => plan.MaxLength(o) == o.NewLength), $"#{v.Number}: nothing left for the others");
                await Type(boxes[i], "abc");
                Check(v.NewLength == max, $"#{v.Number}: text that is no size changes nothing");
                await Type(boxes[i], "1 MB");
                Check(v.NewLength == v.Length, $"#{v.Number}: cannot shrink, says: {message.Text}");
            }
            await Type(boxes[0], "0,35");
            Check(Math.Abs(growable[0].NewLength - 0.35 * (1 << 30)) <= ClonePlan.MiB, $"decimal comma: {growable[0].NewLength >> 20} MiB");
            // The last row's slider to the middle, the one before it to the maximum.
            var sliders = Controls<Slider>(w).ToList();
            sliders[^1].Value = (sliders[^1].Minimum + sliders[^1].Maximum) / 2;
            Check(growable[^1].IsGrown, $"slider sets #{growable[^1].Number} to {growable[^1].NewLength >> 20} MiB");
            if (boxes.Count > 1)
            {
                Click(Controls<Button>(w).Where(b => Equals(b.Content, Loc.T("Max"))).ElementAt(boxes.Count - 2));
                await Task.Delay(100);
                Check(plan.Spare < ClonePlan.MiB, "Max uses the rest");
            }
            Check(plan.Volumes[^1].NewOffset + plan.Volumes[^1].NewLength <= plan.TargetLength, "the layout fits the target");
            log.Add("erase prompt would say:\n" + CloneWindow.SizeSummary(plan));
            message.Text = "";
            Picture(w, folder, language + "-4-sizes.png");

            Click(start);
            await Task.Delay(400);
            Picture(w, folder, language + "-5-running.png");
            await Until(() => File.Exists(target) && !Controls<ProgressBar>(w).Any(p => p.IsVisible), 180);
            await Task.Delay(300);
            Check(File.Exists(target) && message.Text.StartsWith(Loc.T("Cloning finished. The copy was read back and matches the source."), StringComparison.Ordinal), "finished: " + message.Text);
            Check(!start.IsEnabled, "Start is off after success");
            Picture(w, folder, language + "-6-done.png");
            foreach (var v in plan.Volumes) log.Add($"  #{v.Number} -> offset={v.NewOffset} length={v.NewLength}");

            // Once more in every format; then the compressed image as the source, and back to a plain one.
            foreach (var ext in new[] { ".xz", ".gz", ".zst" })
            {
                w.Close();
                w = new CloneWindow(dm, Array.Empty<WinDisk>(), null, _ => Task.FromResult(true)) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 40, Top = 40 };
                w.Show();
                Choose(w, "_sourceBox", source);
                await Until(() => Plan(w) != null);
                Choose(w, "_targetBox", target + ext);
                Check(Field<ComboBox>(w, "_compressionBox").SelectedIndex == (int)ImageCompressionInfo.FromName(ext), "the compression follows the name: " + ext);
                await RunAndMeasure(target + ext);
                Check(Field<TextBlock>(w, "_message").Text.Contains('%'), "compressed: " + Field<TextBlock>(w, "_message").Text);
                if (ext == ".zst") Picture(w, folder, language + "-7-compressed-done.png");
                w.Close();
                w = new CloneWindow(dm, Array.Empty<WinDisk>(), null, _ => Task.FromResult(true)) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 40, Top = 40 };
                w.Show();
                var memory = CloneSelfTest.PrivateMemory();
                Choose(w, "_sourceBox", target + ext);
                await Until(() => Plan(w) != null);
                var kept = (CloneSelfTest.PrivateMemory() - memory) >> 20;
                Check(kept < 64, $"memory kept after choosing a {ext} source: {kept} MB");
                Choose(w, "_targetBox", target + "-back.img");
                Check(Plan(w)!.Volumes.Select(v => (v.Number, v.Length, v.CanGrow)).SequenceEqual(plan.Volumes.Select(v => (v.Number, v.Length, v.CanGrow))), "the compressed image has the same volumes");
                if (ext == ".zst")
                {
                    await Type(Field<TextBox>(w, "_imageSize"), "3 GB");
                    Check(Controls<Slider>(w).All(s => s.IsEnabled), "its volumes can be enlarged");
                    Picture(w, folder, language + "-8-restore.png");
                }
                await RunAndMeasure(target + "-back.img");
                File.Delete(target + "-back.img");
            }

            async Task RunAndMeasure(string file)
            {
                var memory = CloneSelfTest.PrivateMemory();
                Click(Field<Button>(w!, "_start"));
                await Until(() => File.Exists(file) && !Controls<ProgressBar>(w!).Any(p => p.IsVisible), 180);
                await Task.Delay(300);
                var kept = (CloneSelfTest.PrivateMemory() - memory) >> 20;
                Check(kept < 64, $"memory kept after the clone to {Path.GetExtension(file)}: {kept} MB");
            }
        }
        catch (Exception ex)
        {
            Check(false, ex.ToString());
        }
        finally
        {
            w?.Close();
            dm?.Dispose();
            log.Add(failures == 0 ? "WINDOW PASSED" : $"WINDOW FAILED ({failures})");
            await File.WriteAllLinesAsync(Path.Combine(folder, language + "-window.log"), log);
        }
        return failures == 0 ? 0 : 1;
    }

    private static async Task<CloneWindow> WindowsDiskAsync(string target, string folder, string language, Action<bool, string> check)
    {
        var disks = DiskEnumerator.GetDisks();
        var windows = disks.First(d => d.IsBoot);
        check(windows is { CanClone: true, CanCloneTo: false, CanAttach: false }, "the Windows disk can only be copied");
        var w = new CloneWindow(null, disks, windows, _ => Task.FromResult(true)) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 40, Top = 40 };
        w.Show();
        await Until(() => Plan(w) != null);
        await Task.Delay(300);
        var targets = Field<ComboBox>(w, "_targetBox");
        var message = Field<TextBlock>(w, "_message");
        check(!targets.Items.Cast<object>().Any(i => i.ToString()!.Contains(windows.FriendlyName + " · " + Format.Size(windows.Size))), "it is not offered as a target: " + string.Join(" | ", targets.Items.Cast<object>()));
        check(message.Text.Length > 0, "says: " + message.Text);
        Picture(w, folder, language + "-w1-source.png");

        var plan = Plan(w)!;
        var c = plan.Volumes.Where(v => v.Fs == "ntfs").MaxBy(v => v.Length)!;
        if (disks.Any(d => d.CanCloneTo && d.Size > windows.Size))
        {
            targets.SelectedIndex = Enumerable.Range(0, targets.Items.Count).First(i => disks.Any(d => d.CanCloneTo && d.Size > windows.Size && targets.Items[i].ToString()!.Contains(Format.Size(d.Size))));
            await Task.Delay(100);
            check(plan.MaxLength(c) > c.Length, $"Windows can be enlarged on a disk, from {c.Length >> 20} to {plan.MaxLength(c) >> 20} MiB");
            plan.SetLength(c, long.MaxValue);
            typeof(CloneWindow).GetMethod("Refresh", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, null);
            Picture(w, folder, language + "-w2-disk.png");
        }
        Choose(w, "_targetBox", target);
        check(!c.IsGrown && plan.MaxLength(c) == c.Length, "in an image it keeps its size");
        Picture(w, folder, language + "-w3-image.png");
        var notes = CloneWindow.LiveNotes(windows, plan);
        check(true, "asks before starting: " + notes);
        if (notes.Length > 0) return w; // a message box would wait for an answer

        Click(Field<Button>(w, "_start"));
        await Task.Delay(4000);
        Picture(w, folder, language + "-w4-running.png");
        await Until(() => !Controls<ProgressBar>(w).Any(p => p.IsVisible), 900);
        check(File.Exists(target) && message.Text.StartsWith(Loc.T("Cloning finished. The copy was read back and matches the source."), StringComparison.Ordinal), "finished: " + message.Text);
        Picture(w, folder, language + "-w5-done.png");
        return w;
    }

    private static string TargetName(CloneWindow w) => ((string?)Field<ComboBox>(w, "_targetBox").ToolTip) ?? "";

    private static void CompressionChoices(CloneWindow w, string target, ClonePlan plan, Action<bool, string> check)
    {
        var box = Field<ComboBox>(w, "_compressionBox");
        var start = Field<Button>(w, "_start");
        check(box.SelectedIndex == 0, "no compression for a name ending in .img");
        var first = plan.Volumes.First(v => v.CanGrow);
        plan.SetLength(first, long.MaxValue);
        foreach (var (i, ext) in new[] { (3, ".xz"), (2, ".gz"), (1, ".zst") })
        {
            box.SelectedIndex = i;
            check(TargetName(w) == target + ext, "name: " + Path.GetFileName(TargetName(w)));
            check(Field<ComboBox>(w, "_targetBox").Items.Count == 2, "the old name is gone from the list");
            check(start.IsEnabled && plan.Volumes.All(v => !v.IsGrown && v.Shift == 0), "volumes keep their places: " + plan.TargetLength);
            check(Controls<Slider>(w).All(s => !s.IsEnabled), "sizes are locked");
        }
    }

    private static T Field<T>(object o, string name) =>
        (T)o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(o)!;

    private static ClonePlan? Plan(CloneWindow w) => Field<ClonePlan?>(w, "_plan");

    /// <summary>Selects an image file as if it had been picked in the file dialog.</summary>
    private static void Choose(CloneWindow w, string box, string path)
    {
        var type = typeof(CloneWindow).GetNestedType("Choice", BindingFlags.NonPublic)!;
        var combo = Field<ComboBox>(w, box);
        combo.Items.Insert(0, Activator.CreateInstance(type, null, path));
        combo.SelectedIndex = 0;
    }

    private static async Task Type(TextBox box, string text)
    {
        box.Text = text;
        box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box)!, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        await Task.Delay(50);
    }

    private static void Click(Button b) =>
        ((IInvokeProvider)new ButtonAutomationPeer(b).GetPattern(PatternInterface.Invoke)).Invoke();

    private static IEnumerable<T> Controls<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var x in Controls<T>(c)) yield return x;
        }
    }

    private static async Task Until(Func<bool> condition, int seconds = 30)
    {
        for (int i = 0; i < seconds * 20; i++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException();
    }

    private static void Picture(Window w, string folder, string name)
    {
        w.UpdateLayout();
        var content = (FrameworkElement)w.Content;
        var size = new Size(content.ActualWidth, content.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(w.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? w.Background ?? Brushes.White, null, new Rect(size));
            dc.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None }, null, new Rect(size));
        }
        var bitmap = new RenderTargetBitmap((int)(size.Width * 1.25), (int)(size.Height * 1.25), 120, 120, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        png.Save(file);
    }
}
