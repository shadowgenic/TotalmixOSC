using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DCommon;
using Vortice.Mathematics;
using Vortice;
using D2DFactory = Vortice.Direct2D1.ID2D1Factory;
using DWriteFactory = Vortice.DirectWrite.IDWriteFactory;
using DrawTarget = Vortice.Direct2D1.ID2D1HwndRenderTarget;
using SceneTarget = Vortice.Direct2D1.ID2D1BitmapRenderTarget;
using RenderTarget = Vortice.Direct2D1.ID2D1RenderTarget;

namespace TotalmixOSC;

internal sealed class MainWindow : Window
{
    private const uint NIM_ADD = 0, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const int WM_TRAY_ICON = 0x8001, WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205;
    private const int WM_ACTIVATE_EXISTING = 0x8002, SW_RESTORE = 9;
    private const uint WM_GETICON = 0x007F, ICON_SMALL = 0;
    private const uint MF_STRING = 0x0000, TPM_RIGHTBUTTON = 0x0002, TPM_NONOTIFY = 0x0080, TPM_RETURNCMD = 0x0100;
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize; public IntPtr hWnd; public uint uID, uFlags, uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string windowName);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Direct2DHost.POINT point);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    private HwndSource source;
    private bool trayAdded, exiting, windowLoaded;
    private IntPtr trayIcon;
    private readonly bool startMinimizedOnLaunch;
    private readonly uint taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
    private DispatcherTimer trayRetryTimer;
    private int trayRetryCount;
    private readonly Direct2DHost drawingHost;

    public MainWindow(bool minimized)
    {
        StartupDiagnostics.Write($"MainWindow constructor; minimized argument={minimized}");
        Title = "TotalMix OSC Controller";
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(1480, Math.Max(320, workArea.Width * .94));
        Height = Math.Min(980, Math.Max(490, workArea.Height * .94));
        MinWidth = Math.Min(700, Width);
        MinHeight = Math.Min(520, Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = LoadIcon();
        drawingHost = new Direct2DHost(this);
        // Present the ordinary WPF shell before creating the native Direct2D child.
        // HwndHost.BuildWindowCore runs during visual-tree attachment and must not
        // block the first top-level window from becoming visible.
        var startupSurface = new Grid { Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(14, 17, 18)) };
        startupSurface.Children.Add(new TextBlock
        {
            Text = "Preparing mixer…",
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(150, 174, 176)),
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        Content = startupSurface;
        ContentRendered += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(AttachDrawingHost));
        bool startMinimized = minimized || drawingHost.StartMinimized;
        StartupDiagnostics.Write($"MainWindow content assigned; startMinimized={startMinimized}; tray={drawingHost.MinimizeToTray}");
        startMinimizedOnLaunch = startMinimized;
        // Keep a discoverable taskbar entry until Explorer confirms the tray icon.
        ShowInTaskbar = true;
        SourceInitialized += (_, _) =>
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            StartupDiagnostics.Write($"SourceInitialized; top-level HWND=0x{handle.ToInt64():X}");
            drawingHost.SetTopWindow(handle);
            source = HwndSource.FromHwnd(handle);
            source.AddHook(WindowHook);
            // Keep a taskbar entry until tray registration succeeds.
            if (startMinimizedOnLaunch) WindowState = System.Windows.WindowState.Minimized;
        };
        Loaded += (_, _) =>
        {
            windowLoaded = true;
            StartupDiagnostics.Write($"MainWindow Loaded; IsVisible={IsVisible}; WindowState={WindowState}; tray={drawingHost.MinimizeToTray}");
            if (startMinimizedOnLaunch)
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(AttachDrawingHost));
            if (!drawingHost.MinimizeToTray) return;
            // Tray residency is independent of whether the window starts minimized.
            if (AddTrayIcon())
            {
                if (WindowState == System.Windows.WindowState.Minimized)
                {
                    ShowInTaskbar = false;
                    Hide();
                }
            }
            else RetryTrayRegistration();
        };
        StateChanged += (_, _) =>
        {
            if (windowLoaded && !exiting && drawingHost.MinimizeToTray && WindowState == System.Windows.WindowState.Minimized)
                MinimizeWindowToTray();
        };
        Closing += (_, e) =>
        {
            if (!exiting && drawingHost.MinimizeToTray)
            {
                if (AddTrayIcon())
                {
                    e.Cancel = true;
                    ShowInTaskbar = false;
                    Hide();
                }
                else
                {
                    e.Cancel = true;
                    ShowInTaskbar = true;
                    Show();
                    WindowState = System.Windows.WindowState.Normal;
                    Activate();
                    drawingHost.AddLog("Windows did not accept the tray icon; the main window stayed open.");
                }
            }
            else RemoveTrayIcon();
        };
        Closed += (_, _) => drawingHost.Cleanup();
    }

    private void AttachDrawingHost()
    {
        if (ReferenceEquals(Content, drawingHost)) return;
        StartupDiagnostics.Write("Attach Direct2D HwndHost after shell presentation");
        Content = drawingHost;
    }

    internal static void ActivateExistingInstance()
    {
        const uint smtoAbortIfHung = 0x0002;
        IntPtr handle = IntPtr.Zero;
        for (int attempt = 0; attempt < 50 && handle == IntPtr.Zero; attempt++)
        {
            handle = FindWindow(null, "TotalMix OSC Controller");
            if (handle == IntPtr.Zero) Thread.Sleep(100);
        }
        if (handle == IntPtr.Zero) return;
        SendMessageTimeout(handle, WM_ACTIVATE_EXISTING, IntPtr.Zero, IntPtr.Zero, smtoAbortIfHung, 1500, out _);
        ShowWindow(handle, SW_RESTORE);
        SetForegroundWindow(handle);
    }

    private bool AddTrayIcon()
    {
        if (trayAdded) return true;
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (trayIcon == IntPtr.Zero)
        {
            IntPtr windowIcon = SendMessage(handle, WM_GETICON, (IntPtr)ICON_SMALL, IntPtr.Zero);
            trayIcon = windowIcon == IntPtr.Zero ? IntPtr.Zero : CopyIcon(windowIcon);
        }
        // Never hand Explorer a null icon: Shell_NotifyIcon can accept an unusable
        // entry, after which the startup path would hide the only visible window.
        if (trayIcon == IntPtr.Zero) return false;
        var data = new NOTIFYICONDATA { cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = handle, uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP, uCallbackMessage = WM_TRAY_ICON,
            hIcon = trayIcon, szTip = "TotalMix OSC Controller" };
        trayAdded = Shell_NotifyIcon(NIM_ADD, ref data);
        if (!trayAdded && trayIcon != IntPtr.Zero) { DestroyIcon(trayIcon); trayIcon = IntPtr.Zero; }
        return trayAdded;
    }
    private void RetryTrayRegistration()
    {
        if (trayRetryTimer == null)
        {
            trayRetryTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            trayRetryTimer.Tick += (_, _) =>
            {
                if (AddTrayIcon())
                {
                    trayRetryTimer.Stop(); trayRetryCount = 0;
                    if (drawingHost.MinimizeToTray && WindowState == System.Windows.WindowState.Minimized)
                    { ShowInTaskbar = false; Hide(); }
                    return;
                }
                if (++trayRetryCount >= 5)
                {
                    trayRetryTimer.Stop();
                    ShowInTaskbar = true;
                    Opacity = 1;
                    Show();
                    WindowState = System.Windows.WindowState.Normal;
                    Activate();
                    drawingHost.AddLog("Windows did not accept the tray icon; the main window was opened instead.");
                }
            };
        }
        trayRetryCount = 0;
        trayRetryTimer.Start();
    }
    private void RemoveTrayIcon()
    {
        if (!trayAdded) return;
        var data = new NOTIFYICONDATA { cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = new WindowInteropHelper(this).Handle, uID = 1 };
        Shell_NotifyIcon(NIM_DELETE, ref data); trayAdded = false;
        if (trayIcon != IntPtr.Zero) { DestroyIcon(trayIcon); trayIcon = IntPtr.Zero; }
    }
    private void MinimizeWindowToTray()
    {
        if (AddTrayIcon())
        {
            ShowInTaskbar = false;
            Hide();
        }
        else
        {
            ShowInTaskbar = true;
            RetryTrayRegistration();
        }
    }
    private IntPtr WindowHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)message == taskbarCreatedMessage)
        {
            trayAdded = false;
            if (drawingHost.MinimizeToTray || WindowState == System.Windows.WindowState.Minimized)
            {
                ShowInTaskbar = true;
                RetryTrayRegistration();
            }
            return IntPtr.Zero;
        }
        if (message == WM_ACTIVATE_EXISTING)
        {
            RestoreWindow(); handled = true; return IntPtr.Zero;
        }
        if (message == WM_TRAY_ICON)
        {
            int eventId = unchecked((int)(long)lParam) & 0xffff;
            if (eventId == WM_LBUTTONDBLCLK) { RestoreWindow(); handled = true; }
            else if (eventId == WM_RBUTTONUP)
            {
                GetCursorPos(out var point);
                ShowTrayMenu(point.x, point.y);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }
    private void ShowTrayMenu(int x, int y)
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenu(menu, MF_STRING, (UIntPtr)1, "Open TotalMix OSC Controller");
            AppendMenu(menu, MF_STRING, (UIntPtr)2, "Exit");
            IntPtr handle = new WindowInteropHelper(this).Handle;
            SetForegroundWindow(handle);
            uint command = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_NONOTIFY | TPM_RETURNCMD, x, y, handle, IntPtr.Zero);
            if (command == 1) RestoreWindow();
            else if (command == 2) { exiting = true; Close(); }
        }
        finally { DestroyMenu(menu); }
    }
    private void RestoreWindow()
    {
        trayRetryTimer?.Stop();
        if (drawingHost.MinimizeToTray)
        {
            if (!AddTrayIcon()) RetryTrayRegistration();
        }
        else RemoveTrayIcon();
        Opacity = 1; Show(); WindowState = System.Windows.WindowState.Normal; ShowInTaskbar = true; Activate();
    }
    internal void RestoreFromSecondInstance()
    {
        try { Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(RestoreWindow)); }
        catch (InvalidOperationException) { }
    }

    private static System.Windows.Media.Imaging.BitmapFrame LoadIcon()
    {
        var assembly = typeof(MainWindow).Assembly;
        using var stream = assembly.GetManifestResourceStream("TotalmixOSC.TotalmixOSC.ico");
        return stream == null ? null : System.Windows.Media.Imaging.BitmapFrame.Create(stream, System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
    }
}

/// <summary>One native Direct2D surface owns every visible control and label in the app.</summary>
internal sealed class Direct2DHost : HwndHost, IDisposable
{
    private static readonly string[] ControlRoomNames = ["mainout", "mainoutb", "phones1", "phones2", "phones3", "phones4", "cuechan", "externalin", "dimreduction", "recallvolume", "mainmono", "dim", "talkback", "linkab", "speakerb", "mutefx", "recall"];
    private const int ControlRoomLeftColumnRows = 10;
    private sealed record FaderRouteSnapshot(KeyValuePair<string, double>[] Routes, double PreviousMaximumDb);
    private readonly record struct SettingsLayout(
        float PanelX, float PanelY, float PanelWidth, float PanelHeight,
        float DeviceX, float DeviceY, float DeviceWidth, float DeviceHeight,
        float AppX, float AppY, float AppWidth, float AppHeight,
        float MidiX, float MidiY, float MidiWidth, float MidiHeight, bool Wide);
    private const int WM_SIZE = 0x0005, WM_PAINT = 0x000F, WM_ERASEBKGND = 0x0014;
    private const int WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203, WM_MOUSEMOVE = 0x0200, WM_MOUSEWHEEL = 0x020A, WM_RBUTTONDOWN = 0x0204;
    private const int WM_CHAR = 0x0102, WM_KEYDOWN = 0x0100;
    private const int WM_TIMER = 0x0113, WM_GETMINMAXINFO = 0x0024;
    private const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPSIBLINGS = 0x04000000;
    private const int CS_HREDRAW = 0x0002, CS_VREDRAW = 0x0001, CS_DBLCLKS = 0x0008;
    private const uint IDC_ARROW = 32512;
    private const int SW_SHOW = 5;
    private const float StripWidth = 104, MixerRowHeight = 312;
    private const float SettingsEditorWidth = 240, EqEditorWidth = 260, DynamicsEditorWidth = 240;
    private const float MixerRowsHeight = 3 * MixerRowHeight;
    private const float MixerStartY = 72;
    private const float LogY = MixerStartY + MixerRowsHeight;
    private const float LogExpandedHeight = 76, LogCollapsedHeight = 30;
    private const float DesignHeight = LogY + LogExpandedHeight;
    private float SceneHeight => LogY + (logCollapsed ? LogCollapsedHeight : LogExpandedHeight);
    // Right pane width is derived from the widest content row (three 83-unit FX cells),
    // two columns, the inter-column gap, and space for the vertical scrollbar.
    private const float KnobCellWidth = 83, KnobCellGap = 4, RightColumnGap = 8;
    private const float RightColumnRequiredWidth = 3 * KnobCellWidth + 2 * KnobCellGap + 20;
    private const float RightPaneInset = 8, RightScrollWidth = 10;
    private const float RightPaneWidth = 2 * RightColumnRequiredWidth + RightColumnGap + 24 + 2 * RightPaneInset;
    private const float RightPanelGap = 8, RightPanelBottomPadding = 12;
    private const float RightKnobGridTop = 58, RightCompactContentTop = 28;
    private const float ControlRoomContentTop = 28, ControlRoomRoutePitch = 24, ControlRoomLevelPitch = 58, ControlRoomTogglePitch = 44;
    private const float RightReverbHeight = RightKnobGridTop + 3 * 92 + 86 + RightPanelBottomPadding;
    private const float RightEchoHeight = RightKnobGridTop + 1 * 92 + 86 + RightPanelBottomPadding;
    private const float RightControlRoomOffset = RightReverbHeight + RightPanelGap;
    private const float RightControlRoomHeight = ControlRoomContentTop + 8 * ControlRoomRoutePitch + 2 * ControlRoomLevelPitch + RightPanelBottomPadding;
    private const float RightRecorderOffset = RightEchoHeight + RightPanelGap;
    private const float RightRecorderHeight = RightCompactContentTop + 22 + 2 + RightPanelBottomPadding;
    private const float RightSnapshotsOffset = RightRecorderOffset + RightRecorderHeight + RightPanelGap;
    private const float RightSnapshotsHeight = RightCompactContentTop + 7 * 26 + 20 + 2 + RightPanelBottomPadding;
    private const float RightGroupsOffset = RightSnapshotsOffset + RightSnapshotsHeight + RightPanelGap;
    private const float RightGroupsHeight = RightCompactContentTop + 146 + 20 + 2 + RightPanelBottomPadding;
    private const float RightContentHeight = RightGroupsOffset + RightGroupsHeight + 2;
    private float RightViewportHeight => MixerRowsHeight - 2 * RightPaneInset;
    private float RightScrollRange => Math.Max(0, RightContentHeight - RightViewportHeight);
    private const int TimerId = 1;
    private const int WM_APP = 0x8000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)] private struct PAINTSTRUCT { public IntPtr hdc; public int fErase; public RECT rcPaint; public int fRestore, fIncUpdate; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] internal struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr GetModuleHandle(string moduleName);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT paint);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT paint);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);
    [DllImport("user32.dll")] private static extern bool SetCapture(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern int GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint milliseconds, IntPtr callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, IntPtr id);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool GetClientRectForWindow(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT data);
    [StructLayout(LayoutKind.Sequential)] private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags, dwHoverTime; public IntPtr hwndTrack; }

    private static readonly ConcurrentDictionary<IntPtr, Direct2DHost> Hosts = new();
    private static readonly WndProcDelegate NativeProc = WindowProc;
    private static bool classRegistered;
    private static readonly object ClassLock = new();

    private readonly MainWindow owner;
    private readonly string settingsPath = Path.Combine(AppContext.BaseDirectory, "settings.json");
    private readonly JsonSerializerOptions jsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly AppSettings settings;
    private readonly string settingsLoadError;
    private readonly OscSender sender = new();
    private readonly Dictionary<int, OscReceiver> receivers = new();
    private readonly ConcurrentQueue<(DeviceProfile Profile, OscMessage Message)> incoming = new();
    private readonly ConcurrentQueue<MidiInput> midiIncoming = new();
    private readonly HashSet<string> midiButtonsDown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> midiFeedbackSent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> routeDb = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> channelNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> responding = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> loggedStatus = new(StringComparer.Ordinal);
    private Dictionary<string, MidiMap> mappingSnapshot;
    private readonly List<string> log = new();
    private readonly Dictionary<string, ID2D1SolidColorBrush> brushes = new(StringComparer.Ordinal);
    private readonly Dictionary<float, IDWriteTextFormat> formats = new();
    private readonly HashSet<string> unavailable = new(StringComparer.Ordinal);
    private readonly HashSet<string> routeReadbackWarnings = new(StringComparer.Ordinal);
    private readonly System.Windows.Threading.DispatcherTimer discoveryTimer;
    private readonly WinMmMidi midiInput = new();
    private readonly WinMmMidi midiOutput = new();
    private readonly List<WinMmMidi> midiInputs = new(), midiOutputs = new();
    private D2DFactory factory;
    private DWriteFactory writeFactory;
    private DrawTarget windowTarget;
    private SceneTarget sceneTarget;
    private Vortice.Direct2D1.ID2D1Bitmap sceneBitmap;
    private RenderTarget target;
    private IntPtr hwnd, topWindow;
    private DeviceProfile active;
    private DeviceProfile connectionPage;
    private bool channelEditorOpen;
    private bool controlRoomTalkPressed;
    private string channelEditorBus = "", channelEditorName = "", channelEditorView = "";
    private int channelEditorChannel = -1;
    private float ChannelEditorWidth => channelEditorView switch
    {
        "EQ" or "Room EQ" => EqEditorWidth,
        "Dynamics" => DynamicsEditorWidth,
        _ => SettingsEditorWidth
    };
    private string selectedTab = "";
    private string learnTarget = "";
    private bool learning, logCollapsed = true, dirty = true, dragging, draggingHorizontal, draggingVertical, settingsTab, connectionMenuOpen;
    private int connectionMenuOffset, controlRoomMenuOffset;
    private string controlRoomMenuName = "";
    private string editingField = "", editingText = "";
    private int dragBus = -1, dragChannel = -1;
    private string dragControl = "";
    private FaderRouteSnapshot dragFaderSnapshot;
    private float scale = 1, viewWidth, viewHeight, mixerWidth, rightScroll, logScroll;
    private int targetDpi = 96;
    private bool renderFailureLogged;
    private bool firstFramePresented;
    private bool awaitingInitialState;
    private readonly float[] horizontalScroll = new float[3];
    private float midiInputScroll, midiOutputScroll;
    private const int MidiSettingsVisibleRows = 10;
    private float dragOffset;
    private float dragStartY;
    private string dragKnobAddress = "";
    private double dragKnobStartValue;
    private double dragKnobMinimum, dragKnobMaximum = 1;
    private int statusChannelMaxIn = -1, statusChannelMaxPb = -1, statusChannelMaxOut = -1;
    private DateTime lastMixRefreshUtc = DateTime.MinValue;
    private string status = "Waiting for TotalMix OSC";
    // Graphite and smoked steel surfaces, with quiet teal states and a small amber focus color.
    private readonly Color4 bg = new(.035f, .043f, .048f, 1), panel = new(.078f, .092f, .10f, 1), strip = new(.135f, .153f, .16f, 1), head = new(.20f, .22f, .225f, 1), text = new(.91f, .92f, .90f, 1), muted = new(.50f, .59f, .61f, 1), accent = new(.91f, .49f, .20f, 1), on = new(.08f, .29f, .34f, 1), green = new(.28f, .69f, .44f, 1), orange = new(.92f, .36f, .18f, 1), black = new(.025f, .031f, .034f, 1);

    public Direct2DHost(MainWindow owner)
    {
        StartupDiagnostics.Write("Direct2DHost constructor begin");
        this.owner = owner;
        settings = LoadSettings(settingsPath, jsonOptions, out string loadError);
        settingsLoadError = loadError;
        StartupDiagnostics.Write($"Settings loaded from {settingsPath}; error={settingsLoadError}");
        AddLog(settingsLoadError.Length > 0 ? settingsLoadError : File.Exists(settingsPath)
            ? $"Settings loaded: {settingsPath}"
            : $"No settings file at {settingsPath}; defaults are active.");
        if (settings.Devices.Count == 0) settings.Devices.Add(new DeviceProfile());
        active = settings.Devices[0];
        connectionPage = active;
        selectedTab = active.Name;
        discoveryTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(700) };
        discoveryTimer.Tick += (_, _) => { discoveryTimer.Stop(); FinishDiscovery(); };
        // Let WPF present the already prepared Direct2D scene before opening MIDI
        // drivers and starting OSC discovery on the UI thread.
        Loaded += (_, _) =>
        {
            StartupDiagnostics.Write("HwndHost Loaded; schedule StartOsc");
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(StartOsc));
        };
        Unloaded += (_, _) => StopOsc();
    }

    public void SetTopWindow(IntPtr handle) => topWindow = handle;
    public bool StartMinimized => settings.StartMinimized;
    public bool MinimizeToTray => settings.MinimizeToTray;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        StartupDiagnostics.Write($"BuildWindowCore begin; parent=0x{hwndParent.Handle.ToInt64():X}");
        EnsureWindowClass();
        hwnd = CreateWindowEx(0, "TotalmixOSC.Direct2D.Scene", "", WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS, 0, 0, 1, 1,
            hwndParent.Handle, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("Could not create the Direct2D scene window.");
        StartupDiagnostics.Write($"BuildWindowCore created child HWND=0x{hwnd.ToInt64():X}");
        Hosts[hwnd] = this;
        SetTimer(hwnd, (IntPtr)TimerId, 33, IntPtr.Zero);
        return new HandleRef(this, hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd) { Cleanup(); }

    private static void EnsureWindowClass()
    {
        lock (ClassLock)
        {
            if (classRegistered) return;
            var wc = new WNDCLASSEX { cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(), style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(NativeProc), hInstance = GetModuleHandle(null),
                hCursor = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW), lpszClassName = "TotalmixOSC.Direct2D.Scene" };
            if (RegisterClassEx(ref wc) == 0) throw new InvalidOperationException("Could not register the Direct2D scene window.");
            classRegistered = true;
        }
    }

    private static IntPtr WindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (!Hosts.TryGetValue(window, out var host)) return DefWindowProc(window, message, wParam, lParam);
        switch (message)
        {
            case WM_ERASEBKGND: return (IntPtr)1;
            case WM_SIZE: host.ResizeTarget(); host.Invalidate(); return IntPtr.Zero;
            case WM_PAINT:
                BeginPaint(window, out var paint);
                try { host.Paint(); } finally { EndPaint(window, ref paint); }
                return IntPtr.Zero;
            case WM_TIMER:
                host.DrainOsc();
                if (host.dirty) host.Invalidate();
                return IntPtr.Zero;
            case WM_LBUTTONDOWN: host.PointerDown(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam)); SetCapture(window); return IntPtr.Zero;
            case WM_LBUTTONDBLCLK: host.PointerDown(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam), false, true); SetCapture(window); return IntPtr.Zero;
            case WM_RBUTTONDOWN: host.PointerDown(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam), true); SetCapture(window); return IntPtr.Zero;
            case WM_MOUSEMOVE: host.PointerMove(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam)); return IntPtr.Zero;
            case WM_LBUTTONUP: host.PointerUp(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam)); ReleaseCapture(); return IntPtr.Zero;
            case 0x0205: host.PointerUp(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam)); ReleaseCapture(); return IntPtr.Zero;
            case WM_MOUSEWHEEL: host.Wheel(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam), GET_WHEEL_DELTA_WPARAM(wParam)); return IntPtr.Zero;
            case WM_CHAR: host.HandleChar((char)wParam); return IntPtr.Zero;
            case WM_KEYDOWN:
                if ((int)wParam == 0x0d) host.CommitField();
                else if ((int)wParam == 0x1b) { if (host.connectionMenuOpen) host.connectionMenuOpen = false; else if (host.controlRoomMenuName.Length > 0) host.controlRoomMenuName = ""; else { host.editingField = ""; host.editingText = ""; } host.Invalidate(); }
                else if ((int)wParam == 0x71) host.BeginRenameActivePage(); // F2
                return IntPtr.Zero;
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    private static int GET_X_LPARAM(IntPtr lParam) => unchecked((short)((long)lParam & 0xffff));
    private static int GET_Y_LPARAM(IntPtr lParam) => unchecked((short)(((long)lParam >> 16) & 0xffff));
    private static int GET_WHEEL_DELTA_WPARAM(IntPtr wParam) => unchecked((short)(((long)wParam >> 16) & 0xffff));

    private void CreateTarget()
    {
        if (windowTarget != null || hwnd == IntPtr.Zero) return;
        StartupDiagnostics.Write("CreateTarget begin");
        factory ??= D2D1.D2D1CreateFactory<D2DFactory>(Vortice.Direct2D1.FactoryType.SingleThreaded, DebugLevel.None);
        writeFactory ??= DWrite.DWriteCreateFactory<DWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
        GetClientRect(hwnd, out var rc);
        int width = Math.Max(1, rc.right - rc.left), height = Math.Max(1, rc.bottom - rc.top);
        var props = new RenderTargetProperties(RenderTargetType.Hardware,
            new PixelFormat(Vortice.DXGI.Format.Unknown, AlphaMode.Premultiplied), 0, 0, RenderTargetUsage.None, FeatureLevel.Default);
        var hwndProps = new HwndRenderTargetProperties { Hwnd = hwnd, PixelSize = new SizeI(width, height), PresentOptions = PresentOptions.None };
        windowTarget = factory.CreateHwndRenderTarget(props, hwndProps);
        StartupDiagnostics.Write("CreateTarget hardware render target created");
        targetDpi = Math.Max(96, GetDpiForWindow(hwnd));
        windowTarget.SetDpi(targetDpi, targetDpi);
        windowTarget.AntialiasMode = AntialiasMode.PerPrimitive;
        windowTarget.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Cleartype;
        foreach (var pair in brushes) pair.Value.Dispose();
        brushes.Clear();
        foreach (var format in formats.Values) format.Dispose();
        formats.Clear();
    }

    private void ResizeTarget()
    {
        if (hwnd == IntPtr.Zero) return;
        GetClientRect(hwnd, out var rc);
        int width = Math.Max(1, rc.right - rc.left), height = Math.Max(1, rc.bottom - rc.top);
        try { windowTarget?.Resize(new SizeI(width, height)); }
        catch { ReleaseTarget(); }
        ReleaseSceneTarget();
        dirty = true;
    }

    private void Paint()
    {
        if (hwnd == IntPtr.Zero) return;
        if (!firstFramePresented) StartupDiagnostics.Write("First Direct2D WM_PAINT entered");
        try
        {
            CreateTarget();
            GetClientRect(hwnd, out var rc);
            int dpi = Math.Max(96, GetDpiForWindow(hwnd));
            if (dpi != targetDpi)
            {
                targetDpi = dpi;
                windowTarget.SetDpi(dpi, dpi);
                ReleaseSceneTarget();
                dirty = true;
            }
            float pixelDip = 96f / dpi;
            viewWidth = Math.Max(1, (rc.right - rc.left) * pixelDip);
            viewHeight = Math.Max(1, (rc.bottom - rc.top) * pixelDip);
            float sceneHeight = SceneHeight;
            scale = Math.Clamp(viewHeight / sceneHeight, .42f, 1f);
            owner.MinWidth = (RightPaneWidth + StripWidth + 16) * scale + 20;
            owner.MinHeight = sceneHeight * .42f + 36;
            mixerWidth = Math.Max(StripWidth, viewWidth / scale - RightPaneWidth - 16);
            ClampScrollOffsets();

            float sceneWidth = Math.Max(1, viewWidth / scale);
            if (sceneTarget == null || Math.Abs(sceneWidth - sceneTargetSize) > .5f || Math.Abs(sceneHeight - sceneTargetHeight) > .5f)
            {
                dirty = true;
                CreateSceneTarget(sceneWidth, sceneHeight);
            }
            if (dirty) RenderSceneBitmap();

            if (sceneBitmap == null || sceneBitmap.NativePointer == IntPtr.Zero) throw new InvalidOperationException("Direct2D scene target did not return a live bitmap.");
            windowTarget.BeginDraw();
            windowTarget.Clear(bg);
            windowTarget.Transform = System.Numerics.Matrix3x2.CreateScale(scale);
            windowTarget.DrawBitmap(sceneBitmap, 1f, BitmapInterpolationMode.Linear);
            var result = windowTarget.EndDraw();
            if (result.Failure) throw new InvalidOperationException($"Direct2D present failed: {result.Code}");
            if (!firstFramePresented)
            {
                firstFramePresented = true;
                StartupDiagnostics.Write("First Direct2D frame presented successfully");
            }
        }
        catch (Exception ex)
        {
            ReportRenderFailure($"Direct2D render failed: {ex}");
            ReleaseTarget(); dirty = true;
        }
    }

    private float sceneTargetSize, sceneTargetHeight;

    private void CreateSceneTarget(float sceneWidth, float sceneHeight)
    {
        ReleaseSceneTarget();
        int pixelWidth = Math.Max(1, (int)MathF.Ceiling(sceneWidth * targetDpi / 96f));
        int pixelHeight = Math.Max(1, (int)MathF.Ceiling(sceneHeight * targetDpi / 96f));
        sceneTarget = windowTarget.CreateCompatibleRenderTarget(new SizeI(pixelWidth, pixelHeight));
        sceneTarget.SetDpi(targetDpi, targetDpi);
        sceneTarget.AntialiasMode = AntialiasMode.PerPrimitive;
        sceneTarget.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Cleartype;
        sceneBitmap = sceneTarget.Bitmap;
        if (sceneBitmap == null || sceneBitmap.NativePointer == IntPtr.Zero) throw new InvalidOperationException("Direct2D scene target did not return its bitmap.");
        sceneTargetSize = sceneWidth;
        sceneTargetHeight = sceneHeight;
        target = sceneTarget;
        DisposeDrawingResources();
    }

    private void RenderSceneBitmap()
    {
        target = sceneTarget;
        sceneTarget.BeginDraw();
        sceneTarget.Clear(bg);
        sceneTarget.Transform = System.Numerics.Matrix3x2.Identity;
        DrawScene();
        var result = sceneTarget.EndDraw();
        if (result.Failure) throw new InvalidOperationException($"Direct2D scene render failed: {result.Code}");
        dirty = false;
    }

    private void DisposeDrawingResources()
    {
        foreach (var brush in brushes.Values) brush.Dispose(); brushes.Clear();
        foreach (var format in formats.Values) format.Dispose(); formats.Clear();
    }

    private void ReleaseSceneTarget()
    {
        sceneBitmap?.Dispose(); sceneBitmap = null;
        sceneTarget?.Dispose(); sceneTarget = null;
        sceneTargetSize = 0;
        sceneTargetHeight = 0;
        target = null;
        DisposeDrawingResources();
    }

    private void ReportRenderFailure(string message)
    {
        if (renderFailureLogged) return;
        renderFailureLogged = true;
        StartupDiagnostics.Write(message);
        Console.Error.WriteLine(message);
    }

    private void DrawScene()
    {
        DrawTopBar();
        DrawTabs();
        if (settingsTab) DrawSettingsPage(); else DrawMixer();
        DrawLog();
    }

    private void DrawTopBar()
    {
        Fill(0, 0, viewWidth / scale, 38, bg);
        Fill(0, 36, viewWidth / scale, 2, accent);
        Button(8, 5, 120, 28, learning ? "Stop Learn" : "MIDI Learn", learning, true, 11);
        if (learning || mappingSnapshot != null)
        {
            Button(136, 5, 88, 28, "Apply", false, false, 11);
            Button(232, 5, 88, 28, "Cancel", false, false, 11);
        }
        string label = learning && learnTarget.Length > 0 ? $"Move a MIDI control for {learnTarget}" : learning ? "Click a control to assign MIDI Learn." : mappingSnapshot != null ? "Review and apply MIDI assignments." : "";
        Text(label, learning ? 332 : 140, 5, Math.Max(100, viewWidth / scale - (learning ? 344 : 152)), 28, 12, muted);
    }

    private void DrawTabs()
    {
        float width = viewWidth / scale;
        Fill(0, 38, width, 34, bg);
        Line(0, 71, width, 71, new(.28f, .32f, .32f, 1), 1);
        float x = 5;
        foreach (var device in settings.Devices)
        {
            float tw = Math.Clamp(TextWidth(device.Name, 13) + 28, 112, 190);
            string label = editingField == "deviceName" && ReferenceEquals(device, active) ? editingText : device.Name;
            Button(x, 41, tw, 29, label, !settingsTab && ReferenceEquals(device, active), false);
            if (editingField == "deviceName" && ReferenceEquals(device, active)) Stroke(x + 2, 43, tw - 4, 25, accent, 2);
            x += tw + 2;
        }
        float settingsWidth = 126;
        Button(x, 41, settingsWidth, 29, "Settings", settingsTab, false);
        float actionsX = Math.Max(x + settingsWidth + 4, width - 78);
        Button(actionsX, 41, 34, 29, "+", false, false);
        Button(actionsX + 36, 41, 34, 29, "−", false, false);
    }

    private void DrawMixer()
    {
        for (int bus = 0; bus < 3; bus++)
        {
            float y = MixerStartY + bus * MixerRowHeight;
            DrawBus(bus, y);
        }
        float rightX = mixerWidth + 8;
        DrawRightPane(rightX, MixerStartY, RightPaneWidth, MixerRowsHeight);
    }

    private void DrawBus(int bus, float y)
    {
        string[] buses = ["input", "playback", "output"];
        string[] titles = ["HARDWARE INPUTS", "SOFTWARE PLAYBACK", "HARDWARE OUTPUTS"];
        var channels = VisibleChannels(bus);
        int editorSlot = channelEditorOpen && channelEditorBus == buses[bus] ? channels.IndexOf(channelEditorChannel) : -1;
        float w = mixerWidth;
        Fill(8, y, w, MixerRowHeight - 8, panel);
        Stroke(8, y, w, MixerRowHeight - 8, new(.26f, .31f, .32f, 1));
        Fill(9, y + 1, w - 2, 23, new(.13f, .15f, .155f, 1));
        Text(titles[bus], 16, y + 2, w - 32, 22, 12, muted, false, true);
        Line(16, y + 23, w, y + 23, new(.29f, .34f, .34f, 1), 1);
        float top = y + 24, stripHeight = 266;
        target.PushAxisAlignedClip(new RawRectF(12, top, 12 + w - 8, top + stripHeight), AntialiasMode.Aliased);
        for (int slot = 0; slot < channels.Count; slot++)
        {
            int channel = channels[slot];
            float x = 16 + slot * StripWidth + (editorSlot >= 0 && slot > editorSlot ? ChannelEditorWidth : 0) - horizontalScroll[bus];
            if (x + StripWidth >= 12 && x <= w + 12)
                DrawChannel(buses[bus], channel, x, top + 3, StripWidth - 5, stripHeight - 8);
            if (slot == editorSlot)
            {
                float editorX = x + StripWidth;
                if (editorX + ChannelEditorWidth >= 12 && editorX <= w + 12)
                    DrawChannelEditor(editorX, top + 3, ChannelEditorWidth, stripHeight - 8);
            }
        }
        target.PopAxisAlignedClip();
        float contentWidth = channels.Count * StripWidth + (editorSlot >= 0 ? ChannelEditorWidth : 0);
        DrawHorizontalBar(12, y + MixerRowHeight - 25, w - 8, 13, bus, contentWidth, horizontalScroll[bus]);
    }

    private List<int> VisibleChannels(int bus)
    {
        string name = bus == 0 ? "input" : bus == 1 ? "playback" : "output";
        int count = bus == 0 ? active.Inputs : bus == 1 ? active.Playback : active.Outputs;
        var channels = new List<int>(count);
        for (int channel = 0; channel < count; channel++)
        {
            if (unavailable.Contains($"{name}|{channel}")) continue;
            // TotalMix exposes a stereo strip as an even channel with its right partner
            // marked stereo; the partner has no independent strip and must not be shown.
            if (channel > 0 && Bool($"/{name}/{channel - 1}/stereo")) continue;
            channels.Add(channel);
        }
        return channels;
    }

    private void DrawChannel(string bus, int channel, float x, float y, float width, float height)
    {
        string key = ChannelKey(bus, channel);
        Fill(x, y, width, height, strip);
        Fill(x + 1, y + 1, width - 2, 1, new(.42f, .46f, .45f, 1));
        Fill(x + 1, y + 2, 2, height - 4, new(.22f, .25f, .255f, 1));
        Fill(x + width - 3, y + 2, 2, height - 4, new(.075f, .088f, .092f, 1));
        Stroke(x, y, width, height, new(.30f, .35f, .36f, 1));
        string title = channelNames.GetValueOrDefault($"/{bus}/{channel}/name", $"{bus} {channel + 1}");
        Button(x + 4, y + 4, width - 8, 22, title, false, false, 11);
        double pan = Num($"/{bus}/{channel}/balpan", 0);
        DrawPan(x + (width - 34) / 2, y + 29, 34, pan, IsMapped(bus, channel, "balpan"));
        bool mute = Bool($"/{bus}/{channel}/mute"), solo = Bool($"/{bus}/{channel}/solo");
        float msWidth = 30, msGap = 8, msX = x + (width - 2 * msWidth - msGap) / 2;
        Button(msX, y + 66, msWidth, 23, "M", mute, IsMapped(bus, channel, "mute"), 12);
        Button(msX + msWidth + msGap, y + 66, msWidth, 23, "S", solo, IsMapped(bus, channel, "solo"), 12);
        float faderTop = y + 92, faderBottom = y + height - 32, faderX = x + 29;
        Fill(faderX - 5, faderTop - 1, 10, faderBottom - faderTop + 2, black);
        Line(faderX - 2, faderTop, faderX - 2, faderBottom, new(.16f, .18f, .18f, 1), 1);
        Line(faderX + 2, faderTop, faderX + 2, faderBottom, new(.055f, .063f, .064f, 1), 1);
        for (int tickDb = -60; tickDb <= 0; tickDb += 20)
        {
            float ty = FaderY(Num($"/{bus}/{channel}/volume", 0), faderTop, faderBottom);
            if (tickDb == 0) ty = FaderY(0, faderTop, faderBottom); else ty = FaderY(tickDb, faderTop, faderBottom);
            Line(faderX + 7, ty, faderX + 18, ty, tickDb == 0 ? accent : muted, tickDb == 0 ? 1.4f : 1);
            if (tickDb is -60 or -20 or 0) Text(tickDb.ToString(), faderX + 11, ty - 7, 20, 14, 8, muted);
        }
        double db = ChannelDb(bus, channel);
        float thumbY = FaderY(db, faderTop, faderBottom);
        // Layered metal cap: dark shadow, bright top lip, brushed center, and lower bevel.
        Fill(faderX - 13, thumbY - 7, 27, 15, black);
        Fill(faderX - 12, thumbY - 6, 25, 12, new(.43f, .49f, .49f, 1));
        Fill(faderX - 11, thumbY - 5, 23, 3, new(.78f, .82f, .80f, 1));
        Fill(faderX - 11, thumbY - 2, 23, 5, new(.60f, .66f, .65f, 1));
        Line(faderX - 10, thumbY + 3, faderX + 10, thumbY + 3, new(.37f, .42f, .42f, 1), 1);
        Stroke(faderX - 12, thumbY - 6, 25, 12, new(.025f, .03f, .031f, 1));
        if (IsMapped(bus, channel, "faderlin")) Stroke(faderX - 18, faderTop - 4, 36, faderBottom - faderTop + 8, green, 3);
        float buttonsX = x + width - 39;
        bool editorSelected = channelEditorOpen && channelEditorBus == bus && channelEditorChannel == channel;
        Button(buttonsX, faderTop + 1, 25, 25, "⚙", editorSelected && channelEditorView == "Settings", IsMapped(bus, channel, "details"), 11);
        if (bus != "playback")
        {
            Button(buttonsX, faderTop + 31, 25, 25, "EQ", editorSelected && (channelEditorView is "EQ" or "Room EQ"), IsMapped(bus, channel, "eq"), 9);
            Button(buttonsX, faderTop + 61, 25, 25, "D", editorSelected && channelEditorView == "Dynamics", IsMapped(bus, channel, "dynamics"), 10);
        }
        Fill(x + 5, y + height - 24, width - 10, 20, new(.105f, .12f, .12f, 1));
        Text(FaderDbText(db), x + 5, y + height - 24, width - 10, 20, 11, text, true, true);
        string meterAddress = $"/level/{bus}/{channel}";
        bool meterLearned = IsMapped(bus, channel, "meter");
        bool meterSelected = learning && learnTarget == $"{bus}:{channel}:meter";
        if (meterLearned || meterSelected)
            Stroke(x + 9, faderTop - 3, 12, faderBottom - faderTop + 6, meterSelected ? accent : green, 2);
        if (settings.MeterDisplay && values.TryGetValue(meterAddress, out var meterValue))
        {
            double meterDb = Convert.ToDouble(meterValue, System.Globalization.CultureInfo.InvariantCulture);
            float meterHeight = (float)(Math.Clamp((meterDb + 60d) / 60d, 0, 1) * (faderBottom - faderTop));
            Fill(x + 12, faderBottom - meterHeight, 6, meterHeight, meterLearned ? accent : green);
        }
    }

    private void DrawPan(float x, float y, float size, double value, bool learned)
    {
        float cx = x + size / 2, cy = y + size / 2, r = size / 2 - 3;
        const double start = Math.PI * .75, sweep = Math.PI * 1.5;
        double normalized = (Math.Clamp(value, -1d, 1d) + 1) / 2;
        if (learned) DrawArc(cx, cy, r + 3, start, sweep, green, 2.4f);
        // Pan uses a stopped 7-to-5 o'clock arc, leaving a clear opening below.
        DrawArc(cx, cy, r, start, sweep, black, 4.2f);
        DrawArc(cx, cy, r, start, sweep, new(.55f, .62f, .62f, 1), 1.4f);
        foreach (double tick in new[] { 0d, .5d, 1d })
        {
            double tickAngle = start + sweep * tick;
            float ix = cx + (float)Math.Cos(tickAngle) * (r - 3), iy = cy + (float)Math.Sin(tickAngle) * (r - 3);
            float ox = cx + (float)Math.Cos(tickAngle) * (r + 2), oy = cy + (float)Math.Sin(tickAngle) * (r + 2);
            Line(ix, iy, ox, oy, tick == .5 ? text : muted, tick == .5 ? 1.3f : 1);
        }
        double angle = start + sweep * normalized;
        var end = new System.Numerics.Vector2(cx + (float)Math.Cos(angle) * r, cy + (float)Math.Sin(angle) * r);
        target.FillEllipse(new Ellipse(end, 2.2f, 2.2f), Brush(accent));
        string label = Math.Abs(value) < .005 ? "C" : $"{(value < 0 ? "L" : "R")}{Math.Round(Math.Abs(value) * 100):0}";
        Text(label, x, y + 10, size, 18, 10, text, true, true);
    }

    private void DrawHorizontalBar(float x, float y, float width, float height, int bus, float contentWidth, float offset)
    {
        Fill(x, y, width, height, black);
        float thumb = Math.Max(36, width * width / Math.Max(width, contentWidth));
        float range = Math.Max(1, contentWidth - width);
        float tx = x + (width - thumb) * Math.Clamp(offset / range, 0, 1);
        Fill(tx, y + 2, thumb, height - 4, new(.39f, .47f, .47f, 1));
        Line(tx + 2, y + 3, tx + thumb - 2, y + 3, new(.63f, .68f, .66f, 1), 1);
    }

    private void DrawRightPane(float x, float y, float width, float height)
    {
        target.PushAxisAlignedClip(new RawRectF(x, y, x + width, y + height), AntialiasMode.Aliased);
        Fill(x, y, width, height, panel);
        // Inset cards so their frames and headings have breathing room from the pane edges.
        float paneX = x + RightPaneInset;
        float contentY = y + RightPaneInset - rightScroll;
        float paneContentWidth = width - 2 * RightPaneInset - 24;
        target.PushAxisAlignedClip(new RawRectF(paneX, y + RightPaneInset, x + width - RightPaneInset - RightScrollWidth - 6, y + height - RightPaneInset), AntialiasMode.Aliased);
        float gap = RightColumnGap, cellW = (paneContentWidth - gap) / 2;
        GroupBox(paneX, contentY, cellW, RightReverbHeight, "Reverb");
        Button(paneX + 10, contentY + 28, 68, 22, "Enable", Bool("/reverb/enable"), false, 10);
        DrawKnobGrid(paneX + 10, contentY + RightKnobGridTop, cellW - 20, ["predelay", "roomscale", "lowcut", "highcut", "attack", "hold", "release", "time", "highdamp", "smooth", "volume", "width"]);
        float fxEchoX = paneX + cellW + gap;
        GroupBox(fxEchoX, contentY, cellW, RightEchoHeight, "Echo");
        Button(fxEchoX + 10, contentY + 28, 68, 22, "Enable", Bool("/echo/enable"), false, 10);
        DrawKnobGrid(fxEchoX + 10, contentY + RightKnobGridTop, cellW - 20, ["delay", "feedback", "highcut", "width", "volume"]);
        float echoX = paneX + cellW + gap;

        GroupBox(paneX, contentY + RightControlRoomOffset, cellW, RightControlRoomHeight, "Control Room");
        DrawControlRoom(paneX + 10, contentY + RightControlRoomOffset + 28, cellW - 20);
        GroupBox(echoX, contentY + RightRecorderOffset, cellW, RightRecorderHeight, "DUREC recorder");
        DrawRecorder(echoX + 10, contentY + RightRecorderOffset + RightCompactContentTop, cellW - 20);
        GroupBox(echoX, contentY + RightSnapshotsOffset, cellW, RightSnapshotsHeight, "Snapshots");
        DrawSnapshots(echoX + 10, contentY + RightSnapshotsOffset + RightCompactContentTop, cellW - 20);
        GroupBox(echoX, contentY + RightGroupsOffset, cellW, RightGroupsHeight, "Groups");
        DrawGroups(echoX + 10, contentY + RightGroupsOffset + RightCompactContentTop, cellW - 20);
        DrawControlRoomRouteMenu(paneX, contentY, cellW);
        target.PopAxisAlignedClip();
        DrawVerticalScroll(x + width - RightPaneInset - RightScrollWidth, y + RightPaneInset, RightViewportHeight, RightContentHeight);
        target.PopAxisAlignedClip();
    }

    // Show one channel editor at a time, directly beside its channel strip.
    private void DrawChannelEditor(float x, float y, float width, float height)
    {
        string title = channelEditorView switch { "Room EQ" => "EQ · Room EQ", "EQ" => "EQ", "Dynamics" => "Dynamics", _ => "Settings" };
        GroupBox(x, y, width, height, title);
        if (channelEditorView == "EQ" || channelEditorView == "Room EQ")
            DrawChannelEq(x + 6, y + 23, width - 12, height - 29);
        else if (channelEditorView == "Dynamics")
            DrawChannelDynamics(x + 6, y + 23, width - 12, height - 29);
        else
            DrawChannelSettings(x + 6, y + 23, width - 12, height - 29);
    }

    private string ChannelAddress(string parameter) => $"/{channelEditorBus}/{channelEditorChannel}/{parameter}";

    private string[] ChannelSettingsParameters()
    {
        string[] candidates = channelEditorBus switch
        {
            "input" => ["gain", "48v", "instrument", "pad", "autoset", "fxsend", "msproc", "phase", "width", "pfl", "delay", "color", "stereo"],
            "playback" => ["playchan", "fxsend", "msproc", "phase", "width", "pfl", "delay", "color", "stereo"],
            _ => ["reflevel", "fxreturn", "crossfeed", "loopback", "talkbacksel", "phase", "width", "delay", "color", "stereo"]
        };
        bool stereo = Bool(ChannelAddress("stereo"));
        return candidates.Where(parameter =>
            (parameter == "stereo" || values.ContainsKey(ChannelAddress(parameter))) &&
            (stereo || parameter is not ("width" or "msproc")) &&
            (channelEditorBus != "output" || parameter != "pfl")).ToArray();
    }

    private static bool IsChannelToggle(string parameter) => parameter is "48v" or "instrument" or "pad" or "autoset" or "msproc" or "phase" or "pfl" or "stereo" or "loopback" or "crossfeed" or "talkbacksel";
    private static bool IsChannelDial(string parameter) => parameter is "gain" or "fxsend" or "fxreturn" or "width";

    private void ChannelDialRange(string parameter, out double minimum, out double maximum)
    {
        (minimum, maximum) = parameter switch
        {
            "gain" => (0, 65),
            "fxsend" => (-65, 0),
            "fxreturn" => (-65, 6),
            _ => (0, 1)
        };
    }

    private string ChannelSettingValue(string parameter)
    {
        string address = ChannelAddress(parameter);
        if (!values.TryGetValue(address, out object raw)) return "—";
        double value = Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
        return parameter switch
        {
            "width" => $"{value:+0.00;-0.00;0.00}",
            "fxsend" or "fxreturn" => double.IsNegativeInfinity(value) || value <= -64.8 ? "−∞ dB" : $"{value:+0.0;-0.0;0.0} dB",
            "gain" => $"{value:0.0} dB",
            "delay" => $"{value:0.##} ms",
            "color" => $"Color {value:0}",
            "reflevel" => $"Ref {value:0}",
            "playchan" => $"Ch {value:0}",
            _ => Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture) ?? "—"
        };
    }

    private void DrawChannelSettings(float x, float y, float width, float height)
    {
        var parameters = ChannelSettingsParameters();
        if (parameters.Length == 0) { Text("No controls reported for this channel", x, y, width, 28, 8, muted); return; }
        int rows = (parameters.Length + 1) / 2;
        float gap = 4, cellW = (width - gap) / 2, rowH = Math.Min(42, (height - gap * (rows - 1)) / rows);
        for (int i = 0; i < parameters.Length; i++)
        {
            string param = parameters[i], address = ChannelAddress(param);
            int col = i / rows, row = i % rows;
            float cellX = x + col * (cellW + gap), rowY = y + row * (rowH + gap);
            bool toggle = IsChannelToggle(param);
            string binding = $"{channelEditorBus}:{channelEditorChannel}:{param}";
            Fill(cellX, rowY, cellW, rowH, new(.085f, .101f, .108f, 1));
            Fill(cellX + 1, rowY + 1, cellW - 2, 1, new(.24f, .29f, .30f, 1));
            Stroke(cellX, rowY, cellW, rowH, new(.25f, .30f, .31f, 1));
            if (IsMapped(channelEditorBus, channelEditorChannel, param) || (learning && learnTarget == binding))
                Stroke(cellX, rowY, cellW, rowH, learning && learnTarget == binding ? accent : green, 1.5f);
            Text(ChannelParamLabel(param), cellX + 5, rowY + 1, cellW - 10, 12, 7.4f, muted, false, true);
            if (toggle)
            {
                Button(cellX + cellW - 31, rowY + (rowH - 16) / 2, 26, 16, Bool(address) ? "ON" : "OFF", Bool(address), false, 6.5f);
            }
            else if (IsChannelDial(param))
            {
                ChannelDialRange(param, out double min, out double max);
                double rawValue = Num(address, min);
                double normalized = double.IsNegativeInfinity(rawValue) ? 0 : Math.Clamp((rawValue - min) / (max - min), 0, 1);
                float dialX = cellX + 6, dialY = rowY + 13, dialW = cellW - 12;
                DrawSmallSettingDial(dialX, dialY, dialW, rowH - 14, normalized, ChannelSettingValue(param), param, accent);
            }
            else
            {
                string value = editingField == "channelParam:" + address ? editingText : ChannelSettingValue(param);
                Fill(cellX + 5, rowY + rowH - 20, cellW - 10, 16, black);
                Stroke(cellX + 5, rowY + rowH - 20, cellW - 10, 16, editingField == "channelParam:" + address ? accent : new(.31f, .36f, .37f, 1));
                Text(value, cellX + 8, rowY + rowH - 20, cellW - 16, 16, 7, text);
            }
        }
    }

    private void DrawSmallSettingDial(float x, float y, float width, float height, double value, string readout, string parameter, Color4 tint)
    {
        float cx = x + 10, cy = y + Math.Max(9, (height - 2) / 2), radius = 7;
        target.FillEllipse(new Ellipse(new System.Numerics.Vector2(cx + 1, cy + 1), radius + 2, radius + 2), Brush(black));
        target.FillEllipse(new Ellipse(new System.Numerics.Vector2(cx, cy), radius + 1, radius + 1), Brush(new(.30f, .35f, .36f, 1)));
        target.FillEllipse(new Ellipse(new System.Numerics.Vector2(cx, cy), radius - 1, radius - 1), Brush(new(.08f, .10f, .105f, 1)));
        const double start = Math.PI * .75, sweep = Math.PI * 1.5;
        DrawArc(cx, cy, radius, start, sweep, muted, 1.4f);
        DrawArc(cx, cy, radius, start, sweep * Math.Clamp(value, 0, 1), tint, 1.7f);
        double angle = start + sweep * Math.Clamp(value, 0, 1);
        target.FillEllipse(new Ellipse(new System.Numerics.Vector2(cx + (float)Math.Cos(angle) * (radius - 2), cy + (float)Math.Sin(angle) * (radius - 2)), 1.6f, 1.6f), Brush(text));
        Text(readout, x + 23, y, width - 23, height, 7, text, false, true);
    }

    private static string ChannelParamLabel(string p) => p switch
    {
        "48v" => "48 V", "msproc" => "M/S", "pfl" => "PFL", "reflevel" => "Ref level", "fxreturn" => "FX return",
        "fxsend" => "Send FX", "talkbacksel" => "Talkback", "playchan" => "Play ch", "autoset" => "AutoSet",
        "width" => "Width", "crossfeed" => "Crossfeed", _ => p
    };

    private string ChannelValueText(string address) => values.TryGetValue(address, out object value)
        ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "—" : "—";

    private void DrawChannelEq(float x, float y, float width, float height)
    {
        bool roomEqView = channelEditorBus == "output" && channelEditorView == "Room EQ";
        Button(x, y, 44, 18, "EQ", !roomEqView, false, 8);
        if (channelEditorBus == "output") Button(x + 48, y, Math.Min(72, width - 48), 18, "Room EQ", roomEqView, false, 8);
        if (roomEqView) { DrawRoomEq(x, y + 29, width, height - 29); return; }
        bool enabled = Bool(ChannelAddress("eq/enable"));
        Button(x + 132, y, 48, 18, "On", enabled, false, 8);
        float gx = x + 3, gy = y + 22, gw = width - 6, gh = 39;
        Fill(gx, gy, gw, gh, new(.035f, .045f, .049f, 1));
        Stroke(gx, gy, gw, gh, new(.25f, .30f, .31f, 1));
        for (int i = 1; i < 4; i++) Line(gx + 1, gy + gh * i / 4, gx + gw - 1, gy + gh * i / 4, new(.17f, .21f, .22f, 1), 1);
        for (int i = 1; i < 5; i++) Line(gx + gw * i / 5, gy + 1, gx + gw * i / 5, gy + gh - 1, new(.17f, .21f, .22f, 1), 1);
        float baseline = gy + gh * .52f, prevX = gx, prevY = baseline;
        Color4[] bandColors = [new(.95f, .29f, .27f, 1), new(.25f, .82f, .38f, 1), new(.13f, .62f, .96f, 1)];
        for (int s = 1; s <= 48; s++)
        {
            float nx = gx + gw * s / 48, ny = baseline;
            double lowCutFreq = Math.Clamp(Num(ChannelAddress("lowcut/freq"), .25), 0, 1);
            if (Bool(ChannelAddress("lowcut/enable")))
            {
                double pos = s / 48d;
                ny += pos < lowCutFreq ? gh * .45f : (float)(gh * .45 * Math.Exp(-(pos - lowCutFreq) * 13));
            }
            foreach (int b in Enumerable.Range(1, 3))
            {
                double gain = Num(ChannelAddress($"eq/band{b}gain"), .5);
                double freq = Num(ChannelAddress($"eq/band{b}freq"), b * .25);
                double q = Math.Max(.08, Num(ChannelAddress($"eq/band{b}q"), .5));
                double dist = (s / 48d - freq) * 6;
                ny -= (float)((gain - .5) * gh * .75 * Math.Exp(-dist * dist / q));
            }
            if (s == 1) { prevX = gx; prevY = ny; }
            Line(prevX, prevY, nx, ny, new(.04f, .10f, .12f, 1), 4);
            Line(prevX, prevY, nx, ny, enabled ? new(.17f, .76f, .82f, 1) : muted, 1.6f);
            prevX = nx; prevY = ny;
        }
        Text("20", gx + 2, gy + gh - 10, 24, 9, 7, muted);
        Text("1k", gx + gw * .47f, gy + gh - 10, 24, 9, 7, muted, true);
        Text("20k", gx + gw - 28, gy + gh - 10, 25, 9, 7, muted, true);

        float bandsY = gy + gh + 4, cellW = (width - 9) / 4, bandH = Math.Max(1, y + height - bandsY - 2);
        for (int band = 1; band <= 3; band++)
        {
            float bx = x + (band - 1) * (cellW + 3);
            Fill(bx + 1, bandsY, cellW - 3, bandH, new(.105f, .122f, .128f, 1));
            Fill(bx + 1, bandsY, cellW - 3, 2, bandColors[band - 1]);
            Text($"BAND {band}", bx + 3, bandsY + 3, cellW - 6, 13, 7, bandColors[band - 1], true, true);
            if (band is 1 or 3)
            {
                string typeParam = $"eq/band{band}type";
                int type = Math.Clamp((int)Math.Round(Num(ChannelAddress(typeParam), 1)), 0, 2);
                string typeName = band == 1 ? new[] { "Shelf", "Bell", "HP" }[type] : new[] { "Bell", "Shelf", "LP" }[type];
                Button(bx + 3, bandsY + 18, cellW - 9, 15, typeName, false, false, 6.2f);
            }
            string[] parts = ["gain", "freq", "q"], marks = ["G", "F", "Q"];
            for (int row = 0; row < 3; row++)
                DrawChannelKnob(bx + 2, bandsY + 35 + row * 39, cellW - 7, $"eq/band{band}{parts[row]}", marks[row], bandColors[band - 1], true);
        }

        float lowX = x + 3 * (cellW + 3);
        Fill(lowX + 1, bandsY, cellW - 3, bandH, new(.09f, .105f, .11f, 1));
        Stroke(lowX + 1, bandsY, cellW - 3, bandH, new(.31f, .37f, .37f, 1));
        Fill(lowX + 1, bandsY, 2, bandH, Bool(ChannelAddress("lowcut/enable")) ? accent : new(.27f, .32f, .33f, 1));
        Text("LOW CUT", lowX + 4, bandsY + 3, cellW - 8, 14, 7, muted, false, true);
        Button(lowX + 5, bandsY + 18, cellW - 12, 15, Bool(ChannelAddress("lowcut/enable")) ? "ON" : "OFF", Bool(ChannelAddress("lowcut/enable")), false, 6.5f);
        DrawChannelKnob(lowX + 2, bandsY + 39, cellW - 7, "lowcut/freq", "cutoff", accent, true);
        DrawChannelKnob(lowX + 2, bandsY + 86, cellW - 7, "lowcut/slope", "slope", accent, true);
    }

    private void DrawBandParameter(float x, float y, float width, string parameter, string mark, Color4 tint)
    {
        double value = Math.Clamp(Num(ChannelAddress(parameter), .5), 0, 1);
        float cx = x + 10, cy = y + 9, radius = 7;
        DrawArc(cx, cy, radius, Math.PI * .75, Math.PI * 1.5, new(.30f, .36f, .37f, 1), 1.8f);
        DrawArc(cx, cy, radius, Math.PI * .75, Math.PI * 1.5 * value, tint, 1.8f);
        string binding = $"{channelEditorBus}:{channelEditorChannel}:{parameter}";
        if (IsMapped(channelEditorBus, channelEditorChannel, parameter) || (learning && learnTarget == binding))
            Stroke(x + 1, y, width - 2, 19, learning && learnTarget == binding ? accent : green, 1);
        Text(mark, x + 20, y, 11, 18, 7, muted, false, true);
        Text(FormatChannelKnob(parameter, value), x + 31, y, width - 32, 18, 7, text);
    }

    private bool TryBandParameterHit(float x, float y, float left, float top, float width, string parameter, float sceneY, bool remove)
    {
        if (x < left || x > left + width || y < top || y > top + 19) return false;
        if (learning) { SelectChannelLearn(parameter, remove); return true; }
        dragKnobAddress = ChannelAddress(parameter);
        dragKnobStartValue = Math.Clamp(Num(dragKnobAddress, .5), 0d, 1d);
        dragStartY = sceneY; dragControl = "channelKnob"; dragging = true;
        return true;
    }

    private void DrawMiniValue(float x, float y, float width, string parameter, string unit)
    {
        string address = ChannelAddress(parameter);
        string value = editingField == "channelParam:" + address ? editingText : ChannelValueText(address);
        Fill(x, y, width, 15, black);
        string binding = $"{channelEditorBus}:{channelEditorChannel}:{parameter}";
        bool mapped = IsMapped(channelEditorBus, channelEditorChannel, parameter) || (learning && learnTarget == binding);
        Stroke(x, y, width, 15, editingField == "channelParam:" + address ? accent : mapped ? (learning && learnTarget == binding ? accent : green) : new(.28f, .33f, .34f, 1));
        Text($"{value} {unit}", x + 2, y, width - 4, 15, 7, text);
    }

    private void DrawRoomEq(float x, float y, float width, float height)
    {
        Button(x, y, 70, 22, "Enable", Bool(ChannelAddress("roomeq/enable")), false, 9);
        Text("9-band room correction", x + 76, y, width - 76, 22, 8.5f, muted);
        float top = y + 30, gap = 4, cellW = (width - gap * 2) / 3, cellH = (height - 36) / 3;
        for (int band = 1; band <= 9; band++)
        {
            int col = (band - 1) % 3, row = (band - 1) / 3;
            float cx = x + col * (cellW + gap), cy = top + row * cellH;
            Fill(cx, cy, cellW, cellH - 4, new(.11f, .13f, .135f, 1));
            Fill(cx, cy, 3, cellH - 4, band switch { 1 or 2 or 3 => new(.95f, .31f, .27f, 1), 4 or 5 or 6 => new(.27f, .78f, .35f, 1), _ => new(.22f, .62f, .94f, 1) });
            Text($"BAND {band}", cx + 7, cy + 2, cellW - 11, 15, 8, text, false, true);
        foreach (var spec in new[] { ("G", "gain"), ("F", "freq"), ("Q", "q") })
            {
                int line = spec.Item1 switch { "G" => 0, "F" => 1, _ => 2 };
                string address = ChannelAddress($"roomeq/band{band}{spec.Item2}");
            float fy = cy + 14 + line * 12;
            Text(spec.Item1, cx + 6, fy, 10, 11, 7, muted, true);
                string value = editingField == "channelParam:" + address ? editingText : ChannelValueText(address);
            Fill(cx + 18, fy, cellW - 22, 11, black);
            Stroke(cx + 18, fy, cellW - 22, 11, editingField == "channelParam:" + address ? accent : new(.28f, .33f, .34f, 1));
            Text(value, cx + 19, fy, cellW - 24, 11, 7, text);
            }
        }
    }

    private void DrawChannelDynamics(float x, float y, float width, float height)
    {
        Button(x, y, 58, 18, "Enable", Bool(ChannelAddress("dynamics/enable")), false, 8);
        float graphX = x + 3, graphY = y + 23, graphW = width - 6, graphH = 38;
        Fill(graphX, graphY, graphW, graphH, new(.07f, .085f, .09f, 1));
        for (int i = 1; i < 4; i++) Line(graphX, graphY + graphH * i / 4, graphX + graphW, graphY + graphH * i / 4, new(.19f, .24f, .25f, 1), 1);
        Line(graphX, graphY + graphH, graphX + graphW, graphY, new(.15f, .62f, .88f, 1), 2);
        Text("INPUT / OUTPUT", graphX + 3, graphY + graphH - 10, graphW - 6, 9, 7, muted, true);
        float rowY = graphY + graphH + 10, cellW = width / 3;
        DrawChannelKnob(x, rowY, cellW, "dynamics/gain", "gain", new(.76f, .80f, .82f, 1), true);
        DrawChannelKnob(x + cellW, rowY, cellW, "dynamics/attack", "attack", new(.76f, .80f, .82f, 1), true);
        DrawChannelKnob(x + cellW * 2, rowY, cellW, "dynamics/release", "release", new(.76f, .80f, .82f, 1), true);
        float compY = rowY + 42;
        Text("COMPRESSOR", x, compY, width / 2, 12, 7.5f, new(.95f, .31f, .27f, 1), true, true);
        Text("EXPANDER", x + width / 2, compY, width / 2, 12, 7.5f, new(.27f, .78f, .35f, 1), true, true);
        DrawChannelKnob(x, compY + 11, width / 4, "dynamics/compthres", "thr", new(.95f, .31f, .27f, 1), true);
        DrawChannelKnob(x + width / 4, compY + 11, width / 4, "dynamics/compratio", "ratio", new(.95f, .31f, .27f, 1), true);
        DrawChannelKnob(x + width / 2, compY + 11, width / 4, "dynamics/expthres", "thr", new(.27f, .78f, .35f, 1), true);
        DrawChannelKnob(x + width * .75f, compY + 11, width / 4, "dynamics/expratio", "ratio", new(.27f, .78f, .35f, 1), true);
        float autoY = compY + 51;
        bool autoEnabled = Bool(ChannelAddress("autolevel/enable"));
        Button(x, autoY, Math.Min(88, width), 17, "Auto Level", autoEnabled, false, 8);
        float autoCell = width / 3;
        DrawChannelKnob(x, autoY + 17, autoCell, "autolevel/maxgain", "max gain", muted, true);
        DrawChannelKnob(x + autoCell, autoY + 17, autoCell, "autolevel/headroom", "headroom", muted, true);
        DrawChannelKnob(x + autoCell * 2, autoY + 17, autoCell, "autolevel/risetime", "rise time", muted, true);
    }

    private void DrawChannelKnob(float x, float y, float width, string parameter, string label, Color4 tint, bool compact = false)
    {
        string address = ChannelAddress(parameter);
        double value = Math.Clamp(Num(address, .5), 0, 1);
        float cx = x + width / 2, cy = y + (compact ? 13 : 23), radius = Math.Min(compact ? 10 : 18, Math.Max(compact ? 7 : 11, width * (compact ? .17f : .25f)));
        DrawDialFace(cx, cy, radius, value, tint, compact ? 1.8f : 2.2f);
        if (IsMapped(channelEditorBus, channelEditorChannel, parameter) || (learning && learnTarget == $"{channelEditorBus}:{channelEditorChannel}:{parameter}"))
            Stroke(x + 1, y, width - 2, compact ? 39 : 64, learning && learnTarget == $"{channelEditorBus}:{channelEditorChannel}:{parameter}" ? accent : green, 1.5f);
        Text(FormatChannelKnob(parameter, value), x, y + (compact ? 1 : 11), width, compact ? 17 : 23, compact ? 7.2f : 9, text, true, true);
        Text(label, x, y + (compact ? 25 : 43), width, compact ? 13 : 20, compact ? 7 : 8.5f, muted, true);
    }

    private static string FormatChannelKnob(string parameter, double value) => parameter switch
    {
        var p when p.Contains("/gain", StringComparison.Ordinal) || p.EndsWith("/compthres", StringComparison.Ordinal) || p.EndsWith("/expthres", StringComparison.Ordinal) => $"{(value * 24 - 12):0.0} dB",
        var p when p.Contains("/freq", StringComparison.Ordinal) => $"{20 * Math.Pow(1000, value):0} Hz",
        var p when p.EndsWith("/q", StringComparison.Ordinal) => $"{.1 + value * 9.9:0.0}",
        var p when p.EndsWith("/attack", StringComparison.Ordinal) || p.EndsWith("/release", StringComparison.Ordinal) => $"{value * 200:0} ms",
        var p when p.EndsWith("/compratio", StringComparison.Ordinal) || p.EndsWith("/expratio", StringComparison.Ordinal) => $"{1 + value * 19:0.0}:1",
        var p when p.EndsWith("/risetime", StringComparison.Ordinal) => $"{value * 5:0.00} s",
        var p when p == "lowcut/slope" => $"{12 + Math.Round(value * 3) * 12:0} dB/oct",
        _ => $"{value:0.00}"
    };

    private void DrawKnobGrid(float x, float y, float width, string[] names)
    {
        float cell = KnobCellWidth, row = 92;
        for (int i = 0; i < names.Length; i++)
        {
            int col = i % 3, line = i / 3;
            float cx = x + col * (cell + 4), cy = y + line * row;
            Fill(cx, cy, cell, 86, new(.105f, .12f, .127f, 1));
            Fill(cx + 1, cy + 1, cell - 2, 1, new(.25f, .29f, .30f, 1));
            Line(cx + 1, cy + 84, cx + cell - 1, cy + 84, black, 1);
            double value = Num($"/{(names[i] is "predelay" or "roomscale" or "lowcut" or "highcut" or "attack" or "hold" or "release" or "time" or "highdamp" or "smooth" ? "reverb" : "echo")}/{names[i]}", .5);
            float cx1 = cx + cell / 2, cy1 = cy + 34, r = 23;
            double normalized = Math.Clamp(value, 0, 1);
            // FX controls share the same metal cap and stopped arc as channel knobs.
            DrawDialFace(cx1, cy1, r, normalized, accent, 2.8f);
            Text(FormatParam(value, names[i]), cx + 3, cy + 24, cell - 6, 20, 10, text, true, true);
            Text(names[i], cx + 3, cy + 60, cell - 6, 24, 10, muted, true);
        }
    }

    private void DrawArc(float cx, float cy, float radius, double start, double sweep, Color4 color, float thickness)
    {
        int segments = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) * radius / 3));
        for (int i = 0; i < segments; i++)
        {
            double a0 = start + sweep * i / segments, a1 = start + sweep * (i + 1) / segments;
            Line(cx + (float)Math.Cos(a0) * radius, cy + (float)Math.Sin(a0) * radius,
                cx + (float)Math.Cos(a1) * radius, cy + (float)Math.Sin(a1) * radius, color, thickness);
        }
    }

    // Shared TotalMix-style knob: a metal rim, recessed face, stopped arc and an outer pointer.
    // Keep the value readout clear; the indicator sits on the rim instead of in the center.
    private void DrawDialFace(float cx, float cy, float radius, double normalized, Color4 tint, float arcWidth)
    {
        normalized = Math.Clamp(normalized, 0, 1);
        const double start = Math.PI * .75, sweep = Math.PI * 1.5;
        bool compact = radius <= 16;
        float shadowRadius = radius + (compact ? 1.5f : 3f), rimRadius = radius + (compact ? 1.2f : 2f);
        target.FillEllipse(new Ellipse(new System.Numerics.Vector2(cx + (compact ? .7f : 1.2f), cy + (compact ? 1.2f : 2.2f)), shadowRadius, shadowRadius), Brush(black));
        target.FillEllipse(new Ellipse(new System.Numerics.Vector2(cx, cy), rimRadius, rimRadius), Brush(new(.25f, .30f, .31f, 1)));
        target.DrawEllipse(new Ellipse(new System.Numerics.Vector2(cx - .7f, cy - .8f), radius + (compact ? .6f : 1f), radius + (compact ? .6f : 1f)), Brush(new(.64f, .71f, .72f, 1)), compact ? .9f : 1.25f);
        target.FillEllipse(new Ellipse(new System.Numerics.Vector2(cx, cy), radius - 1.5f, radius - 1.5f), Brush(new(.075f, .09f, .096f, 1)));
        DrawArc(cx, cy, radius, start, sweep, new(.34f, .41f, .42f, 1), Math.Max(1.4f, arcWidth - .4f));
        DrawArc(cx, cy, radius, start, sweep * normalized, tint, arcWidth);
        foreach (double end in new[] { start, start + sweep })
        {
            float ix = cx + (float)Math.Cos(end) * (radius - (compact ? 1.5f : 2f)), iy = cy + (float)Math.Sin(end) * (radius - (compact ? 1.5f : 2f));
            float ox = cx + (float)Math.Cos(end) * (radius + (compact ? 1.5f : 2f)), oy = cy + (float)Math.Sin(end) * (radius + (compact ? 1.5f : 2f));
            Line(ix, iy, ox, oy, new(.72f, .78f, .77f, 1), compact ? .9f : 1.1f);
        }
        double angle = start + sweep * normalized;
        float px = cx + (float)Math.Cos(angle) * (radius - (compact ? 3f : 4f)), py = cy + (float)Math.Sin(angle) * (radius - (compact ? 3f : 4f));
        float markerSize = compact ? 1.8f : 2.1f;
        target.FillEllipse(new Ellipse(new System.Numerics.Vector2(px, py), markerSize, markerSize), Brush(tint));
    }

    private void DrawControlRoom(float x, float y, float width)
    {
        const float gap = 6, labelWidth = 48;
        float cellWidth = (width - gap) / 2;
        int rows = ControlRoomLeftColumnRows;
        for (int i = 0; i < ControlRoomNames.Length; i++)
        {
            string name = ControlRoomNames[i];
            int col = i < rows ? 0 : 1, row = i < rows ? i : i - rows;
            float cellX = x + col * (cellWidth + gap);
            float rowY = y + ControlRoomRowTop(col, row), rowHeight = ControlRoomRowHeight(col, row);
            float controlHeight = col == 1 ? 24 : 20;
            float controlY = rowY + (rowHeight - controlHeight) / 2;
            string label = name switch
            {
                "mainout" => "Main out", "mainoutb" => "Main B", "phones1" => "Phones 1", "phones2" => "Phones 2",
                "phones3" => "Phones 3", "phones4" => "Phones 4", "cuechan" => "Cue ch", "externalin" => "External in",
                "dimreduction" => "Dim level", "recallvolume" => "Recall vol", "mainmono" => "Mono", "linkab" => "Link A/B",
                "speakerb" => "Speaker B", "mutefx" => "Mute FX", _ => name
            };
            Text(label, cellX, controlY, labelWidth, 20, 8.2f, text);
            float valueX = cellX + labelWidth, valueW = cellWidth - labelWidth;
            string address = ControlRoomAddress(name);
            if (name == "recall")
            {
                Button(valueX + (valueW - 60) / 2, controlY, 60, controlHeight, "Recall", false, false, 9);
            }
            else if (IsControlRoomToggle(name))
            {
                bool on = values.TryGetValue(address, out var raw) && Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture) >= .5;
                Button(valueX + (valueW - 60) / 2, controlY, 60, controlHeight, on ? "On" : "Off", on, false, 9);
            }
            else if (name is "dimreduction" or "recallvolume")
            {
                bool hasValue = values.TryGetValue(address, out var raw);
                DrawControlRoomLevelDial(valueX, rowY, valueW, hasValue ? Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture) : null, name);
            }
            else
            {
                bool editing = editingField == "controlRoom:" + name;
                string current = ControlRoomRouteLabel(name, values.TryGetValue(address, out var routeValue) ? Convert.ToDouble(routeValue, System.Globalization.CultureInfo.InvariantCulture) : null);
                Fill(valueX, controlY, valueW, 20, new(.078f, .092f, .096f, 1));
                Stroke(valueX, controlY, valueW, 20, editing ? accent : new(.25f, .30f, .30f, 1));
                Text(editing ? editingText : current, valueX + 3, controlY, valueW - 8, 19, 7.5f, editing ? text : muted);
                if (IsControlRoomRoute(name)) Text("▾", valueX + valueW - 10, controlY, 9, 19, 8, muted, true, true);
            }
        }
    }

    private static float ControlRoomRowTop(int column, int row)
        => column == 0
            ? row < 8 ? row * ControlRoomRoutePitch : 8 * ControlRoomRoutePitch + (row - 8) * ControlRoomLevelPitch
            : row * ControlRoomTogglePitch;

    private static float ControlRoomRowHeight(int column, int row)
        => column == 0 && row < 8 ? ControlRoomRoutePitch : column == 0 ? ControlRoomLevelPitch : ControlRoomTogglePitch;

    private static string ControlRoomAddress(string name) => "/controlroom/" + name;
    private static bool IsControlRoomRoute(string name) => name is "mainout" or "mainoutb" or "phones1" or "phones2" or "phones3" or "phones4" or "cuechan" or "externalin";
    private static bool IsControlRoomToggle(string name) => name is "mainmono" or "dim" or "talkback" or "linkab" or "speakerb" or "mutefx";
    private static bool IsControlRoomLevel(string name) => name is "dimreduction" or "recallvolume";

    private string ControlRoomRouteLabel(string name, double? value)
    {
        if (value is null) return "Choose channel";
        int channel = (int)Math.Round(value.Value);
        if (channel < 0) return "Off";
        string bus = name is "mainout" or "mainoutb" or "phones1" or "phones2" or "phones3" or "phones4" or "cuechan" ? "output" : "input";
        string address = $"/{bus}/{channel}/name";
        return channelNames.TryGetValue(address, out string label) ? $"{channel + 1} · {label}" : $"{bus} {channel + 1}";
    }

    private List<(int Channel, string Label)> ControlRoomRouteOptions(string name)
    {
        string bus = name is "mainout" or "mainoutb" or "phones1" or "phones2" or "phones3" or "phones4" or "cuechan" ? "output" : "input";
        int busIndex = bus == "input" ? 0 : 2;
        var options = new List<(int Channel, string Label)> { (-1, "Off") };
        foreach (int channel in VisibleChannels(busIndex))
        {
            string key = $"/{bus}/{channel}/name";
            string label = channelNames.TryGetValue(key, out string channelName) ? channelName : $"{bus} {channel + 1}";
            options.Add((channel, $"{channel + 1} · {label}"));
        }
        return options;
    }

    private (float X, float Y, float Width, float RowHeight, int VisibleRows) ControlRoomMenuLayout(float paneX, float contentY, float cellW, string name, int optionCount)
    {
        const float gap = 6, labelWidth = 48;
        float cellWidth = (cellW - 20 - gap) / 2;
        int rows = ControlRoomLeftColumnRows;
        int index = Array.IndexOf(ControlRoomNames, name);
        int col = index < rows ? 0 : 1, row = index < rows ? index : index - rows;
        float menuWidth = cellWidth + 6;
        float menuX = 10 + col * (cellWidth + gap) + labelWidth;
        menuX = Math.Clamp(menuX, 8, RightPaneWidth - RightPaneInset - menuWidth - 10);
        int visibleRows = Math.Min(7, Math.Max(1, optionCount));
        float menuHeight = visibleRows * 20;
        float sourceY = RightControlRoomOffset + ControlRoomContentTop + ControlRoomRowTop(col, row) + ControlRoomRoutePitch;
        float menuY = sourceY + menuHeight > RightControlRoomOffset + RightControlRoomHeight
            ? sourceY - menuHeight - 24
            : sourceY;
        return (paneX + menuX, contentY + menuY, menuWidth, 20, visibleRows);
    }

    private void DrawControlRoomRouteMenu(float paneX, float contentY, float cellW)
    {
        if (controlRoomMenuName.Length == 0) return;
        var options = ControlRoomRouteOptions(controlRoomMenuName);
        var layout = ControlRoomMenuLayout(paneX, contentY, cellW, controlRoomMenuName, options.Count);
        int maxOffset = Math.Max(0, options.Count - layout.VisibleRows);
        controlRoomMenuOffset = Math.Clamp(controlRoomMenuOffset, 0, maxOffset);
        Fill(layout.X, layout.Y, layout.Width, layout.VisibleRows * layout.RowHeight, new(.035f, .045f, .049f, 1));
        Stroke(layout.X, layout.Y, layout.Width, layout.VisibleRows * layout.RowHeight, accent, 1.2f);
        int selected = values.TryGetValue(ControlRoomAddress(controlRoomMenuName), out var raw)
            ? (int)Math.Round(Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture)) : -1;
        for (int row = 0; row < layout.VisibleRows; row++)
        {
            int optionIndex = controlRoomMenuOffset + row;
            if (optionIndex >= options.Count) break;
            var option = options[optionIndex];
            float rowY = layout.Y + row * layout.RowHeight;
            if (option.Channel == selected) Fill(layout.X + 1, rowY + 1, layout.Width - 2, layout.RowHeight - 1, new(.19f, .28f, .30f, 1));
            Text(option.Label, layout.X + 5, rowY, layout.Width - 10, layout.RowHeight, 8, text);
            if (row < layout.VisibleRows - 1) Line(layout.X + 4, rowY + layout.RowHeight, layout.X + layout.Width - 4, rowY + layout.RowHeight, new(.2f, .25f, .26f, 1), 1);
        }
    }

    private void DrawControlRoomLevelDial(float x, float y, float width, double? rawValue, string name)
    {
        float cx = x + width / 2, cy = y + 29, r = 23;
        bool hasValue = rawValue.HasValue;
        double normalized = hasValue ? Math.Clamp((rawValue!.Value + 60) / 60, 0, 1) : 0;
        DrawDialFace(cx, cy, r, normalized, hasValue ? accent : muted, 2.8f);
        Text(hasValue ? $"{rawValue!.Value:0.#} dB" : "—", cx - r + 1, cy - 10, 2 * r - 2, 20, 9, hasValue ? text : muted, true, true);
    }

    private void DrawRecorder(float x, float y, float width)
    {
        string[] labels = ["|◀", "■", "▶", "Ⅱ", "● REC", "▶|"];
        float gap = 4, bw = 36, bh = 22;
        for (int i = 0; i < labels.Length; i++)
        {
            Button(x + i * (bw + gap), y, bw, bh, labels[i], false, false, 10);
        }
    }

    private void DrawSnapshots(float x, float y, float width)
    {
        const float rowPitch = 26, buttonWidth = 56, gap = 6, buttonHeight = 20;
        for (int i = 0; i < 8; i++)
        {
            float rowY = y + i * rowPitch;
            Button(x, rowY, buttonWidth, buttonHeight, $"Mix {i + 1}", false, false, 10);
            Button(x + buttonWidth + gap, rowY, buttonWidth, buttonHeight, "Store", false, false, 10);
        }
    }

    private void DrawGroups(float x, float y, float width)
    {
        float labelW = 20, buttonGap = 5, buttonW = 50;
        Text("Mute", x + labelW, y, buttonW, 22, 11, muted, true);
        Text("Solo", x + labelW + buttonW + buttonGap, y, buttonW, 22, 11, muted, true);
        Text("Fader", x + labelW + 2 * (buttonW + buttonGap), y, buttonW, 22, 11, muted, true);
        for (int row = 1; row <= 4; row++)
        {
            float ry = y + 24 + (row - 1) * 30;
            Text(row.ToString(), x, ry, labelW - 2, 21, 10, text, true);
            Button(x + labelW, ry, buttonW, 20, $"M{row}", false, false, 9);
            Button(x + labelW + buttonW + buttonGap, ry, buttonW, 20, $"S{row}", false, false, 9);
            Button(x + labelW + 2 * (buttonW + buttonGap), ry, buttonW, 20, $"F{row}", false, false, 9);
        }
        float tableWidth = 3 * buttonW + 2 * buttonGap, clearWidth = 84;
        Button(x + labelW + (tableWidth - clearWidth) / 2, y + 146, clearWidth, 20, "Clear groups", false, false, 9);
    }

    private void DrawSettingsPage()
    {
        SettingsLayout l = GetSettingsLayout();
        Fill(l.PanelX, l.PanelY, l.PanelWidth, l.PanelHeight, panel);

        GroupBox(l.DeviceX, l.DeviceY, l.DeviceWidth, l.DeviceHeight, "OSC endpoint");
        float fieldX = l.DeviceX + 18;
        Text("Device page", fieldX, l.DeviceY + 27, 86, 26, 11, muted);
        float pageSelectorX = fieldX + 88, pageSelectorWidth = l.DeviceWidth - 124;
        Button(pageSelectorX, l.DeviceY + 27, pageSelectorWidth, 26, $"{connectionPage.Name}   ▾", connectionMenuOpen, false, 11);
        Text("TotalMix address / host", fieldX, l.DeviceY + 61, l.DeviceWidth - 36, 20, 11, muted);
        Field(fieldX, l.DeviceY + 80, l.DeviceWidth - 36, editingField == "host" ? editingText : connectionPage.Host, editingField == "host");
        float portColWidth = (l.DeviceWidth - 48) / 2;
        float receiveX = fieldX + portColWidth + 12;
        Text("Send port", fieldX, l.DeviceY + 115, portColWidth, 18, 11, muted);
        Field(fieldX, l.DeviceY + 133, portColWidth, editingField == "send" ? editingText : connectionPage.SendPort.ToString(), editingField == "send");
        Text("Receive port", receiveX, l.DeviceY + 115, portColWidth, 18, 11, muted);
        Field(receiveX, l.DeviceY + 133, portColWidth, editingField == "receive" ? editingText : connectionPage.ReceivePort.ToString(), editingField == "receive");
        Text("Applied to this page", fieldX, l.DeviceY + 181, Math.Max(150, l.DeviceWidth - 164), 28, 10, muted);
        Button(l.DeviceX + l.DeviceWidth - 112, l.DeviceY + 178, 94, 28, "Apply page", false, false, 10);
        Text(settingsLoadError.Length > 0 ? "settings.json load failed — see log"
            : File.Exists(settingsPath) ? $"settings.json loaded · {active.Mappings.Count} MIDI mappings"
            : "settings.json not found — defaults active", fieldX, l.DeviceY + 210, l.DeviceWidth - 36, 18, 9,
            settingsLoadError.Length > 0 ? orange : muted);

        GroupBox(l.AppX, l.AppY, l.AppWidth, l.AppHeight, "Application");
        float colGap = 20, optionColWidth = (l.AppWidth - 56 - colGap) / 2;
        float leftOptionX = l.AppX + 18, rightOptionX = leftOptionX + optionColWidth + colGap;
        float optionY = l.AppY + 48;
        DrawSettingOption(leftOptionX, optionY, optionColWidth, "Start with Windows", settings.Startup);
        DrawSettingOption(rightOptionX, optionY, optionColWidth, "Start minimized", settings.StartMinimized);
        DrawSettingOption(leftOptionX, optionY + 42, optionColWidth, "Keep in system tray", settings.MinimizeToTray);
        DrawSettingOption(rightOptionX, optionY + 42, optionColWidth, "Receive OSC meters", settings.MeterDisplay);
        DrawSettingOption(leftOptionX, optionY + 84, optionColWidth, "Maximum fader: 0 dB", settings.FaderMaxZeroDb);
        float actionY = l.AppY + l.AppHeight - 48;
        float actionWidth = Math.Min(220, (l.AppWidth - 54) / 2);
        Button(l.AppX + 18, actionY, actionWidth, 32, "Export settings", false, false, 12);
        Button(l.AppX + 30 + actionWidth, actionY, actionWidth, 32, "Import settings", false, false, 12);

        GroupBox(l.MidiX, l.MidiY, l.MidiWidth, l.MidiHeight, "MIDI devices");
        Button(l.MidiX + l.MidiWidth - 174, l.MidiY + 8, 156, 28, "Refresh devices", false, false, 11);
        float midiColWidth = (l.MidiWidth - 56) / 2;
        float inputX = l.MidiX + 18, outputX = inputX + midiColWidth + 20;
        float listY = l.MidiY + 76, rowPitch = MidiSettingsRowPitch(l);
        var inputs = WinMmMidi.InputDevices();
        var outputs = WinMmMidi.OutputDevices();
        float listTop = l.MidiY + 41, listHeight = l.MidiHeight - 54;
        float listViewportHeight = Math.Max(rowPitch, listHeight - 35);
        midiInputScroll = Math.Clamp(midiInputScroll, 0, Math.Max(0, inputs.Length * rowPitch - listViewportHeight));
        midiOutputScroll = Math.Clamp(midiOutputScroll, 0, Math.Max(0, outputs.Length * rowPitch - listViewportHeight));
        DrawMidiDeviceList(inputX, listTop, midiColWidth, listHeight, listY, listViewportHeight, rowPitch,
            midiInputScroll, "Inputs", inputs, settings.MidiInputs);
        DrawMidiDeviceList(outputX, listTop, midiColWidth, listHeight, listY, listViewportHeight, rowPitch,
            midiOutputScroll, "Outputs", outputs, settings.MidiOutputs);
        if (connectionMenuOpen) DrawConnectionPageMenu(fieldX + 88, l.DeviceY + 55, l.DeviceWidth - 124);
    }

    private void DrawMidiDeviceList(float x, float y, float width, float height, float rowsY, float viewportHeight,
        float rowPitch, float scroll, string heading, (int Index, string Name)[] devices, List<string> selected)
    {
        Fill(x, y, width, height, new(.078f, .092f, .096f, 1));
        Stroke(x, y, width, height, new(.27f, .33f, .33f, 1));
        Fill(x + 1, y + 1, width - 2, 25, new(.16f, .185f, .188f, 1));
        Text(heading, x + 9, y + 1, width - 18, 24, 11, text, false, true);
        target.PushAxisAlignedClip(new RawRectF(x + 2, rowsY, x + width - 2, rowsY + viewportHeight), AntialiasMode.Aliased);
        for (int i = 0; i < devices.Length; i++)
        {
            float rowY = rowsY + i * rowPitch - scroll;
            if (rowY + rowPitch < rowsY || rowY > rowsY + viewportHeight) continue;
            float rowHeight = rowPitch - 4;
            string key = $"{devices[i].Index}|{devices[i].Name}";
            bool enabled = selected.Contains(key);
            Fill(x + 5, rowY, width - 10, rowHeight, enabled ? new(.11f, .23f, .24f, 1) : new(.125f, .145f, .148f, 1));
            Stroke(x + 5, rowY, width - 10, rowHeight, enabled ? new(.31f, .52f, .49f, 1) : new(.23f, .28f, .28f, 1));
            if (enabled) Fill(x + 5, rowY + 1, 3, rowHeight - 2, accent);
            float checkY = rowY + (rowHeight - 18) / 2;
            CheckMark(x + 12, checkY, enabled);
            Text(devices[i].Name, x + 39, rowY, width - 58, rowHeight, 11, text);
        }
        target.PopAxisAlignedClip();
        float contentHeight = devices.Length * rowPitch;
        if (contentHeight > viewportHeight)
        {
            float trackX = x + width - 10, thumbHeight = Math.Max(24, viewportHeight * viewportHeight / contentHeight);
            float maxScroll = contentHeight - viewportHeight;
            float thumbY = rowsY + (viewportHeight - thumbHeight) * Math.Clamp(scroll / maxScroll, 0, 1);
            Fill(trackX, rowsY, 6, viewportHeight, black);
            Fill(trackX + 1, thumbY, 4, thumbHeight, muted);
        }
    }

    private void DrawConnectionPageMenu(float x, float y, float width)
    {
        int count = Math.Min(6, settings.Devices.Count - connectionMenuOffset);
        float height = Math.Max(1, count) * 27;
        Fill(x, y, width, height, bg); Stroke(x, y, width, height, accent, 1.5f);
        for (int row = 0; row < count; row++)
        {
            var profile = settings.Devices[connectionMenuOffset + row];
            float rowY = y + row * 27;
            if (ReferenceEquals(profile, connectionPage)) Fill(x + 1, rowY + 1, width - 2, 25, on);
            Text(profile.Name, x + 8, rowY + 1, width - 16, 25, 11, text);
            if (row < count - 1) Line(x + 6, rowY + 26, x + width - 6, rowY + 26, new(.24f, .29f, .29f, 1), 1);
        }
    }

    private SettingsLayout GetSettingsLayout()
    {
        float midiNeededHeight = 96 + MidiSettingsVisibleRows * 32;
        float width = viewWidth / scale, panelY = 84;
        float contentWidth = Math.Min(width - 48, 2200);
        float panelX = (width - contentWidth) / 2, panelWidth = contentWidth;
        float innerX = panelX + 18, innerWidth = panelWidth - 36, gap = 14;
        if (innerWidth >= 1500)
        {
            float usable = innerWidth - 2 * gap;
            float deviceWidth = usable * .30f, appWidth = usable * .30f, midiWidth = usable - deviceWidth - appWidth;
            float rowY = panelY + 16, rowHeight = 282;
            float midiHeight = Math.Max(rowHeight, Math.Min(midiNeededHeight, SceneHeight - rowY - 18));
            return new(panelX, panelY, panelWidth, rowY + midiHeight + 18 - panelY,
                innerX, rowY, deviceWidth, rowHeight,
                innerX + deviceWidth + gap, rowY, appWidth, rowHeight,
                innerX + deviceWidth + gap + appWidth + gap, rowY, midiWidth, midiHeight, true);
        }
        if (innerWidth >= 900)
        {
            float deviceWidth = Math.Clamp(innerWidth * .40f, 380, 520), appWidth = innerWidth - deviceWidth - gap;
            float topY = panelY + 16, topHeight = 266, midiY = topY + topHeight + gap;
            float midiHeight = Math.Max(320, Math.Min(midiNeededHeight, SceneHeight - midiY - 18));
            return new(panelX, panelY, panelWidth, midiY + midiHeight + 18 - panelY,
                innerX, topY, deviceWidth, topHeight,
                innerX + deviceWidth + gap, topY, appWidth, topHeight,
                innerX, midiY, innerWidth, midiHeight, false);
        }
        float cardWidth = innerWidth, deviceY = panelY + 16, deviceHeight = 236;
        float appY = deviceY + deviceHeight + 12, appHeight = 260;
        float midiYCompact = appY + appHeight + 12;
        float midiHeightCompact = Math.Max(230, Math.Min(midiNeededHeight, SceneHeight - midiYCompact - 18));
        return new(panelX, panelY, panelWidth, midiYCompact + midiHeightCompact + 18 - panelY,
            innerX, deviceY, cardWidth, deviceHeight,
            innerX, appY, cardWidth, appHeight,
            innerX, midiYCompact, cardWidth, midiHeightCompact, false);
    }

    private void DrawSettingOption(float x, float y, float width, string label, bool enabled)
    {
        CheckMark(x, y + 3, enabled);
        Text(label, x + 28, y, Math.Max(1, width - 32), 28, 12, text);
    }

    private float MidiSettingsRowPitch(SettingsLayout layout)
        => Math.Clamp((layout.MidiHeight - 96) / MidiSettingsVisibleRows, 24, 36);

    private void DrawLog()
    {
        float width = viewWidth / scale, y = LogY;
        Fill(0, y, width, logCollapsed ? LogCollapsedHeight : LogExpandedHeight, new(.055f, .066f, .07f, 1));
        Fill(0, y, width, 28, panel);
        Text("Received OSC", 14, y + 2, 130, 24, 11, text, false, true);
        Text(status, 150, y + 2, Math.Max(120, width - 320), 24, 11, muted);
        Button(width - 82, y + 1, 36, 25, logCollapsed ? "+" : "−", false, false, 12);
        Button(width - 42, y + 1, 36, 25, "Clear", false, false, 9);
        if (logCollapsed) return;
        target.PushAxisAlignedClip(new RawRectF(8, y + 28, width - 8, SceneHeight - 3), AntialiasMode.Aliased);
        int maxLines = 3;
        int start = Math.Max(0, log.Count - maxLines - (int)logScroll);
        for (int i = start; i < log.Count - (int)logScroll; i++) Text(log[i], 12, y + 29 + (i - start) * 14, width - 24, 14, 10, new(.78f, .87f, .9f, 1));
        target.PopAxisAlignedClip();
    }

    private void GroupBox(float x, float y, float w, float h, string title)
    {
        Fill(x, y, w, h, panel);
        Fill(x + 1, y + 1, w - 2, 1, new(.24f, .29f, .30f, 1));
        Stroke(x, y, w, h, new(.30f, .36f, .36f, 1));
        float titleWidth = Math.Min(w - 22, TextWidth(title, 13) + 18);
        Fill(x + 9, y - 1, titleWidth, 20, bg);
        Fill(x + 9, y + 18, titleWidth, 2, accent);
        Text(title, x + 14, y - 3, titleWidth - 10, 22, 13, text, false, true);
    }
    private void Field(float x, float y, float width, string value, bool focused = false) { Fill(x, y, width, 28, black); Stroke(x, y, width, 28, focused ? accent : new(.32f, .39f, .39f, 1), focused ? 1.5f : 1); Text(value, x + 7, y + 2, width - 14, 24, 13, text); }
    private void CheckMark(float x, float y, bool on) { Fill(x, y, 18, 18, black); Stroke(x, y, 18, 18, on ? accent : muted); if (on) Text("✓", x, y - 2, 18, 20, 13, accent, true, true); }
    private void Button(float x, float y, float w, float h, string label, bool active, bool learned, float font = 13)
    {
        Color4 face = active ? on : head;
        Fill(x + 1, y + 2, w, Math.Max(1, h - 1), black);
        Fill(x, y, w, h, face);
        Fill(x + 1, y + 1, w - 2, Math.Max(1, h * .20f), active ? new(.13f, .39f, .43f, 1) : new(.29f, .32f, .32f, 1));
        Line(x + 1, y + 1, x + w - 2, y + 1, active ? new(.43f, .66f, .65f, 1) : new(.51f, .55f, .52f, 1), 1);
        Line(x + 1, y + h - 1, x + w - 2, y + h - 1, black, 1.2f);
        Line(x + w - 1, y + 2, x + w - 1, y + h - 2, new(.09f, .11f, .115f, 1), 1);
        Stroke(x, y, w, h, learned ? green : new(.34f, .40f, .39f, 1), learned ? 2 : 1);
        if (active) Fill(x + 2, y + h - 3, w - 4, 2, accent);
        Text(label, x + 4, y + 1, w - 8, h - 2, font, text, true, true);
    }
    private void Fill(float x, float y, float w, float h, Color4 color) => target.FillRectangle(new RawRectF(x, y, x + w, y + h), Brush(color));
    private void Stroke(float x, float y, float w, float h, Color4 color, float thickness = 1) => target.DrawRectangle(new RawRectF(x, y, x + w, y + h), Brush(color), thickness);
    private void Line(float x1, float y1, float x2, float y2, Color4 color, float thickness) => target.DrawLine(new System.Numerics.Vector2(x1, y1), new System.Numerics.Vector2(x2, y2), Brush(color), thickness);
    private void Text(string label, float x, float y, float w, float h, float size, Color4 color, bool center = false, bool bold = false)
    {
        float fittedSize = size;
        float estimate = TextWidth(label, size);
        if (estimate > w && w > 0) fittedSize = Math.Max(size * .68f, size * w / estimate);
        var format = Format(fittedSize, center, bold);
        target.DrawText(label ?? "", format, new RawRectF(x, y, x + Math.Max(1, w), y + Math.Max(1, h)), Brush(color), DrawTextOptions.Clip);
    }
    private float TextWidth(string value, float size) => (value?.Length ?? 0) * size * .62f;
    private ID2D1SolidColorBrush Brush(Color4 color)
    {
        string key = $"{color.R:R}|{color.G:R}|{color.B:R}|{color.A:R}";
        if (!brushes.TryGetValue(key, out var brush)) brushes[key] = brush = target.CreateSolidColorBrush(color);
        return brush;
    }
    private IDWriteTextFormat Format(float size, bool center, bool bold)
    {
        // Three flags are encoded in the key's fractional part, keeping stable native format objects.
        float key = size + (center ? .01f : 0) + (bold ? .02f : 0);
        if (formats.TryGetValue(key, out var format)) return format;
        format = writeFactory.CreateTextFormat("Segoe UI", null, bold ? Vortice.DirectWrite.FontWeight.SemiBold : Vortice.DirectWrite.FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, Vortice.DirectWrite.FontStretch.Normal, size, "ja-JP");
        format.TextAlignment = center ? Vortice.DirectWrite.TextAlignment.Center : Vortice.DirectWrite.TextAlignment.Leading;
        format.ParagraphAlignment = ParagraphAlignment.Center;
        format.WordWrapping = WordWrapping.NoWrap;
        formats[key] = format;
        return format;
    }

    private void PointerDown(int px, int py, bool rightButton = false, bool doubleClick = false)
    {
        var (x, y) = ToScene(px, py);
        if (controlRoomMenuName.Length > 0 && (settingsTab || y < MixerStartY || y >= MixerStartY + MixerRowsHeight || x < mixerWidth + 8 || x >= mixerWidth + 8 + RightPaneWidth))
        { controlRoomMenuName = ""; dirty = true; }
        float fullWidth = viewWidth / scale;
        float logTop = LogY;
        if (y >= logTop && y < SceneHeight)
        {
            if (x >= fullWidth - 92 && x < fullWidth - 48) { logCollapsed = !logCollapsed; dirty = true; return; }
            if (x >= fullWidth - 48) { log.Clear(); logScroll = 0; dirty = true; return; }
            return;
        }
        if (y < 38)
        {
            if (x >= 8 && x < 128)
            {
                if (!learning) mappingSnapshot = active.Mappings.ToDictionary(p => p.Key, p => new MidiMap { Kind = p.Value.Kind, Channel = p.Value.Channel, Number = p.Value.Number });
                learning = !learning; learnTarget = ""; dirty = true;
            }
            else if ((learning || mappingSnapshot != null) && x >= 136 && x < 224) { learning = false; learnTarget = ""; mappingSnapshot = null; Save(); SendMidiFeedback(force: true); dirty = true; }
            else if ((learning || mappingSnapshot != null) && x >= 232 && x < 320)
            {
                if (mappingSnapshot != null) active.Mappings = mappingSnapshot.ToDictionary(p => p.Key, p => new MidiMap { Kind = p.Value.Kind, Channel = p.Value.Channel, Number = p.Value.Number });
                mappingSnapshot = null; learning = false; learnTarget = ""; Save(); SendMidiFeedback(force: true); dirty = true;
            }
            return;
        }
        if (y < 72)
        {
            float tabX = 5;
            foreach (var device in settings.Devices)
            {
                float tw = Math.Clamp(TextWidth(device.Name, 13) + 28, 112, 190);
                if (x >= tabX && x <= tabX + tw)
                {
                    bool pageChanged = !ReferenceEquals(active, device);
                    active = device; selectedTab = device.Name; settingsTab = false;
                    if (pageChanged) { channelEditorOpen = false; ClampScrollOffsets(); }
                    if (doubleClick || rightButton)
                    {
                        owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => RenameDevicePage(device)));
                    }
                    else { editingField = ""; editingText = ""; }
                    if (pageChanged || (!doubleClick && !rightButton)) QueryAll(device);
                    dirty = true; return;
                }
                tabX += tw + 2;
            }
            float settingsX = tabX;
            if (x >= settingsX && x <= settingsX + 126) { settingsTab = true; dirty = true; return; }
            float rightActions = viewWidth / scale - 78;
            if (x >= rightActions && x < rightActions + 36) { AddDevice(); return; }
            if (x >= rightActions + 36 && x < rightActions + 76) { RemoveDevice(); return; }
            return;
        }
        if (settingsTab)
        {
            SettingsLayout l = GetSettingsLayout();
            float fieldX = l.DeviceX + 18, selectorX = fieldX + 88, selectorWidth = l.DeviceWidth - 124;
            float menuY = l.DeviceY + 55, menuRowHeight = 27;
            if (connectionMenuOpen && x >= selectorX && x <= selectorX + selectorWidth && y >= menuY && y < menuY + Math.Min(6, settings.Devices.Count - connectionMenuOffset) * menuRowHeight)
            {
                int row = (int)((y - menuY) / menuRowHeight);
                connectionPage = settings.Devices[connectionMenuOffset + row];
                connectionMenuOpen = false; editingField = ""; editingText = ""; dirty = true; return;
            }
            if (x >= selectorX && x <= selectorX + selectorWidth && y >= l.DeviceY + 27 && y <= l.DeviceY + 53)
            {
                connectionMenuOpen = !connectionMenuOpen;
                connectionMenuOffset = Math.Clamp(connectionMenuOffset, 0, Math.Max(0, settings.Devices.Count - 6));
                dirty = true; return;
            }
            if (connectionMenuOpen) connectionMenuOpen = false;
            float portColWidth = (l.DeviceWidth - 48) / 2, receiveX = fieldX + portColWidth + 12;
            if (x >= l.DeviceX + l.DeviceWidth - 112 && x <= l.DeviceX + l.DeviceWidth - 18 && y >= l.DeviceY + 178 && y <= l.DeviceY + 206)
            {
                if (editingField.Length > 0) CommitField(); else ApplyPageConnection();
                return;
            }
            if (x >= fieldX && x <= fieldX + l.DeviceWidth - 36 && y >= l.DeviceY + 80 && y <= l.DeviceY + 108) { editingField = "host"; editingText = connectionPage.Host; SetFocus(hwnd); Invalidate(); return; }
            if (x >= fieldX && x <= fieldX + portColWidth && y >= l.DeviceY + 133 && y <= l.DeviceY + 161) { editingField = "send"; editingText = connectionPage.SendPort.ToString(); SetFocus(hwnd); Invalidate(); return; }
            if (x >= receiveX && x <= receiveX + portColWidth && y >= l.DeviceY + 133 && y <= l.DeviceY + 161) { editingField = "receive"; editingText = connectionPage.ReceivePort.ToString(); SetFocus(hwnd); Invalidate(); return; }
            SettingsClick(x, y); return;
        }
        float leftWidth = mixerWidth + 8;
        if (x >= leftWidth)
        {
            if (!rightButton && TryStartEffectKnob(x - leftWidth, y)) return;
            float scrollbarLeft = leftWidth + RightPaneWidth - RightPaneInset - RightScrollWidth;
            if (x >= scrollbarLeft && x <= scrollbarLeft + RightScrollWidth && y >= MixerStartY + RightPaneInset && y <= MixerStartY + MixerRowsHeight - RightPaneInset)
            {
                float trackY = MixerStartY + RightPaneInset;
                float trackHeight = RightViewportHeight;
                float thumbHeight = VerticalScrollThumb(trackHeight, RightViewportHeight, RightContentHeight);
                float scrollRange = RightScrollRange;
                float thumbTravel = Math.Max(1, trackHeight - thumbHeight);
                float thumbY = trackY + (trackHeight - thumbHeight) * (scrollRange == 0 ? 0 : rightScroll / scrollRange);
                if (y < thumbY) rightScroll = Math.Max(0, rightScroll - MixerRowsHeight * .85f);
                else if (y > thumbY + thumbHeight) rightScroll = Math.Min(scrollRange, rightScroll + MixerRowsHeight * .85f);
                dragStartY = y;
                dragOffset = rightScroll;
                draggingVertical = true;
                SetCapture(hwnd);
                dirty = true;
                return;
            }
            RightClick(x - leftWidth, y); return;
        }
        for (int bus = 0; bus < 3; bus++)
        {
            float by = MixerStartY + bus * MixerRowHeight;
            float contentTop = by + 24, contentBottom = contentTop + 266;
            if (y >= by + MixerRowHeight - 25 && y <= by + MixerRowHeight - 12)
            {
                float barX = 12, barWidth = mixerWidth - 8;
                float contentWidth = BusScrollContentWidth(bus);
                float maxOffset = Math.Max(0, contentWidth - barWidth);
                if (maxOffset > 0)
                {
                    float thumb = Math.Max(36, barWidth * barWidth / Math.Max(barWidth, contentWidth));
                    float thumbTravel = Math.Max(1, barWidth - thumb);
                    float thumbX = barX + thumbTravel * Math.Clamp(horizontalScroll[bus] / maxOffset, 0, 1);
                    if (x < thumbX || x > thumbX + thumb)
                    {
                        float desiredThumbX = Math.Clamp(x - thumb / 2, barX, barX + thumbTravel);
                        horizontalScroll[bus] = (desiredThumbX - barX) / thumbTravel * maxOffset;
                    }
                    draggingHorizontal = true; dragBus = bus; dragStartY = x;
                    dragOffset = horizontalScroll[bus]; SetCapture(hwnd);
                }
                dirty = true; return;
            }
            if (y < contentTop || y > contentBottom) continue;
            string name = bus == 0 ? "input" : bus == 1 ? "playback" : "output";
            var visibleChannels = VisibleChannels(bus);
            int selectedSlot = channelEditorOpen && channelEditorBus == name ? visibleChannels.IndexOf(channelEditorChannel) : -1;
            float editorX = selectedSlot >= 0 ? 16 + (selectedSlot + 1) * StripWidth - horizontalScroll[bus] : -1;
            float editorY = by + 27;
            if (selectedSlot >= 0 && x >= editorX && x < editorX + ChannelEditorWidth && y >= editorY && y < editorY + 258)
            {
                float localX = x - editorX, localY = y - editorY;
                if ((learning || !rightButton) && TryStartInlineChannelKnob(localX, localY, y, rightButton)) { dirty = true; return; }
                ChannelEditorClick(localX, localY, rightButton);
                dirty = true; return;
            }
            int slot = -1;
            float lx = 0;
            for (int i = 0; i < visibleChannels.Count; i++)
            {
                float channelX = 16 + i * StripWidth + (selectedSlot >= 0 && i > selectedSlot ? ChannelEditorWidth : 0) - horizontalScroll[bus];
                if (x >= channelX && x < channelX + StripWidth - 5) { slot = i; lx = x - channelX; break; }
            }
            if (slot < 0 || slot >= visibleChannels.Count) continue;
            int ch = visibleChannels[slot];
            float ly = y - contentTop - 3;
            string control = ly >= 96 && ly < 258 - 35 && lx >= 8 && lx < 20 ? "meter"
                : ly >= 66 && ly < 89 && lx >= 19 && lx < 55 ? "mute"
                : ly >= 66 && ly < 89 && lx >= 57 && lx < 87 ? "solo"
                : ly >= 29 && ly < 63 ? "balpan"
                : ly >= 96 && ly < 258 - 35 && lx >= 20 && lx < 60 ? "faderlin"
                : ly >= 97 && ly < 122 && lx >= 60 ? "details"
                : bus != 1 && ly >= 127 && ly < 152 && lx >= 60 ? "eq"
                : bus != 1 && ly >= 157 && ly < 182 && lx >= 60 ? "dynamics" : "";
            if (learning)
            {
                if (bus == 1 && control.Length == 0) return;
                if (control.Length == 0) control = "details";
                string binding = $"{name}:{ch}:{control}";
                if (rightButton)
                {
                    active.Mappings.Remove(binding);
                    active.Mappings.Remove($"{name}:{control}:{ch}");
                    Save();
                }
                else learnTarget = binding;
                dirty = true; return;
            }
            if (control is "faderlin" or "balpan")
            {
                dragging = true; dragBus = bus; dragChannel = ch; dragControl = control;
                dragFaderSnapshot = control == "faderlin" && bus < 2 ? CaptureRouteSnapshot(name, ch) : null;
                SetCapture(hwnd); PointerMove(px, py); return;
            }
            if (control is "mute" or "solo") { ToggleChannel(name, ch, control); return; }
            if (control is "details" or "eq" or "dynamics")
            {
                string view = control switch { "eq" => "EQ", "dynamics" => "Dynamics", _ => "Settings" };
                string channelName = channelNames.GetValueOrDefault($"/{name}/{ch}/name", $"{name} {ch + 1}");
                if (channelEditorOpen && channelEditorBus == name && channelEditorChannel == ch && channelEditorView == view)
                { channelEditorOpen = false; ClampScrollOffsets(); dirty = true; return; }
                channelEditorOpen = true; channelEditorBus = name; channelEditorChannel = ch;
                channelEditorName = channelName; channelEditorView = view; rightScroll = 0;
                float editorLeft = 16 + (slot + 1) * StripWidth;
                float editorRight = editorLeft + ChannelEditorWidth;
                float scrollMax = Math.Max(0, visibleChannels.Count * StripWidth + ChannelEditorWidth - Math.Max(1, mixerWidth - 8));
                float revealEditor = Math.Max(0, editorRight - (mixerWidth - 8) + 8);
                float keepSettingsVisible = Math.Max(0, editorLeft - 16);
                horizontalScroll[bus] = Math.Clamp(Math.Min(revealEditor, keepSettingsVisible), 0, scrollMax);
                dirty = true;
                return;
            }
        }
    }

    private void PointerMove(int px, int py)
    {
        if (draggingHorizontal && dragBus >= 0)
        {
            var (x, _) = ToScene(px, py);
            float width = mixerWidth - 8, count = VisibleChannels(dragBus).Count;
            float content = BusScrollContentWidth(dragBus), thumb = Math.Max(36, width * width / Math.Max(width, content));
            float range = Math.Max(1, content - width);
            horizontalScroll[dragBus] = Math.Clamp(dragOffset + (x - dragStartY) * range / Math.Max(1, width - thumb), 0, range);
            dirty = true; return;
        }
        if (draggingVertical)
        {
            var (_, y) = ToScene(px, py);
            float trackHeight = RightViewportHeight;
            float thumbHeight = VerticalScrollThumb(trackHeight, RightViewportHeight, RightContentHeight);
            float scrollRange = RightScrollRange;
            float thumbTravel = Math.Max(1, trackHeight - thumbHeight);
            rightScroll = Math.Clamp(dragOffset + (y - dragStartY) * scrollRange / thumbTravel, 0, scrollRange);
            dirty = true; return;
        }
        if (dragging && dragControl == "fxKnob")
        {
            var (_, y) = ToScene(px, py);
            double value = Math.Clamp(dragKnobStartValue + (dragStartY - y) / 180d, 0d, 1d);
            values[dragKnobAddress] = value;
            Send(dragKnobAddress, (float)value);
            dirty = true;
            return;
        }
        if (dragging && dragControl == "channelKnob")
        {
            var (_, y) = ToScene(px, py);
            double value = Math.Clamp(dragKnobStartValue + (dragStartY - y) / 180d, 0d, 1d);
            values[dragKnobAddress] = value;
            Send(dragKnobAddress, (float)value);
            dirty = true;
            return;
        }
        if (dragging && dragControl == "channelScaledKnob")
        {
            var (_, y) = ToScene(px, py);
            double scaledPosition = Math.Clamp(dragKnobStartValue + (dragStartY - y) / 180d, 0d, 1d);
            double value = dragKnobMinimum + scaledPosition * (dragKnobMaximum - dragKnobMinimum);
            values[dragKnobAddress] = value;
            Send(dragKnobAddress, (float)value);
            dirty = true;
            return;
        }
        if (dragging && dragControl == "controlRoomLevel")
        {
            var (_, y) = ToScene(px, py);
            double position = Math.Clamp(dragKnobStartValue + (dragStartY - y) / 180d, 0d, 1d);
            double value = dragKnobMinimum + position * (dragKnobMaximum - dragKnobMinimum);
            values[dragKnobAddress] = value;
            Send(dragKnobAddress, (float)value);
            dirty = true;
            return;
        }
        if (!dragging) return;
        var (_, sy) = ToScene(px, py);
        float localY = sy - (MixerStartY + dragBus * MixerRowHeight + 24 + 3);
        float trackTop = 96, trackBottom = 258 - 35;
        double normalized = Math.Clamp((trackBottom - localY) / (trackBottom - trackTop), 0, 1);
        if (dragControl == "faderlin")
        {
            if (dragBus < 2 && (dragFaderSnapshot == null || dragFaderSnapshot.Routes.Length == 0))
            {
                string routeBus = dragBus == 0 ? "input" : "playback";
                var refreshed = CaptureRouteSnapshot(routeBus, dragChannel);
                if (refreshed.Routes.Length > 0) dragFaderSnapshot = refreshed;
            }
            double maxDb = settings.FaderMaxZeroDb ? 0 : 6;
            double targetDb = Math.Clamp(FaderCurve.DbFromNormalized(normalized * FaderCurve.NormalizedFromDb(maxDb)) ?? -64.8, -64.8, maxDb);
            SetChannelVolume(dragBus == 0 ? "input" : dragBus == 1 ? "playback" : "output", dragChannel, targetDb, dragFaderSnapshot);
        }
        else if (dragControl == "balpan")
        {
            float sx = ToScene(px, py).X;
            float channelX = 16 + VisibleChannels(dragBus).IndexOf(dragChannel) * StripWidth - horizontalScroll[dragBus];
            double pan = Math.Clamp((sx - (channelX + (StripWidth - 5) / 2f)) / 18d, -1, 1);
            SetChannelPan(dragBus == 0 ? "input" : "playback", dragChannel, pan);
        }
        dirty = true;
    }

    private void PointerUp(int px, int py)
    {
        if (controlRoomTalkPressed) { Send(ControlRoomAddress("talkback"), 0f); controlRoomTalkPressed = false; }
        if (draggingVertical) draggingVertical = false;
        if (draggingHorizontal) draggingHorizontal = false;
        if (dragging) dragging = false;
        dragBus = -1; dragChannel = -1; dragControl = "";
        dragFaderSnapshot = null;
        dragKnobAddress = "";
    }

    private void Wheel(int screenX, int screenY, int delta)
    {
        if (hwnd != IntPtr.Zero)
        {
            POINT p = new() { x = screenX, y = screenY };
            Direct2DInterop.ScreenToClient(hwnd, ref p);
            // WM_MOUSEWHEEL carries screen coordinates; map them to this hosted surface,
            // not the outer WPF window, before applying the scene scale.
            screenX = p.x; screenY = p.y;
        }
        var (x, y) = ToScene(screenX, screenY);
        if (settingsTab && connectionMenuOpen)
        {
            connectionMenuOffset = Math.Clamp(connectionMenuOffset - Math.Sign(delta), 0, Math.Max(0, settings.Devices.Count - 6));
            dirty = true; return;
        }
        if (!settingsTab && controlRoomMenuName.Length > 0 && x > mixerWidth + 8)
        {
            float cellW = (RightPaneWidth - 2 * RightPaneInset - 24 - RightColumnGap) / 2;
            int count = ControlRoomRouteOptions(controlRoomMenuName).Count;
            var menu = ControlRoomMenuLayout(RightPaneInset, 0, cellW, controlRoomMenuName, count);
            float menuLocalY = y - MixerStartY - RightPaneInset + rightScroll;
            if (x >= menu.X && x < menu.X + menu.Width && menuLocalY >= menu.Y && menuLocalY < menu.Y + menu.VisibleRows * menu.RowHeight)
            {
                controlRoomMenuOffset = Math.Clamp(controlRoomMenuOffset - Math.Sign(delta), 0, Math.Max(0, count - menu.VisibleRows));
                dirty = true; return;
            }
        }
        if (settingsTab)
        {
            SettingsLayout layout = GetSettingsLayout();
            float colWidth = (layout.MidiWidth - 56) / 2;
            float inputX = layout.MidiX + 18, outputX = inputX + colWidth + 20;
            float rowsY = layout.MidiY + 76, rowPitch = MidiSettingsRowPitch(layout);
            float viewport = Math.Max(rowPitch, layout.MidiHeight - 89);
            if (y >= rowsY && y < rowsY + viewport)
            {
                if (x >= inputX && x <= inputX + colWidth)
                    midiInputScroll = Math.Clamp(midiInputScroll - Math.Sign(delta) * rowPitch * 2, 0,
                        Math.Max(0, WinMmMidi.InputDevices().Length * rowPitch - viewport));
                else if (x >= outputX && x <= outputX + colWidth)
                    midiOutputScroll = Math.Clamp(midiOutputScroll - Math.Sign(delta) * rowPitch * 2, 0,
                        Math.Max(0, WinMmMidi.OutputDevices().Length * rowPitch - viewport));
                dirty = true; return;
            }
        }
        if (x > mixerWidth + 8) rightScroll = Math.Clamp(rightScroll - Math.Sign(delta) * 72, 0, RightScrollRange);
        else if (y < MixerStartY + MixerRowHeight) ScrollBus(0, delta);
        else if (y < MixerStartY + MixerRowHeight * 2) ScrollBus(1, delta);
        else ScrollBus(2, delta);
        dirty = true;
    }

    private void ScrollBus(int bus, int delta)
    {
        float viewport = Math.Max(1, mixerWidth - 8);
        float max = Math.Max(0, BusScrollContentWidth(bus) - viewport);
        horizontalScroll[bus] = Math.Clamp(horizontalScroll[bus] - Math.Sign(delta) * 90, 0, max);
    }

    private bool TryStartEffectKnob(float rightLocalX, float sceneY)
    {
        float localY = sceneY - MixerStartY - RightPaneInset + rightScroll;
        float cellW = (RightPaneWidth - 2 * RightPaneInset - 24 - RightColumnGap) / 2;
        float echoX = RightPaneInset + cellW + RightColumnGap + 10;
        string[] reverb = ["predelay", "roomscale", "lowcut", "highcut", "attack", "hold", "release", "time", "highdamp", "smooth", "volume", "width"];
        string[] echo = ["delay", "feedback", "highcut", "width", "volume"];
        foreach (var (names, gridX, prefix) in new[] { (reverb, RightPaneInset + 10, "/reverb/"), (echo, echoX, "/echo/") })
        {
            for (int i = 0; i < names.Length; i++)
            {
                float x = gridX + (i % 3) * (KnobCellWidth + 4), y = 70 + (i / 3) * 92;
                if (rightLocalX < x || rightLocalX > x + KnobCellWidth || localY < y || localY > y + 60) continue;
                dragKnobAddress = prefix + names[i];
                dragKnobStartValue = Math.Clamp(Num(dragKnobAddress, .5), 0d, 1d);
                dragStartY = sceneY;
                dragControl = "fxKnob";
                dragging = true;
                return true;
            }
        }
        return false;
    }

    private bool TryStartInlineChannelKnob(float editorLocalX, float editorLocalY, float sceneY, bool remove = false)
    {
        float innerX = 6, innerY = 23, innerW = ChannelEditorWidth - 12;
        if (channelEditorView == "Settings")
        {
            var parameters = ChannelSettingsParameters();
            int rows = (parameters.Length + 1) / 2;
            float gap = 4, cellW = (innerW - gap) / 2, rowH = Math.Min(42, (229 - gap * (rows - 1)) / Math.Max(1, rows));
            int col = editorLocalX >= innerX + cellW + gap ? 1 : 0;
            int row = (int)((editorLocalY - innerY) / (rowH + gap));
            int index = col * rows + row;
            if (row >= 0 && row < rows && index < parameters.Length && IsChannelDial(parameters[index]))
            {
                float cellX = innerX + col * (cellW + gap), cellY = innerY + row * (rowH + gap);
                if (editorLocalX >= cellX + 7 && editorLocalX <= cellX + 25 && editorLocalY >= cellY + 13 && editorLocalY <= cellY + rowH)
                    return TryScaledSettingDial(parameters[index], sceneY, remove);
            }
        }
        else if (channelEditorView == "EQ")
        {
            float graphY = innerY + 22, bandsY = graphY + 39 + 4, cellW = (innerW - 9) / 4;
            for (int band = 1; band <= 3; band++)
            {
                float bx = innerX + (band - 1) * (cellW + 3) + 2;
                string[] parts = ["gain", "freq", "q"];
                for (int row = 0; row < 3; row++)
                    if (TryKnobHit(editorLocalX, editorLocalY, bx, bandsY + 35 + row * 39, cellW - 7, $"eq/band{band}{parts[row]}", sceneY, remove)) return true;
            }
            float lowX = innerX + 3 * (cellW + 3) + 2;
            if (TryKnobHit(editorLocalX, editorLocalY, lowX, bandsY + 39, cellW - 7, "lowcut/freq", sceneY, remove) ||
                TryKnobHit(editorLocalX, editorLocalY, lowX, bandsY + 86, cellW - 7, "lowcut/slope", sceneY, remove)) return true;
        }
        else if (channelEditorView == "Dynamics")
        {
            float rowY = innerY + 23 + 38 + 10, cellW = innerW / 3;
            string[] first = ["dynamics/gain", "dynamics/attack", "dynamics/release"];
            for (int i = 0; i < first.Length; i++) if (TryKnobHit(editorLocalX, editorLocalY, innerX + i * cellW, rowY, cellW, first[i], sceneY, remove)) return true;
            float compY = rowY + 42, quarter = innerW / 4;
            string[] comp = ["dynamics/compthres", "dynamics/compratio", "dynamics/expthres", "dynamics/expratio"];
            for (int i = 0; i < comp.Length; i++) if (TryKnobHit(editorLocalX, editorLocalY, innerX + i * quarter, compY + 11, quarter, comp[i], sceneY, remove)) return true;
            float autoY = compY + 51 + 17, autoCell = innerW / 3;
            string[] auto = ["autolevel/maxgain", "autolevel/headroom", "autolevel/risetime"];
            for (int i = 0; i < auto.Length; i++) if (TryKnobHit(editorLocalX, editorLocalY, innerX + i * autoCell, autoY, autoCell, auto[i], sceneY, remove)) return true;
        }
        return false;
    }

    private bool TryScaledSettingDial(string parameter, float sceneY, bool remove)
    {
        if (learning) { SelectChannelLearn(parameter, remove); return true; }
        ChannelDialRange(parameter, out dragKnobMinimum, out dragKnobMaximum);
        dragKnobAddress = ChannelAddress(parameter);
        double current = Num(dragKnobAddress, dragKnobMinimum);
        dragKnobStartValue = double.IsNegativeInfinity(current) ? 0 : Math.Clamp((current - dragKnobMinimum) / (dragKnobMaximum - dragKnobMinimum), 0, 1);
        dragStartY = sceneY; dragControl = "channelScaledKnob"; dragging = true;
        return true;
    }

    private bool TryKnobHit(float x, float y, float left, float top, float width, string parameter, float sceneY, bool remove = false)
    {
        if (x < left || x > left + width || y < top + 1 || y > top + 38) return false;
        if (learning) { SelectChannelLearn(parameter, remove); return true; }
        dragKnobAddress = ChannelAddress(parameter);
        dragKnobStartValue = Math.Clamp(Num(dragKnobAddress, .5), 0d, 1d);
        dragStartY = sceneY; dragControl = "channelKnob"; dragging = true;
        return true;
    }

    private void ClampScrollOffsets()
    {
        for (int bus = 0; bus < 3; bus++)
        {
            float max = Math.Max(0, BusScrollContentWidth(bus) - Math.Max(1, mixerWidth - 8));
            horizontalScroll[bus] = Math.Clamp(horizontalScroll[bus], 0, max);
        }
        rightScroll = Math.Clamp(rightScroll, 0, RightScrollRange);
    }

    private float BusScrollContentWidth(int bus)
    {
        string name = bus == 0 ? "input" : bus == 1 ? "playback" : "output";
        var channels = VisibleChannels(bus);
        return channels.Count * StripWidth + (channelEditorOpen && channelEditorBus == name && channels.Contains(channelEditorChannel) ? ChannelEditorWidth : 0);
    }

    private (float X, float Y) ToScene(int px, int py)
    {
        float pixelDip = 96f / Math.Max(96, GetDpiForWindow(hwnd));
        return (px * pixelDip / scale, py * pixelDip / scale);
    }
    private void RightClick(float x, float y)
    {
        float localY = y - MixerStartY - RightPaneInset + rightScroll;
        float cellW = (RightPaneWidth - 2 * RightPaneInset - 24 - RightColumnGap) / 2;
        float rightX = RightPaneInset + cellW + RightColumnGap;
        if (controlRoomMenuName.Length > 0)
        {
            var options = ControlRoomRouteOptions(controlRoomMenuName);
            var menu = ControlRoomMenuLayout(RightPaneInset, 0, cellW, controlRoomMenuName, options.Count);
            controlRoomMenuOffset = Math.Clamp(controlRoomMenuOffset, 0, Math.Max(0, options.Count - menu.VisibleRows));
            if (x >= menu.X && x < menu.X + menu.Width && localY >= menu.Y && localY < menu.Y + menu.VisibleRows * menu.RowHeight)
            {
                int optionIndex = controlRoomMenuOffset + (int)((localY - menu.Y) / menu.RowHeight);
                if (optionIndex < options.Count)
                {
                    string address = ControlRoomAddress(controlRoomMenuName);
                    float value = options[optionIndex].Channel;
                    values[address] = value;
                    Send(address, value);
                }
                controlRoomMenuName = ""; dirty = true; return;
            }
            controlRoomMenuName = "";
        }
        const float controlRoomStart = RightControlRoomOffset + ControlRoomContentTop;
        const float roomGap = 6;
        float roomX = RightPaneInset + 10, roomWidth = cellW - 20, roomCellW = (roomWidth - roomGap) / 2;
        int roomRows = ControlRoomLeftColumnRows;
        int controlCol = (int)((x - roomX) / (roomCellW + roomGap));
        int visibleRows = controlCol == 0 ? roomRows : ControlRoomNames.Length - roomRows;
        float relativeRoomY = localY - controlRoomStart;
        int controlRow = -1;
        if (controlCol is 0 or 1)
            for (int row = 0; row < visibleRows; row++)
                if (relativeRoomY >= ControlRoomRowTop(controlCol, row) && relativeRoomY < ControlRoomRowTop(controlCol, row) + ControlRoomRowHeight(controlCol, row))
                { controlRow = row; break; }
        if (controlRow >= 0 && controlRow < visibleRows && controlCol is 0 or 1 &&
            x >= roomX + controlCol * (roomCellW + roomGap) && x <= roomX + controlCol * (roomCellW + roomGap) + roomCellW &&
            relativeRoomY >= ControlRoomRowTop(controlCol, controlRow) && relativeRoomY < ControlRoomRowTop(controlCol, controlRow) + ControlRoomRowHeight(controlCol, controlRow))
        {
            int index = controlCol == 0 ? controlRow : roomRows + controlRow;
            if (index < ControlRoomNames.Length)
            {
                string name = ControlRoomNames[index], address = ControlRoomAddress(name);
                if (IsControlRoomRoute(name)) { controlRoomMenuName = name; controlRoomMenuOffset = 0; dirty = true; return; }
                else if (name == "recall") Send(address, null);
                else if (name == "talkback") { Send(address, 1f); controlRoomTalkPressed = true; }
                else if (IsControlRoomToggle(name)) ToggleControlRoom(address);
                else if (IsControlRoomLevel(name))
                {
                    if (x < roomX + controlCol * (roomCellW + roomGap) + 48) return;
                    dragKnobAddress = address;
                    dragKnobMinimum = -60;
                    dragKnobMaximum = 0;
                    double current = values.TryGetValue(address, out var raw) ? Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture) : -20;
                    dragKnobStartValue = Math.Clamp((current - dragKnobMinimum) / (dragKnobMaximum - dragKnobMinimum), 0d, 1d);
                    dragStartY = y;
                    dragControl = "controlRoomLevel";
                    dragging = true;
                    dirty = true; return;
                }
                else
                {
                    editingField = "controlRoom:" + name;
                    editingText = values.TryGetValue(address, out var current)
                        ? Convert.ToString(current, System.Globalization.CultureInfo.InvariantCulture) ?? ""
                        : "";
                    SetFocus(hwnd); Invalidate(); return;
                }
                dirty = true; return;
            }
        }
        if (localY >= 28 && localY < 50 && x >= RightPaneInset + 10 && x < RightPaneInset + 78)
        {
            ToggleEffect("/reverb/enable");
        }
        else if (localY >= 28 && localY < 50 && x >= rightX + 10 && x < rightX + 78)
        {
            ToggleEffect("/echo/enable");
        }
        else if (localY >= RightRecorderOffset + RightCompactContentTop && localY < RightRecorderOffset + RightCompactContentTop + 22 && x >= rightX + 10 && x < rightX + 250)
        {
            string[] commands = ["/durec/previous", "/durec/stop", "/durec/play", "/durec/pause", "/durec/record", "/durec/next"];
            int button = Math.Clamp((int)((x - rightX - 10) / 40), 0, 5);
            Send(commands[button], 1f);
        }
        else if (localY >= RightSnapshotsOffset + RightCompactContentTop && localY < RightSnapshotsOffset + RightCompactContentTop + 8 * 26 && x >= rightX + 10)
        {
            int row = Math.Clamp((int)((localY - RightSnapshotsOffset - RightCompactContentTop) / 26), 0, 7) + 1;
            float localX = x - rightX - 10;
            Send(localX < 74 ? $"/snapshot/load/{row}" : $"/snapshot/save/{row}", null);
        }
        else if (localY >= RightGroupsOffset + RightCompactContentTop + 24 && localY < RightGroupsOffset + RightCompactContentTop + 144 && x >= rightX + 30 && x < rightX + 10 + 180)
        {
            float localX = x - rightX - 10;
            int row = Math.Clamp((int)((localY - RightGroupsOffset - RightCompactContentTop - 24) / 30), 0, 3) + 1;
            int col = localX < 70 ? 0 : localX < 125 ? 1 : 2;
            Send($"/{(col == 0 ? "mutegroup" : col == 1 ? "sologroup" : "fadergroup")}/{row}", 1f);
        }
        else if (localY >= RightGroupsOffset + RightCompactContentTop + 146 && localY < RightGroupsOffset + RightCompactContentTop + 166 &&
                 x >= rightX + 10 + 58 && x < rightX + 10 + 142)
        {
            for (int row = 1; row <= 4; row++)
                foreach (string group in new[] { "mutegroup", "sologroup", "fadergroup" }) Send($"/{group}/{row}", 0f);
        }
        dirty = true;
    }

    private void ToggleControlRoom(string address)
    {
        bool next = !Bool(address);
        values[address] = next;
        Send(address, next ? 1f : 0f);
    }

    private void ChannelEditorClick(float x, float y, bool rightButton = false)
    {
        const float innerX = 6, innerY = 23, contentHeight = 229;
        float innerWidth = ChannelEditorWidth - 12;
        if (channelEditorView == "Settings")
        {
            var parameters = ChannelSettingsParameters();
            int rows = (parameters.Length + 1) / 2;
            float gap = 4, cellW = (innerWidth - gap) / 2, rowH = Math.Min(42, (contentHeight - gap * (rows - 1)) / Math.Max(1, rows));
            int col = x >= innerX + cellW + gap ? 1 : 0;
            int row = (int)((y - innerY) / (rowH + gap));
            int index = col * rows + row;
            if (x >= innerX && x <= innerX + innerWidth && y >= innerY && row >= 0 && row < rows && index < parameters.Length)
            {
                string param = parameters[index], address = ChannelAddress(param);
                float cellX = innerX + col * (cellW + gap), cellY = innerY + row * (rowH + gap);
                if (IsChannelToggle(param) && x >= cellX + cellW - 33 && y >= cellY && y <= cellY + rowH)
                    ToggleChannelOrLearn(param, rightButton);
                else if (!IsChannelDial(param) && x >= cellX + 5 && y >= cellY + rowH - 20)
                {
                    if (learning) SelectChannelLearn(param, rightButton);
                    else if (rightButton) return;
                    else { editingField = "channelParam:" + address; editingText = ChannelValueText(address) == "—" ? "" : ChannelValueText(address); SetFocus(hwnd); }
                }
            }
            return;
        }
        if (channelEditorView is "EQ" or "Room EQ")
        {
            if (channelEditorView == "Room EQ" && channelEditorBus == "output")
            {
                float roomX = innerX, roomY = innerY + 29, cellW = (innerWidth - 8) / 3, cellH = (contentHeight - 29 - 36) / 3;
                if (x >= roomX && x <= roomX + innerWidth && y >= roomY && y <= roomY + 22)
                { ToggleChannelOrLearn("roomeq/enable", rightButton); return; }
                if (x >= roomX && x <= roomX + innerWidth && y >= roomY + 30)
                {
                    int col = Math.Clamp((int)((x - roomX) / (cellW + 4)), 0, 2);
                    int row = Math.Clamp((int)((y - roomY - 30) / (cellH + 4)), 0, 2);
                    float cellX = roomX + col * (cellW + 4), cellY = roomY + 30 + row * (cellH + 4);
                    int band = row * 3 + col + 1, line = Math.Clamp((int)((y - cellY - 14) / 12), 0, 2);
                    if (y >= cellY + 14 && x >= cellX + 20)
                    {
                        string part = line switch { 0 => "gain", 1 => "freq", _ => "q" };
                        string parameter = $"roomeq/band{band}{part}", address = ChannelAddress(parameter);
                        if (learning) SelectChannelLearn(parameter, rightButton);
                        else if (!rightButton) { editingField = "channelParam:" + address; editingText = ChannelValueText(address) == "—" ? "" : ChannelValueText(address); SetFocus(hwnd); }
                    }
                }
                return;
            }
            else
            {
                if (x >= innerX + 132 && x <= innerX + 180 && y >= innerY && y <= innerY + 18)
                { ToggleChannelOrLearn("eq/enable", rightButton); return; }
                float graphY = innerY + 22, bandsY = graphY + 39 + 4, cellW = (innerWidth - 9) / 4;
                for (int band = 1; band <= 3; band++)
                {
                    float bandX = innerX + (band - 1) * (cellW + 3);
                    if (band is 1 or 3 && x >= bandX + 3 && x <= bandX + cellW - 6 &&
                        y >= bandsY + 18 && y <= bandsY + 33)
                    { CycleChannelParameter($"eq/band{band}type", rightButton); return; }
                }
                float lowX = innerX + 3 * (cellW + 3);
                if (x >= lowX + 5 && x <= lowX + cellW - 7 && y >= bandsY + 18 && y <= bandsY + 33)
                    ToggleChannelOrLearn("lowcut/enable", rightButton);
            }
            return;
        }
        if (channelEditorView == "Dynamics" && x >= innerX && x <= innerX + 58 && y >= innerY && y <= innerY + 18)
        { ToggleChannelOrLearn("dynamics/enable", rightButton); return; }
        float rowY = innerY + 23 + 38 + 10, compY = rowY + 42, autoY = compY + 51;
        if (x >= innerX && x <= innerX + innerWidth && y >= autoY && y <= autoY + 17)
            ToggleChannelOrLearn("autolevel/enable", rightButton);
    }

    private void SelectChannelLearn(string parameter, bool remove = false)
    {
        string current = $"{channelEditorBus}:{channelEditorChannel}:{parameter}";
        string legacy = $"{channelEditorBus}:{parameter}:{channelEditorChannel}";
        if (learning && remove)
        {
            active.Mappings.Remove(current); active.Mappings.Remove(legacy); Save(); learnTarget = "";
        }
        else if (learning) learnTarget = current;
    }

    private void ToggleChannelOrLearn(string parameter, bool remove = false)
    {
        if (learning) { SelectChannelLearn(parameter, remove); return; }
        if (remove) return;
        ToggleChannelParameter(parameter);
    }

    private void ToggleChannelParameter(string parameter)
    {
        string address = ChannelAddress(parameter);
        values[address] = !Bool(address);
        Send(address, Bool(address) ? 1f : 0f);
    }

    private void EditChannelParameter(string parameter, bool remove)
    {
        if (learning) { SelectChannelLearn(parameter, remove); return; }
        if (remove) return;
        string address = ChannelAddress(parameter);
        editingField = "channelParam:" + address;
        editingText = ChannelValueText(address) == "—" ? "" : ChannelValueText(address);
        SetFocus(hwnd);
    }

    private void CycleChannelParameter(string parameter, bool remove)
    {
        if (learning) { SelectChannelLearn(parameter, remove); return; }
        if (remove) return;
        string address = ChannelAddress(parameter);
        int next = ((int)Math.Round(Num(address, 0)) + 1) % 3;
        values[address] = next; Send(address, next);
    }

    private void ToggleEffect(string address)
    {
        bool next = !Bool(address);
        values[address] = next;
        Send(address, next ? 1f : 0f);
    }
    private void HandleChar(char ch)
    {
        if (editingField.Length == 0) return;
        if (ch is '\r' or '\n') { CommitField(); return; }
        if (ch == '\b') { if (editingText.Length > 0) editingText = editingText[..^1]; }
        else if (!char.IsControl(ch)) editingText += ch;
        Invalidate();
    }

    private void BeginRenameActivePage()
    {
        if (settingsTab || active == null) return;
        var device = active;
        owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => RenameDevicePage(device)));
    }

    private void RenameDevicePage(DeviceProfile device)
    {
        var nameBox = new TextBox
        {
            Text = device.Name,
            MinWidth = 280,
            Margin = new Thickness(0, 8, 0, 14),
            Padding = new Thickness(7, 4, 7, 4),
            FontSize = 14,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(40, 51, 55)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(104, 130, 138))
        };
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var apply = new Button { Content = "Apply", MinWidth = 82, Padding = new Thickness(12, 5, 12, 5), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", MinWidth = 82, Padding = new Thickness(12, 5, 12, 5), IsCancel = true };
        buttons.Children.Add(apply);
        buttons.Children.Add(cancel);
        var content = new StackPanel { Margin = new Thickness(16) };
        content.Children.Add(new TextBlock { Text = "Page name", Foreground = System.Windows.Media.Brushes.White });
        content.Children.Add(nameBox);
        content.Children.Add(buttons);
        var dialog = new Window
        {
            Title = "Rename device page",
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 39, 42)),
            Content = content
        };
        apply.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { nameBox.Focus(); nameBox.SelectAll(); };
        if (dialog.ShowDialog() != true) return;
        string requestedName = nameBox.Text.Trim();
        if (requestedName.Length == 0)
        {
            MessageBox.Show(owner, "Page name cannot be empty.", "Rename device page", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        device.Name = UniqueName(requestedName, device);
        device.NameCustomized = true;
        if (ReferenceEquals(active, device)) selectedTab = device.Name;
        Save();
        Invalidate();
    }

    private void CommitField()
    {
        if (editingField.StartsWith("channelParam:", StringComparison.Ordinal))
        {
            string address = editingField["channelParam:".Length..];
            if (!float.TryParse(editingText, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float channelValue) || !float.IsFinite(channelValue))
            { status = "Enter a numeric channel value"; editingField = ""; editingText = ""; Invalidate(); return; }
            values[address] = channelValue; Send(address, channelValue);
            editingField = ""; editingText = ""; Invalidate(); return;
        }
        if (editingField.StartsWith("controlRoom:", StringComparison.Ordinal))
        {
            string name = editingField["controlRoom:".Length..];
            if (!float.TryParse(editingText, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float controlValue) || !float.IsFinite(controlValue))
            {
                status = "Enter a numeric Control Room value";
                editingField = ""; editingText = ""; Invalidate(); return;
            }
            string address = ControlRoomAddress(name);
            values[address] = controlValue;
            Send(address, controlValue);
            editingField = ""; editingText = ""; Invalidate(); return;
        }
        if (editingField == "deviceName")
        {
            string requestedName = editingText.Trim();
            if (requestedName.Length == 0) { status = "Page name cannot be empty"; editingField = ""; editingText = ""; Invalidate(); return; }
            active.Name = UniqueName(requestedName, active);
            active.NameCustomized = true;
            selectedTab = active.Name;
            editingField = ""; editingText = ""; Save(); Invalidate(); return;
        }
        if (editingField == "receive" && int.TryParse(editingText, out int requestedReceivePort) &&
            settings.Devices.Any(device => !ReferenceEquals(device, connectionPage) && device.ReceivePort == requestedReceivePort))
        {
            status = "Each device page needs a unique receive port";
            editingField = ""; editingText = ""; Invalidate(); return;
        }
        switch (editingField)
        {
            case "host": connectionPage.Host = editingText.Trim(); break;
            case "send" when int.TryParse(editingText, out int sendPort) && sendPort is > 0 and <= 65535: connectionPage.SendPort = sendPort; break;
            case "receive" when int.TryParse(editingText, out int receivePort) && receivePort is > 0 and <= 65535: connectionPage.ReceivePort = receivePort; break;
            default: status = "Invalid connection value"; editingField = ""; editingText = ""; Invalidate(); return;
        }
        editingField = ""; editingText = ""; Save();
        foreach (var receiver in receivers.Values) receiver.Dispose();
        receivers.Clear();
        StartOsc();
        if (!ReferenceEquals(connectionPage, active)) QueryAll(connectionPage);
        Invalidate();
    }

    private void ApplyPageConnection()
    {
        Save();
        foreach (var receiver in receivers.Values) receiver.Dispose();
        receivers.Clear();
        StartOsc();
        if (!ReferenceEquals(connectionPage, active)) QueryAll(connectionPage);
        Invalidate();
    }

    private void ToggleMidiDevice(bool input, int index, string name)
    {
        var list = input ? settings.MidiInputs : settings.MidiOutputs;
        string key = $"{index}|{name}";
        if (!list.Remove(key)) list.Add(key);
        Save(); ConnectMidi(); SendMidiFeedback(force: true); dirty = true;
    }

    private void DisconnectMidi()
    {
        foreach (var midi in midiInputs) midi.Dispose(); midiInputs.Clear();
        foreach (var midi in midiOutputs) midi.Dispose(); midiOutputs.Clear();
        midiButtonsDown.Clear();
        midiFeedbackSent.Clear();
    }

    private void ConnectMidi()
    {
        DisconnectMidi();
        foreach (var device in WinMmMidi.InputDevices())
        {
            if (!settings.MidiInputs.Contains($"{device.Index}|{device.Name}")) continue;
            var midi = new WinMmMidi();
            midi.Received += message => midiIncoming.Enqueue(message);
            midi.Error += error => incoming.Enqueue((null, new OscMessage("/app/error", error)));
            try { midi.OpenInput(device.Index); midiInputs.Add(midi); AddLog($"MIDI input connected: {device.Name}"); }
            catch (Exception ex) { AddLog($"MIDI input {device.Name}: {ex.Message}"); midi.Dispose(); }
        }
        foreach (var device in WinMmMidi.OutputDevices())
        {
            if (!settings.MidiOutputs.Contains($"{device.Index}|{device.Name}")) continue;
            var midi = new WinMmMidi();
            midi.Error += error => incoming.Enqueue((null, new OscMessage("/app/error", error)));
            try { midi.OpenOutput(device.Index); midiOutputs.Add(midi); }
            catch (Exception ex) { AddLog($"MIDI output {device.Name}: {ex.Message}"); midi.Dispose(); }
        }
    }

    private void SendMidiFeedback(bool force = false)
    {
        if (midiOutputs.Count == 0) return;
        foreach (var item in active.Mappings)
        {
            MidiMap map = item.Value;
            if (!TryParseChannelMappingKey(item.Key, out string bus, out int channel, out string parameter) ||
                channel < 0 || !responding.GetValueOrDefault($"{bus}|{channel}") || unavailable.Contains($"{bus}|{channel}")) continue;
            if (!TryGetMappedMidiValue(bus, channel, parameter, out double normalized)) continue;

            if (!TryBuildMidiFeedback(map, normalized, out int status, out int data1, out int data2)) continue;

            int packed = status | (data1 << 8) | (data2 << 16);
            string feedbackKey = $"{active.Name}|{item.Key}|{map.Kind}|{map.Channel}|{map.Number}";
            if (!force && midiFeedbackSent.TryGetValue(feedbackKey, out int previous) && previous == packed) continue;
            foreach (var output in midiOutputs) output.Send(status, data1, data2);
            midiFeedbackSent[feedbackKey] = packed;
        }
    }

    private static bool TryBuildMidiFeedback(MidiMap map, double normalized, out int status, out int data1, out int data2)
    {
        normalized = Math.Clamp(normalized, 0, 1);
        int value = (int)Math.Round(normalized * 127, MidpointRounding.AwayFromZero);
        data1 = map.Number & 0x7f;
        data2 = value;
        if (map.Kind == "cc") status = 0xb0 | (map.Channel & 0x0f);
        else if (map.Kind == "note") status = value == 0 ? 0x80 | (map.Channel & 0x0f) : 0x90 | (map.Channel & 0x0f);
        else if (map.Kind == "pb")
        {
            int bend = (int)Math.Round(normalized * 16383, MidpointRounding.AwayFromZero);
            status = 0xe0 | (map.Channel & 0x0f);
            data1 = bend & 0x7f;
            data2 = (bend >> 7) & 0x7f;
        }
        else { status = data1 = data2 = 0; return false; }
        return true;
    }

    private bool TryGetMappedMidiValue(string bus, int channel, string parameter, out double normalized)
    {
        normalized = 0;
        string prefix = $"/{bus}/{channel}/";
        if (parameter == "faderlin")
        {
            string routePrefix = $"{bus}|{channel}|";
            bool hasReadback = routeDb.Keys.Any(key => key.StartsWith(routePrefix, StringComparison.Ordinal));
            if (!hasReadback && !values.ContainsKey(prefix + "volume") && !values.ContainsKey(prefix + "faderlin")) return false;
            double db = ChannelDb(bus, channel);
            if (double.IsNaN(db)) return false;
            if (double.IsNegativeInfinity(db)) { normalized = 0; return true; }
            double maxDb = settings.FaderMaxZeroDb ? 0 : 6;
            normalized = Math.Clamp(FaderCurve.NormalizedFromDb(db) / FaderCurve.NormalizedFromDb(maxDb), 0, 1);
            return true;
        }
        if (parameter == "meter")
        {
            string meterAddress = $"/level/{bus switch { "input" => "in", "playback" => "pb", _ => "out" }}/{channel}";
            if (!settings.MeterDisplay || !values.TryGetValue(meterAddress, out var raw)) return false;
            try
            {
                double meterDb = Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
                normalized = Math.Clamp((meterDb + 60d) / 60d, 0d, 1d);
                return true;
            }
            catch { return false; }
        }
        if (parameter == "balpan")
        {
            if (!values.TryGetValue(prefix + "balpan", out var raw)) return false;
            try { normalized = Math.Clamp((Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture) + 1) / 2, 0, 1); return true; }
            catch { return false; }
        }
        if (parameter is "mute" or "solo")
        {
            if (!values.TryGetValue(prefix + parameter, out var raw)) return false;
            try { normalized = Convert.ToBoolean(raw, System.Globalization.CultureInfo.InvariantCulture) ? 1 : 0; return true; }
            catch { return false; }
        }
        return false;
    }

    private bool ApplyMidi(MidiInput message)
    {
        int type = message.Status & 0xf0, channel = message.Status & 0x0f;
        if (type == 0x90 && message.Data2 == 0) type = 0x80;
        if (learning && learnTarget.Length > 0)
        {
            string kind = type switch { 0xb0 => "cc", 0x90 or 0x80 => "note", 0xe0 => "pb", _ => "" };
            if (kind.Length == 0) return false;
            if (TryParseChannelMappingKey(learnTarget, out string learnBus, out int learnChannel, out string learnParameter))
                active.Mappings.Remove($"{learnBus}:{learnParameter}:{learnChannel}");
            active.Mappings[learnTarget] = new MidiMap { Kind = kind, Channel = channel, Number = kind == "pb" ? 0 : message.Data1 };
            AddLog($"MIDI Learn assigned {learnTarget} ← {kind} ch {channel + 1} #{message.Data1}");
            learnTarget = ""; Save(); SendMidiFeedback(force: true); dirty = true; return true;
        }
        bool buttonPress = false;
        if (type == 0xb0 || type is 0x90 or 0x80)
        {
            string buttonKey = $"{(type == 0xb0 ? "cc" : "note")}:{channel}:{message.Data1}";
            bool down = type == 0xb0 ? message.Data2 > 0 : type == 0x90;
            if (down) buttonPress = midiButtonsDown.Add(buttonKey);
            else midiButtonsDown.Remove(buttonKey);
        }
        foreach (var item in active.Mappings)
        {
            MidiMap map = item.Value;
            if (map.Channel != channel) continue;
            float normalized;
            if (map.Kind == "cc" && type == 0xb0 && map.Number == message.Data1) normalized = message.Data2 / 127f;
            else if (map.Kind == "note" && map.Number == message.Data1 && type is 0x90 or 0x80) normalized = type == 0x90 ? 1 : 0;
            else if (map.Kind == "pb" && type == 0xe0) normalized = ((message.Data2 << 7) | message.Data1) / 16383f;
            else continue;
            if (!TryParseChannelMappingKey(item.Key, out string bus, out int ch, out string parameter)) continue;
            // Meter mappings are feedback-only: incoming MIDI must never alter OSC meter data.
            if (parameter == "meter") continue;
            if (parameter == "faderlin")
            {
                double max = settings.FaderMaxZeroDb ? 0 : 6;
                double db = FaderCurve.DbFromNormalized(normalized * FaderCurve.NormalizedFromDb(max)) ?? -64.8;
                SetChannelVolume(bus, ch, db);
            }
            else if (parameter == "balpan") SetChannelPan(bus, ch, normalized * 2 - 1);
            else if (parameter is "mute" or "solo")
            {
                // Momentary MIDI buttons send On (often 127) and Off (0).
                // Toggle once on the rising edge; the release only rearms the button.
                if (buttonPress) ToggleChannel(bus, ch, parameter);
            }
            dirty = true;
        }
        return true;
    }

    private void SettingsClick(float x, float y)
    {
        SettingsLayout l = GetSettingsLayout();
        float actionY = l.AppY + l.AppHeight - 48, actionWidth = Math.Min(220, (l.AppWidth - 54) / 2);
        if (y >= actionY && y <= actionY + 32 && x >= l.AppX + 18 && x <= l.AppX + 18 + actionWidth) { ExportSettings(); return; }
        if (y >= actionY && y <= actionY + 32 && x >= l.AppX + 30 + actionWidth && x <= l.AppX + 30 + 2 * actionWidth) { ImportSettings(); return; }
        if (x >= l.MidiX + l.MidiWidth - 174 && x <= l.MidiX + l.MidiWidth - 18 && y >= l.MidiY + 8 && y <= l.MidiY + 36)
        { ConnectMidi(); SendMidiFeedback(force: true); dirty = true; return; }

        float colGap = 20, optionColWidth = (l.AppWidth - 56 - colGap) / 2;
        float leftOptionX = l.AppX + 18, rightOptionX = leftOptionX + optionColWidth + colGap, optionY = l.AppY + 48;
        if (HitOption(x, y, leftOptionX, optionY, optionColWidth)) { settings.Startup = !settings.Startup; SetStartup(settings.Startup); Save(); dirty = true; return; }
        if (HitOption(x, y, rightOptionX, optionY, optionColWidth)) { settings.StartMinimized = !settings.StartMinimized; Save(); dirty = true; return; }
        if (HitOption(x, y, leftOptionX, optionY + 42, optionColWidth)) { settings.MinimizeToTray = !settings.MinimizeToTray; Save(); dirty = true; return; }
        if (HitOption(x, y, rightOptionX, optionY + 42, optionColWidth)) { settings.MeterDisplay = !settings.MeterDisplay; Save(); dirty = true; return; }
        if (HitOption(x, y, leftOptionX, optionY + 84, optionColWidth)) { settings.FaderMaxZeroDb = !settings.FaderMaxZeroDb; Save(); dirty = true; return; }

        float midiColWidth = (l.MidiWidth - 56) / 2, inputX = l.MidiX + 18, outputX = inputX + midiColWidth + 20;
        float listY = l.MidiY + 76, rowPitch = MidiSettingsRowPitch(l);
        float listViewportHeight = Math.Max(rowPitch, l.MidiHeight - 89);
        if (x >= inputX && x <= inputX + midiColWidth && y >= listY && y < listY + listViewportHeight)
        {
            int index = (int)((y - listY + midiInputScroll) / rowPitch); var devices = WinMmMidi.InputDevices();
            if (index < devices.Length) ToggleMidiDevice(true, devices[index].Index, devices[index].Name);
            return;
        }
        if (x >= outputX && x <= outputX + midiColWidth && y >= listY && y < listY + listViewportHeight)
        {
            int index = (int)((y - listY + midiOutputScroll) / rowPitch); var devices = WinMmMidi.OutputDevices();
            if (index < devices.Length) ToggleMidiDevice(false, devices[index].Index, devices[index].Name);
        }
    }

    private static bool HitOption(float x, float y, float optionX, float optionY, float optionWidth)
        => x >= optionX && x <= optionX + optionWidth && y >= optionY && y <= optionY + 30;

    private void DrawVerticalScroll(float x, float y, float viewportHeight, float contentHeight)
    {
        Fill(x, y, RightScrollWidth, viewportHeight, black);
        float thumb = VerticalScrollThumb(viewportHeight, viewportHeight, contentHeight);
        float max = Math.Max(1, contentHeight - viewportHeight);
        Fill(x + 2, y + (viewportHeight - thumb) * Math.Clamp(rightScroll / max, 0, 1), 6, thumb, muted);
    }

    private static float VerticalScrollThumb(float trackHeight, float viewportHeight, float contentHeight)
        => Math.Max(38, trackHeight * viewportHeight / contentHeight);

    private void Invalidate() { dirty = true; if (hwnd != IntPtr.Zero) InvalidateRect(hwnd, IntPtr.Zero, false); }
    private void DrainOsc()
    {
        bool changed = false;
        while (incoming.TryDequeue(out var item))
            if (item.Profile == null || ReferenceEquals(item.Profile, active)) changed |= ApplyOsc(item.Message);
        while (midiIncoming.TryDequeue(out var message)) changed |= ApplyMidi(message);
        if (changed)
        {
            if (!awaitingInitialState) SendMidiFeedback();
            dirty = true;
        }
    }
    private bool ApplyOsc(OscMessage message)
    {
        string address = message.Address;
        if (address.StartsWith("/app/error", StringComparison.Ordinal)) { AddLog(address + " " + message.Value); return false; }
        if (address.StartsWith("/level/", StringComparison.Ordinal) && message.Value != null)
        {
            var meterParts = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (meterParts.Length == 3)
            {
                string bus = meterParts[1] switch { "in" or "input" => "input", "pb" or "playback" => "playback", "out" or "output" => "output", _ => "" };
                if (bus.Length > 0 && int.TryParse(meterParts[2], out int meterChannel)) address = $"/level/{bus}/{meterChannel}";
            }
            if (!values.TryGetValue(address, out var oldMeter) || !Equals(oldMeter, message.Value)) { values[address] = message.Value; return true; }
            return false;
        }
        if (address.StartsWith("/status/", StringComparison.Ordinal))
        {
            string value = message.Value?.ToString() ?? "";
            bool statusChanged = loggedStatus.GetValueOrDefault(address)?.ToString() != value;
            if (loggedStatus.GetValueOrDefault(address)?.ToString() != value)
            {
                loggedStatus[address] = message.Value;
                AddLog($"{address}  {value}");
            }
            if (address == "/status/device" && message.Value is string deviceName && !active.NameCustomized)
            {
                active.Model = deviceName;
                string name = UniqueName(deviceName, active);
                active.Name = name;
                selectedTab = name;
                Save();
            }
            else if (address == "/status/device" && message.Value is string detectedModel) active.Model = detectedModel;
            string nextStatus = $"{active.Name} · {address[("/status/".Length)..]} {value}";
            bool connectionChanged = status != nextStatus;
            status = nextStatus;
            return statusChanged || connectionChanged;
        }
        if (address.StartsWith("/controlroom/", StringComparison.Ordinal) && message.Value != null)
        {
            if (!values.TryGetValue(address, out var oldControlRoom) || !Equals(oldControlRoom, message.Value))
            { values[address] = message.Value; return true; }
            return false;
        }
        if (ShouldLog(address)) AddLog($"{address}  {message.Value}");
        string[] parts = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool stateChanged = false;
        if (parts.Length >= 3 && parts[0] is "input" or "playback" or "output" && int.TryParse(parts[1], out int channel))
        {
            string bus = parts[0];
            string responseKey = $"{bus}|{channel}";
            if (!responding.GetValueOrDefault(responseKey)) { responding[responseKey] = true; stateChanged = true; }
            if (unavailable.Remove(responseKey)) stateChanged = true;
            int max = bus == "input" ? statusChannelMaxIn : bus == "playback" ? statusChannelMaxPb : statusChannelMaxOut;
            if (channel > max)
            {
                if (bus == "input") statusChannelMaxIn = channel; else if (bus == "playback") statusChannelMaxPb = channel; else statusChannelMaxOut = channel;
            }
            if (parts.Length == 3 && parts[2] == "name" && message.Value is string name)
            {
                if (channelNames.GetValueOrDefault(address) != name) { channelNames[address] = name; stateChanged = true; }
            }
            else if (message.Value != null && (!values.TryGetValue(address, out var previousValue) || !Equals(previousValue, message.Value)))
            { values[address] = message.Value; stateChanged = true; }
        }
        if (parts.Length == 5 && parts[0] == "mix" && (parts[1] is "in" or "pb") && (parts[^1] is "fader" or "faderlin") &&
            int.TryParse(parts[2], out int ch) && int.TryParse(parts[3], out int output) && message.Value != null)
        {
            string bus = parts[1] == "in" ? "input" : "playback";
            string routeKey = $"{bus}|{ch}|{output}";
            double rawFader = Convert.ToDouble(message.Value, System.Globalization.CultureInfo.InvariantCulture);
            double routeValue = MixFaderReadbackDb(rawFader, parts[^1] == "faderlin");
            if (!routeDb.TryGetValue(routeKey, out double oldRoute) || Math.Abs(oldRoute - routeValue) > .0001) { routeDb[routeKey] = routeValue; stateChanged = true; }
        }
        return stateChanged;
    }
    private static bool ShouldLog(string address)
    {
        string[] p = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return p.Length == 3 && p[0] is "input" or "playback" or "output" && p[1] == "0" && p[2] is "volume" or "faderlin" or "balpan";
    }

    // The path suffix defines the unit: faderlin is the TotalMix curve position, while
    // fader is dB. In particular, linear zero is silence; dB zero is unity gain.
    private static double MixFaderReadbackDb(double value, bool linear)
    {
        if (linear)
        {
            if (value <= 0) return double.NegativeInfinity;
            return FaderCurve.DbFromNormalized(value) ?? double.NegativeInfinity;
        }
        return value;
    }

    private void StartOsc()
    {
        ConnectMidi();
        foreach (var receiver in receivers.Values) receiver.Dispose();
        receivers.Clear();
        var usedReceivePorts = new HashSet<int>();
        int nextReceivePort = Math.Max(9001, settings.Devices.Max(device => device.ReceivePort)) + 1;
        bool portsChanged = false;
        foreach (var device in settings.Devices)
        {
            if (!usedReceivePorts.Add(device.ReceivePort))
            {
                while (!usedReceivePorts.Add(nextReceivePort)) nextReceivePort++;
                device.ReceivePort = nextReceivePort++;
                portsChanged = true;
            }
            if (!receivers.ContainsKey(device.ReceivePort))
            {
                var receiver = new OscReceiver(device.ReceivePort);
                receiver.Message += (message, peer) =>
                {
                    if (!ReferenceEquals(device, active)) return;
                    if (message.Address.StartsWith("/level/", StringComparison.Ordinal) && !settings.MeterDisplay) return;
                    incoming.Enqueue((device, message));
                };
                receiver.Error += error =>
                {
                    if (ReferenceEquals(device, active)) incoming.Enqueue((device, new OscMessage("/app/error", error)));
                };
                receivers.Add(device.ReceivePort, receiver);
            }
        }
        if (portsChanged) Save();
        QueryAll(active);
        status = settingsLoadError.Length == 0 ? $"{active.Name} · OSC listening" : "Settings load failed · see log";
        Invalidate();
    }
    private void StopOsc()
    {
        discoveryTimer?.Stop();
        foreach (var receiver in receivers.Values) receiver.Dispose();
        receivers.Clear(); DisconnectMidi(); sender.Dispose(); midiInput.Dispose(); midiOutput.Dispose();
    }
    private void QueryAll(DeviceProfile device)
    {
        try
        {
            if (ReferenceEquals(device, active))
            {
                awaitingInitialState = true;
                responding.Clear();
                unavailable.Clear();
                statusChannelMaxIn = statusChannelMaxPb = statusChannelMaxOut = -1;
                values.Clear();
                routeDb.Clear();
                routeReadbackWarnings.Clear();
                channelNames.Clear();
                rightScroll = 0;
                Array.Fill(horizontalScroll, 0);
            }
            sender.Send(device.Host, device.SendPort, "/sendall", 1f);
            sender.Send(device.Host, device.SendPort, "/sendmix", 1f);
            if (ReferenceEquals(device, active)) lastMixRefreshUtc = DateTime.UtcNow;
            sender.Send(device.Host, device.SendPort, "/sendstate", 1f);
            if (ReferenceEquals(device, active)) { discoveryTimer.Stop(); discoveryTimer.Start(); }
            status = $"{device.Name} · querying OSC state";
        }
        catch (Exception ex) { status = "OSC send error: " + ex.Message; }
        dirty = true;
    }
    private void FinishDiscovery()
    {
        var device = active;
        {
            if (statusChannelMaxIn >= 0) device.Inputs = statusChannelMaxIn + 1;
            if (statusChannelMaxPb >= 0) device.Playback = statusChannelMaxPb + 1;
            if (statusChannelMaxOut >= 0) device.Outputs = statusChannelMaxOut + 1;
            foreach (string bus in new[] { "input", "playback", "output" })
            {
                int count = bus == "input" ? device.Inputs : bus == "playback" ? device.Playback : device.Outputs;
                for (int ch = 0; ch < count; ch++)
                    if (!responding.GetValueOrDefault($"{bus}|{ch}")) unavailable.Add($"{bus}|{ch}");
            }
        }
        Save();
        awaitingInitialState = false;
        SendMidiFeedback(force: true);
        dirty = true;
    }

    private FaderRouteSnapshot CaptureRouteSnapshot(string bus, int channel)
    {
        string prefix = $"{bus}|{channel}|";
        var routes = routeDb.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && double.IsFinite(x.Value) &&
                int.TryParse(x.Key[prefix.Length..], out int output) && output < active.Outputs && !unavailable.Contains($"output|{output}"))
            .ToArray();
        double previousMaximumDb = routes.Length == 0 ? double.NaN : routes.Max(x => x.Value);
        return new FaderRouteSnapshot(routes, previousMaximumDb);
    }

    private void SetChannelVolume(string bus, int channel, double targetDb, FaderRouteSnapshot baseline = null)
    {
        if (unavailable.Contains($"{bus}|{channel}")) return;
        string address = $"/{bus}/{channel}/faderlin";
        if (bus == "output")
        {
            double max = settings.FaderMaxZeroDb ? 0 : 6;
            double normalized = FaderCurve.NormalizedFromDb(Math.Clamp(targetDb, -64.8, max));
            values[address] = normalized;
            Send(address, (float)normalized);
        }
        else
        {
            baseline ??= CaptureRouteSnapshot(bus, channel);
            var routes = baseline.Routes;
            if (routes.Length == 0 || !double.IsFinite(baseline.PreviousMaximumDb))
            {
                // A route readback of -infinity is a known silent send, not a missing
                // snapshot. Keep silent routes out of the gain-ratio operation and only
                // request another dump when this channel has never received route state.
                string routePrefix = $"{bus}|{channel}|";
                bool hasReadback = routeDb.Keys.Any(key => key.StartsWith(routePrefix, StringComparison.Ordinal));
                if (!hasReadback) RequestMixRefresh(bus, channel);
                return;
            }
            double max = settings.FaderMaxZeroDb ? 0 : 6;
            double ratio = Math.Pow(10, Math.Clamp(targetDb, -64.8, max) / 20d) / Math.Pow(10, baseline.PreviousMaximumDb / 20d);
            string prefix = $"{bus}|{channel}|";
            foreach (var route in routes)
            {
                int output = int.Parse(route.Key[(prefix.Length)..]);
                string oscBus = bus == "input" ? "in" : "pb";
                double db = Math.Clamp(20 * Math.Log10(Math.Pow(10, route.Value / 20d) * ratio), -64.8, max);
                Send($"/mix/{oscBus}/{channel}/{output}/fader", (float)db);
                routeDb[route.Key] = db;
            }
            values[$"/{bus}/{channel}/volume"] = targetDb;
        }
        SendMidiFeedback();
        dirty = true;
    }

    private void RequestMixRefresh(string bus, int channel)
    {
        DateTime now = DateTime.UtcNow;
        if (now - lastMixRefreshUtc < TimeSpan.FromMilliseconds(900)) return;
        lastMixRefreshUtc = now;
        string key = $"{bus}|{channel}";
        if (routeReadbackWarnings.Add(key)) AddLog($"No /sendmix route state for {bus}/{channel}; requesting a fresh mix snapshot.");
        status = $"Waiting for /sendmix routes · {bus} {channel + 1}";
        try { sender.Send(active.Host, active.SendPort, "/sendmix", 1f); }
        catch (Exception ex) { status = "OSC send error: " + ex.Message; }
        dirty = true;
    }
    private void SetChannelPan(string bus, int channel, double pan)
    {
        values[$"/{bus}/{channel}/balpan"] = pan;
        string oscBus = bus == "input" ? "in" : "pb";
        for (int output = 0; output < active.Outputs; output++)
            if (!unavailable.Contains($"output|{output}")) Send($"/mix/{oscBus}/{channel}/{output}/balpan", (float)pan);
        SendMidiFeedback();
        dirty = true;
    }
    private void ToggleChannel(string bus, int channel, string parameter)
    {
        string address = $"/{bus}/{channel}/{parameter}";
        bool next = !Convert.ToBoolean(values.GetValueOrDefault(address) ?? false);
        values[address] = next; Send(address, next ? 1f : 0f); SendMidiFeedback(); dirty = true;
    }
    private void Send(string address, object value) { try { sender.Send(active.Host, active.SendPort, address, value); } catch (Exception ex) { status = "OSC send error: " + ex.Message; } }

    private double ChannelDb(string bus, int channel)
    {
        if (bus == "output")
        {
            double normalized = Num($"/output/{channel}/faderlin", double.NaN);
            if (!double.IsNaN(normalized) && normalized <= 0) return double.NegativeInfinity;
            double db = Num($"/output/{channel}/volume", double.NaN);
            if (!double.IsNaN(db)) return db == double.NegativeInfinity ? db : Math.Clamp(db, -64.8, settings.FaderMaxZeroDb ? 0 : 6);
            if (double.IsNaN(normalized)) return double.NaN;
            return normalized <= 0 ? double.NegativeInfinity : FaderCurve.DbFromNormalized(normalized) ?? double.NegativeInfinity;
        }
        string prefix = $"{bus}|{channel}|";
        var values = routeDb.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && !double.IsNegativeInfinity(x.Value))
            .Where(x => int.TryParse(x.Key[prefix.Length..], out int output) && !unavailable.Contains($"output|{output}"))
            .Select(x => x.Value).ToArray();
        if (values.Length > 0) return Math.Clamp(values.Max(), -64.8, settings.FaderMaxZeroDb ? 0 : 6);
        bool hasRouteReadback = routeDb.Keys.Any(key => key.StartsWith(prefix, StringComparison.Ordinal));
        if (hasRouteReadback) return double.NegativeInfinity;
        double direct = Num($"/{bus}/{channel}/volume", 0);
        if (double.IsNegativeInfinity(direct)) return direct;
        return Math.Clamp(direct, -64.8, settings.FaderMaxZeroDb ? 0 : 6);
    }
    private float FaderY(double db, float top, float bottom)
    {
        double max = settings.FaderMaxZeroDb ? 0 : 6;
        if (double.IsNaN(db)) db = double.NegativeInfinity;
        double normalized = FaderCurve.NormalizedFromDb(Math.Clamp(db, -64.8, max)) / FaderCurve.NormalizedFromDb(max);
        return bottom - (float)normalized * (bottom - top);
    }
    private double Num(string key, double fallback)
    {
        try { return values.TryGetValue(key, out var value) ? Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture) : fallback; }
        catch { return fallback; }
    }
    private bool Bool(string key) { try { return Convert.ToBoolean(values.GetValueOrDefault(key) ?? false); } catch { return false; } }
    private string ChannelKey(string bus, int channel) => $"/{bus}/{channel}";
    private bool IsMapped(string bus, int channel, string parameter)
        => active.Mappings.ContainsKey($"{bus}:{channel}:{parameter}") || active.Mappings.ContainsKey($"{bus}:{parameter}:{channel}");

    private static bool TryParseChannelMappingKey(string key, out string bus, out int channel, out string parameter)
    {
        string[] parts = key.Split(':');
        bus = ""; channel = -1; parameter = "";
        if (parts.Length != 3 || parts[0] is not ("input" or "playback" or "output")) return false;
        if (int.TryParse(parts[1], out channel))
        {
            bus = parts[0]; parameter = parts[2]; return true;
        }
        // Older settings stored bus:parameter:channel. Keep reading those mappings.
        if (int.TryParse(parts[2], out channel))
        {
            bus = parts[0]; parameter = parts[1]; return true;
        }
        return false;
    }
    private static string FaderDbText(double db) => double.IsNegativeInfinity(db) ? "−∞ dB" : double.IsNaN(db) ? "—" : db <= -64.8 ? "−64.8 dB" : db.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " dB";
    private static string FormatParam(double value, string name) => name switch { "predelay" or "attack" or "hold" or "release" => $"{value * 200:0}", "roomscale" => $"{value * 4:0.00}", "lowcut" or "highcut" or "highdamp" => $"{20 + value * 19980:0}", "time" or "delay" => $"{value * 2:0.00}", "volume" => $"{value * 6 - 3:0.0}", _ => $"{value:0.00}" };

    private void AddDevice()
    {
        int sendPort = settings.Devices.Max(x => x.SendPort) + 1;
        int receivePort = settings.Devices.Max(x => x.ReceivePort) + 1;
        var device = new DeviceProfile { Name = UniqueName("New device", null), Inputs = 1, Playback = 1, Outputs = 1, SendPort = sendPort, ReceivePort = receivePort };
        settings.Devices.Add(device); active = device; connectionPage = device; connectionMenuOpen = false; settingsTab = false; selectedTab = device.Name; StartOsc(); Save(); dirty = true;
    }
    private void RemoveDevice()
    {
        if (settings.Devices.Count <= 1) return;
        if (MessageBox.Show("Remove the current device page and its settings?", "Remove device", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var removed = active;
        settings.Devices.Remove(removed); active = settings.Devices[0];
        if (ReferenceEquals(connectionPage, removed)) connectionPage = active;
        connectionMenuOpen = false; selectedTab = active.Name; Save(); StartOsc(); dirty = true;
    }
    private string UniqueName(string candidate, DeviceProfile except)
    {
        var used = settings.Devices.Where(x => !ReferenceEquals(x, except)).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string name = candidate; int suffix = 2; while (used.Contains(name)) name = $"{candidate} ({suffix++})"; return name;
    }
    private static AppSettings LoadSettings(string path, JsonSerializerOptions options, out string loadError)
    {
        loadError = "";
        string source = path;
        try
        {
            string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TotalmixOSC", "settings.json");
            source = File.Exists(path) ? path : File.Exists(legacy) ? legacy : "";
            if (source.Length == 0) return new AppSettings();

            var result = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(source), options)
                ?? throw new InvalidDataException("The JSON document is empty or null.");
            result.Devices ??= [];
            result.Devices = result.Devices.Where(device => device != null).ToList();
            foreach (var device in result.Devices)
            {
                if (string.IsNullOrWhiteSpace(device.Name)) device.Name = "Device page";
                device.Mappings ??= new Dictionary<string, MidiMap>();
            }
            result.MidiInputs ??= [];
            result.MidiOutputs ??= [];

            if (source == legacy)
            {
                try { File.WriteAllText(path, JsonSerializer.Serialize(result, options)); }
                catch (Exception ex) { loadError = $"Settings loaded from legacy path {legacy}, but migration to {path} failed: {ex.Message}"; }
            }
            return result;
        }
        catch (Exception ex)
        {
            loadError = $"Settings load failed at {source}: {ex.Message}. Defaults are active; the file was left untouched.";
        }
        return new AppSettings();
    }
    private static void SetStartup(bool enabled)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            const string valueName = "TotalmixOSC";
            if (enabled)
            {
                string path = Environment.ProcessPath ?? System.Reflection.Assembly.GetEntryAssembly()?.Location;
                if (!string.IsNullOrWhiteSpace(path)) key.SetValue(valueName, $"\"{path}\"");
            }
            else key.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch { }
    }
    private void Save() { try { File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings, jsonOptions)); } catch (Exception ex) { status = "Settings save failed: " + ex.Message; } }
    private void ExportSettings()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "JSON settings (*.json)|*.json", FileName = "settings.json" };
        if (dialog.ShowDialog(owner) == true) File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(settings, jsonOptions));
    }
    private void ImportSettings()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JSON settings (*.json)|*.json" };
        if (dialog.ShowDialog(owner) != true) return;
        var imported = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(dialog.FileName));
        if (imported == null || imported.Devices.Count == 0) return;
        settings.Devices = imported.Devices; settings.Startup = imported.Startup; settings.MinimizeToTray = imported.MinimizeToTray; settings.StartMinimized = imported.StartMinimized; settings.MeterDisplay = imported.MeterDisplay; settings.FaderMaxZeroDb = imported.FaderMaxZeroDb;
        active = settings.Devices[0]; connectionPage = active; connectionMenuOpen = false; Save(); StartOsc(); dirty = true;
    }
    internal void AddLog(string line) { log.Add($"{DateTime.Now:HH:mm:ss}  {line}"); if (log.Count > 500) log.RemoveRange(0, 100); }
    private void ReleaseTarget()
    {
        ReleaseSceneTarget();
        windowTarget?.Dispose(); windowTarget = null;
    }
    public void Cleanup()
    {
        if (hwnd != IntPtr.Zero)
        {
            KillTimer(hwnd, (IntPtr)TimerId);
            Hosts.TryRemove(hwnd, out _);
            ReleaseTarget();
            DestroyWindow(hwnd);
            hwnd = IntPtr.Zero;
        }
        foreach (var receiver in receivers.Values) receiver.Dispose();
        receivers.Clear(); sender.Dispose(); midiInput.Dispose(); midiOutput.Dispose();
        writeFactory?.Dispose(); factory?.Dispose();
    }
}

internal static class Direct2DInterop
{
    [DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr hwnd, ref Direct2DHost.POINT pt);
    [DllImport("user32.dll")] public static extern short GetKeyState(int key);
}

internal static class StartupDiagnostics
{
    private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "TotalmixOSC-startup-diagnostics.log");

    internal static void Write(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} pid={Environment.ProcessId} {message}{Environment.NewLine}");
        }
        catch { }
    }
}
