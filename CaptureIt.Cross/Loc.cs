namespace CaptureIt.Cross;

/// <summary>가벼운 2개 언어(en/ko) 문자열 테이블.</summary>
public static class Loc
{
    public static string Language { get; set; } = "en";   // en | ko

    public static string Get(string key) =>
        Table.TryGetValue(key, out var pair) ? (Language == "ko" ? pair.ko : pair.en) : key;

    private static readonly Dictionary<string, (string en, string ko)> Table = new()
    {
        ["App.Title"] = ("CaptureIt", "CaptureIt"),
        ["Btn.Region"] = ("Region", "영역 캡처"),
        ["Btn.Full"] = ("Full screen", "전체 캡처"),
        ["Btn.Save"] = ("Save", "저장"),
        ["Btn.Copy"] = ("Copy", "복사"),
        ["Btn.Undo"] = ("Undo", "실행 취소"),
        ["Btn.Redo"] = ("Redo", "다시 실행"),
        ["Status.ReadFailed"] = ("Could not open the capture. Check the file and screen recording permissions.", "캡처를 열 수 없습니다. 파일과 화면 기록 권한을 확인하세요."),
        ["Status.WriteFailed"] = ("Could not save the capture. Check disk space and folder permissions.", "캡처를 저장하지 못했습니다. 디스크 공간과 폴더 권한을 확인하세요."),
        ["Btn.Delete"] = ("Delete", "삭제"),
        ["Btn.Folder"] = ("Folder", "폴더 열기"),
        ["Btn.Lang"] = ("한국어", "English"),
        ["Tool.Select"] = ("Select", "선택"),
        ["Tool.Pen"] = ("Pen", "펜"),
        ["Tool.Box"] = ("Box", "사각형"),
        ["Tool.Arrow"] = ("Arrow", "화살표"),
        ["Tool.Crop"] = ("Crop", "자르기"),
        ["History.Title"] = ("Recent captures", "최근 캡처"),
        ["Status.Ready"] = ("Ready. Choose a capture mode above.", "준비되었습니다. 위에서 캡처 방식을 선택하십시오."),
        ["Status.Saved"] = ("Saved: {0}", "저장 완료: {0}"),
        ["Status.Copied"] = ("Copied to clipboard", "클립보드에 복사되었습니다"),
        ["Status.CopyFailed"] = ("Could not copy the image. On Linux, check wl-clipboard or xclip.", "이미지 복사에 실패했습니다. Linux에서는 wl-clipboard 또는 xclip을 확인하세요."),
        ["Status.Captured"] = ("Captured {0}×{1}", "{0}×{1} 캡처 완료"),
        ["Status.CaptureFailed"] = ("Capture failed: no screenshot tool found. Install one of gnome-screenshot, spectacle, grim+slurp, scrot, or ImageMagick.", "캡처 실패: 스크린샷 도구를 찾을 수 없습니다. gnome-screenshot, spectacle, grim+slurp, scrot, ImageMagick 중 하나를 설치하십시오."),
        ["Status.Cancelled"] = ("Capture cancelled", "캡처가 취소되었습니다"),
        ["Status.Cropped"] = ("Cropped", "잘라내기 완료"),
        ["Overlay.Hint"] = ("Drag to select an area · Esc to cancel", "드래그하여 영역을 선택하십시오 · Esc 취소"),
        ["About"] = ("CaptureIt cross-platform edition · © 2026 Heechan Jeong · MIT License", "CaptureIt 크로스 플랫폼 에디션 · © 2026 Heechan Jeong · MIT 라이선스"),
    };

    public static string F(string key, params object[] args) => string.Format(Get(key), args);
}
