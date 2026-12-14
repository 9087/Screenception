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
            IconSource = BitmapSourceFromIcon(SystemIcons.Application),
        };

        var menu = new ContextMenu();
        _menu = menu;
        var sync = new MenuItem { Header = "Fit Resolution to Window" };
        sync.Click += (_, _) => window.SyncResolutionToWindow();
        var always = new MenuItem { Header = "Always on Top", IsCheckable = true, IsChecked = window.Topmost };
        always.Click += (_, _) =>
        {
            window.ToggleTopMost();
            always.IsChecked = window.Topmost;
        };
        var display = new MenuItem { Header = "Display Settings" };
        display.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:display") { UseShellExecute = true });
        var exit = new MenuItem { Header = "Exit" };
        exit.Click += (_, _) => window.ExitApplication();
        menu.Items.Add(sync);
        menu.Items.Add(new Separator());
        menu.Items.Add(always);
        menu.Items.Add(new Separator());
        menu.Items.Add(display);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);
        _tray.ContextMenu = menu;
        window.ContextMenuRequested = ShowMenuAtMouse;
        _tray.TrayMouseDoubleClick += (_, _) =>
        {
            if (window.IsVisible) window.Hide(); else { window.Show(); window.Activate(); }
        };
        log.Info("WPF tray ready");
    }

    /// <summary>在鼠标当前位置弹出同一个菜单（窗口内右键）。</summary>
    public void ShowMenuAtMouse()
    {
        try
        {
            _menu.PlacementTarget = _window;
            _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            _menu.IsOpen = true;
        }
        catch { }
    }

    private static BitmapSource BitmapSourceFromIcon(Icon icon)
    {
        return System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
    }

    public void Dispose() => _tray.Dispose();
}





