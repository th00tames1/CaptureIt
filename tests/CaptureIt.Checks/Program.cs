using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CaptureIt;
using CaptureIt.Models;
using CaptureIt.Services;

// Exercise the real WPF editor on its dispatcher, without startup hooks, screen grabs or clipboard access.
internal sealed class Checks : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        var folder = Directory.CreateTempSubdirectory("CaptureIt.Tests-");
        AppSettings.DataDirectory = folder.FullName;
        try
        {
            var app = new Checks();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.Resources.Source = new Uri("/CaptureIt;component/Resources/Theme.xaml", UriKind.Relative);
            return app.Run();
        }
        finally { folder.Delete(recursive: true); }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        try
        {
            var root = AppSettings.DataDirectory;
            App.Settings.SaveFolder = Path.Combine(root, "export");
            App.Settings.AlwaysCopyToClipboard = false;
            Loc.Apply("en");
            await CheckStorage(root);
            CheckFixedFrame();
            await CheckEditor(e.Args.FirstOrDefault());
            Console.WriteLine("All checks passed.");
            Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Shutdown(1);
        }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine($"PASS  {label}");
    }

    private static async Task Until(Func<bool> ready)
    {
        for (int i = 0; i < 300; i++)
        {
            if (ready()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Editor did not settle.");
    }

    private static BitmapSource Sample(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int p = (y * width + x) * 4;
            pixels[p] = (byte)(220 - y * 100 / height);
            pixels[p + 1] = (byte)(185 - x * 100 / width);
            pixels[p + 2] = 32;
            pixels[p + 3] = 255;
        }
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private static async Task CheckStorage(string root)
    {
        var file = Path.Combine(root, "original.png");
        File.WriteAllText(file, "original");
        try { FileStore.Replace(file, stream => { stream.WriteByte(1); throw new IOException(); }); }
        catch (IOException) { }
        Check(File.ReadAllText(file) == "original" && !Directory.EnumerateFiles(root, "*.tmp").Any(),
            "an interrupted write preserves the old file and removes the temporary file");
        Check(FileStore.HistoryPath(App.Settings.SaveFolder, file) == null, "history ignores external files");
        Check(!AppSettings.ValidPrefix(@"..\capture") && AppSettings.ValidPrefix("캡처"), "filename validation");
        Check(!HotkeyUtil.TryParse("Ctrl+A+B", out _, out _) &&
            HotkeyUtil.TryParse("Ctrl+Shift+S", out _, out _), "hotkey validation");

        var sample = Sample(9, 5);
        var dib = CaptureService.EncodeDib(sample);
        var pixels = new byte[180];
        sample.CopyPixels(pixels, 36, 0);
        Check(BitConverter.ToInt32(dib, 20) == 180 && Enumerable.Range(0, 5).All(y =>
            dib.AsSpan(40 + y * 36, 36).SequenceEqual(pixels.AsSpan((4 - y) * 36, 36))),
            "clipboard rows are bottom-up, including the middle row");
        var rows = Enumerable.Range(0, 5).Select(y => pixels[(36 * y)..(36 * (y + 1))]).ToList();
        var combined = await Task.Run(() => ScrollCaptureService.ComposeImage(rows, 9));
        var actual = new byte[pixels.Length];
        combined.CopyPixels(actual, 36, 0);
        Check(actual.SequenceEqual(pixels), "stitched image contains each row in order");
        var result = await ScrollCaptureService.RunAsync(new System.Drawing.Rectangle(0, 0, 100, 100),
            _ => throw new Exception(), () => true, () => throw new Exception());
        Check(result == null, "cancelled scroll stops before capture or input");
        var cancelled = await HistoryService.AddAsync(sample, () => true);
        Check(cancelled.item == null && HistoryService.Items.Count == 0, "cancelled capture is discarded");
        var (item, png) = await HistoryService.AddAsync(sample);
        Check(item != null && png != null, "new capture was stored");
        var export = App.Settings.ExportOptions();
        var files = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => export.Save(item!))));
        Check(files.Distinct().Count() == files.Length && files.All(f => File.ReadAllBytes(f).SequenceEqual(png!)),
            "simultaneous PNG exports are unique and byte-identical");
        foreach (var ext in new[] { "jpg", "bmp" })
        {
            var path = (export with { Format = ext }).Save(item!);
            using var stream = File.OpenRead(path);
            Check(BitmapFrame.Create(stream).PixelWidth == 9, $"{ext} export decodes");
        }
        Check(HistoryService.UpdateImage(item!, Sample(6, 3)), "commit edit");
        using (File.Open(item!.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(HistoryService.Restore(item, false) == null && HistoryService.CanUndo(item) &&
                !HistoryService.CanRedo(item) && item.Width == 6, "failed undo keeps both stacks unchanged");
        }
        Check(HistoryService.Restore(item, false)?.PixelWidth == 9 && item.Height == 5, "undo restores dimensions");
        Check(HistoryService.Restore(item, true)?.PixelWidth == 6 && item.Height == 3, "redo restores dimensions");
        HistoryService.Load();
        Check(HistoryService.Items.Single().Width == 6, "index round trip");
        HistoryService.Clear();
    }

    // Render just the viewfinder, never the user's screen. Every captured pixel must be
    // transparent in the overlay, even beside a grip or the almost-invisible resize strips.
    private static void CheckFixedFrame()
    {
        var main = new MainWindow();
        foreach (double scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
        {
            var window = new ViewfinderWindow(main);
            var root = (Grid)window.Content;
            window.Content = null;
            root.UseLayoutRounding = true;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
            var size = new Size(641, 403);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            size = window.SizeForCapture(801, 463, scale);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            var area = window.InnerArea;
            var offset = area.TranslatePoint(new Point(), root);
            int x = (int)Math.Round(offset.X * scale), y = (int)Math.Round(offset.Y * scale);
            int w = (int)Math.Round(area.ActualWidth * scale), h = (int)Math.Round(area.ActualHeight * scale);
            var overlay = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale),
                (int)Math.Ceiling(size.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            overlay.Render(root);
            var pixels = new byte[w * h * 4];
            overlay.CopyPixels(new Int32Rect(x, y, w, h), pixels, w * 4, 0);
            var count = pixels.Where((value, i) => i % 4 == 3 && value != 0).Count();
            var outline = new byte[4];
            overlay.CopyPixels(new Int32Rect(x - 2, y + h / 2, 1, 1), outline, 4, 0);
            Check(w == 801 && h == 463 && count == 0 && outline[3] == 255,
                $"fixed-size overlay at {scale:P0} has {count} nontransparent pixels inside {w}x{h}");
        }
    }

    private static async Task CheckEditor(string? preview)
    {
        var a = (await HistoryService.AddAsync(Sample(1200, 720))).item!;
        var b = (await HistoryService.AddAsync(Sample(200, 14000))).item!;
        var editor = new EditorWindow(new MainWindow())
        {
            WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false,
            ShowInTaskbar = false, Left = -20000, Top = -20000, Width = 970, Height = 650
        };
        editor.Show();
        editor.ShowItem(a);
        await Until(() => HistoryService.Pinned == a);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(Grid.GetRow(editor.OptionsBar) == 1, "toolbar wraps in a narrow editor");
        // A hosted desktop can cap native windows at its display width. Size the actual
        // toolbar independently and assert its layout, without assuming fixed font metrics.
        editor.Toolbar.Width = 1900;
        editor.ToolText.IsChecked = true;
        editor.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Console.WriteLine($"Toolbar {editor.Toolbar.ActualWidth}, drawing {editor.ToolStrip.ActualWidth}, " +
            $"options {editor.OptionStrip.ActualWidth}, save {editor.SaveStrip.ActualWidth}, row {Grid.GetRow(editor.OptionsBar)}");
        Check(Grid.GetRow(editor.OptionsBar) == 0 && editor.TextGroup.IsVisible && editor.BtnSave.IsVisible &&
            editor.OptionStrip.ActualWidth + editor.SaveStrip.ActualWidth <= editor.OptionsBar.ActualWidth,
            "wide toolbar shows font and save controls together");
        editor.ToolSelect.IsChecked = true;
        editor.Toolbar.ClearValue(FrameworkElement.WidthProperty);
        editor.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        editor.HistoryList.SelectedItem = b;
        editor.HistoryList.SelectedItem = a;
        await Task.Delay(200);
        Check(HistoryService.Pinned == a && editor.HistoryList.SelectedItem == a, "A-B-A selection is stable");

        var shape = new System.Windows.Shapes.Rectangle { Width = 80, Height = 64, Fill = Brushes.Red };
        Canvas.SetLeft(shape, 100);
        Canvas.SetTop(shape, 50);
        editor.DrawCanvas.Children.Add(shape);
        editor.RecordAdd(shape);
        using (File.Open(a.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            editor.HistoryList.SelectedItem = b;
            Check(editor.DrawCanvas.Children.Contains(shape) && editor.HistoryList.SelectedItem == a,
                "locked history file leaves the original selection and annotations intact");
        }
        Check(editor.FlattenPendingEdits(), "commit succeeds after releasing file lock");
        var pixel = new byte[4];
        a.LoadFull()!.CopyPixels(new Int32Rect(110, 60, 1, 1), pixel, 4, 0);
        Check(pixel[2] > 240 && pixel[1] < 10, "zoomed canvas exports at the original coordinates");
        editor.BtnSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => editor.TxtStatus.Text.StartsWith("Saved"));
        editor.BtnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!HistoryService.CanUndo(a) && HistoryService.CanRedo(a), "unchanged save adds no undo step");
        editor.BtnRedo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        editor.ShowItem(b);
        await Until(() => HistoryService.Pinned == b);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(editor.Scroller.ScrollableHeight == 0, "fit includes very long captures below 10% zoom");
        await Until(() => b.Thumbnail != null);
        Check(b.Thumbnail!.PixelHeight <= 120, "bounded thumbnail height");
        editor.HistoryToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(editor.HistoryPanel.Visibility == Visibility.Collapsed, "history collapses");
        editor.HistoryToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var bad = (await HistoryService.AddAsync(Sample(5, 4))).item!;
        FileStore.WriteBytes(bad.FilePath, "invalid"u8.ToArray());
        editor.ShowItem(bad);
        await Until(() => editor.LoadingPanel.Visibility != Visibility.Visible);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(HistoryService.Items.Contains(bad) && File.Exists(bad.FilePath) &&
            HistoryService.Pinned == b, "decode failure never deletes a capture");
        editor.BtnSaveAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => editor.BtnSaveAll.IsEnabled);
        Check(editor.TxtStatus.Text == Loc.F("Editor.Status.SavedAll", 2, 3), "batch reports skipped invalid PNG");
        HistoryService.Delete(bad);
        editor.ShowItem(a);
        await Until(() => HistoryService.Pinned == a);
        Loc.Apply("ko");
        Check(editor.HistoryToggle.Content as string == "목록 접기", "language switch updates history controls");
        if (preview != null)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var panel = (FrameworkElement)editor.Content;
            var render = new RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            render.Render(panel);
            CaptureService.SaveToFile(render, preview);
        }
        editor.Hide();
    }
}
