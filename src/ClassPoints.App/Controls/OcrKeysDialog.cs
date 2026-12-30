using ClassPoints.App.Services;
using ClassPoints.App.Theme;
using ClassPoints.Data.Ocr;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClassPoints.App.Controls;

/// <summary>
/// 云端 OCR 服务配置弹窗：选引擎、填/改百度 API Key 与 Secret Key、测试连接。
/// 测试连接直接在框内更新状态文字，绝不在弹窗里再开第二层 ContentDialog。
/// </summary>
public sealed class OcrKeysDialog
{
    private readonly ContentDialog _dialog;
    private readonly ComboBox _engineBox;
    private readonly TextBox _akBox;
    private readonly PasswordBox _skBox;
    private readonly TextBlock _statusText;
    private readonly Button _testButton;
    private readonly Button _clearButton;
    private readonly TextBlock _hintText;

    public OcrKeysDialog(XamlRoot root)
    {
        var currentKind = SheetRecognitionService.CurrentEngine;
        _engineBox = new ComboBox
        {
            Width = 390,
            Header = "识别引擎（本机偏好，不同步）",
            Items =
            {
                new ComboBoxItem { Content = "云端 PaddleOCR-VL（最准，连笔草书也能认，送 200 页）", Tag = "paddle-vl" },
                new ComboBoxItem { Content = "云端手写文字识别（免费 1000 次/月，工整字够用）", Tag = "handwriting" },
                new ComboBoxItem { Content = "本机离线识别（免费不联网，仅限工整楷体）", Tag = "local" },
            },
            SelectedIndex = currentKind switch
            {
                CloudOcrEngineKind.BaiduHandwriting => 1,
                CloudOcrEngineKind.LocalOffline => 2,
                _ => 0,
            },
        };
        AutomationProperties.SetName(_engineBox, "识别引擎");

        var keys = SheetRecognitionService.LoadKeys();
        _akBox = new TextBox
        {
            Text = keys?.ApiKey ?? "",
            Header = "百度 API Key",
            PlaceholderText = "在百度智能云控制台「应用管理」复制",
            Width = 390,
        };
        AutomationProperties.SetName(_akBox, "百度 API Key");

        _skBox = new PasswordBox
        {
            Password = keys?.SecretKey ?? "",
            Header = "百度 Secret Key",
            PlaceholderText = "只加密保存在本机数据目录，不上传不共享",
            PasswordRevealMode = PasswordRevealMode.Peek,
            Width = 390,
        };
        AutomationProperties.SetName(_skBox, "百度 Secret Key");

        _hintText = new TextBlock
        {
            Text = "怎么获取：百度智能云 → 文字识别 → 应用管理 → 创建应用（接口勾选「文字识别」）。识别照片会传到百度云处理；不想联网请选「本机离线识别」。",
            Style = Styled("DeskSecondaryText"),
            TextWrapping = TextWrapping.Wrap,
        };

        _statusText = new TextBlock
        {
            Text = keys is null ? "本机还没保存密钥。" : "本机已保存密钥（DPAPI 加密，仅当前 Windows 用户可解开）。",
            Style = Styled("DeskSecondaryText"),
            TextWrapping = TextWrapping.Wrap,
        };

        _testButton = new Button { Content = "测试连接（免费）", Style = Styled("DeskButton"), Height = 32 };
        AutomationProperties.SetName(_testButton, "测试连接");
        _testButton.Click += async (_, _) => await TestConnectionAsync();

        _clearButton = new Button { Content = "清除已存密钥", Style = Styled("DeskButton"), Height = 32 };
        AutomationProperties.SetName(_clearButton, "清除已存密钥");
        _clearButton.Click += (_, _) =>
        {
            _clearPending = true;
            _akBox.Text = "";
            _skBox.Password = "";
            _statusText.Text = "已标记清除密钥：点下方「保存」后才会删除，点「取消」则原密钥保留不动。";
            _statusText.Foreground = Pal.Secondary;
        };

        var buttonsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        buttonsRow.Children.Add(_testButton);
        buttonsRow.Children.Add(_clearButton);

        var body = new StackPanel { Spacing = 12, Width = 400 };
        body.Children.Add(_engineBox);
        body.Children.Add(_hintText);
        body.Children.Add(_akBox);
        body.Children.Add(_skBox);
        body.Children.Add(buttonsRow);
        body.Children.Add(_statusText);

        _dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "手写成绩单识别服务",
            Content = body,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            PrimaryButtonStyle = Styled("DeskPrimaryButton"),
        };
        _dialog.PrimaryButtonClick += OnPrimaryButtonClick;
        _engineBox.SelectionChanged += (_, _) => RefreshVisibility();
        RefreshVisibility();
    }

    public void RefreshVisibility()
    {
        var isLocal = SelectedKind == CloudOcrEngineKind.LocalOffline;
        _akBox.Visibility = isLocal ? Visibility.Collapsed : Visibility.Visible;
        _skBox.Visibility = isLocal ? Visibility.Collapsed : Visibility.Visible;
        _testButton.Visibility = isLocal ? Visibility.Collapsed : Visibility.Visible;
        _clearButton.Visibility = isLocal ? Visibility.Collapsed : Visibility.Visible;
    }

    public CloudOcrEngineKind SelectedKind => ((_engineBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
    {
        "handwriting" => CloudOcrEngineKind.BaiduHandwriting,
        "local" => CloudOcrEngineKind.LocalOffline,
        _ => CloudOcrEngineKind.PaddleVl,
    };

    private bool _clearPending;

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var kind = SelectedKind;
        var clearNow = _clearPending && string.IsNullOrWhiteSpace(_akBox.Text) && string.IsNullOrWhiteSpace(_skBox.Password);
        if (clearNow)
        {
            BaiduOcrSecretStore.Clear();
            if (kind != CloudOcrEngineKind.LocalOffline) kind = CloudOcrEngineKind.LocalOffline;
        }
        if (kind != CloudOcrEngineKind.LocalOffline)
        {
            var ak = _akBox.Text.Trim();
            var sk = _skBox.Password.Trim();
            if (ak.Length == 0 || sk.Length == 0)
            {
                args.Cancel = true;
                _statusText.Text = "云端识别需要填 API Key 和 Secret Key；不想填的话把上面引擎改成「本机离线识别」。";
                _statusText.Foreground = Pal.Danger;
                return;
            }
            SheetRecognitionService.SaveKeys(ak, sk);
        }
        SheetRecognitionService.CurrentEngine = kind;
    }

    private async Task TestConnectionAsync()
    {
        _testButton.IsEnabled = false;
        _statusText.Text = "正在连接百度验证密钥（只验身份，不花识别次数）…";
        _statusText.Foreground = Pal.Secondary;
        try
        {
            await BaiduOcrClient.GetAccessTokenAsync(_akBox.Text.Trim(), _skBox.Password.Trim(), forceRefresh: true);
            _statusText.Text = "连接成功，密钥有效！点「保存」即可使用。";
            _statusText.Foreground = Pal.Positive;
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
            _statusText.Foreground = Pal.Danger;
        }
        finally
        {
            _testButton.IsEnabled = true;
        }
    }

    public static async Task<bool> ShowAsync(XamlRoot root)
    {
        var dlg = new OcrKeysDialog(root);
        return await Dialogs.ShowAsync(dlg._dialog) == ContentDialogResult.Primary;
    }

    private static Style Styled(string key) => (Style)Application.Current.Resources[key];
}
