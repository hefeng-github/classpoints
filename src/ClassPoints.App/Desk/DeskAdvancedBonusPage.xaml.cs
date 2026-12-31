using ClassPoints.App.Controls;
using ClassPoints.App.Services;
using ClassPoints.App.Theme;
using ClassPoints.Core;
using ClassPoints.Data;
using ClassPoints.Data.Ocr;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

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

    private readonly AdvancedBonusStore _store;
    private AdvancedBonusWorkspace _ws = new();
    private string _classKey = "";
    private AdvancedCalculationSummary? _summary;
    private readonly List<(NumberInput Input, AdvancedResultRow Row)> _deltaInputs = [];

    private bool _loadedOnce;
    private bool _loadingUi;
    private bool _formulaAuto = true;
    private bool _ocrRunning;
    private bool _applying;

    public DeskAdvancedBonusPage()
    {
        InitializeComponent();
        _store = new AdvancedBonusStore(App.Services.Db);
        InitParamInputs();
        BuildFormulaButtons();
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

        RefreshEngineUi();
        PopulateExistingChoices();
        RenderDatasets();
        RenderVariables();
        RenderResultHeader();
        UpdateConvertPanelVisibility();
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
        _ws.Formula = FormulaBox.Text ?? "";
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
        UpdateConvertPanelVisibility();
    }

    private void UpdateConvertPanelVisibility()
    {
        ScaleOffsetPanel.Visibility = _ws.ConvertMode == AdvancedConvertMode.ScaleOffset ? Visibility.Visible : Visibility.Collapsed;
        ThresholdPanel.Visibility = _ws.ConvertMode == AdvancedConvertMode.Threshold ? Visibility.Visible : Visibility.Collapsed;
        PerPointsPanel.Visibility = _ws.ConvertMode == AdvancedConvertMode.PerPoints ? Visibility.Visible : Visibility.Collapsed;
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
            var code = m.Code;
            var btn = new Button
            {
                Content = $"{m.Code} = {m.Label}",
                Margin = new Thickness(0, 0, 8, 6),
                Style = (Style)Application.Current.Resources["DeskButton"],
            };
            AutomationProperties.SetName(btn, $"插入变量 {code} {m.Label}");
            ToolTipService.SetToolTip(btn, $"点击把代号 {code} 插入公式（也可以直接在公式里写「{m.Label}」）");
            btn.Click += (_, _) => InsertIntoFormula(code);
            VariablesWrapPanel.Children.Add(btn);
        }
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
        _formulaAuto = false;
    }

    private void OnConvertParamChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || ConvertModeBox is null) return;
        ReadParamsToWs();
        Recalculate();
        SaveDraft(silent: true);
    }

    private void OnNumberParamChanged(double _)
    {
        if (_loadingUi) return;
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
        CoeffInput.Value = _ws.Coefficient;
        OffsetInput.Value = _ws.Offset;
        ThresholdInput.Value = _ws.Threshold;
        PassDeltaInput.Value = _ws.PassDelta;
        FailDeltaInput.Value = _ws.FailDelta;
        PerPointsInput.Value = _ws.PerPoints;
        PerBonusInput.Value = _ws.PerBonus;
        _loadingUi = false;
        RenderDatasets();
        RenderVariables();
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
        _summary = AdvancedBonusEngine.Calculate(_ws, values, roster);

        if (_summary.CompileError is { } err)
        {
            FormulaStatusText.Text = "公式还没法计算：" + err + "。请修改公式后点「计算预览」（常见原因：引用了已移除的变量代号或函数括号没配对）。";
            FormulaStatusText.Foreground = Pal.Danger;
        }
        else
        {
            FormulaStatusText.Text = $"公式正常 · 共 {_ws.Metrics.Count} 个变量（引用 {_summary.ReferencedMetricIds.Count} 个）· 当前周期可入账 {_summary.Rows.Count(r => r.CanCalculate && r.Include && r.ComputedDelta != 0)} 人。" +
                                     "改公式后按回车或点「计算预览」。";
            FormulaStatusText.Foreground = Pal.Positive;
        }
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
        PutCell(grid, new TextBlock { Text = "勾选", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 0);
        PutCell(grid, new TextBlock { Text = "姓名", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 1);
        PutCell(grid, new TextBlock { Text = "学号", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 2);
        PutCell(grid, new TextBlock { Text = "计算值", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 3);
        PutCell(grid, new TextBlock { Text = "加减分（可改）", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 4);
        PutCell(grid, new TextBlock { Text = "说明", Style = (Style)Application.Current.Resources["DeskColumnHeader"] }, 5);
        ResultHeaderPanel.Children.Add(grid);
    }

    private static Grid MakeResultGrid()
    {
        var g = new Grid { ColumnSpacing = 10 };
        double[] widths = [44, 120, 100, 110, 150, 300];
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
            PutCell(grid, new TextBlock
            {
                Text = r.RawValueText,
                VerticalAlignment = VerticalAlignment.Center,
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

        var path = FileDialogs.Save("导出高级加分计算结果", $"高级加分结果-{DateTime.Now:MMdd-HHmm}.xlsx", FileFilter.Excel, ".xlsx");
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var rows = _summary.Rows.Select(r => new AdvancedExportRow(
                r.StudentName,
                r.StudentNo,
                r.RawValueText,
                (r.ComputedDelta >= 0 ? "+" : "") + r.ComputedDelta,
                (r.Include ? "已勾选入账 · " : "") + r.StatusText,
                _ws.Formula)).ToList();
            await File.WriteAllBytesAsync(path, AdvancedBonusExport.Build(_ws.Formula, Services.PeriodName, _ws.Metrics, rows));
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

        // 入账前强制把所有加减分输入框里的文本落定，避免手输后没失焦被漏掉
        foreach (var (input, _) in _deltaInputs) input.Commit();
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

        var preview = string.Join("\n", items.Take(12).Select(r =>
            $"  {r.StudentName}：{(r.ComputedDelta >= 0 ? "+" : "")}{r.ComputedDelta} 分（计算值 {r.RawValueText}）"));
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
            var lines = items.Select(r =>
            {
                var rule = new Rule { Id = "", Label = label, Delta = r.ComputedDelta };
                return new AwardLine(r.StudentId, rule, r.ComputedDelta, ForceOverCap: true, $"高级加分（公式：{_ws.Formula}）");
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
}
