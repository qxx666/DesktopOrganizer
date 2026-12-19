using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Interop;
using DesktopOrganizer.Models;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Windows;

/// <summary>
/// 分区主窗口：布局 / 外观 / 文件列表刷新 / 目录监听 / 生命周期。
/// 拖动缩放见 ZoneWindow.Snapping.cs；文件拖入拖出见 ZoneWindow.DragDrop.cs；
/// 右键菜单与菜单动作见 ZoneWindow.Menu.cs。
/// </summary>
public partial class ZoneWindow : Window
{
    private const double CollapsedHeight = 42;
    private const double MinZoneWidth = 190;
    private const double MinZoneHeight = 110;
    private const double SnapThreshold = 10;

    // 名称用的画刷与主题绑定，只有两套。缓存并冻结后不再每次刷新都新建
    // （未冻结的画刷会被 WPF 挂上变更通知，条目多时是一笔不小的常驻开销）。
    private static readonly SolidColorBrush DarkNameBrush = CreateFrozenBrush(0xE6, 0xEB, 0xF3);
    private static readonly SolidColorBrush LightNameBrush = CreateFrozenBrush(0x25, 0x2C, 0x38);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly ZoneConfig _zone;
    private readonly DispatcherTimer _watcherDebounce;

    private FileSystemWatcher? _watcher;
    private bool _isClosing;
    private bool _isBusy;

    /// <summary>
    /// 刷新代际号：每次发起刷新 / 隐藏窗口时递增。后台加载完成后只有
    /// 代际号仍然最新的结果才允许写回界面，防止过期的列表覆盖新状态。
    /// </summary>
    private int _refreshGeneration;

    public ZoneWindow(ZoneConfig zone)
    {
        _zone = zone ?? throw new ArgumentNullException(nameof(zone));

        InitializeComponent();

        // 桌面悬浮面板不应该抢走当前窗口的焦点
        ShowActivated = false;

        _watcherDebounce = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _watcherDebounce.Tick += (_, _) =>
        {
            _watcherDebounce.Stop();
            // 正在后台移动时，目录变化会频繁触发；此时不刷新，等移动完成后的那次统一刷新即可，避免反复重建列表卡顿。
            if (_isBusy)
            {
                return;
            }

            RefreshItems();
        };

        ApplyLayoutFromConfig();
        ApplyAppearance();
        UpdateCollapseVisual();
        SetupWatcher();

        Loaded += (_, _) => RefreshItems();
        Closed += OnClosedInternal;

        // 兜底：任何想把分区窗口最小化的企图（任务栏点击、系统窗口切换等）都立即还原。
        // 分区应始终可见，只有用户主动退出程序才会关闭。注意 HideAll 走的是 Visibility=Hidden，
        // 不会触发 WindowState=Minimized，所以不影响热键/菜单的主动隐藏。
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
        };

        // 窗口句柄就绪后：先关掉 Win11 给窗口绘制的系统边框（否则无边框窗口也会被画一圈 1px 白线），
        // 再应用外观。
        SourceInitialized += (_, _) =>
        {
            RemoveSystemBorder();
            ApplyAppearance();
        };
    }

    /// <summary>关掉 Win11 给窗口绘制的系统边框色与圆角。WindowStyle=None + AllowsTransparency=True
    /// 在 Win11 上仍可能被 DWM 画一圈 1px 边框（浅色主题下表现为白线），这里用 DwmSetWindowAttribute
    /// 显式去除，是分区框「无边框」的真正关键。</summary>
    private void RemoveSystemBorder()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            // 去掉系统边框色（Win11 专用；Win10 无此属性，调用失败被忽略）
            int borderNone = NativeMethods.DWMWA_COLOR_NONE;
            NativeMethods.DwmSetWindowAttribute(
                hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref borderNone, sizeof(int));

            // 不要系统圆角，圆角由我们的玻璃卡片（CornerRadius=20）负责
            int noRound = NativeMethods.DWMWCP_DONOTROUND;
            NativeMethods.DwmSetWindowAttribute(
                hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(int));
        }
        catch
        {
            // DWM 不可用或属性不被支持时忽略，不影响其余功能
        }
    }

    public ZoneConfig Config => _zone;

    // ================================================================ 布局

    private void ApplyLayoutFromConfig()
    {
        Width = Math.Max(MinZoneWidth, _zone.Width);
        Height = _zone.Collapsed ? CollapsedHeight : Math.Max(MinZoneHeight, _zone.Height);

        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        var x = double.IsNaN(_zone.X) ? virtualLeft + 80 : _zone.X;
        var y = double.IsNaN(_zone.Y) ? virtualTop + 80 : _zone.Y;

        // 保证分区不会被拖到完全看不见的地方
        x = Math.Min(Math.Max(x, virtualLeft - Width + 70), virtualRight - 70);
        y = Math.Min(Math.Max(y, virtualTop), virtualBottom - CollapsedHeight);

        Left = x;
        Top = y;

        // 位置被修正过就写回配置
        if (Math.Abs(x - _zone.X) > 0.5 || Math.Abs(y - _zone.Y) > 0.5)
        {
            _zone.X = x;
            _zone.Y = y;
            ZoneManager.Instance.SaveDebounced();
        }
    }

    private void PersistLayout()
    {
        if (_isClosing)
        {
            return;
        }

        _zone.Width = Width;
        if (!_zone.Collapsed)
        {
            _zone.Height = Height;
        }

        _zone.X = Left;
        _zone.Y = Top;

        ZoneManager.Instance.SaveDebounced();
    }

    // ================================================================ 外观

    public void ApplyAppearance()
    {
        var config = ZoneManager.Instance.Config;
        var accent = ParseColor(_zone.Accent, Color.FromRgb(0x4C, 0x8D, 0xFF));
        var dark = config.Appearance == ZoneAppearance.Dark;

        Background = Brushes.Transparent; // layered 透明：圆角外透出桌面，玻璃感来自半透明叠色 + 渐变

        // ---- 玻璃背景：半透明 layered + 对角渐变晕染，营造磨砂玻璃的柔和层次 ----
        // 不用任何边框线、也不加阴影，纯靠圆角 + 半透明叠色区分层次，杜绝"边框"观感。
        RootPanel.Background = BuildPanelBrush(highlight: false);

        // ---- 极淡高光描边（参考图：薄薄一层白边，不再用饱和强调色厚边）----
        RestoreFrameBorder();

        // ---- 标题栏保持透明，名称直接浮在玻璃上（去掉复古的标题色块）----
        HeaderBar.Background = Brushes.Transparent;
        HeaderDivider.Background = new SolidColorBrush(WithAlpha(
            dark ? Colors.White : Colors.Black, 0.08));

        AccentDot.Fill = new SolidColorBrush(accent);

        // ---- 分区名称：字号 + 对齐 ----
        TitleText.Text = _zone.Name;
        TitleText.FontSize = Math.Clamp(_zone.NameFontSize, 11, 40);
        TitleText.HorizontalAlignment = HorizontalAlignment.Stretch;
        TitleText.TextAlignment = _zone.NameAlignment == ZoneNameAlignment.Center
            ? TextAlignment.Center
            : TextAlignment.Left;
        TitleText.Foreground = new SolidColorBrush(
            dark ? Color.FromRgb(0xF2, 0xF5, 0xFA) : Color.FromRgb(0x16, 0x1B, 0x25));

        CountText.Foreground = new SolidColorBrush(
            dark ? Color.FromRgb(0x9F, 0xB0, 0xC8) : Color.FromRgb(0x5A, 0x64, 0x78));

        var iconForeground = new SolidColorBrush(
            dark ? Color.FromRgb(0xD6, 0xDC, 0xE6) : Color.FromRgb(0x44, 0x4D, 0x5E));

        BtnOpenFolder.Foreground = iconForeground;
        BtnCollapse.Foreground = iconForeground;
        BtnMore.Foreground = iconForeground;

        ApplyTopmost();
        RefreshItems();
    }

    /// <summary>分区框采用无边框玻璃卡片风格：常态不画任何边框线、也不加阴影，仅靠圆角+半透明叠色区分层次。</summary>
    private void RestoreFrameBorder()
    {
        // 不再渲染外框线条（线条已按需求去除）。边框厚度恒为 0，画笔透明，
        // 避免拖放/成功反馈残留后恢复时重新出现线条。
        RootPanel.BorderBrush = Brushes.Transparent;
        RootPanel.BorderThickness = new Thickness(0);
    }

    /// <summary>构造分区面板的玻璃渐变底色。highlight=true 时（拖入/收纳成功瞬间）略微提浓并加重强调色晕染，
    /// 用底色变化代替原先的阴影光晕做反馈，避免任何类似边框的边缘观感。</summary>
    private LinearGradientBrush BuildPanelBrush(bool highlight)
    {
        var config = ZoneManager.Instance.Config;
        var accent = ParseColor(_zone.Accent, Color.FromRgb(0x4C, 0x8D, 0xFF));
        var dark = config.Appearance == ZoneAppearance.Dark;
        var baseColor = dark ? Color.FromRgb(0x20, 0x24, 0x2E) : Color.FromRgb(0xF7, 0xF9, 0xFC);
        // 分区级透明度：0（全透明）~ 1（不透明）。关闭玻璃时强制不透明实色。
        var panelAlpha = config.EnableGlass
            ? Math.Clamp(_zone.Opacity, 0.0, 1.0)
            : 1.0;
        if (highlight)
        {
            panelAlpha = Math.Min(1.0, panelAlpha + 0.12);
        }

        var tintWeight = (dark ? 0.30 : 0.34) + (highlight ? 0.10 : 0.0);
        var tint = Blend(baseColor, accent, tintWeight); // 左上角带一点强调色晕染
        return new LinearGradientBrush(
            WithAlpha(tint, panelAlpha),
            WithAlpha(baseColor, panelAlpha),
            new Point(0, 0), new Point(1, 1));
    }

    public void ApplyTopmost()
    {
        try
        {
            Topmost = ZoneManager.Instance.Config.AlwaysOnTop;
        }
        catch
        {
            // ignore
        }
    }

    private static Color WithAlpha(Color color, double alpha)
    {
        var a = (byte)Math.Clamp(alpha * 255, 0, 255);
        return Color.FromArgb(a, color.R, color.G, color.B);
    }

    private static Color ParseColor(string? value, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        try
        {
            if (ColorConverter.ConvertFromString(value) is Color color)
            {
                return color;
            }
        }
        catch
        {
            // ignore
        }

        return fallback;
    }

    /// <summary>把颜色 b 按权重 t 混入 a，返回中间色（用于玻璃渐变的强调色晕染）。</summary>
    private static Color Blend(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }

    private void UpdateCollapseVisual()
    {
        var collapsed = _zone.Collapsed;

        ContentArea.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;

        ThumbN.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ThumbW.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ThumbE.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ThumbNW.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ThumbNE.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ThumbSW.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ThumbSE.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;

        // 折叠状态下只保留底边可以上下拉伸
        ThumbS.Visibility = Visibility.Visible;

        ChevronRotate.Angle = collapsed ? -90 : 0;

        HeaderBar.CornerRadius = collapsed ? new CornerRadius(11) : new CornerRadius(11, 11, 0, 0);

        ToolTipService.SetToolTip(BtnCollapse, collapsed ? "展开分区" : "折叠分区");
    }

    // ================================================================ 文件列表

    /// <summary>
    /// 刷新分区里的文件列表。目录枚举与 Shell 图标提取可能较慢（大目录、冷缓存时尤其明显），
    /// 已放到后台线程执行，不阻塞 UI；结果带代际号校验，加载期间再次刷新 / 窗口隐藏时
    /// 过期结果直接丢弃。调用点众多，签名保持同步语义（发起即返回）。
    /// </summary>
    public void RefreshItems()
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);

        var config = ZoneManager.Instance.Config;
        var dark = config.Appearance == ZoneAppearance.Dark;
        var nameBrush = dark ? DarkNameBrush : LightNameBrush;

        // 参数快照：后台线程使用；加载期间 UI 线程改配置也不会造成读到一半的值
        var folder = _zone.FolderPath;
        var sortMode = _zone.SortMode;
        var descending = _zone.Descending;
        var iconSize = Math.Clamp(config.IconSize, 24, 96);
        var showHidden = config.ShowHiddenFiles;
        var fullItemName = config.FullItemName;
        var nameMaxLines = config.ItemNameMaxLines;
        var widthMode = config.ItemWidthMode;

        // 目录存在性检查很快，同步做：目录丢失直接显示提示，无需进后台
        if (!Directory.Exists(folder))
        {
            ItemsHost.ItemsSource = null;
            EmptyHint.Visibility = Visibility.Collapsed;
            MissingHint.Visibility = Visibility.Visible;
            MissingPathText.Text = folder;
            CountText.Text = string.Empty;
            return;
        }

        MissingHint.Visibility = Visibility.Collapsed;

        Task.Run(() =>
        {
            List<FileItemViewModel> items;
            try
            {
                items = FileItemViewModel.LoadFrom(
                    folder,
                    sortMode,
                    descending,
                    showHidden,
                    iconSize,
                    nameBrush,
                    fullItemName,
                    nameMaxLines,
                    widthMode);
            }
            catch
            {
                items = new List<FileItemViewModel>();
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_isClosing)
                {
                    return;
                }

                // 代际校验：加载期间又发起了新刷新 / 窗口已隐藏，这批结果就是过期的
                if (generation != Volatile.Read(ref _refreshGeneration))
                {
                    return;
                }

                ItemsHost.ItemsSource = items;
                EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                CountText.Text = items.Count > 0 ? items.Count.ToString() : string.Empty;
            }));
        });
    }

    // ================================================================ 文件监听

    private void SetupWatcher()
    {
        TeardownWatcher();

        try
        {
            if (!Directory.Exists(_zone.FolderPath))
            {
                return;
            }

            _watcher = new FileSystemWatcher(_zone.FolderPath)
            {
                NotifyFilter = NotifyFilters.FileName
                               | NotifyFilters.DirectoryName
                               | NotifyFilters.LastWrite
                               | NotifyFilters.Size,
                IncludeSubdirectories = false,
                // 只关心文件名级别的变动，缓冲区用最小值即可（默认 8 KB，
                // 分区多了也是一笔常驻开销）
                InternalBufferSize = 4 * 1024,
                EnableRaisingEvents = true,
            };

            _watcher.Created += OnWatchedFolderChanged;
            _watcher.Deleted += OnWatchedFolderChanged;
            _watcher.Changed += OnWatchedFolderChanged;
            _watcher.Renamed += OnWatchedFolderChanged;
            // 缓冲区溢出 / 目录句柄失效等错误：不处理的话 watcher 会静默停止引发事件
            // 且不会自动恢复，列表从此与磁盘脱节。必须兜底刷新并重建。
            _watcher.Error += OnWatchedError;
        }
        catch
        {
            _watcher = null;
        }
    }

    private void TeardownWatcher()
    {
        if (_watcher == null)
        {
            return;
        }

        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
        catch
        {
            // ignore
        }

        _watcher = null;
    }

    private void OnWatchedFolderChanged(object sender, FileSystemEventArgs e)
    {
        // FileSystemWatcher 回调在后台线程，切回 UI 线程并做防抖
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _watcherDebounce.Stop();
            _watcherDebounce.Start();
        }));
    }

    private void OnWatchedError(object sender, ErrorEventArgs e)
    {
        // 4KB 缓冲在批量解压 / 大量文件瞬间变更时会溢出；溢出后事件静默停止。
        // 切回 UI 线程：先按当前磁盘状态强制刷新一次，再重建 watcher 恢复后续监听。
        // 目录已不存在时 RefreshItems 会显示丢失提示，SetupWatcher 也会安全退出。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isClosing)
            {
                return;
            }

            RefreshItems();
            SetupWatcher();
        }));
    }

    // ================================================================ 生命周期

    /// <summary>由 ZoneManager 在关闭前调用，避免关闭过程中触发保存。</summary>
    public void PrepareForClose()
    {
        _isClosing = true;
        TeardownWatcher();
        _watcherDebounce.Stop();
    }

    public void HideZone()
    {
        Hide();

        // 让所有在途的后台刷新失效，避免窗口隐藏后还有结果写回列表
        Interlocked.Increment(ref _refreshGeneration);

        // 隐藏后释放列表。界面上看不见，没必要继续挂载几百个条目和它们的图标引用；
        // 下次 ShowZone 会重新加载（图标有缓存，重建很快，用户无感）。
        ItemsHost.ItemsSource = null;
        ShellIconService.ReleaseMemory();
    }

    public void ShowZone()
    {
        if (!IsVisible)
        {
            Show();
        }
        else
        {
            Activate();
        }

        RefreshItems();
    }

    private void OnClosedInternal(object? sender, EventArgs e)
    {
        _isClosing = true;
        TeardownWatcher();
        _watcherDebounce.Stop();
    }
}
