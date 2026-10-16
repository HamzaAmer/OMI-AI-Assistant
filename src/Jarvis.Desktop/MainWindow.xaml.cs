using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Jarvis.Shell;
using Forms = System.Windows.Forms;

namespace Jarvis.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _model;
    private readonly bool _useTray;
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

        var core = model.Core;
        // A reminder that reached the owner is also heard: the runtime delivered it, this window only presents it.
        core.ReminderShown += _ => System.Media.SystemSounds.Asterisk.Play();
        core.Conversation.CollectionChanged += (_, e) =>
        {
            EmptyState.Visibility = core.Conversation.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (e.NewItems is not null)
            {
                foreach (var item in e.NewItems.OfType<CommandViewModel>())
                {
                    item.PropertyChanged += (_, _) => ScrollToEnd();
                    item.Approvals.CollectionChanged += (_, _) => ScrollToEnd();
                    item.Files.CollectionChanged += (_, _) => ScrollToEnd();
                }
            }

            ScrollToEnd();
        };
        core.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellCore.Orb))
            {
                UpdateStateLabel();
            }
        };
        UpdateStateLabel();

        LanguageBox.SelectedIndex = model.Language switch { "ar" => 1, "en" => 2, _ => 0 };
        SourceInitialized += (_, _) => UseDarkTitleBar();
        Activated += (_, _) => UpdateActivity();
        StateChanged += (_, _) => UpdateActivity();
        IsVisibleChanged += (_, _) => UpdateActivity();
        Loaded += (_, _) => ComposerBox.Focus();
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
        ComposerBox.Focus();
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
            // The runtime is a separate process: closing the window never stops JARVIS.
            e.Cancel = true;
            Hide();
            if (!_trayHintShown && _tray is not null)
            {
                _trayHintShown = true;
                _tray.ShowBalloonTip(2500, "JARVIS", "JARVIS keeps running in the background. Use the tray menu to exit the Desktop or stop JARVIS completely.", Forms.ToolTipIcon.Info);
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
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var ring = new Pen(Color.FromArgb(61, 214, 255), 3);
            graphics.DrawEllipse(ring, 3, 3, 26, 26);
            using var core = new SolidBrush(Color.FromArgb(61, 214, 255));
            graphics.FillEllipse(core, 10, 10, 12, 12);
        }

        var menu = new Forms.ContextMenuStrip();
        var app = (App)System.Windows.Application.Current;
        var status = new Forms.ToolStripMenuItem("Runtime: …") { Enabled = false };
        menu.Items.Add("Open JARVIS", null, (_, _) => Dispatcher.BeginInvoke(ShowFromTray));
        menu.Items.Add(status);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Restart runtime", null, (_, _) => Dispatcher.BeginInvoke(app.RestartRuntime));
        menu.Items.Add("Exit Desktop (JARVIS keeps running)", null, (_, _) => Dispatcher.BeginInvoke(app.RequestExit));
        menu.Items.Add("Stop JARVIS completely…", null, (_, _) => Dispatcher.BeginInvoke(app.StopJarvisCompletely));
        menu.Opening += (_, _) => status.Text = _model.RuntimeSummary;
        _tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.FromHandle(bitmap.GetHicon()),
            Text = "JARVIS",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(ShowFromTray);
    }

    // ------------------------------------------------------------------ presentation helpers

    /// <summary>A hidden or minimized window does no work: status polling pauses and the orb stops animating.</summary>
    private void UpdateActivity()
    {
        var active = IsVisible && WindowState != WindowState.Minimized;
        _model.Core.SetActive(active);
        TopOrb.Paused = !active;
        BigOrb.Paused = !active;
    }

    private void UpdateStateLabel()
    {
        StateLabel.Text = _model.Core.Orb switch
        {
            OrbState.Thinking => "Thinking",
            OrbState.Executing => "Working",
            OrbState.WaitingApproval => "Waiting for your approval",
            OrbState.Error => "Something went wrong",
            OrbState.Offline => "Offline",
            OrbState.Listening => "Listening",
            OrbState.Transcribing => "Transcribing",
            OrbState.Speaking => "Speaking",
            _ => "Ready",
        };
    }

    private void ScrollToEnd()
    {
        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            () =>
            {
                if (ConversationList.Items.Count > 0)
                {
                    ConversationList.ScrollIntoView(ConversationList.Items[^1]);
                }
            });
    }

    // ------------------------------------------------------------------ input

    private void OnComposerKeyDown(object sender, KeyEventArgs e)
    {
        // Enter sends; Shift+Enter is a new line. Typed text can never answer an approval: only the card buttons can.
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            if (_model.Composer.CanSend)
            {
                _model.Composer.Send();
            }
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key is Key.L or Key.K)
        {
            ComposerBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _model.SettingsOpen)
        {
            _model.SettingsOpen = false;
            e.Handled = true;
        }
    }

    private void OnImportProfile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Import a memory profile", Filter = "JSON profile (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true)
        {
            _model.Core.PrepareImport(dialog.FileName);
        }
    }

    private void OnImportConfirm(object sender, RoutedEventArgs e) => _model.Core.ConfirmImport();

    private void OnImportCancel(object sender, RoutedEventArgs e) => _model.Core.CancelImport();

    // Voice belongs to the runtime: these buttons only send it a control and show what it reports.
    private void OnVoiceToggle(object sender, RoutedEventArgs e) =>
        _model.Core.VoiceCommand(_model.Core.VoiceEnabled ? "disable" : "enable");

    private void OnVoiceMute(object sender, RoutedEventArgs e) =>
        _model.Core.VoiceCommand(_model.Core.VoiceMuted ? "unmute" : "mute");

    private void OnVoiceStop(object sender, RoutedEventArgs e) => _model.Core.VoiceCommand("stop-speaking");

    private void OnVoiceSleep(object sender, RoutedEventArgs e) =>
        _model.Core.VoiceCommand(_model.Core.VoiceSleeping ? "wake" : "sleep");

    // Push-to-talk works both ways: hold the button and release to send, or click once to start and click again to send. A press
    // shorter than a moment is a click (the recording keeps going until the next click); it is never a discarded half-second.
    private bool _talking;
    private bool _talkSticky;
    private long _talkPressedAt;

    private void OnTalkDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_talking && _talkSticky)
        {
            _talking = false;
            _talkSticky = false;
            ((System.Windows.UIElement)sender).ReleaseMouseCapture();
            _model.Core.VoiceCommand("ptt-stop");
            return;
        }

        if (_talking)
        {
            return;
        }

        _talking = true;
        _talkSticky = false;
        _talkPressedAt = Environment.TickCount64;
        ((System.Windows.UIElement)sender).CaptureMouse();
        _model.Core.VoiceCommand("ptt-start");
    }

    private void OnTalkUp(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_talking || _talkSticky)
        {
            return;
        }

        if (Environment.TickCount64 - _talkPressedAt < 450)
        {
            // A click: keep recording until the next click.
            _talkSticky = true;
            ((System.Windows.UIElement)sender).ReleaseMouseCapture();
            return;
        }

        _talking = false;
        ((System.Windows.UIElement)sender).ReleaseMouseCapture();
        _model.Core.VoiceCommand("ptt-stop");
    }

    private void OnAttach(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Attach a file", CheckFileExists = true, Multiselect = true };
        if (dialog.ShowDialog(this) == true)
        {
            foreach (var path in dialog.FileNames)
            {
                _model.Composer.Attach(path);
            }
        }
    }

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

    private void OnDetach(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is string path)
        {
            _model.Composer.Detach(path);
        }
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LanguageBox.SelectedItem is ComboBoxItem { Tag: string tag } && tag != _model.Language)
        {
            _model.Language = tag;
        }
    }

    // ------------------------------------------------------------------ result and app actions (all through protected quick actions)

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is CommandViewModel command)
        {
            command.Cancel();
        }
    }

    private async void OnOpenFolder(object sender, RoutedEventArgs e) => await FileAction(sender, "folder");

    private async void OnReveal(object sender, RoutedEventArgs e) => await FileAction(sender, "reveal");

    private async Task FileAction(object sender, string how)
    {
        if (((FrameworkElement)sender).DataContext is FileResultItem file)
        {
            await _model.Core.RunQuickActionAsync("fs_open", JsonSerializer.Serialize(new { path = file.FullPath, how }));
        }
    }

    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is FileResultItem file)
        {
            try
            {
                Clipboard.SetText(file.FullPath);
            }
            catch (COMException)
            {
                // The clipboard was busy; the owner can press it again.
            }
        }
    }

    private async void OnOpenScreenshot(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is CommandViewModel { ScreenshotPath: { } path })
        {
            await _model.Core.RunQuickActionAsync("fs_open", JsonSerializer.Serialize(new { path, how = "open" }));
        }
    }

    private async void OnAppFocus(object sender, RoutedEventArgs e) => await AppAction(sender, "focus_window");

    private async void OnAppMinimize(object sender, RoutedEventArgs e) => await AppAction(sender, "minimize_window");

    private async void OnAppMaximize(object sender, RoutedEventArgs e) => await AppAction(sender, "maximize_window");

    private async Task AppAction(object sender, string tool)
    {
        if (((FrameworkElement)sender).DataContext is AppItem app)
        {
            await _model.Core.RunQuickActionAsync(tool, JsonSerializer.Serialize(new { target = app.WindowId }));
        }
    }
}
