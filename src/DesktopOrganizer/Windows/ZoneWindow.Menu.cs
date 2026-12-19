using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using DesktopOrganizer.Models;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Windows;

/// <summary>
/// ZoneWindow 的右键菜单（自绘 Popup）与菜单动作部分。
/// </summary>
public partial class ZoneWindow
{
    // ---- 右键菜单 ----
    private FileItemViewModel? _contextItem;

    /// <summary>当前打开的子菜单（排序方式 ▸ 等）。同一时刻只允许一个子菜单展开。</summary>
    private Popup? _openSubmenu;

    // ================================================================ 右键

    private void Header_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowZoneMenu(e.GetPosition(RootPanel));
        e.Handled = true;
    }

    private void Item_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not FileItemViewModel item)
        {
            return;
        }

        _contextItem = item;
        ShowItemMenu(e.GetPosition(RootPanel));
        e.Handled = true;
    }

    private void Content_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowZoneMenu(e.GetPosition(RootPanel));
        e.Handled = true;
    }

    // ================================================================ 自绘下拉菜单

    private readonly record struct MenuEntry(
        string Text,
        Action? Action,
        bool IsSeparator = false,
        bool IsChecked = false,
        bool IsDanger = false,
        IReadOnlyList<MenuEntry>? Children = null)
    {
        public bool HasChildren => Children != null && Children.Count > 0;
    }

    private void CloseSubmenu()
    {
        if (_openSubmenu != null)
        {
            _openSubmenu.IsOpen = false;
            RootGrid.Children.Remove(_openSubmenu);
            _openSubmenu = null;
        }
    }

    /// <summary>打开一个子菜单并定位到父行右侧；打开新子菜单前先关闭旧的那一个。</summary>
    private void OpenSubmenu(Border parentRow, IReadOnlyList<MenuEntry> children)
    {
        CloseSubmenu();

        var sub = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = false,
            Placement = PlacementMode.RelativePoint,
            PopupAnimation = PopupAnimation.Fade,
            PlacementTarget = RootPanel,
        };

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xFA, 0x24, 0x28, 0x32)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3D, 0x45, 0x53)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(4),
            Margin = new Thickness(8),
        };
        border.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.5, Color = Colors.Black };

        var panel = new StackPanel { MinWidth = 150 };
        BuildMenuRows(panel, children, isSubmenuLevel: true);
        border.Child = panel;
        sub.Child = border;

        // 定位到父行的右侧（相对 RootPanel 坐标系）
        var origin = parentRow.TranslatePoint(new Point(parentRow.ActualWidth, 0), RootPanel);
        sub.HorizontalOffset = origin.X;
        sub.VerticalOffset = origin.Y;

        // 鼠标真正离开子菜单才收起，避免从父行划向子菜单途中误关
        border.MouseLeave += (_, _) => CloseSubmenu();

        RootGrid.Children.Add(sub);
        sub.IsOpen = true;
        _openSubmenu = sub;
    }

    /// <summary>把一组菜单项画进 host。isSubmenuLevel=true 时（子菜单内部）普通项不再触发关闭子菜单。</summary>
    private void BuildMenuRows(Panel host, IReadOnlyList<MenuEntry> entries, bool isSubmenuLevel)
    {
        foreach (var entry in entries)
        {
            if (entry.IsSeparator)
            {
                host.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(8, 4, 8, 4),
                    Background = new SolidColorBrush(Color.FromRgb(0x3D, 0x45, 0x53)),
                });
                continue;
            }

            var check = new TextBlock
            {
                Text = "\u2713",
                Width = 15,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(0x4C, 0x8D, 0xFF)),
                Visibility = entry.IsChecked ? Visibility.Visible : Visibility.Hidden,
            };

            var label = new TextBlock
            {
                Text = entry.Text,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(entry.IsDanger
                    ? Color.FromRgb(0xFF, 0x7A, 0x7A)
                    : Color.FromRgb(0xE4, 0xE9, 0xF2)),
            };

            var arrow = new TextBlock
            {
                Text = "\u25B8",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0x9F, 0xB0, 0xC8)),
                Visibility = entry.HasChildren ? Visibility.Visible : Visibility.Collapsed,
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(check);
            row.Children.Add(label);
            row.Children.Add(arrow);

            var host2 = new Border
            {
                Padding = new Thickness(4, 7, 16, 7),
                CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = row,
            };

            if (entry.Action == null && !entry.HasChildren)
            {
                // 纯分隔 / 占位，置灰
                host2.Opacity = 0.45;
                host2.Cursor = Cursors.Arrow;
            }
            else
            {
                host2.MouseEnter += (_, _) =>
                    host2.Background = new SolidColorBrush(Color.FromArgb(0x55, 0x4C, 0x8D, 0xFF));
                host2.MouseLeave += (_, _) => host2.Background = Brushes.Transparent;

                if (entry.HasChildren)
                {
                    // 子菜单父项：悬停或点击都展开；同一层悬停到别的项时由对方的 MouseEnter 先 CloseSubmenu
                    host2.MouseEnter += (_, _) => OpenSubmenu(host2, entry.Children!);
                    host2.MouseLeftButtonUp += (_, args) =>
                    {
                        args.Handled = true;
                        OpenSubmenu(host2, entry.Children!);
                    };
                }
                else
                {
                    // 普通动作项：在根层级悬停到它时要收起已展开的子菜单
                    if (!isSubmenuLevel)
                    {
                        host2.MouseEnter += (_, _) => CloseSubmenu();
                    }

                    var action = entry.Action;
                    host2.MouseLeftButtonUp += (_, args) =>
                    {
                        args.Handled = true;
                        MenuPopup.IsOpen = false;
                        CloseSubmenu();

                        // 延后到下一次消息循环，避免弹窗在关闭动画中被打断
                        if (action != null)
                        {
                            Dispatcher.BeginInvoke(action, DispatcherPriority.Background);
                        }
                    };
                }
            }

            host.Children.Add(host2);
        }
    }

    private void OpenMenu(IReadOnlyList<MenuEntry> entries, Point location)
    {
        MenuHost.Children.Clear();
        CloseSubmenu();
        BuildMenuRows(MenuHost, entries, isSubmenuLevel: false);

        MenuPopup.PlacementTarget = RootPanel;
        MenuPopup.Placement = PlacementMode.RelativePoint;
        MenuPopup.HorizontalOffset = location.X;
        MenuPopup.VerticalOffset = location.Y;
        MenuPopup.IsOpen = true;
    }

    private void ShowZoneMenu(Point location)
    {
        var entries = new List<MenuEntry>
        {
            new("打开分区文件夹", OpenZoneFolder),
            new("在资源管理器中显示", RevealZoneFolder),
            new("刷新", RefreshItems),

            new("", null, IsSeparator: true),

            // 排序方式折叠成子菜单，避免菜单过长
            new("排序方式", null, Children: new List<MenuEntry>
            {
                new("按名称排序", () => SetSortMode(ZoneSortMode.Name), IsChecked: _zone.SortMode == ZoneSortMode.Name),
                new("按修改时间排序", () => SetSortMode(ZoneSortMode.DateModified), IsChecked: _zone.SortMode == ZoneSortMode.DateModified),
                new("按大小排序", () => SetSortMode(ZoneSortMode.Size), IsChecked: _zone.SortMode == ZoneSortMode.Size),
                new("按类型排序", () => SetSortMode(ZoneSortMode.Type), IsChecked: _zone.SortMode == ZoneSortMode.Type),
                new("", null, IsSeparator: true),
                new(_zone.Descending ? "改为升序 ▲" : "改为降序 ▼", ToggleSortDirection),
            }),

            new("分区设置…", EditZoneSettings),
            new("新建分区…", () => ZoneManager.Instance.AddZoneInteractive(this)),

            new("", null, IsSeparator: true),

            new(_zone.Collapsed ? "展开分区" : "折叠分区", ToggleCollapse),

            new("", null, IsSeparator: true),

            new("删除这个分区…", ConfirmDeleteZone, IsDanger: true),
        };

        OpenMenu(entries, location);
    }

    private void ShowItemMenu(Point location)
    {
        var item = _contextItem;
        if (item == null)
        {
            return;
        }

        var isDirectory = item.IsDirectory;

        var entries = new List<MenuEntry>
        {
            new(isDirectory ? "打开文件夹" : "打开", () => ZoneFolderService.ShellOpen(item.FullPath)),
            new("在资源管理器中显示", () => ZoneFolderService.RevealInExplorer(item.FullPath)),
            new("", null, IsSeparator: true),
            new("重命名…", () => RenameItem(item)),
            new("复制完整路径", () => CopyToClipboard(item.FullPath)),
            new("", null, IsSeparator: true),
            new("移动到回收站", () => DeleteItem(item), IsDanger: true),
        };

        OpenMenu(entries, location);
    }

    private static void CopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, copy: true);
        }
        catch
        {
            // 剪贴板被别的程序锁住时会失败，忽略
        }
    }

    // ================================================================ 菜单动作

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => OpenZoneFolder();

    private void OpenZoneFolder()
    {
        if (!Directory.Exists(_zone.FolderPath))
        {
            ZoneFolderService.EnsureFolder(_zone.FolderPath);
            SetupWatcher();
        }

        ZoneFolderService.ShellOpen(_zone.FolderPath);
        RefreshItems();
    }

    private void RevealZoneFolder() => ZoneFolderService.RevealInExplorer(_zone.FolderPath);

    private void ToggleCollapse_Click(object sender, RoutedEventArgs e) => ToggleCollapse();

    private void ToggleCollapse()
    {
        if (_zone.Collapsed)
        {
            _zone.Collapsed = false;
            Height = Math.Max(MinZoneHeight, _zone.ExpandedHeight);
        }
        else
        {
            _zone.ExpandedHeight = Height;
            _zone.Collapsed = true;
            Height = CollapsedHeight;
        }

        UpdateCollapseVisual();
        PersistLayout();
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        // 菜单显示在按钮下方
        var position = BtnMore.TranslatePoint(new Point(0, BtnMore.ActualHeight + 2), RootPanel);
        ShowZoneMenu(position);
    }

    private void SetSortMode(ZoneSortMode mode)
    {
        _zone.SortMode = mode;
        RefreshItems();
        PersistLayout();
    }

    private void ToggleSortDirection()
    {
        _zone.Descending = !_zone.Descending;
        RefreshItems();
        PersistLayout();
    }

    private void EditZoneSettings()
    {
        var dialog = new ZoneEditorWindow(_zone, ZoneManager.Instance.Config.DefaultSortMode) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Result == null)
        {
            return;
        }

        var folderChanged = !ZoneFolderService.IsSameFolder(dialog.Result.FolderPath, _zone.FolderPath);

        _zone.Name = dialog.Result.Name;
        _zone.Accent = dialog.Result.Accent;

        if (folderChanged)
        {
            _zone.FolderPath = dialog.Result.FolderPath;
            ZoneFolderService.EnsureFolder(_zone.FolderPath);
            SetupWatcher();
        }

        ApplyAppearance();
        UpdateCollapseVisual();
        PersistLayout();
    }

    private void RecreateFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ZoneFolderService.EnsureFolder(_zone.FolderPath))
        {
            SetupWatcher();
            RefreshItems();
        }
        else
        {
            ZoneManager.ShowError($"无法创建文件夹：\n{_zone.FolderPath}\n\n请检查路径是否合法、磁盘是否可写。");
        }
    }

    private void RenameItem(FileItemViewModel item)
    {
        var prompt = new TextPromptWindow("重命名", "新名称", item.DisplayName)
        {
            Owner = this,
        };

        if (prompt.ShowDialog() != true)
        {
            return;
        }

        var newName = prompt.Value.Trim();
        if (string.IsNullOrEmpty(newName) || newName == item.DisplayName)
        {
            return;
        }

        try
        {
            var parent = Path.GetDirectoryName(item.FullPath);
            if (string.IsNullOrEmpty(parent))
            {
                return;
            }

            var target = Path.Combine(parent, newName);

            if (item.IsDirectory)
            {
                Directory.Move(item.FullPath, target);
            }
            else
            {
                File.Move(item.FullPath, target);
            }
        }
        catch (Exception ex)
        {
            ZoneManager.ShowError($"重命名失败：\n{ex.Message}");
        }

        RefreshItems();
    }

    private void DeleteItem(FileItemViewModel item)
    {
        var confirmed = ZoneManager.Confirm(
            $"确定把下面的项目移到回收站吗？\n\n{item.DisplayName}\n\n（可以从回收站还原）");

        if (!confirmed)
        {
            return;
        }

        if (!ZoneFolderService.MoveToRecycleBin(item.FullPath))
        {
            ZoneManager.ShowError($"无法移动到回收站：\n{item.FullPath}");
        }

        RefreshItems();
    }

    private void ConfirmDeleteZone()
    {
        var folderExists = Directory.Exists(_zone.FolderPath);
        var hasFiles = false;

        try
        {
            hasFiles = folderExists && Directory.EnumerateFileSystemEntries(_zone.FolderPath).Any();
        }
        catch
        {
            // ignore
        }

        var message = $"确定删除分区「{_zone.Name}」吗？\n\n" +
                      (hasFiles
                          ? "分区里的文件会原样保留在磁盘上，只是不再显示这个分区框。"
                          : "这个分区文件夹是空的。");

        if (!ZoneManager.Confirm(message, "删除分区"))
        {
            return;
        }

        ZoneManager.Instance.RemoveZone(_zone, deleteFolder: true);
    }
}
