using ClassPoints.App.Services;
using ClassPoints.App.Theme;
using ClassPoints.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClassPoints.App.Controls;

/// <summary>
/// 粘贴导入：OCR 软件复制出来的文字、或直接从 Excel 复制的多行多列内容。
/// 在框内即时显示解析行列预览；校验失败只标红不关闭，绝不在框里再弹一层对话框。
/// </summary>
public sealed class AdvancedTextImportDialog
{
    private readonly ContentDialog _dialog;
    private readonly TextBox _nameBox;
    private readonly TextBox _textBox;
    private readonly TextBlock _previewText;
    private readonly TextBlock _errorText;

    public string DatasetName => string.IsNullOrWhiteSpace(_nameBox.Text) ? "粘贴数据" : _nameBox.Text.Trim();
    public string RawText => _textBox.Text ?? "";

    public AdvancedTextImportDialog(XamlRoot root, string? initialText)
    {
        _nameBox = new TextBox
        {
            Header = "这份数据叫什么名字（方便认，例如：周测物理）",
            Text = "粘贴数据",
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetName(_nameBox, "数据源名称");
        AutomationProperties.SetAutomationId(_nameBox, "AdvPasteNameBox");

        _textBox = new TextBox
        {
            Header = "粘贴内容（支持 Excel 复制、Tab、逗号 CSV、竖线 | 或空格分隔）",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 280,
            FontFamily = new FontFamily("Consolas"),
            PlaceholderText = "姓名\t语文\t数学\n张三\t86\t92\n李四\t78\t85\n\n也可以直接粘贴 OCR 软件识别出来的整段文字。",
        };
        AutomationProperties.SetName(_textBox, "粘贴表格或 OCR 文字");
        AutomationProperties.SetAutomationId(_textBox, "AdvPasteTextBox");

        if (!string.IsNullOrWhiteSpace(initialText))
        {
            _textBox.Text = initialText;
            _nameBox.Text = "剪贴板数据";
        }

        _previewText = new TextBlock
        {
            Style = Styled("DeskSecondaryText"),
            TextWrapping = TextWrapping.Wrap,
        };
        _errorText = new TextBlock
        {
            Foreground = Pal.Danger,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        _textBox.TextChanged += (_, _) => UpdatePreview();

        var hint = new TextBlock
        {
            Text = "提示：如果每行开头带「1.」「2、」等序号会自动剥离；没识别出表格结构时点「取消」也不会导入空数据。",
            Style = Styled("DeskSecondaryText"),
            TextWrapping = TextWrapping.Wrap,
        };

        var body = new StackPanel { Width = 680, Spacing = 10 };
        body.Children.Add(hint);
        body.Children.Add(_nameBox);
        body.Children.Add(_textBox);
        body.Children.Add(_previewText);
        body.Children.Add(_errorText);

        _dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "粘贴 OCR 文字 / 表格数据",
            Content = new ScrollViewer { Content = body, MaxHeight = 640 },
            PrimaryButtonText = "解析并导入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            PrimaryButtonStyle = Styled("DeskPrimaryButton"),
        };
        _dialog.PrimaryButtonClick += OnPrimary;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        try
        {
            var grid = AdvancedTableParser.FromPlainText(_textBox.Text);
            if (grid.RowCount == 0)
            {
                _previewText.Text = "还没有可解析的内容。";
                return;
            }
            var firstRow = string.Join(" | ", grid.Rows[0].Take(8));
            _previewText.Text = $"预览：共 {grid.RowCount} 行、最多 {grid.ColumnCount} 列。第一行：{firstRow}" +
                                (grid.ColumnCount > 8 ? " …" : "");
        }
        catch (Exception ex)
        {
            _previewText.Text = "预览失败：" + ex.Message;
        }
    }

    private void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var grid = AdvancedTableParser.FromPlainText(_textBox.Text);
        if (grid.RowCount == 0 || grid.ColumnCount < 1)
        {
            args.Cancel = true;
            _errorText.Text = "没有解析出表格内容，请先粘贴数据（至少要有姓名和数值两列）。";
            _errorText.Visibility = Visibility.Visible;
            return;
        }

        var nonEmptyRows = grid.Rows.Count(r => r.Any(c => !string.IsNullOrWhiteSpace(c)));
        if (nonEmptyRows < 1)
        {
            args.Cancel = true;
            _errorText.Text = "粘贴的内容全是空白，请检查后再导入。";
            _errorText.Visibility = Visibility.Visible;
            return;
        }
    }

    public static async Task<(bool Ok, SheetGrid? Grid, string Name)> ShowAsync(XamlRoot root, string? initialText = null)
    {
        var dlg = new AdvancedTextImportDialog(root, initialText);
        var result = await Dialogs.ShowAsync(dlg._dialog);
        if (result != ContentDialogResult.Primary) return (false, null, "");
        var grid = AdvancedTableParser.FromPlainText(dlg.RawText);
        return (true, grid, dlg.DatasetName);
    }

    private static Style Styled(string key) => (Style)Application.Current.Resources[key];
}
