using ClassPoints.App.Services;
using ClassPoints.App.Theme;
using ClassPoints.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ClassPoints.App.Controls;

/// <summary>
/// 数据源的「字段与匹配设置 / 逐行修正数据」弹窗。
/// 全程在传入工作区的副本上改：点「确定」并校验通过才交给页面替换，点「取消」原样不动。
/// 不在弹窗内再弹任何 ContentDialog；重画列表只在切表头、切页或切页签时发生，打字只改数据不重建控件。
/// </summary>
public sealed class AdvancedSourceDialog
{
    private sealed record OptionItem(string Display, object? Value)
    {
        public override string ToString() => Display;
    }

    private sealed class MetricCheckRow
    {
        public required int ColumnIndex;
        public required CheckBox Check = null!;
        public required TextBox LabelBox = null!;
    }

    private readonly ContentDialog _dialog;
    private readonly AdvancedBonusWorkspace _ws;
    private readonly string _datasetId;
    private readonly IReadOnlyList<Student> _students;
    private AdvancedDataset _ds => _ws.Datasets.First(d => d.Id == _datasetId);

    private readonly SelectorBar _tabs = new();
    private readonly StackPanel _settingsPanel = new() { Spacing = 12 };
    private readonly StackPanel _rowsOuter = new() { Spacing = 10 };
    private readonly ScrollViewer _contentScroll = new() { MaxHeight = 600 };

    private readonly TextBox _nameBox = new() { Width = 320, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox _headerRowBox = new() { MinWidth = 150 };
    private readonly ComboBox _nameColBox = new() { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _noColBox = new() { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _classColBox = new() { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _classFilterBox = new() { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _dupModeBox = new() { MinWidth = 190 };
    private readonly StackPanel _metricChecksPanel = new() { Spacing = 6 };
    private List<MetricCheckRow> _metricChecks = [];

    private readonly TextBlock _matchSummaryText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _rowsListPanel = new() { Spacing = 4 };
    private readonly TextBlock _pageText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _prevPageBtn = new() { Content = "上一页" };
    private readonly Button _nextPageBtn = new() { Content = "下一页" };
    private int _page;
    private const int PageSize = 50;
    private bool _buildingRows;

    private readonly TextBlock _errorText = new()
    {
        Foreground = Pal.Danger,
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
    };

    public AdvancedBonusWorkspace ResultWorkspace { get; private set; }

    public AdvancedSourceDialog(XamlRoot root, AdvancedBonusWorkspace workspace, string datasetId, IReadOnlyList<Student> students)
    {
        _ws = workspace.Clone();
        _datasetId = datasetId;
        _students = students.Where(s => s.Active && s.DeletedAt is null).ToList();
        ResultWorkspace = _ws;

        var ds = _ds;
        AutomationProperties.SetName(_nameBox, "数据源名称");
        AutomationProperties.SetAutomationId(_nameBox, "AdvSourceNameBox");
        _nameBox.Header = "数据源名称";
        _nameBox.Text = ds.Name;

        _headerRowBox.Header = "表头在第几行";
        AutomationProperties.SetName(_headerRowBox, "表头行");
        _nameColBox.Header = "姓名列";
        AutomationProperties.SetName(_nameColBox, "姓名列");
        _noColBox.Header = "学号列（可选）";
        AutomationProperties.SetName(_noColBox, "学号列");
        _classColBox.Header = "班级列（可选）";
        AutomationProperties.SetName(_classColBox, "班级列");
        _classFilterBox.Header = "只算哪个班";
        AutomationProperties.SetName(_classFilterBox, "班级筛选");
        _dupModeBox.Header = "同一学生出现多次时";
        AutomationProperties.SetName(_dupModeBox, "重复值处理");

        _dupModeBox.Items.Add(new OptionItem("取第一次出现的值", AdvancedDuplicateModes.First));
        _dupModeBox.Items.Add(new OptionItem("取最后一次的值", AdvancedDuplicateModes.Last));
        _dupModeBox.Items.Add(new OptionItem("多次出现取平均值", AdvancedDuplicateModes.Average));
        _dupModeBox.Items.Add(new OptionItem("多次出现累加起来", AdvancedDuplicateModes.Sum));
        _dupModeBox.SelectedIndex = ds.DuplicateMode switch
        {
            AdvancedDuplicateModes.Last => 1,
            AdvancedDuplicateModes.Average => 2,
            AdvancedDuplicateModes.Sum => 3,
            _ => 0,
        };

        _tabs.Items.Add(new SelectorBarItem { Text = "字段与匹配设置", IsSelected = true });
        _tabs.Items.Add(new SelectorBarItem { Text = "逐行修正数据" });
        _tabs.SelectionChanged += (_, _) =>
        {
            var isSettings = _tabs.SelectedItem is null || ReferenceEquals(_tabs.SelectedItem, _tabs.Items[0]);
            _settingsPanel.Visibility = isSettings ? Visibility.Visible : Visibility.Collapsed;
            _rowsOuter.Visibility = isSettings ? Visibility.Collapsed : Visibility.Visible;
            if (!isSettings) RebuildRowsList();
        };

        BuildSettingsPanel();
        BuildRowsPanel();

        var host = new StackPanel { Width = 520, Spacing = 10 };
        host.Children.Add(_tabs);
        host.Children.Add(_settingsPanel);
        host.Children.Add(_rowsOuter);
        host.Children.Add(_errorText);

        _dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = $"数据源设置：{ds.Name}",
            Content = host,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            PrimaryButtonStyle = (Style)Application.Current.Resources["DeskPrimaryButton"],
        };
        // 保持系统标准弹窗宽度（内容约 520px），避免自定义 MaxWidth 导致 ContentDialog 居中定位偏移。
        _dialog.PrimaryButtonClick += OnPrimary;
    }

    private void BuildSettingsPanel()
    {
        _settingsPanel.Children.Clear();
        var ds = _ds;

        if (ds.Kind == AdvancedSourceKind.Existing)
        {
            _settingsPanel.Children.Add(_nameBox);
            _settingsPanel.Children.Add(new TextBlock
            {
                Text = "这是班级现有数据，值直接按学生从库里实时读取，不需要设置表头和匹配。变量别名可在下面的「参与计算的变量」里改。",
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["DeskSecondaryText"],
            });
            var aliasRow = new StackPanel { Spacing = 6 };
            foreach (var m in _ws.Metrics.Where(m => m.DatasetId == _datasetId))
            {
                var box = new TextBox { Header = $"变量代号 {m.Code} 的别名", Text = m.Label, Width = 300 };
                box.TextChanged += (_, _) =>
                {
                    m.Label = string.IsNullOrWhiteSpace(box.Text) ? m.Code : box.Text.Trim();
                };
                aliasRow.Children.Add(box);
            }
            _settingsPanel.Children.Add(aliasRow);
            return;
        }

        _settingsPanel.Children.Add(_nameBox);

        // 表头行候选：前 15 行
        _headerRowBox.Items.Clear();
        for (var i = 0; i < Math.Min(15, Math.Max(1, ds.RawGridRows.Count)); i++)
            _headerRowBox.Items.Add(new OptionItem($"第 {i + 1} 行{(i == ds.HeaderRow ? "（当前）" : "")}", i));
        _headerRowBox.SelectedItem = _headerRowBox.Items.Cast<OptionItem>().FirstOrDefault(o => (int)o.Value! == ds.HeaderRow);
        _headerRowBox.SelectionChanged += (_, _) =>
        {
            if (_headerRowBox.SelectedItem is not OptionItem opt) return;
            var newHeader = (int)opt.Value!;
            if (newHeader == ds.HeaderRow) return;
            RebuildLayoutForHeader(newHeader);
        };
        _settingsPanel.Children.Add(_headerRowBox);

        var colGrid = new Grid { ColumnSpacing = 12, RowSpacing = 10 };
        colGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        colGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        colGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        colGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Put(colGrid, _nameColBox, 0, 0);
        Put(colGrid, _noColBox, 0, 1);
        Put(colGrid, _classColBox, 1, 0);
        Put(colGrid, _classFilterBox, 1, 1);
        _settingsPanel.Children.Add(colGrid);

        _nameColBox.SelectionChanged += (_, _) =>
        {
            if (_nameColBox.SelectedItem is OptionItem { Value: int idx } && ds.NameColumn != idx)
            {
                ds.NameColumn = idx;
                RebuildRowsIfVisible();
            }
        };
        _noColBox.SelectionChanged += (_, _) =>
        {
            if (_noColBox.SelectedItem is OptionItem { Value: int idx } && ds.StudentNoColumn != idx)
            {
                ds.StudentNoColumn = idx;
                RebuildRowsIfVisible();
            }
        };
        _classColBox.SelectionChanged += (_, _) =>
        {
            if (_classColBox.SelectedItem is OptionItem { Value: int idx } && ds.ClassColumn != idx)
            {
                ds.ClassColumn = idx;
                PopulateClassFilter();
                if (ds.ClassColumn < 0) ds.ClassFilter = "";
            }
        };
        _classFilterBox.SelectionChanged += (_, _) =>
        {
            if (_classFilterBox.SelectedItem is OptionItem opt)
                ds.ClassFilter = opt.Value as string ?? "";
        };
        _dupModeBox.SelectionChanged += (_, _) =>
        {
            ds.DuplicateMode = (_dupModeBox.SelectedItem as OptionItem)?.Value as string ?? AdvancedDuplicateModes.First;
        };

        _settingsPanel.Children.Add(_dupModeBox);
        _settingsPanel.Children.Add(new TextBlock
        {
            Text = "勾选要参与公式运算的数值列（每一列会生成一个代号，如 A、B），右边方框可改变量别名：",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["DeskBodyText"],
        });
        _settingsPanel.Children.Add(new Border
        {
            BorderBrush = Pal.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = new ScrollViewer { MaxHeight = 240, Content = _metricChecksPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        });

        PopulateColumnCombos();
        PopulateMetricChecks(selectedColumns: null);
    }

    private static void Put(Grid g, FrameworkElement el, int row, int col)
    {
        Grid.SetRow(el, row);
        Grid.SetColumn(el, col);
        g.Children.Add(el);
    }

    private void RebuildLayoutForHeader(int headerRow)
    {
        var ds = _ds;
        var oldChecked = _metricChecks.Where(r => r.Check.IsChecked == true).Select(r => r.ColumnIndex).ToHashSet();
        var oldLabels = _metricChecks.Where(r => !string.IsNullOrWhiteSpace(r.LabelBox.Text))
            .ToDictionary(r => r.ColumnIndex, r => r.LabelBox.Text.Trim());
        var suggestion = AdvancedDatasetBuilder.BuildSuggestionForHeader(ds, headerRow);
        AdvancedDatasetBuilder.ApplySuggestion(ds, suggestion);

        // 表头行变了：重选表头行 ComboBox 文本但不再触发重建（此时 HeaderRow 已等于 newHeader）
        PopulateColumnCombos();
        var chosen = suggestion.MetricColumns.Where(c => oldChecked.Count == 0 || oldChecked.Contains(c)).ToList();
        foreach (var c in oldChecked.Where(c => c < ds.Headers.Count && !chosen.Contains(c))) chosen.Add(c);
        PopulateMetricChecks(chosen, oldLabels);
        RebuildRowsIfVisible();
    }

    private void PopulateColumnCombos()
    {
        var ds = _ds;
        void Fill(ComboBox box, bool allowNone, int selected)
        {
            box.Items.Clear();
            if (allowNone) box.Items.Add(new OptionItem("（无）", -1));
            for (var c = 0; c < ds.Headers.Count; c++)
                box.Items.Add(new OptionItem($"{ColumnName(c)}：{ds.Headers[c]}", c));
            box.SelectedItem = box.Items.Cast<OptionItem>().FirstOrDefault(o => (int)o.Value! == selected);
        }
        Fill(_nameColBox, false, ds.NameColumn);
        Fill(_noColBox, true, ds.StudentNoColumn);
        Fill(_classColBox, true, ds.ClassColumn);
        PopulateClassFilter();
    }

    private void PopulateClassFilter()
    {
        var ds = _ds;
        _classFilterBox.Items.Clear();
        _classFilterBox.Items.Add(new OptionItem("全部班级（不筛选）", ""));
        foreach (var c in ds.DistinctClasses())
            _classFilterBox.Items.Add(new OptionItem(c, c));
        _classFilterBox.SelectedItem = _classFilterBox.Items.Cast<OptionItem>()
            .FirstOrDefault(o => Equals(o.Value as string ?? "", ds.ClassFilter))
            ?? _classFilterBox.Items[0];
    }

    private void PopulateMetricChecks(IEnumerable<int>? selectedColumns, Dictionary<int, string>? customLabels = null)
    {
        _metricChecksPanel.Children.Clear();
        _metricChecks.Clear();
        var ds = _ds;
        var selected = selectedColumns?.ToHashSet() ?? AdvancedDatasetBuilder
            .SuggestMetricColumns(ds.RawGridRows, ds.Headers, ds.DataStartRow, ds.NameColumn, ds.StudentNoColumn, ds.ClassColumn).ToHashSet();

        var existing = _ws.Metrics.Where(m => m.DatasetId == _datasetId).ToList();
        foreach (var m in existing.Where(m => !selected.Contains(m.ColumnIndex) && selectedColumns is null).ToList())
        {
            selected.Add(m.ColumnIndex);
        }

        for (var c = 0; c < ds.Headers.Count; c++)
        {
            var isName = c == ds.NameColumn;
            var sample = ds.DataRowIndices().Take(5)
                .Select(i => AdvancedDatasetBuilderSample(ds, c, i))
                .Where(s => s.Length > 0).ToList();
            var sampleText = sample.Count > 0 ? string.Join("、", sample.Take(3)) : "（无样例）";

            var check = new CheckBox
            {
                Content = $"{ColumnName(c)} · {ds.Headers[c]}（样例：{sampleText}）",
                IsChecked = selected.Contains(c) && (!isName || selectedColumns is not null),
                MinWidth = 380,
            };
            AutomationProperties.SetName(check, $"参与列 {ds.Headers[c]}");

            var labelBox = new TextBox { Width = 160, PlaceholderText = "变量别名" };
            var existMetric = existing.FirstOrDefault(m => m.ColumnIndex == c);
            labelBox.Text = customLabels is not null && customLabels.TryGetValue(c, out var cl)
                ? cl
                : existMetric?.Label ?? AdvancedDatasetBuilder.UniqueLabel(ds.Headers[c], existing);

            check.MinWidth = 0;
            var rowPanel = new Grid { ColumnSpacing = 10 };
            rowPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Put(rowPanel, check, 0, 0);
            Put(rowPanel, labelBox, 0, 1);
            _metricChecksPanel.Children.Add(rowPanel);
            _metricChecks.Add(new MetricCheckRow { ColumnIndex = c, Check = check, LabelBox = labelBox });
        }
    }

    private static string AdvancedDatasetBuilderSample(AdvancedDataset ds, int col, int rowIdx)
    {
        var cells = ds.RawGridRows[rowIdx].Cells;
        return col < cells.Count ? (cells[col] ?? "").Trim() : "";
    }

    private static string ColumnName(int index) => index switch
    {
        < 26 => ((char)('A' + index)).ToString(),
        _ => "A" + (index - 25).ToString(),
    };

    private void BuildRowsPanel()
    {
        var bar = new Grid { ColumnSpacing = 10 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var rematchBtn = new Button
        {
            Content = "清除手动指定，按姓名/学号重新匹配",
            Style = (Style)Application.Current.Resources["DeskButton"],
        };
        AutomationProperties.SetName(rematchBtn, "重新自动匹配");
        rematchBtn.Click += (_, _) =>
        {
            foreach (var r in _ds.RawGridRows) r.AssignedStudentId = null;
            RebuildRowsList();
        };
        Put(bar, _matchSummaryText, 0, 0);
        Put(bar, rematchBtn, 0, 1);
        _rowsOuter.Children.Add(bar);

        _prevPageBtn.Style = (Style)Application.Current.Resources["DeskButton"];
        _nextPageBtn.Style = (Style)Application.Current.Resources["DeskButton"];
        _prevPageBtn.Click += (_, _) => { _page = Math.Max(0, _page - 1); RebuildRowsList(); };
        _nextPageBtn.Click += (_, _) => { _page++; RebuildRowsList(); };
        var pager = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        pager.Children.Add(_prevPageBtn);
        pager.Children.Add(_pageText);
        pager.Children.Add(_nextPageBtn);
        _rowsOuter.Children.Add(pager);

        _rowsOuter.Children.Add(new Border
        {
            BorderBrush = Pal.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Child = new ScrollViewer
            {
                MaxHeight = 390,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = _rowsListPanel,
            },
        });
    }

    private void RebuildRowsIfVisible()
    {
        if (_rowsOuter.Visibility == Visibility.Visible) RebuildRowsList();
    }

    private bool RebuildRowsList()
    {
        _buildingRows = true;
        try
        {
            _rowsListPanel.Children.Clear();
            var ds = _ds;
            var matched = AdvancedRowMatcher.Match(ds, _students).ToDictionary(m => m.RowIndex);
            var rowIndices = ds.DataRowIndices().Where(i => matched.ContainsKey(i)).ToList();
            var matchedCount = rowIndices.Count(i => matched[i].StudentId is not null);

            _matchSummaryText.Text = $"共 {rowIndices.Count} 个数据行：已匹配到本班 {matchedCount} 人，未匹配/忽略 {rowIndices.Count - matchedCount} 行。" +
                                     "右边格子可直接改值，改了立即生效。";

            if (rowIndices.Count == 0)
            {
                _page = 0;
                _pageText.Text = "0 / 0 页";
                _prevPageBtn.IsEnabled = false;
                _nextPageBtn.IsEnabled = false;
                return true;
            }

            var pages = Math.Max(1, (rowIndices.Count + PageSize - 1) / PageSize);
            _page = Math.Clamp(_page, 0, pages - 1);
            _pageText.Text = $"第 {_page + 1} / {pages} 页";
            _prevPageBtn.IsEnabled = _page > 0;
            _nextPageBtn.IsEnabled = _page < pages - 1;

            var colCount = Math.Max(ds.Headers.Count, rowIndices.Count > 0 ? ds.RawGridRows[rowIndices[^1]].Cells.Count : 1);
            colCount = Math.Min(colCount, AdvancedDatasetBuilder.MaxColumnsPerDataset);

            // 表头行
            var headerGrid = MakeRowGrid(colCount);
            var hLabel = new TextBlock { Text = "匹配到学生（原姓名）", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Width = 250 };
            Grid.SetColumn(hLabel, 0);
            headerGrid.Children.Add(hLabel);
            for (var c = 0; c < colCount; c++)
            {
                var t = new TextBlock { Text = ds.Headers.ElementAtOrDefault(c) ?? ColumnName(c), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
                Grid.SetColumn(t, c + 1);
                headerGrid.Children.Add(t);
            }
            _rowsListPanel.Children.Add(headerGrid);

            foreach (var rowIdx in rowIndices.Skip(_page * PageSize).Take(PageSize))
            {
                var m = matched[rowIdx];
                var raw = ds.RawGridRows[rowIdx];
                var grid = MakeRowGrid(colCount);

                var matchBox = new ComboBox { Width = 240, HorizontalAlignment = HorizontalAlignment.Left };
                matchBox.Items.Add(new OptionItem($"自动匹配（原表：{m.RawName}）", ""));
                matchBox.Items.Add(new OptionItem("忽略这一行", AdvancedRowMatcher.IgnoreSentinel));
                foreach (var s in _students)
                    matchBox.Items.Add(new OptionItem(s.Name + (string.IsNullOrEmpty(s.StudentNo) ? "" : $"（{s.StudentNo}）"), s.Id));

                var currentKey = raw.AssignedStudentId ?? "";
                matchBox.SelectedItem = matchBox.Items.Cast<OptionItem>().FirstOrDefault(o => Equals(o.Value as string ?? "", currentKey))
                    ?? matchBox.Items[0];
                var capturedRow = rowIdx;
                matchBox.SelectionChanged += (_, _) =>
                {
                    if (_buildingRows) return;
                    if (matchBox.SelectedItem is OptionItem opt)
                        raw.AssignedStudentId = string.IsNullOrEmpty(opt.Value as string) ? null : (string)opt.Value!;
                    RefreshMatchSummaryOnly(ds);
                };
                Grid.SetColumn(matchBox, 0);
                grid.Children.Add(matchBox);

                for (var c = 0; c < colCount; c++)
                {
                    var col = c;
                    var tb = new TextBox
                    {
                        Text = col < raw.Cells.Count ? raw.Cells[col] : "",
                        MinWidth = 110,
                        Padding = new Thickness(6, 4, 6, 4),
                    };
                    tb.TextChanged += (_, _) =>
                    {
                        if (_buildingRows) return;
                        while (raw.Cells.Count <= col) raw.Cells.Add("");
                        raw.Cells[col] = tb.Text;
                    };
                    Grid.SetColumn(tb, col + 1);
                    grid.Children.Add(tb);
                }
                _rowsListPanel.Children.Add(grid);
            }
            return true;
        }
        finally
        {
            _buildingRows = false;
        }
    }

    private void RefreshMatchSummaryOnly(AdvancedDataset ds)
    {
        var matched = AdvancedRowMatcher.Match(ds, _students);
        var matchedCount = matched.Count(r => r.StudentId is not null);
        _matchSummaryText.Text = $"共 {matched.Count} 个数据行：已匹配到本班 {matchedCount} 人，未匹配/忽略 {matched.Count - matchedCount} 行。" +
                                 "右边格子可直接改值，改了立即生效。";
    }

    private static Grid MakeRowGrid(int colCount)
    {
        var g = new Grid { ColumnSpacing = 6 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var c = 0; c < colCount; c++)
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        return g;
    }

    private void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var ds = _ds;
        var trimmedName = _nameBox.Text.Trim();
        ds.Name = trimmedName.Length == 0 ? ds.Name : trimmedName;

        if (ds.Kind == AdvancedSourceKind.Existing)
        {
            foreach (var m in _ws.Metrics.Where(m => m.DatasetId == _datasetId))
                m.Label = string.IsNullOrWhiteSpace(m.Label) ? m.Code : m.Label.Trim();
            ResultWorkspace = _ws;
            return;
        }

        if (ds.NameColumn < 0 || ds.NameColumn >= ds.Headers.Count)
        {
            args.Cancel = true;
            ShowError("请选对「姓名列」，否则无法把学生对应到本班名单。");
            return;
        }

        var checkedRows = _metricChecks.Where(r => r.Check.IsChecked == true).ToList();
        if (checkedRows.Count == 0)
        {
            args.Cancel = true;
            ShowError("请至少勾选一个参与计算的数值列（例如语文、数学或次数列）。");
            return;
        }

        // 移除本数据源被取消勾选的变量，保留还勾着的变量 Id 与代号
        var keepCols = checkedRows.Select(r => r.ColumnIndex).ToHashSet();
        _ws.Metrics.RemoveAll(m => m.DatasetId == _datasetId && !keepCols.Contains(m.ColumnIndex));

        foreach (var r in checkedRows)
        {
            var label = string.IsNullOrWhiteSpace(r.LabelBox.Text) ? ds.Headers[r.ColumnIndex] : r.LabelBox.Text.Trim();
            var exist = _ws.Metrics.FirstOrDefault(m => m.DatasetId == _datasetId && m.ColumnIndex == r.ColumnIndex);
            if (exist is null)
            {
                var code = _ws.AllocateCode();
                exist = new AdvancedMetric { Code = code, DatasetId = _datasetId, ColumnIndex = r.ColumnIndex, Label = label };
                _ws.Metrics.Add(exist);
            }
            exist.Label = AdvancedDatasetBuilder.UniqueLabel(label, _ws.Metrics, exist.Id);
        }

        // 如果公式还是空的，顺便给一个默认公式，省得老师再手敲
        if (string.IsNullOrWhiteSpace(_ws.Formula))
            _ws.Formula = AdvancedBonusEngine.SuggestDefaultFormula(_ws.Metrics);

        ResultWorkspace = _ws;
    }

    private void ShowError(string message)
    {
        _errorText.Text = message;
        _errorText.Visibility = Visibility.Visible;
    }

    public static async Task<AdvancedBonusWorkspace?> ShowAsync(
        XamlRoot root, AdvancedBonusWorkspace workspace, string datasetId, IReadOnlyList<Student> students)
    {
        var dlg = new AdvancedSourceDialog(root, workspace, datasetId, students);
        var result = await Dialogs.ShowAsync(dlg._dialog);
        return result == ContentDialogResult.Primary ? dlg.ResultWorkspace : null;
    }
}
