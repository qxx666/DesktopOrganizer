using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DesktopOrganizer.Models;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Windows;

/// <summary>
/// ZoneWindow 的文件拖入 / 拖出部分。
/// </summary>
public partial class ZoneWindow
{
    // ---- 拖动条目 ----
    private FileItemViewModel? _pendingDragItem;
    private Point _itemDragOrigin;

    // ================================================================ 拖放：接收文件

    private void Window_DragEnter(object sender, DragEventArgs e) => UpdateDragFeedback(e);

    private void Window_DragOver(object sender, DragEventArgs e) => UpdateDragFeedback(e);

    private void UpdateDragFeedback(DragEventArgs e)
    {
        // 拖入目录时 Explorer 用「延迟渲染」，DragOver 阶段 GetDataPresent(FileDrop) 对目录
        // 常返回 false，导致目录被当成不可放置而拒绝（文件是即时渲染的，所以文件能拖进来）。
        // 改用 GetFormats 检查格式是否已通告——延迟渲染也会通告格式名，真正取数据放到 Drop 里做，
        // 这样文件与目录都能拖进来。
        var hasFileDrop = false;
        try
        {
            hasFileDrop = e.Data.GetFormats().Any(f =>
                string.Equals(f, DataFormats.FileDrop, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // 某些拖拽源取格式会抛 COM 异常，忽略即可，按不可放置处理
        }

        if (!hasFileDrop)
        {
            e.Effects = DragDropEffects.None;
            SetDropHighlight(false);
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Move;
        SetDropHighlight(true);
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        SetDropHighlight(false);
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        SetDropHighlight(false);
        e.Handled = true;

        // 正在移动时遮罩会拦截输入，这里再兜底挡一次重复拖入
        if (BusyOverlay.IsVisible)
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
        {
            return;
        }

        // 从自己这里拖出去又拖回自己，什么都不做
        if (ReferenceEquals(DragDropContext.SourceZone, this))
        {
            return;
        }

        if (!Directory.Exists(_zone.FolderPath))
        {
            ZoneManager.ShowError(
                $"分区「{_zone.Name}」的文件夹不存在：\n{_zone.FolderPath}\n\n请先在分区菜单里重新创建文件夹。");
            return;
        }

        // 文件夹（尤其跨卷）移动耗时较长，放到后台线程执行，避免 UI 线程被阻塞导致界面假死；
        // 期间显示进度遮罩，让用户知道正在处理。移动完成后再回到 UI 线程刷新与提示。
        var count = paths.Length;
        ShowBusy(count > 1 ? $"正在移动 {count} 个项目…" : "正在移动…");

        // 逐项进度：Progress<T> 在 UI 线程创建会捕获同步上下文，
        // MoveInto 在后台线程 Report 时自动封送回 UI 线程，无需手工 Dispatcher
        var progress = new Progress<ZoneFolderService.MoveProgress>(p =>
        {
            try
            {
                var tail = string.IsNullOrEmpty(p.LastItem) ? string.Empty : $"：{p.LastItem}";
                BusyText.Text = $"正在移动 {p.Processed}/{p.Total}{tail}";

                // 进度条从不确定模式切到确定模式，随逐项上报推进
                BusyProgress.IsIndeterminate = p.Total <= 0;
                BusyProgress.Maximum = Math.Max(p.Total, 1);
                BusyProgress.Value = Math.Min(p.Processed, p.Total);
            }
            catch
            {
                // 遮罩文本/进度更新失败不影响移动本身
            }
        });

        Task.Run(() =>
        {
            var result = ZoneFolderService.MoveInto(paths, _zone.FolderPath, progress);

            // 收尾必须回到 UI 线程
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosing)
                {
                    return;
                }

                HideBusy();
                RefreshItems();

                if (result.HasError)
                {
                    var message = $"有 {result.Failed} 个项目没能移动进来。\n\n{result.FirstError}";
                    if (result.Moved == 0)
                    {
                        message += "\n\n如果文件正被其它程序占用，请关闭后重试。";
                    }

                    ZoneManager.ShowError(message);
                }
                else if (result.Moved > 0)
                {
                    FlashSuccess();
                }
            }), DispatcherPriority.Background);
        });
    }

    private void ShowBusy(string text)
    {
        try
        {
            _isBusy = true;
            BusyText.Text = text;
            BusyProgress.IsIndeterminate = true;
            BusyOverlay.Visibility = Visibility.Visible;
        }
        catch
        {
            // 遮罩显示失败也不影响移动本身
        }
    }

    private void HideBusy()
    {
        try
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // ignore
        }
        finally
        {
            _isBusy = false;
        }
    }

    private void SetDropHighlight(bool active)
    {
        // 无边框风格：拖入时用「玻璃底色略微加深 + 强调色晕染加重」代替边框线/阴影做高亮反馈
        RootPanel.Background = BuildPanelBrush(highlight: active);
    }

    /// <summary>成功收纳文件后，用一次玻璃底色的轻微提亮脉冲代替边框线/光晕，表示完成。</summary>
    private void FlashSuccess()
    {
        try
        {
            RootPanel.Background = BuildPanelBrush(highlight: true);
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                RootPanel.Background = BuildPanelBrush(highlight: false);
            }));
        }
        catch
        {
            // ignore
        }
    }

    // ================================================================ 拖放：拖出文件

    private void Item_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not FileItemViewModel item)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            _pendingDragItem = null;
            if (!ZoneFolderService.ShellOpen(item.FullPath))
            {
                ZoneManager.ShowError($"无法打开：\n{item.FullPath}");
            }

            e.Handled = true;
            return;
        }

        _pendingDragItem = item;
        _itemDragOrigin = e.GetPosition(this);
    }

    private void Item_MouseMove(object sender, MouseEventArgs e)
    {
        if (_pendingDragItem == null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var current = e.GetPosition(this);
        if (Math.Abs(current.X - _itemDragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _itemDragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var item = _pendingDragItem;
        _pendingDragItem = null;

        if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath))
        {
            return;
        }

        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, new[] { item.FullPath });

        // 来自第三方程序的 HDROP，资源管理器默认按「复制」处理（保留源文件），
        // 表现就是「拖出一份副本、分区里原文件还在」。加上 PreferredDropEffect=Move，
        // 让资源管理器默认执行移动——拖出即从分区移除。用户按住 Ctrl 仍可复制。
        // 注意：格式名必须是 Win32 的 CFSTR_PREFERREDDROPEFFECT = "Preferred DropEffect"
        // （中间的空格不能省），写成 "PreferredDropEffect" 资源管理器识别不到，会退回复制。
        try
        {
            data.SetData(
                "Preferred DropEffect",
                new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Move)));
        }
        catch
        {
            // 写这个格式失败也不影响拖拽本身，只是默认变回复制
        }

        DragDropContext.SourceZone = this;

        try
        {
            DragDrop.DoDragDrop(this, data, DragDropEffects.Move | DragDropEffects.Copy);
        }
        catch
        {
            // ignore
        }
        finally
        {
            DragDropContext.Reset();
        }

        // 文件被拖到别处（桌面 / 其它分区 / 资源管理器）之后刷新自己。
        // 移动还是复制由落点决定：资源管理器会真正搬运文件（移动时源文件被移除），
        // 另一个分区则走 MoveInto 把文件从本分区搬走。这里只负责刷新现实状态。
        RefreshItems();
    }

    private void Item_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _pendingDragItem = null;
}
