using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfVerticalAlignment = System.Windows.VerticalAlignment;

namespace WinCuaHelper;

internal sealed class OverlayManager : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly bool _enabled;
    private Window? _pillWindow;
    private Window? _highlightWindow;
    private TextBlock? _statusLabel;
    private TextBlock? _detailLabel;
    private Ellipse? _statusDot;
    private DispatcherTimer? _idleTimer;
    private DispatcherTimer? _flashTimer;
    private bool _disposed;

    public bool IsActive { get; private set; }
    public event Action? IdleHidden;

    public OverlayManager(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _enabled = !string.Equals(
            Environment.GetEnvironmentVariable("AGY_CUA_OVERLAY"),
            "0",
            StringComparison.OrdinalIgnoreCase);
    }

    public void InitializeOnUiThread()
    {
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _idleTimer.Tick += (_, _) =>
        {
            HideInternal();
            try { IdleHidden?.Invoke(); } catch { }
        };

        if (!_enabled) return;

        _pillWindow = CreatePillWindow();
        _highlightWindow = CreateHighlightWindow();

        _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer.Stop();
            HideInternal();
        };
    }

    public void ShowActive(string? detail = null, IntPtr targetWindow = default, bool isBackground = true)
    {
        IsActive = true;
        if (_disposed) return;

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _idleTimer?.Stop();
            _idleTimer?.Start();

            if (!_enabled || _pillWindow == null) return;
            _flashTimer?.Stop();

            if (_statusLabel != null)
            {
                _statusLabel.Text = isBackground
                    ? "Antigravity is working in background"
                    : "Antigravity is using your computer";
            }
            if (_detailLabel != null)
            {
                if (!string.IsNullOrWhiteSpace(detail))
                {
                    _detailLabel.Text = detail.Length > 48 ? detail[..45] + "..." : detail;
                    _detailLabel.Visibility = Visibility.Visible;
                }
                else
                {
                    _detailLabel.Visibility = Visibility.Collapsed;
                }
            }
            if (_statusDot != null)
            {
                _statusDot.Fill = new SolidColorBrush(WpfColor.FromRgb(0x3B, 0x82, 0xF6));
            }

            PositionPillTopCenter(isBackground ? IntPtr.Zero : targetWindow);
            if (!_pillWindow.IsVisible)
            {
                _pillWindow.Show();
                MakeWindowClickThrough(_pillWindow);
            }

            // Never draw a target border on top of the user's active window when targeting an occluded background window
            bool targetIsForeground = targetWindow != IntPtr.Zero && NativeMethods.GetForegroundWindow() == targetWindow;
            UpdateTargetHighlight(targetIsForeground ? targetWindow : IntPtr.Zero);
        });
    }

    public void ShowCancelledFlash()
    {
        IsActive = false;
        if (!_enabled || _disposed) return;

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _pillWindow == null) return;
            _idleTimer?.Stop();

            if (_highlightWindow != null && _highlightWindow.IsVisible)
            {
                _highlightWindow.Hide();
            }

            if (_statusLabel != null)
            {
                _statusLabel.Text = "Computer Use cancelled";
            }
            if (_detailLabel != null)
            {
                _detailLabel.Text = "Stopped by Esc";
                _detailLabel.Visibility = Visibility.Visible;
            }
            if (_statusDot != null)
            {
                _statusDot.Fill = new SolidColorBrush(WpfColor.FromRgb(0xEF, 0x44, 0x44));
            }

            PositionPillTopCenter(IntPtr.Zero);
            if (!_pillWindow.IsVisible)
            {
                _pillWindow.Show();
                MakeWindowClickThrough(_pillWindow);
            }

            _flashTimer?.Stop();
            _flashTimer?.Start();
        });
    }

    public void Hide()
    {
        IsActive = false;
        if (_disposed) return;
        _dispatcher.BeginInvoke(HideInternal);
    }

    private void HideInternal()
    {
        IsActive = false;
        _idleTimer?.Stop();
        _flashTimer?.Stop();
        if (_pillWindow != null && _pillWindow.IsVisible)
        {
            _pillWindow.Hide();
        }
        if (_highlightWindow != null && _highlightWindow.IsVisible)
        {
            _highlightWindow.Hide();
        }
    }

    private Window CreatePillWindow()
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(WpfColor.FromArgb(0xEC, 0x11, 0x18, 0x27)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0xCC, 0x3B, 0x82, 0xF6)),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(10),
            Effect = new DropShadowEffect
            {
                BlurRadius = 16,
                ShadowDepth = 2,
                Opacity = 0.45,
                Color = Colors.Black
            }
        };

        var row = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = WpfVerticalAlignment.Center
        };

        _statusDot = new Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = new SolidColorBrush(WpfColor.FromRgb(0x3B, 0x82, 0xF6)),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = WpfVerticalAlignment.Center
        };
        row.Children.Add(_statusDot);

        var textCol = new StackPanel
        {
            Orientation = WpfOrientation.Vertical,
            VerticalAlignment = WpfVerticalAlignment.Center
        };

        _statusLabel = new TextBlock
        {
            Text = "Antigravity is using your computer",
            Foreground = WpfBrushes.White,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold
        };
        textCol.Children.Add(_statusLabel);

        _detailLabel = new TextBlock
        {
            Text = "",
            Foreground = new SolidColorBrush(WpfColor.FromRgb(0x9C, 0xA3, 0xAF)),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            FontSize = 11,
            Visibility = Visibility.Collapsed
        };
        textCol.Children.Add(_detailLabel);
        row.Children.Add(textCol);

        var badge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(WpfColor.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = WpfVerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "Esc to cancel",
                Foreground = new SolidColorBrush(WpfColor.FromRgb(0xE5, 0xE7, 0xEB)),
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                FontSize = 11,
                FontWeight = FontWeights.Medium
            }
        };
        row.Children.Add(badge);

        border.Child = row;

        var win = new Window
        {
            Title = "Antigravity Computer Use Overlay",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = WpfBrushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            IsHitTestVisible = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            Content = border
        };

        return win;
    }

    private Window CreateHighlightWindow()
    {
        var frame = new Border
        {
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0xCC, 0x3B, 0x82, 0xF6)),
            BorderThickness = new Thickness(3),
            CornerRadius = new CornerRadius(6),
            Background = WpfBrushes.Transparent,
            IsHitTestVisible = false
        };

        return new Window
        {
            Title = "Antigravity Target Highlight",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = WpfBrushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            IsHitTestVisible = false,
            ResizeMode = ResizeMode.NoResize,
            Content = frame
        };
    }

    private void PositionPillTopCenter(IntPtr targetWindow)
    {
        if (_pillWindow == null) return;

        System.Windows.Forms.Screen screen = System.Windows.Forms.Screen.PrimaryScreen
            ?? System.Windows.Forms.Screen.AllScreens[0];

        if (targetWindow != IntPtr.Zero && NativeMethods.IsWindow(targetWindow))
        {
            var rect = NativeMethods.GetAccurateWindowRect(targetWindow);
            if (rect.Width > 0 && rect.Height > 0)
            {
                screen = System.Windows.Forms.Screen.FromRectangle(
                    new System.Drawing.Rectangle(rect.Left, rect.Top, rect.Width, rect.Height));
            }
        }

        double scale = GetWpfDpiScale(_pillWindow);
        _pillWindow.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = _pillWindow.ActualWidth > 0 ? _pillWindow.ActualWidth : _pillWindow.DesiredSize.Width;
        if (width <= 0) width = 340;

        double workLeft = screen.WorkingArea.Left / scale;
        double workTop = screen.WorkingArea.Top / scale;
        double workWidth = screen.WorkingArea.Width / scale;

        _pillWindow.Left = workLeft + (workWidth - width) / 2.0;
        _pillWindow.Top = workTop + 8.0;
    }

    private void UpdateTargetHighlight(IntPtr targetWindow)
    {
        if (_highlightWindow == null) return;

        if (targetWindow == IntPtr.Zero || !NativeMethods.IsWindow(targetWindow) || !NativeMethods.IsWindowVisible(targetWindow) || NativeMethods.IsIconic(targetWindow))
        {
            if (_highlightWindow.IsVisible) _highlightWindow.Hide();
            return;
        }

        var rect = NativeMethods.GetAccurateWindowRect(targetWindow);
        if (rect.Width < 20 || rect.Height < 20)
        {
            if (_highlightWindow.IsVisible) _highlightWindow.Hide();
            return;
        }

        double scale = GetWpfDpiScale(_highlightWindow);
        _highlightWindow.Left = rect.Left / scale;
        _highlightWindow.Top = rect.Top / scale;
        _highlightWindow.Width = rect.Width / scale;
        _highlightWindow.Height = rect.Height / scale;

        if (!_highlightWindow.IsVisible)
        {
            _highlightWindow.Show();
            MakeWindowClickThrough(_highlightWindow);
        }
    }

    private static double GetWpfDpiScale(Window win)
    {
        var source = PresentationSource.FromVisual(win);
        if (source?.CompositionTarget != null)
        {
            return source.CompositionTarget.TransformToDevice.M11;
        }
        return 1.0;
    }

    private static void MakeWindowClickThrough(Window win)
    {
        var helper = new WindowInteropHelper(win);
        if (helper.Handle == IntPtr.Zero) return;
        int exStyle = NativeMethods.GetWindowLong(helper.Handle, NativeMethods.GWL_EXSTYLE);
        exStyle |= NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLong(helper.Handle, NativeMethods.GWL_EXSTYLE, exStyle);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dispatcher.BeginInvoke(() =>
        {
            _idleTimer?.Stop();
            _flashTimer?.Stop();
            _pillWindow?.Close();
            _highlightWindow?.Close();
        });
    }
}
