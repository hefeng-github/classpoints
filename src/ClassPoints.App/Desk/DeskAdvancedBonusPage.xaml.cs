using System.Globalization;
using ClassPoints.App.Controls;
using ClassPoints.App.Services;
using ClassPoints.App.Theme;
using ClassPoints.Core;
using ClassPoints.Data;
using ClassPoints.Data.Ocr;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClassPoints.App.Desk;

/// <summary>
/// 高级加分工作台（大屏/电脑共用页面）：多份表格 + OCR + 班级现有数据 → 公式运算 → 核对入账。
///
/// 存储边界：原始导入数据、OCR 结果、公式和草稿只写本机表 advanced_bonus_workspaces（不进 outbox、不同步）。
/// 只有最后确认入账时，勾选学生的加减分才走 EntryService.ApplyBatch 落普通积分流水（可在明细撤销）。
/// </summary>
public sealed partial class DeskAdvancedBonusPage : Page
{
    private sealed record OptionItem(string Display, string Kind, string? RefId)
    {
        public override string ToString() => Display;
    }

    private sealed record MetricChoice(string Display, string MetricId)
    {
        public override string ToString() => Display;
    }

    private sealed record SampleChoice(string StudentId, string Display)
    {
        public override string ToString() => Display;
    }

    private readonly AdvancedBonusStore _store;
    private AdvancedBonusWorkspace _ws = new();
    private string _classKey = "";
    private AdvancedCalculationSummary? _summary;
    private Dictionary<string, Dictionary<string, double?>> _lastValues = new(StringComparer.Ordinal);
    private readonly List<(NumberInput Input, AdvancedResultRow Row)> _deltaInputs = [];
    private readonly List<NumberInput> _bandNumberInputs = [];

    private bool _loadedOnce;
    private bool _loadingUi;
    private bool _formulaAuto = true;
    private string _handledFormulaText = "";
    private bool _ocrRunning;
    private bool _applying;

    // 图形积木编辑状态
    private bool _isVisualMode = true;
    private int _blockCursor = -1; // -1 表示末尾（追加）
    private int _selectedBlockIndex = -1;
    private bool _renderingBlocks;
    private bool _renderingBands;

    public DeskAdvancedBonusPage()
    {
        InitializeComponent();
        _store = new AdvancedBonusStore(App.Services.Db);
        InitParamInputs();
        BuildFormulaButtons();
        BuildVisualPalettes();
        FormulaBox.KeyDown += (_, ev) => { if (ev.Key == Windows.System.VirtualKey.Enter) OnCalculateClick(this, new RoutedEventArgs()); };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private static AppServices Services => App.Services;
    private static IShellHost? Shell => App.Host;

    private static string ClassKeyOf(AppServices s)
    {
        var code = s.Settings.ClassCode;
        return string.IsNullOrWhiteSpace(code) ? s.Db.DbPath : code;
    }

    // ================= 初始化与装载 =================

    private void InitParamInputs()
    {
        void Setup(NumberInput n, int decimals, double min, double max, double step, double val, double width = 86)
        {
            n.Decimals = decimals;
            n.Minimum = min;
            n.Maximum = max;
            n.Step = step;
            n.Value = val;
            n.BoxWidth = width;
        }

        Setup(CoeffInput, 4, -10000, 10000, 0.05, 0.1, 90);
        Setup(OffsetInput, 2, -100000, 100000, 1, 0, 90);
        Setup(ThresholdInput, 2, -100000, 100000, 5, 90, 90);
        Setup(PassDeltaInput, 0, -10000, 10000, 1, 5, 80);
        Setup(FailDeltaInput, 0, -10000, 10000, 1, 0, 80);
        Setup(PerPointsInput, 2, 0.01, 1000000, 1, 10, 90);
        Setup(PerBonusInput, 2, -10000, 10000, 1, 1, 80);
        Setup(UnrankedDeltaInput, 0, -10000, 10000, 1, 0, 80);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce) return;
        _loadedOnce = true;
        _classKey = ClassKeyOf(Services);

        _ws = _store.Load(_classKey) ?? new AdvancedBonusWorkspace();
        _formulaAuto = string.IsNullOrWhiteSpace(_ws.Formula);
        if (string.IsNullOrWhiteSpace(_ws.BonusLabel)) _ws.BonusLabel = "综合表现加分";

        _loadingUi = true;
        try
        {
            FormulaBox.Text = _ws.Formula;
            BonusLabelBox.Text = _ws.BonusLabel;
            SelectComboByTag(ConvertModeBox, _ws.ConvertMode.ToString());
            SelectComboByTag(MissingModeBox, _ws.MissingAsZero ? "zero" : "skip");
            SelectComboByTag(RoundModeBox, _ws.RoundMode.ToString());
            CoeffInput.Value = _ws.Coefficient;
            OffsetInput.Value = _ws.Offset;
            ThresholdInput.Value = _ws.Threshold;
            PassDeltaInput.Value = _ws.PassDelta;
            FailDeltaInput.Value = _ws.FailDelta;
            PerPointsInput.Value = _ws.PerPoints;
            PerBonusInput.Value = _ws.PerBonus;
            UnrankedDeltaInput.Value = _ws.UnrankedDelta;
            SelectComboByTag(RankOrderBox, _ws.RankOrder.ToString());
            PopulateSampleStudents();
            CurrentPeriodText.Text = $"记入周期：{Services.CurrentPeriod.TitleText}（{Services.ClassName}）";
        }
        finally
        {
            _loadingUi = false;
        }

        CoeffInput.ValueChanged += OnNumberParamChanged;
        OffsetInput.ValueChanged += OnNumberParamChanged;
        ThresholdInput.ValueChanged += OnNumberParamChanged;
        PassDeltaInput.ValueChanged += OnNumberParamChanged;
        FailDeltaInput.ValueChanged += OnNumberParamChanged;
        PerPointsInput.ValueChanged += OnNumberParamChanged;
        PerBonusInput.ValueChanged += OnNumberParamChanged;
        UnrankedDeltaInput.ValueChanged += OnNumberParamChanged;

        RefreshEngineUi();
        PopulateExistingChoices();
        RenderDatasets();
        RenderVariables();
        RenderRankBandsPanel();
        RenderResultHeader();
        UpdateConvertPanelVisibility();
        _blockCursor = -1;
        Recalculate();
        UpdateDraftStatusText("已读取本机草稿（或新草稿）");

        // 验收通道（只在 CP_SNAP 截图时启用，正常双击运行绝不进）：预置表格便于界面截图核对
        if (Environment.GetEnvironmentVariable("CP_SNAP") is { Length: > 0 })
        {
            var files = Environment.GetEnvironmentVariable("CP_SNAP_ADV_FILES");
            if (!string.IsNullOrWhiteSpace(files))
            {
                ImportSpreadsheetFiles(files.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                var f = Environment.GetEnvironmentVariable("CP_SNAP_ADV_FORMULA");
                if (!string.IsNullOrWhiteSpace(f))
                {
                    FormulaBox.Text = f;
                    _formulaAuto = false;
                }
                Recalculate();
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_loadedOnce) return;
        SaveDraft(silent: true);
    }

    private static void SelectComboByTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if ((item.Tag as string) == tag)
            {
                box.SelectedItem = item;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private void UpdateDraftStatusText(string prefix = "上次自动保存")
    {
        DraftStatusText.Text = $"{prefix}：{DateTime.Now:HH:mm:ss} · 只存这台电脑，不进同步队列";
    }

    private void SaveDraft(bool silent)
    {
        try
        {
            SyncUiToWorkspace();
            _store.Save(_classKey, _ws);
            UpdateDraftStatusText(silent ? "已自动保存本机草稿" : "已手动保存本机草稿");
        }
        catch (Exception ex)
        {
            Services.LogError("advanced-bonus-save", ex);
            if (!silent) Shell?.Toast("保存本机草稿失败：" + ex.Message, 6);
        }
    }

    private void SyncUiToWorkspace()
    {
        _handledFormulaText = FormulaBox.Text ?? "";
        _ws.Formula = _handledFormulaText;
        if (string.IsNullOrWhiteSpace(_ws.BonusLabel)) _ws.BonusLabel = "综合表现加分";
        ReadParamsToWs();
    }

    private void ReadParamsToWs()
    {
        var cmTag = (ConvertModeBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (Enum.TryParse<AdvancedConvertMode>(cmTag, out var cm)) _ws.ConvertMode = cm;
        _ws.MissingAsZero = (MissingModeBox.SelectedItem as ComboBoxItem)?.Tag as string != "skip";
        var rmTag = (RoundModeBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (Enum.TryParse<AdvancedRoundMode>(rmTag, out var rm)) _ws.RoundMode = rm;
        _ws.Coefficient = CoeffInput.Value;
        _ws.Offset = OffsetInput.Value;
        _ws.Threshold = ThresholdInput.Value;
        _ws.PassDelta = PassDeltaInput.Value;
        _ws.FailDelta = FailDeltaInput.Value;
        _ws.PerPoints = PerPointsInput.Value;
        _ws.PerBonus = PerBonusInput.Value;
        _ws.UnrankedDelta = UnrankedDeltaInput.Value;
        if (RankMetricBox?.SelectedItem is MetricChoice mc) _ws.RankMetricId = mc.MetricId;
        var roTag = (RankOrderBox?.SelectedItem as ComboBoxItem)?.Tag as string;
        if (Enum.TryParse<AdvancedRankOrder>(roTag, out var ro)) _ws.RankOrder = ro;
        UpdateConvertPanelVisibility();
    }

    private void UpdateConvertPanelVisibility()
    {
        if (ScaleOffsetPanel is null) return;
        ScaleOffsetPanel.Visibility = _ws.ConvertMode == AdvancedConvertMode.ScaleOffset ? Visibility.Visible : Visibility.Collapsed;
        ThresholdPanel.Visibility = _ws.ConvertMode == AdvancedConvertMode.Threshold ? Visibility.Visible : Visibility.Collapsed;
        PerPointsPanel.Visibility = _ws.ConvertMode == AdvancedConvertMode.PerPoints ? Visibility.Visible : Visibility.Collapsed;
        RankBandsPanel.Visibility = _ws.ConvertMode == AdvancedConvertMode.RankBands ? Visibility.Visible : Visibility.Collapsed;
    }

    // ================= 数据源管理 =================

    private void AddDatasetWithMetrics(AdvancedDataset ds)
    {
        _ws.Datasets.Add(ds);
        var cols = AdvancedDatasetBuilder.SuggestMetricColumns(
            ds.RawGridRows, ds.Headers, ds.DataStartRow, ds.NameColumn, ds.StudentNoColumn, ds.ClassColumn);
        foreach (var col in cols.Where(c => c >= 0 && c < ds.Headers.Count))
        {
            var header = ds.Headers[col];
            var baseLabel = header is "数值" or "分数" or "成绩" or "得分" or "分值" ? $"{ds.Name}-{header}" : header;
            var label = AdvancedDatasetBuilder.UniqueLabel(baseLabel, _ws.Metrics);
            _ws.Metrics.Add(new AdvancedMetric
            {
                Code = _ws.AllocateCode(),
                Label = label,
                DatasetId = ds.Id,
                ColumnIndex = col,
            });
        }

        if (string.IsNullOrWhiteSpace(_ws.Formula) || _formulaAuto)
        {
            _formulaAuto = true;
            _ws.Formula = AdvancedBonusEngine.SuggestDefaultFormula(_ws.Metrics);
            FormulaBox.Text = _ws.Formula;
        }
    }

    public void ImportSpreadsheetFiles(IEnumerable<string> paths)
    {
        var okCount = 0;
        var failures = new List<string>();
        foreach (var path in paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var baseName = Path.GetFileNameWithoutExtension(path);
            try
            {
                if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                {
                    var grid = CsvFile.Read(path);
                    if (grid.RowCount == 0 || grid.ColumnCount < 2) { failures.Add($"{baseName}：内容不足两列"); continue; }
                    AddDatasetWithMetrics(AdvancedDatasetBuilder.FromGrid(
                        grid, baseName, AdvancedSourceKind.Spreadsheet, path));
                    okCount++;
                }
                else
                {
                    var names = ExcelReader.SheetNames(path);
                    var nonEmpty = new List<(int Index, string SheetName, SheetGrid Grid)>();
                    for (var i = 0; i < names.Count; i++)
                    {
                        try
                        {
                            var grid = ExcelReader.Read(path, i);
                            if (grid.RowCount > 0 && grid.ColumnCount >= 2)
                                nonEmpty.Add((i, names[i], grid));
                        }
                        catch (Exception ex)
                        {
                            failures.Add($"{baseName}·{names[i]}：{ex.Message}");
                        }
                    }
                    foreach (var (_, sheetName, grid) in nonEmpty)
                    {
                        var title = nonEmpty.Count == 1 ? baseName : $"{baseName}·{sheetName}";
                        AddDatasetWithMetrics(AdvancedDatasetBuilder.FromGrid(
                            grid, title, AdvancedSourceKind.Spreadsheet, path));
                        okCount++;
                    }
                    if (nonEmpty.Count == 0 && !failures.Any(f => f.StartsWith(baseName + "·")))
                        failures.Add($"{baseName}：没有非空工作表");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{baseName}：{ex.Message}");
            }
        }

        RenderDatasets();
        RenderVariables();
        Recalculate();
        SaveDraft(silent: true);

        var msg = $"已导入 {okCount} 份数据源" + (failures.Count > 0 ? $"；{failures.Count} 份未导入（{string.Join("；", failures.Take(2))}）" : "");
        Shell?.Toast(msg, failures.Count > 0 ? 8 : 5);
    }

    private async void OnPickSheetsClick(object sender, RoutedEventArgs e)
    {
        var paths = FileDialogs.OpenMultiple("选择一个或多个表格（按住 Ctrl 或 Shift 可多选）", FileFilter.Sheet);
        if (paths.Count > 0) ImportSpreadsheetFiles(paths);
        await Task.CompletedTask;
    }

    private async void OnPasteTextClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var clip = await AdvancedOcrService.ReadClipboardTextAsync();
        var (ok, grid, name) = await AdvancedTextImportDialog.ShowAsync(XamlRoot, clip);
        if (!ok || grid is null) return;

        var ds = AdvancedDatasetBuilder.FromGrid(grid, name, AdvancedSourceKind.TextPaste);
        AddDatasetWithMetrics(ds);
        RenderDatasets();
        RenderVariables();
        Recalculate();
        SaveDraft(silent: true);
        Shell?.Toast($"已粘贴导入「{name}」（{ds.DataRowIndices().Count()} 个数据行）", 4);
    }

    private async void OnOcrImportClick(object sender, RoutedEventArgs e)
    {
        var paths = FileDialogs.OpenMultiple("选择成绩单照片或 PDF（可多选）", FileFilter.OcrSheet);
        if (paths.Count == 0 || _ocrRunning) return;
        await RunOcrAsync(progress => AdvancedOcrService.FromFilesAsync(paths, progress));
    }

    private async void OnClipboardImageClick(object sender, RoutedEventArgs e)
    {
        if (_ocrRunning) return;
        await RunOcrAsync(progress => AdvancedOcrService.FromClipboardImageAsync(progress));
    }

    private async Task RunOcrAsync(Func<IProgress<string>, Task<List<AdvancedOcrTable>>> work)
    {
        if (XamlRoot is null) return;
        _ocrRunning = true;
        OcrProgressPanel.Visibility = Visibility.Visible;
        var progress = new Progress<string>(s => OcrStatusText.Text = s);

        try
        {
            List<AdvancedOcrTable> tables;
            try
            {
                tables = await work(progress);
            }
            catch (OcrKeysMissingException)
            {
                OcrProgressPanel.Visibility = Visibility.Collapsed;
                if (!await OcrKeysDialog.ShowAsync(XamlRoot)) return;
                RefreshEngineUi();
                OcrProgressPanel.Visibility = Visibility.Visible;
                tables = await work(progress);
            }

            var count = 0;
            foreach (var t in tables)
            {
                if (t.Grid.RowCount < 1 || t.Grid.ColumnCount < 2) continue;
                var ds = AdvancedDatasetBuilder.FromGrid(
                    t.Grid, t.SourceName, AdvancedSourceKind.Ocr, null, t.EngineLabel);
                AddDatasetWithMetrics(ds);
                count++;
            }
            if (count == 0)
                Shell?.Toast("识别完成，但没还原出多列表格。可改用「粘贴 OCR 文字」手工粘贴。" , 6);
            else
                Shell?.Toast($"OCR 完成：新增 {count} 份数据源。请点「修正数据」核对姓名和数字后再入账。", 7);

            RenderDatasets();
            RenderVariables();
            Recalculate();
            SaveDraft(silent: true);
        }
        catch (Exception ex)
        {
            Services.LogError("advanced-ocr", ex);
            Shell?.Toast("OCR 识别失败：" + ex.Message, 8);
        }
        finally
        {
            _ocrRunning = false;
            OcrProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshEngineUi()
    {
        var kind = SheetRecognitionService.CurrentEngine;
        SelectComboByTag(OcrEngineBox, kind switch
        {
            CloudOcrEngineKind.BaiduHandwriting => "handwriting",
            CloudOcrEngineKind.LocalOffline => "local",
            _ => "paddle-vl",
        });
        OcrEngineStatusText.Text = kind == CloudOcrEngineKind.LocalOffline
            ? "本机离线识别不联网、不花任何云端额度，但 Windows 自带识别只认工整楷体；识别不准时可先只挑清楚的列，或在数据源里手改。"
            : (SheetRecognitionService.LoadKeys() is not null
                ? "已配置百度密钥。云端识别会读取测试环境数据目录下的密钥；演示/测试时建议选「本机离线识别」。"
                : "还没配置百度密钥（选云端引擎时点「导入 OCR」会引导填写）。完全离线测试请选「本机离线识别」。");
    }

    private void OnOcrEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || OcrEngineBox is null) return;
        SheetRecognitionService.CurrentEngine = ((OcrEngineBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "handwriting" => CloudOcrEngineKind.BaiduHandwriting,
            "local" => CloudOcrEngineKind.LocalOffline,
            _ => CloudOcrEngineKind.PaddleVl,
        };
        RefreshEngineUi();
    }

    private async void OnOcrSettingsClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        await OcrKeysDialog.ShowAsync(XamlRoot);
        RefreshEngineUi();
    }

    private void PopulateExistingChoices()
    {
        ExistingDataBox.Items.Clear();
        ExistingDataBox.Items.Add(new OptionItem("本周期积分（没有记录按 0 分算）", AdvancedExistingKinds.PeriodPoints, null));
        ExistingDataBox.Items.Add(new OptionItem("累计积分（全部历史，没有记录按 0）", AdvancedExistingKinds.CumulativePoints, null));
        ExistingDataBox.Items.Add(new OptionItem("今日加减分（今天净变动，没有按 0）", AdvancedExistingKinds.TodayDelta, null));
        foreach (var exam in Services.Exams.ListAllExams().OrderByDescending(e => e.ImportedAt).Take(60))
            ExistingDataBox.Items.Add(new OptionItem($"考试成绩：{exam.Name}（满分 {exam.FullScore:0.#}）", AdvancedExistingKinds.ExamScore, exam.Id));
        foreach (var counter in Services.Counters.ListAll())
            ExistingDataBox.Items.Add(new OptionItem($"事件计数：{counter.Label}（本周期次数）", AdvancedExistingKinds.CounterCount, counter.Id));
        ExistingDataBox.SelectedIndex = 0;
    }

    private void OnAddExistingClick(object sender, RoutedEventArgs e)
    {
        if (ExistingDataBox.SelectedItem is not OptionItem choice) return;
        var exists = _ws.Datasets.Any(d =>
            d.Kind == AdvancedSourceKind.Existing && d.ExistingKind == choice.Kind && d.ExistingRefId == choice.RefId);
        if (exists)
        {
            Shell?.Toast($"「{choice.Display}」已经在数据源里了", 4);
            return;
        }

        var shortLabel = choice.Kind switch
        {
            AdvancedExistingKinds.PeriodPoints => "本周期积分",
            AdvancedExistingKinds.CumulativePoints => "累计积分",
            AdvancedExistingKinds.TodayDelta => "今日积分",
            AdvancedExistingKinds.ExamScore => choice.Display.Replace("考试成绩：", "").Split('（')[0] + "成绩",
            AdvancedExistingKinds.CounterCount => choice.Display.Replace("事件计数：", "").Split('（')[0] + "次数",
            _ => choice.Display,
        };
        var code = _ws.AllocateCode();
        var metricId = Guid.NewGuid().ToString("N");
        var label = AdvancedDatasetBuilder.UniqueLabel(shortLabel, _ws.Metrics);
        var ds = AdvancedDatasetBuilder.CreateExisting(choice.Display, choice.Kind, choice.RefId, label, metricId, code);
        _ws.Datasets.Add(ds);
        _ws.Metrics.Add(new AdvancedMetric
        {
            Id = metricId,
            Code = code,
            Label = label,
            DatasetId = ds.Id,
            ColumnIndex = 1,
        });

        if (string.IsNullOrWhiteSpace(_ws.Formula) || _formulaAuto)
        {
            _formulaAuto = true;
            _ws.Formula = AdvancedBonusEngine.SuggestDefaultFormula(_ws.Metrics);
            FormulaBox.Text = _ws.Formula;
        }
        RenderDatasets();
        RenderVariables();
        Recalculate();
        SaveDraft(silent: true);
        Shell?.Toast($"已添加现有数据「{label}」（变量 {code}）", 3);
    }

    private void OnManualDatasetClick(object sender, RoutedEventArgs e)
    {
        var roster = Services.Students.ListActive();
        var n = _ws.Datasets.Count(d => d.Kind == AdvancedSourceKind.Manual) + 1;
        var ds = AdvancedDatasetBuilder.CreateManualFromRoster($"手工录入表 {n}", roster);
        var label = AdvancedDatasetBuilder.UniqueLabel(ds.Name, _ws.Metrics);
        _ws.Datasets.Add(ds);
        _ws.Metrics.Add(new AdvancedMetric
        {
            Code = _ws.AllocateCode(),
            Label = label,
            DatasetId = ds.Id,
            ColumnIndex = 1,
        });
        if (string.IsNullOrWhiteSpace(_ws.Formula) || _formulaAuto)
        {
            _formulaAuto = true;
            _ws.Formula = AdvancedBonusEngine.SuggestDefaultFormula(_ws.Metrics);
            FormulaBox.Text = _ws.Formula;
        }
        RenderDatasets();
        RenderVariables();
        Recalculate();
        SaveDraft(silent: true);
        _ = OpenSourceDialogAsync(ds.Id);
    }

    private void RenderDatasets()
    {
        DatasetsPanel.Children.Clear();
        DatasetsEmptyPanel.Visibility = _ws.Datasets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var roster = Services.Students.ListActive();

        foreach (var ds in _ws.Datasets)
        {
            var dsId = ds.Id;
            var metrics = _ws.Metrics.Where(m => m.DatasetId == ds.Id).ToList();
            var card = new Border
            {
                BorderBrush = Pal.Stroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
            };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 6 };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            var kindTag = ds.Kind switch
            {
                AdvancedSourceKind.Spreadsheet => "表格",
                AdvancedSourceKind.Ocr => "OCR",
                AdvancedSourceKind.TextPaste => "粘贴",
                AdvancedSourceKind.Manual => "手工表",
                _ => "现有数据",
            };
            nameRow.Children.Add(new Border
            {
                Background = Pal.AccentBg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 2, 8, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = kindTag, Style = (Style)Application.Current.Resources["DeskSecondaryText"] },
            });
            var nameBox = new TextBox { Text = ds.Name, Width = 300, MinHeight = 32, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(nameBox, "数据源名称");
            nameBox.TextChanged += (_, _) =>
            {
                ds.Name = nameBox.Text;
            };
            nameBox.LostFocus += (_, _) => SaveDraft(silent: true);
            nameRow.Children.Add(nameBox);
            left.Children.Add(nameRow);

            string meta;
            if (ds.Kind != AdvancedSourceKind.Existing)
            {
                var matched = AdvancedRowMatcher.Match(ds, roster);
                var matchedCount = matched.Count(m => m.StudentId is not null);
                var dupRows = matched.Count(m => m.IsDuplicateOfEarlierStudent);
                meta = $"数据行 {matched.Count} 行 · 已匹配 {matchedCount} 人 · 未匹配/忽略 {matched.Count - matchedCount} 行";
                if (dupRows > 0) meta += $" · 重复学生 {dupRows} 行（按设置合并）";
                if (!string.IsNullOrWhiteSpace(ds.ClassFilter)) meta += $" · 只算班级「{ds.ClassFilter}」";
            }
            else
            {
                meta = "按学生直接从班级数据库实时读取（不存快照副本，重新打开自动取最新）";
            }
            var metaText = new TextBlock
            {
                Text = meta,
                Style = (Style)Application.Current.Resources["DeskSecondaryText"],
                TextWrapping = TextWrapping.Wrap,
            };
            left.Children.Add(metaText);

            if (metrics.Count > 0)
            {
                var varsText = string.Join("，", metrics.Select(m => $"{m.Code}={m.Label}"));
                left.Children.Add(new TextBlock
                {
                    Text = "变量：" + varsText,
                    Style = (Style)Application.Current.Resources["DeskBodyText"],
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var editBtn = new Button
            {
                Content = ds.Kind == AdvancedSourceKind.Existing ? "改名/别名" : "字段设置 / 修正数据",
                Style = (Style)Application.Current.Resources["DeskButton"],
            };
            AutomationProperties.SetAutomationId(editBtn, "AdvEditDataset_" + metrics.FirstOrDefault()?.Code);
            AutomationProperties.SetName(editBtn, $"设置数据源 {ds.Name}");
            editBtn.Click += async (_, _) => await OpenSourceDialogAsync(dsId);

            var removeBtn = new Button
            {
                Content = "移除",
                Style = (Style)Application.Current.Resources["DeskButton"],
            };
            AutomationProperties.SetName(removeBtn, $"移除数据源 {ds.Name}");
            removeBtn.Click += async (_, _) => await RemoveDatasetAsync(dsId);

            right.Children.Add(editBtn);
            right.Children.Add(removeBtn);
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);

            card.Child = grid;
            DatasetsPanel.Children.Add(card);
        }
    }

    private async Task RemoveDatasetAsync(string datasetId)
    {
        var ds = _ws.Datasets.FirstOrDefault(d => d.Id == datasetId);
        if (ds is null) return;
        if (Shell is not null && !await Shell.ConfirmAsync(
                "移除这份数据源？",
                $"只从高级加分草稿里移除「{ds.Name}」和它生成的变量，不会改动已入账的积分，也不会删除你的原 Excel 文件。",
                "移除", "保留")) return;

        _ws.Datasets.RemoveAll(d => d.Id == datasetId);
        _ws.Metrics.RemoveAll(m => m.DatasetId == datasetId);
        // 公式里如果引用了已经删掉的变量代号，提示用户改公式（不静默换成别的列）
        RenderDatasets();
        RenderVariables();
        Recalculate();
        SaveDraft(silent: true);
    }

    private async Task OpenSourceDialogAsync(string datasetId)
    {
        if (XamlRoot is null) return;
        if (!_ws.Datasets.Any(d => d.Id == datasetId)) return;
        var res = await AdvancedSourceDialog.ShowAsync(XamlRoot, _ws, datasetId, Services.Students.ListActive());
        if (res is null) return;
        _ws = res;
        if (_formulaAuto || string.IsNullOrWhiteSpace(_ws.Formula))
            _ws.Formula = AdvancedBonusEngine.SuggestDefaultFormula(_ws.Metrics);
        _loadingUi = true;
        FormulaBox.Text = _ws.Formula;
        _loadingUi = false;
        RenderDatasets();
        RenderVariables();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void RenderVariables()
    {
        VariablesWrapPanel.Children.Clear();
        VariablesPanelBorder.Visibility = _ws.Metrics.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var m in _ws.Metrics)
        {
            var metric = m;
            var btn = new Button
            {
                Content = "＋ " + m.Label,
                Margin = new Thickness(0, 0, 8, 6),
                Style = (Style)Application.Current.Resources["DeskButton"],
            };
            AutomationProperties.SetName(btn, $"插入变量 {metric.Code} {metric.Label}");
            ToolTipService.SetToolTip(btn, $"点击把「{metric.Label}」（代号 {metric.Code}）插入公式");
            btn.Click += (_, _) =>
            {
                if (_isVisualMode) InsertMetricBlock(metric);
                else InsertIntoFormula(metric.Code);
            };
            VariablesWrapPanel.Children.Add(btn);
        }

        RenderVisualVariablePalette();
        RenderRankMetricChoices();
        RenderBlockVarPickChoices();
    }

    // ================= 公式与计算 =================

    private void BuildFormulaButtons()
    {
        void AddBtn(string text, string snippet, int caretBack = 0, string? tip = null)
        {
            var btn = new Button
            {
                Content = text,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
                FontSize = 13,
                MinHeight = 30,
            };
            AutomationProperties.SetName(btn, $"公式输入 {text}");
            if (tip is not null) ToolTipService.SetToolTip(btn, tip);
            btn.Click += (_, _) => InsertIntoFormula(snippet, caretBack);
            FormulaButtonsWrap.Children.Add(btn);
        }

        AddBtn("+", " + ");
        AddBtn("−", " - ");
        AddBtn("×", " * ");
        AddBtn("÷", " / ");
        AddBtn("^", "^", 0, "乘方，如 A^2");
        AddBtn("(", "(");
        AddBtn(")", ")");
        AddBtn(",", ",");
        AddBtn("%", "%", 0, "百分号，如 20% 表示 0.2");
        AddBtn("平均值", "AVERAGE()", 1, "跳过缺失值的平均（若设为缺失按 0 则缺失也当 0）");
        AddBtn("求和", "SUM()", 1);
        AddBtn("最大", "MAX()", 1);
        AddBtn("最小", "MIN()", 1);
        AddBtn("四舍五入", "ROUND()", 1, "如 ROUND(A, 2) 保留两位小数");
        AddBtn("IF 条件", "IF()", 1, "如 IF(A>=90, 5, 1)：A 大于等于 90 得 5 分，否则得 1 分");

        var tplBtn = new Button
        {
            Content = "套模板：平均折算",
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 6),
            FontSize = 13,
            MinHeight = 30,
            Background = Pal.AccentBg,
        };
        AutomationProperties.SetAutomationId(tplBtn, "AdvTemplateAvgButton");
        AutomationProperties.SetName(tplBtn, "套用平均分模板");
        tplBtn.Click += (_, _) =>
        {
            string f;
            if (_ws.Metrics.Count >= 2) f = $"AVERAGE({_ws.Metrics[0].Code},{_ws.Metrics[1].Code})";
            else if (_ws.Metrics.Count == 1) f = _ws.Metrics[0].Code;
            else f = "0";
            _formulaAuto = true;
            FormulaBox.Text = f;
            Recalculate();
        };
        FormulaButtonsWrap.Children.Add(tplBtn);
    }

    private void InsertIntoFormula(string snippet, int caretBack = 0)
    {
        var text = FormulaBox.Text ?? "";
        var start = Math.Clamp(FormulaBox.SelectionStart, 0, text.Length);
        var newText = text.Insert(start, snippet);
        FormulaBox.Text = newText;
        var pos = start + snippet.Length - caretBack;
        FormulaBox.SelectionStart = Math.Clamp(pos, 0, newText.Length);
        FormulaBox.SelectionLength = 0;
        FormulaBox.Focus(FocusState.Programmatic);
        _formulaAuto = false;
    }

    private void OnFormulaTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingUi || FormulaBox is null) return;
        // WinUI TextBox 在隐藏/未聚焦时 TextChanged 可能延后到 Dispatcher 才派发；
        // 对刚由程序写入并已 Recalculate/Sync 过的同一段文本，不能再当成用户手改覆盖 _formulaAuto 或试算提示。
        if ((FormulaBox.Text ?? "") == _handledFormulaText) return;
        _formulaAuto = false;
        if (_loadedOnce && PlainLanguageText is not null)
        {
            PlainLanguageText.Text = AdvancedFormula.DescribeChinese(FormulaBox.Text, _ws.Metrics) + "\n" +
                (_ws.ConvertMode == AdvancedConvertMode.RankBands ? "" : "折算成加减分：" + ConvertDescriptionText());
            SampleTraceText.Text = "公式刚改过：点「计算预览」或按回车，这里会用新公式重新代入这位同学的分数。";
        }
    }

    private void OnConvertParamChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || ConvertModeBox is null || RankBandsPanel is null) return;
        var wasRank = RankBandsPanel.Visibility == Visibility.Visible;
        ReadParamsToWs();
        if (!wasRank && _ws.ConvertMode == AdvancedConvertMode.RankBands)
            EnsureDefaultRankBands();
        RenderRankMetricChoices();
        RenderRankBandsPanel();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnNumberParamChanged(double _)
    {
        if (_loadingUi || _renderingBands) return;
        ReadParamsToWs();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnBonusLabelChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingUi || BonusLabelBox is null) return;
        _ws.BonusLabel = string.IsNullOrWhiteSpace(BonusLabelBox.Text) ? "综合表现加分" : BonusLabelBox.Text.Trim();
    }

    private void OnCalculateClick(object sender, RoutedEventArgs e)
    {
        foreach (var ni in _bandNumberInputs) ni.Commit();
        SyncUiToWorkspace();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnSaveDraftClick(object sender, RoutedEventArgs e)
    {
        SyncUiToWorkspace();
        SaveDraft(silent: false);
    }

    private async void OnClearDraftClick(object sender, RoutedEventArgs e)
    {
        if (Shell is not null && !await Shell.ConfirmAsync(
                "清空高级加分的本机草稿？",
                "会删除这台电脑上保存的所有未入账导入表格、OCR 结果、变量和公式（不会动已经入账的积分）。",
                "清空草稿", "取消"))
            return;
        _store.Delete(_classKey);
        _ws = new AdvancedBonusWorkspace();
        _formulaAuto = true;
        _summary = null;
        _loadingUi = true;
        FormulaBox.Text = "";
        BonusLabelBox.Text = _ws.BonusLabel;
        SelectComboByTag(ConvertModeBox, _ws.ConvertMode.ToString());
        SelectComboByTag(MissingModeBox, _ws.MissingAsZero ? "zero" : "skip");
        SelectComboByTag(RoundModeBox, _ws.RoundMode.ToString());
        _blockCursor = -1;
        _selectedBlockIndex = -1;
        CoeffInput.Value = _ws.Coefficient;
        OffsetInput.Value = _ws.Offset;
        ThresholdInput.Value = _ws.Threshold;
        PassDeltaInput.Value = _ws.PassDelta;
        FailDeltaInput.Value = _ws.FailDelta;
        PerPointsInput.Value = _ws.PerPoints;
        PerBonusInput.Value = _ws.PerBonus;
        UnrankedDeltaInput.Value = _ws.UnrankedDelta;
        SelectComboByTag(RankOrderBox, _ws.RankOrder.ToString());
        _blockCursor = -1;
        _selectedBlockIndex = -1;
        _loadingUi = false;
        RenderDatasets();
        RenderVariables();
        RenderRankBandsPanel();
        Recalculate();
        DraftStatusText.Text = "本机草稿已清空";
        Shell?.Toast("高级加分的本机草稿已清空，已入账的积分不受影响", 4);
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        SaveDraft(silent: true);
        Shell?.Navigate(AppNav.Misc);
    }

    private void Recalculate()
    {
        SyncUiToWorkspace();
        var roster = Services.Students.ListActive();
        var values = BuildValuesByMetricId(roster);
        _lastValues = values;
        _summary = AdvancedBonusEngine.Calculate(_ws, values, roster);

        if (_summary.ConfigError is { } cfgErr)
        {
            FormulaStatusText.Text = "排名段规则还需调整：" + cfgErr;
            FormulaStatusText.Foreground = Pal.Warn;
        }
        else if (_summary.CompileError is { } err)
        {
            FormulaStatusText.Text = "公式还没法计算：" + err + "（点积木调整，或到文本模式检查括号；也可点「计算预览」重试）";
            FormulaStatusText.Foreground = Pal.Danger;
        }
        else if (_ws.ConvertMode == AdvancedConvertMode.RankBands)
        {
            var ranked = _summary.Rows.Count(r => r.Rank.HasValue);
            FormulaStatusText.Text = $"排名段计算正常 · 有 {_summary.Rows.Count(r => r.CanCalculate && r.Include && r.ComputedDelta != 0)} 人已勾选可入账 · 按「{_ws.Metrics.FirstOrDefault(m => m.Id == _ws.RankMetricId)?.Label ?? "所选表"}」排名的有 {ranked} 人。改分段参数或点「计算预览」立即重算。";
            FormulaStatusText.Foreground = Pal.Positive;
        }
        else
        {
            FormulaStatusText.Text = $"公式正常 · 共 {_ws.Metrics.Count} 个变量（引用 {_summary.ReferencedMetricIds.Count} 个）· 当前已勾选可入账 {_summary.Rows.Count(r => r.CanCalculate && r.Include && r.ComputedDelta != 0)} 人。改积木或点「计算预览」立即重算。";
            FormulaStatusText.Foreground = Pal.Positive;
        }

        RenderVisualBlocks();
        RenderRankBandHintText();
        RefreshPlainExplanation();
        RenderResultRows();
        RefreshSummaryText();
    }

    private Dictionary<string, Dictionary<string, double?>> BuildValuesByMetricId(IReadOnlyList<Student> roster)
    {
        var values = new Dictionary<string, Dictionary<string, double?>>(StringComparer.Ordinal);
        foreach (var group in _ws.Metrics.GroupBy(m => m.DatasetId))
        {
            var ds = _ws.Datasets.FirstOrDefault(d => d.Id == group.Key);
            if (ds is null) continue;
            var list = group.ToList();
            if (ds.Kind != AdvancedSourceKind.Existing)
            {
                foreach (var kv in AdvancedBonusEngine.ExtractDatasetValues(ds, list, roster))
                    values[kv.Key] = kv.Value;
            }
            else
            {
                foreach (var m in list)
                    values[m.Id] = BuildExistingValues(ds, roster);
            }
        }
        return values;
    }

    private Dictionary<string, double?> BuildExistingValues(AdvancedDataset ds, IReadOnlyList<Student> roster)
    {
        var map = new Dictionary<string, double?>();
        var periodId = Services.CurrentPeriod.Id;

        switch (ds.ExistingKind)
        {
            case AdvancedExistingKinds.PeriodPoints:
            {
                var totals = Services.Entries.PeriodTotals(periodId);
                foreach (var s in roster) map[s.Id] = totals.TryGetValue(s.Id, out var v) ? v : 0;
                break;
            }
            case AdvancedExistingKinds.CumulativePoints:
            {
                var totals = Services.Entries.CumulativeTotals();
                foreach (var s in roster) map[s.Id] = totals.TryGetValue(s.Id, out var v) ? v : 0;
                break;
            }
            case AdvancedExistingKinds.TodayDelta:
            {
                var today = Services.Entries.TodayDeltas(periodId, DateTime.Now);
                foreach (var s in roster) map[s.Id] = today.TryGetValue(s.Id, out var v) ? v : 0;
                break;
            }
            case AdvancedExistingKinds.CounterCount:
            {
                var counts = Services.Counters.Counts(periodId);
                var sums = new Dictionary<string, int>();
                foreach (var kv in counts)
                {
                    if (kv.Key.CounterId != ds.ExistingRefId) continue;
                    sums.TryGetValue(kv.Key.StudentId, out var cur);
                    sums[kv.Key.StudentId] = cur + kv.Value;
                }
                foreach (var s in roster) map[s.Id] = sums.TryGetValue(s.Id, out var v) ? v : 0;
                break;
            }
            case AdvancedExistingKinds.ExamScore:
            {
                var scores = string.IsNullOrEmpty(ds.ExistingRefId)
                    ? []
                    : Services.Exams.Scores(ds.ExistingRefId);
                var dict = scores.ToDictionary(x => x.StudentId, x => x.Absent ? null : x.Score);
                foreach (var s in roster)
                    map[s.Id] = dict.TryGetValue(s.Id, out var v) ? v : null;
                break;
            }
        }
        return map;
    }

    private void RenderResultHeader()
    {
        ResultHeaderPanel.Children.Clear();
        var grid = MakeResultGrid();
        var rankMode = _ws.ConvertMode == AdvancedConvertMode.RankBands;
        PutCell(grid, new TextBlock { Text = "勾选", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 0);
        PutCell(grid, new TextBlock { Text = "姓名", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 1);
        PutCell(grid, new TextBlock { Text = "学号", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 2);
        PutCell(grid, new TextBlock { Text = rankMode ? "该表名次（分数）" : "计算值", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 3);
        PutCell(grid, new TextBlock { Text = "加减分（可改）", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 4);
        PutCell(grid, new TextBlock { Text = "说明", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 5);
        ResultHeaderPanel.Children.Add(grid);
    }

    private static Grid MakeResultGrid()
    {
        var g = new Grid { ColumnSpacing = 10 };
        double[] widths = [44, 110, 95, 170, 145, 380];
        foreach (var w in widths)
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
        return g;
    }

    private static void PutCell(Grid g, FrameworkElement el, int col)
    {
        Grid.SetColumn(el, col);
        g.Children.Add(el);
    }

    private void RenderResultRows()
    {
        ResultRowsPanel.Children.Clear();
        _deltaInputs.Clear();
        if (_summary is null) return;

        foreach (var row in _summary.Rows)
        {
            var r = row;
            var grid = MakeResultGrid();
            var check = new CheckBox
            {
                IsChecked = r.Include,
                IsEnabled = r.CanCalculate,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(check, $"勾选学生 {r.StudentName}");
            check.Checked += (_, _) => { r.Include = true; RefreshSummaryText(); };
            check.Unchecked += (_, _) => { r.Include = false; RefreshSummaryText(); };
            PutCell(grid, check, 0);

            PutCell(grid, new TextBlock { Text = r.StudentName, VerticalAlignment = VerticalAlignment.Center }, 1);
            PutCell(grid, new TextBlock { Text = string.IsNullOrEmpty(r.StudentNo) ? "—" : r.StudentNo, VerticalAlignment = VerticalAlignment.Center }, 2);
            var isRank = _ws.ConvertMode == AdvancedConvertMode.RankBands;
            PutCell(grid, new TextBlock
            {
                Text = isRank ? (r.Rank is int rk ? $"第 {rk} 名（{r.RawValueText} 分）" : "未参与排名") : r.RawValueText,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Foreground = r.CanCalculate ? Pal.Primary : Pal.Secondary,
            }, 3);

            var ni = new NumberInput { VerticalAlignment = VerticalAlignment.Center, IsEnabled = r.CanCalculate };
            ni.Decimals = 0;
            ni.Minimum = -10000;
            ni.Maximum = 10000;
            ni.BoxWidth = 64;
            ni.Value = r.ComputedDelta;
            AutomationProperties.SetName(ni, $"加减分 {r.StudentName}");
            ni.ValueChanged += v =>
            {
                r.ComputedDelta = (int)v;
                RefreshSummaryText();
            };
            PutCell(grid, ni, 4);
            _deltaInputs.Add((ni, r));

            PutCell(grid, new TextBlock
            {
                Text = r.StatusText,
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["DeskSecondaryText"],
            }, 5);

            ResultRowsPanel.Children.Add(grid);
        }
        RenderResultHeader();
    }

    private void RefreshSummaryText()
    {
        if (_summary is null) return;
        var included = _summary.Rows.Where(r => r.Include && r.CanCalculate && r.ComputedDelta != 0).ToList();
        var sum = included.Sum(r => r.ComputedDelta);
        var canCalc = _summary.Rows.Count(r => r.CanCalculate);
        var noInput = _summary.Rows.Count(r => r.CanCalculate && !r.HasAnyInput);
        SummaryText.Text = $"在册 {_summary.Rows.Count} 人：可计算 {canCalc} 人（其中没有输入数据 {noInput} 人）；当前已勾选 {included.Count} 人，" +
                           $"合计 {(sum >= 0 ? "+" : "")}{sum} 分。" +
                           "（手改「加减分」只影响本次入账，重新点计算预览会按公式重算）";
    }

    private void OnSelectAllCalcClick(object sender, RoutedEventArgs e)
    {
        if (_summary is null) return;
        foreach (var r in _summary.Rows) r.Include = r.CanCalculate && r.HasAnyInput && r.ComputedDelta != 0;
        RenderResultRows();
        RefreshSummaryText();
    }

    private void OnSelectPositiveClick(object sender, RoutedEventArgs e)
    {
        if (_summary is null) return;
        foreach (var r in _summary.Rows) r.Include = r.CanCalculate && r.ComputedDelta > 0;
        RenderResultRows();
        RefreshSummaryText();
    }

    private void OnSelectNoneClick(object sender, RoutedEventArgs e)
    {
        if (_summary is null) return;
        foreach (var r in _summary.Rows) r.Include = false;
        RenderResultRows();
        RefreshSummaryText();
    }

    private void OnResetSelectionClick(object sender, RoutedEventArgs e) => Recalculate();

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_summary is null || _summary.Rows.Count == 0)
        {
            Shell?.Toast("还没有可导出的计算结果");
            return;
        }
        foreach (var (input, _) in _deltaInputs) input.Commit();
        foreach (var ni in _bandNumberInputs) ni.Commit();

        var path = FileDialogs.Save("导出高级加分计算结果", $"高级加分结果-{DateTime.Now:MMdd-HHmm}.xlsx", FileFilter.Excel, ".xlsx");
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var notes = _ws.ConvertMode == AdvancedConvertMode.RankBands
                ? AdvancedBonusEngine.DescribeRankBands(_ws) + (UsesFormulaInCurrentMode() ? " " + AdvancedFormula.DescribeChinese(_ws.Formula, _ws.Metrics) : "")
                : AdvancedFormula.DescribeChinese(_ws.Formula, _ws.Metrics) + " 折算：" + ConvertDescriptionText();
            var rows = _summary.Rows.Select(r => new AdvancedExportRow(
                r.StudentName,
                r.StudentNo,
                r.RawValueText,
                (r.ComputedDelta >= 0 ? "+" : "") + r.ComputedDelta,
                (r.Include ? "已勾选入账 · " : "") + (r.Rank is int rk ? $"参照表第{rk}名 · " : "") + r.StatusText,
                _ws.Formula)).ToList();
            await File.WriteAllBytesAsync(path, AdvancedBonusExport.Build(_ws.Formula, Services.PeriodName, _ws.Metrics, rows, notes));
            Shell?.Toast($"已导出计算结果到 {path}（文件在本机，不会自动同步）", 6);
        }
        catch (Exception ex)
        {
            Services.LogError("advanced-bonus-export", ex);
            Shell?.Toast("导出失败：" + ex.Message, 6);
        }
    }

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (_applying) return;
        if (Services.Session.ReadOnly)
        {
            Shell?.Toast("本机当前是只读状态，等班主任审核通过后才能记分", 5);
            return;
        }
        if (_summary is null)
        {
            Shell?.Toast("请先点「计算预览」算出结果");
            return;
        }

        foreach (var ni in _bandNumberInputs) ni.Commit();
        // 入账前强制把所有加减分输入框里的文本落定，避免手输后没失焦被漏掉
        foreach (var (input, _) in _deltaInputs.ToList()) input.Commit();
        SyncUiToWorkspace();

        var items = _summary.Rows
            .Where(r => r.Include && r.CanCalculate && r.ComputedDelta != 0)
            .ToList();
        var skippedZero = _summary.Rows.Count(r => r.Include && r.CanCalculate && r.ComputedDelta == 0);
        if (items.Count == 0)
        {
            Shell?.Toast("勾选的行里没有非 0 且可入账的加减分。请检查「加减分」列或勾选状态。", 6);
            return;
        }

        var label = string.IsNullOrWhiteSpace(BonusLabelBox.Text) ? "综合表现加分" : BonusLabelBox.Text.Trim();
        _ws.BonusLabel = label;

        var isRankPreview = _ws.ConvertMode == AdvancedConvertMode.RankBands;
        var preview = string.Join("\n", items.Take(12).Select(r => isRankPreview
            ? $"  {r.StudentName}：{(r.ComputedDelta >= 0 ? "+" : "")}{r.ComputedDelta} 分（{(r.Rank is int pk ? $"参照表第 {pk} 名" : "未排名固定分")}）"
            : $"  {r.StudentName}：{(r.ComputedDelta >= 0 ? "+" : "")}{r.ComputedDelta} 分（计算值 {r.RawValueText}）"));
        if (items.Count > 12) preview += $"\n  ……其余 {items.Count - 12} 人按同样规则入账";
        var total = items.Sum(r => r.ComputedDelta);
        var message = $"即将把「{label}」记入「{Services.CurrentPeriod.TitleText}」：\n\n{preview}\n\n" +
                      $"共 {items.Count} 人，合计 {(total >= 0 ? "+" : "")}{total} 分。" +
                      (skippedZero > 0 ? $"\n（另有 {skippedZero} 人算出 0 分已自动跳过）" : "") +
                      "\n\n这笔积分入账后会按普通积分规则记账；导入的表格与草稿仍只留在这台电脑。";

        if (Shell is null || !await Shell.ConfirmAsync("确认入账到本周期", message, $"确认给 {items.Count} 人入账", "再检查一下"))
            return;

        _applying = true;
        try
        {
            var noteSource = _ws.ConvertMode == AdvancedConvertMode.RankBands && !UsesFormulaInCurrentMode()
                ? $"高级加分（按排名段规则：{string.Join("；", _ws.RankBands.Take(4).Select(b => b.ToRank <= 0 ? $"{b.FromRank}名后" : $"{b.FromRank}-{b.ToRank}名"))}）"
                : $"高级加分（公式：{_ws.Formula}）";
            if (noteSource.Length > 120) noteSource = noteSource[..120];
            var lines = items.Select(r =>
            {
                var rule = new Rule { Id = "", Label = label, Delta = r.ComputedDelta };
                return new AwardLine(r.StudentId, rule, r.ComputedDelta, ForceOverCap: true, noteSource);
            }).ToList();

            var outcome = Services.Entries.ApplyBatch(lines, Services.Operator, "desk.misc", Services.CurrentPeriod.Id);
            Services.Audit.Add("points.import", null, outcome.BatchId,
                $"{label}（高级加分多源计算）：{outcome.Count} 人，合计 {outcome.Total}");
            Services.Session.Touch();

            // 入账只动了积分库，不动本机草稿（方便老师核对或下次在此基础上继续调整）
            SaveDraft(silent: true);
            RefreshSummaryText();
            Shell.Toast($"已入账 {outcome.Count} 人（合计 {(outcome.Total >= 0 ? "+" : "")}{outcome.Total} 分）到「{Services.PeriodName}」，可在「明细」撤销", 8);
        }
        catch (Exception ex)
        {
            Services.LogError("advanced-bonus-apply", ex);
            Shell.Toast("入账失败：" + ex.Message, 8);
        }
        finally
        {
            _applying = false;
        }
    }

    // ================= 图形积木公式 =================

    private bool IsVisualModeNow => VisualFormulaPanel is not null && VisualFormulaPanel.Visibility == Visibility.Visible;

    private void OnFormulaModeChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (VisualFormulaPanel is null || TextFormulaPanel is null || FormulaBox is null || FormulaModeBar is null) return;
        var tag = (FormulaModeBar.SelectedItem as SelectorBarItem)?.Tag as string ?? "visual";
        _isVisualMode = tag != "text";
        VisualFormulaPanel.Visibility = _isVisualMode ? Visibility.Visible : Visibility.Collapsed;
        TextFormulaPanel.Visibility = _isVisualMode ? Visibility.Collapsed : Visibility.Visible;
        if (_isVisualMode)
        {
            _blockCursor = -1;
            _selectedBlockIndex = -1;
            RenderVisualBlocks();
        }
    }

    private static AdvancedFormulaToken MakeOpToken(string raw, string display) =>
        new(AdvancedFormulaTokenKind.Operator, raw, display, 0, raw.Length);

    private static AdvancedFormulaToken MakeNumToken(double v)
    {
        var s = v.ToString("0.###", CultureInfo.InvariantCulture);
        return new AdvancedFormulaToken(AdvancedFormulaTokenKind.Number, s, s, 0, s.Length);
    }

    private static AdvancedFormulaToken MakeRawNumToken(string raw) =>
        new(AdvancedFormulaTokenKind.Number, raw, raw, 0, raw.Length);

    private static AdvancedFormulaToken MakeVarToken(AdvancedMetric m) =>
        new(AdvancedFormulaTokenKind.Variable, m.Code, m.Label, 0, m.Code.Length, m.Id);

    private void BuildVisualPalettes()
    {
        void Btn(Panel panel, string text, string? autoId, string? tip, Action onClick, bool accent = false)
        {
            var b = new Button
            {
                Content = text,
                Padding = new Thickness(11, 5, 11, 5),
                Margin = new Thickness(0, 0, 6, 8),
                MinHeight = 36,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (accent) b.Background = Pal.AccentBg;
            AutomationProperties.SetName(b, text);
            if (autoId is not null) AutomationProperties.SetAutomationId(b, autoId);
            if (tip is not null) ToolTipService.SetToolTip(b, tip);
            b.Click += (_, _) => onClick();
            panel.Children.Add(b);
        }

        void Op(string label, string raw, string id, string? tip = null) =>
            Btn(VisualOperatorPalette, label, id, tip, () =>
            {
                var disp = label is "＋" or "－" or "×" or "÷" ? label : AdvancedFormula.TokenizeForDisplay(raw, _ws.Metrics).FirstOrDefault()?.Display ?? label;
                InsertBlocksAtCursor([MakeOpToken(raw, disp)], -1);
            });

        Op("＋", "+", "AdvOpPlus");
        Op("－", "-", "AdvOpMinus");
        Op("×", "*", "AdvOpMul");
        Op("÷", "/", "AdvOpDiv");
        Op("(", "(", "AdvOpLParen", "左括号：和「)」成对使用");
        Op(")", ")", "AdvOpRParen", "右括号：和「(」成对使用");
        Op("，", ",", "AdvOpComma", "逗号：分隔平均值或「如果」里的几个部分");
        Op("≥", ">=", "AdvOpGe", "大于等于（如分数 ≥ 90）");
        Op("≤", "<=", "AdvOpLe");
        Op("＝", "=", "AdvOpEq", "等于（比较是否相等，用「＝」）");

        foreach (var numText in new[] { "0.1", "0.2", "0.5", "1", "2", "5", "10" })
        {
            var captured = numText;
            Btn(VisualOperatorPalette, numText, "AdvNum_" + numText.Replace(".", "_"), $"插入数字 {numText}（如乘 0.2 就是先点「×」再点「0.2」）",
                () => InsertBlocksAtCursor([MakeRawNumToken(captured)], -1));
        }

        var customBox = new TextBox
        {
            Width = 104,
            MinHeight = 36,
            Margin = new Thickness(4, 0, 6, 8),
            VerticalAlignment = VerticalAlignment.Center,
            PlaceholderText = "其他数字",
        };
        AutomationProperties.SetAutomationId(customBox, "AdvCustomNumberBox");
        AutomationProperties.SetName(customBox, "自定义要插入的数字");
        VisualOperatorPalette.Children.Add(customBox);
        Btn(VisualOperatorPalette, "插入这个数字", "AdvInsertCustomNumberBtn", "把左边框里输入的数字插进公式", () =>
        {
            var raw = (customBox.Text ?? "").Trim().Replace('−', '-');
            if (raw.EndsWith('%')) raw = raw[..^1];
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) &&
                !double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out v))
            {
                Shell?.Toast("请先在框里输入一个数字（如 0.3 或 5），再点插入", 4);
                return;
            }
            customBox.Text = "";
            if (v < 0)
                InsertBlocksAtCursor([MakeOpToken("-", "－"), MakeNumToken(-v)], -1);
            else
                InsertBlocksAtCursor([MakeNumToken(v)], -1);
        });

        void Fn(string label, string canonical, string id, string tip) =>
            Btn(VisualFunctionPalette, label, id, tip, () =>
            {
                var list = new List<AdvancedFormulaToken>
                {
                    new(AdvancedFormulaTokenKind.Function, canonical, AdvancedFormula.FunctionChineseName(canonical), 0, canonical.Length),
                    new(AdvancedFormulaTokenKind.LParen, "(", "(", 0, 1),
                    new(AdvancedFormulaTokenKind.RParen, ")", ")", 0, 1),
                };
                InsertBlocksAtCursor(list, 2); // 竖线停在左括号与右括号之间
            }, accent: true);

        Fn("平均值（多科取平均）", "AVG", "AdvFnAvgBtn", "插入后点科目卡片：点几个就平均几个；缺失处理按上面「缺失数据」设置");
        Fn("求和（相加总和）", "SUM", "AdvFnSumBtn", "把括号里的几项加总");
        Fn("最大值", "MAX", "AdvFnMaxBtn", "取括号里最高的分数");
        Fn("最小值", "MIN", "AdvFnMinBtn", "取括号里最低的分数");
        Fn("四舍五入", "ROUND", "AdvFnRoundBtn", "把括号里的结果四舍五入成整数");

        Btn(VisualFunctionPalette, "如果（条件，满足得分，不满足得分）", "AdvFnIfBtn",
            "插入「如果」结构，竖线停在条件位置：接着点科目、≥、分数线，然后点逗号后面那段位置填满足/不满足的分",
            () =>
            {
                var list = new List<AdvancedFormulaToken>
                {
                    new(AdvancedFormulaTokenKind.Function, "IF", "如果", 0, 2),
                    new(AdvancedFormulaTokenKind.LParen, "(", "(", 0, 1),
                    new(AdvancedFormulaTokenKind.Comma, ",", "，", 0, 1),
                    MakeNumToken(5),
                    new(AdvancedFormulaTokenKind.Comma, ",", "，", 0, 1),
                    MakeNumToken(0),
                    new(AdvancedFormulaTokenKind.RParen, ")", ")", 0, 1),
                };
                InsertBlocksAtCursor(list, 2);
            }, accent: true);

        Btn(VisualFunctionPalette, "模板：全部科目取平均", "AdvTemplateAvgVisualBtn", "用当前所有科目变量生成一个平均值公式",
            () =>
            {
                if (_ws.Metrics.Count == 0) { Shell?.Toast("还没有科目变量，请先导入表格"); return; }
                var list = new List<AdvancedFormulaToken>
                {
                    new(AdvancedFormulaTokenKind.Function, "AVG", "平均值", 0, 3),
                    new(AdvancedFormulaTokenKind.LParen, "(", "(", 0, 1),
                };
                for (var i = 0; i < _ws.Metrics.Count; i++)
                {
                    if (i > 0) list.Add(new AdvancedFormulaToken(AdvancedFormulaTokenKind.Comma, ",", "，", 0, 1));
                    list.Add(MakeVarToken(_ws.Metrics[i]));
                }
                list.Add(new AdvancedFormulaToken(AdvancedFormulaTokenKind.RParen, ")", ")", 0, 1));
                _formulaAuto = true;
                FormulaBox.Text = AdvancedFormula.JoinTokens(list);
                _blockCursor = -1;
                _selectedBlockIndex = -1;
                Recalculate();
                SaveDraft(silent: true);
            }, accent: true);

        Btn(VisualFunctionPalette, "清空重拼", "AdvClearBlocksBtn", "清空公式积木，重新搭建",
            () =>
            {
                _formulaAuto = false;
                FormulaBox.Text = "";
                _blockCursor = -1;
                _selectedBlockIndex = -1;
                Recalculate();
                SaveDraft(silent: true);
            });

        _ = IsVisualModeNow;
    }

    private void RenderVisualVariablePalette()
    {
        if (VisualVariablePalette is null) return;
        VisualVariablePalette.Children.Clear();
        if (_ws.Metrics.Count == 0)
        {
            VisualVariablePalette.Children.Add(new TextBlock
            {
                Text = "还没有科目卡片。请先在第 1 步导入表格，或点「添加现有数据」。",
                Style = (Style)Application.Current.Resources["DeskSecondaryText"],
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var m in _ws.Metrics)
        {
            var metric = m;
            var dsName = _ws.Datasets.FirstOrDefault(d => d.Id == metric.DatasetId)?.Name ?? "";
            var btn = new Button
            {
                Content = metric.Label,
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Background = Pal.AccentBg,
                Foreground = Pal.Accent,
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(0, 0, 8, 8),
                MinHeight = 40,
            };
            AutomationProperties.SetAutomationId(btn, "AdvVarChip_" + metric.Code);
            AutomationProperties.SetName(btn, "插入变量卡片 " + metric.Label);
            ToolTipService.SetToolTip(btn, $"来源：{dsName}（代号 {metric.Code}）。点击把「{metric.Label}」放到公式竖线位置。");
            btn.Click += (_, _) => InsertMetricBlock(metric);
            VisualVariablePalette.Children.Add(btn);
        }
    }

    private void InsertMetricBlock(AdvancedMetric m) => InsertBlocksAtCursor([MakeVarToken(m)], -1);

    private int EffectiveCursor(int count) => _blockCursor < 0 ? count : Math.Clamp(_blockCursor, 0, count);

    private void InsertBlocksAtCursor(List<AdvancedFormulaToken> insert, int cursorOffsetAfterInsert)
    {
        var tokens = AdvancedFormula.TokenizeForDisplay(FormulaBox.Text, _ws.Metrics);
        var pos = EffectiveCursor(tokens.Count);
        tokens.InsertRange(pos, insert);
        _formulaAuto = false;
        FormulaBox.Text = AdvancedFormula.JoinTokens(tokens);
        _blockCursor = cursorOffsetAfterInsert >= 0 ? pos + cursorOffsetAfterInsert : pos + insert.Count;
        _selectedBlockIndex = -1;
        Recalculate();
        SaveDraft(silent: true);
    }

    private void RenderBlockVarPickChoices()
    {
        if (BlockVarPickBox is null) return;
        var prev = _renderingBlocks;
        _renderingBlocks = true;
        try
        {
            BlockVarPickBox.Items.Clear();
            foreach (var m in _ws.Metrics)
                BlockVarPickBox.Items.Add(new MetricChoice(m.Label, m.Id));
        }
        finally { _renderingBlocks = prev; }
    }

    private void RenderVisualBlocks()
    {
        if (FormulaBlocksWrap is null) return;
        _renderingBlocks = true;
        try
        {
            var tokens = AdvancedFormula.TokenizeForDisplay(FormulaBox.Text, _ws.Metrics);
            var cur = EffectiveCursor(tokens.Count);
            _blockCursor = cur;
            if (_selectedBlockIndex < 0 || _selectedBlockIndex >= tokens.Count) _selectedBlockIndex = -1;

            FormulaBlocksWrap.Children.Clear();

            Button GapBar(int pos)
            {
                var isHere = pos == cur;
                var b = new Button
                {
                    Content = isHere ? "┃" : "│",
                    Width = 20,
                    MinHeight = 36,
                    Height = 38,
                    Padding = new Thickness(0),
                    FontSize = isHere ? 22 : 15,
                    FontWeight = isHere ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                    Foreground = isHere ? Pal.Accent : Pal.StrokeStrong,
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Margin = new Thickness(0, 0, 2, 6),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var capturedPos = pos;
                AutomationProperties.SetAutomationId(b, "AdvBlockGap_" + pos);
                AutomationProperties.SetName(b, $"插入位置移到第 {pos + 1} 块处");
                ToolTipService.SetToolTip(b, isHere ? "当前插入位置（新积木会插在这里）" : $"点这里把插入竖线移到第 {pos} 块之后");
                b.Click += (_, _) =>
                {
                    _blockCursor = capturedPos;
                    _selectedBlockIndex = -1;
                    RenderVisualBlocks();
                };
                return b;
            }

            for (var i = 0; i <= tokens.Count; i++)
            {
                FormulaBlocksWrap.Children.Add(GapBar(i));
                if (i == tokens.Count) break;
                var t = tokens[i];
                var idx = i;
                var isSelected = _selectedBlockIndex == idx;
                var bg = Pal.TileBg;
                var fg = Pal.Primary;
                var border = Pal.Stroke;
                var weight = Microsoft.UI.Text.FontWeights.Normal;
                var tip = "点击选中这块积木";

                switch (t.Kind)
                {
                    case AdvancedFormulaTokenKind.Variable:
                        bg = Pal.AccentBg; fg = Pal.Accent; border = Pal.Accent; weight = Microsoft.UI.Text.FontWeights.SemiBold;
                        var mInfo = _ws.Metrics.FirstOrDefault(m => m.Id == t.MetricId);
                        var dsName = mInfo is not null ? _ws.Datasets.FirstOrDefault(d => d.Id == mInfo.DatasetId)?.Name : "";
                        tip = $"科目/数据：{t.Display}（来自「{dsName}」，代号 {t.Raw}）\n点击选中后可在下方换科目或删除";
                        break;
                    case AdvancedFormulaTokenKind.Number:
                        bg = Pal.PositiveBg; fg = Pal.Positive; border = Pal.Stroke; weight = Microsoft.UI.Text.FontWeights.SemiBold;
                        tip = "数字：选中后可在下方直接改数值";
                        break;
                    case AdvancedFormulaTokenKind.Operator:
                        tip = "运算符（加/减/乘/除/比较）";
                        break;
                    case AdvancedFormulaTokenKind.Function:
                        bg = Pal.AccentTint; fg = Pal.Accent; border = Pal.Stroke; weight = Microsoft.UI.Text.FontWeights.SemiBold;
                        tip = $"函数：{t.Display}（后面括号里放它的计算对象）";
                        break;
                    case AdvancedFormulaTokenKind.LParen:
                    case AdvancedFormulaTokenKind.RParen:
                    case AdvancedFormulaTokenKind.Comma:
                        fg = Pal.Secondary;
                        tip = t.Kind == AdvancedFormulaTokenKind.Comma ? "分隔符：把前后分成不同部分" : "括号";
                        break;
                    case AdvancedFormulaTokenKind.Unknown:
                        bg = Pal.NegativeBg; fg = Pal.Danger; border = Pal.Danger; weight = Microsoft.UI.Text.FontWeights.Bold;
                        tip = "公式不认识这一块（可能是已删除的变量代号或多余字符），请选中后点「删除这一块」";
                        break;
                }

                var btn = new Button
                {
                    Content = t.Display,
                    Background = bg,
                    Foreground = fg,
                    BorderBrush = isSelected ? Pal.Danger : border,
                    BorderThickness = new Thickness(isSelected ? 2.5 : 1),
                    FontSize = 16,
                    FontWeight = isSelected ? Microsoft.UI.Text.FontWeights.Bold : weight,
                    Padding = new Thickness(11, 4, 11, 4),
                    MinHeight = 38,
                    Margin = new Thickness(2, 0, 3, 6),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(btn, "AdvBlock_" + idx);
                AutomationProperties.SetName(btn, $"积木第{idx + 1}块_{t.Display}");
                ToolTipService.SetToolTip(btn, tip);
                btn.Click += (_, _) =>
                {
                    _selectedBlockIndex = idx;
                    _blockCursor = idx + 1;
                    RenderVisualBlocks();
                };
                FormulaBlocksWrap.Children.Add(btn);
            }

            if (tokens.Count == 0)
            {
                FormulaBlocksWrap.Children.Add(new TextBlock
                {
                    Text = "公式还是空的：点上面的科目卡片和「＋ － × ÷」按钮，从这里搭起。",
                    Style = (Style)Application.Current.Resources["DeskSecondaryText"],
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 6),
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            UpdateSelectedBlockBar(tokens);
        }
        finally { _renderingBlocks = false; }
    }

    private void UpdateSelectedBlockBar(List<AdvancedFormulaToken> tokens)
    {
        var sel = _selectedBlockIndex;
        if (sel < 0 || sel >= tokens.Count)
        {
            SelectedBlockBar.Visibility = Visibility.Collapsed;
            return;
        }

        var t = tokens[sel];
        SelectedBlockBar.Visibility = Visibility.Visible;
        SelectedBlockLabel.Text = $"已选中第 {sel + 1} 块「{t.Display}」（竖线在它后面）";

        if (t.Kind == AdvancedFormulaTokenKind.Number)
        {
            BlockNumberEditBox.Visibility = Visibility.Visible;
            BlockNumberApplyBtn.Visibility = Visibility.Visible;
            if (BlockNumberEditBox.FocusState == FocusState.Unfocused) BlockNumberEditBox.Text = t.Raw;
            ToolTipService.SetToolTip(BlockNumberEditBox, "输入新数字后点右边「改这个数字」");
        }
        else
        {
            BlockNumberEditBox.Visibility = Visibility.Collapsed;
            BlockNumberApplyBtn.Visibility = Visibility.Collapsed;
        }

        if (t.Kind == AdvancedFormulaTokenKind.Variable && t.MetricId is not null)
        {
            BlockVarPickBox.Visibility = Visibility.Visible;
            if (BlockVarPickBox.Items.Count != _ws.Metrics.Count) RenderBlockVarPickChoices();
            foreach (var item in BlockVarPickBox.Items.OfType<MetricChoice>())
            {
                if (item.MetricId == t.MetricId) { BlockVarPickBox.SelectedItem = item; break; }
            }
            ToolTipService.SetToolTip(BlockVarPickBox, "换一个科目变量，直接替换当前选中的这块积木");
        }
        else
        {
            BlockVarPickBox.Visibility = Visibility.Collapsed;
        }
    }

    private void OnApplyBlockNumberClick(object sender, RoutedEventArgs e)
    {
        var tokens = AdvancedFormula.TokenizeForDisplay(FormulaBox.Text, _ws.Metrics);
        var sel = _selectedBlockIndex;
        if (sel < 0 || sel >= tokens.Count || tokens[sel].Kind != AdvancedFormulaTokenKind.Number) return;
        var raw = (BlockNumberEditBox.Text ?? "").Trim().Replace('−', '-');
        var isPct = raw.EndsWith('%');
        if (isPct) raw = raw[..^1];
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) &&
            !double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out v))
        {
            Shell?.Toast("数字格式不对，请输入如 0.2、5 这样的数字", 4);
            return;
        }
        if (isPct) v /= 100.0;
        tokens[sel] = MakeNumToken(v);
        FormulaBox.Text = AdvancedFormula.JoinTokens(tokens);
        _blockCursor = sel + 1;
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnBlockVarPickChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_renderingBlocks || BlockVarPickBox is null || BlockVarPickBox.Visibility != Visibility.Visible) return;
        var tokens = AdvancedFormula.TokenizeForDisplay(FormulaBox.Text, _ws.Metrics);
        var sel = _selectedBlockIndex;
        if (sel < 0 || sel >= tokens.Count || tokens[sel].Kind != AdvancedFormulaTokenKind.Variable) return;
        if (BlockVarPickBox.SelectedItem is not MetricChoice mc || tokens[sel].MetricId == mc.MetricId) return;
        var m = _ws.Metrics.FirstOrDefault(x => x.Id == mc.MetricId);
        if (m is null) return;
        tokens[sel] = MakeVarToken(m);
        FormulaBox.Text = AdvancedFormula.JoinTokens(tokens);
        _blockCursor = sel + 1;
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnDeleteSelectedBlockClick(object sender, RoutedEventArgs e)
    {
        var tokens = AdvancedFormula.TokenizeForDisplay(FormulaBox.Text, _ws.Metrics);
        var sel = _selectedBlockIndex;
        if (sel < 0 || sel >= tokens.Count) return;
        tokens.RemoveAt(sel);
        FormulaBox.Text = AdvancedFormula.JoinTokens(tokens);
        _blockCursor = sel;
        _selectedBlockIndex = -1;
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnClearBlockSelectionClick(object sender, RoutedEventArgs e)
    {
        _selectedBlockIndex = -1;
        RenderVisualBlocks();
    }

    // ================= 大白话解读与学生代入试算 =================

    private bool UsesFormulaInCurrentMode() =>
        _ws.ConvertMode != AdvancedConvertMode.RankBands || _ws.RankBands.Any(b => b.Action == AdvancedRankBandAction.FormulaTimesFactor);

    private string ConvertDescriptionText()
    {
        var roundText = _ws.RoundMode switch
        {
            AdvancedRoundMode.Floor => "向下取整",
            AdvancedRoundMode.Ceiling => "向上取整",
            _ => "四舍五入成整数",
        };
        var num = (double d) => AdvancedResultRow.FormatNumber(d);
        return _ws.ConvertMode switch
        {
            AdvancedConvertMode.Direct => $"公式算出来是几就是几分（{roundText}）",
            AdvancedConvertMode.ScaleOffset => $"把公式结果 × {num(_ws.Coefficient)}" + (Math.Abs(_ws.Offset) > 1e-9 ? $" 再 {( _ws.Offset >= 0 ? "加" : "减")} {num(Math.Abs(_ws.Offset))}" : "") + $"（{roundText}）",
            AdvancedConvertMode.Threshold => $"公式结果达到 {num(_ws.Threshold)} 分就给 {num(_ws.PassDelta)} 分，达不到给 {num(_ws.FailDelta)} 分",
            AdvancedConvertMode.PerPoints => $"公式结果每满 {num(_ws.PerPoints)} 分给 {num(_ws.PerBonus)} 分（不满的部分不计）",
            _ => "按排名分段规则",
        };
    }

    private void PopulateSampleStudents()
    {
        if (SampleStudentBox is null) return;
        var prevId = (SampleStudentBox.SelectedItem as SampleChoice)?.StudentId;
        SampleStudentBox.Items.Clear();
        foreach (var s in Services.Students.ListActive().OrderBy(x => x.StudentNo).ThenBy(x => x.Name))
            SampleStudentBox.Items.Add(new SampleChoice(s.Id, string.IsNullOrWhiteSpace(s.StudentNo) ? s.Name : $"{s.Name}（{s.StudentNo}）"));
        SampleChoice? pick = null;
        foreach (var item in SampleStudentBox.Items.OfType<SampleChoice>())
            if (item.StudentId == prevId) { pick = item; break; }
        SampleStudentBox.SelectedItem = pick ?? SampleStudentBox.Items.OfType<SampleChoice>().FirstOrDefault();
    }

    private void OnSampleStudentChanged(object sender, SelectionChangedEventArgs e) => RefreshPlainExplanation();

    private void RefreshPlainExplanation()
    {
        if (PlainLanguageText is null || SampleTraceText is null || FormulaBox is null) return;

        if (_ws.ConvertMode == AdvancedConvertMode.RankBands)
        {
            var rule = AdvancedBonusEngine.DescribeRankBands(_ws);
            if (UsesFormulaInCurrentMode())
                rule += "\n选「公式结果 × 系数」的段会先算公式：" + AdvancedFormula.DescribeChinese(FormulaBox.Text, _ws.Metrics);
            PlainLanguageText.Text = rule;
        }
        else
        {
            PlainLanguageText.Text = AdvancedFormula.DescribeChinese(FormulaBox.Text, _ws.Metrics) + "\n折算成加减分：" + ConvertDescriptionText();
        }

        if (SampleStudentBox.SelectedItem is not SampleChoice sample)
        {
            SampleTraceText.Text = "上方选择一位同学，就能看到他的分数代入后算出多少分。";
            return;
        }
        var row = _summary?.Rows.FirstOrDefault(r => r.StudentId == sample.StudentId);
        if (row is null)
        {
            SampleTraceText.Text = "正在搭建公式：公式写完整后，这里会自动显示这位同学代入后的算式和得分。";
            return;
        }

        var lookup = new Dictionary<string, double?>(StringComparer.Ordinal);
        foreach (var m in _ws.Metrics)
            lookup[m.Id] = _lastValues.TryGetValue(m.Id, out var map) && map.TryGetValue(row.StudentId, out var v) ? v : null;

        if (_ws.ConvertMode == AdvancedConvertMode.RankBands)
        {
            if (row.Rank is int rk)
            {
                var score = row.RawValue is double d ? AdvancedResultRow.FormatNumber(d) : "—";
                var text = $"{sample.Display} 的参照分数是 {score}，在全班排第 {rk} 名。\n计算过程：{row.StatusText}";
                if (UsesFormulaInCurrentMode())
                    text += $"\n公式代入：{AdvancedFormula.SubstituteValues(FormulaBox.Text, _ws.Metrics, lookup)}";
                SampleTraceText.Text = text;
            }
            else
            {
                SampleTraceText.Text = $"{sample.Display}：{row.StatusText}";
            }
            return;
        }

        var usedMetrics = _ws.Metrics.Where(m => _summary is not null && _summary.ReferencedMetricIds.Contains(m.Id)).ToList();
        var valsLine = usedMetrics.Count > 0
            ? $"{sample.Display} 的分数取值：" + string.Join("，", usedMetrics.Select(m => $"{m.Label}={(lookup[m.Id] is double dv ? AdvancedResultRow.FormatNumber(dv) : "缺失")}")) + "\n"
            : $"{sample.Display}：";

        var sub = AdvancedFormula.SubstituteValues(FormulaBox.Text, _ws.Metrics, lookup);
        var rawText = row.RawValue is double rv ? AdvancedResultRow.FormatNumber(rv) : "—";
        if (row.CanCalculate)
        {
            SampleTraceText.Text = $"{valsLine}代入算式：{sub} ＝ {rawText}\n" +
                                   $"最后加减分：{(row.ComputedDelta >= 0 ? "+" : "")}{row.ComputedDelta} 分（{ConvertDescriptionText()}）";
        }
        else
        {
            SampleTraceText.Text = $"{valsLine}代入算式：{sub}\n这位同学当前算不出加减分：{row.StatusText}";
        }
    }

    // ================= 按某表分数排名段区分运算 =================

    private void OnRankMetricChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || _renderingBands || RankMetricBox is null) return;
        ReadParamsToWs();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnRankOrderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || _renderingBands || RankOrderBox is null || ConvertModeBox is null) return;
        ReadParamsToWs();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void RenderRankMetricChoices()
    {
        if (RankMetricBox is null) return;
        var prevFlag = _renderingBands;
        _renderingBands = true;
        try
        {
            RankMetricBox.Items.Clear();
            foreach (var m in _ws.Metrics)
            {
                var dsName = _ws.Datasets.FirstOrDefault(d => d.Id == m.DatasetId)?.Name ?? "";
                if (dsName.Length > 16) dsName = dsName[..16] + "…";
                RankMetricBox.Items.Add(new MetricChoice($"{m.Label}（{dsName}）", m.Id));
            }
            if (_ws.Metrics.All(m => m.Id != _ws.RankMetricId))
                _ws.RankMetricId = _ws.Metrics.FirstOrDefault()?.Id;
            foreach (var item in RankMetricBox.Items.OfType<MetricChoice>())
                if (item.MetricId == _ws.RankMetricId) { RankMetricBox.SelectedItem = item; break; }
        }
        finally { _renderingBands = prevFlag; }
    }

    private void EnsureDefaultRankBands()
    {
        if (_ws.RankBands.Count > 0) return;
        _ws.RankBands.Add(new AdvancedRankBand { FromRank = 1, ToRank = 10, Action = AdvancedRankBandAction.FixedDelta, Value = 10 });
        _ws.RankBands.Add(new AdvancedRankBand { FromRank = 11, ToRank = 30, Action = AdvancedRankBandAction.FixedDelta, Value = 5 });
        _ws.RankBands.Add(new AdvancedRankBand { FromRank = 31, ToRank = 0, Action = AdvancedRankBandAction.Skip, Value = 0 });
        if (string.IsNullOrWhiteSpace(_ws.RankMetricId)) _ws.RankMetricId = _ws.Metrics.FirstOrDefault()?.Id;
    }

    private void OnRankPresetTop10Click(object sender, RoutedEventArgs e)
    {
        _ws.RankBands = new List<AdvancedRankBand>
        {
            new() { FromRank = 1, ToRank = 10, Action = AdvancedRankBandAction.FixedDelta, Value = 10 },
            new() { FromRank = 11, ToRank = 30, Action = AdvancedRankBandAction.FixedDelta, Value = 5 },
            new() { FromRank = 31, ToRank = 0, Action = AdvancedRankBandAction.Skip, Value = 0 },
        };
        RenderRankBandsPanel();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnRankPresetThirdsClick(object sender, RoutedEventArgs e)
    {
        var n = Math.Max(1, Services.Students.ListActive().Count);
        var r1 = Math.Max(1, (int)Math.Round(n / 3.0, MidpointRounding.AwayFromZero));
        var r2 = Math.Max(r1, (int)Math.Round(n * 2.0 / 3.0, MidpointRounding.AwayFromZero));
        if (r1 >= r2) r1 = Math.Max(1, r2 - 1);
        _ws.RankBands = new List<AdvancedRankBand>
        {
            new() { FromRank = 1, ToRank = r1, Action = AdvancedRankBandAction.FixedDelta, Value = 10 },
            new() { FromRank = r1 + 1, ToRank = r2, Action = AdvancedRankBandAction.FixedDelta, Value = 5 },
            new() { FromRank = r2 + 1, ToRank = 0, Action = AdvancedRankBandAction.Skip, Value = 0 },
        };
        RenderRankBandsPanel();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnRankAddBandClick(object sender, RoutedEventArgs e)
    {
        var last = _ws.RankBands.LastOrDefault();
        var from = last is null ? 1 : (last.ToRank > 0 ? last.ToRank + 1 : last.FromRank + 10);
        _ws.RankBands.Add(new AdvancedRankBand { FromRank = from, ToRank = from + 9, Action = AdvancedRankBandAction.FixedDelta, Value = 3 });
        RenderRankBandsPanel();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void RenderRankBandsPanel()
    {
        if (RankBandsListPanel is null) return;
        _renderingBands = true;
        try
        {
            _bandNumberInputs.Clear();
            RankBandsListPanel.Children.Clear();
            UnrankedDeltaInput.Value = _ws.UnrankedDelta;
            SelectComboByTag(RankOrderBox, _ws.RankOrder.ToString());
            RenderRankMetricChoices();

            if (_ws.ConvertMode == AdvancedConvertMode.RankBands) EnsureDefaultRankBands();
            RenderRankMetricChoices();

            for (var i = 0; i < _ws.RankBands.Count; i++)
            {
                var band = _ws.RankBands[i];
                var bi = i;
                var card = new Border
                {
                    BorderBrush = Pal.Stroke,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8),
                    Background = Pal.RowAlt,
                };
                var wrap = new WrapPanel { Orientation = Orientation.Horizontal, Spacing = 14 };

                void AddNum(NumberInput ni)
                {
                    wrap.Children.Add(ni);
                    _bandNumberInputs.Add(ni);
                }

                var rangePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                rangePanel.Children.Add(new TextBlock
                {
                    Text = $"第 {bi + 1} 段", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 18, 4, 0),
                });

                var fromNi = new NumberInput { Header = "起始名次（含）" };
                fromNi.Decimals = 0; fromNi.Minimum = 1; fromNi.Maximum = 100000; fromNi.Step = 1; fromNi.BoxWidth = 64; fromNi.Value = band.FromRank;
                AutomationProperties.SetAutomationId(fromNi, $"AdvBandFrom_{bi}");
                fromNi.ValueChanged += v => { band.FromRank = Math.Max(1, (int)v); OnBandEdited(); };
                rangePanel.Children.Add(fromNi);
                _bandNumberInputs.Add(fromNi);

                var toNi = new NumberInput { Header = "结束名次（含）" };
                toNi.Decimals = 0; toNi.Minimum = 1; toNi.Maximum = 100000; toNi.Step = 1; toNi.BoxWidth = 64;
                toNi.IsEnabled = band.ToRank > 0;
                toNi.Value = band.ToRank > 0 ? band.ToRank : Math.Max(band.FromRank, band.FromRank + 1);
                if (band.ToRank <= 0) toNi.SetBlank();
                AutomationProperties.SetAutomationId(toNi, $"AdvBandTo_{bi}");
                toNi.ValueChanged += v => { band.ToRank = Math.Max(1, (int)v); OnBandEdited(); };
                rangePanel.Children.Add(toNi);
                _bandNumberInputs.Add(toNi);

                var toLast = new CheckBox { Content = "到最后一名", IsChecked = band.ToRank <= 0, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 16, 0, 0) };
                AutomationProperties.SetAutomationId(toLast, $"AdvBandToLast_{bi}");
                toLast.Checked += (_, _) => { band.ToRank = 0; RenderRankBandsPanel(); Recalculate(); SaveDraft(silent: true); };
                toLast.Unchecked += (_, _) =>
                {
                    if (band.ToRank == 0) band.ToRank = Math.Max(band.FromRank + 1, band.FromRank + 10);
                    RenderRankBandsPanel(); Recalculate(); SaveDraft(silent: true);
                };
                rangePanel.Children.Add(toLast);
                wrap.Children.Add(rangePanel);

                var actionBox = new ComboBox
                {
                    Header = "这一段的运算方式",
                    MinWidth = 200,
                    Margin = new Thickness(0, 0, 0, 0),
                };
                actionBox.Items.Add(new ComboBoxItem { Content = "固定加/扣分", Tag = "FixedDelta" });
                actionBox.Items.Add(new ComboBoxItem { Content = "这张表的分数 × 系数", Tag = "ScoreTimesFactor" });
                actionBox.Items.Add(new ComboBoxItem { Content = "上方公式结果 × 系数", Tag = "FormulaTimesFactor" });
                actionBox.Items.Add(new ComboBoxItem { Content = "本段不加不减（0 分）", Tag = "Skip" });
                SelectComboByTag(actionBox, band.Action.ToString());
                AutomationProperties.SetAutomationId(actionBox, $"AdvBandAction_{bi}");
                actionBox.SelectionChanged += (_, _) =>
                {
                    if (_renderingBands) return;
                    var tag = (actionBox.SelectedItem as ComboBoxItem)?.Tag as string;
                    if (!Enum.TryParse<AdvancedRankBandAction>(tag, out var next) || next == band.Action) return;
                    band.Action = next;
                    band.Value = next switch
                    {
                        AdvancedRankBandAction.FixedDelta => 10,
                        AdvancedRankBandAction.ScoreTimesFactor or AdvancedRankBandAction.FormulaTimesFactor => 0.1,
                        _ => 0,
                    };
                    band.Offset = 0;
                    RenderRankBandsPanel();
                    Recalculate();
                    SaveDraft(silent: true);
                };
                wrap.Children.Add(actionBox);

                if (band.Action == AdvancedRankBandAction.FixedDelta)
                {
                    var valNi = new NumberInput { Header = "固定加/扣几分（可负）" };
                    valNi.Decimals = 0; valNi.Minimum = -10000; valNi.Maximum = 10000; valNi.Step = 1; valNi.BoxWidth = 78; valNi.Value = band.Value;
                    AutomationProperties.SetAutomationId(valNi, $"AdvBandVal_{bi}");
                    valNi.ValueChanged += v => { band.Value = v; OnBandEdited(); };
                    AddNum(valNi);
                }
                else if (band.Action is AdvancedRankBandAction.ScoreTimesFactor or AdvancedRankBandAction.FormulaTimesFactor)
                {
                    var coefNi = new NumberInput { Header = "乘的系数（×）" };
                    coefNi.Decimals = 3; coefNi.Minimum = -1000; coefNi.Maximum = 1000; coefNi.Step = 0.05; coefNi.BoxWidth = 76; coefNi.Value = band.Value;
                    AutomationProperties.SetAutomationId(coefNi, $"AdvBandCoef_{bi}");
                    coefNi.ValueChanged += v => { band.Value = v; OnBandEdited(); };
                    AddNum(coefNi);

                    var offNi = new NumberInput { Header = "再加减偏移（默认0）" };
                    offNi.Decimals = 2; offNi.Minimum = -10000; offNi.Maximum = 10000; offNi.Step = 1; offNi.BoxWidth = 70; offNi.Value = band.Offset;
                    AutomationProperties.SetAutomationId(offNi, $"AdvBandOffset_{bi}");
                    offNi.ValueChanged += v => { band.Offset = v; OnBandEdited(); };
                    AddNum(offNi);
                }
                else
                {
                    wrap.Children.Add(new TextBlock
                    {
                        Text = "这一名次段统一得 0 分，默认不勾选。",
                        Style = (Style)Application.Current.Resources["DeskSecondaryText"],
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 18, 0, 0),
                    });
                }

                var ops = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 18, 0, 0) };
                var upBtn = new Button { Content = "上移", IsEnabled = bi > 0, Style = (Style)Application.Current.Resources["DeskButton"] };
                AutomationProperties.SetName(upBtn, $"分段上移第{bi + 1}段");
                upBtn.Click += (_, _) =>
                {
                    (_ws.RankBands[bi - 1], _ws.RankBands[bi]) = (_ws.RankBands[bi], _ws.RankBands[bi - 1]);
                    RenderRankBandsPanel(); Recalculate(); SaveDraft(silent: true);
                };
                var downBtn = new Button { Content = "下移", IsEnabled = bi < _ws.RankBands.Count - 1, Style = (Style)Application.Current.Resources["DeskButton"] };
                AutomationProperties.SetName(downBtn, $"分段下移第{bi + 1}段");
                downBtn.Click += (_, _) =>
                {
                    (_ws.RankBands[bi + 1], _ws.RankBands[bi]) = (_ws.RankBands[bi], _ws.RankBands[bi + 1]);
                    RenderRankBandsPanel(); Recalculate(); SaveDraft(silent: true);
                };
                var delBtn = new Button { Content = "删除这段", Style = (Style)Application.Current.Resources["DeskButton"] };
                AutomationProperties.SetAutomationId(delBtn, $"AdvRankBandDel_{bi}");
                delBtn.Click += (_, _) =>
                {
                    _ws.RankBands.RemoveAt(bi);
                    RenderRankBandsPanel(); Recalculate(); SaveDraft(silent: true);
                };
                ops.Children.Add(upBtn); ops.Children.Add(downBtn); ops.Children.Add(delBtn);
                wrap.Children.Add(ops);

                card.Child = wrap;
                RankBandsListPanel.Children.Add(card);
            }

            RenderRankBandHintText();
        }
        finally { _renderingBands = false; }
    }

    private void OnBandEdited()
    {
        if (_loadingUi || _renderingBands) return;
        ReadParamsToWs();
        Recalculate();
        SaveDraft(silent: true);
    }

    private static string FormatRankRangeCompact(int from, int to)
    {
        if (to <= 0) return $"第{from}名起";
        return from == to ? $"第{from}名" : $"第{from}~{to}名";
    }

    private void RenderRankBandHintText()
    {
        if (RankBandHintText is null || _ws.ConvertMode != AdvancedConvertMode.RankBands)
        {
            if (RankBandHintText is not null) RankBandHintText.Text = "";
            return;
        }

        var text = AdvancedBonusEngine.DescribeRankBands(_ws);

        // 重叠检查
        for (var i = 0; i < _ws.RankBands.Count; i++)
        {
            for (var j = i + 1; j < _ws.RankBands.Count; j++)
            {
                var a = _ws.RankBands[i]; var b = _ws.RankBands[j];
                var aEnd = a.ToRank <= 0 ? int.MaxValue : a.ToRank;
                var bEnd = b.ToRank <= 0 ? int.MaxValue : b.ToRank;
                if (a.FromRank <= bEnd && b.FromRank <= aEnd)
                    text += $"\n提示：第 {i + 1} 段与第 {j + 1} 段名次有重叠，重叠的名次按排在上面的一段算。";
            }
        }

        // 用当前真实名次检查「漏段」
        if (_summary is { ConfigError: null, CompileError: null })
        {
            var presentRanks = _summary.Rows.Where(r => r.Rank.HasValue).Select(r => r.Rank!.Value).Distinct().OrderBy(x => x).ToList();
            var missing = presentRanks.Where(rk => !_ws.RankBands.Any(b => rk >= b.FromRank && (b.ToRank <= 0 || rk <= b.ToRank))).ToList();
            if (missing.Count > 0)
            {
                var ranges = new List<string>();
                var start = missing[0]; var prev = missing[0];
                foreach (var r in missing.Skip(1))
                {
                    if (r == prev + 1) { prev = r; continue; }
                    ranges.Add(FormatRankRangeCompact(start, prev));
                    start = prev = r;
                }
                ranges.Add(FormatRankRangeCompact(start, prev));
                text += $"\n注意：目前第 {string.Join("、", ranges)} 的学生不在任何分段内（这些行显示未命中分段，不会自动入账）。想让最后都兜底，可把某一段勾上「到最后一名」。";
            }
        }
        RankBandHintText.Text = text;
    }
}

