using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace ClassPoints.App.Controls;

/// <summary>
/// 轻量流式换行面板：WinUI 默认命名空间没有 WrapPanel，这里补一个够用的实现，
/// 专门放一排排按钮（公式运算符、变量胶囊、导入按钮）与参数输入，窗口窄了自动换行。
/// Spacing 表示同一行相邻元素之间的间距；元素自身 Margin 同样生效。
/// </summary>
public sealed class WrapPanel : Panel
{
    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
        nameof(Orientation), typeof(Orientation), typeof(WrapPanel), new PropertyMetadata(Orientation.Horizontal));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(0.0));

    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty);
        set => SetValue(OrientationProperty, value);
    }

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    private (double Main, double Cross) OuterSize(FrameworkElement el)
    {
        var m = el.Margin;
        var w = (double)el.DesiredSize.Width + m.Left + m.Right;
        var h = (double)el.DesiredSize.Height + m.Top + m.Bottom;
        return Orientation == Orientation.Horizontal ? (w, h) : (h, w);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var isHorizontal = Orientation == Orientation.Horizontal;
        var mainLimit = isHorizontal ? availableSize.Width : availableSize.Height;
        var lineMain = 0.0;
        var lineCross = 0.0;
        var totalCross = 0.0;
        var maxMain = 0.0;
        var anyInLine = false;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(availableSize);
            var fe = (FrameworkElement)child;
            var (main, cross) = OuterSize(fe);

            if (anyInLine && lineMain + Spacing + main > mainLimit)
            {
                maxMain = System.Math.Max(maxMain, lineMain);
                totalCross += lineCross + Spacing;
                lineMain = 0;
                lineCross = 0;
                anyInLine = false;
            }

            lineMain += (anyInLine ? Spacing : 0) + main;
            lineCross = System.Math.Max(lineCross, cross);
            anyInLine = true;
        }

        maxMain = System.Math.Max(maxMain, lineMain);
        totalCross += lineCross;
        return isHorizontal ? new Size(maxMain, totalCross) : new Size(totalCross, maxMain);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var isHorizontal = Orientation == Orientation.Horizontal;
        var mainLimit = isHorizontal ? finalSize.Width : finalSize.Height;
        var pos = 0.0;
        var crossPos = 0.0;
        var lineCross = 0.0;
        var anyInLine = false;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var fe = (FrameworkElement)child;
            var (main, cross) = OuterSize(fe);

            if (anyInLine && pos + Spacing + main > mainLimit)
            {
                pos = 0;
                crossPos += lineCross + Spacing;
                lineCross = 0;
                anyInLine = false;
            }

            if (anyInLine) pos += Spacing;
            var m = fe.Margin;
            double dw = child.DesiredSize.Width, dh = child.DesiredSize.Height;
            if (isHorizontal)
                child.Arrange(new Rect(pos + m.Left, crossPos + m.Top, dw, dh));
            else
                child.Arrange(new Rect(crossPos + m.Left, pos + m.Top, dw, dh));

            pos += main;
            lineCross = System.Math.Max(lineCross, cross);
            anyInLine = true;
        }
        return finalSize;
    }
}
