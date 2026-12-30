using ClassPoints.App.Services;
using ClassPoints.App.Theme;
using ClassPoints.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace ClassPoints.App.Controls;

public sealed record ReviewImportItem(Student Student, double? Score, int Delta);

public sealed record ReviewImportOutcome(
    bool ImportAsExam,
    string ExamName,
    double FullScore,
    string? ExamDate,
    string BonusLabel,
    List<ReviewImportItem> Items);

/// <summary>
/// 手写成绩单导入前的「人工检查修正」核对窗口（两端外壳共用）。
/// 遵循项目 WinUI 3 约定：
/// - 只通过 <see cref="Dialogs.ShowAsync(ContentDialog)"/> 打开，绝不在框里再开框；
/// - 主按钮用 DeskPrimaryButton（基于 AccentButtonStyle），不直接改 Button.Background；
/// - 数字一律 NumberInput（不用 NumberBox），勾选是带 ✓ 字符的 Button（不依赖 CheckBox 文本模板）；
/// - 打字只改内存行对象，不整表重建（避免 WinUI 输入焦点被吃掉），只有改引擎规则/模式等离散操作才重画行；
/// - 所有自绘按钮/输入框设 AutomationProperties.Name。
/// </summary>
public sealed class HandwrittenReviewDialog
{
    private sealed record StudentChoice(string Display, Student? Student);

    private readonly ContentDialog _dialog;
    private readonly XamlRoot _root;
    private readonly List<HandwrittenRow> _rows;
    private readonly List<Student> _activeStudents;
    private readonly List<StudentChoice> _choices;
    private readonly List<BitmapImage> _pageImages;

    private readonly ComboBox _targetModeBox;
    private readonly StackPanel _examFieldsPanel;
    private readonly StackPanel _bonusFieldsPanel;
    private readonly TextBox _examNameBox;
    private readonly NumberInput _fullScoreInput;
    private readonly TextBox _examDateBox;
    private readonly TextBox _bonusLabelBox;
    private readonly ComboBox _convertModeBox;
    private readonly NumberInput _thresholdInput;
    private readonly NumberInput _thresholdDeltaInput;
    private readonly NumberInput _perPointsInput;
    private readonly NumberInput _coefficientInput;
    private readonly TextBlock _summaryText;
    private readonly TextBlock _errorText;
    private readonly Grid _headerGrid;
    private readonly Grid _tableHost;
    private readonly StackPanel _tableStack;
    private readonly StackPanel _rowsPanel;
    private readonly ScrollViewer _rowsScroll;
    private readonly Image _previewImage;
    private readonly TextBlock _pageText;
    private readonly StackPanel _pageSwitchPanel;

    private bool _importAsExam;
    private int _pageIndex;
    private double _imageFitWidth = 330;
    private bool _zoomed;
    private bool _loading;
    private readonly List<Action> _commitEditors = [];

    public ContentDialog Dialog => _dialog;

    internal void SwitchToExamForSnapshot()
    {
        _importAsExam = true;
        _targetModeBox.SelectedIndex = 0;
        RefreshModePanels();
        RenderRows();
    }

    internal void SwitchToBonusForSnapshot()
    {
        _importAsExam = false;
        _targetModeBox.SelectedIndex = 1;
        RefreshModePanels();
    }

    public HandwrittenReviewDialog(
        XamlRoot root,
        RecognizedSheet sheet,
        BonusConvertMode initialConvertMode,
        double initialThreshold,
        int initialThresholdDelta,
        double initialPerPoints,
        string suggestedExamName,
        double initialCoefficient = 1,
        bool preferBonusTarget = false,
        string? defaultBonusLabel = null)
    {
        _root = root;
        _rows = sheet.Rows.Select(r => r.Clone()).ToList();
        _activeStudents = App.Services.Students.ListActive().Where(s => s.Active && s.DeletedAt is null).ToList();
        _pageImages = sheet.PageImages;

        _choices = new List<StudentChoice> { new("（不入库 / 未匹配）", null) };
        foreach (var s in _activeStudents)
            _choices.Add(new StudentChoice(string.IsNullOrWhiteSpace(s.SeatText) ? s.Name : $"{s.Name}（{s.SeatText}）", s));

        // 分数均值超过 40 的大概率是百分制/150 分制考试，默认按「考试成绩」；加减分小数值默认按「平时分」
        var scoreVals = _rows.Where(r => r.Score.HasValue).Select(r => r.Score!.Value).ToList();
        _importAsExam = !preferBonusTarget && scoreVals.Count > 0 && scoreVals.Average() > 40;

        // ---- 顶部：导入方式与参数 ----
        _targetModeBox = new ComboBox
        {
            Width = 250,
            Margin = new Thickness(0, 6, 0, 0),
            Header = "导入到（人工确认后才写库）",
            SelectedIndex = _importAsExam ? 0 : 1,
        };
        _targetModeBox.Items.Add(new ComboBoxItem { Content = "考试成绩（进「考试与总评」）", Tag = "exam" });
        _targetModeBox.Items.Add(new ComboBoxItem { Content = "本周期平时分（按规则加分）", Tag = "bonus" });
        AutomationProperties.SetName(_targetModeBox, "导入目标");
        _targetModeBox.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            _importAsExam = _targetModeBox.SelectedIndex == 0;
            RefreshModePanels();
            RenderRows();
        };

        var defaultTitle = string.IsNullOrWhiteSpace(sheet.SuggestedTitle) ? suggestedExamName : sheet.SuggestedTitle!;
        _examNameBox = new TextBox
        {
            Text = defaultTitle,
            Header = "考试名称（本周期同名会覆盖重导）",
            Width = 270,
            PlaceholderText = "如：数学周练12.3",
        };
        AutomationProperties.SetName(_examNameBox, "考试名称");

        _fullScoreInput = new NumberInput
        {
            Header = "满分",
            Value = GuessFullScore(sheet.Rows),
            Minimum = 1,
            Maximum = 10000,
            BoxWidth = 70,
            Step = 10,
        };

        _examDateBox = new TextBox
        {
            Text = sheet.SuggestedDate ?? "",
            Header = "考试日期",
            PlaceholderText = "如 2026-12-03（可留空）",
            Width = 165,
        };
        AutomationProperties.SetName(_examDateBox, "考试日期");
        _examFieldsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        _examFieldsPanel.Children.Add(_examNameBox);
        _examFieldsPanel.Children.Add(_fullScoreInput);
        _examFieldsPanel.Children.Add(_examDateBox);

        _bonusLabelBox = new TextBox
        {
            Text = defaultBonusLabel ?? "周练加分",
            Header = "加分名称（写进明细）",
            Width = 140,
        };
        AutomationProperties.SetName(_bonusLabelBox, "加分名称");

        _convertModeBox = new ComboBox
        {
            Width = 176,
            Header = "分值换算",
            SelectedIndex = (int)initialConvertMode,
        };
        _convertModeBox.Items.Add(new ComboBoxItem { Content = "数字直接作加减分", Tag = 0 });
        _convertModeBox.Items.Add(new ComboBoxItem { Content = "达到分数线加固定分", Tag = 1 });
        _convertModeBox.Items.Add(new ComboBoxItem { Content = "每满 N 分加 1 分", Tag = 2 });
        AutomationProperties.SetName(_convertModeBox, "分值换算");
        _convertModeBox.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            ApplyBonusRule();
        };

        _thresholdInput = new NumberInput { Header = "分数线≥", Value = initialThreshold, Minimum = -100000, Maximum = 100000, BoxWidth = 64 };
        _thresholdDeltaInput = new NumberInput { Header = "达标加", Value = initialThresholdDelta, Minimum = -1000, Maximum = 1000, BoxWidth = 64 };
        _perPointsInput = new NumberInput { Header = "每满多少分", Value = initialPerPoints, Minimum = 1, Maximum = 100000, BoxWidth = 64 };
        _coefficientInput = new NumberInput
        {
            Header = "分数系数 ×",
            Decimals = 2, // 必须先于 Value 赋值：Clamp 在 Decimals=0 时会把小数四舍五入成整数
            Step = 0.1,
            Value = initialCoefficient,
            Minimum = 0,
            Maximum = 100,
            BoxWidth = 64,
        };
        _coefficientInput.ValueChanged += _ => ApplyBonusRule();
        _thresholdInput.ValueChanged += _ => ApplyBonusRule();
        _thresholdDeltaInput.ValueChanged += _ => ApplyBonusRule();
        _perPointsInput.ValueChanged += _ => ApplyBonusRule();

        _bonusFieldsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        _bonusFieldsPanel.Children.Add(_bonusLabelBox);
        _bonusFieldsPanel.Children.Add(_convertModeBox);
        _bonusFieldsPanel.Children.Add(_coefficientInput);
        _bonusFieldsPanel.Children.Add(_thresholdInput);
        _bonusFieldsPanel.Children.Add(_thresholdDeltaInput);
        _bonusFieldsPanel.Children.Add(_perPointsInput);

        // ---- 汇总与工具栏 ----
        _summaryText = new TextBlock { Style = Styled("DeskBodyText"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _errorText = new TextBlock { Style = Styled("DeskBodyText"), Foreground = Pal.Danger, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

        var selectMatchedBtn = SmallBtn("只勾已匹配", () =>
        {
            foreach (var r in _rows)
                r.Include = r.Kind == ScoreMatchKind.Matched && r.Matched is not null && (IsExam || r.Delta != 0) && !r.IsDuplicateOfEarlier;
            RenderRows();
        });
        var unselectAllBtn = SmallBtn("全不勾", () =>
        {
            foreach (var r in _rows) r.Include = false;
            RenderRows();
        });
        var addRowBtn = SmallBtn("+ 手动加一行", () =>
        {
            _rows.Add(new HandwrittenRow { RawName = "", RawScoreText = "", Include = false, Kind = ScoreMatchKind.Unmatched });
            RenderRows(scrollToBottom: true);
        });
        var rematchBtn = SmallBtn("重新匹配未匹配行", () =>
        {
            foreach (var r in _rows)
            {
                if (r.Kind != ScoreMatchKind.Matched) CloudSheetParser.ApplyRosterMatch(r, _activeStudents);
                RecomputeDelta(r);
            }
            RenderRows();
        });

        var toolbarBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        foreach (var b in new[] { selectMatchedBtn, unselectAllBtn, rematchBtn, addRowBtn }) toolbarBtns.Children.Add(b);

        var toolbarGrid = new Grid { ColumnSpacing = 10 };
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_summaryText, 0);
        Grid.SetColumn(toolbarBtns, 1);
        toolbarGrid.Children.Add(_summaryText);
        toolbarGrid.Children.Add(toolbarBtns);

        // ---- 表头与行列表 ----
        _headerGrid = new Grid { Padding = new Thickness(6, 0, 6, 2), ColumnSpacing = 8 };
        _tableHost = new Grid();
        _tableStack = new StackPanel { Spacing = 4 };
        _rowsPanel = new StackPanel { Spacing = 0 };
        _rowsScroll = new ScrollViewer
        {
            Content = _rowsPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Clamp(_root.Size.Height - 360, 220, 600),
            VerticalAlignment = VerticalAlignment.Top,
        };
        var rightPane = new StackPanel { Spacing = 8 };
        rightPane.Children.Add(_targetModeBox);
        rightPane.Children.Add(_examFieldsPanel);
        rightPane.Children.Add(_bonusFieldsPanel);
        rightPane.Children.Add(_errorText);
        rightPane.Children.Add(toolbarGrid);
        _tableStack.Children.Add(_headerGrid);
        _tableStack.Children.Add(_rowsScroll);
        _tableHost.Children.Add(_tableStack);

        rightPane.Children.Add(new ScrollViewer
        {
            Content = _tableHost,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        // ---- 左侧：原图对照（可切页、可放大） ----
        _previewImage = new Image { Source = _pageImages.Count > 0 ? _pageImages[0] : null, Stretch = Stretch.Uniform };
        var imgScroll = new ScrollViewer
        {
            Content = _previewImage,
            ZoomMode = ZoomMode.Enabled,
            MinZoomFactor = 0.5f,
            MaxZoomFactor = 4f,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        var imgBorder = new Border
        {
            BorderBrush = Pal.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Background = Pal.Card,
            Height = _rowsScroll.MaxHeight + 120,
            Child = imgScroll,
        };

        _pageText = new TextBlock { Text = $"1 / {Math.Max(1, _pageImages.Count)}", VerticalAlignment = VerticalAlignment.Center, Style = Styled("DeskSecondaryText") };
        var prevBtn = SmallBtn("上一页", () => SwitchPage(-1));
        var nextBtn = SmallBtn("下一页", () => SwitchPage(1));
        _pageSwitchPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _pageSwitchPanel.Children.Add(prevBtn);
        _pageSwitchPanel.Children.Add(_pageText);
        _pageSwitchPanel.Children.Add(nextBtn);
        _pageSwitchPanel.Visibility = _pageImages.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        var fitBtn = SmallBtn("适应宽度", () =>
        {
            _zoomed = false;
            _previewImage.Width = _imageFitWidth;
        });
        var zoomBtn = SmallBtn("放大看名字", () =>
        {
            _zoomed = !_zoomed;
            _previewImage.Width = _zoomed ? _imageFitWidth * 2.2 : _imageFitWidth;
        });
        var zoomRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        zoomRow.Children.Add(fitBtn);
        zoomRow.Children.Add(zoomBtn);

        var leftTopOuter = new Grid();
        leftTopOuter.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leftTopOuter.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_pageSwitchPanel, 0);
        Grid.SetColumn(zoomRow, 1);
        zoomRow.HorizontalAlignment = HorizontalAlignment.Right;
        leftTopOuter.Children.Add(_pageSwitchPanel);
        leftTopOuter.Children.Add(zoomRow);

        var leftPane = new StackPanel { Spacing = 8 };
        leftPane.Children.Add(new TextBlock { Text = "原图对照（滚轮缩放或双指捏合放大）", Style = Styled("DeskSecondaryText"), TextWrapping = TextWrapping.Wrap });
        leftPane.Children.Add(leftTopOuter);
        leftPane.Children.Add(imgBorder);

        // 提示来源引擎信息（一句就够）
        var sourceNote = new TextBlock
        {
            Text = $"识别来源：{sheet.EngineLabel}" + (string.IsNullOrWhiteSpace(sheet.Notice) ? "" : " · " + sheet.Notice) +
                   "。改姓名后按回车/点别处会自动重新匹配；核对无误再点下方「确认导入」。",
            Style = Styled("DeskSecondaryText"),
            TextWrapping = TextWrapping.Wrap,
        };

        // ---- 组装总布局并按窗口尺寸加宽 ContentDialog ----
        var winW = root.Size.Width > 0 ? root.Size.Width : 1440;
        var winH = root.Size.Height > 0 ? root.Size.Height : 860;
        var dialogW = Math.Min(1360, Math.Max(900, winW * 0.84));
        var dialogH = Math.Min(880, Math.Max(640, winH * 0.86));

        var leftW = Math.Clamp(dialogW * 0.29, 260, 370);
        _imageFitWidth = leftW - 26;
        _previewImage.Width = _imageFitWidth;

        // 加宽 ContentDialog：WinUI 模板 Border 的 Min/MaxWidth 走 ThemeResource ContentDialog*Width
        _dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = $"核对成绩单（{(_rows.Count)} 行）— 先检查修正，确认无误再导入",
            CloseButtonText = "取消（不入库）",
            PrimaryButtonText = "确认导入",
            DefaultButton = ContentDialogButton.Primary,
            PrimaryButtonStyle = Styled("DeskPrimaryButton"),
        };
        _dialog.Resources["ContentDialogMaxWidth"] = dialogW;
        _dialog.Resources["ContentDialogMinWidth"] = Math.Min(dialogW, winW - 64);
        _dialog.Resources["ContentDialogMaxHeight"] = dialogH;
        _dialog.Resources["ContentDialogMinHeight"] = Math.Min(560, winH - 120);

        var mainGrid = new Grid { ColumnSpacing = 14, MinWidth = Math.Min(dialogW - 72, winW - 110) };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(leftW) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(sourceNote, 0);
        Grid.SetColumnSpan(sourceNote, 2);
        Grid.SetRow(sourceNote, 0);
        Grid.SetColumn(leftPane, 0);
        Grid.SetRow(leftPane, 1);
        Grid.SetColumn(rightPane, 1);
        Grid.SetRow(rightPane, 1);
        mainGrid.Children.Add(sourceNote);
        mainGrid.Children.Add(leftPane);
        mainGrid.Children.Add(rightPane);

        _dialog.Content = mainGrid;
        _dialog.PrimaryButtonClick += OnPrimaryClick;
        RefreshModePanels();
    }

    public async Task<ReviewImportOutcome?> ShowAsync()
    {
        var result = await Dialogs.ShowAsync(_dialog);
        if (result != ContentDialogResult.Primary) return null;

        // 汇总平时分重复学生（勾选两行同一人时相加或合一行：考试模式已在按钮校验里拦截重复）
        var chosen = _rows
            .Where(r => r.Include && r.Matched is not null)
            .Select(r => new ReviewImportItem(r.Matched!, r.Score, r.Delta))
            .ToList();

        if (_importAsExam)
        {
            return new ReviewImportOutcome(
                true,
                _examNameBox.Text.Trim(),
                _fullScoreInput.Value,
                string.IsNullOrWhiteSpace(_examDateBox.Text) ? null : _examDateBox.Text.Trim(),
                "",
                chosen);
        }

        var merged = chosen
            .GroupBy(x => x.Student.Id)
            .Select(g => new ReviewImportItem(
                g.First().Student,
                null,
                g.Sum(x => x.Delta)))
            .Where(x => x.Delta != 0)
            .ToList();

        return new ReviewImportOutcome(
            false,
            "",
            0,
            null,
            string.IsNullOrWhiteSpace(_bonusLabelBox.Text) ? "平时分" : _bonusLabelBox.Text.Trim(),
            merged);
    }

    private bool IsExam => _importAsExam;

    private BonusConvertMode CurrentMode => (_convertModeBox.SelectedItem as ComboBoxItem)?.Tag is int m
        ? (BonusConvertMode)m : BonusConvertMode.Direct;

    private void RefreshModePanels()
    {
        _examFieldsPanel.Visibility = IsExam ? Visibility.Visible : Visibility.Collapsed;
        _bonusFieldsPanel.Visibility = IsExam ? Visibility.Collapsed : Visibility.Visible;
        _thresholdInput.Visibility = CurrentMode == BonusConvertMode.Threshold ? Visibility.Visible : Visibility.Collapsed;
        _thresholdDeltaInput.Visibility = CurrentMode == BonusConvertMode.Threshold ? Visibility.Visible : Visibility.Collapsed;
        _perPointsInput.Visibility = CurrentMode == BonusConvertMode.PerPoints ? Visibility.Visible : Visibility.Collapsed;

        if (!IsExam)
        {
            foreach (var r in _rows) RecomputeDelta(r);
        }
        RenderTable();
        RenderRows();
    }

    private void ApplyBonusRule()
    {
        if (!IsLoaded) return;
        foreach (var r in _rows)
        {
            RecomputeDelta(r);
            if (r.Kind != ScoreMatchKind.Matched) r.Include = false;
            else if (CurrentMode == BonusConvertMode.Threshold)
                r.Include = r.Score is double sc && sc * _coefficientInput.Value >= _thresholdInput.Value && r.Delta != 0 && !r.IsDuplicateOfEarlier;
            else
                r.Include = r.Score is not null && r.Delta != 0 && !r.IsDuplicateOfEarlier;
        }
        RenderRows();
    }

    private bool IsLoaded => _dialog.IsLoaded;

    private void RecomputeDelta(HandwrittenRow r)
    {
        r.Delta = HandwrittenSheetParser.ConvertScore(r.Score, CurrentMode, _thresholdInput.Value, (int)_thresholdDeltaInput.Value, _perPointsInput.Value, _coefficientInput.Value);

    }

    private void SwitchPage(int delta)
    {
        if (_pageImages.Count == 0) return;
        _pageIndex = Math.Clamp(_pageIndex + delta, 0, _pageImages.Count - 1);
        _previewImage.Source = _pageImages[_pageIndex];
        _pageText.Text = $"{_pageIndex + 1} / {_pageImages.Count}";
    }

    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        foreach (var commit in _commitEditors.ToList()) commit();
        _errorText.Visibility = Visibility.Collapsed;
        var chosen = _rows.Where(r => r.Include && r.Matched is not null).ToList();
        if (chosen.Count == 0)
        {
            args.Cancel = true;
            ShowError("还没有勾选任何已匹配学生的行。请核对「本班学生」列，未匹配行先下拉选人或勾上左框。");
            return;
        }

        if (IsExam)
        {
            if (string.IsNullOrWhiteSpace(_examNameBox.Text))
            {
                args.Cancel = true;
                ShowError("请填写「考试名称」。");
                return;
            }
            _fullScoreInput.Commit();
            var dups = chosen.GroupBy(r => r.Matched!.Id).Where(g => g.Count() > 1).Select(g => g.First().Matched!.Name).ToList();
            if (dups.Count > 0)
            {
                args.Cancel = true;
                ShowError($"这些学生被重复勾选了：{string.Join("、", dups.Take(5))}。一场考试一人只能有一条分，请取消多余行的勾选。");
                return;
            }
            var missingScores = chosen.Where(r => r.Score is null).Select(r => r.Matched!.Name).Distinct().ToList();
            if (missingScores.Count > 0)
            {
                args.Cancel = true;
                ShowError($"这些学生还没有分数：{string.Join("、", missingScores.Take(6))}。请补上分数再导入，或取消勾选（缺考学生请先取消勾选）。");
                return;
            }
        }
        else
        {
            var merged = chosen.GroupBy(r => r.Matched!.Id).Select(g => g.Sum(x => x.Delta)).Count(v => v != 0);
            if (merged == 0)
            {
                args.Cancel = true;
                ShowError("勾选行的加减分合计都是 0，入不了账。请改一下加减分或取消多余勾选。");
                return;
            }
        }
    }

    private void ShowError(string msg)
    {
        _errorText.Text = msg;
        _errorText.Visibility = Visibility.Visible;
    }

    private void ConfigureColumns(Grid grid)
    {
        grid.ColumnDefinitions.Clear();
        var widths = IsExam
            ? new double[] { 38, 110, 166, 158, -1, 50 }
            : new double[] { 38, 106, 158, 150, 150, -1, 48 };
        foreach (var w in widths)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = w < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w),
            });
        }
    }

    private double TableWidth => IsExam ? 760 : 875;

    private void RenderTable()
    {
        _tableStack.Width = TableWidth;
        _headerGrid.Width = TableWidth;
        _rowsScroll.Width = TableWidth;
        RenderHeader();
    }

    private void RenderHeader()
    {
        _headerGrid.Children.Clear();
        ConfigureColumns(_headerGrid);
        Put(_headerGrid, 0, HeaderText("勾选"));
        Put(_headerGrid, 1, HeaderText("识别姓名"));
        Put(_headerGrid, 2, HeaderText("本班学生（可改选）"));
        Put(_headerGrid, 3, HeaderText(IsExam ? "分数" : "原分数"));
        if (IsExam)
        {
            Put(_headerGrid, 4, HeaderText("核对提示"));
            Put(_headerGrid, 5, HeaderText(""));
        }
        else
        {
            Put(_headerGrid, 4, HeaderText("加减分"));
            Put(_headerGrid, 5, HeaderText("核对提示"));
            Put(_headerGrid, 6, HeaderText(""));
        }
    }

    private void RenderRows(bool scrollToBottom = false)
    {
        _loading = true;
        RenderTable();
        _rowsPanel.Children.Clear();
        _commitEditors.Clear();

        if (_rows.Count == 0)
        {
            _rowsPanel.Children.Add(new TextBlock
            {
                Text = "还没有行。点上方「+ 手动加一行」手动录入。",
                Style = Styled("DeskSecondaryText"),
                Margin = new Thickness(6, 12, 6, 12),
            });
        }

        foreach (var row in _rows)
            _rowsPanel.Children.Add(BuildRow(row));

        _loading = false;
        RefreshSummary();

        if (scrollToBottom)
        {
            _rowsScroll.DispatcherQueue.TryEnqueue(() => _rowsScroll.ChangeView(null, _rowsScroll.ScrollableHeight, null, true));
        }
    }

    private Border BuildRow(HandwrittenRow row)
    {
        var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(6, 3, 6, 3), MinHeight = 38 };
        ConfigureColumns(grid);

        var mark = new TextBlock
        {
            Text = row.Include ? "✓" : "—",
            Foreground = row.Include ? Pal.Accent : Pal.Secondary,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var checkBtn = new Button
        {
            Content = mark,
            Width = 32, Height = 32, MinWidth = 32, MinHeight = 32,
            Padding = new Thickness(0),
            Style = Styled("DeskButton"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(checkBtn, "勾选或取消此行");

        var nameBox = new TextBox
        {
            Text = row.RawName,
            Height = 32,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(nameBox, "识别姓名，修改后自动重配");

        // 学生下拉：第一项「（不入库）」，其余是全班在册学生（含座位号区分同名）
        var combo = new ComboBox
        {
            ItemsSource = _choices,
            DisplayMemberPath = "Display",
            Height = 32,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(combo, "匹配的本班学生");

        var scoreInput = new NumberInput
        {
            Decimals = 1, // 先于 Value，避免 2.5 分在初始化时被四舍五入成 3
            Value = row.Score ?? 0,
            Minimum = -10000,
            Maximum = 100000,
            BoxWidth = 88,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        if (row.Score is null) scoreInput.SetBlank();
        var deltaInput = new NumberInput
        {
            Value = row.Delta,
            Minimum = -100000,
            Maximum = 100000,
            Decimals = 0,
            BoxWidth = 88,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var hint = new TextBlock
        {
            Style = Styled("DeskSecondaryText"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 12,
        };

        void SyncRowVisual()
        {
            mark.Text = row.Include ? "✓" : "—";
            mark.Foreground = row.Include ? Pal.Accent : Pal.Secondary;
            if (IsExam)
            {
                hint.Text = row.Matched is null ? "未匹配，请下拉选人" :
                            !row.Include ? "已取消勾选" :
                            row.Score is null ? "缺分数，请补上或取消勾选" : "将写入成绩";
                hint.Foreground = (row.Matched is null || (row.Include && row.Score is null)) ? Pal.Warn : Pal.Secondary;
            }
            else if (row.IsDuplicateOfEarlier)
            {
                hint.Text = "同人重复行（已剔）";
                hint.Foreground = Pal.Warn;
            }
            else if (row.Kind == ScoreMatchKind.Summary)
            {
                hint.Text = "汇总/标题行";
                hint.Foreground = Pal.Secondary;
            }
            else if (row.Matched is null)
            {
                hint.Text = row.Kind == ScoreMatchKind.Duplicate ? "有同名，下拉选人" : "未匹配，请选人";
                hint.Foreground = Pal.Warn;
            }
            else if (row.IsFuzzyMatched || !NameNormalizer.NormalizeKey(row.RawName).Equals(NameNormalizer.NormalizeKey(row.Matched.Name)))
            {
                hint.Text = $"近似：{row.RawName}→{row.Matched.Name}";
                hint.Foreground = Pal.Warn;
            }
            else
            {
                hint.Text = row.Score is null ? "已匹配（缺分）" : "已匹配";
                hint.Foreground = Pal.Positive;
            }
            ToolTipService.SetToolTip(hint, hint.Text);
        }

        var syncing = false;
        void SetComboToStudent(Student? s)
        {
            syncing = true;
            combo.SelectedItem = _choices.FirstOrDefault(c => c.Student is not null && s is not null && c.Student.Id == s.Id) ?? _choices[0];
            syncing = false;
        }

        checkBtn.Click += (_, _) =>
        {
            row.Include = !row.Include;
            if (row.Include && row.Kind != ScoreMatchKind.Matched) row.Include = false;
            if (row.Include) row.IsDuplicateOfEarlier = false;
            SyncRowVisual();
            RefreshSummary();
        };

        void RematchFromNameBox()
        {
            var t = nameBox.Text.Trim();
            if (t == row.RawName) return;
            row.RawName = t;
            row.IsDuplicateOfEarlier = false;
            CloudSheetParser.ApplyRosterMatch(row, _activeStudents);
            RecomputeDelta(row);
            if (row.Score is double rs) scoreInput.Value = rs; else scoreInput.SetBlank();
            deltaInput.Value = row.Delta;
            SetComboToStudent(row.Matched);
            row.Include = row.Matched is not null && (IsExam || row.Delta != 0);
            SyncRowVisual();
            RefreshSummary();
        }

        nameBox.LostFocus += (_, _) => RematchFromNameBox();
        nameBox.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Enter)
            {
                RematchFromNameBox();
                args.Handled = true;
            }
        };

        SetComboToStudent(row.Matched);
        combo.SelectionChanged += (_, _) =>
        {
            if (syncing || _loading) return;
            var picked = (combo.SelectedItem as StudentChoice)?.Student;
            row.Matched = picked;
            row.Kind = picked is null ? ScoreMatchKind.Unmatched : ScoreMatchKind.Matched;
            row.IsFuzzyMatched = false;
            row.IsDuplicateOfEarlier = false;
            if (picked is null) row.Include = false;
            else row.Include = IsExam || row.Delta != 0 || CurrentMode == BonusConvertMode.Threshold;
            SyncRowVisual();
            RefreshSummary();
        };

        scoreInput.ValueChanged += v =>
        {
            row.Score = v;
            row.RawScoreText = v.ToString("0.#");
            RecomputeDelta(row);
            if (IsExam && row.Matched is not null) row.Include = true;
            else if (!IsExam && row.Matched is not null && CurrentMode != BonusConvertMode.Threshold) row.Include = row.Delta != 0;
            deltaInput.Value = row.Delta;
            SyncRowVisual();
            RefreshSummary();
        };

        deltaInput.ValueChanged += v =>
        {
            row.Delta = (int)v;
            if (row.Matched is not null) row.Include = row.Delta != 0;
            SyncRowVisual();
            RefreshSummary();
        };

        var delBtn = new Button { Content = "移除", Style = Styled("DeskButton"), Height = 28, MinWidth = 48, Padding = new Thickness(6, 0, 6, 0) };
        AutomationProperties.SetName(delBtn, "移除这一行");
        delBtn.Click += (_, _) =>
        {
            _rows.Remove(row);
            RenderRows();
        };

        Put(grid, 0, checkBtn);
        Put(grid, 1, nameBox);
        Put(grid, 2, combo);
        Put(grid, 3, scoreInput);

        _commitEditors.Add(() =>
        {
            if (scoreInput.TryCommitValue(out var sv))
            {
                row.Score = sv;
            }
            else
            {
                row.Score = null;
                scoreInput.SetBlank();
            }
            if (!IsExam) deltaInput.Commit();
            RematchFromNameBox();
        });

        if (IsExam)
        {
            Put(grid, 4, hint);
            Put(grid, 5, delBtn);
        }
        else
        {
            Put(grid, 4, deltaInput);
            Put(grid, 5, hint);
            Put(grid, 6, delBtn);
        }

        SyncRowVisual();
        return new Border
        {
            BorderBrush = Pal.Stroke,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = grid,
        };
    }

    private void RefreshSummary()
    {
        var matched = _rows.Count(r => r.Kind == ScoreMatchKind.Matched && r.Matched is not null);
        var fuzzy = _rows.Count(r => r.Kind == ScoreMatchKind.Matched && r.IsFuzzyMatched);
        var unmatched = _rows.Count(r => r.Kind is ScoreMatchKind.Unmatched or ScoreMatchKind.Duplicate);
        var checkedCount = _rows.Count(r => r.Include && r.Matched is not null);
        var dupes = _rows.Count(r => r.IsDuplicateOfEarlier);

        var extra = new List<string>();
        if (fuzzy > 0) extra.Add($"{fuzzy} 行按名单近似纠正（橙字请核对）");
        if (unmatched > 0) extra.Add($"{unmatched} 行未匹配");
        if (dupes > 0) extra.Add($"{dupes} 行同人重复已自动剔掉");

        var compact = new List<string>();
        if (fuzzy > 0) compact.Add($"{fuzzy} 行近似纠正");
        if (unmatched > 0) compact.Add($"{unmatched} 行未匹配");
        if (dupes > 0) compact.Add($"剔重 {dupes} 行");
        _summaryText.Text = $"共 {_rows.Count} 行｜匹配 {matched}｜已勾 {checkedCount}" +
                            (compact.Count > 0 ? "｜" + string.Join("、", compact) : "");
        _dialog.Title = $"核对成绩单（{(_rows.Count)} 行）— 先检查修正，确认无误再导入";
    }

    private static double GuessFullScore(List<HandwrittenRow> rows)
    {
        var max = rows.Where(r => r.Score.HasValue).Select(r => r.Score!.Value).DefaultIfEmpty(100).Max();
        if (max <= 100) return 100;
        if (max <= 120) return 120;
        return 150;
    }

    private static Button SmallBtn(string text, Action onClick)
    {
        var b = new Button { Content = text, Style = Styled("DeskButton"), Height = 30, MinWidth = 64, Padding = new Thickness(10, 0, 10, 0) };
        AutomationProperties.SetName(b, text);
        b.Click += (_, _) => onClick();
        return b;
    }

    private static TextBlock HeaderText(string text) => new()
    {
        Text = text,
        Style = Styled("DeskColumnHeader"),
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private static void Put(Grid grid, int column, FrameworkElement element)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static Style Styled(string key) => (Style)Application.Current.Resources[key];
}
