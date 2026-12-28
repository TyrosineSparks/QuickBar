using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QuickBar.Models;
using QuickBar.Native;
using QuickBar.Services;

// Resolve WPF vs WinForms ambiguities cleanly.
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfImage = System.Windows.Controls.Image;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace QuickBar.UI;

public partial class ThumbnailPopupWindow : Window
{
    private const double CardWidthDip = 276.0;
    private const double ThumbWidthDip = 260.0;
    private const double ThumbHeightDip = 154.0;
    private const double CardPaddingDip = 8.0;

    private static readonly WpfBrush AccentBrush = CreateFrozenBrush(255, 96, 205, 255);
    private static readonly WpfBrush SelectedCardBg = CreateFrozenBrush(255, 42, 50, 66);
    private static readonly WpfBrush NormalCardBg = CreateFrozenBrush(255, 36, 39, 49);
    private static readonly WpfBrush NormalCardBorder = CreateFrozenBrush(255, 52, 57, 72);
    private static readonly WpfBrush ThumbSlotBg = CreateFrozenBrush(255, 22, 24, 30);
    private static readonly WpfBrush TextPrimary = CreateFrozenBrush(255, 240, 243, 248);
    private static readonly WpfBrush TextSecondary = CreateFrozenBrush(255, 162, 170, 186);
    private static readonly WpfBrush BadgeBg = CreateFrozenBrush(255, 54, 62, 80);
    private static readonly WpfBrush FallbackHighlightBg = CreateFrozenBrush(90, 56, 189, 248);

    private sealed record PendingThumbSlot(
        IntPtr SrcHwnd,
        Border SlotBorder,
        WindowEntry Entry,
        int SubIndex,
        bool IsMultiWindow,
        bool IsSelected);

    private readonly List<IntPtr> _activeThumbnails = new();
    private readonly List<PendingThumbSlot> _pendingThumbSlots = new();
    private readonly ThumbnailCaptionOverlayWindow _captionOverlay = new();

    private IntPtr _hwnd;
    private int _renderGeneration;
    private int _lastPopupWidthPx;
    private int _lastPopupHeightPx;

    public ThumbnailPopupWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) =>
        {
            ClearThumbnails();
            _captionOverlay.Close();
        };
    }

    internal static int ComputeMaxVisibleCards(double availableWorkDip, bool isVertical)
    {
        return isVertical
            ? Math.Clamp((int)((availableWorkDip - 120.0) / 178.0), 2, 5)
            : Math.Clamp((int)((availableWorkDip - 80.0) / 286.0), 2, 5);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_NOACTIVATE
                 | NativeMethods.WS_EX_TOOLWINDOW
                 | NativeMethods.WS_EX_TOPMOST
                 | NativeMethods.WS_EX_TRANSPARENT;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        int darkMode = 1;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

        int cornerPref = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

        // BGR COLORREF for subtle dark Fluent border (#3E4852)
        int borderColor = 0x0052483E;
        NativeMethods.DwmSetWindowAttribute(_hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

        // Guarantee physical click-through even though AllowsTransparency is False for DWM thumbnails.
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_NCHITTEST)
        {
            handled = true;
            return NativeMethods.HTTRANSPARENT;
        }

        return IntPtr.Zero;
    }

    public void ShowForSelection(
        IReadOnlyList<TaskbarItem> items,
        int itemIndex,
        int subIndex,
        NavigationMode navMode,
        IntPtr fallbackMonitorHandle,
        bool showFallbackDock)
    {
        if (items.Count == 0 || itemIndex < 0 || itemIndex >= items.Count)
        {
            HidePopup();
            return;
        }

        int generation = ++_renderGeneration;
        ClearThumbnails();
        _pendingThumbSlots.Clear();

        TaskbarItem item = items[itemIndex];
        int clampedSub = item.Windows.Count > 0 ? Math.Clamp(subIndex, 0, item.Windows.Count - 1) : 0;

        IntPtr targetMonitor = ResolveTargetMonitor(item, fallbackMonitorHandle);
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        bool hasMonitor = targetMonitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(targetMonitor, ref mi);
        double scale = NativeMethods.GetMonitorDpiScale(targetMonitor);

        double workWidthDip = hasMonitor ? mi.rcWork.Width / scale : 1280.0;
        double workHeightDip = hasMonitor ? mi.rcWork.Height / scale : 720.0;
        int maxVertical = ComputeMaxVisibleCards(workHeightDip, isVertical: true);
        int maxHorizontal = ComputeMaxVisibleCards(workWidthDip, isVertical: false);

        BuildHeader(item, navMode);
        BuildCards(item, clampedSub, navMode, maxVertical, maxHorizontal);
        BuildFallbackDock(items, itemIndex, showFallbackDock);

        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = new WindowInteropHelper(this).EnsureHandle();
        }

        // Force a fresh bottom-up measure across every panel in the visual tree so
        // intermediate panels (like RootStack) can never return a stale 1-card DesiredSize.
        RootBorder.ClearValue(WidthProperty);
        RootBorder.ClearValue(HeightProperty);
        var infinite = new WpfSize(double.PositiveInfinity, double.PositiveInfinity);
        HeaderStack.InvalidateMeasure();
        HeaderStack.Measure(infinite);
        CardsHost.InvalidateMeasure();
        CardsHost.Measure(infinite);
        FallbackDockBorder.InvalidateMeasure();
        FallbackDockBorder.Measure(infinite);
        RootStack.InvalidateMeasure();
        RootStack.Measure(infinite);
        RootBorder.InvalidateMeasure();
        RootBorder.Measure(infinite);
        double desiredWidthDip = Math.Ceiling(RootBorder.DesiredSize.Width);
        double desiredHeightDip = Math.Ceiling(RootBorder.DesiredSize.Height);

        int widthPx = Math.Max(1, (int)Math.Ceiling(desiredWidthDip * scale));
        int heightPx = Math.Max(1, (int)Math.Ceiling(desiredHeightDip * scale));
        int marginPx = (int)Math.Round(12 * scale);
        int gapPx = (int)Math.Round(10 * scale);

        int xPx = 0;
        int yPx = 0;

        if (hasMonitor)
        {
            int workLeft = mi.rcWork.Left;
            int workTop = mi.rcWork.Top;
            int workRight = mi.rcWork.Right;
            int workBottom = mi.rcWork.Bottom;

            if (!showFallbackDock && !item.TaskbarRectPx.IsEmpty)
            {
                xPx = item.TaskbarRectPx.CenterX - (widthPx / 2);
                int monitorMidY = mi.rcMonitor.Top + (mi.rcMonitor.Height / 2);
                bool taskbarOnBottom = item.TaskbarRectPx.CenterY >= monitorMidY;

                yPx = taskbarOnBottom
                    ? item.TaskbarRectPx.Top - heightPx - gapPx
                    : item.TaskbarRectPx.Bottom + gapPx;
            }
            else
            {
                xPx = workLeft + ((mi.rcWork.Width - widthPx) / 2);
                yPx = workBottom - heightPx - (int)Math.Round(16 * scale);
            }

            xPx = Math.Clamp(xPx, workLeft + marginPx, Math.Max(workLeft + marginPx, workRight - widthPx - marginPx));
            yPx = Math.Clamp(yPx, workTop + marginPx, Math.Max(workTop + marginPx, workBottom - heightPx - marginPx));
        }

        bool sizeChanged = widthPx != _lastPopupWidthPx || heightPx != _lastPopupHeightPx;
        _lastPopupWidthPx = widthPx;
        _lastPopupHeightPx = heightPx;

        double safeScale = scale > 0 ? scale : 1.0;
        Left = xPx / safeScale;
        Top = yPx / safeScale;
        Width = desiredWidthDip;
        Height = desiredHeightDip;

        if (!IsVisible)
        {
            Show();
        }

        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            xPx,
            yPx,
            widthPx,
            heightPx,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_FRAMECHANGED);

        InvalidateMeasure();
        UpdateLayout();

        string itemName = string.IsNullOrWhiteSpace(item.DisplayName)
            ? (item.Windows.Count > 0 ? item.Windows[0].ProcessName : "app")
            : item.DisplayName;
        int winCount = item.Windows.Count;
        int targetX = xPx;
        int targetY = yPx;
        int targetW = widthPx;
        int targetH = heightPx;

        Dispatcher.InvokeAsync(() =>
        {
            if (generation != _renderGeneration || !IsVisible)
            {
                return;
            }

            RegisterPendingThumbnailsAndCaptions(targetX, targetY, targetW, targetH, safeScale, itemName, winCount, clampedSub, "loaded");
        }, DispatcherPriority.Loaded);

        if (sizeChanged)
        {
            // Re-apply DWM thumbnail rects & layered caption bounds once the compositor settles after a resize.
            Dispatcher.InvokeAsync(() =>
            {
                if (generation != _renderGeneration || !IsVisible)
                {
                    return;
                }

                RegisterPendingThumbnailsAndCaptions(targetX, targetY, targetW, targetH, safeScale, itemName, winCount, clampedSub, "idle-refresh");
            }, DispatcherPriority.ContextIdle);
        }
    }

    public void HidePopup()
    {
        _renderGeneration++;
        _lastPopupWidthPx = 0;
        _lastPopupHeightPx = 0;
        _pendingThumbSlots.Clear();
        ClearThumbnails();
        _captionOverlay.HideOverlay();
        HeaderStack.Children.Clear();
        CardsHost.Children.Clear();
        FallbackDockPanel.Children.Clear();
        Width = 1;
        Height = 1;
        if (IsVisible)
        {
            Hide();
        }
    }

    private void BuildHeader(TaskbarItem item, NavigationMode navMode)
    {
        HeaderStack.Children.Clear();

        var topRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (item.Icon is not null)
        {
            topRow.Children.Add(new WpfImage
            {
                Source = item.Icon,
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        string titleText = string.IsNullOrWhiteSpace(item.DisplayName)
            ? (item.Windows.Count > 0 ? item.Windows[0].ProcessName : "应用")
            : item.DisplayName;

        topRow.Children.Add(new TextBlock
        {
            Text = titleText,
            Foreground = TextPrimary,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            MaxWidth = 175,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (item.IsPinnedOnly)
        {
            topRow.Children.Add(CreatePill("固定图标", BadgeBg, TextSecondary));
        }
        else if (item.Windows.Count > 1)
        {
            topRow.Children.Add(CreatePill($"{item.Windows.Count} 个窗口", BadgeBg, AccentBrush));
        }

        HeaderStack.Children.Add(topRow);

        if (!item.IsPinnedOnly && item.Windows.Count > 1)
        {
            string hint = navMode == NavigationMode.TwoDimensional
                ? "↑↓ / 滚轮选子窗口 · 右键取消"
                : "←→ 浏览子窗口 · 右键取消";
            HeaderStack.Children.Add(new TextBlock
            {
                Text = hint,
                Foreground = TextSecondary,
                FontSize = 11,
                Margin = new Thickness(25, 2, 0, 0)
            });
        }
    }

    private void BuildCards(
        TaskbarItem item,
        int selectedSubIndex,
        NavigationMode navMode,
        int maxVerticalCards,
        int maxHorizontalCards)
    {
        CardsHost.Children.Clear();

        if (item.IsPinnedOnly || item.Windows.Count == 0)
        {
            CardsHost.Orientation = WpfOrientation.Horizontal;
            var card = new Border
            {
                Width = CardWidthDip,
                Height = 90,
                CornerRadius = new CornerRadius(8),
                Background = SelectedCardBg,
                BorderBrush = AccentBrush,
                BorderThickness = new Thickness(1.5),
                Padding = new Thickness(12)
            };

            var stack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = WpfHorizontalAlignment.Center
            };
            stack.Children.Add(new TextBlock
            {
                Text = item.DisplayName,
                Foreground = TextPrimary,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 240
            });
            stack.Children.Add(new TextBlock
            {
                Text = "松开鼠标启动应用",
                Foreground = AccentBrush,
                FontSize = 11.5,
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = WpfHorizontalAlignment.Center
            });
            card.Child = stack;
            CardsHost.Children.Add(card);
            return;
        }

        if (item.Windows.Count == 1)
        {
            CardsHost.Orientation = WpfOrientation.Horizontal;
            CardsHost.Children.Add(CreateFullSizeCard(item.Windows[0], subIdx: 0, isMultiWindow: false, isSelected: true));
            return;
        }

        if (navMode == NavigationMode.TwoDimensional)
        {
            // Render bottom-to-top so SubIndex 0 sits closest to the taskbar icon,
            // and moving mouse UP visually moves selection UP.
            CardsHost.Orientation = WpfOrientation.Vertical;
            (int start, int count) = GetVisibleWindowSlice(item.Windows.Count, selectedSubIndex, maxVerticalCards);

            if (start + count < item.Windows.Count)
            {
                CardsHost.Children.Add(CreateOverflowIndicator($"▲ 还有 {item.Windows.Count - (start + count)} 个窗口"));
            }

            for (int i = start + count - 1; i >= start; i--)
            {
                bool isSelected = i == selectedSubIndex;
                Border card = CreateFullSizeCard(item.Windows[i], i, isMultiWindow: true, isSelected);
                card.Margin = new Thickness(0, 0, 0, i == start ? 0 : 8);
                CardsHost.Children.Add(card);
            }

            if (start > 0)
            {
                CardsHost.Children.Add(CreateOverflowIndicator($"▼ 还有 {start} 个窗口"));
            }
        }
        else
        {
            CardsHost.Orientation = WpfOrientation.Horizontal;
            (int start, int count) = GetVisibleWindowSlice(item.Windows.Count, selectedSubIndex, maxHorizontalCards);

            if (start > 0)
            {
                CardsHost.Children.Add(CreateHorizontalOverflowMarker($"◀ {start}"));
            }

            for (int i = start; i < start + count; i++)
            {
                bool isSelected = i == selectedSubIndex;
                Border card = CreateFullSizeCard(item.Windows[i], i, isMultiWindow: true, isSelected);
                card.Margin = new Thickness(0, 0, i == start + count - 1 ? 0 : 8, 0);
                CardsHost.Children.Add(card);
            }

            if (start + count < item.Windows.Count)
            {
                CardsHost.Children.Add(CreateHorizontalOverflowMarker($"{item.Windows.Count - (start + count)} ▶"));
            }
        }
    }

    private Border CreateFullSizeCard(WindowEntry win, int subIdx, bool isMultiWindow, bool isSelected)
    {
        var card = new Border
        {
            Width = CardWidthDip,
            CornerRadius = new CornerRadius(8),
            Background = isSelected ? SelectedCardBg : NormalCardBg,
            BorderBrush = isSelected ? AccentBrush : NormalCardBorder,
            BorderThickness = new Thickness(isSelected ? 1.8 : 1.0),
            Padding = new Thickness(CardPaddingDip)
        };

        card.Child = CreateThumbnailSlot(win, subIdx, isMultiWindow, isSelected);
        return card;
    }

    private Border CreateThumbnailSlot(WindowEntry win, int subIdx, bool isMultiWindow, bool isSelected)
    {
        var slot = new Border
        {
            Width = ThumbWidthDip,
            Height = ThumbHeightDip,
            CornerRadius = new CornerRadius(5),
            Background = ThumbSlotBg,
            ClipToBounds = true
        };

        var fallback = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 18),
            Opacity = 0.72
        };

        if (win.Icon is not null)
        {
            fallback.Children.Add(new WpfImage
            {
                Source = win.Icon,
                Width = 34,
                Height = 34,
                HorizontalAlignment = WpfHorizontalAlignment.Center
            });
        }

        fallback.Children.Add(new TextBlock
        {
            Text = win.IsMinimized ? "窗口已最小化" : "预览加载中",
            Foreground = TextSecondary,
            FontSize = 11,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = WpfHorizontalAlignment.Center
        });

        slot.Child = fallback;
        _pendingThumbSlots.Add(new PendingThumbSlot(win.Hwnd, slot, win, subIdx, isMultiWindow, isSelected));
        return slot;
    }

    private void BuildFallbackDock(IReadOnlyList<TaskbarItem> items, int selectedIndex, bool show)
    {
        FallbackDockPanel.Children.Clear();
        FallbackDockBorder.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            TaskbarItem item = items[i];
            bool isSelected = i == selectedIndex;

            var tile = new Border
            {
                Width = 38,
                Height = 38,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(i == 0 ? 0 : 4, 0, 0, 0),
                Background = isSelected ? FallbackHighlightBg : WpfBrushes.Transparent,
                BorderBrush = isSelected ? AccentBrush : WpfBrushes.Transparent,
                BorderThickness = new Thickness(isSelected ? 1.5 : 0)
            };

            if (item.Icon is not null)
            {
                tile.Child = new WpfImage
                {
                    Source = item.Icon,
                    Width = 22,
                    Height = 22,
                    HorizontalAlignment = WpfHorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                string initial = !string.IsNullOrWhiteSpace(item.DisplayName)
                    ? item.DisplayName[..1].ToUpperInvariant()
                    : "?";
                tile.Child = new TextBlock
                {
                    Text = initial,
                    Foreground = TextPrimary,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = WpfHorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            FallbackDockPanel.Children.Add(tile);
        }
    }

    private void RegisterPendingThumbnailsAndCaptions(
        int expectedX,
        int expectedY,
        int expectedW,
        int expectedH,
        double dpiScale,
        string itemName,
        int winCount,
        int subIndex,
        string pass)
    {
        if (_hwnd == IntPtr.Zero || !IsVisible)
        {
            return;
        }

        ClearThumbnails();

        bool hasPopupRect = NativeMethods.GetWindowRect(_hwnd, out NativeMethods.RECT popupRect);
        if (!hasPopupRect || popupRect.Width != expectedW || popupRect.Height != expectedH)
        {
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                expectedX,
                expectedY,
                expectedW,
                expectedH,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_FRAMECHANGED);
            UpdateLayout();
            hasPopupRect = NativeMethods.GetWindowRect(_hwnd, out popupRect);
        }

        var origin = new NativeMethods.POINT { X = 0, Y = 0 };
        if (!NativeMethods.ClientToScreen(_hwnd, ref origin))
        {
            return;
        }

        double safeScale = dpiScale > 0 ? dpiScale : 1.0;
        var captions = new List<ThumbnailCaptionSpec>(_pendingThumbSlots.Count);
        int validSlots = 0;

        foreach (PendingThumbSlot pending in _pendingThumbSlots)
        {
            Border slot = pending.SlotBorder;
            if (PresentationSource.FromVisual(slot) is null || slot.ActualWidth <= 1 || slot.ActualHeight <= 1)
            {
                continue;
            }

            validSlots++;
            WpfPoint topLeftScreen = slot.PointToScreen(new WpfPoint(0, 0));
            WpfPoint bottomRightScreen = slot.PointToScreen(new WpfPoint(slot.ActualWidth, slot.ActualHeight));

            if (hasPopupRect)
            {
                captions.Add(new ThumbnailCaptionSpec(
                    RelLeftDip: (topLeftScreen.X - popupRect.Left) / safeScale,
                    RelTopDip: (topLeftScreen.Y - popupRect.Top) / safeScale,
                    RelWidthDip: (bottomRightScreen.X - topLeftScreen.X) / safeScale,
                    RelHeightDip: (bottomRightScreen.Y - topLeftScreen.Y) / safeScale,
                    Title: pending.Entry.Title,
                    SubIndex: pending.SubIndex,
                    IsMultiWindow: pending.IsMultiWindow,
                    IsSelected: pending.IsSelected,
                    IsMinimized: pending.Entry.IsMinimized,
                    IsForeground: pending.Entry.IsForeground));
            }

            if (pending.SrcHwnd == IntPtr.Zero || !NativeMethods.IsWindow(pending.SrcHwnd))
            {
                continue;
            }

            if (NativeMethods.DwmRegisterThumbnail(_hwnd, pending.SrcHwnd, out IntPtr thumb) != 0 || thumb == IntPtr.Zero)
            {
                continue;
            }

            _activeThumbnails.Add(thumb);

            if (NativeMethods.DwmQueryThumbnailSourceSize(thumb, out NativeMethods.SIZE srcSize) != 0 ||
                srcSize.CX <= 0 || srcSize.CY <= 0)
            {
                continue;
            }

            double slotX = topLeftScreen.X - origin.X;
            double slotY = topLeftScreen.Y - origin.Y;
            double slotW = Math.Max(1, bottomRightScreen.X - topLeftScreen.X);
            double slotH = Math.Max(1, bottomRightScreen.Y - topLeftScreen.Y);

            double srcAspect = (double)srcSize.CX / srcSize.CY;
            double dstAspect = slotW / slotH;

            double drawW = slotW;
            double drawH = slotH;
            if (srcAspect > dstAspect)
            {
                drawH = slotW / srcAspect;
            }
            else
            {
                drawW = slotH * srcAspect;
            }

            int dstLeft = (int)Math.Round(slotX + ((slotW - drawW) / 2.0));
            int dstTop = (int)Math.Round(slotY + ((slotH - drawH) / 2.0));
            int dstRight = (int)Math.Round(dstLeft + drawW);
            int dstBottom = (int)Math.Round(dstTop + drawH);

            var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION
                        | NativeMethods.DWM_TNP_OPACITY
                        | NativeMethods.DWM_TNP_VISIBLE
                        | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
                rcDestination = new NativeMethods.RECT
                {
                    Left = dstLeft,
                    Top = dstTop,
                    Right = dstRight,
                    Bottom = dstBottom
                },
                opacity = pending.IsSelected ? (byte)255 : (byte)135,
                fVisible = true,
                fSourceClientAreaOnly = false
            };

            NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props);
        }

        if (hasPopupRect && captions.Count > 0)
        {
            var popupRectInt = new RectInt(popupRect.Left, popupRect.Top, popupRect.Right, popupRect.Bottom);
            _captionOverlay.ShowCaptions(popupRectInt, safeScale, captions);
        }
        else
        {
            _captionOverlay.HideOverlay();
        }

        if (winCount > 1)
        {
            DiagLog.Info($"Popup multi-window [{pass}]: item={itemName} sub={subIndex} winCount={winCount} targetPx={expectedW}x{expectedH} actualRect={popupRect.Width}x{popupRect.Height} slots={validSlots}/{_pendingThumbSlots.Count} captions={captions.Count} thumbs={_activeThumbnails.Count}");
        }
    }

    private void ClearThumbnails()
    {
        foreach (IntPtr thumb in _activeThumbnails)
        {
            if (thumb != IntPtr.Zero)
            {
                NativeMethods.DwmUnregisterThumbnail(thumb);
            }
        }

        _activeThumbnails.Clear();
    }

    private static IntPtr ResolveTargetMonitor(TaskbarItem item, IntPtr fallbackMonitorHandle)
    {
        if (!item.TaskbarRectPx.IsEmpty)
        {
            var pt = new NativeMethods.POINT { X = item.TaskbarRectPx.CenterX, Y = item.TaskbarRectPx.CenterY };
            IntPtr mon = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero)
            {
                return mon;
            }
        }

        if (item.TaskbarMonitorHandle != IntPtr.Zero)
        {
            return item.TaskbarMonitorHandle;
        }

        return fallbackMonitorHandle;
    }

    private static (int Start, int Count) GetVisibleWindowSlice(int total, int selected, int maxVisible)
    {
        if (total <= maxVisible)
        {
            return (0, total);
        }

        int half = maxVisible / 2;
        int start = Math.Clamp(selected - half, 0, total - maxVisible);
        return (start, maxVisible);
    }

    private static Border CreatePill(string text, WpfBrush bg, WpfBrush fg, double leftMargin = 8)
    {
        return new Border
        {
            Background = bg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(leftMargin, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                Foreground = fg,
                FontSize = 10.5,
                FontWeight = FontWeights.Medium
            }
        };
    }

    private static TextBlock CreateOverflowIndicator(string text)
    {
        return new TextBlock
        {
            Text = text,
            Foreground = TextSecondary,
            FontSize = 10.5,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 4)
        };
    }

    private static Border CreateHorizontalOverflowMarker(string text)
    {
        return new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 6, 0),
            CornerRadius = new CornerRadius(6),
            Background = BadgeBg,
            Child = new TextBlock
            {
                Text = text,
                Foreground = TextSecondary,
                FontSize = 11
            }
        };
    }

    private static WpfBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(WpfColor.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
