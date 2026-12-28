using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using QuickBar.Models;
using QuickBar.Native;

using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfPoint = System.Windows.Point;

namespace QuickBar.UI;

internal readonly record struct ThumbnailCaptionSpec(
    double RelLeftDip,
    double RelTopDip,
    double RelWidthDip,
    double RelHeightDip,
    string Title,
    int SubIndex,
    bool IsMultiWindow,
    bool IsSelected,
    bool IsMinimized,
    bool IsForeground);

public partial class ThumbnailCaptionOverlayWindow : Window
{
    private static readonly WpfBrush AccentBrush = CreateFrozenBrush(255, 96, 205, 255);
    private static readonly WpfBrush UnselectedVeilBrush = CreateFrozenBrush(110, 7, 10, 16);
    private static readonly WpfBrush TextPrimary = CreateFrozenBrush(255, 255, 255, 255);
    private static readonly WpfBrush TextUnselected = CreateFrozenBrush(255, 230, 236, 245);
    private static readonly WpfBrush BadgeBackdrop = CreateFrozenBrush(184, 20, 24, 34);
    private static readonly WpfBrush MinimizedBadgeBg = CreateFrozenBrush(208, 82, 66, 34);
    private static readonly WpfBrush MinimizedBadgeFg = CreateFrozenBrush(255, 250, 204, 107);
    private static readonly WpfBrush ScrimBrush = CreateFrozenScrimBrush();
    private static readonly DropShadowEffect TitleShadowEffect = CreateFrozenShadow(blurRadius: 6, shadowDepth: 1.5, direction: 315, opacity: 0.98);
    private static readonly DropShadowEffect BadgeShadowEffect = CreateFrozenShadow(blurRadius: 4, shadowDepth: 1, direction: 315, opacity: 0.65);

    private IntPtr _hwnd;

    public ThumbnailCaptionOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TRANSPARENT
                 | NativeMethods.WS_EX_NOACTIVATE
                 | NativeMethods.WS_EX_TOOLWINDOW
                 | NativeMethods.WS_EX_TOPMOST;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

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

    internal void ShowCaptions(RectInt popupRectPx, double dpiScale, IReadOnlyList<ThumbnailCaptionSpec> captions)
    {
        if (popupRectPx.IsEmpty || captions.Count == 0)
        {
            HideOverlay();
            return;
        }

        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = new WindowInteropHelper(this).EnsureHandle();
        }

        double safeScale = dpiScale > 0 ? dpiScale : 1.0;
        Left = popupRectPx.Left / safeScale;
        Top = popupRectPx.Top / safeScale;
        Width = popupRectPx.Width / safeScale;
        Height = popupRectPx.Height / safeScale;
        OverlayCanvas.Width = Width;
        OverlayCanvas.Height = Height;

        OverlayCanvas.Children.Clear();

        foreach (ThumbnailCaptionSpec spec in captions)
        {
            if (spec.RelWidthDip <= 1 || spec.RelHeightDip <= 1)
            {
                continue;
            }

            var container = new Grid
            {
                Width = spec.RelWidthDip,
                Height = spec.RelHeightDip,
                ClipToBounds = true
            };

            if (spec.IsMultiWindow && !spec.IsSelected)
            {
                container.Children.Add(new Border
                {
                    Background = UnselectedVeilBrush,
                    CornerRadius = new CornerRadius(5)
                });
            }

            // Top-right compact badges
            var badgeRow = new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                HorizontalAlignment = WpfHorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6)
            };

            if (spec.IsMultiWindow)
            {
                badgeRow.Children.Add(CreateBadge($"#{spec.SubIndex + 1}", BadgeBackdrop, spec.IsSelected ? AccentBrush : TextUnselected));
            }

            if (spec.IsMinimized)
            {
                badgeRow.Children.Add(CreateBadge("最小化", MinimizedBadgeBg, MinimizedBadgeFg));
            }
            else if (spec.IsForeground && spec.IsMultiWindow)
            {
                badgeRow.Children.Add(CreateBadge("当前", BadgeBackdrop, TextPrimary));
            }

            if (badgeRow.Children.Count > 0)
            {
                container.Children.Add(badgeRow);
            }

            // Bottom gradient scrim + shadowed window title inside the thumbnail
            var bottomBar = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                CornerRadius = new CornerRadius(0, 0, 5, 5),
                Padding = new Thickness(9, 18, 9, 7),
                Background = ScrimBrush
            };

            var titleBlock = new TextBlock
            {
                Text = spec.Title,
                Foreground = spec.IsSelected ? TextPrimary : TextUnselected,
                FontSize = 12,
                FontWeight = spec.IsSelected ? FontWeights.SemiBold : FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Effect = TitleShadowEffect
            };

            bottomBar.Child = titleBlock;
            container.Children.Add(bottomBar);

            Canvas.SetLeft(container, spec.RelLeftDip);
            Canvas.SetTop(container, spec.RelTopDip);
            OverlayCanvas.Children.Add(container);
        }

        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();

        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            popupRectPx.Left,
            popupRectPx.Top,
            popupRectPx.Width,
            popupRectPx.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    public void HideOverlay()
    {
        OverlayCanvas.Children.Clear();
        OverlayCanvas.Width = 1;
        OverlayCanvas.Height = 1;
        Width = 1;
        Height = 1;
        if (IsVisible)
        {
            Hide();
        }
    }

    private static Border CreateBadge(string text, WpfBrush bg, WpfBrush fg)
    {
        return new Border
        {
            Background = bg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            Margin = new Thickness(4, 0, 0, 0),
            Effect = BadgeShadowEffect,
            Child = new TextBlock
            {
                Text = text,
                Foreground = fg,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            }
        };
    }

    private static WpfBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(WpfColor.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static WpfBrush CreateFrozenScrimBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new WpfPoint(0.5, 0.0),
            EndPoint = new WpfPoint(0.5, 1.0)
        };
        brush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 7, 10, 16), 0.0));
        brush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(153, 7, 10, 16), 0.45));
        brush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(235, 7, 10, 16), 1.0));
        brush.Freeze();
        return brush;
    }

    private static DropShadowEffect CreateFrozenShadow(double blurRadius, double shadowDepth, double direction, double opacity)
    {
        var effect = new DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = blurRadius,
            ShadowDepth = shadowDepth,
            Direction = direction,
            Opacity = opacity
        };
        effect.Freeze();
        return effect;
    }
}
