using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Omi.Shell;
using Forms = System.Windows.Forms;

namespace Omi.Desktop;

/// <summary>
/// The window shell: placement, tray, dark title bar, activity pausing and a few keys. Everything on screen is a control bound to the
/// view-model; this class holds window chrome and visual plumbing only, never runtime logic.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _model;
    private readonly bool _useTray;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(20) };
    private Forms.NotifyIcon? _tray;
    private bool _exiting;
    private bool _trayHintShown;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public MainWindow(MainViewModel model, bool useTray)
    {
        _model = model;
        _useTray = useTray;
        DataContext = model;
        InitializeComponent();
        RestorePlacement();

        // A reminder that reached the owner is also heard: the runtime delivered it, this window only presents it.
        model.Core.ReminderShown += _ => System.Media.SystemSounds.Asterisk.Play();

        SourceInitialized += (_, _) => UseDarkTitleBar();
        Activated += (_, _) => UpdateActivity();
        StateChanged += (_, _) => UpdateActivity();
        IsVisibleChanged += (_, _) => UpdateActivity();
        SizeChanged += (_, e) => _model.Center.SetWidth(e.NewSize.Width);
        _clock.Tick += (_, _) => _model.Center.Tick();
        Loaded += (_, _) =>
        {
            _model.Center.SetWidth(ActualWidth);
            Bar.FocusInput();
        };
        PreviewKeyDown += OnWindowKeyDown;
        Drop += OnDrop;
        AllowDrop = true;
        Closing += OnClosing;
        if (useTray)
        {
            CreateTray();
        }
    }

    public void ExitApplication()
    {
        _exiting = true;
        _tray?.Dispose();
        _tray = null;
        Close();
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Bar.FocusInput();
    }

    // ------------------------------------------------------------------ window behavior

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        SavePlacement();
        if (_exiting)
        {
            return;
        }

        if (_useTray && _model.MinimizeToTray)
        {
            // The runtime is a separate process: closing the window never stops OMI.
            e.Cancel = true;
            Hide();
            if (!_trayHintShown && _tray is not null)
            {
                _trayHintShown = true;
                _tray.ShowBalloonTip(2500, "OMI", "OMI keeps running in the background. Use the tray menu to exit the Desktop or stop OMI completely.", Forms.ToolTipIcon.Info);
            }

            return;
        }

        _exiting = true;
        _tray?.Dispose();
        _tray = null;
        ((App)System.Windows.Application.Current).RequestExit();
    }

    private void RestorePlacement()
    {
        var s = _model.Settings;
        if (s.Width is { } w && s.Height is { } h && s.Left is { } l && s.Top is { } t && w >= MinWidth && h >= MinHeight
            && l > SystemParameters.VirtualScreenLeft - 40 && t > SystemParameters.VirtualScreenTop - 40
            && l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 120
            && t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 120)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l;
            Top = t;
            Width = w;
            Height = h;
            if (s.Maximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private void SavePlacement()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        _model.SaveWindow(bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
    }

    private void UseDarkTitleBar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var on = 1;
        if (DwmSetWindowAttribute(handle, 20, ref on, sizeof(int)) != 0)
        {
            _ = DwmSetWindowAttribute(handle, 19, ref on, sizeof(int));
        }
    }

    private void CreateTray()
    {
        // The OMI mark, as a flat cyan symbol on a transparent background (it reads on a light and on a dark taskbar).
        var iconStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/omi-tray.ico"))!.Stream;
        var trayIcon = new System.Drawing.Icon(iconStream);

        var menu = new Forms.ContextMenuStrip();
        var app = (App)System.Windows.Application.Current;
        var status = new Forms.ToolStripMenuItem("Runtime: …") { Enabled = false };
        menu.Items.Add("Open OMI", null, (_, _) => Dispatcher.BeginInvoke(ShowFromTray));
        menu.Items.Add(status);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Restart runtime", null, (_, _) => Dispatcher.BeginInvoke(app.RestartRuntime));
        menu.Items.Add("Exit Desktop (OMI keeps running)", null, (_, _) => Dispatcher.BeginInvoke(app.RequestExit));
        menu.Items.Add("Stop OMI completely…", null, (_, _) => Dispatcher.BeginInvoke(app.StopOmiCompletely));
        menu.Opening += (_, _) => status.Text = _model.RuntimeSummary;
        _tray = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "OMI",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(ShowFromTray);
    }

    // ------------------------------------------------------------------ presentation helpers

    /// <summary>A hidden or minimized window does no work: status polling pauses, the clock stops and the core stops animating.</summary>
    private void UpdateActivity()
    {
        var active = IsVisible && WindowState != WindowState.Minimized;
        _model.Core.SetActive(active);
        _model.VisualsPaused = !active;
        if (active)
        {
            _model.Center.Tick();
            _clock.Start();
        }
        else
        {
            _clock.Stop();
        }
    }

    // ------------------------------------------------------------------ input

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key is Key.L or Key.K)
        {
            Bar.FocusInput();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _model.SettingsOpen)
        {
            _model.SettingsOpen = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _model.Center.AiDetailsOpen)
        {
            _model.Center.AiDetailsOpen = false;
            e.Handled = true;
        }
#if DEBUG
        else if (PreviewCoreState(e))
        {
            e.Handled = true;
        }
#endif
    }

#if DEBUG
    // The Core's states are hard to reach on demand during a visual review, so a debug build can walk through them.
    // Ctrl+Shift+1..8 previews a state; Ctrl+Shift+0 hands the Core back to the runtime. Nothing here exists in a release build.
    private static readonly CoreVisualState[] PreviewStates =
    [
        CoreVisualState.Idle,
        CoreVisualState.Listening,
        CoreVisualState.Thinking,
        CoreVisualState.Executing,
        CoreVisualState.Speaking,
        CoreVisualState.WaitingApproval,
        CoreVisualState.Error,
        CoreVisualState.Offline,
    ];

    private bool PreviewCoreState(KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != (ModifierKeys.Control | ModifierKeys.Shift))
        {
            return false;
        }

        if (e.Key == Key.D0 || e.Key == Key.NumPad0)
        {
            _model.Center.PreviewState = null;
            return true;
        }

        var index = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 0,
            Key.D2 or Key.NumPad2 => 1,
            Key.D3 or Key.NumPad3 => 2,
            Key.D4 or Key.NumPad4 => 3,
            Key.D5 or Key.NumPad5 => 4,
            Key.D6 or Key.NumPad6 => 5,
            Key.D7 or Key.NumPad7 => 6,
            Key.D8 or Key.NumPad8 => 7,
            _ => -1,
        };
        if (index < 0)
        {
            return false;
        }

        _model.Center.PreviewState = PreviewStates[index];
        return true;
    }
#endif

    private void OnImportConfirm(object sender, RoutedEventArgs e) => _model.Core.ConfirmImport();

    private void OnImportCancel(object sender, RoutedEventArgs e) => _model.Core.CancelImport();

    private void OnDrop(object sender, DragEventArgs e)
    {
        // A dropped file is an owner-chosen reference only: it is never opened or run, and a program is just a name here.
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            foreach (var path in paths.Where(File.Exists))
            {
                _model.Composer.Attach(path);
            }
        }
    }
}