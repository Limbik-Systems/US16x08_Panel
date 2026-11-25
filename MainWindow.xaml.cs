using System;
using System.Windows;
using System.Windows.Input;
using US16x08_AbletonPanel.Models;
using US16x08_AbletonPanel.ViewModels;

namespace US16x08_AbletonPanel;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        MidiPatchbay.RouteToggleRequested = (src, dst, toggleIfExisting) =>
        {
            _viewModel.HandleMidiRouteToggle(src, dst, toggleIfExisting);
        };
        MidiPatchbay.PortPanicRequested = portName =>
        {
            _viewModel.PortMidiPanicCommand.Execute(portName);
        };
        MidiPatchbay.PortAuditionRequested = portName =>
        {
            _viewModel.AuditionMidiPortCommand.Execute(portName);
        };
        MidiPatchbay.PortChannelCycleRequested = (portName, delta) =>
        {
            _viewModel.HandlePortChannelCycle(portName, delta);
        };
        MidiPatchbay.PortDisconnectAllRequested = (portName, isInput) =>
        {
            _viewModel.HandlePortDisconnectAll(portName, isInput);
        };
        _viewModel.MidiVisualsChanged += () => MidiPatchbay.InvalidateVisual();

        Closed += OnWindowClosed;

        // Auto-size the window so every open (expanded) channel + the Windows source strips are visible.
        Loaded += (_, _) => ResizeToFitOpenChannels();
        foreach (var t in _viewModel.Tracks)
            t.PropertyChanged += OnTrackPropertyForResize;
        _viewModel.WindowsSources.CollectionChanged += (_, _) =>
            Dispatcher.BeginInvoke(new Action(ResizeToFitOpenChannels), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnTrackPropertyForResize(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TrackChannelModel.IsCollapsed))
            ResizeToFitOpenChannels();
    }

    // Widen the window so every open (expanded) channel + the Windows-source strips fit without horizontal
    // scrolling, capped at the screen's working-area width. Collapsed strips count as thin.
    private void ResizeToFitOpenChannels()
    {
        if (WindowState != WindowState.Normal) return;

        double strips = 0.0;
        foreach (var t in _viewModel.Tracks)
            strips += (t.IsCollapsed ? 26.0 : 84.0) + 2.0;

        int srcCount = _viewModel.WindowsSources.Count;
        double sources = srcCount * (84.0 + 2.0);
        double separator = srcCount > 0 ? 12.0 : 0.0;
        const double master = 118.0;   // master strip + its left margin
        const double chrome = 72.0;     // pane margins + window border + scrollbar slack

        double needed = strips + sources + separator + master + chrome;

        var wa = SystemParameters.WorkArea;
        double target = Math.Max(MinWidth, Math.Min(needed, wa.Width));
        if (Math.Abs(target - Width) > 1.0) Width = target;

        if (Left + Width > wa.Right) Left = Math.Max(wa.Left, wa.Right - Width);
        if (Left < wa.Left) Left = wa.Left;
    }

    // ---- System-tray (notification area) support ----
    // Minimize and Close both hide the window to the tray; the app keeps running. Exit is only from the
    // tray menu, which does a real Close() so OnWindowClosed disposes the view model and frees MIDI ports.
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _forceExit;
    private bool _trayHintShown;

    // Lets external tools (build_v2.cmd, the installer) ask a tray-resident panel to really exit, since a
    // graceful taskkill now only hides it to the tray. They set this named event; we exit when it fires.
    private const string QuitSignalName = "US16x08_Panel_QuitSignal_v1";
    private System.Threading.EventWaitHandle? _quitSignal;
    private System.Threading.RegisteredWaitHandle? _quitReg;

    // A second launch of the app can't run (single-instance guard in App.OnStartup); instead it sets this
    // named event so this, the already-running instance, pops back to the foreground.
    private const string ShowSignalName = "US16x08_Panel_ShowSignal_v1";
    private System.Threading.EventWaitHandle? _showSignal;
    private System.Threading.RegisteredWaitHandle? _showReg;

    /// <summary>Called once at startup in normal mode (never in --self-test, which exits via Shutdown).</summary>
    public void EnableTrayIcon()
    {
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "TASCAM US-16x08 // DSP & MIDI Console",
            Icon = LoadTrayIcon(),
            Visible = true,
        };

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open Console", null, (_, _) => RestoreFromTray());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitFromTray());
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        StateChanged += OnStateChangedForTray;
        Closing += OnClosingForTray;

        try
        {
            _quitSignal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, QuitSignalName);
            _quitReg = System.Threading.ThreadPool.RegisterWaitForSingleObject(
                _quitSignal,
                (_, _) => Dispatcher.BeginInvoke(new Action(ExitFromTray)),
                null, -1, executeOnlyOnce: true);
        }
        catch { /* named-event unavailable; taskkill fallback still works */ }

        try
        {
            _showSignal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, ShowSignalName);
            _showReg = System.Threading.ThreadPool.RegisterWaitForSingleObject(
                _showSignal,
                (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray)),
                null, -1, executeOnlyOnce: false);
        }
        catch { /* named-event unavailable; a second launch just won't be able to refocus us */ }
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/US16x08_Panel.ico"));
            if (info != null)
                using (info.Stream)
                    return new System.Drawing.Icon(info.Stream, new System.Drawing.Size(16, 16));
        }
        catch { }
        try { return System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? "") ?? System.Drawing.SystemIcons.Application; }
        catch { return System.Drawing.SystemIcons.Application; }
    }

    private void OnStateChangedForTray(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
            HideToTray();
    }

    private void OnClosingForTray(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceExit) return;   // real exit chosen from the tray menu
        e.Cancel = true;
        HideToTray();
    }

    private void HideToTray()
    {
        Hide();                   // a hidden window has no taskbar button
        if (!_trayHintShown && _trayIcon != null)
        {
            _trayHintShown = true;
            _trayIcon.ShowBalloonTip(3000, "US-16x08 Console",
                "Still running here. Double-click to reopen, or right-click for Exit.",
                System.Windows.Forms.ToolTipIcon.Info);
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false;   // pull to the foreground
    }

    private void ExitFromTray()
    {
        _forceExit = true;
        Close();   // OnClosingForTray allows it; OnWindowClosed disposes the view model
    }

    private void OnTrackStripMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TrackChannelModel track)
        {
            _viewModel.SelectedTrack = track;
        }
    }

    // Collapse this channel to a thin strip (per-channel hide).
    private void OnCollapseTrackClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TrackChannelModel track)
            track.IsCollapsed = true;
        e.Handled = true;   // don't also select via the strip's MouseLeftButtonDown
    }

    // Click a collapsed thin strip to expand it back (and select it).
    private void OnExpandTrackClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TrackChannelModel track)
        {
            track.IsCollapsed = false;
            _viewModel.SelectedTrack = track;
        }
        e.Handled = true;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _quitReg?.Unregister(null);
        _quitSignal?.Dispose();
        _showReg?.Unregister(null);
        _showSignal?.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _viewModel.Dispose();
    }
}
