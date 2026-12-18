using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace CaptureIt.Services;

/// <summary>캡처 목록의 한 항목. 원본 PNG는 히스토리 폴더에 보관된다.</summary>
public class HistoryItem : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public event PropertyChangedEventHandler? PropertyChanged;

    [System.Text.Json.Serialization.JsonIgnore]
    public string Caption => $"{Width}×{Height} · {CreatedAt:HH:mm}";

    private BitmapImage? _thumb;
    private bool _thumbLoading;
    private bool _thumbFailed;      // 실패 시 재시도 루프 방지 (Invalidate가 해제)
    private int _thumbVersion;      // 비행 중인 낡은 로드가 새 썸네일을 덮지 않게 하는 세대 토큰

    /// <summary>
    /// 목록 표시용 축소 썸네일. 큰 PNG(스크롤 캡처 등) 디코딩이 UI를 얼리지 않도록
    /// 백그라운드에서 로드하고 완료되면 PropertyChanged로 바인딩을 갱신한다.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public BitmapImage? Thumbnail
    {
        get
        {
            if (_thumb != null) return _thumb;
            if (!_thumbLoading && !_thumbFailed)
            {
                _thumbLoading = true;
                int version = _thumbVersion;
                _ = LoadThumbnailAsync(version);
            }
            return null;   // 로드 전에는 회색 자리 표시
        }
    }

    private async Task LoadThumbnailAsync(int version)
    {
        // Resume on the UI dispatcher so Invalidate cannot race publication of a stale image.
        var bmp = await Task.Run(() => LoadBitmap(decodeWidth: 220));
        if (version != _thumbVersion) return;
        _thumbLoading = false;
        _thumbFailed = bmp == null;
        _thumb = bmp;
        if (bmp != null) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
    }

    /// <summary>편집용 원본을 백그라운드에서 디코딩한다 (UI 스레드 프리즈 방지).</summary>
    public Task<BitmapSource?> LoadFullAsync() =>
        Task.Run<BitmapSource?>(() => LoadBitmap(decodeWidth: 0));

    /// <summary>편집용 원본 이미지 로드.</summary>
    public BitmapSource? LoadFull() => LoadBitmap(decodeWidth: 0);

    private BitmapImage? LoadBitmap(int decodeWidth)
    {
        try
        {
            // Atomically replaced PNGs stay readable through this handle. Avoid retaining the
            // full compressed PNG in a MemoryStream for each cached thumbnail.
            using var stream = HistoryService.OpenRead(FilePath);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.StreamSource = stream;
            if (decodeWidth > 0)
            {
                // Limit both axes without upscaling small captures or distorting the aspect ratio.
                if (Height > 120 && (double)Height * decodeWidth > (double)Width * 120)
                    bi.DecodePixelHeight = 120;
                else if (Width > decodeWidth || Width <= 0)
                    bi.DecodePixelWidth = decodeWidth;
            }
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    /// <summary>이미지 파일이 바뀐 뒤 썸네일·캡션을 다시 그리게 한다.</summary>
    public void Invalidate()
    {
        _thumbVersion++;            // 비행 중인 로드 결과를 무효화
        _thumb = null;
        _thumbLoading = false;
        _thumbFailed = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Caption)));
    }
}

/// <summary>
/// 캡처 목록(최근 캡처) 저장소.
/// 모든 캡처는 자동으로 여기에 쌓이고 언제든 다시 열어 편집할 수 있다.
/// </summary>
public static class HistoryService
{
    public const int MaxItems = 100;

    public static ObservableCollection<HistoryItem> Items { get; } = new();

    /// <summary>편집기에서 열어 둔 항목: 100장 초과 정리에서 제외해 편집 중 작업을 보호한다.</summary>
    public static HistoryItem? Pinned { get; set; }

    private static string Dir => Path.Combine(Models.AppSettings.DataDirectory, "History");

    private static string IndexPath => Path.Combine(Dir, "history.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static void Load()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            if (!File.Exists(IndexPath)) return;
            var list = JsonSerializer.Deserialize<List<HistoryItem>>(File.ReadAllText(IndexPath), JsonOpts);
            if (list == null) return;
            Items.Clear();
            foreach (var item in list)
            {
                if (item == null || FileStore.HistoryPath(Dir, item.FilePath) is not { } path) continue;
                item.FilePath = path;
                Items.Add(item);
            }
        }
        catch { /* 손상된 인덱스는 무시하고 빈 목록으로 시작 */ }
    }

    private static void SaveIndex()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            FileStore.Replace(IndexPath, stream => JsonSerializer.Serialize(stream, Items, JsonOpts));
        }
        catch { }
    }

    internal static FileStream OpenRead(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
            catch (IOException) when (attempt < 4) { Thread.Sleep(40); }
        }
    }

    private static byte[] ReadSnapshot(string path)
    {
        using var stream = OpenRead(path);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>짧은 공유 위반을 재시도로 흡수하며 쓴다. 성공 여부 반환.</summary>
    private static bool WriteFileWithRetry(string path, byte[] bytes)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                FileStore.WriteBytes(path, bytes);
                return true;
            }
            catch (IOException) when (attempt < 4) { Thread.Sleep(40); }
            catch { return false; }
        }
    }

    /// <summary>Encode once for history, clipboard and optional export. Publish on the UI thread.</summary>
    public static async Task<(HistoryItem? item, byte[]? png)> AddAsync(BitmapSource image,
        Func<bool>? cancelled = null)
    {
        var item = new HistoryItem { Width = image.PixelWidth, Height = image.PixelHeight };
        item.FilePath = Path.Combine(Dir, $"{item.Id}.png");
        byte[]? png = null;
        try
        {
            await Task.Run(() =>
            {
                png = CaptureService.EncodePng(image);
                Directory.CreateDirectory(Dir);
                FileStore.WriteBytes(item.FilePath, png);
            });
            if (cancelled?.Invoke() == true)
            {
                File.Delete(item.FilePath);
                return (null, null);
            }
            Items.Insert(0, item);
            TrimToLimit();
            SaveIndex();
            return (item, png);
        }
        catch { return (null, png); }
    }

    /// <summary>Only commit the undo stack and dimensions after replacing the PNG.</summary>
    public static bool UpdateImage(HistoryItem item, BitmapSource image, byte[]? png = null)
    {
        try
        {
            var prev = ReadSnapshot(item.FilePath);
            if (!WriteFileWithRetry(item.FilePath, png ?? CaptureService.EncodePng(image)))
                return false;

            PushImageUndo(item, prev);
            item.Width = image.PixelWidth;
            item.Height = image.PixelHeight;
            item.Invalidate();
            SaveIndex();
            return true;
        }
        catch { return false; }
    }

    // ── 이미지 단계 실행취소 (합성·자르기·저장으로 구워진 편집을 되돌리기, 세션 한정) ──
    private const int MaxImageUndoPerItem = 8;
    private static readonly Dictionary<string, LinkedList<byte[]>> _imgUndo = new();
    private static readonly Dictionary<string, Stack<byte[]>> _imgRedo = new();

    private static void PushImageUndo(HistoryItem item, byte[] snapshot)
    {
        if (!_imgUndo.TryGetValue(item.Id, out var list)) _imgUndo[item.Id] = list = new();
        list.AddLast(snapshot);
        // 아주 큰 이미지(스크롤 캡처 등)는 메모리 보호를 위해 얕게 유지
        int cap = snapshot.Length > 40_000_000 ? 2 : MaxImageUndoPerItem;
        while (list.Count > cap) list.RemoveFirst();
        _imgRedo.Remove(item.Id);   // 새 편집이 쌓이면 '다시 실행' 이력은 무효
    }

    /// <summary>새 주석이 추가되면 이미지 '다시 실행' 이력을 무효화한다 (표준 undo 규칙).</summary>
    public static void ClearImageRedo(HistoryItem item) => _imgRedo.Remove(item.Id);

    public static bool CanUndo(HistoryItem item) =>
        _imgUndo.TryGetValue(item.Id, out var list) && list.Count > 0;
    public static bool CanRedo(HistoryItem item) =>
        _imgRedo.TryGetValue(item.Id, out var stack) && stack.Count > 0;

    // Decode before committing. A corrupt snapshot or a locked file must leave both stacks intact.
    public static BitmapSource? Restore(HistoryItem item, bool redo)
    {
        if (redo ? !CanRedo(item) : !CanUndo(item)) return null;
        var bytes = redo ? _imgRedo[item.Id].Peek() : _imgUndo[item.Id].Last!.Value;
        try
        {
            var current = ReadSnapshot(item.FilePath);
            using var ms = new MemoryStream(bytes);
            var frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame.Freeze();
            if (!WriteFileWithRetry(item.FilePath, bytes)) return null;

            if (redo)
            {
                _imgRedo[item.Id].Pop();
                _imgUndo[item.Id].AddLast(current);
            }
            else
            {
                _imgUndo[item.Id].RemoveLast();
                if (!_imgRedo.TryGetValue(item.Id, out var stack)) _imgRedo[item.Id] = stack = new();
                stack.Push(current);
            }
            item.Width = frame.PixelWidth;
            item.Height = frame.PixelHeight;
            item.Invalidate();
            SaveIndex();
            return frame;
        }
        catch { return null; }
    }

    private static void DropImageHistory(HistoryItem item)
    {
        _imgUndo.Remove(item.Id);
        _imgRedo.Remove(item.Id);
    }

    public static void Delete(HistoryItem item)
    {
        Items.Remove(item);
        DropImageHistory(item);
        try { if (File.Exists(item.FilePath)) File.Delete(item.FilePath); } catch { }
        SaveIndex();
    }

    public static void Clear()
    {
        foreach (var item in Items.ToList())
        {
            DropImageHistory(item);
            try { if (File.Exists(item.FilePath)) File.Delete(item.FilePath); } catch { }
        }
        Items.Clear();
        SaveIndex();
    }

    private static void TrimToLimit()
    {
        while (Items.Count > MaxItems)
        {
            // 편집 중(Pinned)인 항목은 건너뛰고 가장 오래된 것을 지운다
            var victim = Items.LastOrDefault(i => !ReferenceEquals(i, Pinned));
            if (victim == null) break;
            Items.Remove(victim);
            DropImageHistory(victim);
            try { if (File.Exists(victim.FilePath)) File.Delete(victim.FilePath); } catch { }
        }
    }
}
