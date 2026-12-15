using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Hardcodet.Wpf.TaskbarNotification;
using Screenception.Core;

namespace Screenception.Desktop;

/// <summary>WPF tray icon (Hardcodet).</summary>
public sealed class TrayHost : IDisposable
{
    private readonly TaskbarIcon _tray;
    private readonly MainWindow _window;
    private readonly ContextMenu _menu;

    public TrayHost(MainWindow window, Log log)
    {
        _window = window;
        _tray = new TaskbarIcon
        {
            ToolTipText = "Screenception",
            IconSource = LoadAppIcon(),
        };

        var menu = new ContextMenu();
        _menu = menu;
        var fit = new MenuItem { Header = "Fit Resolution to Window" };
        RebuildFitMenu(fit);
        fit.SubmenuOpened += (_, _) => RebuildFitMenu(fit);

        var settingsMenu = new MenuItem { Header = "Settings" };
        var jumpToggle = new MenuItem
        {
            Header = "Double-tap Ctrl: Jump Cursor",
            ToolTip = "Global: double-tap Ctrl to move the cursor between the window client area and the matching virtual-screen position.",
            IsCheckable = true,
            IsChecked = window.DoubleTapCtrlJumpEnabled,
        };
        jumpToggle.Click += (_, _) =>
        {
            window.ToggleDoubleTapCtrlJump();
            jumpToggle.IsChecked = window.DoubleTapCtrlJumpEnabled;
        };
        var dblToggle = new MenuItem
        {
            Header = "Double-click Client Area: Minimize",
            ToolTip = "When enabled, double-clicking the video/content area minimizes the window.",
            IsCheckable = true,
            IsChecked = window.DoubleClickMinimizeEnabled,
        };
        dblToggle.Click += (_, _) =>
        {
            window.ToggleDoubleClickMinimize();
            dblToggle.IsChecked = window.DoubleClickMinimizeEnabled;
        };
        settingsMenu.Items.Add(jumpToggle);
        settingsMenu.Items.Add(dblToggle);
        var always = new MenuItem { Header = "Always on Top", IsCheckable = true, IsChecked = window.Topmost };
        always.Click += (_, _) =>
        {
            window.ToggleTopMost();
            always.IsChecked = window.Topmost;
        };
        var display = new MenuItem { Header = "Display Settings" };
        display.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:display") { UseShellExecute = true });
        var diag = new MenuItem { Header = "Copy Diagnostics" };
        diag.Click += (_, _) => window.CopyDiagnostics();
        var exit = new MenuItem { Header = "Exit" };
        exit.Click += (_, _) => window.ExitApplication();
        menu.Items.Add(fit);
        menu.Items.Add(new Separator());
        menu.Items.Add(always);
        menu.Items.Add(settingsMenu);
        menu.Items.Add(new Separator());
        var help = new MenuItem { Header = "Help" };
        help.Items.Add(diag);
        help.Items.Add(new Separator());
        var github = new MenuItem { Header = "GitHub Repository" };
        github.Click += (_, _) => window.OpenUrl("https://github.com/9087/Screenception");
        help.Items.Add(github);
        menu.Items.Add(display);
        menu.Items.Add(help);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);
        _tray.ContextMenu = menu;
        window.ContextMenuRequested = ShowMenuAtMouse;
        menu.Closed += (_, _) => ResetMenuPlacement();
        _tray.TrayMouseDoubleClick += (_, _) =>
        {
            // 隐藏(关闭到托盘) -> 打开；最小化 -> 取消最小化；可见且非最小化 -> 关闭到托盘
            if (!window.IsVisible)
            {
                window.ShowFromTray();
            }
            else if (window.WindowState == WindowState.Minimized)
            {
                window.RestoreFromTray();
            }
            else
            {
                window.HideToTray();
            }
        };
        log.Info("WPF tray ready");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint p);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    /// <summary>重建 Fit 子菜单：只显示当前支持的档位（Normal/×0.5/×2/×4/×8）。</summary>
    private void RebuildFitMenu(MenuItem fit)
    {
        try
        {
            fit.Items.Clear();
            foreach (var choice in _window.GetFitChoices())
            {
                if (!choice.Supported) continue;
                var item = new MenuItem
                {
                    Header = choice.Label,
                    ToolTip = $"{choice.Width} × {choice.Height}",
                };
                var factor = choice.Factor;
                item.Click += (_, _) => _window.SyncResolutionToWindow(factor);
                fit.Items.Add(item);
            }
        }
        catch { }
    }
    /// <summary>在鼠标当前位置弹出同一个菜单（窗口内右键）。</summary>
    public void ShowMenuAtMouse()
    {
        try
        {
            if (!GetCursorPos(out var p)) return;
            var pt = _window.PointFromScreen(new System.Windows.Point(p.X, p.Y));
            _menu.PlacementTarget = _window;
            _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.RelativePoint;
            _menu.HorizontalOffset = pt.X;
            _menu.VerticalOffset = pt.Y;
            _menu.IsOpen = true;
        }
        catch { }
    }

    private void ResetMenuPlacement()
    {
        try
        {
            _menu.PlacementTarget = null;
            _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            _menu.HorizontalOffset = 0;
            _menu.VerticalOffset = 0;
        }
        catch { }
    }

    private static BitmapSource LoadAppIcon()
    {
        try
        {
            var stream = System.Windows.Application.GetResourceStream(
                new Uri("/Screenception.Desktop;component/Assets/app.ico", UriKind.Relative))?.Stream;
            if (stream is not null)
            {
                using var icon = new Icon(stream, new System.Drawing.Size(32, 32));
                return BitmapSourceFromIcon(icon);
            }
        }
        catch { }
        return BitmapSourceFromIcon(SystemIcons.Application);
    }

    private static BitmapSource BitmapSourceFromIcon(Icon icon)
    {
        return System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
    }

    public void Dispose() => _tray.Dispose();
}
























