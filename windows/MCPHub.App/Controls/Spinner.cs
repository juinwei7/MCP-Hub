using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MCPHub.App.Controls;

/// <summary>
/// 小轉圈:一圈淡淡的軌道,上面轉著一小段弧(Windows 11 的進度環那種樣子)。
///
/// WPF 沒有內建的不確定進度環,ProgressBar 的不確定狀態是一條跑來跑去的橫條 ——
/// 擺在一列的右邊太搶眼。顏色跟灰字同一級:進行中是暫時的狀態,不該比列的標題醒目。
///
/// 角度跟著系統時鐘走,不是從 0 開始:清單每次重新整理都整個重建,從 0 開始的話
/// 每來一個事件,所有轉圈都會跳回原點。
/// </summary>
public sealed class Spinner : Grid
{
    private const double PeriodMs = 900;
    private readonly RotateTransform _rotate = new();

    public Spinner(double size = 12)
    {
        Width = size;
        Height = size;
        VerticalAlignment = VerticalAlignment.Center;
        // 不用另外藏起來給螢幕報讀:Grid 和 Ellipse 在 WPF 都沒有 automation peer,
        // 唸到的是旁邊的字(「連線中…」「檢查中…」)

        var thickness = Math.Max(1.5, size / 8);
        Children.Add(new Ellipse
        {
            StrokeThickness = thickness,
        }.Also(e => e.SetResourceReference(Shape.StrokeProperty, "Line")));

        // StrokeDashArray 的單位是線寬:圓周約 π(size - thickness),取四分之一當弧長
        var circumference = Math.PI * (size - thickness) / thickness;
        var arc = new Ellipse
        {
            StrokeThickness = thickness,
            StrokeDashArray = new DoubleCollection { circumference / 4, circumference },
            StrokeDashCap = PenLineCap.Round,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _rotate,
        };
        arc.SetResourceReference(Shape.StrokeProperty, "Ink3");
        Children.Add(arc);

        Loaded += (_, _) => Start();
        Unloaded += (_, _) => _rotate.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    private void Start()
    {
        // 系統設定關掉了動畫效果(Windows 的「動畫效果」/ 減少動態)就停在一個角度
        if (!SystemParameters.ClientAreaAnimation)
        {
            _rotate.Angle = 45;
            return;
        }
        var phase = Environment.TickCount64 % (long)PeriodMs / PeriodMs * 360;
        _rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation
        {
            From = phase,
            To = phase + 360,
            Duration = TimeSpan.FromMilliseconds(PeriodMs),
            RepeatBehavior = RepeatBehavior.Forever,
        });
    }
}

internal static class ObjectExtensions
{
    /// <summary>物件初始化完再做一件事(設 resource reference 這種沒辦法寫在初始化器裡的)。</summary>
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
