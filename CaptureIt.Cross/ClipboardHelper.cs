namespace CaptureIt.Cross;

public static class ClipboardHelper
{
    public static async Task<bool> CopyImageAsync(string pngPath)
    {
        const int timeout = 15_000;
        try
        {
            if (OperatingSystem.IsWindows())
                return await NativeTool.RunAsync("powershell",
                    ["-NoProfile", "-STA", "-Command", "$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.Windows.Forms; " +
                     "$ms=New-Object IO.MemoryStream; [Console]::OpenStandardInput().CopyTo($ms); $ms.Position=0; " +
                     "$img=[System.Drawing.Image]::FromStream($ms); " +
                     "[System.Windows.Forms.Clipboard]::SetImage($img)"], timeout, pngPath) == 0;

            if (OperatingSystem.IsMacOS())
                return await NativeTool.RunAsync("/usr/bin/osascript",
                    ["-e", "on run argv", "-e", "set the clipboard to (read (POSIX file (item 1 of argv)) as «class PNGf»)",
                     "-e", "end run", pngPath], timeout) == 0;

            if (NativeTool.Exists("wl-copy") &&
                await NativeTool.RunAsync("wl-copy", ["--type", "image/png"], timeout, pngPath) == 0)
                return true;
            return NativeTool.Exists("xclip") &&
                await NativeTool.RunAsync("xclip", ["-selection", "clipboard", "-t", "image/png", "-i", pngPath], timeout) == 0;
        }
        catch { return false; }
    }
}
