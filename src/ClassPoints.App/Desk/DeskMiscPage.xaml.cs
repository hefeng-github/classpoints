using ClassPoints.App.Controls;
using ClassPoints.App.Services;
using ClassPoints.App.Theme;
using ClassPoints.Core;
using ClassPoints.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClassPoints.App.Desk;

/// <summary>
/// 杂项页（两端共用）：手写成绩单 OCR 转加分表格 + 导入表格加平时分。
/// 入账走和记分台同一条 <see cref="EntryService.ApplyBatch"/>：一次性规则（Rule.Id 为空）
/// 落成 rule_id=NULL、source='custom'，老客户端与云端同步都认这个格式，随时可在「明细」撤销。
/// </summary>
public sealed partial class DeskMiscPage : Page
{
    private List<HandwrittenRow> _ocrRows = [];
    private List<BonusRow> _importRows = [];
    private SheetGrid? _importGrid;
    private string? _importFileName;
    private string? _importNoteLabel;
    private bool _applying;
    private bool _loadingEngine;
    private bool _recognizing;
    private string? _lastSourceLabel;

    public DeskMiscPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private static AppServices Services => App.Services;

    private static IShellHost? Shell => App.Host;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CoefficientBox.ValueChanged += _ => { if (IsLoaded && !_loadingEngine) ApplyConvertRule(); };
        MiscSeatsButton.Visibility = Services.Settings.SeatEnabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateConvertParamVisibility();
        RefreshEngineBoxAndStatus();
        RenderOcrRows();

        // 验收通道（只在 CP_SNAP 截图时读取，正常双击运行永远不进）
        if (Environment.GetEnvironmentVariable("CP_SNAP") is { Length: > 0 })
        {
            if (Environment.GetEnvironmentVariable("CP_SNAP_OCR_KIND") == "bonus")
                SheetKindBox.SelectedIndex = 1;
            if (double.TryParse(Environment.GetEnvironmentVariable("CP_SNAP_COEFF"), out var coeff))
                CoefficientBox.Value = coeff;

            var img = Environment.GetEnvironmentVariable("CP_SNAP_OCR_IMAGE");
            if (!string.IsNullOrWhiteSpace(img) && File.Exists(img))
                _ = RunOcrFileAsync(img);

            var sheet = Environment.GetEnvironmentVariable("CP_SNAP_IMPORT_FILE");
            if (!string.IsNullOrWhiteSpace(sheet) && File.Exists(sheet))
                LoadImportGrid(sheet);
        }
    }

    private void RefreshEngineBoxAndStatus()
    {
        _loadingEngine = true;
        var kind = SheetRecognitionService.CurrentEngine;
        OcrEngineBox.SelectedIndex = kind switch
        {
            ClassPoints.Data.Ocr.CloudOcrEngineKind.BaiduHandwriting => 1,
            ClassPoints.Data.Ocr.CloudOcrEngineKind.LocalOffline => 2,
            _ => 0,
        };
        _loadingEngine = false;
        RefreshEngineStatusText();
    }

    private void RefreshEngineStatusText()
    {
        var kind = SheetRecognitionService.CurrentEngine;
        var hasKeys = SheetRecognitionService.LoadKeys() is not null;
        OcrEngineStatusText.Text = kind == ClassPoints.Data.Ocr.CloudOcrEngineKind.LocalOffline
            ? "本机离线识别不联网、不耗任何云端额度；但 Windows 自带 OCR 只认工整楷体，连笔草书基本认不出。"
            : (hasKeys
                ? "已配置百度密钥（DPAPI 加密存本机）。识别图片会上传到百度云处理，没开通后付费则只用免费额度、不扣费。"
                : "还没配置百度 API Key / Secret Key。点「识别服务设置…」填一次就能用云端识别。");
    }

    private void OnOcrEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingEngine || OcrEngineBox is null) return;
        SheetRecognitionService.CurrentEngine = ((OcrEngineBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "handwriting" => ClassPoints.Data.Ocr.CloudOcrEngineKind.BaiduHandwriting,
            "local" => ClassPoints.Data.Ocr.CloudOcrEngineKind.LocalOffline,
            _ => ClassPoints.Data.Ocr.CloudOcrEngineKind.PaddleVl,
        };
        RefreshEngineStatusText();
    }

    private async void OnOcrSettingsClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        await OcrKeysDialog.ShowAsync(XamlRoot);
        RefreshEngineBoxAndStatus();
    }

    // ================= 手写成绩单转加分表格 =================

    private BonusConvertMode CurrentMode => (ConvertModeBox.SelectedItem as ComboBoxItem)?.Tag is string t
        ? t switch { "1" => BonusConvertMode.Threshold, "2" => BonusConvertMode.PerPoints, _ => BonusConvertMode.Direct }
        : BonusConvertMode.Direct;

    private void UpdateConvertParamVisibility()
    {
        var mode = CurrentMode;
        ThresholdBox.Visibility = mode == BonusConvertMode.Threshold ? Visibility.Visible : Visibility.Collapsed;
        ThresholdDeltaBox.Visibility = mode == BonusConvertMode.Threshold ? Visibility.Visible : Visibility.Collapsed;
        PerPointsBox.Visibility = mode == BonusConvertMode.PerPoints ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnConvertChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThresholdBox is null) return;   // InitializeComponent 期间字段还没建完
        UpdateConvertParamVisibility();
        if (IsLoaded) ApplyConvertRule();
    }

    private void OnSheetKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SheetKindBox is null || ThresholdBox is null) return;
        var isBonusKind = (SheetKindBox.SelectedItem as ComboBoxItem)?.Tag as string == "bonus";
        if (isBonusKind)
        {
            ConvertModeBox.SelectedIndex = 0; // 数字（含正负号）直接作加减分
            ConvertParamsPanel.Visibility = Visibility.Visible;
        }
        if (IsLoaded) ApplyConvertRule();
    }

    private bool IsSignedBonusKind => (SheetKindBox?.SelectedItem as ComboBoxItem)?.Tag as string == "bonus";

    private void ApplyConvertRule()
    {
        ThresholdBox.Commit();
        ThresholdDeltaBox.Commit();
        PerPointsBox.Commit();
        CoefficientBox.Commit();
        var mode = CurrentMode;
        var coeff = CoefficientBox.Value;
        foreach (var row in _ocrRows)
        {
            row.Delta = HandwrittenSheetParser.ConvertScore(
                row.Score, mode, ThresholdBox.Value, (int)ThresholdDeltaBox.Value, PerPointsBox.Value, coeff);
            if (row.Kind == ScoreMatchKind.Summary) row.Include = false;
            else if (mode == BonusConvertMode.Threshold)
                row.Include = row.Kind == ScoreMatchKind.Matched && row.Score * coeff >= ThresholdBox.Value && row.Delta != 0;
            else if (row.Score is not null)
                row.Include = row.Kind == ScoreMatchKind.Matched && row.Delta != 0;
        }

        RenderOcrRows();
    }

    private async void OnOcrPickClick(object sender, RoutedEventArgs e)
    {
        var path = FileDialogs.Open("选择手写成绩单（支持 PDF 或照片）", FileFilter.OcrSheet);
        if (path is not null) await RunOcrFileAsync(path);
    }

    private async void OnOcrPasteClick(object sender, RoutedEventArgs e)
    {
        if (_recognizing) return;
        await RunRecognizePipelineAsync(
            (progress, ct) => SheetRecognitionService.FromClipboardAsync(
                CurrentMode, ThresholdBox.Value, (int)ThresholdDeltaBox.Value, PerPointsBox.Value, progress, ct, CoefficientBox.Value),
            "剪贴板成绩单");
    }

    private async Task RunOcrFileAsync(string path)
    {
        if (_recognizing) return;
        _lastSourceLabel = path;
        await RunRecognizePipelineAsync(
            (progress, ct) => SheetRecognitionService.FromFileAsync(
                path, CurrentMode, ThresholdBox.Value, (int)ThresholdDeltaBox.Value, PerPointsBox.Value, progress, ct, CoefficientBox.Value),
            System.IO.Path.GetFileNameWithoutExtension(path));
    }

    private async Task RunRecognizePipelineAsync(
        Func<IProgress<string>, CancellationToken, Task<RecognizedSheet>> work,
        string fallbackExamName)
    {
        _recognizing = true;
        OcrProgressPanel.Visibility = Visibility.Visible;
        var progress = new Progress<string>(s => DispatcherQueue.TryEnqueue(() => OcrStatusText.Text = s));
        try
        {
            RecognizedSheet sheet;
            try
            {
                sheet = await work(progress, CancellationToken.None);
            }
            catch (OcrKeysMissingException)
            {
                OcrProgressPanel.Visibility = Visibility.Collapsed;
                if (XamlRoot is null || !await OcrKeysDialog.ShowAsync(XamlRoot))
                    return;
                RefreshEngineBoxAndStatus();
                OcrProgressPanel.Visibility = Visibility.Visible;
                sheet = await work(progress, CancellationToken.None);
            }

            ApplyRecognizedSheet(sheet);
            await OpenReviewAndImportAsync(sheet, fallbackExamName);
        }
        catch (Exception ex)
        {
            Services.LogError("cloud-ocr", ex);
            OcrHintText.Text = "识别失败：" + ex.Message;
            Shell?.Toast("识别失败：" + ex.Message, 9);
        }
        finally
        {
            try
            {
                if (OcrProgressPanel.IsLoaded) OcrProgressPanel.Visibility = Visibility.Collapsed;
            }
            catch { /* 窗口正在退出时不触碰已卸载的可视树 */ }
            _recognizing = false;
        }
    }

    private void ApplyRecognizedSheet(RecognizedSheet sheet)
    {
        _ocrRows = sheet.Rows.Select(r => r.Clone()).ToList();
        OcrHintText.Text = $"已用 {sheet.EngineLabel} 识别出 {_ocrRows.Count} 行；核对窗口若点了取消，结果也留在下方预览。";
        RenderOcrRows();
        RefreshEngineStatusText();
    }

    private async Task OpenReviewAndImportAsync(RecognizedSheet sheet, string fallbackExamName)
    {
        if (XamlRoot is null) return;
        var review = new HandwrittenReviewDialog(
            XamlRoot, sheet, CurrentMode,
            ThresholdBox.Value, (int)ThresholdDeltaBox.Value, PerPointsBox.Value,
            fallbackExamName,
            initialCoefficient: CoefficientBox.Value,
            preferBonusTarget: IsSignedBonusKind,
            defaultBonusLabel: IsSignedBonusKind ? "手写加减分" : null);

        // 截图验收通道：把核对弹窗单独渲染成图片后关闭，绝不写库
        if (Environment.GetEnvironmentVariable("CP_SNAP") is { Length: > 0 } snapDir)
        {
            var showTask = review.ShowAsync();
            review.SwitchToExamForSnapshot();
            await Task.Delay(1500);
            await Snapshot.SaveAsync(review.Dialog, System.IO.Path.Combine(snapDir, "dialog-review.png"));
            review.SwitchToBonusForSnapshot();
            await Task.Delay(400);
            await Snapshot.SaveAsync(review.Dialog, System.IO.Path.Combine(snapDir, "dialog-review-bonus.png"));
            try { review.Dialog.Hide(); } catch { /* 已关闭 */ }
            await showTask;
            await File.WriteAllTextAsync(System.IO.Path.Combine(snapDir, "dialog-review.done"), "done");
            return;
        }

        var outcome = await review.ShowAsync();
        if (outcome is null)
        {
            Shell?.Toast("已取消导入，识别结果留在下方预览，可继续改或导出加分 Excel", 5);
            return;
        }

        try
        {
            if (outcome.ImportAsExam)
            {
                var rows = outcome.Items
                    .Select(i => (i.Student.Id, i.Score, false))
                    .ToList();
                var result = Services.Exams.ImportScores(
                    Services.CurrentPeriod.Id, outcome.ExamName, outcome.FullScore,
                    outcome.ExamDate, rows, _lastSourceLabel);
                Services.Audit.Add("exam.import", null, result.ExamId,
                    $"{outcome.ExamName}（手写识别核对导入）：写入 {result.Written} 人");
                Services.Session.Touch();
                Shell?.Toast(
                    $"已导入「{outcome.ExamName}」{result.Written} 人的成绩到本周期「考试与总评」，可在那里改满分或删除",
                    7);
            }
            else
            {
                ApplyReviewedBonusDirectly(outcome.Items, outcome.BonusLabel);
            }
        }
        catch (Exception ex)
        {
            Services.LogError("review-import", ex);
            Shell?.Toast("导入失败：" + ex.Message, 8);
        }
    }

    private void ApplyReviewedBonusDirectly(List<ReviewImportItem> items, string label)
    {
        if (items.Count == 0)
        {
            Shell?.Toast("勾选的行没有可入账的加减分");
            return;
        }
        var total = items.Sum(x => x.Delta);
        var lines = items.Select(m =>
        {
            var r = new Rule { Id = "", Label = label, Delta = m.Delta };
            return new AwardLine(m.Student.Id, r, m.Delta, ForceOverCap: true, $"手写成绩单核对（原分 {m.Score:0.#}）");
        }).ToList();
        var outcome = Services.Entries.ApplyBatch(lines, Services.Operator, "desk.misc", Services.CurrentPeriod.Id);
        Services.Audit.Add("points.import", null, outcome.BatchId,
            $"{label}（手写识别核对导入）：{outcome.Count} 人，合计 {outcome.Total}");
        Shell?.Toast($"已入账 {outcome.Count} 人（合计 {(outcome.Total >= 0 ? "+" : "")}{outcome.Total} 分）到「{Services.PeriodName}」，需要改动可到「明细」撤销", 8);
        Services.Session.Touch();
    }

    private void ApplyOcrOutcome(OcrOutcome outcome, string sourceLabel)
    {
        _ocrRows = HandwrittenSheetParser.ParseTokens(
            outcome.Tokens,
            Services.Students.ListActive(),
            CurrentMode, ThresholdBox.Value, (int)ThresholdDeltaBox.Value, PerPointsBox.Value);

        OcrHintText.Text = $"已识别「{sourceLabel}」（引擎 {outcome.EngineLanguage}）：共解析出 {_ocrRows.Count} 行，改姓名后点「重新匹配姓名」。";
        if (!outcome.ChineseEngine)
            OcrHintText.Text += " 注意：这台电脑未安装中文 OCR 语言包，中文姓名可能认不准（可手动改上方姓名栏）。";
        if (outcome.Tokens.Count > 0 && _ocrRows.Count == 0)
            Shell?.Toast("读到了文字，但没配出「姓名 + 数字」的行。可点下方「手动加一行」补。", 7);
        else if (_ocrRows.Count > 0)
            Shell?.Toast($"识别出 {_ocrRows.Count} 行，已勾 {CountOcrChecked()} 行", 4);

        UpdateOcrSummary();
        RenderOcrRows();
    }

    private int CountOcrChecked() => _ocrRows.Count(r => r.Include && r.Matched is not null && r.Delta != 0);

    private void UpdateOcrSummary()
    {
        var matched = _ocrRows.Count(r => r.Kind == ScoreMatchKind.Matched);
        var unMatched = _ocrRows.Count(r => r.Kind is ScoreMatchKind.Unmatched or ScoreMatchKind.Duplicate);
        var invalid = _ocrRows.Count(r => r.Kind == ScoreMatchKind.Matched && string.IsNullOrWhiteSpace(r.RawScoreText));
        var checkedCount = CountOcrChecked();
        var sum = _ocrRows.Where(r => r.Include && r.Matched is not null).Sum(r => r.Delta);

        OcrSummaryText.Text = $"共 {_ocrRows.Count} 行 · 已匹配 {matched} 人" +
                              (unMatched > 0 ? $" · {unMatched} 行未匹配/同名" : "") +
                              (invalid > 0 ? $" · {invalid} 行缺分数" : "") +
                              $"\n已勾选可入账 {checkedCount} 人，合计 {(sum >= 0 ? "+" : "")}{sum} 分";
    }

    private void RenderOcrRows()
    {
        OcrRowsPanel.Children.Clear();
        var hasRows = _ocrRows.Count > 0;
        OcrToolbar.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
        OcrPreviewHeader.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;

        if (!hasRows)
        {
            OcrRowsPanel.Children.Add(new TextBlock
            {
                Text = "还没有识别结果。点右上「选择图片识别…」或「粘贴图片识别」，也可以先「手动加一行」。" +
                       "识别出的数字就是分数，旁边填好的「加减分」才是最后入账的分。",
                Style = Styled("DeskSecondaryText"),
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(6, 8, 6, 4),
            });
            return;
        }

        UpdateOcrSummary();

        foreach (var row in _ocrRows)
        {
            var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(6, 3, 6, 3), MinHeight = 38 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(156) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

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
            AutomationProperties.SetName(checkBtn, "勾选此行");
            checkBtn.Click += (_, _) =>
            {
                row.Include = !row.Include;
                mark.Text = row.Include ? "✓" : "—";
                mark.Foreground = row.Include ? Pal.Accent : Pal.Secondary;
                UpdateOcrSummary();
            };
            Put(grid, 0, checkBtn);

            var nameBox = new TextBox
            {
                Text = row.RawName,
                Height = 32,
                VerticalAlignment = VerticalAlignment.Center,
            };
            nameBox.TextChanged += (_, _) => row.RawName = nameBox.Text;
            AutomationProperties.SetName(nameBox, "行姓名");
            Grid.SetColumn(nameBox, 1);
            grid.Children.Add(nameBox);

            Put(grid, 2, BuildOcrStatusCell(row));
            Put(grid, 3, new TextBlock
            {
                Text = row.DisplayScore,
                Style = Styled("DeskSecondaryText"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var deltaInput = new NumberInput
            {
                Value = row.Delta,
                Minimum = -100000,
                Maximum = 100000,
                BoxWidth = 104,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            deltaInput.ValueChanged += v =>
            {
                row.Delta = (int)v;
                UpdateOcrSummary();
            };
            Put(grid, 4, deltaInput);

            var del = new Button { Content = "移除", Style = Styled("DeskButton"), Height = 28, MinWidth = 54 };
            del.Click += (_, _) =>
            {
                _ocrRows.Remove(row);
                RenderOcrRows();
            };
            Put(grid, 5, del);

            OcrRowsPanel.Children.Add(new Border
            {
                BorderBrush = Pal.Stroke,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = grid,
            });
        }
    }

    private FrameworkElement BuildOcrStatusCell(HandwrittenRow row)
    {
        if (row.Kind == ScoreMatchKind.Duplicate && row.Candidates.Count > 0)
        {
            var options = row.Candidates.Select(s =>
                string.IsNullOrEmpty(s.SeatText) ? s.Name : $"{s.Name}（{s.SeatText}）").ToList();
            var combo = new ComboBox { ItemsSource = options, MinWidth = 150, Height = 32, SelectedIndex = 0 };
            AutomationProperties.SetName(combo, "同名学生选择");
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex < 0 || combo.SelectedIndex >= row.Candidates.Count) return;
                row.Matched = row.Candidates[combo.SelectedIndex];
                row.Kind = ScoreMatchKind.Matched;
                row.Include = row.Delta != 0;
                UpdateOcrSummary();
            };
            return combo;
        }

        return new TextBlock
        {
            Text = row.Kind switch
            {
                ScoreMatchKind.Matched => $"已匹配：{row.Matched?.Name}" +
                                          (string.IsNullOrWhiteSpace(row.RawScoreText) ? "（缺分数）" : ""),
                ScoreMatchKind.Summary => "汇总/标题行，已忽略",
                _ => string.IsNullOrWhiteSpace(row.RawName) ? "填姓名" : "名单里没有这个人",
            },
            Style = Styled("DeskSecondaryText"),
            Foreground = row.Kind == ScoreMatchKind.Matched ? Pal.Positive : Pal.Warn,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
    }

    private void OnRematchClick(object sender, RoutedEventArgs e)
    {
        ThresholdBox.Commit();
        var active = Services.Students.ListActive();
        foreach (var row in _ocrRows)
        {
            row.ApplyMatch(active);
            if (row.Kind == ScoreMatchKind.Matched)
                row.Include = row.Delta != 0;
        }
        RenderOcrRows();
    }

    private void OnSelectMatchedClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _ocrRows)
            row.Include = row.Kind == ScoreMatchKind.Matched && row.Delta != 0;
        RenderOcrRows();
    }

    private void OnAddRowClick(object sender, RoutedEventArgs e)
    {
        _ocrRows.Add(new HandwrittenRow { RawName = "", RawScoreText = "手填", Kind = ScoreMatchKind.Unmatched });
        RenderOcrRows();
    }

    private List<(Student Student, int Delta, string Note)> CollectCheckedOcr()
    {
        return _ocrRows
            .Where(r => r.Include && r.Matched is not null && r.Delta != 0)
            .Select(r => (r.Matched!, r.Delta, $"原分 {r.DisplayScore}"))
            .ToList();
    }

    private async void OnExportBonusClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var rows = CollectCheckedOcr();
            if (rows.Count == 0)
            {
                Shell?.Toast("勾选的行里还没有已匹配学生的非零加减分，先检查「匹配情况」列", 6);
                return;
            }

            var path = FileDialogs.Save("保存加分表格",
                $"{Services.ClassName}-加分表-{DateTime.Today:yyyyMMdd}", FileFilter.Excel, "xlsx");
            if (path is null) return;

            // 同一学生出现两行时合并分值，导出的表干干净净
            var merged = rows
                .GroupBy(r => r.Student.Id)
                .Select(g => new BonusExportRow(g.First().Student.Name, g.Sum(x => x.Delta),
                    string.Join("；", g.Select(x => x.Note).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct())))
                .Where(r => r.Delta != 0)
                .ToList();

            await File.WriteAllBytesAsync(path, BonusSheetExport.Build(merged));
            Services.Audit.Add("bonus.export", null, Path.GetFileName(path), $"{merged.Count} 人");
            Shell?.Toast($"已导出加分表格（{merged.Count} 人）到 " + path + "，也可直接用下面的「选择表格导入」入账", 7);
        }
        catch (Exception ex)
        {
            Services.LogError("bonus-export", ex);
            Shell?.Toast("导出失败：" + ex.Message, 6);
        }
    }

    private async void OnApplyOcrClick(object sender, RoutedEventArgs e)
    {
        var rows = CollectCheckedOcr();
        await ConfirmAndApplyAsync(rows, "手写成绩单加分", "平时分（成绩单折算）");
    }

    // ================= 导入表格加平时分 =================

    private void OnTemplateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = FileDialogs.Save("保存填写模板", "加减分导入模板", FileFilter.Excel, "xlsx");
            if (path is null) return;
            var names = Services.Students.ListActive().Select(s => s.Name).ToList();
            File.WriteAllBytes(path, BonusSheetExport.BuildTemplate(names));
            Shell?.Toast("模板已保存：" + path + "（已预填前几位学生姓名作示例，可改掉）", 5);
        }
        catch (Exception ex)
        {
            Services.LogError("bonus-template", ex);
            Shell?.Toast("保存模板失败：" + ex.Message, 6);
        }
    }

    private void OnPickBonusSheetClick(object sender, RoutedEventArgs e)
    {
        var picked = FileDialogs.Open("选择加减分表格", FileFilter.Sheet);
        if (picked is not null) LoadImportGrid(picked);
    }

    private void LoadImportGrid(string path)
    {
        try
        {
            var grid = path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                ? CsvFile.Read(path)
                : ExcelReader.Read(path);

            if (grid.RowCount == 0)
            {
                Shell?.Toast("这个表格是空的");
                return;
            }

            _importGrid = grid;
            _importFileName = path;
            ImportLabelBox.Text = "平时分";
            ImportArea.Visibility = Visibility.Visible;

            var layout = BonusSheetParser.DetectLayout(grid);
            _loadingCols = true;
            ImportNameColBox.ItemsSource = layout.Columns;
            ImportNameColBox.SelectedIndex = System.Math.Max(0, layout.NameColumn);
            ImportDeltaColBox.ItemsSource = layout.Columns;
            ImportDeltaColBox.SelectedIndex = System.Math.Max(0, layout.DeltaColumn);
            _loadingCols = false;

            ReparseImport(layout.HeaderRow, layout.NoteColumn);
        }
        catch (Exception ex)
        {
            Services.LogError("bonus-read", ex);
            Shell?.Toast("读表格失败：" + ex.Message, 6);
        }
    }

    private bool _loadingCols;
    private int _importHeaderRow = 0;

    private void OnImportColumnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCols || _importGrid is null) return;
        if (ImportNameColBox.SelectedIndex < 0 || ImportDeltaColBox.SelectedIndex < 0) return;
        if (ImportNameColBox.SelectedIndex == ImportDeltaColBox.SelectedIndex)
        {
            Shell?.Toast("姓名列和分值列不能选同一列", 4);
            return;
        }

        ReparseImport(_importHeaderRow, _importRows.Count > 0 ? FindCurrentNoteCol() : -1);
    }

    private int FindCurrentNoteCol()
    {
        if (_importGrid is null) return -1;
        var l = BonusSheetParser.DetectLayout(_importGrid);
        return l.HeaderRow == _importHeaderRow ? l.NoteColumn : -1;
    }

    private void ReparseImport(int headerRow, int noteCol)
    {
        if (_importGrid is null) return;
        _importHeaderRow = headerRow;

        var cols = _importGrid.ColumnCount > 0
            ? Enumerable.Range(0, _importGrid.ColumnCount).Select(c => new ColumnOption(c,
                _importGrid.Cell(System.Math.Max(0, headerRow), c).Trim(), "")).ToList()
            : new List<ColumnOption>();

        var layout = new BonusSheetLayout(headerRow,
            ImportNameColBox.SelectedIndex, ImportDeltaColBox.SelectedIndex, noteCol, cols);

        var parsed = BonusSheetParser.Parse(_importGrid, Services.Students.ListActive(), layout);
        _importRows = parsed.Rows.ToList();
        _importNoteLabel = string.IsNullOrWhiteSpace(ImportLabelBox.Text) ? "平时分" : ImportLabelBox.Text.Trim();

        _loadingCols = true;
        ImportNameColBox.ItemsSource = layout.Columns;
        ImportNameColBox.SelectedIndex = layout.NameColumn;
        ImportDeltaColBox.ItemsSource = layout.Columns;
        ImportDeltaColBox.SelectedIndex = layout.DeltaColumn;
        _loadingCols = false;

        RenderImportRows();
    }

    private void RenderImportRows()
    {
        ImportRowsPanel.Children.Clear();
        var rows = _importRows;
        var importable = rows.Count(r => r.Importable);
        var total = rows.Where(r => r.Importable).Sum(r => r.Delta);
        ImportSummaryText.Text = $"可入账 {importable} 人，合计 {(total >= 0 ? "+" : "")}{total} 分" +
                                 (rows.Count - importable > 0 ? $" · 另有 {rows.Count - importable} 行未勾入（未匹配/0 分/分值无效）" : "");

        foreach (var row in rows)
        {
            var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(6, 3, 6, 3), MinHeight = 36 };
            foreach (var w in new double[] { 48, 150, 0, 90, 200 })
                grid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = w == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w),
                });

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
                IsEnabled = row.Kind != ScoreMatchKind.Summary && row.ValidDelta,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(checkBtn, "勾选此行");
            checkBtn.Click += (_, _) =>
            {
                row.Include = !row.Include;
                mark.Text = row.Include ? "✓" : "—";
                mark.Foreground = row.Include ? Pal.Accent : Pal.Secondary;
                RefreshImportSummaryOnly();
            };
            Put(grid, 0, checkBtn);

            Put(grid, 1, new TextBlock { Text = row.RawName, Style = Styled("DeskBodyText"), VerticalAlignment = VerticalAlignment.Center });

            if (row.Kind == ScoreMatchKind.Duplicate && row.Candidates.Count > 0)
            {
                var options = row.Candidates.Select(s => $"{s.Name}（{s.SeatText}）").ToList();
                var combo = new ComboBox { ItemsSource = options, Height = 32, SelectedIndex = -1, PlaceholderText = "同名，选人" };
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedIndex < 0 || combo.SelectedIndex >= row.Candidates.Count) return;
                    row.Matched = row.Candidates[combo.SelectedIndex];
                    row.Kind = ScoreMatchKind.Matched;
                    row.Include = row.Delta != 0;
                    RefreshImportSummaryOnly();
                };
                Put(grid, 2, combo);
            }
            else
            {
                Put(grid, 2, new TextBlock
                {
                    Text = row.Kind switch
                    {
                        ScoreMatchKind.Matched => row.Delta == 0 ? "0 分，不入账" : $"已匹配：{row.Matched?.Name}",
                        ScoreMatchKind.Summary => "汇总行，忽略",
                        ScoreMatchKind.Invalid => "分值无效（要写数字，正加负扣）",
                        _ => "名单里没有这个人",
                    },
                    Style = Styled("DeskSecondaryText"),
                    Foreground = row.Kind == ScoreMatchKind.Matched && row.Delta != 0 ? Pal.Positive : Pal.Secondary,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            Put(grid, 3, new TextBlock
            {
                Text = row.ValidDelta ? row.DeltaText : row.RawValue,
                Style = Styled("DeskBodyText"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            });
            Put(grid, 4, new TextBlock
            {
                Text = row.RawNote,
                Style = Styled("DeskSecondaryText"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            ImportRowsPanel.Children.Add(new Border
            {
                BorderBrush = Pal.Stroke,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = grid,
            });
        }
    }

    private void RefreshImportSummaryOnly()
    {
        var rows = _importRows;
        var importable = rows.Count(r => r.Importable);
        var total = rows.Where(r => r.Importable).Sum(r => r.Delta);
        ImportSummaryText.Text = $"可入账 {importable} 人，合计 {(total >= 0 ? "+" : "")}{total} 分" +
                                 (rows.Count - importable > 0 ? $" · 另有 {rows.Count - importable} 行未勾入（未匹配/0 分/分值无效）" : "");
    }

    private void OnCloseImportClick(object sender, RoutedEventArgs e)
    {
        ImportArea.Visibility = Visibility.Collapsed;
        _importGrid = null;
        _importRows = [];
    }

    private async void OnApplyImportClick(object sender, RoutedEventArgs e)
    {
        var items = _importRows
            .Where(r => r.Importable)
            .Select(r => (r.Matched!, r.Delta, r.RawNote))
            .ToList();
        var label = string.IsNullOrWhiteSpace(ImportLabelBox.Text) ? "平时分" : ImportLabelBox.Text.Trim();
        await ConfirmAndApplyAsync(items, label, label);
    }

    // ================= 入账 =================

    private async Task ConfirmAndApplyAsync(
        List<(Student Student, int Delta, string Note)> items, string confirmTitle, string ruleLabel)
    {
        if (_applying) return;

        var merged = items
            .GroupBy(i => i.Student.Id)
            .Select(g => (Student: g.First().Student, Delta: g.Sum(x => x.Delta),
                Note: string.Join("；", g.Select(x => x.Note).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct())))
            .Where(x => x.Delta != 0)
            .ToList();

        if (merged.Count == 0)
        {
            Shell?.Toast("勾选的行没有可入账的加减分（都已匹配学生且分值不为 0 才会入账）", 6);
            return;
        }

        var total = merged.Sum(x => x.Delta);
        var preview = string.Join("\n", merged.Take(12).Select(x =>
            $"{x.Student.Name}  {(x.Delta >= 0 ? "+" : "")}{x.Delta}" + (string.IsNullOrEmpty(x.Note) ? "" : $"（{x.Note}）")));
        if (merged.Count > 12) preview += $"\n…… 以及另外 {merged.Count - 12} 人";

        if (Shell is null) return;
        var ok = await Shell.ConfirmAsync(confirmTitle,
            $"记入当前周期「{Services.PeriodName}」，加分项名称「{ruleLabel}」。\n" +
            $"共 {merged.Count} 人，合计 {(total >= 0 ? "+" : "")}{total} 分。记错可在「明细」里撤销。\n\n{preview}",
            "确认入账", "取消");
        if (!ok) return;

        _applying = true;
        try
        {
            var lines = merged.Select(m =>
            {
                var r = new Rule { Id = "", Label = ruleLabel, Delta = m.Delta };
                return new AwardLine(m.Student.Id, r, m.Delta, ForceOverCap: true,
                    string.IsNullOrWhiteSpace(m.Note) ? null : m.Note);
            }).ToList();

            var outcome = Services.Entries.ApplyBatch(lines, Services.Operator, "desk.misc", Services.CurrentPeriod.Id);
            Services.Audit.Add("points.import", null, outcome.BatchId,
                $"{ruleLabel}：{outcome.Count} 人，合计 {outcome.Total}");

            Shell.Toast($"已入账 {outcome.Count} 人（合计 {(outcome.Total >= 0 ? "+" : "")}{outcome.Total} 分）到「{Services.PeriodName}」，需要改动可到「明细」撤销", 7);
            Services.Session.Touch();
        }
        catch (Exception ex)
        {
            Services.LogError("bonus-apply", ex);
            Shell?.Toast("入账失败：" + ex.Message, 8);
        }
        finally
        {
            _applying = false;
        }
    }

    // ================= 小工具 =================

    private static Style Styled(string key) => (Style)Application.Current.Resources[key];

    private static void Put(Grid grid, int column, FrameworkElement element)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private void OnOpenCountersClick(object sender, RoutedEventArgs e) => Shell?.Navigate(AppNav.Counters);

    private void OnOpenAdvancedBonusClick(object sender, RoutedEventArgs e) => Shell?.Navigate(AppNav.AdvancedBonus);

    private void OnOpenSeatsClick(object sender, RoutedEventArgs e) => Shell?.Navigate(AppNav.Seats);
}
