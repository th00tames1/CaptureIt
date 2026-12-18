namespace CaptureIt.Cross;

/// <summary>
/// 플랫폼별 화면 캡처. 결과는 PNG 파일 경로 (실패/취소 시 null).
/// macOS/Linux는 OS 네이티브 도구에 위임한다: Wayland·멀티모니터·권한 문제를
/// 가장 안정적으로 처리하는 방법이고, 영역 선택 UI도 OS 것을 그대로 쓴다.
/// </summary>
public static class ScreenGrab
{
    public enum Mode { Full, Region }

    public record Result(string? PngPath, string? Error);

    public static async Task<Result> CaptureAsync(Mode mode)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"captureit_{Guid.NewGuid():N}.png");
        Result? result = null;
        try
        {
            if (OperatingSystem.IsWindows()) result = CaptureWindows(mode, tmp);
            else if (OperatingSystem.IsMacOS()) result = await CaptureMacAsync(mode, tmp);
            else result = await CaptureLinuxAsync(mode, tmp);
            return result;
        }
        catch (Exception ex) { return new Result(null, ex.Message); }
        finally
        {
            if (result?.PngPath == null) try { File.Delete(tmp); } catch { }
        }
    }

    // ── Windows (개발/테스트용: 정식 Windows 배포판은 WPF 에디션) ──────────
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static Result CaptureWindows(Mode mode, string tmp)
    {
#pragma warning disable CA1416
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);   // SM_CXSCREEN/SM_CYSCREEN (주 모니터)
        using var bmp = new System.Drawing.Bitmap(w, h);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(0, 0, 0, 0, bmp.Size);
        bmp.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
#pragma warning restore CA1416
        // Region은 호출측에서 오버레이로 잘라낸다
        return new Result(tmp, null);
    }

    // ── macOS ──────────────────────────────────────────────────────────────
    private static async Task<Result> CaptureMacAsync(Mode mode, string tmp)
    {
        // -x: 소리 없음, -i: 네이티브 영역 선택 (Esc로 취소하면 파일이 안 생긴다)
        string[] args = mode == Mode.Region ? ["-i", "-x", "-t", "png", tmp] : ["-x", "-t", "png", tmp];
        var code = await NativeTool.RunAsync("/usr/sbin/screencapture", args);
        if (code == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0) return new Result(tmp, null);
        return new Result(null, code == 0 ? "cancelled" : "screencapture failed");
    }

    private static async Task<Result> CaptureLinuxAsync(Mode mode, string tmp)
    {
        bool region = mode == Mode.Region;
        (string exe, string[] args)[] candidates =
        [
            ("gnome-screenshot", region ? ["-a", "-f", tmp] : ["-f", tmp]),
            ("spectacle", [region ? "-r" : "-f", "-b", "-n", "-o", tmp]),
            ("grim", [tmp]),
            ("scrot", region ? ["-s", "-o", tmp] : ["-o", tmp]),
            ("import", region ? [tmp] : ["-window", "root", tmp])
        ];
        bool found = false;
        foreach (var (exe, args) in candidates)
        {
            if (!NativeTool.Exists(exe)) continue;
            int code;
            if (region && exe == "grim")
            {
                if (!NativeTool.Exists("slurp")) continue;
                // Keep the filename out of the shell program. Do not run grim after Esc.
                code = await NativeTool.RunAsync("/bin/sh",
                    ["-c", "area=$(slurp) && exec grim -g \"$area\" \"$1\"", "captureit", tmp]);
            }
            else code = await NativeTool.RunAsync(exe, args);
            found = true;
            if (code == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0) return new Result(tmp, null);
            if (region) return new Result(null, "cancelled");
            File.Delete(tmp);
        }
        return new Result(null, found ? "capture failed" : "no-tool");
    }
}
