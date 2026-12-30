using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PredatorGuard.Shared;

namespace PredatorGuard.UI;

/// <summary>
/// Редактор кривой «температура → скорость вентилятора». Точки перетаскиваются мышью,
/// клик по пустому месту добавляет точку, правый клик по точке удаляет её (минимум 2 точки).
/// </summary>
public sealed class CurveEditor : Canvas
{
    private const int MinTemp = 30, MaxTemp = 100, MinPct = 25, MaxPct = 100;
    private const double Pad = 16;
    private const double HitRadius = 14;

    private int _drag = -1;

    public List<CurvePoint> Points { get; private set; } = new();
    public Color LineColor { get; set; } = Color.FromRgb(0xD9, 0x77, 0x57);
    public event Action? Changed;

    public CurveEditor()
    {
        Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x1E, 0x1D));
        ClipToBounds = true;
        MinHeight = 170;
        SizeChanged += (_, _) => Redraw();
    }

    public void SetPoints(IEnumerable<CurvePoint> points)
    {
        Points = points.Select(p => new CurvePoint(p.Temp, p.Percent)).OrderBy(p => p.Temp).ToList();
        Redraw();
    }

    private double PlotWidth => Math.Max(1, ActualWidth - 2 * Pad);
    private double PlotHeight => Math.Max(1, ActualHeight - 2 * Pad);

    private double XOf(int temp) => Pad + (temp - MinTemp) / (double)(MaxTemp - MinTemp) * PlotWidth;
    private double YOf(int percent) => Pad + PlotHeight - (percent - MinPct) / (double)(MaxPct - MinPct) * PlotHeight;

    private (int Temp, int Percent) FromPixel(Point p)
    {
        int temp = (int)Math.Round(MinTemp + (p.X - Pad) / PlotWidth * (MaxTemp - MinTemp));
        int pct = (int)Math.Round(MinPct + (Pad + PlotHeight - p.Y) / PlotHeight * (MaxPct - MinPct));
        return (Math.Clamp(temp, MinTemp, MaxTemp), Math.Clamp(pct, MinPct, MaxPct));
    }

    private void Redraw()
    {
        Children.Clear();
        if (ActualWidth < 40 || ActualHeight < 40)
            return;

        var gridBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x37));
        var labelBrush = new SolidColorBrush(Color.FromRgb(0xA6, 0xA3, 0x9A));

        foreach (int t in new[] { 40, 50, 60, 70, 80, 90, 100 })
        {
            double x = XOf(t);
            Children.Add(new Line { X1 = x, X2 = x, Y1 = Pad, Y2 = ActualHeight - Pad, Stroke = gridBrush, StrokeThickness = 1, IsHitTestVisible = false });
            AddLabel($"{t}°", x - 9, ActualHeight - Pad + 1, labelBrush);
        }
        foreach (int p in new[] { 25, 50, 75, 100 })
        {
            double y = YOf(p);
            Children.Add(new Line { X1 = Pad, X2 = ActualWidth - Pad, Y1 = y, Y2 = y, Stroke = gridBrush, StrokeThickness = 1, IsHitTestVisible = false });
            AddLabel($"{p}%", 0, y - 7, labelBrush);
        }

        var lineBrush = new SolidColorBrush(LineColor);
        var polyline = new Polyline { Stroke = lineBrush, StrokeThickness = 2.2, IsHitTestVisible = false };
        foreach (var p in Points)
            polyline.Points.Add(new Point(XOf(p.Temp), YOf(p.Percent)));
        Children.Add(polyline);

        foreach (var p in Points)
        {
            var dot = new Ellipse
            {
                Width = 13,
                Height = 13,
                Fill = lineBrush,
                Stroke = Brushes.White,
                StrokeThickness = 1.5,
                IsHitTestVisible = false,
            };
            SetLeft(dot, XOf(p.Temp) - 6.5);
            SetTop(dot, YOf(p.Percent) - 6.5);
            Children.Add(dot);
        }
    }

    private void AddLabel(string text, double left, double top, Brush brush)
    {
        var label = new TextBlock { Text = text, FontSize = 9.5, Foreground = brush, IsHitTestVisible = false };
        SetLeft(label, left);
        SetTop(label, top);
        Children.Add(label);
    }

    private int NearestIndex(Point pos)
    {
        int best = -1;
        double bestDistance = HitRadius;
        for (int i = 0; i < Points.Count; i++)
        {
            double dx = XOf(Points[i].Temp) - pos.X;
            double dy = YOf(Points[i].Percent) - pos.Y;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d <= bestDistance)
            {
                best = i;
                bestDistance = d;
            }
        }
        return best;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var pos = e.GetPosition(this);
        int index = NearestIndex(pos);

        if (index < 0)
        {
            var (temp, pct) = FromPixel(pos);
            if (Points.Any(p => p.Temp == temp))
                return;

            Points.Add(new CurvePoint(temp, pct));
            Points = Points.OrderBy(p => p.Temp).ToList();
            index = Points.FindIndex(p => p.Temp == temp);
            Changed?.Invoke();
        }

        _drag = index;
        CaptureMouse();
        Redraw();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag < 0 || _drag >= Points.Count || e.LeftButton != MouseButtonState.Pressed)
            return;

        var (temp, pct) = FromPixel(e.GetPosition(this));
        int lo = _drag > 0 ? Points[_drag - 1].Temp + 1 : MinTemp;
        int hi = _drag < Points.Count - 1 ? Points[_drag + 1].Temp - 1 : MaxTemp;

        Points[_drag].Temp = Math.Clamp(temp, lo, Math.Max(lo, hi));
        Points[_drag].Percent = Math.Clamp(pct, MinPct, MaxPct);
        Redraw();
        Changed?.Invoke();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag >= 0)
        {
            _drag = -1;
            ReleaseMouseCapture();
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        int index = NearestIndex(e.GetPosition(this));
        if (index >= 0 && Points.Count > 2)
        {
            Points.RemoveAt(index);
            Redraw();
            Changed?.Invoke();
        }
    }
}
