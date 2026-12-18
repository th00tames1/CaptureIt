using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using CaptureIt.Models;
using CaptureIt.Services;

namespace CaptureIt;

/// <summary>
/// 결과창(편집기). 우측에 최근 캡처 목록을 두어 항목을 클릭하면 언제든 다시
/// 편집할 수 있다. 창은 닫아도 숨겨질 뿐 상태를 유지한다.
/// </summary>
public partial class EditorWindow : Window
{
    private enum Tool { Select, Pen, Highlight, Line, Arrow, Rect, Ellipse, Text, Number, Mosaic, Eraser, Crop }

    /// <summary>실행 취소 단위: 캔버스에 요소를 추가(IsAdd=true)했거나 지웠거나. Index는 z순서 복원용.</summary>
    private readonly record struct EditAction(bool IsAdd, UIElement Element, int Index);

    private readonly MainWindow _main;
    private HistoryItem? _currentItem;
    private BitmapSource? _image;
    private Tool _tool = Tool.Select;
    private Color _color = (Color)ColorConverter.ConvertFromString("#EF4444");
    private Color? _fillColor;              // null = 채우기 없음(투명)
    private double _thickness = 4;
    private bool _dirty;
    private int _numberCounter = 1;

    // 텍스트 도구 글꼴 (설정에 유지)
    private static readonly string[] FontChoices =
    {
        "Malgun Gothic", "Gulim", "Dotum", "Batang", "Gungsuh",
        "Segoe UI", "Arial", "Times New Roman", "Consolas", "Courier New",
    };
    private static readonly double[] FontSizeChoices = { 10, 12, 14, 16, 20, 24, 32, 40, 48, 64 };

    // 툴바 아이콘과 같은 geometry로 만드는 도구 커서
    private const string PenGlyph = "M2,16 L3,12 L12,3 C13,2 15,2 16,3 C17,4 17,6 16,7 L7,16 L2,17 Z M11,4 L15,8";
    private const string MarkerGlyph = "M3,14 L11,6 L14,9 L6,17 Z M11,6 L13,2 L18,7 L14,9 Z";

    private readonly Stack<EditAction> _undo = new();
    private readonly Stack<EditAction> _redo = new();

    // 드래그 상태
    private bool _drawing;
    private Point _start;
    private Shape? _previewShape;
    private Polyline? _polyline;
    private TextBox? _activeTextBox;
    private bool _syncingSelection;

    private double _zoom = 1.0;
    private bool _fitToWindow = true;
    private Point? _panStart;
    private Vector _panOffset;
    private bool _savingAll;

    private AppSettings S => App.Settings;

    public EditorWindow(MainWindow main)
    {
        InitializeComponent();
        // 작은 화면(예: 1366×768, 또는 고배율의 1920×1080)에서 기본 크기가 화면 밖으로 나가지 않게 맞춘다.
        // 최소 크기도 함께 낮춰야 WPF가 다시 최소값으로 강제로 키우지 않는다.
        var work = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, work.Width - 40);
        MinHeight = Math.Min(MinHeight, work.Height - 40);
        Width = Math.Min(Width, work.Width - 40);
        Height = Math.Min(Height, work.Height - 40);
        _main = main;
        HistoryList.ItemsSource = HistoryService.Items;
        HistoryService.Items.CollectionChanged += (_, _) => UpdateSidebarState();
        UpdateSidebarState();
        UpdateEmptyState();
        Scroller.SizeChanged += (_, _) => { if (_fitToWindow) FitZoom(); };
        Scroller.ScrollChanged += (_, _) => UpdatePanCursor();
        DrawCanvas.LostMouseCapture += (_, _) =>
        {
            if (!DrawCanvas.IsMouseCaptured) CancelActiveDrawing();
        };
        InitFontControls();
        InitThicknessCombo();
        KeyDown += OnKeyDown;
        Closing += OnClosing;
        Loc.LanguageChanged += () => { RefreshTitle(); UpdateSidebarState(); };
    }

    /// <summary>글꼴/크기 콤보를 채우고 저장된 선택을 복원한다.</summary>
    private void InitFontControls()
    {
        foreach (var name in FontChoices)
            CmbFont.Items.Add(new ComboBoxItem
            {
                Content = name,
                FontFamily = new FontFamily(name),   // 항목 자체를 해당 글꼴로 미리보기
                Tag = name
            });
        int fontIdx = Array.IndexOf(FontChoices, S.TextFontFamily);
        CmbFont.SelectedIndex = fontIdx >= 0 ? fontIdx : 0;

        foreach (var size in FontSizeChoices)
            CmbFontSize.Items.Add(size.ToString());
        CmbFontSize.Text = S.TextFontSize.ToString();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // 결과창은 닫아도 숨기기만 한다 (목록·편집 상태 유지). 앱 종료 시에만 실제로 닫힌다.
        e.Cancel = true;
        if (FlattenPendingEdits()) Hide();
    }

    // ── 항목 로드/상태 ────────────────────────────────────────────────────
    private int _loadSeq;        // 빠른 연속 클릭 시 마지막 선택만 반영
    private bool _itemLoading;   // 로드 await 동안 캔버스 입력 차단 (그렸다 소실되는 것 방지)

    /// <summary>목록 항목을 편집 캔버스에 로드한다. 미저장 편집은 해당 항목에 자동 보존.
    /// 큰 이미지 디코딩이 UI를 얼리지 않도록 백그라운드에서 로드한다.</summary>
    public async void ShowItem(HistoryItem item)
    {
        if (!ReferenceEquals(item, _currentItem) && !FlattenPendingEdits()) { SyncSelection(); return; }
        int seq = ++_loadSeq;
        if (ReferenceEquals(item, _currentItem))
        {
            // A → B → A while B is decoding. Invalidate B even though A is still displayed.
            _itemLoading = false;
            SyncSelection();
            UpdateEmptyState();
            return;
        }

        _itemLoading = true;
        UpdateEmptyState();
        var img = await item.LoadFullAsync();
        if (seq != _loadSeq) return;
        _itemLoading = false;
        if (img == null || !HistoryService.Items.Contains(item))
        {
            // A temporary sharing violation or decode error must never delete a capture.
            if (img == null) Status(Loc.Get("Editor.LoadFailed"), error: true);
            SyncSelection();
            UpdateEmptyState();
            return;
        }

        Status("");
        _currentItem = item;
        HistoryService.Pinned = item;   // 100장 초과 정리에서 편집 중 항목 보호
        _image = img;
        ResetCanvasState();
        _numberCounter = 1;             // 새 항목에서 번호 스탬프 다시 1부터
        ApplyImage();
        _fitToWindow = true;
        _ = Dispatcher.BeginInvoke(() => { if (seq == _loadSeq && _fitToWindow) FitZoom(); },
            DispatcherPriority.Loaded);
        SyncSelection();
        UpdateEmptyState();
    }

    /// <summary>미저장 주석이 있으면 현재 항목 이미지에 합성해 목록에 보존한다.</summary>
    internal bool FlattenPendingEdits()
    {
        CancelActiveDrawing();
        CommitActiveText();
        if (!_dirty || _currentItem == null || _image == null) return true;
        if (!HistoryService.Items.Contains(_currentItem)) { ResetCanvasState(); return true; }
        if (DrawCanvas.Children.Count == 0) return true;
        try { return CommitImage(Flatten()); }
        catch { return HistoryWriteFailed(); }
    }

    private bool CommitImage(BitmapSource image, byte[]? png = null)
    {
        if (_currentItem == null || !HistoryService.UpdateImage(_currentItem, image, png))
            return HistoryWriteFailed();
        _image = image;
        ResetCanvasState();
        ApplyImage();
        return true;
    }

    private bool HistoryWriteFailed()
    {
        Status(Loc.Get("Editor.HistoryWriteFailed"), error: true);
        return false;
    }

    private void ResetCanvasState()
    {
        // 주의: _numberCounter는 여기서 초기화하지 않는다: 저장/자르기 후 같은 이미지 위에서
        // 번호가 이어져야 하므로, 항목 전환 시에만 명시적으로 1로 되돌린다.
        CancelActiveDrawing();
        DrawCanvas.Children.Clear();
        _undo.Clear();
        _redo.Clear();
        _dirty = false;
        _activeTextBox = null;
        _drawing = false;
        _previewShape = null;
        _polyline = null;
    }

    private void SyncSelection()
    {
        _syncingSelection = true;
        try
        {
            HistoryList.SelectedItem = _currentItem;
            if (_currentItem != null) HistoryList.ScrollIntoView(_currentItem);
        }
        finally { _syncingSelection = false; }
    }

    private void UpdateSidebarState()
    {
        LblSidebarCount.Text = Loc.F("History.Count", HistoryService.Items.Count, HistoryService.MaxItems);
        SidebarEmpty.Visibility = HistoryService.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnSaveAll.IsEnabled = !_savingAll && HistoryService.Items.Count > 0;
        BtnDeleteAll.IsEnabled = HistoryService.Items.Count > 0;

        // 현재 항목이 목록에서 사라졌으면 다음 항목 또는 빈 상태로
        if (_currentItem != null && !HistoryService.Items.Contains(_currentItem))
        {
            _currentItem = null;
            HistoryService.Pinned = null;
            _image = null;
            ResetCanvasState();
            _numberCounter = 1;
            var next = HistoryService.Items.FirstOrDefault();
            ApplyImage();
            UpdateEmptyState();
            if (next != null) ShowItem(next);
        }
    }

    private void UpdateEmptyState()
    {
        bool empty = _currentItem == null;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        Scroller.Visibility = empty ? Visibility.Hidden : Visibility.Visible;
        BtnSave.IsEnabled = BtnSaveAs.IsEnabled = BtnCopy.IsEnabled = !empty && !_itemLoading;
        ZoomControls.IsEnabled = !empty && !_itemLoading;
        LoadingPanel.Visibility = _itemLoading ? Visibility.Visible : Visibility.Collapsed;
        UpdateEditButtons();
    }

    private void UpdateEditButtons()
    {
        var item = _currentItem;
        BtnUndo.IsEnabled = !_itemLoading && item != null && (_undo.Count > 0 || HistoryService.CanUndo(item));
        BtnRedo.IsEnabled = !_itemLoading && item != null && (_redo.Count > 0 || HistoryService.CanRedo(item));
        BtnReset.IsEnabled = !_itemLoading && DrawCanvas.Children.Count > 0;
    }

    private void RefreshTitle()
    {
        Title = _image != null
            ? $"{Loc.Get("Editor.Title")} · {_image.PixelWidth}×{_image.PixelHeight}"
            : Loc.Get("Editor.Title");
    }

    // ── 이미지/줌 ─────────────────────────────────────────────────────────
    private void ApplyImage()
    {
        if (_image == null)
        {
            BaseImage.Source = null;
            TxtImgSize.Text = "";
            SetZoom(1);
            RefreshTitle();
            return;
        }
        UpdateEditButtons();
        BaseImage.Source = _image;
        BaseImage.Width = _image.PixelWidth;
        BaseImage.Height = _image.PixelHeight;
        DrawCanvas.Width = _image.PixelWidth;
        DrawCanvas.Height = _image.PixelHeight;
        CanvasHost.Width = _image.PixelWidth;
        CanvasHost.Height = _image.PixelHeight;
        TxtImgSize.Text = $"{_image.PixelWidth} × {_image.PixelHeight} px";
        RefreshTitle();
    }

    private void SetZoom(double z)
    {
        _zoom = Math.Clamp(z, 0.001, 8.0);
        CanvasHost.LayoutTransform = new ScaleTransform(_zoom, _zoom);
        TxtZoom.Text = _zoom < 0.1 ? $"{_zoom * 100:0.#}%" : $"{Math.Round(_zoom * 100)}%";
        BtnFit.IsEnabled = !_fitToWindow;
    }

    private void FitZoom()
    {
        _fitToWindow = true;
        if (_image == null) { SetZoom(1); return; }
        double w = Scroller.ActualWidth - 50, h = Scroller.ActualHeight - 50;
        if (w <= 0 || h <= 0) return;
        SetZoom(Math.Min(1, Math.Min(w / _image.PixelWidth, h / _image.PixelHeight)));
    }

    private void ZoomAt(double scale, Point? pointer = null)
    {
        if (_image == null || _itemLoading) return;
        var anchor = pointer ?? new Point(Scroller.ViewportWidth / 2, Scroller.ViewportHeight / 2);
        var pixel = Scroller.TranslatePoint(anchor, CanvasHost);
        _fitToWindow = false;
        SetZoom(scale);
        Scroller.UpdateLayout();
        var delta = CanvasHost.TranslatePoint(pixel, Scroller) - anchor;
        Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset + delta.X);
        Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset + delta.Y);
    }

    private void Scroller_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        ZoomAt(_zoom * Math.Pow(1.15, e.Delta / 120.0), e.GetPosition(Scroller));
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomAt(_zoom * 1.25);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomAt(_zoom / 1.25);
    private void ActualSize_Click(object sender, RoutedEventArgs e) => ZoomAt(1);
    private void Fit_Click(object sender, RoutedEventArgs e) => FitZoom();

    private void ToggleHistory_Click(object sender, RoutedEventArgs e)
    {
        bool visible = HistoryPanel.Visibility == Visibility.Visible;
        HistoryPanel.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        HistoryToggle.SetResourceReference(ContentProperty, visible ? "Editor.ShowHistory" : "Editor.HideHistory");
    }

    private bool CanPan => Scroller.ScrollableWidth > 0 || Scroller.ScrollableHeight > 0;

    private void UpdatePanCursor()
    {
        if (_tool == Tool.Select) DrawCanvas.Cursor = CanPan ? Cursors.Hand : Cursors.Arrow;
    }

    // ── 도구 상태 ─────────────────────────────────────────────────────────
    private void Toolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Use the measured labels (including font options) so both languages fit narrow screens.
        double needed = ToolStrip.ActualWidth + OptionStrip.ActualWidth + SaveStrip.ActualWidth + 12;
        if (OptionDivider.Visibility == Visibility.Collapsed) needed += 15;
        bool compact = Toolbar.ActualWidth < needed;
        Grid.SetColumnSpan(DrawingTools, compact ? 2 : 1);
        Grid.SetRow(OptionsBar, compact ? 1 : 0);
        Grid.SetColumn(OptionsBar, compact ? 0 : 1);
        Grid.SetColumnSpan(OptionsBar, compact ? 2 : 1);
        OptionDivider.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        OptionsBar.Margin = compact ? new Thickness(0, 6, 0, 0) : default;
    }

    private void Tool_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag })
        {
            CancelActiveDrawing();
            CommitActiveText();
            _tool = Enum.Parse<Tool>(tag);
            if (DrawCanvas == null) return;   // XAML 초기화 중에는 캔버스가 아직 없음
            UpdateToolCursor();

            // 도구별 컨텍스트 옵션 표시
            FillGroup.Visibility = _tool is Tool.Rect or Tool.Ellipse ? Visibility.Visible : Visibility.Collapsed;
            TextGroup.Visibility = _tool == Tool.Text ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>펜·마커는 도구 모양 커서(현재 색 반영), 나머지는 표준 커서.</summary>
    private void UpdateToolCursor()
    {
        DrawCanvas.Cursor = _tool switch
        {
            Tool.Select => CanPan ? Cursors.Hand : Cursors.Arrow,
            Tool.Text => Cursors.IBeam,
            Tool.Eraser => Cursors.Hand,
            Tool.Pen => CursorFactory.FromGeometry(PenGlyph, _color, 24, 2, 22),
            Tool.Highlight => CursorFactory.FromGeometry(MarkerGlyph, _color, 24, 2, 22),
            _ => Cursors.Cross
        };
    }

    private void Color_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string hex })
        {
            _color = (Color)ColorConverter.ConvertFromString(hex);
            if (_activeTextBox != null) _activeTextBox.Foreground = new SolidColorBrush(_color);
            if (DrawCanvas != null && _tool is Tool.Pen or Tool.Highlight) UpdateToolCursor();
            if (ColorPreview != null) ColorPreview.Fill = new SolidColorBrush(_color);   // 미리보기 갱신
            if (PopupColor != null) PopupColor.IsOpen = false;                            // 고르면 닫힌다
        }
    }

    private void Fill_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag })
        {
            _fillColor = tag == "transparent" ? null : (Color)ColorConverter.ConvertFromString(tag);
            if (FillPreview != null)
                FillPreview.Fill = _fillColor is Color c
                    ? new SolidColorBrush(c)
                    : (Brush)FindResource("CheckerBrush");   // 투명이면 체크무늬 미리보기
            if (PopupFill != null) PopupFill.IsOpen = false;
        }
    }

    // ── 색 팔레트 팝업 ─────────────────────────────────────────────────────
    // 팝업이 열린 상태에서 버튼을 다시 누르면, StaysOpen=False가 먼저 팝업을 닫고
    // 이어서 Click이 다시 열어 버린다. 방금 닫혔으면 열지 않아 이 재열림을 막는다.
    private DateTime _paletteClosedAt;

    private void Palette_Closed(object? sender, EventArgs e) => _paletteClosedAt = DateTime.UtcNow;

    private void OpenColorPopup(object sender, RoutedEventArgs e)
    {
        if ((DateTime.UtcNow - _paletteClosedAt).TotalMilliseconds < 200) return;
        PopupColor.IsOpen = true;
    }

    private void OpenFillPopup(object sender, RoutedEventArgs e)
    {
        if ((DateTime.UtcNow - _paletteClosedAt).TotalMilliseconds < 200) return;
        PopupFill.IsOpen = true;
    }

    private static readonly double[] ThicknessChoices = { 1, 2, 3, 4, 6, 8, 12, 16, 24 };

    /// <summary>굵기 콤보: 이름 대신 굵기를 나타내는 짧은 막대 미리보기 + 픽셀 값으로 채운다.</summary>
    private void InitThicknessCombo()
    {
        foreach (var t in ThicknessChoices)
        {
            // 8 이하는 실제 두께 그대로, 그보다 굵으면 절반 비율로 눌러 담는다.
            // 높이가 10,12,16으로 갈리므로 16과 24가 똑같아 보이던 문제도 없다.
            double visual = t <= 8 ? t : 8 + (t - 8) / 2;
            // 항목 높이를 고정: 얇은 값도 클릭 영역이 같고 목록 높이가 흔들리지 않는다.
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Height = 18 };
            panel.Children.Add(new Rectangle
            {
                Width = 24,                          // 길이는 고정, 굵기만 달라지는 '무게' 표시
                Height = visual,
                RadiusX = visual / 2,
                RadiusY = visual / 2,
                Fill = new SolidColorBrush(Color.FromRgb(31, 41, 55)),
                VerticalAlignment = VerticalAlignment.Center
            });
            panel.Children.Add(new TextBlock
            {
                Text = t.ToString(),
                Margin = new Thickness(7, 0, 0, 0),
                MinWidth = 16,                       // 한 자리/두 자리 숫자의 오른쪽 끝을 맞춘다
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(107, 114, 128))
            });
            CmbThickness.Items.Add(new ComboBoxItem { Content = panel, Tag = t });
        }
        CmbThickness.SelectedIndex = Array.IndexOf(ThicknessChoices, 4.0);
    }

    private void Thickness_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CmbThickness.SelectedItem is ComboBoxItem { Tag: double t })
            _thickness = t;
    }

    // ── 글꼴 옵션 (텍스트 도구) ────────────────────────────────────────────
    private string CurrentFontFamily =>
        (CmbFont?.SelectedItem as ComboBoxItem)?.Tag as string ?? S.TextFontFamily;

    private void Font_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CmbFont.SelectedItem is not ComboBoxItem { Tag: string name }) return;
        S.TextFontFamily = name;
        S.Save();
        if (_activeTextBox != null) _activeTextBox.FontFamily = new FontFamily(name);
    }

    private void FontSize_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CmbFontSize.SelectedItem is string s && double.TryParse(s, out double size))
            ApplyFontSize(size);
    }

    private void FontSize_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitFontSizeText();
            e.Handled = true;
        }
    }

    private void FontSize_LostFocus(object sender, RoutedEventArgs e) => CommitFontSizeText();

    private void CommitFontSizeText()
    {
        if (double.TryParse(CmbFontSize.Text.Trim(), out double size) && double.IsFinite(size))
            ApplyFontSize(size);
        else
            CmbFontSize.Text = S.TextFontSize.ToString();
    }

    private void ApplyFontSize(double size)
    {
        size = Math.Clamp(size, 6, 200);
        S.TextFontSize = size;
        S.Save();
        if (CmbFontSize.Text != size.ToString()) CmbFontSize.Text = size.ToString();
        if (_activeTextBox != null) _activeTextBox.FontSize = size;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if ((_activeTextBox != null || CmbFontSize.IsKeyboardFocusWithin) && e.Key != Key.Escape) return;   // 입력 중엔 단축키 무시

        if (e.Key == Key.Escape)
        {
            if (_activeTextBox != null) { CommitActiveText(); return; }
            if (_drawing || _panStart != null) { CancelActiveDrawing(); return; }   // 그리던 도형 취소
            ToolSelect.IsChecked = true;
            return;
        }
        if (e.Key == Key.F9 && Keyboard.Modifiers == ModifierKeys.None)
        {
            ToggleHistory_Click(this, e);
            e.Handled = true;
            return;
        }
        if (_itemLoading || _drawing) return;
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.D0 or Key.NumPad0: FitZoom(); e.Handled = true; break;
                case Key.D1 or Key.NumPad1: ZoomAt(1); e.Handled = true; break;
                case Key.OemPlus or Key.Add: ZoomIn_Click(this, e); e.Handled = true; break;
                case Key.OemMinus or Key.Subtract: ZoomOut_Click(this, e); e.Handled = true; break;
                case Key.Z: Undo_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case Key.Y: Redo_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case Key.S: Save_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case Key.C: Copy_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case Key.M: ShowMain_Click(this, new RoutedEventArgs()); e.Handled = true; break;
            }
        }
    }

    private void NewCapture_Click(object sender, RoutedEventArgs e) => _ = _main.StartLastCapture();

    /// <summary>메인 툴바 창을 다시 앞으로 가져온다 (Ctrl+M). 트레이로 숨겨졌거나 최소화돼 있어도
    /// 복원하고, 편집기와 겹치지 않게 재배치한다.</summary>
    private void ShowMain_Click(object sender, RoutedEventArgs e) => _main.ShowFromTray();

    /// <summary>드래그 중이던 미완성 도형을 캔버스에서 제거한다 (Esc·도구 전환 시).</summary>
    private void CancelActiveDrawing()
    {
        if (_panStart != null)
        {
            _panStart = null;
            DrawCanvas.ReleaseMouseCapture();
            UpdatePanCursor();
        }
        if (!_drawing) return;
        _drawing = false;
        DrawCanvas.ReleaseMouseCapture();
        if (_previewShape != null) { DrawCanvas.Children.Remove(_previewShape); _previewShape = null; }
        if (_polyline != null) { DrawCanvas.Children.Remove(_polyline); _polyline = null; }
    }

    // ── 그리기 ────────────────────────────────────────────────────────────
    private SolidColorBrush StrokeBrush() => new(_color);

    /// <summary>도형 채우기: 선택한 채우기 색 또는 투명(히트테스트만 되는 Transparent).</summary>
    private Brush ShapeFillBrush() =>
        _fillColor is { } c ? new SolidColorBrush(c) : Brushes.Transparent;

    private void Canvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentItem == null || _image == null || _itemLoading) return;
        var pos = e.GetPosition(DrawCanvas);

        if (_tool == Tool.Text)
        {
            CommitActiveText();
            StartTextBox(pos);
            return;
        }
        if (_tool == Tool.Number)
        {
            CommitActiveText();
            StampNumber(pos);
            return;
        }
        if (_tool == Tool.Select)
        {
            if (CanPan && DrawCanvas.CaptureMouse())
            {
                _panStart = e.GetPosition(Scroller);
                _panOffset = new Vector(Scroller.HorizontalOffset, Scroller.VerticalOffset);
                DrawCanvas.Cursor = Cursors.ScrollAll;
            }
            return;
        }

        CommitActiveText();
        _drawing = true;
        _start = pos;
        DrawCanvas.CaptureMouse();

        switch (_tool)
        {
            case Tool.Eraser:
                EraseAt(pos);
                break;

            case Tool.Pen:
            case Tool.Highlight:
                _polyline = new Polyline
                {
                    Stroke = _tool == Tool.Highlight
                        ? new SolidColorBrush(Color.FromArgb(102, _color.R, _color.G, _color.B))
                        : StrokeBrush(),
                    StrokeThickness = _tool == Tool.Highlight ? _thickness * 3.5 : _thickness,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                _polyline.Points.Add(pos);
                DrawCanvas.Children.Add(_polyline);
                break;

            case Tool.Line:
                _previewShape = new Line
                {
                    X1 = pos.X, Y1 = pos.Y, X2 = pos.X, Y2 = pos.Y,
                    Stroke = StrokeBrush(), StrokeThickness = _thickness,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
                };
                DrawCanvas.Children.Add(_previewShape);
                break;

            case Tool.Arrow:
                _previewShape = new Path
                {
                    Stroke = StrokeBrush(), StrokeThickness = _thickness,
                    Fill = StrokeBrush(),
                    StrokeLineJoin = PenLineJoin.Round
                };
                DrawCanvas.Children.Add(_previewShape);
                break;

            case Tool.Rect:
                _previewShape = new Rectangle
                {
                    Stroke = StrokeBrush(), StrokeThickness = _thickness,
                    RadiusX = 2, RadiusY = 2, Fill = ShapeFillBrush()
                };
                PlaceShape(_previewShape, new Rect(pos, pos));
                DrawCanvas.Children.Add(_previewShape);
                break;

            case Tool.Ellipse:
                _previewShape = new Ellipse
                {
                    Stroke = StrokeBrush(), StrokeThickness = _thickness, Fill = ShapeFillBrush()
                };
                PlaceShape(_previewShape, new Rect(pos, pos));
                DrawCanvas.Children.Add(_previewShape);
                break;

            case Tool.Mosaic:
            case Tool.Crop:
                _previewShape = new Rectangle
                {
                    Stroke = _tool == Tool.Crop ? Brushes.White : Brushes.Gray,
                    StrokeThickness = 1.5,
                    StrokeDashArray = new DoubleCollection { 4, 3 },
                    Fill = new SolidColorBrush(Color.FromArgb(40, 45, 125, 246))
                };
                PlaceShape(_previewShape, new Rect(pos, pos));
                DrawCanvas.Children.Add(_previewShape);
                break;
        }
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_panStart is Point start)
        {
            var offset = _panOffset + (start - e.GetPosition(Scroller));
            Scroller.ScrollToHorizontalOffset(offset.X);
            Scroller.ScrollToVerticalOffset(offset.Y);
            return;
        }
        if (!_drawing) return;
        var pos = e.GetPosition(DrawCanvas);
        pos.X = Math.Clamp(pos.X, 0, DrawCanvas.Width);
        pos.Y = Math.Clamp(pos.Y, 0, DrawCanvas.Height);

        switch (_tool)
        {
            case Tool.Eraser:
                EraseAt(pos);
                break;

            case Tool.Pen:
            case Tool.Highlight:
                _polyline?.Points.Add(pos);
                break;

            case Tool.Line when _previewShape is Line ln:
                ln.X2 = pos.X; ln.Y2 = pos.Y;
                break;

            case Tool.Arrow when _previewShape is Path p:
                p.Data = BuildArrowGeometry(_start, pos, _thickness);
                break;

            case Tool.Rect:
            case Tool.Ellipse:
            case Tool.Mosaic:
            case Tool.Crop:
                if (_previewShape != null) PlaceShape(_previewShape, new Rect(_start, pos));
                break;
        }
    }

    private void Canvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_panStart != null) { CancelActiveDrawing(); return; }
        if (!_drawing) return;
        if (_tool != Tool.Eraser) Canvas_MouseMove(sender, e);
        _drawing = false;
        DrawCanvas.ReleaseMouseCapture();
        var pos = e.GetPosition(DrawCanvas);
        // MouseMove와 동일하게 클램프: 캔버스 밖에서 놓아도 미리보기와 같은 영역에 적용
        pos.X = Math.Clamp(pos.X, 0, DrawCanvas.Width);
        pos.Y = Math.Clamp(pos.Y, 0, DrawCanvas.Height);
        var rect = new Rect(_start, pos);

        switch (_tool)
        {
            case Tool.Pen:
            case Tool.Highlight:
                if (_polyline != null && _polyline.Points.Count > 1) RecordAdd(_polyline);
                else if (_polyline != null) DrawCanvas.Children.Remove(_polyline);
                _polyline = null;
                break;

            case Tool.Line:
            case Tool.Arrow:
            case Tool.Rect:
            case Tool.Ellipse:
                if (_previewShape != null)
                {
                    bool tiny = rect.Width < 3 && rect.Height < 3;
                    if (tiny) DrawCanvas.Children.Remove(_previewShape);
                    else RecordAdd(_previewShape);
                }
                _previewShape = null;
                break;

            case Tool.Mosaic:
                if (_previewShape != null) DrawCanvas.Children.Remove(_previewShape);
                _previewShape = null;
                if (rect.Width >= 4 && rect.Height >= 4) ApplyMosaic(rect);
                break;

            case Tool.Crop:
                if (_previewShape != null) DrawCanvas.Children.Remove(_previewShape);
                _previewShape = null;
                if (rect.Width >= 8 && rect.Height >= 8) ApplyCrop(rect);
                break;
        }
    }

    private static void PlaceShape(Shape s, Rect r)
    {
        Canvas.SetLeft(s, r.X);
        Canvas.SetTop(s, r.Y);
        s.Width = Math.Max(1, r.Width);
        s.Height = Math.Max(1, r.Height);
    }

    /// <summary>줄기 + 삼각 촉으로 이루어진 화살표 geometry.</summary>
    private static Geometry BuildArrowGeometry(Point from, Point to, double thickness)
    {
        var dir = to - from;
        double len = dir.Length;
        if (len < 1) return Geometry.Empty;
        dir.Normalize();

        double headLen = Math.Min(len, Math.Max(10, thickness * 3.2));
        double headWidth = headLen * 0.75;
        Point basePt = to - dir * headLen;
        var perp = new Vector(-dir.Y, dir.X);

        var geo = new GeometryGroup();
        geo.Children.Add(new LineGeometry(from, basePt));
        var head = new StreamGeometry();
        using (var ctx = head.Open())
        {
            ctx.BeginFigure(to, true, true);
            ctx.LineTo(basePt + perp * headWidth / 2, true, true);
            ctx.LineTo(basePt - perp * headWidth / 2, true, true);
        }
        geo.Children.Add(head);
        return geo;
    }

    // ── 번호 스탬프 ───────────────────────────────────────────────────────
    private void StampNumber(Point pos)
    {
        double d = 22 + _thickness * 2.5;
        bool lightColor = _color.R + _color.G + _color.B > 600;   // 흰색 계열이면 글자는 어둡게
        var stamp = new Grid { Width = d, Height = d, Tag = _numberCounter };   // Tag = 실행취소 시 카운터 복원용
        stamp.Children.Add(new Ellipse
        {
            Fill = new SolidColorBrush(_color),
            Stroke = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)),
            StrokeThickness = 1
        });
        stamp.Children.Add(new TextBlock
        {
            Text = _numberCounter.ToString(),
            Foreground = lightColor ? new SolidColorBrush(Color.FromRgb(17, 24, 39)) : Brushes.White,
            FontWeight = FontWeights.Bold,
            FontSize = d * 0.52,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        Canvas.SetLeft(stamp, pos.X - d / 2);
        Canvas.SetTop(stamp, pos.Y - d / 2);
        DrawCanvas.Children.Add(stamp);
        RecordAdd(stamp);
        _numberCounter++;
    }

    // ── 지우개 ────────────────────────────────────────────────────────────
    /// <summary>포인트에 있는 주석(캔버스 자식)을 위에서부터 하나 지운다.</summary>
    private void EraseAt(Point p)
    {
        UIElement? hit = null;
        VisualTreeHelper.HitTest(DrawCanvas, null, result =>
        {
            DependencyObject? cur = result.VisualHit;
            while (cur != null)
            {
                var parent = VisualTreeHelper.GetParent(cur);
                if (ReferenceEquals(parent, DrawCanvas) && cur is UIElement el)
                {
                    hit = el;
                    return HitTestResultBehavior.Stop;
                }
                cur = parent;
            }
            return HitTestResultBehavior.Continue;
        }, new PointHitTestParameters(p));

        if (hit != null)
        {
            int index = DrawCanvas.Children.IndexOf(hit);
            DrawCanvas.Children.Remove(hit);
            _undo.Push(new EditAction(false, hit, index));
            _redo.Clear();
            _dirty = DrawCanvas.Children.Count > 0 || _undo.Count > 0;
            if (_currentItem != null) HistoryService.ClearImageRedo(_currentItem);
            UpdateEditButtons();
        }
    }

    // ── 텍스트 도구 ───────────────────────────────────────────────────────
    private void StartTextBox(Point pos)
    {
        var tb = new TextBox
        {
            MinWidth = 40,
            FontSize = S.TextFontSize,
            FontFamily = new FontFamily(CurrentFontFamily),
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_color),
            Background = new SolidColorBrush(Color.FromArgb(30, 45, 125, 246)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(160, 45, 125, 246)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            AcceptsReturn = true
        };
        Canvas.SetLeft(tb, pos.X);
        Canvas.SetTop(tb, pos.Y);
        DrawCanvas.Children.Add(tb);
        _activeTextBox = tb;
        tb.LostFocus += (_, _) => CommitActiveText();
        // AcceptsReturn이 개행을 넣기 전에 가로채야 하므로 PreviewKeyDown 사용
        tb.PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Shift)
            { ke.Handled = true; CommitActiveText(); }
        };
        tb.Loaded += (_, _) => tb.Focus();
    }

    private void CommitActiveText()
    {
        if (_activeTextBox == null) return;
        var tb = _activeTextBox;
        _activeTextBox = null;

        double x = Canvas.GetLeft(tb), y = Canvas.GetTop(tb);
        string text = tb.Text;
        DrawCanvas.Children.Remove(tb);
        if (string.IsNullOrWhiteSpace(text)) return;

        var block = new TextBlock
        {
            Text = text,
            FontSize = tb.FontSize,
            FontFamily = tb.FontFamily,
            FontWeight = tb.FontWeight,
            Foreground = tb.Foreground
        };
        Canvas.SetLeft(block, x + 3);   // TextBox 패딩 보정
        Canvas.SetTop(block, y + 3);
        DrawCanvas.Children.Add(block);
        RecordAdd(block);
    }

    // ── 모자이크 / 자르기 ─────────────────────────────────────────────────
    private void ApplyMosaic(Rect r)
    {
        if (_image == null) return;
        var px = ClampToImage(r);
        if (px.Width < 2 || px.Height < 2) return;

        int block = (int)Math.Max(6, _thickness * 2.5);
        var crop = new CroppedBitmap(_image, px);
        int smallW = Math.Max(1, px.Width / block);
        int smallH = Math.Max(1, px.Height / block);
        var small = new TransformedBitmap(crop,
            new ScaleTransform((double)smallW / px.Width, (double)smallH / px.Height));

        var img = new Image
        {
            Source = small,
            Width = px.Width,
            Height = px.Height,
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
        Canvas.SetLeft(img, px.X);
        Canvas.SetTop(img, px.Y);
        DrawCanvas.Children.Add(img);
        RecordAdd(img);
    }

    private void ApplyCrop(Rect r)
    {
        if (_image == null || _currentItem == null) return;
        var px = ClampToImage(r);
        if (px.Width < 4 || px.Height < 4) return;

        var flat = Flatten();
        var cropped = new CroppedBitmap(flat, px);
        cropped.Freeze();
        if (!CommitImage(cropped)) return;
        FitZoom();
        Status(Loc.Get("Editor.Status.Cropped"));
        ToolSelect.IsChecked = true;
    }

    private Int32Rect ClampToImage(Rect r)
    {
        int x = Math.Clamp((int)Math.Round(r.X), 0, _image!.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Round(r.Y), 0, _image.PixelHeight - 1);
        int w = Math.Clamp((int)Math.Round(r.Width), 0, _image.PixelWidth - x);
        int h = Math.Clamp((int)Math.Round(r.Height), 0, _image.PixelHeight - y);
        return new Int32Rect(x, y, w, h);
    }

    // ── 실행 취소 / 초기화 ────────────────────────────────────────────────
    internal void RecordAdd(UIElement el)
    {
        _undo.Push(new EditAction(true, el, DrawCanvas.Children.IndexOf(el)));
        _redo.Clear();
        _dirty = true;
        if (_currentItem != null) HistoryService.ClearImageRedo(_currentItem);
        UpdateEditButtons();
    }

    /// <summary>원래 z순서 위치로 되돌려 넣는다.</summary>
    private void InsertAt(UIElement el, int index) =>
        DrawCanvas.Children.Insert(Math.Clamp(index, 0, DrawCanvas.Children.Count), el);

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        CommitActiveText();
        if (_undo.Count == 0)
        {
            RestoreImage(redo: false);
            return;
        }
        var action = _undo.Pop();
        if (action.IsAdd)
        {
            DrawCanvas.Children.Remove(action.Element);
            if (action.Element is Grid { Tag: int n }) _numberCounter = n;   // 번호 스탬프 카운터 복원
        }
        else InsertAt(action.Element, action.Index);
        _redo.Push(action);
        _dirty = _undo.Count > 0 || DrawCanvas.Children.Count > 0;
        UpdateEditButtons();
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        if (_redo.Count == 0)
        {
            if (DrawCanvas.Children.Count == 0) RestoreImage(redo: true);
            return;
        }
        var action = _redo.Pop();
        if (action.IsAdd)
        {
            InsertAt(action.Element, action.Index);
            if (action.Element is Grid { Tag: int n }) _numberCounter = n + 1;
        }
        else DrawCanvas.Children.Remove(action.Element);
        _undo.Push(action);
        _dirty = true;
        UpdateEditButtons();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        CommitActiveText();
        if (DrawCanvas.Children.Count == 0) return;
        var answer = MessageBox.Show(this, Loc.Get("Editor.ResetConfirm"), Loc.Get("App.Name"),
                                     MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        ResetCanvasState();
        UpdateEditButtons();
        Status(Loc.Get("Editor.Status.Cleared"));
    }

    // ── 저장/복사 ─────────────────────────────────────────────────────────
    /// <summary>이미지 + 주석을 픽셀 단위로 합성한다.</summary>
    private BitmapSource Flatten()
    {
        CommitActiveText();

        if (DrawCanvas.Children.Count == 0) return _image!;
        DrawCanvas.UpdateLayout();
        int w = _image!.PixelWidth, h = _image.PixelHeight;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // 원본 이미지는 직접 그린다 (레이아웃 위치·줌·효과와 무관한 절대 좌표).
            dc.DrawImage(_image, new Rect(0, 0, w, h));

            // 주석은 DrawCanvas '자체 좌표계'를 브러시로 뜬다.
            // CanvasHost를 뜨면 ScrollViewer 가운데 정렬 오프셋이 딸려 들어와 결과가 밀려서
            // 잘리거나 사라진다(작은 이미지일수록 심함). DrawCanvas는 항상 (0,0)에서 시작하고
            // CanvasHost의 그림자 효과도 타지 않으므로 픽셀 밀림 없이 정확히 합성된다.
            dc.DrawRectangle(new VisualBrush(DrawCanvas)
            {
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, w, h)
            }, null, new Rect(0, 0, w, h));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_image == null || _currentItem == null || _itemLoading) return;
        try
        {
            var flat = Flatten();
            var options = S.ExportOptions();
            var copy = S.AlwaysCopyToClipboard;
            // Store one PNG for the edit, export and clipboard. An unchanged save is not an edit.
            var png = DrawCanvas.Children.Count > 0 ? CaptureService.EncodePng(flat) : null;
            bool committed = png == null || CommitImage(flat, png);
            var path = await Task.Run(() => options.Save(flat, png));
            if (!committed) { Status(Loc.Get("Editor.ExportedOnly"), error: true); return; }
            if (copy && !await CaptureService.CopyToClipboardAsync(flat, path, png))
                Status(Loc.Get("Editor.SavedCopyFailed"), error: true);
            else Status(Loc.F("Editor.Status.Saved", path));
        }
        catch (Exception ex) { ShowSaveError(ex); }
    }

    private void ShowSaveError(Exception ex) =>
        MessageBox.Show(this, $"{Loc.Get("Editor.SaveFailed")}\n{ex.Message}", Loc.Get("App.Name"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);

    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (_image == null || _itemLoading) return;
        BitmapSource flat;
        try { flat = Flatten(); }
        catch (Exception ex) { ShowSaveError(ex); return; }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.Get("Editor.SaveAsTitle"),
            FileName = $"{S.FileNamePrefix}_{DateTime.Now:yyyy-MM-dd_HHmmss}",
            Filter = $"{Loc.Get("Editor.FilterPng")}|*.png|{Loc.Get("Editor.FilterJpg")}|*.jpg|{Loc.Get("Editor.FilterBmp")}|*.bmp",
            FilterIndex = S.ImageFormat switch { "jpg" => 2, "bmp" => 3, _ => 1 },
            InitialDirectory = S.SaveFolder
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var path = dlg.FileName;
            var quality = S.JpgQuality;
            await Task.Run(() => CaptureService.SaveToFile(flat, path, quality));
            Status(Loc.F("Editor.Status.Saved", dlg.FileName));
        }
        catch (Exception ex) { ShowSaveError(ex); }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        // 편집 중 주석을 항목에 합성한 뒤(되돌리기 가능) 파일 포맷까지 포함해 복사
        if (_currentItem == null) return;
        CopyHistoryItem(_currentItem);
    }

    private void RestoreImage(bool redo)
    {
        if (_currentItem is not { } item || _itemLoading) return;
        if (redo ? !HistoryService.CanRedo(item) : !HistoryService.CanUndo(item)) return;
        if (HistoryService.Restore(item, redo) is not { } restored)
        {
            HistoryWriteFailed();
            return;
        }
        _image = restored;
        ResetCanvasState();
        _numberCounter = 1;
        ApplyImage();
        FitZoom();
        Status(Loc.Get(redo ? "Editor.Status.ImageRedo" : "Editor.Status.ImageUndo"));
    }

    // ── 캡처 목록(사이드바) ───────────────────────────────────────────────
    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        if (HistoryList.SelectedItem is HistoryItem item)
            ShowItem(item);
    }

    private void HistoryList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && HistoryList.SelectedItem is HistoryItem item)
        {
            HistoryService.Delete(item);
            e.Handled = true;
        }
        // 목록에서 바로 Ctrl+C → 다른 앱에 즉시 붙여넣기 (이미지+PNG+파일 동시 복사)
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control
                 && HistoryList.SelectedItem is HistoryItem copyItem)
        {
            CopyHistoryItem(copyItem);
            e.Handled = true;
        }
    }

    private async void CopyHistoryItem(HistoryItem item)
    {
        if (ReferenceEquals(item, _currentItem) && !FlattenPendingEdits()) return;
        var img = ReferenceEquals(item, _currentItem) ? _image : await item.LoadFullAsync();
        if (img == null) { Status(Loc.Get("Editor.LoadFailed"), error: true); return; }
        bool ok = await CaptureService.CopyToClipboardAsync(img, item.FilePath);
        Status(Loc.Get(ok ? "Editor.Status.Copied" : "Msg.CopyFailed"), error: !ok);
    }

    private void HistoryDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: HistoryItem item })
        {
            e.Handled = true;
            HistoryService.Delete(item);
        }
    }

    private void HistoryDeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryItem item)
            HistoryService.Delete(item);
    }

    private void HistoryCopy_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryItem item)
            CopyHistoryItem(item);
    }

    private async void HistorySaveOne_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryItem item) return;
        if (ReferenceEquals(item, _currentItem) && !FlattenPendingEdits()) return;
        var options = S.ExportOptions();
        try
        {
            var path = await Task.Run(() => options.Save(item));
            Status(Loc.F("Editor.Status.Saved", path));
        }
        catch (Exception ex) { ShowSaveError(ex); }
    }

    private async void HistorySaveAll_Click(object sender, RoutedEventArgs e)
    {
        if (_savingAll || !FlattenPendingEdits()) return;
        var items = HistoryService.Items.ToList();
        var options = S.ExportOptions();
        _savingAll = true;
        BtnSaveAll.IsEnabled = false;
        try
        {
            var progress = new Progress<int>(count =>
                TxtStatus.Text = Loc.F("Editor.Saving", count, items.Count));
            int saved = await Task.Run(() => SaveAll(items, options, progress));
            Status(Loc.F("Editor.Status.SavedAll", saved, items.Count), error: saved != items.Count);
        }
        finally
        {
            _savingAll = false;
            UpdateSidebarState();
        }
    }

    private static int SaveAll(List<HistoryItem> items, ImageExport options, IProgress<int> progress)
    {
        int saved = 0;
        for (int i = 0; i < items.Count; i++)
        {
            progress.Report(i + 1);
            try { options.Save(items[i]); saved++; }
            catch { /* continued, included in final count */ }
        }
        return saved;
    }

    private void HistoryDeleteAll_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryService.Items.Count == 0) return;
        var answer = MessageBox.Show(this, Loc.Get("History.DeleteAllConfirm"), Loc.Get("App.Name"),
                                     MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        _currentItem = null;   // 현재 항목 정리 로직이 재로드하지 않도록 먼저 비운다
        HistoryService.Pinned = null;
        _image = null;
        ResetCanvasState();
        _numberCounter = 1;
        HistoryService.Clear();
        ApplyImage();
        UpdateEmptyState();
    }

    private int _statusSeq;
    private async void Status(string msg, bool error = false)
    {
        int seq = ++_statusSeq;
        TxtStatus.Text = msg;
        TxtStatus.ToolTip = msg.Length == 0 ? null : msg;
        if (msg.Length == 0) return;
        TxtStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "DangerBrush" : "PrimaryDarkBrush");
        await Task.Delay(error ? 9000 : 4500);
        if (seq == _statusSeq) { TxtStatus.Text = ""; TxtStatus.ToolTip = null; }
    }
}
