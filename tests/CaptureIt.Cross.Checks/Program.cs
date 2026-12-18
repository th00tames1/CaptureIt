using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CaptureIt.Cross;

internal static class Checks
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--input", var path])
        {
            using var input = new MemoryStream();
            Console.OpenStandardInput().CopyTo(input);
            return File.ReadAllBytes(path).SequenceEqual(input.ToArray()) ? 0 : 1;
        }

        var folder = Directory.CreateTempSubdirectory("CaptureIt.Cross.Tests-");
        try
        {
            Settings.Dir = folder.FullName;
            var source = Path.Combine(folder.FullName, "capture with ' spaces 한글.png");
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            using var bitmap = new RenderTargetBitmap(new PixelSize(640, 400));
            using (var ctx = bitmap.CreateDrawingContext()) ctx.FillRectangle(Brushes.White, new Rect(0, 0, 640, 400));
            bitmap.Save(source);
            Check(NativeTool.RunAsync(Environment.ProcessPath!, ["--input", source], 10000, source)
                .GetAwaiter().GetResult() == 0, "native tool arguments and binary stdin");

            var item = History.Add(source, 640, 400)!;
            Check(item != null && File.Exists(item.FilePath), "capture saved");
            var window = new MainWindow { Width = 980, Height = 600, ShowActivated = false,
                ShowInTaskbar = false, Position = new PixelPoint(-20000, -20000),
                WindowStartupLocation = WindowStartupLocation.Manual };
            window.Show();
            var canvas = window.Canvas;
            var box = new BoxAnn(Colors.Red, 6, new Rect(50, 50, 100, 80));
            window.AddAnnotation(box);
            window.BtnUndo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(canvas.Annotations.Count == 0 && window.BtnRedo.IsEnabled, "annotation undo");
            window.BtnRedo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(canvas.Annotations.Single() == box && !window.BtnRedo.IsEnabled, "annotation redo");
            canvas.CropPreview = new Rect(400, 300, 50, 50);
            using var png = new MemoryStream(canvas.ExportPng(new Rect(40, 40, 120, 100))!);
            using var crop = new Bitmap(png);
            Check(crop.PixelSize == new PixelSize(120, 100), "crop output dimensions");
            Check(IsRed(crop, 10, 25) && !IsRed(crop, 35, 25), "crop translates annotations into output coordinates");
            Check(canvas.CropPreview != null && canvas.Width == 640, "crop leaves live canvas intact");
            if (args.Length > 0)
            {
                canvas.CropPreview = null;
                var content = (Control)window.Content!;
                using var render = new RenderTargetBitmap(PixelSize.FromSize(content.Bounds.Size, 1));
                render.Render(content);
                render.Save(args[0]);
            }
            var thumb = item!.Thumb;
            if (OperatingSystem.IsWindows())
            {
                using var locked = File.Open(item.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                window.Close();
                Check(window.IsVisible && canvas.Annotations.Count == 1, "write failure keeps edits open");
            }
            window.Close();
            using var result = new Bitmap(item.FilePath);
            Check(IsRed(result, 50, 65), "closing the window commits annotations");
            Check(thumb != item.Thumb, "thumbnail refreshed after editing");
            return 0;
        }
        finally { folder.Delete(recursive: true); }
    }

    private static bool IsRed(Bitmap bitmap, int x, int y)
    {
        var pixel = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
        try
        {
            bitmap.CopyPixels(new PixelRect(x, y, 1, 1), pixel, 4, 4);
            var p = System.Runtime.InteropServices.Marshal.ReadInt32(pixel);
            return (p & 0xff00) < 0x1400 && Math.Max(p & 255, (p >> 16) & 255) > 230;
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(pixel); }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS  {name}");
    }
}
