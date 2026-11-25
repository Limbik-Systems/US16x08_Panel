using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using US16x08_AbletonPanel.ViewModels;

namespace US16x08_AbletonPanel;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, exArgs) =>
        {
            exArgs.Handled = true;
        };
        Exit += (_, _) =>
        {
            if (MainWindow?.DataContext is MainViewModel vm)
                vm.Dispose();
            ReleaseSingleInstance();
        };

        base.OnStartup(e);

        bool isSelfTest = e.Args.Contains("--self-test");

        // Single-instance guard (normal mode only; --self-test is a transient run that exits via Shutdown).
        // If another panel is already running, ask it to come to the foreground and exit, so two instances
        // never fight over the exclusive USB DSP handle (which left the second instance unable to connect).
        if (!isSelfTest && !TryAcquireSingleInstance())
        {
            SignalExistingInstanceToShow();
            Shutdown(0);
            return;
        }

        try
        {
            var win = new MainWindow();
            MainWindow = win;
            win.Show();
            win.Activate();

            if (isSelfTest)
            {
                string outDir = e.Args.Length > 1 ? e.Args[1] : AppDomain.CurrentDomain.BaseDirectory;
                Directory.CreateDirectory(outDir);

                await Task.Delay(550);
                CaptureWindowToPng(win, Path.Combine(outDir, "ableton_mixer_tab0.png"));

                if (win.DataContext is MainViewModel vm)
                {
                    vm.ActiveTabIndex = 1;
                    await Task.Delay(200);
                    CaptureWindowToPng(win, Path.Combine(outDir, "ableton_routing_tab1.png"));

                    vm.ActiveTabIndex = 2;
                    await Task.Delay(250);
                    CaptureWindowToPng(win, Path.Combine(outDir, "ableton_midi_tab2.png"));

                    vm.ActiveTabIndex = 3;
                    await Task.Delay(200);
                    CaptureWindowToPng(win, Path.Combine(outDir, "ableton_inspector_tab3.png"));

                    vm.ActiveTabIndex = 4;
                    await Task.Delay(250);
                    CaptureWindowToPng(win, Path.Combine(outDir, "ableton_control_tab4.png"));

                    vm.ActiveTabIndex = 0;
                    await Task.Delay(650);
                    CaptureWindowToPng(win, Path.Combine(outDir, "ableton_mixer_tab0_sources.png"));
                    vm.Dispose();
                }

                Console.WriteLine("SELF_TEST_OK");
                Shutdown(0);
            }
            else
            {
                win.EnableTrayIcon();
            }
        }
        catch (Exception ex)
        {
            if (e.Args.Contains("--self-test"))
            {
                Console.WriteLine("SELF_TEST_ERR: " + ex);
                Shutdown(1);
            }
            else
            {
                MessageBox.Show("Startup error:\n" + ex, "TASCAM US-16x08 Console Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    // ---- Single-instance guard ----
    private const string SingleInstanceMutexName = "US16x08_Panel_SingleInstance_v1";
    private const string ShowSignalName = "US16x08_Panel_ShowSignal_v1";
    private static System.Threading.Mutex? _singleInstanceMutex;

    // True if we are the first/only instance. Holds the mutex for the process lifetime (static field).
    private static bool TryAcquireSingleInstance()
    {
        try
        {
            _singleInstanceMutex = new System.Threading.Mutex(true, SingleInstanceMutexName, out bool createdNew);
            return createdNew;
        }
        catch
        {
            return true;   // if the named mutex can't be created, don't block startup
        }
    }

    // Ask the already-running instance (which listens on this event in EnableTrayIcon) to pop to the front.
    private static void SignalExistingInstanceToShow()
    {
        try
        {
            if (System.Threading.EventWaitHandle.TryOpenExisting(ShowSignalName, out var ev))
            {
                ev.Set();
                ev.Dispose();
            }
        }
        catch { }
    }

    private static void ReleaseSingleInstance()
    {
        try { _singleInstanceMutex?.Dispose(); } catch { }
        _singleInstanceMutex = null;
    }

    private static void CaptureWindowToPng(Window win, string path)
    {
        win.UpdateLayout();
        int w = Math.Max(800, (int)win.ActualWidth);
        int h = Math.Max(600, (int)win.ActualHeight);

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(win);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }
}
