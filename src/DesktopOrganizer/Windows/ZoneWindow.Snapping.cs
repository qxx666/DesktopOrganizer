using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Windows;

/// <summary>
/// ZoneWindow 的分区拖动 / 缩放 / 吸附对齐部分。
/// </summary>
public partial class ZoneWindow
{
    // ---- 拖动分区 ----
    private bool _isDraggingZone;
    private Point _dragCursorOrigin;
    private Point _dragWindowOrigin;

    // ================================================================ 标题栏交互（拖动分区）

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleCollapse();
            e.Handled = true;
            return;
        }

        if (ZoneManager.Instance.LayoutLocked)
        {
            return;
        }

        _isDraggingZone = true;
        _dragCursorOrigin = GetCursorInDip();
        _dragWindowOrigin = new Point(Left, Top);
        HeaderBar.CaptureMouse();
        e.Handled = true;
    }

    private void Header_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingZone)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndZoneDrag();
            return;
        }

        var current = GetCursorInDip();
        var newLeft = _dragWindowOrigin.X + (current.X - _dragCursorOrigin.X);
        var newTop = _dragWindowOrigin.Y + (current.Y - _dragCursorOrigin.Y);

        var (v, h) = ApplySnapping(ref newLeft, ref newTop);

        Left = newLeft;
        Top = newTop;

        if (v.Count > 0 || h.Count > 0)
        {
            AlignmentGuides.Show(v, h);
        }
        else
        {
            AlignmentGuides.Hide();
        }
    }

    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndZoneDrag();

    private void EndZoneDrag()
    {
        if (!_isDraggingZone)
        {
            return;
        }

        _isDraggingZone = false;
        HeaderBar.ReleaseMouseCapture();
        AlignmentGuides.Hide();
        PersistLayout();
    }

    /// <summary>拖动时对齐到其它分区边缘和屏幕边缘，并返回被对齐到的参考线屏幕坐标。</summary>
    private (List<double> Vertical, List<double> Horizontal) ApplySnapping(ref double left, ref double top)
    {
        var vertical = new List<double>();
        var horizontal = new List<double>();

        if (!ZoneManager.Instance.Config.SnapEnabled)
        {
            return (vertical, horizontal);
        }

        var width = Width;
        var height = Height;

        var targetsX = new List<double>
        {
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth,
        };

        var targetsY = new List<double>
        {
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight,
        };

        foreach (var other in ZoneManager.Instance.AllZoneConfigs)
        {
            if (other.Id == _zone.Id || !other.Visible)
            {
                continue;
            }

            targetsX.Add(other.X);
            targetsX.Add(other.X + other.Width);

            targetsY.Add(other.Y);
            targetsY.Add(other.Y + (other.Collapsed ? CollapsedHeight : other.Height));
        }

        // 左 / 右边缘二选一吸附，记录被对齐到的目标坐标（即参考线位置）
        var bestX = double.NaN;
        var bestXDistance = SnapThreshold;
        var bestXTarget = double.NaN;

        foreach (var target in targetsX)
        {
            var d1 = Math.Abs(left - target);
            if (d1 < bestXDistance)
            {
                bestXDistance = d1;
                bestX = target;
                bestXTarget = target;
            }

            var d2 = Math.Abs(left + width - target);
            if (d2 < bestXDistance)
            {
                bestXDistance = d2;
                bestX = target - width;
                bestXTarget = target;
            }
        }

        if (!double.IsNaN(bestX))
        {
            left = bestX;
            if (!double.IsNaN(bestXTarget))
            {
                vertical.Add(bestXTarget);
            }
        }

        var bestY = double.NaN;
        var bestYDistance = SnapThreshold;
        var bestYTarget = double.NaN;

        foreach (var target in targetsY)
        {
            var d1 = Math.Abs(top - target);
            if (d1 < bestYDistance)
            {
                bestYDistance = d1;
                bestY = target;
                bestYTarget = target;
            }

            var d2 = Math.Abs(top + height - target);
            if (d2 < bestYDistance)
            {
                bestYDistance = d2;
                bestY = target - height;
                bestYTarget = target;
            }
        }

        if (!double.IsNaN(bestY))
        {
            top = bestY;
            if (!double.IsNaN(bestYTarget))
            {
                horizontal.Add(bestYTarget);
            }
        }

        return (vertical, horizontal);
    }

    /// <summary>缩放时把正在拖动的边缘吸附到其它分区 / 屏幕边缘，返回被对齐到的参考线屏幕坐标。</summary>
    private (List<double> Vertical, List<double> Horizontal) ApplyResizeSnapping(
        ref double left, ref double top, ref double width, ref double height,
        bool wantLeft, bool wantRight, bool wantTop, bool wantBottom)
    {
        var vertical = new List<double>();
        var horizontal = new List<double>();

        if (!ZoneManager.Instance.Config.SnapEnabled)
        {
            return (vertical, horizontal);
        }

        var targetsX = new List<double>
        {
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth,
        };

        var targetsY = new List<double>
        {
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight,
        };

        foreach (var other in ZoneManager.Instance.AllZoneConfigs)
        {
            if (other.Id == _zone.Id || !other.Visible)
            {
                continue;
            }

            targetsX.Add(other.X);
            targetsX.Add(other.X + other.Width);

            targetsY.Add(other.Y);
            targetsY.Add(other.Y + (other.Collapsed ? CollapsedHeight : other.Height));
        }

        var right = left + width;
        var bottom = top + height;

        if (wantLeft)
        {
            var snapped = SnapEdgeToTargets(left, targetsX, out var line);
            if (line.HasValue)
            {
                vertical.Add(line.Value);
                left = snapped;
                width = right - left;
            }
        }

        if (wantRight)
        {
            var snapped = SnapEdgeToTargets(right, targetsX, out var line);
            if (line.HasValue)
            {
                vertical.Add(line.Value);
                width = Math.Max(MinZoneWidth, snapped - left);
            }
        }

        if (wantTop)
        {
            var snapped = SnapEdgeToTargets(top, targetsY, out var line);
            if (line.HasValue)
            {
                horizontal.Add(line.Value);
                top = snapped;
                height = bottom - top;
            }
        }

        if (wantBottom)
        {
            var snapped = SnapEdgeToTargets(bottom, targetsY, out var line);
            if (line.HasValue)
            {
                horizontal.Add(line.Value);
                height = Math.Max(MinZoneHeight, snapped - top);
            }
        }

        return (vertical, horizontal);
    }

    private double SnapEdgeToTargets(double edge, List<double> targets, out double? line)
    {
        line = null;
        var best = edge;
        var bestDist = SnapThreshold;

        foreach (var target in targets)
        {
            var d = Math.Abs(edge - target);
            if (d < bestDist)
            {
                bestDist = d;
                best = target;
                line = target;
            }
        }

        return best;
    }

    /// <summary>取光标位置并换算成 WPF 的 DIP 坐标。</summary>
    private Point GetCursorInDip()
    {
        NativeMethods.GetCursorPos(out var point);

        double scaleX = 1;
        double scaleY = 1;

        try
        {
            var source = PresentationSource.FromVisual(this);
            var transform = source?.CompositionTarget?.TransformFromDevice;
            if (transform.HasValue)
            {
                scaleX = transform.Value.M11;
                scaleY = transform.Value.M22;
            }
        }
        catch
        {
            // ignore
        }

        return new Point(point.X * scaleX, point.Y * scaleY);
    }

    // ================================================================ 缩放

    private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (ZoneManager.Instance.LayoutLocked || _zone.Collapsed)
        {
            AlignmentGuides.Hide();
            return;
        }

        if (sender is not FrameworkElement thumb)
        {
            AlignmentGuides.Hide();
            return;
        }

        var left = Left;
        var top = Top;
        var width = Width;
        var height = Height;

        var wantLeft = thumb.Name is "ThumbW" or "ThumbNW" or "ThumbSW";
        var wantRight = thumb.Name is "ThumbE" or "ThumbNE" or "ThumbSE";
        var wantTop = thumb.Name is "ThumbN" or "ThumbNW" or "ThumbNE";
        var wantBottom = thumb.Name is "ThumbS" or "ThumbSW" or "ThumbSE";

        if (wantLeft)
        {
            var delta = Math.Min(e.HorizontalChange, width - MinZoneWidth);
            left += delta;
            width -= delta;
        }
        else if (wantRight)
        {
            width = Math.Max(MinZoneWidth, width + e.HorizontalChange);
        }

        if (wantTop)
        {
            var delta = Math.Min(e.VerticalChange, height - MinZoneHeight);
            top += delta;
            height -= delta;
        }
        else if (wantBottom)
        {
            height = Math.Max(MinZoneHeight, height + e.VerticalChange);
        }

        var (v, h) = ApplyResizeSnapping(
            ref left, ref top, ref width, ref height, wantLeft, wantRight, wantTop, wantBottom);

        Left = left;
        Top = top;
        Width = width;
        Height = height;
        _zone.ExpandedHeight = height;

        if (v.Count > 0 || h.Count > 0)
        {
            AlignmentGuides.Show(v, h);
        }
        else
        {
            AlignmentGuides.Hide();
        }
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        AlignmentGuides.Hide();
        PersistLayout();
    }
}
