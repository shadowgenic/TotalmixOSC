using Microsoft.Win32;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Forms.Integration;

namespace TotalmixOSC;

internal sealed class DeviceProfile
{
    public string Name { get; set; } = "Fireface UFX";
    public string Model { get; set; } = "Fireface UFX";
    public string Host { get; set; } = "127.0.0.1";
    public int SendPort { get; set; } = 7001;
    public int ReceivePort { get; set; } = 9001;
    public int Inputs { get; set; } = 30;
    public int Playback { get; set; } = 30;
    public int Outputs { get; set; } = 30;
    public int SubmixOutput { get; set; }
    public Dictionary<string, MidiMap> Mappings { get; set; } = new();
}
internal sealed class MidiMap { public string Kind { get; set; } = "cc"; public int Channel { get; set; } public int Number { get; set; } }
internal sealed class AppSettings { public List<DeviceProfile> Devices { get; set; } = [new DeviceProfile()]; public string MidiIn { get; set; } = ""; public string MidiOut { get; set; } = ""; public List<string> MidiInputs { get; set; } = []; public List<string> MidiOutputs { get; set; } = []; public bool Startup { get; set; } public bool MinimizeToTray { get; set; } = true; public bool StartMinimized { get; set; } = true; public bool MeterDisplay { get; set; } = true; public bool FaderMaxZeroDb { get; set; } = true; }
internal sealed class CountDiscovery
{
    public int[] Max { get; } = [-1, -1, -1];
    public HashSet<string> RespondedChannels { get; } = new(StringComparer.Ordinal);
}
internal sealed record MidiDeviceChoice(int Index, string Name, string Display)
{
    public string Key => $"{Index}|{Name}";
    public override string ToString() => Display;
}
internal sealed record StripPlaceholderInfo(DeviceProfile Device, string Bus, int Channel);

internal sealed class MainForm : Form
{
    private double FaderMaximumDb => settings.FaderMaxZeroDb ? 0d : 6d;
    private double FaderMaximumNormalized => MixerFader.NormalizedFromDb(FaderMaximumDb);
    private static readonly Color AppBackground = Color.FromArgb(27, 34, 38);
    private static readonly Color PanelBackground = Color.FromArgb(39, 48, 53);
    private static readonly Color StripBackground = Color.FromArgb(48, 59, 65);
    private static readonly Color StripHeader = Color.FromArgb(62, 76, 83);
    private static readonly Color TextColor = Color.FromArgb(238, 243, 245);
    private static readonly Color AccentColor = Color.FromArgb(0, 164, 208);
    // Resolve beside the executable itself. In single-file deployments the host path
    // is the user's program folder and must stay independent of bundle extraction.
    private static readonly string ProgramDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
    private static readonly string SettingsPath = Path.Combine(ProgramDirectory, "settings.json");
    private static readonly string LegacySettingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TotalmixOSC", "settings.json");
    private static readonly string[] FullChannelParams = [
        "faderlin", "volume", "balpan", "mute", "solo", "stereo", "playchan", "msproc", "phase", "width", "pfl",
        "gain", "reflevel", "48v", "instrument", "pad", "autoset", "fxreturn", "crossfeed", "loopback", "talkbacksel", "delay", "color",
        "lowcut/enable", "lowcut/freq", "lowcut/slope", "eq/enable",
        .. Enumerable.Range(1,3).SelectMany(x => new[] {$"eq/band{x}gain",$"eq/band{x}freq",$"eq/band{x}q"}), "eq/band1type", "eq/band3type",
        "dynamics/enable", "dynamics/gain", "dynamics/attack", "dynamics/release", "dynamics/compthres", "dynamics/compratio", "dynamics/expthres", "dynamics/expratio",
        "autolevel/enable", "autolevel/maxgain", "autolevel/headroom", "autolevel/risetime", "roomeq/enable",
        .. Enumerable.Range(1,9).SelectMany(x => new[] {$"roomeq/band{x}gain",$"roomeq/band{x}freq",$"roomeq/band{x}q"}), "roomeq/band1type", "roomeq/band8type", "roomeq/band9type"
    ];
    private static readonly Dictionary<string, string[]> Params = new() { ["input"] = FullChannelParams, ["playback"] = FullChannelParams, ["output"] = FullChannelParams };
    private static readonly string[] ReverbParams = ["enable", "type", "predelay", "lowcut", "roomscale", "attack", "hold", "release", "highcut", "time", "highdamp", "smooth", "volume", "width"];
    private static readonly string[] EchoParams = ["enable", "type", "delay", "feedback", "highcut", "volume", "width"];
    private static readonly string[] ControlRoomParams = ["mainout", "mainoutb", "phones1", "phones2", "phones3", "phones4", "mainmono", "dimreduction", "dim", "recallvolume", "recall", "talkchannel", "talkback", "cuechan", "externalin", "extinchannel", "extingain", "linkab", "speakerb", "mutefx"];

    private readonly AppSettings settings;
    private readonly TabControl pages = new() { Dock = DockStyle.Fill };
    private readonly Panel channelDetailsPanel = new() { Dock = DockStyle.Fill, BackColor = PanelBackground, Visible = false };
    private readonly FlowLayoutPanel channelDetailsFlow = new() { Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, Padding = new Padding(8), BackColor = PanelBackground };
    private readonly Label channelDetailsTitle = new() { Dock = DockStyle.Fill, ForeColor = TextColor, BackColor = PanelBackground, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", 10F, FontStyle.Bold) };
    private readonly ToolTip controlTips = new();
    private readonly TabPage settingsPage = new("Settings") { BackColor = AppBackground, ForeColor = TextColor };
    private readonly Dictionary<int, OscReceiver> receivers = new();
    private readonly OscSender sender = new();
    private readonly NotifyIcon tray = new();
    private readonly ContextMenuStrip trayMenu = new();
    private readonly System.Windows.Forms.Timer uiTimer = new() { Interval = 50 };
    private readonly TextBox traffic = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new("Consolas", 9) };
    private readonly Label connectionStatus = new() { AutoSize = true, Text = "OSC" };
    private readonly Label learnStatus = new() { AutoSize = true, Text = "Click a control to select it for MIDI Learn." };
    private readonly Button learnButton = new() { Text = "Start MIDI Learn", AutoSize = true };
    private readonly Button applyButton = new() { Text = "Apply", Enabled = false, AutoSize = true };
    private readonly Button cancelButton = new() { Text = "Cancel", Enabled = false, AutoSize = true };
    private readonly CheckedListBox midiInputs = new() { CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, BackColor = StripBackground, ForeColor = TextColor, Font = new Font("Segoe UI", 10F) };
    private readonly CheckedListBox midiOutputs = new() { CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, BackColor = StripBackground, ForeColor = TextColor, Font = new Font("Segoe UI", 10F) };
    private readonly CheckBox startupCheck = new() { Text = "Start with Windows", AutoSize = true };
    private readonly CheckBox minimizeToTrayCheck = new() { Text = "Minimize to tray when closing", AutoSize = true };
    private readonly CheckBox startMinimizedCheck = new() { Text = "Start minimized", AutoSize = true };
    private readonly CheckBox meterDisplayCheck = new() { Text = "Receive and draw OSC meters", AutoSize = true };
    private readonly CheckBox faderMaxZeroDbCheck = new() { Text = "Limit faders to 0.0 dB (off: +6.0 dB)", AutoSize = true };
    private readonly Dictionary<string, Control> controlByAddress = new();
    private readonly Dictionary<string, string> bindingByAddress = new();
    private readonly Dictionary<string, List<string>> addressesByBinding = new();
    private readonly Dictionary<string, object> values = new();
    private readonly Dictionary<string, object> lastLoggedStatus = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> channelVolume = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> receivedRouteLevels = new(StringComparer.Ordinal);
    private readonly HashSet<string> unavailableChannels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> pendingChannelFaderDb = new(StringComparer.Ordinal);
    private readonly HashSet<string> pendingRouteQueries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> pendingRouteApplyGeneration = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> trimBaseRouteLevels = new(StringComparer.Ordinal);
    private readonly HashSet<string> directPanStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Panel>> strips = new();
    private readonly Dictionary<string, MixerBusCanvas> busCanvases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> channelNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> panValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> channelToggles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MeterBar> meters = new();
    private int meterRefreshFrame;
    private readonly Dictionary<string, bool> stripStereo = new();
    private readonly Dictionary<DeviceProfile, CountDiscovery> discoveries = new();
    private readonly Dictionary<DeviceProfile, Dictionary<string, MidiMap>> oldMappings = new();
    private readonly List<string> logLines = new();
    private readonly ConcurrentQueue<(OscMessage Message, IPEndPoint Peer, int Port)> oscQueue = new();
    private readonly ConcurrentDictionary<string, (OscMessage Message, IPEndPoint Peer, int Port)> pendingLevels = new();
    private readonly ConcurrentQueue<string> pendingLogs = new();
    private readonly List<WinMmMidi> midiInputConnections = new();
    private readonly List<WinMmMidi> midiOutputConnections = new();
    private bool midiListsInitialized;
    private DeviceProfile active;
    private bool learning, pendingLearn, shuttingDown, updatingUi;
    private bool uiInitialized;
    private double layoutScale = 1d;
    private int UiPx(double logical) => Math.Max(1, (int)Math.Round(logical * DeviceDpi / 96d * layoutScale));
    // Each right-side column must fit three 78-DIP knobs plus their margins and
    // the GroupBox inset. Reserve two such columns; all remaining width belongs
    // to the horizontally scrolling mixer.
    private const double GlobalPanelColumnDesignWidth = 280d;
    private int RequiredGlobalPanelWidth => UiPx(GlobalPanelColumnDesignWidth * 2d + 18d);
    private DateTime pendingDevicePageRebuildUtc = DateTime.MinValue;
    private string selectedBinding = "";

    public MainForm(bool minimized)
    {
        Text = "TotalMix OSC Controller"; AutoScaleDimensions = new SizeF(96F, 96F); AutoScaleMode = AutoScaleMode.Dpi; Width = 1440; Height = 900; MinimumSize = new Size(900, 600); StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9F); BackColor = AppBackground; ForeColor = TextColor;
        // Load the icon embedded in the application assembly so the tray never
        // depends on a neighboring .ico file in single-file deployments.
        Icon = LoadEmbeddedApplicationIcon();
        settings = LoadSettings(); active = settings.Devices[0];
        bool startMinimized = minimized || settings.StartMinimized;
        WindowState = startMinimized ? FormWindowState.Minimized : FormWindowState.Maximized;
        ShowInTaskbar = !startMinimized || !settings.MinimizeToTray;
        settings.MidiInputs ??= []; settings.MidiOutputs ??= [];
        uiTimer.Tick += (_, _) => DrainPendingUi();
        InitializeTray();
        FormClosing += (_, e) => { if (!shuttingDown && settings.MinimizeToTray) { e.Cancel = true; HideToTray(); } else shuttingDown = true; };
        FormClosed += (_, _) => Cleanup();
        Shown += (_, _) => BeginInvoke(InitializeUi);
        DpiChanged += (_, _) => BeginInvoke(NormalizeMixerColumnRatios);
        if (settings.Startup) SetStartup(true);
    }

    private void InitializeTray()
    {
        var showItem = new ToolStripMenuItem("Show"); showItem.Click += (_, _) => ShowWindow();
        var exitItem = new ToolStripMenuItem("Exit"); exitItem.Click += (_, _) => ExitApp();
        trayMenu.Items.AddRange([showItem, exitItem]);
        tray.ContextMenuStrip = trayMenu;
        tray.Icon = Icon;
        tray.Text = "TotalMix OSC Controller";
        tray.Visible = true;
        tray.DoubleClick += (_, _) => ShowWindow();
    }

    private void InitializeUi()
    {
        if (uiInitialized || IsDisposed) return;
        uiInitialized = true;
        SuspendLayout();
        try
        {
            BuildWindow();
            BuildSettingsPage();
            RebuildDevicePages();
            RefreshMidi();
            if (settings.MidiInputs.Count > 0) ConnectMidi();
            uiTimer.Start();
            foreach (var device in settings.Devices) QueryAll(device);
        }
        catch (Exception ex)
        {
            uiInitialized = false;
            MessageBox.Show(this, "画面の初期化に失敗しました。\n" + ex, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            ResumeLayout(true);
            Invalidate(true);
        }
    }

    private static AppSettings LoadSettings()
    {
        AppSettings data = new();
        try
        {
            string source = File.Exists(SettingsPath) ? SettingsPath : LegacySettingsPath;
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(source));
            if (loaded?.Devices?.Count > 0) data = loaded;
            if (source == LegacySettingsPath && File.Exists(source))
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
        foreach (var device in data.Devices)
        {
            device.Mappings ??= new Dictionary<string, MidiMap>();
            // Old releases used one bus-wide binding that fanned MIDI out to every strip.
            // Migrate it to channel 0 so it cannot shadow newer per-channel Learn mappings.
            foreach (var legacy in device.Mappings.Keys.Where(k =>
                (k.StartsWith("input:", StringComparison.Ordinal) || k.StartsWith("playback:", StringComparison.Ordinal) || k.StartsWith("output:", StringComparison.Ordinal)) &&
                k.Count(c => c == ':') == 1 && !k.EndsWith(":send", StringComparison.Ordinal)).ToArray())
            {
                string[] pieces = legacy.Split(':');
                string migrated = $"{pieces[0]}:{pieces[1]}:0";
                if (!device.Mappings.ContainsKey(migrated)) device.Mappings[migrated] = device.Mappings[legacy];
                device.Mappings.Remove(legacy);
            }
        }
        return data;
    }

    private static Icon LoadEmbeddedApplicationIcon()
    {
        try
        {
            using Stream stream = typeof(MainForm).Assembly.GetManifestResourceStream("TotalmixOSC.TotalmixOSC.ico")
                ?? throw new InvalidOperationException("Embedded application icon is missing.");
            using var embedded = new Icon(stream);
            return (Icon)embedded.Clone();
        }
        catch
        {
            try
            {
                string executable = Environment.ProcessPath;
                return !string.IsNullOrEmpty(executable) ? Icon.ExtractAssociatedIcon(executable) ?? SystemIcons.Application : SystemIcons.Application;
            }
            catch { return SystemIcons.Application; }
        }
    }
    private void BuildWindow()
    {
        StyleTabs(pages, 150);
        var pageHost = new Panel { Dock = DockStyle.Fill, BackColor = AppBackground, Padding = new Padding(0, 0, 78, 0) };
        pages.Dock = DockStyle.Fill;
        var pageActions = new FlowLayoutPanel { Width = 76, Height = 30, Location = new Point(Math.Max(0, pageHost.ClientSize.Width - 76), 0), Anchor = AnchorStyles.Top | AnchorStyles.Right, WrapContents = false, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(1), BackColor = PanelBackground };
        var addPage = new Button { Text = "+", Width = 34, Height = 27, Margin = new Padding(1), TextAlign = ContentAlignment.MiddleCenter, TabStop = false, AccessibleName = "Add device page" };
        var removePage = new Button { Text = "−", Width = 34, Height = 27, Margin = new Padding(1), TextAlign = ContentAlignment.MiddleCenter, TabStop = false, AccessibleName = "Remove current device page" };
        StyleButton(addPage); StyleButton(removePage);
        addPage.Font = new Font("Segoe UI", 13F, FontStyle.Bold);
        removePage.Font = new Font("Segoe UI", 13F, FontStyle.Bold);
        addPage.Click += (_, _) => AddDevicePage();
        removePage.Click += (_, _) => RemoveCurrentDevicePage();
        pageActions.Controls.AddRange([addPage, removePage]);
        pageHost.Controls.Add(pages);
        pageHost.Controls.Add(pageActions);
        pageActions.BringToFront();
        pageHost.Resize += (_, _) => { pageActions.Location = new Point(Math.Max(0, pageHost.ClientSize.Width - pageActions.Width), 0); UpdateDeviceTabWidth(pageHost.ClientSize.Width - pageHost.Padding.Horizontal); };
        var learnPanel = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(10, 6, 0, 7), WrapContents = false, BackColor = StripBackground };
        learnButton.Click += (_, _) => ToggleLearn(); applyButton.Click += (_, _) => ApplyLearn(); cancelButton.Click += (_, _) => CancelLearn();
        StyleButton(learnButton); StyleButton(applyButton); StyleButton(cancelButton);
        foreach (var button in new[] { learnButton, applyButton, cancelButton })
        {
            button.Size = new Size(140, 33);
            button.MinimumSize = button.MaximumSize = button.Size;
        }
        learnButton.BackColor = AccentColor;
        learnButton.FlatAppearance.BorderColor = Color.FromArgb(90, 205, 230);
        learnButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(0, 135, 169);
        learnButton.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
        foreach (var button in new[] { applyButton, cancelButton })
        {
            button.BackColor = StripHeader;
            button.FlatAppearance.BorderColor = Color.FromArgb(135, 157, 166);
            button.Margin = new Padding(0, 0, 7, 0);
        }
        learnButton.Margin = new Padding(0, 0, 7, 0);
        learnPanel.Controls.AddRange([learnButton, applyButton, cancelButton, learnStatus]);
        learnStatus.Margin = new Padding(8, 7, 0, 0); learnStatus.ForeColor = TextColor;
        learnPanel.Paint += (_, e) =>
        {
            using var border = new Pen(Color.FromArgb(93, 111, 119));
            e.Graphics.DrawLine(border, 0, learnPanel.Height - 1, learnPanel.Width, learnPanel.Height - 1);
        };
        var detailHeader = new Panel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(8, 2, 4, 2), BackColor = PanelBackground };
        var closeDetails = new Button { Text = "Close", Dock = DockStyle.Right, Width = 74 }; StyleButton(closeDetails);
        closeDetails.Click += (_, _) => SetChannelDetailsVisible(false);
        detailHeader.Controls.Add(channelDetailsTitle); detailHeader.Controls.Add(closeDetails);
        channelDetailsPanel.Controls.Add(channelDetailsFlow); channelDetailsPanel.Controls.Add(detailHeader);
        var mainContent = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = AppBackground, Margin = new Padding(0), Padding = new Padding(0) };
        mainContent.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        mainContent.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); mainContent.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
        mainContent.Controls.Add(pageHost, 0, 0); mainContent.Controls.Add(channelDetailsPanel, 0, 1);

        var logPanel = new Panel { Dock = DockStyle.Bottom, Height = 120, Padding = new Padding(8), BackColor = AppBackground };
        var logTop = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = AppBackground };
        logTop.Controls.Add(new Label { Text = "Received OSC", AutoSize = true, ForeColor = TextColor, Left = 4, Top = 7 });
        var logCollapsed = false;
        var toggleLog = new Button { Text = "−", Dock = DockStyle.Right, Width = 32, Height = 26, Margin = Padding.Empty, TabStop = false, AccessibleName = "Collapse received OSC log" };
        StyleButton(toggleLog);
        toggleLog.Click += (_, _) =>
        {
            logCollapsed = !logCollapsed;
            logPanel.Height = logCollapsed ? logTop.Height + logPanel.Padding.Vertical : 120;
            traffic.Visible = !logCollapsed;
            toggleLog.Text = logCollapsed ? "+" : "−";
            toggleLog.AccessibleName = logCollapsed ? "Expand received OSC log" : "Collapse received OSC log";
        };
        logTop.Controls.Add(toggleLog);
        var clearLog = new Button { Text = "Clear", Dock = DockStyle.Right, Width = 70 }; clearLog.Click += (_, _) => { traffic.Clear(); logLines.Clear(); }; logTop.Controls.Add(clearLog);
        connectionStatus.Dock = DockStyle.Right; connectionStatus.ForeColor = Color.FromArgb(170, 210, 222); logTop.Controls.Add(connectionStatus);
        logPanel.Controls.Add(traffic); logPanel.Controls.Add(logTop);
        traffic.BackColor = Color.FromArgb(17, 22, 25); traffic.ForeColor = Color.FromArgb(200, 225, 231); traffic.BorderStyle = BorderStyle.FixedSingle;
        Controls.Add(mainContent); Controls.Add(logPanel); Controls.Add(learnPanel);
    }

    private void UpdateDeviceTabWidth(int availableWidth)
    {
        int tabCount = settings?.Devices?.Count + 1 ?? 2; // device pages plus Settings
        int width = Math.Clamp(availableWidth / Math.Max(1, tabCount), 80, 150);
        if (pages.ItemSize.Width != width) pages.ItemSize = new Size(width, 30);
    }

    private void AddDevicePage()
    {
        var device = new DeviceProfile { Name = UniqueDeviceName("New device"), Model = "", Inputs = 1, Playback = 1, Outputs = 1 };
        settings.Devices.Add(device);
        active = device;
        Save();
        BuildSettingsPage();
        RebuildDevicePages();
        QueryAll(device);
    }

    private string UniqueDeviceName(string name, DeviceProfile except = null)
    {
        var existing = settings.Devices.Where(d => !ReferenceEquals(d, except)).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!existing.Contains(name)) return name;
        for (int suffix = 2; ; suffix++)
        {
            string candidate = $"{name} {suffix}";
            if (!existing.Contains(candidate)) return candidate;
        }
    }

    private void RemoveCurrentDevicePage()
    {
        if (settings.Devices.Count <= 1)
        {
            MessageBox.Show(this, "At least one device page must remain.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var selectedDevice = pages.SelectedTab?.Tag as DeviceProfile ?? active;
        if (!settings.Devices.Contains(selectedDevice)) selectedDevice = active;
        if (MessageBox.Show(this, $"デバイスページ「{selectedDevice.Name}」を削除しますか？\nこのページのデバイス設定とMIDI割り当ても削除されます。", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        settings.Devices.Remove(selectedDevice);
        active = settings.Devices[0];
        Save();
        BuildSettingsPage();
        RebuildDevicePages();
    }

    private static void StyleTabs(TabControl tabs, int tabWidth)
    {
        tabs.DrawMode = TabDrawMode.OwnerDrawFixed;
        tabs.ItemSize = new Size(tabWidth, 30);
        tabs.SizeMode = TabSizeMode.Fixed;
        tabs.BackColor = AppBackground;
        tabs.DrawItem += (_, e) =>
        {
            // Device pages are rebuilt during OSC channel discovery; ignore stale paint indices.
            if (e.Index < 0 || e.Index >= tabs.TabPages.Count) return;
            bool selected = e.Index == tabs.SelectedIndex;
            var bounds = e.Bounds;
            using var brush = new SolidBrush(selected ? StripHeader : PanelBackground);
            e.Graphics.FillRectangle(brush, bounds);
            TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, new Font("Segoe UI", 9F, selected ? FontStyle.Bold : FontStyle.Regular), bounds,
                selected ? TextColor : Color.FromArgb(185, 198, 203), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (selected) using (var accent = new Pen(AccentColor, 2)) e.Graphics.DrawLine(accent, bounds.Left + 5, bounds.Bottom - 2, bounds.Right - 5, bounds.Bottom - 2);
        };
    }

    private static void StyleButton(Button button)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(100, 119, 127);
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(66, 83, 91);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(0, 120, 154);
        button.BackColor = StripHeader;
        button.ForeColor = TextColor;
        button.UseVisualStyleBackColor = false;
        button.Font = new Font("Segoe UI", 10F);
        button.Height = Math.Max(button.Height, 33);
    }

    private void BuildSettingsPage()
    {
        settingsPage.Controls.Clear();
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(16), BackColor = AppBackground, ForeColor = TextColor };
        var header = new Label { Text = "Connection / Device", AutoSize = true, Font = new Font("Segoe UI", 13, FontStyle.Bold), Dock = DockStyle.Top, ForeColor = TextColor, BackColor = AppBackground };
        scroll.Controls.Add(header);
        var form = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(4, 18, 4, 4), BackColor = AppBackground, ForeColor = TextColor };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150)); form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260)); form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150)); form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260));
        var profileCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 250, BackColor = StripBackground, ForeColor = TextColor };
        profileCombo.Items.AddRange(settings.Devices.Select(d => d.Name).ToArray()); profileCombo.SelectedIndex = Math.Max(0, settings.Devices.IndexOf(active));
        AddRow(form, "Device page", profileCombo, "", new Label());
        var host = new TextBox { Text = active.Host, Width = 250, BackColor = StripBackground, ForeColor = TextColor }; var send = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = active.SendPort, Width = 90, BackColor = StripBackground, ForeColor = TextColor };
        var receive = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = active.ReceivePort, Width = 90, BackColor = StripBackground, ForeColor = TextColor };
        AddRow(form, "TotalMix host / IP", host, "Send port", send); AddRow(form, "Receive port", receive, "", new Label());
        profileCombo.SelectedIndexChanged += (_, _) => { if (profileCombo.SelectedIndex >= 0) { SaveActive(host, send, receive); active = settings.Devices[profileCombo.SelectedIndex]; BuildSettingsPage(); RebuildDevicePages(); } };
        host.TextChanged += (_, _) => active.Host = host.Text.Trim();
        send.ValueChanged += (_, _) => active.SendPort = (int)send.Value;
        receive.ValueChanged += (_, _) => { active.ReceivePort = (int)receive.Value; StartReceiver(active.ReceivePort); };
        var midiGroup = new GroupBox { Text = "MIDI devices (check every input/output to use)", Dock = DockStyle.Top, Height = 390, Padding = new Padding(10), BackColor = PanelBackground, ForeColor = TextColor };
        var inputGroup = new GroupBox { Text = "Inputs", Dock = DockStyle.Fill, BackColor = PanelBackground, ForeColor = TextColor, Padding = new Padding(6) };
        var outputGroup = new GroupBox { Text = "Outputs", Dock = DockStyle.Fill, BackColor = PanelBackground, ForeColor = TextColor, Padding = new Padding(6) };
        inputGroup.Controls.Add(midiInputs); outputGroup.Controls.Add(midiOutputs);
        midiInputs.Dock = midiOutputs.Dock = DockStyle.Fill;
        var midiLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = PanelBackground, ForeColor = TextColor };
        midiLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); midiLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        midiLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); midiLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        midiLayout.Controls.Add(inputGroup, 0, 0); midiLayout.Controls.Add(outputGroup, 1, 0);
        var midiActions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = PanelBackground, FlowDirection = FlowDirection.LeftToRight };
        var refresh = new Button { Text = "Refresh devices", AutoSize = true }; StyleButton(refresh); refresh.Click += (_, _) => RefreshMidi(); midiActions.Controls.Add(refresh);
        var connect = new Button { Text = "Connect checked", AutoSize = true }; StyleButton(connect); connect.Click += (_, _) => ConnectMidi(); midiActions.Controls.Add(connect);
        midiLayout.Controls.Add(midiActions, 0, 1); midiLayout.SetColumnSpan(midiActions, 2);
        midiGroup.Controls.Add(midiLayout);
        var profiles = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 45, Padding = new Padding(0, 8, 0, 0), BackColor = AppBackground };
        var query = new Button { Text = "Query channel names / state", AutoSize = true }; StyleButton(query); query.Click += (_, _) => QueryAll(active);
        profiles.Controls.Add(query);
        startupCheck.Checked = settings.Startup; startupCheck.CheckedChanged += (_, _) => { settings.Startup = startupCheck.Checked; SetStartup(settings.Startup); Save(); };
        startupCheck.ForeColor = TextColor; startupCheck.BackColor = AppBackground; startupCheck.UseVisualStyleBackColor = false;
        minimizeToTrayCheck.Checked = settings.MinimizeToTray; minimizeToTrayCheck.CheckedChanged += (_, _) => { settings.MinimizeToTray = minimizeToTrayCheck.Checked; Save(); };
        startMinimizedCheck.Checked = settings.StartMinimized; startMinimizedCheck.CheckedChanged += (_, _) => { settings.StartMinimized = startMinimizedCheck.Checked; Save(); };
        meterDisplayCheck.Checked = settings.MeterDisplay;
        meterDisplayCheck.ForeColor = TextColor; meterDisplayCheck.BackColor = AppBackground; meterDisplayCheck.UseVisualStyleBackColor = false;
        meterDisplayCheck.CheckedChanged += (_, _) =>
        {
            settings.MeterDisplay = meterDisplayCheck.Checked;
            pendingLevels.Clear();
            if (!settings.MeterDisplay) foreach (var meter in meters.Values) meter.Level = 0;
            Save();
        };
        faderMaxZeroDbCheck.Checked = settings.FaderMaxZeroDb;
        faderMaxZeroDbCheck.ForeColor = TextColor; faderMaxZeroDbCheck.BackColor = AppBackground; faderMaxZeroDbCheck.UseVisualStyleBackColor = false;
        faderMaxZeroDbCheck.CheckedChanged += (_, _) =>
        {
            settings.FaderMaxZeroDb = faderMaxZeroDbCheck.Checked;
            Save();
            RebuildDevicePages();
        };
        var options = new Panel { Dock = DockStyle.Top, Height = 112, BackColor = AppBackground };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 72, Padding = new Padding(0, 4, 0, 0), WrapContents = true, BackColor = AppBackground };
        bottom.Controls.AddRange([startupCheck, minimizeToTrayCheck, startMinimizedCheck, meterDisplayCheck, faderMaxZeroDbCheck]);
        var configActions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, Padding = new Padding(0, 1, 0, 0), WrapContents = false, BackColor = AppBackground };
        var exportSettings = new Button { Text = "Export all settings...", AutoSize = true };
        var importSettings = new Button { Text = "Import settings...", AutoSize = true };
        StyleButton(exportSettings); StyleButton(importSettings);
        exportSettings.Click += (_, _) => ExportSettings();
        importSettings.Click += (_, _) => ImportSettings();
        configActions.Controls.AddRange([exportSettings, importSettings]);
        options.Controls.Add(bottom); options.Controls.Add(configActions);
        var note = new Label { Text = "Device name and channel counts are read from TotalMix OSC replies.", AutoSize = true, MaximumSize = new Size(900, 0), Dock = DockStyle.Top, ForeColor = TextColor, BackColor = AppBackground };
        // Dock.Top controls are laid out in reverse insertion order: application-wide
        // options and settings-file actions therefore appear before the MIDI device list.
        scroll.Controls.Add(note); scroll.Controls.Add(profiles); scroll.Controls.Add(midiGroup); scroll.Controls.Add(options); scroll.Controls.Add(form);
        settingsPage.Controls.Add(scroll);
        if (!pages.TabPages.Contains(settingsPage)) pages.TabPages.Add(settingsPage);
    }

    private void ExportSettings()
    {
        using var dialog = new System.Windows.Forms.SaveFileDialog
        {
            Title = "Export TotalMix OSC Controller settings",
            Filter = "JSON settings (*.json)|*.json|All files (*.*)|*.*",
            DefaultExt = "json",
            AddExtension = true,
            FileName = "TotalmixOSC-settings.json"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            Save();
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            Log($"Settings exported: {dialog.FileName}");
        }
        catch (Exception ex) { MessageBox.Show(this, "Could not export settings:\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private void ImportSettings()
    {
        using var dialog = new System.Windows.Forms.OpenFileDialog
        {
            Title = "Import TotalMix OSC Controller settings",
            Filter = "JSON settings (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        AppSettings imported;
        try
        {
            imported = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(dialog.FileName));
            if (imported?.Devices == null || imported.Devices.Count == 0)
                throw new InvalidDataException("The file does not contain any device settings.");
            imported.MidiInputs ??= [];
            imported.MidiOutputs ??= [];
            foreach (var device in imported.Devices)
            {
                if (device == null) throw new InvalidDataException("The file contains an invalid device entry.");
                device.Mappings ??= new Dictionary<string, MidiMap>();
                if (string.IsNullOrWhiteSpace(device.Name)) device.Name = device.Model;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not read settings file:\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        DisposeMidiConnections();
        foreach (var receiver in receivers.Values) receiver.Dispose();
        receivers.Clear();
        settings.Devices = imported.Devices;
        settings.MidiIn = imported.MidiIn ?? "";
        settings.MidiOut = imported.MidiOut ?? "";
        settings.MidiInputs = imported.MidiInputs;
        settings.MidiOutputs = imported.MidiOutputs;
        settings.Startup = imported.Startup;
        settings.MinimizeToTray = imported.MinimizeToTray;
        settings.StartMinimized = imported.StartMinimized;
        settings.MeterDisplay = imported.MeterDisplay;
        settings.FaderMaxZeroDb = imported.FaderMaxZeroDb;
        active = settings.Devices[0];
        SetStartup(settings.Startup);
        channelVolume.Clear(); receivedRouteLevels.Clear(); unavailableChannels.Clear(); pendingChannelFaderDb.Clear(); pendingRouteQueries.Clear(); trimBaseRouteLevels.Clear();
        directPanStates.Clear(); panValues.Clear(); channelToggles.Clear(); channelNames.Clear(); values.Clear();
        discoveries.Clear(); pendingLevels.Clear();
        midiListsInitialized = false;
        BuildSettingsPage();
        RebuildDevicePages();
        RefreshMidi();
        if (settings.MidiInputs.Count > 0 || settings.MidiOutputs.Count > 0) ConnectMidi();
        Save();
        foreach (var device in settings.Devices) QueryAll(device);
        Log($"Settings imported: {dialog.FileName}");
    }

    private static void AddRow(TableLayoutPanel table, string leftLabel, Control left, string rightLabel, Control right)
    {
        int row = table.RowCount++; table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(new Label { Text = leftLabel, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 9, 3, 4), ForeColor = TextColor, BackColor = AppBackground }, 0, row);
        table.Controls.Add(left, 1, row); table.Controls.Add(new Label { Text = rightLabel, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 9, 3, 4), ForeColor = TextColor, BackColor = AppBackground }, 2, row); table.Controls.Add(right, 3, row);
    }
    private void SaveActive(TextBox host, NumericUpDown send, NumericUpDown receive)
    {
        active.Host = host.Text; active.SendPort = (int)send.Value; active.ReceivePort = (int)receive.Value;
    }
    private static string DetectModel(string deviceName)
    {
        string model = new[] { "Fireface UFX III", "Fireface UFX II", "Fireface UFX", "Fireface UCX II", "Fireface UCX", "Babyface Pro FS", "Babyface Pro", "Babyface" }
            .OrderByDescending(x => x.Length)
            .FirstOrDefault(x => deviceName.Contains(x, StringComparison.OrdinalIgnoreCase));
        if (model != null) return model;
        return deviceName.Contains("Digiface", StringComparison.OrdinalIgnoreCase) || deviceName.Contains("MADIface", StringComparison.OrdinalIgnoreCase)
            ? "Digiface / MADIface (manual)" : null;
    }

    private void ClearDeviceRuntimeState(string deviceName)
    {
        string prefix = deviceName + "|";
        foreach (string key in channelVolume.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) channelVolume.Remove(key);
        unavailableChannels.RemoveWhere(k => k.StartsWith(prefix, StringComparison.Ordinal));
        foreach (string key in receivedRouteLevels.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) receivedRouteLevels.Remove(key);
        foreach (string key in pendingChannelFaderDb.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) pendingChannelFaderDb.Remove(key);
        pendingRouteQueries.RemoveWhere(k => k.StartsWith(prefix, StringComparison.Ordinal));
        foreach (string key in trimBaseRouteLevels.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) trimBaseRouteLevels.Remove(key);
        foreach (string key in panValues.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) panValues.Remove(key);
        foreach (string key in channelToggles.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) channelToggles.Remove(key);
        foreach (string key in channelNames.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) channelNames.Remove(key);
        directPanStates.RemoveWhere(k => k.StartsWith(prefix, StringComparison.Ordinal));
        foreach (string key in stripStereo.Keys.Where(k => k.StartsWith(deviceName + ":", StringComparison.Ordinal)).ToArray()) stripStereo.Remove(key);
        foreach (string key in strips.Keys.Where(k => k.StartsWith(deviceName + ":", StringComparison.Ordinal)).ToArray()) strips.Remove(key);
        foreach (string key in busCanvases.Keys.Where(k => k.StartsWith(deviceName + ":", StringComparison.Ordinal)).ToArray()) busCanvases.Remove(key);
    }

    private static bool HasDurec(DeviceProfile d) => d.Model.Contains("UFX", StringComparison.OrdinalIgnoreCase) || d.Model.Contains("UCX II", StringComparison.OrdinalIgnoreCase);

    private void RebuildDevicePages()
    {
        double dpiScale = DeviceDpi / 96d;
        // Use the actual tab-page viewport, because the form's full screen/client
        // height also includes the title, MIDI toolbar, tabs, and traffic log.
        // Each mixer row gets one third of this page height, less its GroupBox
        // caption/border. Fall back to the restored monitor area before first show.
        bool minimizedBeforeInitialLayout = WindowState == FormWindowState.Minimized;
        double pageHeightDip;
        if (!minimizedBeforeInitialLayout && pages.DisplayRectangle.Height > 0)
        {
            pageHeightDip = pages.DisplayRectangle.Height / dpiScale;
        }
        else
        {
            // Start-minimized forms still report the old restore-page rectangle.
            // The app restores maximized, so size the first render for that target
            // viewport instead of permanently baking in the stale small rectangle.
            pageHeightDip = Screen.FromControl(this).WorkingArea.Height / dpiScale
                - 38d - 48d - 30d - 120d - 32d;
        }
        layoutScale = Math.Clamp((pageHeightDip / 3d - 28d) / MixerBusCanvas.DesignHeight, .35d, 1d);
        MinimumSize = new Size(RequiredGlobalPanelWidth + UiPx(360) + UiPx(20), UiPx(600));
        pages.SuspendLayout();
        bool keepSettings = pages.SelectedTab == settingsPage;
        foreach (TabPage page in pages.TabPages.Cast<TabPage>().Where(p => p != settingsPage).ToArray()) pages.TabPages.Remove(page);
        foreach (var device in settings.Devices)
        {
            var page = new TabPage(device.Name) { BackColor = AppBackground, Padding = new Padding(0) };
            var mixerScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = false, BackColor = AppBackground, Padding = new Padding(0) };
            var mixer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, BackColor = AppBackground, Padding = new Padding(5) };
            mixer.SuspendLayout();
            // Column widths are recalculated from the actual client area on resize/DPI change.
            mixer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 72)); mixer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
            mixer.ClientSizeChanged += (_, _) => SetMixerColumnWidths(mixer);
            for (int r = 0; r < 3; r++) mixer.RowStyles.Add(new RowStyle(SizeType.Percent, (float)(100d / 3d)));
            int row = 0;
            foreach (var (bus, caption) in new[] { ("input", "HARDWARE INPUTS"), ("playback", "SOFTWARE PLAYBACK"), ("output", "HARDWARE OUTPUTS") })
            {
                var section = new GroupBox { Text = caption, Dock = DockStyle.Fill, ForeColor = TextColor, BackColor = PanelBackground, Padding = new Padding(4) };
                section.SuspendLayout();
                var viewport = new ElementHost { Dock = DockStyle.Fill, BackColor = AppBackground };
                var scrollViewer = new System.Windows.Controls.ScrollViewer
                {
                    HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Disabled,
                    CanContentScroll = false,
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(27, 34, 38))
                };
                int count = bus switch { "input" => device.Inputs, "playback" => device.Playback, _ => device.Outputs };
                var canvas = new MixerBusCanvas(count, 420, FaderMaximumDb,
                    ch => channelNames.GetValueOrDefault(ChannelKey(device, bus, ch), $"{bus} {ch + 1}"),
                    ch => GetChannelDb(device, bus, ch),
                    ch => panValues.GetValueOrDefault(ChannelKey(device, bus, ch), 0d),
                    ch => channelToggles.GetValueOrDefault(ChannelKey(device, bus, ch) + "|mute"),
                    ch => channelToggles.GetValueOrDefault(ChannelKey(device, bus, ch) + "|solo"),
                    (ch, parameter) => device.Mappings.ContainsKey($"{bus}:{parameter}:{ch}"),
                    ch => (stripStereo.GetValueOrDefault(device.Name + ":" + bus + ":" + Math.Max(0, ch - 1)) && ch > 0) || unavailableChannels.Contains(ChannelKey(device, bus, ch)),
                    (ch, param) => SelectLearn($"{bus}:{param}:{ch}"),
                    (ch, param) => RemoveLearn($"{bus}:{param}:{ch}"),
                    (ch, value) => { SendChannelFader(device, bus, ch, value); ReflectMidiFader(device, bus, ch, value / 1000f); },
                    (ch, value) => { panValues[ChannelKey(device, bus, ch)] = value / 100d; SendChannelPan(device, bus, ch, value / 100f); InvalidateCanvasChannel(device, bus, ch); },
                    (ch, param) => { string key = ChannelKey(device, bus, ch) + "|" + param; bool on = !channelToggles.GetValueOrDefault(key); channelToggles[key] = on; SendTo(device, Address(bus, ch, param), on); InvalidateCanvasChannel(device, bus, ch); },
                    ch => ShowChannelDetails(device, bus, ch, channelNames.GetValueOrDefault(ChannelKey(device, bus, ch), $"{bus} {ch + 1}"), "Settings"), layoutScale);
                canvas.Width = Math.Max(1, count * 112 * layoutScale); canvas.Height = MixerBusCanvas.DesignHeight * layoutScale;
                canvas.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                canvas.VerticalAlignment = System.Windows.VerticalAlignment.Top;
                scrollViewer.Content = canvas; viewport.Child = scrollViewer;
                viewport.ClientSizeChanged += (_, _) =>
                {
                    canvas.UiScale = layoutScale;
                    canvas.Height = MixerBusCanvas.DesignHeight * layoutScale;
                };
                busCanvases[device.Name + ":" + bus] = canvas;
                for (int ch = 0; ch < count; ch++)
                {
                    RegisterBinding(ChannelControlAddress(bus, ch, "volume"), $"{bus}:faderlin:{ch}");
                    RegisterBinding(ChannelControlAddress(bus, ch, "faderlin"), $"{bus}:faderlin:{ch}");
                    RegisterBinding(ChannelControlAddress(bus, ch, "balpan"), $"{bus}:balpan:{ch}");
                    RegisterBinding(Address(bus, ch, "mute"), $"{bus}:mute:{ch}");
                    RegisterBinding(Address(bus, ch, "solo"), $"{bus}:solo:{ch}");
                }
                section.Controls.Add(viewport); mixer.Controls.Add(section, 0, row++);
                section.ResumeLayout(false);
            }
            foreach (var item in stripStereo.Where(x => x.Key.StartsWith(device.Name + ":", StringComparison.Ordinal)))
            {
                var keyParts = item.Key.Split(':');
                if (keyParts.Length == 3 && int.TryParse(keyParts[2], out int left) && strips.TryGetValue(device.Name + ":" + keyParts[1], out var list) && left + 1 < list.Count)
                    list[left + 1].Visible = !item.Value;
            }
            var global = CreateGlobalPage(device); mixer.Controls.Add(global, 1, 0); mixer.SetRowSpan(global, 3);
            mixer.ResumeLayout(false); page.SuspendLayout(); mixerScroll.Controls.Add(mixer); page.Controls.Add(mixerScroll); page.ResumeLayout(false); pages.TabPages.Insert(Math.Max(0, pages.TabPages.Count - (pages.TabPages.Contains(settingsPage) ? 1 : 0)), page);
            page.Tag = device;
        }
        pages.SelectedTab = keepSettings ? settingsPage : pages.TabPages.Cast<TabPage>().FirstOrDefault(p => ReferenceEquals(p.Tag, active)) ?? pages.TabPages[0];
        pages.SelectedIndexChanged -= OnPageChanged; pages.SelectedIndexChanged += OnPageChanged;
        UpdateDeviceTabWidth(pages.ClientSize.Width - 76);
        foreach (var device in settings.Devices) StartReceiver(device.ReceivePort);
        pages.ResumeLayout(true);
    }

    private void NormalizeMixerColumnRatios()
    {
        foreach (TabPage page in pages.TabPages)
        {
            if (page.Tag is not DeviceProfile) continue;
            // Device pages now host the mixer inside a scrollable panel. Keep
            // the column sizing logic attached to the nested layout table too.
            var mixer = page.Controls.OfType<Panel>()
                .SelectMany(panel => panel.Controls.OfType<TableLayoutPanel>())
                .FirstOrDefault();
            if (mixer == null || mixer.ColumnStyles.Count < 2) continue;
            // WinForms DPI autoscaling treats TableLayoutPanel percentages as values
            // to scale too. Reapply the ratios after each scale so the side panel keeps
            // its intended share instead of being pushed outside the window.
            SetMixerColumnWidths(mixer);
        }
    }
    private double GetChannelDb(DeviceProfile device, string bus, int channel)
    {
        return channelVolume.TryGetValue(ChannelKey(device, bus, channel), out double n)
            ? MixerFader.DbFromNormalized(n) ?? -64.8d : 0d;
    }
    private void InvalidateCanvas(DeviceProfile device, string bus)
    {
        if (busCanvases.TryGetValue(device.Name + ":" + bus, out var canvas)) canvas.Invalidate();
    }
    private void InvalidateCanvasChannel(DeviceProfile device, string bus, int channel)
    {
        if (busCanvases.TryGetValue(device.Name + ":" + bus, out var canvas)) canvas.InvalidateChannel(channel);
    }
    private void InvalidateAllCanvases()
    {
        foreach (var canvas in busCanvases.Values) canvas.Invalidate();
    }
    private void RegisterBinding(string address, string binding)
    {
        bindingByAddress[address] = binding;
        if (!addressesByBinding.TryGetValue(binding, out var addresses)) addressesByBinding[binding] = addresses = new List<string>();
        if (!addresses.Contains(address)) addresses.Add(address);
    }
    private void SetMixerColumnWidths(TableLayoutPanel mixer)
    {
        if (mixer.ColumnStyles.Count < 2) return;
        int available = Math.Max(2, mixer.ClientSize.Width - mixer.Padding.Horizontal);
        int side = RequiredGlobalPanelWidth;
        // The form minimum reserves this required global-panel width. During
        // the first native layout pass, constrain transient widths safely until
        // the form reaches that minimum; never derive the panel from a screen ratio.
        side = Math.Min(side, Math.Max(1, available - UiPx(360)));
        side = Math.Clamp(side, 1, Math.Max(1, available - 1));
        int channels = available - side;
        if (mixer.ColumnStyles[0].SizeType != SizeType.Absolute || mixer.ColumnStyles[0].Width != channels)
        { mixer.ColumnStyles[0].SizeType = SizeType.Absolute; mixer.ColumnStyles[0].Width = channels; }
        if (mixer.ColumnStyles[1].SizeType != SizeType.Absolute || mixer.ColumnStyles[1].Width != available - channels)
        { mixer.ColumnStyles[1].SizeType = SizeType.Absolute; mixer.ColumnStyles[1].Width = available - channels; }
    }
    private void OnPageChanged(object sender, EventArgs e)
    {
        if (pages.SelectedTab?.Tag is DeviceProfile d) { active = d; UpdateConnectionStatus(d); }
    }
    private void UpdateConnectionStatus(DeviceProfile device) => connectionStatus.Text = $"{device.Name} · OSC UDP {device.ReceivePort}";
    private void RebuildActivePage() { Save(); RebuildDevicePages(); }

    private Panel CreateStrip(DeviceProfile device, string bus, int channel)
    {
        var strip = new Panel { Width = 154, Height = 420, BorderStyle = BorderStyle.FixedSingle, BackColor = StripBackground, Margin = new Padding(3) };
        var title = new TextBox { Text = $"{bus} {channel + 1}", TextAlign = HorizontalAlignment.Center, Left = 5, Top = 4, Width = 142, Height = 28, BorderStyle = BorderStyle.FixedSingle, BackColor = StripHeader, ForeColor = TextColor, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
        title.TextChanged += (_, _) => { }; strip.Controls.Add(title);

        var panAddress = ChannelControlAddress(bus, channel, "balpan");
        var pan = new PanKnob { Minimum = -100, Maximum = 100, Value = 0, Left = 43, Top = 36, Width = 66, Height = 66, BackColor = StripBackground, Tag = bus == "output" ? "output-pan" : null };
        int panBeforeLearn = pan.Value; pan.MouseDown += (_, _) => panBeforeLearn = pan.Value;
        pan.ValueChanged += (_, _) => { if (updatingUi) return; if (learning) pan.Value = panBeforeLearn; else if (bus is "input" or "playback") SendChannelPan(device, bus, channel, pan.Value / 100f); else SendTo(device, panAddress, bus == "output" ? (pan.Value / 100f + 1f) / 2f : pan.Value / 100f); };
        var panValue = new Label { Text = "—", Tag = "pan-value", ForeColor = TextColor, BackColor = StripHeader, Left = 48, Top = 104, Width = 56, Height = 22, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
        pan.ValueChanged += (_, _) => UpdateChannelValueDisplay(pan);
        Register(panAddress, pan, $"{bus}:balpan:{channel}");
        strip.Controls.Add(pan); strip.Controls.Add(panValue);

        var mute = AddToggle(strip, device, bus, channel, "mute", "MUTE", 132);
        var solo = AddToggle(strip, device, bus, channel, "solo", "SOLO", 132);
        var fader = new MixerFader { Minimum = 0, Maximum = (int)Math.Round(FaderMaximumNormalized * 1000d), Value = 0, Enabled = true, Left = 26, Top = 184, Width = 54, Height = 140, BackColor = StripBackground, Tag = (device, bus, channel) };
        int faderBeforeLearn = fader.Value; fader.MouseDown += (_, _) => faderBeforeLearn = fader.Value;
        fader.ValueChanged += (_, _) => { if (updatingUi) return; if (learning) fader.Value = faderBeforeLearn; else SendChannelFader(device, bus, channel, fader.Value); };
        var faderValue = new Label { Text = "値未受信", Tag = "fader-value", ForeColor = TextColor, BackColor = StripHeader, Left = 20, Top = 326, Width = 100, Height = 22, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
        fader.ValueChanged += (_, _) => faderValue.Text = FaderDbText(fader.Value);
        string faderAddress = ChannelControlAddress(bus, channel, "volume");
        Register(faderAddress, fader, $"{bus}:faderlin:{channel}");
        Register(ChannelControlAddress(bus, channel, "faderlin"), fader, $"{bus}:faderlin:{channel}");
        fader.Enabled = true;
        if (channelVolume.TryGetValue(ChannelKey(device, bus, channel), out double initialValue))
        {
            updatingUi = true;
            try
            {
                double normalized = Math.Clamp(initialValue, 0d, 1d);
                SetControl(fader, normalized); fader.Enabled = true; faderValue.Text = FaderDbText(fader.Value);
            }
            finally { updatingUi = false; }
        }
        else if (bus is "input" or "playback")
        {
            // Input/playback faders represent a shared route trim, whose neutral point is 0 dB.
            double unity = MixerFader.NormalizedFromDb(0d);
            channelVolume[ChannelKey(device, bus, channel)] = unity;
            updatingUi = true;
            try { SetControl(fader, unity); faderValue.Text = FaderDbText(fader.Value); }
            finally { updatingUi = false; }
        }
        strip.Controls.Add(fader); strip.Controls.Add(faderValue);

        var meter = new MeterBar { Vertical = true, Left = 7, Top = 184, Width = 14, Height = 140, BackColor = StripHeader };
        meters[$"/level/{bus switch { "input" => "in", "playback" => "pb", _ => "out" }}/{channel}"] = meter; strip.Controls.Add(meter);

        Button CreateDetailButton(string text, string tooltip, string view)
        {
            var button = new Button { Text = text, Width = 56, Height = 35 };
            StyleButton(button); button.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            controlTips.SetToolTip(button, tooltip);
            button.Click += (_, _) => { if (learning) { SelectLearn($"{bus}:details:{channel}"); return; } ShowChannelDetails(device, bus, channel, title.Text, view); };
            strip.Controls.Add(button);
            return button;
        }
        var settingsButton = CreateDetailButton("⚙", "Open channel settings controls.", "Settings");
        settingsButton.Font = new Font("Segoe UI Symbol", 15F, FontStyle.Bold);
        var eqButton = CreateDetailButton("EQ", "Open channel EQ and Room EQ controls.", "EQ");
        var dynamicsButton = CreateDetailButton("D", "Open channel dynamics and auto-level controls.", "Dynamics");

        void LayoutStrip()
        {
            int w = strip.ClientSize.Width, h = strip.ClientSize.Height;
            title.Width = Math.Max(40, w - 10);
            pan.Left = (w - pan.Width) / 2; panValue.Left = (w - panValue.Width) / 2;
            int half = Math.Max(30, (w - 15) / 2);
            mute.SetBounds(5, 132, half, 35); solo.SetBounds(10 + half, 132, half, 35);
            int mainTop = 184, bottomReserve = 62;
            int mainHeight = Math.Max(90, h - mainTop - bottomReserve);
            meter.SetBounds(7, mainTop, 14, mainHeight);
            fader.SetBounds(26, mainTop, 54, mainHeight);
            faderValue.SetBounds(20, mainTop + mainHeight + 3, 66, 22);
            int rightX = Math.Max(84, w - 66), rightWidth = Math.Max(48, w - rightX - 5);
            int controlTop = mainTop + 5, controlGap = 7, controlHeight = 35;
            settingsButton.SetBounds(rightX, controlTop, rightWidth, controlHeight);
            eqButton.SetBounds(rightX, controlTop + controlHeight + controlGap, rightWidth, controlHeight);
            dynamicsButton.SetBounds(rightX, controlTop + (controlHeight + controlGap) * 2, rightWidth, controlHeight);
        }
        strip.SizeChanged += (_, _) => LayoutStrip();
        LayoutStrip();
        return strip;
    }

    private void MaterializeVisibleStrips(FlowLayoutPanel flow)
    {
        if (flow.IsDisposed || flow.ClientSize.Width <= 0 || flow.ClientSize.Height <= 0) return;
        var visible = flow.ClientRectangle;
        var placeholders = flow.Controls.OfType<Panel>().Where(p => p.Tag is StripPlaceholderInfo && p.Bounds.IntersectsWith(visible)).ToArray();
        if (placeholders.Length == 0) return;
        flow.SuspendLayout();
        try
        {
            foreach (Panel placeholder in placeholders)
            {
                var info = (StripPlaceholderInfo)placeholder.Tag;
                var strip = CreateStrip(info.Device, info.Bus, info.Channel);
                strip.Size = placeholder.Size;
                int index = flow.Controls.GetChildIndex(placeholder);
                var list = strips[info.Device.Name + ":" + info.Bus];
                list[info.Channel] = strip;
                flow.Controls.Remove(placeholder);
                placeholder.Dispose();
                flow.Controls.Add(strip);
                flow.Controls.SetChildIndex(strip, index);
            }
        }
        finally { flow.ResumeLayout(false); }
    }

    private void MaterializeInitialViewport()
    {
        foreach (var flow in Descendants(pages).OfType<FlowLayoutPanel>()) MaterializeVisibleStrips(flow);
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (Control descendant in Descendants(child)) yield return descendant;
        }
    }
    private CheckBox AddToggle(Control parent, DeviceProfile device, string bus, int channel, string param, string label, int y)
    {
        string display = param switch { "mute" => "M", "solo" => "S", "phase" => "Ø", "stereo" => "ST", _ => label };
        string address = Address(bus, channel, param);
        var check = new CheckBox { Appearance = Appearance.Button, Text = display, AccessibleName = label, Tag = param, Left = 5, Top = y, Width = 64, Height = 35, ForeColor = TextColor, BackColor = StripHeader, UseVisualStyleBackColor = false, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleCenter };
        check.FlatAppearance.BorderColor = Color.FromArgb(100, 119, 127); check.FlatAppearance.CheckedBackColor = AccentColor;
        controlTips.SetToolTip(check, label);
        bool original = check.Checked;
        check.MouseDown += (_, _) => { if (learning) { original = check.Checked; SelectLearn(bus + ":" + param); } };
        check.CheckedChanged += (_, _) =>
        {
            if (learning) { check.Checked = original; return; }
            if (updatingUi) return;
            SendTo(device, address, check.Checked);
        };
        Register(address, check, $"{bus}:{param}:{channel}"); parent.Controls.Add(check); return check;
    }
    private Panel CreateGlobalPage(DeviceProfile device)
    {
        var root = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(UiPx(4)), BackColor = AppBackground };
        root.HorizontalScroll.Enabled = false;
        root.HorizontalScroll.Visible = false;
        var outer = new Panel { Dock = DockStyle.Top, BackColor = AppBackground, Margin = new Padding(0) };
        var reverbGroup = CreateEffectPanel("Reverb", "/reverb", new[]
        {
            ("predelay", 0d, 2000d, 20d, "ms"), ("roomscale", 0d, 10d, 2d, ""),
            ("lowcut", 0d, 20000d, 20d, "Hz"), ("highcut", 0d, 20000d, 8000d, "Hz"),
            ("attack", 0d, 1000d, 100d, "ms"), ("hold", 0d, 1000d, 80d, "ms"),
            ("release", 0d, 2000d, 200d, "ms"), ("time", 0d, 20d, 3d, "s"),
            ("highdamp", 0d, 20000d, 18000d, "Hz"), ("smooth", 0d, 100d, 100d, "%"), ("width", 0d, 1d, .6d, "")
        }, "type", 1);
        var echoGroup = CreateEffectPanel("Echo", "/echo", new[]
        {
            ("delay", 0d, 4d, .6d, "s"), ("feedback", 0d, 100d, 20d, "%"),
            ("highcut", 0d, 20000d, 0d, "Hz"), ("width", 0d, 1d, .6d, "")
        }, "type", 0);
        var controlRoomGroup = CreateControlRoomPanel();
        var commands = CreateSnapshotsGroupsRecorder(device);
        outer.Controls.Add(reverbGroup); outer.Controls.Add(echoGroup); outer.Controls.Add(controlRoomGroup); outer.Controls.Add(commands);
        int naturalFirstRowHeight = Math.Max(reverbGroup.Height, echoGroup.Height);
        int naturalSecondRowHeight = Math.Max(controlRoomGroup.Height, commands.Height);
        outer.Height = naturalFirstRowHeight + naturalSecondRowHeight + UiPx(16);
        void FitGlobalGrid()
        {
            int available = Math.Max(1, root.ClientSize.Width - root.Padding.Horizontal);
            outer.Width = available;
            int gap = UiPx(6), columnWidth = Math.Max(UiPx(100), (available - gap * 3) / 2);
            int scaledTwoColumnMinimum = UiPx(380);
            if (available >= scaledTwoColumnMinimum)
            {
                int naturalHeight = naturalFirstRowHeight + naturalSecondRowHeight + UiPx(16);
                int viewportHeight = Math.Max(1, root.ClientSize.Height - root.Padding.Vertical - UiPx(3));
                int extraHeight = Math.Max(0, viewportHeight - naturalHeight);
                int firstHeight = naturalFirstRowHeight + extraHeight / 2;
                int secondHeight = naturalSecondRowHeight + extraHeight - extraHeight / 2;
                outer.Height = Math.Max(naturalHeight, viewportHeight);
                reverbGroup.SetBounds(gap, UiPx(3), columnWidth, firstHeight);
                echoGroup.SetBounds(gap * 2 + columnWidth, UiPx(3), available - (gap * 3 + columnWidth), firstHeight);
                controlRoomGroup.SetBounds(gap, firstHeight + UiPx(8), columnWidth, secondHeight);
                commands.SetBounds(gap * 2 + columnWidth, firstHeight + UiPx(8), available - (gap * 3 + columnWidth), secondHeight);
            }
            else
            {
                // Keep every global panel fully inside the narrow right-hand
                // mixer column; scroll vertically instead of clipping Echo or
                // the recorder/groups controls at smaller window widths.
                int y = UiPx(3);
                reverbGroup.SetBounds(gap, y, available - gap * 2, naturalFirstRowHeight); y += naturalFirstRowHeight + UiPx(8);
                echoGroup.SetBounds(gap, y, available - gap * 2, UiPx(280)); y += UiPx(280) + UiPx(8);
                controlRoomGroup.SetBounds(gap, y, available - gap * 2, naturalSecondRowHeight); y += naturalSecondRowHeight + UiPx(8);
                commands.SetBounds(gap, y, available - gap * 2, naturalSecondRowHeight);
                y += naturalSecondRowHeight;
                outer.Height = y + 4;
            }
            root.AutoScrollMinSize = new Size(0, Math.Max(root.ClientSize.Height, outer.Height));
        }
        root.Tag = (Action)FitGlobalGrid;
        root.ClientSizeChanged += (_, _) => FitGlobalGrid(); FitGlobalGrid();
        root.Controls.Add(outer);
        return root;
    }
    private GroupBox CreateEffectPanel(string title, string prefix, (string Name, double Min, double Max, double Value, string Unit)[] knobs, string typeName, int initialType)
    {
        int width = UiPx(720);
        int height = UiPx(knobs.Length > 8 ? 440d : 280d);
        int minimumHeight = UiPx(knobs.Length > 8 ? 250d : 180d);
        var group = new GroupBox { Text = title, Width = width, Height = height, MinimumSize = new Size(0, minimumHeight), Padding = new Padding(8), ForeColor = TextColor, BackColor = PanelBackground };
        var header = new Panel { Height = UiPx(42), BackColor = PanelBackground };
        var enabled = new CheckBox { Text = "enable", Appearance = Appearance.Button, Left = UiPx(2), Top = UiPx(2), Width = UiPx(130), Height = UiPx(34), TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", (float)(10 * DeviceDpi / 96d * layoutScale), FontStyle.Bold), BackColor = StripHeader, ForeColor = TextColor, UseVisualStyleBackColor = false, FlatStyle = FlatStyle.Flat };
        enabled.FlatAppearance.BorderColor = Color.FromArgb(100, 119, 127); enabled.FlatAppearance.CheckedBackColor = AccentColor;
        string enableAddress = prefix + "/enable"; bool enabledBefore = false;
        enabled.MouseDown += (_, _) => enabledBefore = enabled.Checked;
        enabled.CheckedChanged += (_, _) => { if (learning) enabled.Checked = enabledBefore; else if (!updatingUi) Send(enableAddress, enabled.Checked); };
        Register(enableAddress, enabled, "global:" + prefix + "/enable"); header.Controls.Add(enabled);
        var typeLabel = new Label { Text = typeName, Left = UiPx(150), Top = UiPx(7), Width = UiPx(55), Height = UiPx(25), ForeColor = TextColor, TextAlign = ContentAlignment.MiddleRight };
        var type = new ComboBox { Left = UiPx(212), Top = UiPx(4), Width = UiPx(180), Height = UiPx(32), DropDownStyle = ComboBoxStyle.DropDownList, BackColor = StripHeader, ForeColor = TextColor, Font = new Font("Segoe UI", (float)(10 * DeviceDpi / 96d * layoutScale)) };
        foreach (string option in Enumerable.Range(0, 8).Select(n => $"Type {n}")) type.Items.Add(option);
        type.SelectedIndex = Math.Clamp(initialType, 0, type.Items.Count - 1);
        string typeAddress = prefix + "/" + typeName;
        type.FlatStyle = FlatStyle.Flat;
        type.SelectedIndexChanged += (_, _) => { if (updatingUi || type.SelectedIndex < 0) return; if (learning) SelectLearn("global:" + prefix + "/" + typeName); else Send(typeAddress, type.SelectedIndex); };
        Register(typeAddress, type, "global:" + prefix + "/" + typeName); header.Controls.Add(type);

        var body = new FlowLayoutPanel { AutoScroll = true, WrapContents = true, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(UiPx(2)), BackColor = PanelBackground };
        body.HorizontalScroll.Enabled = false;
        body.HorizontalScroll.Visible = false;
        foreach (var spec in knobs)
        {
            string name = spec.Name, address = prefix + "/" + name, binding = "global:" + prefix + "/" + name;
            var knob = new ParameterKnob { Label = name, Unit = spec.Unit, Minimum = spec.Min, Maximum = spec.Max, Value = spec.Value, Width = UiPx(78), Height = UiPx(86), BackColor = PanelBackground, ForeColor = TextColor, Margin = new Padding(UiPx(3)) };
            double before = knob.Value; knob.MouseDown += (_, _) => before = knob.Value;
            knob.ValueChanged += (_, _) => { if (updatingUi) return; if (learning) knob.Value = before; else Send(address, (float)knob.Value); };
            Register(address, knob, binding); body.Controls.Add(knob);
        }
        var volumePanel = new Panel { Width = UiPx(78), Height = UiPx(170), BackColor = PanelBackground, Margin = new Padding(UiPx(8), UiPx(14), UiPx(8), UiPx(4)) };
        volumePanel.Controls.Add(new Label { Text = "volume", Dock = DockStyle.Top, Height = UiPx(24), ForeColor = TextColor, TextAlign = ContentAlignment.MiddleCenter });
        var volume = new MixerFader { Minimum = -60, Maximum = 6, Value = -3, NormalizedOscValue = false, Left = UiPx(12), Top = UiPx(28), Width = UiPx(52), Height = UiPx(120), BackColor = PanelBackground };
        var volumeText = new Label { Text = "-3 dB", Left = UiPx(2), Top = UiPx(148), Width = UiPx(74), Height = UiPx(20), ForeColor = TextColor, TextAlign = ContentAlignment.MiddleCenter };
        int volumeBefore = volume.Value; volume.MouseDown += (_, _) => volumeBefore = volume.Value;
        volume.ValueChanged += (_, _) => { volumeText.Text = volume.Value + " dB"; if (updatingUi) return; if (learning) volume.Value = volumeBefore; else Send(prefix + "/volume", (float)volume.Value); };
        Register(prefix + "/volume", volume, "global:" + prefix + "/volume"); volumePanel.Controls.Add(volume); volumePanel.Controls.Add(volumeText); body.Controls.Add(volumePanel);
        foreach (Control c in body.Controls) if (c is not ParameterKnob) c.Margin = new Padding(UiPx(3));
        group.Controls.Add(body); group.Controls.Add(header);
        void LayoutEffect()
        {
            int inset = UiPx(8);
            int headerWidth = Math.Max(100, group.ClientSize.Width - inset * 2);
            enabled.Width = Math.Min(UiPx(130), Math.Max(UiPx(84), headerWidth / 3));
            typeLabel.SetBounds(enabled.Right + UiPx(8), UiPx(7), UiPx(44), UiPx(25));
            type.SetBounds(typeLabel.Right + UiPx(4), UiPx(4), Math.Max(UiPx(90), headerWidth - typeLabel.Right - UiPx(4)), UiPx(32));
            header.SetBounds(inset, UiPx(22), headerWidth, UiPx(42));
            body.SetBounds(inset, UiPx(68), Math.Max(UiPx(100), group.ClientSize.Width - inset * 2), Math.Max(UiPx(80), group.ClientSize.Height - UiPx(76)));
        }
        group.SizeChanged += (_, _) => LayoutEffect(); LayoutEffect();
        return group;
    }
    private GroupBox CreateControlRoomPanel()
    {
        int panelHeight = UiPx(580);
        var group = new GroupBox { Text = "Control Room", Width = UiPx(720), Height = panelHeight, MinimumSize = new Size(0, UiPx(160)), Padding = new Padding(UiPx(6)), ForeColor = TextColor, BackColor = PanelBackground };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, WrapContents = true, BackColor = PanelBackground, Padding = new Padding(2) };
        flow.HorizontalScroll.Enabled = false;
        flow.HorizontalScroll.Visible = false;
        foreach (string name in ControlRoomParams)
        {
            string address = "/controlroom/" + name, binding = "global:/controlroom/" + name;
            var row = (FlowLayoutPanel)CreateValueControl(address, name, binding);
            row.Width = UiPx(330); row.Height = UiPx(40); row.Margin = new Padding(UiPx(1));
            foreach (Control child in row.Controls) child.Height = UiPx(32);
            flow.Controls.Add(row);
        }
        void Fit()
        {
            int columns = flow.ClientSize.Width >= UiPx(500) ? 2 : 1;
            int w = Math.Max(1, (flow.ClientSize.Width - UiPx(12)) / columns);
            foreach (FlowLayoutPanel row in flow.Controls.OfType<FlowLayoutPanel>())
            {
                row.Width = w;
                var label = row.Controls.OfType<Label>().FirstOrDefault();
                var text = row.Controls.OfType<TextBox>().FirstOrDefault();
                var set = row.Controls.OfType<Button>().FirstOrDefault();
                if (label != null && text != null && set != null)
                {
                    label.Width = (int)(w * .34);
                    text.Width = (int)(w * .32);
                    set.Width = Math.Max(UiPx(54), (int)(w * .22));
                }
            }
        }
        flow.ClientSizeChanged += (_, _) => Fit(); Fit(); group.Controls.Add(flow); return group;
    }
    private GroupBox CreateSnapshotsGroupsRecorder(DeviceProfile device)
    {
        int panelHeight = UiPx(640);
        var group = new GroupBox { Text = "DUREC / Snapshots / Groups", Width = UiPx(720), Height = panelHeight, MinimumSize = new Size(0, UiPx(160)), Padding = new Padding(UiPx(8)), ForeColor = TextColor, BackColor = PanelBackground };
        var content = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = PanelBackground };
        content.HorizontalScroll.Enabled = false;
        content.HorizontalScroll.Visible = false;
        group.Controls.Add(content);
        var recorder = new GroupBox { Text = "DUREC recorder", Left = UiPx(6), Top = UiPx(20), Width = UiPx(700), Height = UiPx(132), ForeColor = TextColor, BackColor = PanelBackground };
        var recButtons = new FlowLayoutPanel { Dock = DockStyle.Top, Height = UiPx(42), WrapContents = false, BackColor = PanelBackground, Padding = new Padding(UiPx(1)) };
        var recorderButtonControls = new List<Button>();
        foreach (string cmd in new[] { "previous", "stop", "play", "pause", "record", "next" })
        {
            string path = "/durec/" + cmd;
            var b = new Button { Text = cmd switch { "previous" => "|◀", "stop" => "■", "play" => "▶", "pause" => "Ⅱ", "record" => "● REC", _ => "▶|" }, Width = UiPx(64), Height = UiPx(34), Margin = new Padding(UiPx(2)), Enabled = HasDurec(device), Font = new Font("Segoe UI", (float)(9 * DeviceDpi / 96d * layoutScale), FontStyle.Bold) };
            StyleButton(b); b.Click += (_, _) => { if (learning) SelectLearn("global:/durec/" + cmd); else Send(path, 1f); }; Register(path, b, "global:/durec/" + cmd); recButtons.Controls.Add(b); recorderButtonControls.Add(b);
        }
        int uiScale(int value) => UiPx(value);
        recorder.Height = uiScale(92);
        recorder.Controls.Add(recButtons); recorder.Controls.Add(new Label { Text = HasDurec(device) ? "Ready  ·  OSC transport controls" : "DUREC is not available for this interface", Dock = DockStyle.Bottom, Height = uiScale(25), ForeColor = Color.FromArgb(170, 210, 222), TextAlign = ContentAlignment.MiddleLeft });
        content.Controls.Add(recorder);

        var snapshots = new GroupBox { Text = "Snapshots", Left = uiScale(6), Top = uiScale(146), Width = uiScale(300), Height = uiScale(226), ForeColor = TextColor, BackColor = PanelBackground };
        var snapFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = false, BackColor = PanelBackground, Padding = new Padding(2) };
        for (int n = 1; n <= 8; n++)
        {
            int i = n; var row = new FlowLayoutPanel { Width = uiScale(265), Height = uiScale(26), WrapContents = false, Margin = new Padding(uiScale(1)), BackColor = PanelBackground };
            var load = new Button { Text = $"Mix {i}", Width = uiScale(130), Height = uiScale(24), TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(uiScale(1)) };
            StyleButton(load); load.Click += (_, _) => { if (learning) SelectLearn($"global:/snapshot/load/{i}"); else Send($"/snapshot/load/{i}", null); }; Register($"/snapshot/load/{i}", load, $"global:/snapshot/load/{i}");
            var store = new Button { Text = "Store", Width = uiScale(72), Height = uiScale(24), Margin = new Padding(uiScale(1)) }; StyleButton(store); store.Click += (_, _) => { if (learning) SelectLearn($"global:/snapshot/save/{i}"); else Send($"/snapshot/save/{i}", null); }; Register($"/snapshot/save/{i}", store, $"global:/snapshot/save/{i}");
            row.Controls.Add(load); row.Controls.Add(store); snapFlow.Controls.Add(row);
        }
        snapshots.Controls.Add(snapFlow); content.Controls.Add(snapshots);

        var groups = new GroupBox { Text = "Groups", Left = uiScale(316), Top = uiScale(146), Width = uiScale(380), Height = uiScale(226), ForeColor = TextColor, BackColor = PanelBackground };
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 6, Padding = new Padding(uiScale(4)), BackColor = PanelBackground };
        for (int c = 0; c < 4; c++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, uiScale(26)));
        for (int r = 0; r < 5; r++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 20));
        foreach (string heading in new[] { "", "Mute", "Solo", "Fader" }) grid.Controls.Add(new Label { Text = heading, Dock = DockStyle.Fill, ForeColor = TextColor, TextAlign = ContentAlignment.MiddleCenter }, grid.Controls.Count, 0);
        for (int n = 1; n <= 4; n++)
        {
            int row = n; grid.Controls.Add(new Label { Text = n.ToString(), Dock = DockStyle.Fill, ForeColor = TextColor, TextAlign = ContentAlignment.MiddleCenter }, 0, row);
            foreach (var spec in new[] { ("mutegroup", "M"), ("sologroup", "S"), ("fadergroup", "F") })
            {
                string path = $"/{spec.Item1}/{row}"; var b = new Button { Text = spec.Item2 + row, Dock = DockStyle.Fill, Margin = new Padding(2) }; StyleButton(b);
                b.Click += (_, _) => { if (learning) SelectLearn("global:" + path); else Send(path, 1f); }; Register(path, b, "global:" + path); grid.Controls.Add(b, spec.Item1 == "mutegroup" ? 1 : spec.Item1 == "sologroup" ? 2 : 3, row);
            }
        }
        var clear = new Button { Text = "Clear groups", Dock = DockStyle.Fill, Margin = new Padding(2) }; StyleButton(clear); clear.Click += (_, _) => { if (learning) SelectLearn("global:/groups/clear"); else ClearGroups(); }; Register("/groups/clear", clear, "global:/groups/clear"); grid.Controls.Add(clear, 1, 5); grid.SetColumnSpan(clear, 3);
        groups.Controls.Add(grid); content.Controls.Add(groups);
        content.ClientSizeChanged += (_, _) =>
        {
            int w = Math.Max(1, content.ClientSize.Width - uiScale(12));
            int margin = uiScale(6), recorderHeight = uiScale(92), childHeight = uiScale(226), gap = uiScale(6);
            recorder.SetBounds(margin, margin, w, recorderHeight);
            int eachButton = Math.Max(uiScale(42), (recButtons.ClientSize.Width - uiScale(24)) / 6);
            foreach (var button in recorderButtonControls) button.Width = eachButton;
            int lowerTop = margin + recorderHeight + gap;
            if (w >= uiScale(640))
            {
                int half = (w - gap) / 2;
                snapshots.SetBounds(margin, lowerTop, half, childHeight); groups.SetBounds(margin + half + gap, lowerTop, w - half - gap, childHeight);
            }
            else
            {
                snapshots.SetBounds(margin, lowerTop, w, childHeight); groups.SetBounds(margin, lowerTop + childHeight + gap, w, childHeight);
            }
            foreach (Control row in snapFlow.Controls)
            {
                row.Width = Math.Max(1, snapshots.ClientSize.Width - uiScale(10));
                if (row.Controls.Count >= 2)
                {
                    int buttonWidth = Math.Max(uiScale(64), (row.ClientSize.Width - uiScale(8)) / 2);
                    row.Controls[0].Width = buttonWidth + uiScale(18);
                    row.Controls[1].Width = Math.Max(uiScale(54), row.ClientSize.Width - row.Controls[0].Width - uiScale(4));
                }
            }
            int contentBottom = w >= uiScale(640) ? lowerTop + childHeight : lowerTop + childHeight * 2 + gap;
            content.AutoScrollMinSize = new Size(0, contentBottom + margin);
        };
        return group;
    }
    private GroupBox AddParameterGroup(Panel parent, string title, IEnumerable<(string Address, string Label, string Binding)> items)
    {
        var values = items.ToArray();
        int toggleRowHeight = UiPx(40);
        int valueRowHeight = UiPx(48);
        int contentHeight = values.Sum(x => IsValueToggle(x.Label) || x.Label.Equals("recall", StringComparison.OrdinalIgnoreCase) ? toggleRowHeight : valueRowHeight);
        int groupHeight = contentHeight + UiPx(58);
        var group = new GroupBox { Dock = DockStyle.None, Height = groupHeight, MinimumSize = new Size(0, groupHeight), Padding = new Padding(7), ForeColor = TextColor, BackColor = PanelBackground, Margin = new Padding(4) };
        group.Text = title;
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = false, BackColor = PanelBackground, Padding = new Padding(2) };
        foreach (var (address, label, binding) in values)
        {
            var control = CreateValueControl(address, label, binding);
            control.Height = IsValueToggle(label) || label.Equals("recall", StringComparison.OrdinalIgnoreCase) ? toggleRowHeight : valueRowHeight;
            flow.Controls.Add(control);
        }
        void FitRows()
        {
            int width = Math.Max(300, flow.ClientSize.Width - flow.Padding.Horizontal - 4);
            foreach (var rowControl in flow.Controls.OfType<FlowLayoutPanel>())
            {
                rowControl.Width = width;
                var check = rowControl.Controls.OfType<CheckBox>().FirstOrDefault();
                if (check != null) { check.Width = width - 8; continue; }
                var label = rowControl.Controls.OfType<Label>().FirstOrDefault();
                var text = rowControl.Controls.OfType<TextBox>().FirstOrDefault();
                var set = rowControl.Controls.OfType<Button>().FirstOrDefault();
                if (label != null && text != null && set != null)
                {
                    label.Width = (int)(width * .40);
                    text.Width = (int)(width * .30);
                    set.Width = Math.Max(70, (int)(width * .16));
                }
            }
        }
        flow.ClientSizeChanged += (_, _) => FitRows();
        FitRows();
        group.Controls.Add(flow); parent.Controls.Add(group);
        return group;
    }
    private static bool IsValueToggle(string label) =>
        new[] { "enable", "dim", "mainmono", "mutefx", "talkback", "speakerb", "linkab", "phase", "stereo", "48v" }.Contains(label, StringComparer.OrdinalIgnoreCase) ||
        label.EndsWith(" Enable", StringComparison.OrdinalIgnoreCase);
    private Control CreateValueControl(string address, string label, string binding)
    {
        int dpiScale(int value) => UiPx(value);
        var row = new FlowLayoutPanel { Width = 300, Height = dpiScale(IsValueToggle(label) || label.Equals("recall", StringComparison.OrdinalIgnoreCase) ? 40 : 48), WrapContents = false, BackColor = PanelBackground, ForeColor = TextColor, Margin = new Padding(0), Padding = new Padding(0, dpiScale(5), 0, 0) };
        if (label.Equals("recall", StringComparison.OrdinalIgnoreCase))
        {
            var action = new Button { Text = "Recall", Width = dpiScale(120), Height = dpiScale(36) }; StyleButton(action); action.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
            action.Click += (_, _) => { if (learning) SelectLearn(binding); else Send(address, 1f); };
            Register(address, action, binding); row.Controls.Add(action); return row;
        }
        if (IsValueToggle(label))
        {
            var cb = new CheckBox { Appearance = Appearance.Button, Text = label, Width = dpiScale(286), Height = dpiScale(34), ForeColor = TextColor, BackColor = StripHeader, UseVisualStyleBackColor = false, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", 11F, FontStyle.Bold) }; bool original = cb.Checked;
            cb.FlatAppearance.BorderColor = Color.FromArgb(100, 119, 127); cb.FlatAppearance.CheckedBackColor = AccentColor;
            cb.MouseDown += (_, _) => { if (learning) { original = cb.Checked; SelectLearn(binding); } };
            cb.CheckedChanged += (_, _) => { if (learning) cb.Checked = original; else if (!updatingUi) Send(address, cb.Checked); }; Register(address, cb, binding); row.Controls.Add(cb);
        }
        else
        {
            row.Controls.Add(new Label { Text = label, Width = dpiScale(128), Height = dpiScale(36), Padding = new Padding(0, dpiScale(8), 0, 0), ForeColor = TextColor, BackColor = PanelBackground, Font = new Font("Segoe UI", 12F) });
            var txt = new TextBox { Width = dpiScale(82), Height = dpiScale(36), Font = new Font("Segoe UI", 12F), Text = "0", BackColor = StripBackground, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle }; txt.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter && !learning) { e.SuppressKeyPress = true; SendEntry(address, txt.Text); } };
            Register(address, txt, binding); row.Controls.Add(txt);
            var b = new Button { Text = "Set", Width = dpiScale(70), Height = dpiScale(36) }; StyleButton(b); b.Font = new Font("Segoe UI", 10F, FontStyle.Bold); b.Click += (_, _) => { if (learning) SelectLearn(binding); else SendEntry(address, txt.Text); }; row.Controls.Add(b);
        }
        return row;
    }

    private void ShowChannelDetails(DeviceProfile device, string bus, int channel, string name, string view)
    {
        channelDetailsFlow.SuspendLayout(); channelDetailsFlow.Controls.Clear();
        channelDetailsTitle.Text = view switch
        {
            "EQ" => $"{name}  ·  {bus} {channel + 1}  ·  Equalizer",
            "Dynamics" => $"{name}  ·  {bus} {channel + 1}  ·  Dynamics",
            _ => $"{name}  ·  {bus} {channel + 1}  ·  Channel settings"
        };
        string[] parameters = view switch
        {
            "EQ" => Params[bus].Where(p => p.StartsWith("lowcut/", StringComparison.Ordinal) || p.StartsWith("eq/", StringComparison.Ordinal) || p.StartsWith("roomeq/", StringComparison.Ordinal)).ToArray(),
            "Dynamics" => Params[bus].Where(p => p.StartsWith("dynamics/", StringComparison.Ordinal) || p.StartsWith("autolevel/", StringComparison.Ordinal)).ToArray(),
            _ => ChannelSettingsParameters(device, bus, channel)
        };
        foreach (string param in parameters)
        {
            string address = Address(bus, channel, param);
            string binding = $"{bus}:{param}:{channel}";
            channelDetailsFlow.Controls.Add(CreateValueControl(address, ChannelParameterLabel(param), binding));
        }
        channelDetailsFlow.ResumeLayout(true);
        SetChannelDetailsVisible(true);
    }

    private static string[] ChannelSettingsParameters(DeviceProfile device, string bus, int channel) => bus switch
    {
        // Preamp controls are only shown for the model's physical mic-preamp inputs.
        "input" => IsMicPreampInput(device.Model, channel)
            ? ["gain", "48v", "instrument", "pad", "autoset", "msproc", "phase", "width", "pfl", "delay", "color", "stereo"]
            : ["msproc", "phase", "width", "pfl", "delay", "color", "stereo"],
        // Playback strips expose playback-specific channel selection and monitor processing.
        "playback" => ["playchan", "msproc", "phase", "width", "pfl", "delay", "color", "stereo"],
        // Output-only routing and control-room functions must not appear on input/playback strips.
        "output" => ["reflevel", "fxreturn", "crossfeed", "loopback", "talkbacksel", "phase", "width", "delay", "color", "stereo"],
        _ => []
    };

    private static bool IsMicPreampInput(string model, int channel)
    {
        int preampCount = model switch
        {
            "Fireface UFX" or "Fireface UFX II" or "Fireface UFX III" => 4,
            "Fireface UCX" or "Fireface UCX II" or "Babyface" or "Babyface Pro" or "Babyface Pro FS" => 2,
            _ => 0
        };
        return channel >= 0 && channel < preampCount;
    }

    private static string ChannelParameterLabel(string parameter)
    {
        string label = parameter.Replace("lowcut", "Low Cut", StringComparison.Ordinal)
            .Replace("roomeq", "Room EQ", StringComparison.Ordinal)
            .Replace("dynamics", "Dynamics", StringComparison.Ordinal)
            .Replace("autolevel", "Auto Level", StringComparison.Ordinal)
            .Replace("eq", "EQ", StringComparison.Ordinal);
        label = System.Text.RegularExpressions.Regex.Replace(label, @"band(\d+)", "Band $1", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(label.Replace('/', ' ').Replace('_', ' '));
    }

    private void SetChannelDetailsVisible(bool visible)
    {
        channelDetailsPanel.Visible = visible;
        if (channelDetailsPanel.Parent is TableLayoutPanel layout) layout.RowStyles[1].Height = visible ? 320 : 0;
    }

    private void Register(string address, Control control, string binding)
    {
        controlByAddress[address] = control; bindingByAddress[address] = binding;
        if (!addressesByBinding.TryGetValue(binding, out var addresses)) addressesByBinding[binding] = addresses = new List<string>();
        if (!addresses.Contains(address)) addresses.Add(address);
        control.MouseDown += (_, _) => { if (learning) SelectLearn(binding); };
        control.MouseClick += (_, _) => { if (learning && selectedBinding != binding) SelectLearn(binding); };
        PaintLearned(control, IsMapped(binding));
    }
    private bool IsMapped(string binding) => active.Mappings.ContainsKey(binding);
    private void PaintLearned(Control control, bool learned)
    {
        control.BackColor = learned ? Color.FromArgb(42, 105, 76) : control switch
        {
            TextBox => StripBackground,
            ButtonBase => StripHeader,
            MixerFader or PanKnob or ParameterKnob => StripBackground,
            Label => control.Parent?.BackColor ?? PanelBackground,
            _ => control.Parent?.BackColor ?? PanelBackground
        };
        control.ForeColor = TextColor;
        control.Invalidate();
    }
    private string Address(string bus, int ch, string param) => $"/{bus}/{ch}/{param}";
    private static string ChannelKey(DeviceProfile device, string bus, int channel) => $"{device.Name}|{bus}|{channel}";
    private static string ChannelControlAddress(string bus, int channel, string parameter) => $"/{bus}/{channel}/{parameter}";
    private void RefreshFaderAvailability()
    {
        foreach (var device in settings.Devices)
        foreach (string bus in new[] { "input", "playback", "output" }) InvalidateCanvas(device, bus);
        foreach (var profile in settings.Devices)
        foreach (string bus in new[] { "input", "playback", "output" })
        {
            if (!strips.TryGetValue(profile.Name + ":" + bus, out var list)) continue;
            foreach (var strip in list)
            {
                int channel = list.IndexOf(strip);
                var fader = strip.Controls.OfType<MixerFader>().FirstOrDefault();
                var label = strip.Controls.OfType<Label>().FirstOrDefault(x => Equals(x.Tag, "fader-value"));
                if (fader == null) continue;
                fader.Enabled = true;
                if (bus is "input" or "playback") { RefreshRouteFader(profile, bus, channel); continue; }
                if (!channelVolume.TryGetValue(ChannelKey(profile, bus, channel), out double value)) { if (label != null) label.Text = "値未受信"; continue; }
                updatingUi = true;
                try { SetControl(fader, value); }
                finally { updatingUi = false; }
                if (label != null) label.Text = FaderDbText(fader.Value);
            }
        }
    }

    private void RefreshRouteFader(DeviceProfile device, string bus, int channel)
    {
        string prefix = $"{device.Name}|{bus}|{channel}|";
        var levels = receivedRouteLevels
            .Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && !double.IsNegativeInfinity(x.Value))
            .Where(x => int.TryParse(x.Key[prefix.Length..], out int output) && !unavailableChannels.Contains(ChannelKey(device, "output", output)))
            .Select(x => x.Value).ToArray();
        if (levels.Length == 0) return;
        double db = Math.Clamp(levels.Max(), -64.8d, FaderMaximumDb);
        channelVolume[ChannelKey(device, bus, channel)] = MixerFader.NormalizedFromDb(db);
        InvalidateCanvasChannel(device, bus, channel);
        if (!strips.TryGetValue(device.Name + ":" + bus, out var list) || channel < 0 || channel >= list.Count) return;
        var fader = list[channel].Controls.OfType<MixerFader>().FirstOrDefault();
        var label = list[channel].Controls.OfType<Label>().FirstOrDefault(x => Equals(x.Tag, "fader-value"));
        if (fader == null) return;
        updatingUi = true;
        try { SetControl(fader, channelVolume[ChannelKey(device, bus, channel)]); }
        finally { updatingUi = false; }
        if (label != null) label.Text = FaderDbText(db);
    }

    private void SendChannelFader(DeviceProfile device, string bus, int channel, int linearValue)
    {
        if (unavailableChannels.Contains(ChannelKey(device, bus, channel))) return;
        double normalized = Math.Clamp(linearValue / 1000d, 0d, 1d);
        normalized = Math.Min(normalized, FaderMaximumNormalized);
        if (bus == "output")
        {
            channelVolume[ChannelKey(device, bus, channel)] = normalized;
            SendTo(device, ChannelControlAddress(bus, channel, "faderlin"), (float)normalized);
            return;
        }
        double targetDb = MixerFader.DbFromNormalized(normalized) ?? -64.8d;
        ApplyChannelFaderRatio(device, bus, channel, targetDb);
    }

    private void ReflectMidiFader(DeviceProfile device, string bus, int channel, float normalized)
    {
        double requestedDb = MixerFader.DbFromNormalized(Math.Clamp(normalized, 0f, 1f) * FaderMaximumNormalized) ?? -64.8d;
        double actualDb = Math.Clamp(requestedDb, -64.8d, FaderMaximumDb);
        double position = MixerFader.NormalizedFromDb(actualDb);
        channelVolume[ChannelKey(device, bus, channel)] = position;
        InvalidateCanvasChannel(device, bus, channel);
        if (!strips.TryGetValue(device.Name + ":" + bus, out var list) || channel < 0 || channel >= list.Count) return;
        var fader = list[channel].Controls.OfType<MixerFader>().FirstOrDefault();
        var label = list[channel].Controls.OfType<Label>().FirstOrDefault(x => Equals(x.Tag, "fader-value"));
        if (fader == null) return;
        updatingUi = true;
        try { SetControl(fader, position); }
        finally { updatingUi = false; }
        if (label != null) label.Text = FaderDbText(actualDb);
    }

    private void SendChannelPan(DeviceProfile device, string bus, int channel, float pan)
    {
        panValues[ChannelKey(device, bus, channel)] = pan;
        string oscBus = bus == "input" ? "in" : "pb";
        for (int output = 0; output < device.Outputs; output++)
            SendTo(device, $"/mix/{oscBus}/{channel}/{output}/balpan", pan);
        InvalidateCanvasChannel(device, bus, channel);
    }

    private void ApplyChannelFaderRatio(DeviceProfile device, string bus, int channel, double targetDb, bool settledSnapshot = false)
    {
        if (bus is not ("input" or "playback")) return;
        string channelKey = ChannelKey(device, bus, channel);
        if (unavailableChannels.Contains(channelKey)) return;
        string routePrefix = $"{device.Name}|{bus}|{channel}|";
        var knownRoutes = receivedRouteLevels
            .Where(x => x.Key.StartsWith(routePrefix, StringComparison.Ordinal))
            .Select(x =>
        {
                string suffix = x.Key[routePrefix.Length..];
                return int.TryParse(suffix, out int output) ? (Valid: true, Output: output, Key: x.Key, Db: x.Value) : (Valid: false, Output: -1, Key: x.Key, Db: x.Value);
            })
            .Where(x => x.Valid && x.Output >= 0 && x.Output < device.Outputs && !unavailableChannels.Contains(ChannelKey(device, "output", x.Output)))
            .OrderBy(x => x.Output)
            .ToArray();
        if (!settledSnapshot && (knownRoutes.Length == 0 || discoveries.ContainsKey(device)))
        {
            // Startup /sendmix readbacks are the per-output source of truth. Query only
            // when this channel has no route state at all; never gate on hidden/omitted outputs.
            pendingChannelFaderDb[channelKey] = targetDb;
            if (pendingRouteQueries.Add(channelKey))
            {
                if (!discoveries.ContainsKey(device))
                {
                    foreach (string key in receivedRouteLevels.Keys.Where(x => x.StartsWith(routePrefix, StringComparison.Ordinal)).ToArray())
                        receivedRouteLevels.Remove(key);
                    try { sender.Send(device.Host, device.SendPort, "/sendmix", 1f); }
                    catch (Exception ex) { Log("OSC route query error: " + ex.Message); }
                }
                Log($"Waiting for {bus}/{channel} mix readback before applying fader.");
            }
            return;
        }
        // Only the mix route's own exact -infinity readback is silent. The
        // Hardware Output channel fader is unrelated and is never consulted.
        var activeRoutes = knownRoutes.Where(x => !double.IsNegativeInfinity(x.Db)).ToArray();
        if (activeRoutes.Length == 0) return;
        double currentFaderDb = activeRoutes.Max(x => x.Db);
        double clampedTargetDb = Math.Clamp(targetDb, -64.8d, FaderMaximumDb);
        double currentMaximumGain = Math.Pow(10d, currentFaderDb / 20d);
        double targetGain = Math.Pow(10d, clampedTargetDb / 20d);
        double gainRatio = targetGain / currentMaximumGain;
        string oscBus = bus == "input" ? "in" : "pb";
        foreach (var route in activeRoutes)
        {
            double currentRouteGain = Math.Pow(10d, route.Db / 20d);
            double routeTarget = Math.Clamp(20d * Math.Log10(currentRouteGain * gainRatio), -64.8d, FaderMaximumDb);
            string address = $"/mix/{oscBus}/{channel}/{route.Output}/fader";
            SendTo(device, address, (float)routeTarget);
            receivedRouteLevels[route.Key] = routeTarget;
        }
        Log($"Applied {bus}/{channel} fader ratio to {activeRoutes.Length} nonzero Submix route(s); previous maximum {currentFaderDb:0.0} dB, target {clampedTargetDb:0.0} dB.");
        channelVolume[channelKey] = MixerFader.NormalizedFromDb(clampedTargetDb);
        InvalidateCanvasChannel(device, bus, channel);
    }

    private void TryApplyPendingChannelFader(DeviceProfile device, string bus, int channel)
    {
        string key = ChannelKey(device, bus, channel);
        if (!pendingChannelFaderDb.TryGetValue(key, out double targetDb)) return;
        if (discoveries.ContainsKey(device)) return;
        string prefix = key + "|";
        int routeCount = receivedRouteLevels.Keys.Count(route => route.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(route[prefix.Length..], out int output) && output >= 0 && output < device.Outputs);
        if (routeCount == 0) return;

        // /sendmix has no end-of-dump marker. Debounce route replies so the first
        // route packet cannot cause a one-Submix-only fader update.
        int generation = pendingRouteApplyGeneration.GetValueOrDefault(key) + 1;
        pendingRouteApplyGeneration[key] = generation;
        _ = Task.Delay(250).ContinueWith(_ =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() =>
            {
                if (!pendingRouteApplyGeneration.TryGetValue(key, out int latest) || latest != generation ||
                    !pendingChannelFaderDb.TryGetValue(key, out double latestTarget)) return;
                pendingRouteApplyGeneration.Remove(key);
                pendingChannelFaderDb.Remove(key);
                pendingRouteQueries.Remove(key);
                ApplyChannelFaderRatio(device, bus, channel, latestTarget, settledSnapshot: true);
            });
        }, TaskScheduler.Default);
    }
    private void Send(string address, object value)
    {
        SendTo(active, address, value);
    }
    private void SendTo(DeviceProfile device, string address, object value)
    {
        try { sender.Send(device.Host, device.SendPort, address, value); Log($"APP → {address}  {value ?? "(no args)"} [{device.Name}]"); }
        catch (Exception ex) { Log("OSC send error: " + ex.Message); }
    }
    private void SendEntry(string address, string raw)
    {
        object value = float.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float number) ? number : raw;
        Send(address, value);
    }
    private void StartReceiver(int port)
    {
        if (receivers.ContainsKey(port)) return;
        try
        {
            var receiver = new OscReceiver(port);
            receiver.Message += (message, peer) =>
            {
                var packet = (message, peer, port);
                if (message.Address.StartsWith("/level/", StringComparison.Ordinal))
                {
                    if (!settings.MeterDisplay) return;
                    pendingLevels[$"{port}|{peer.Address}|{message.Address}"] = packet;
                }
                else oscQueue.Enqueue(packet);
            };
            receiver.Error += message => Log("OSC receive error: " + message); receivers[port] = receiver;
            connectionStatus.Text = $"OSC listening UDP {port}";
        }
        catch (SocketException ex) { Log($"Could not listen on UDP {port}: {ex.Message}"); }
    }
    private void OnOsc(OscMessage message, IPEndPoint peer, int receivePort)
    {
        // FX send and channel recording state are unrelated to strip fader state.
        // Ignore them here; DURec transport controls remain available separately.
        if (IsChannelStateParameter(message.Address, "fxsend") || IsChannelStateParameter(message.Address, "record")) return;
        var endpoint = settings.Devices.FirstOrDefault(d => d.ReceivePort == receivePort &&
            (d.Host.Equals(peer.Address.ToString(), StringComparison.OrdinalIgnoreCase) ||
             d.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && IPAddress.IsLoopback(peer.Address)));
        if (endpoint != null && !message.Address.Equals("/status/device", StringComparison.Ordinal)) active = endpoint;
        if (message.Address.StartsWith("/status/", StringComparison.Ordinal))
        {
            if (!lastLoggedStatus.TryGetValue(message.Address, out var previous) || !Equals(previous, message.Value))
            {
                lastLoggedStatus[message.Address] = message.Value;
                Log($"APP ← {message.Address}  {message.Value}");
            }
        }
        else if (ShouldLogOscReply(message.Address)) Log($"APP ← {message.Address}  {message.Value}");
        if (message.Address == "/status/connection") connectionStatus.Text = Convert.ToBoolean(message.Value) ? $"{active.Name} · OSC connected" : "TotalMix OSC disconnected";
        if (message.Address == "/status/dsp") connectionStatus.Text = $"{active.Name} · DSP {message.Value}";
        if (message.Address == "/status/device" && message.Value is string name)
        {
            var identifiedProfile = endpoint ?? settings.Devices.FirstOrDefault();
            if (identifiedProfile != null)
            {
                active = identifiedProfile;
                string detectedModel = DetectModel(name);
                bool genericPageName = identifiedProfile.Name.Equals("New device", StringComparison.OrdinalIgnoreCase);
                bool modelChanged = detectedModel != null && !identifiedProfile.Model.Equals(detectedModel, StringComparison.OrdinalIgnoreCase);
                if (detectedModel != null && (modelChanged || genericPageName))
                {
                    string oldName = identifiedProfile.Name;
                    identifiedProfile.Model = detectedModel;
                    identifiedProfile.Name = UniqueDeviceName(detectedModel, identifiedProfile);
                    if (modelChanged) ClearDeviceRuntimeState(oldName);
                    Save();
                    BuildSettingsPage();
                    RebuildDevicePages();
                    Log($"Matched device page '{identifiedProfile.Name}' to TotalMix device '{name}'.");
                    if (!discoveries.ContainsKey(identifiedProfile)) QueryAll(identifiedProfile);
                }
            }
            connectionStatus.Text = "OSC device: " + name;
        }
        var parts = message.Address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (message.Value != null && parts.Length >= 3 && parts[0] is "input" or "playback" or "output" &&
            int.TryParse(parts[1], out int respondingChannel) && discoveries.TryGetValue(active, out var channelDiscovery))
            channelDiscovery.RespondedChannels.Add($"{parts[0]}|{respondingChannel}");
        if (parts.Length == 3 && parts[1].All(char.IsDigit) && parts[2] == "name")
        {
            string bus = parts[0]; int ch = int.Parse(parts[1]);
            if (message.Value is string channelName) channelNames[ChannelKey(active, bus, ch)] = channelName;
            InvalidateCanvasChannel(active, bus, ch);
        }
        if (parts.Length == 3 && parts[0] is "input" or "playback" or "output" && int.TryParse(parts[1], out int stateChannel) && message.Value != null)
        {
            string bus = parts[0], parameter = parts[2], key = ChannelKey(active, bus, stateChannel);
            try
            {
                if (parameter == "balpan") panValues[key] = Convert.ToDouble(message.Value, System.Globalization.CultureInfo.InvariantCulture);
                else if (parameter == "volume") channelVolume[key] = MixerFader.NormalizedFromDb(Convert.ToDouble(message.Value, System.Globalization.CultureInfo.InvariantCulture));
                else if (parameter == "faderlin") channelVolume[key] = Math.Clamp(Convert.ToDouble(message.Value, System.Globalization.CultureInfo.InvariantCulture), 0d, 1d);
                else if (parameter is "mute" or "solo") channelToggles[key + "|" + parameter] = Convert.ToBoolean(message.Value);
                if (parameter is "volume" or "faderlin" or "balpan" or "mute" or "solo") InvalidateCanvasChannel(active, bus, stateChannel);
            }
            catch { }
        }
        if (parts.Length >= 3 && parts[0] is "input" or "playback" or "output" && int.TryParse(parts[1], out int channel))
        {
            string bus = parts[0]; int count = bus switch { "input" => active.Inputs, "playback" => active.Playback, _ => active.Outputs };
            if (discoveries.TryGetValue(active, out var discovery))
            {
                int index = bus == "input" ? 0 : bus == "playback" ? 1 : 2;
                discovery.Max[index] = Math.Max(discovery.Max[index], channel);
            }
            else if (channel >= count) SetCount(bus, channel + 1);
            if (parts[^1] == "stereo" && message.Value is not null) UpdateStereo(bus, channel, Convert.ToBoolean(message.Value));
        }
        if (message.Value != null && controlByAddress.TryGetValue(message.Address, out var control))
        {
            if (control is not MixerFader fader || IsCurrentFaderReply(message.Address, fader))
            {
                if (control is MixerFader currentFader && currentFader.Tag is ValueTuple<DeviceProfile, string, int> target)
                {
                    string parameter = parts[^1];
                    double rawValue = Convert.ToDouble(message.Value, System.Globalization.CultureInfo.InvariantCulture);
                    if (parameter is "volume" or "faderlin")
                    {
                        double value = parameter == "faderlin" ? Math.Clamp(rawValue, 0d, 1d) : MixerFader.NormalizedFromDb(rawValue);
                        channelVolume[ChannelKey(target.Item1, target.Item2, target.Item3)] = value;
                    }
                    currentFader.Enabled = true;
                }
                updatingUi = true;
                try { SetOscControl(control, message); }
                finally { updatingUi = false; }
                UpdateChannelValueDisplay(control);
                if (control is PanKnob && parts.Length == 3 && parts[2] == "balpan")
                    directPanStates.Add(ChannelKey(active, parts[0], int.Parse(parts[1])));
            }
        }
        else if (message.Value != null && parts.Length == 5 && parts[0] == "mix" && parts[1] is "in" or "pb" &&
            int.TryParse(parts[2], out int routeChannel) && int.TryParse(parts[3], out int routeOutput) && parts[4] is "fader" or "faderlin" or "balpan")
        {
            try
            {
                double raw = Convert.ToDouble(message.Value, System.Globalization.CultureInfo.InvariantCulture);
                string routeBus = parts[1] == "in" ? "input" : "playback";
                if (parts[4] == "balpan")
                {
                    if (routeOutput == 0) panValues[ChannelKey(active, routeBus, routeChannel)] = raw;
                    InvalidateCanvasChannel(active, routeBus, routeChannel);
                    return;
                }
                double db = parts[4] == "fader"
                    ? (double.IsNegativeInfinity(raw) || raw <= -200d ? double.NegativeInfinity : raw)
                    : raw <= 0d
                        ? double.NegativeInfinity
                        : MixerFader.DbFromNormalized(Math.Clamp(raw, 0d, 1d)) ?? -64.8d;
                string routeKey = $"{active.Name}|{routeBus}|{routeChannel}|{routeOutput}";
                receivedRouteLevels[routeKey] = db;
                RefreshRouteFader(active, routeBus, routeChannel);
                TryApplyPendingChannelFader(active, routeBus, routeChannel);
            }
            catch { }
        }
        SendMidiFeedback(message.Address, message.Value);
    }
    private static bool IsChannelStateParameter(string address, string parameter)
    {
        string[] parts = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 3 && parts[0] is "input" or "playback" or "output" &&
            int.TryParse(parts[1], out _) && parts[2] == parameter;
    }
    private static bool ShouldLogOscReply(string address)
    {
        if (address.StartsWith("/status/", StringComparison.Ordinal)) return true;
        string[] parts = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 && parts[0] is "input" or "playback" or "output" && int.TryParse(parts[1], out int channel))
            return channel == 0 && parts[2] is "volume" or "fader" or "faderlin" or "balpan";
        return false;
    }
    private bool IsCurrentFaderReply(string address, MixerFader fader)
    {
        if (fader.Tag is not ValueTuple<DeviceProfile, string, int> target) return true;
        return address == ChannelControlAddress(target.Item2, target.Item3, "volume") ||
            address == ChannelControlAddress(target.Item2, target.Item3, "faderlin");
    }
    private void SetOscControl(Control control, OscMessage message)
    {
        if (control is MixerFader fader && fader.Tag is ValueTuple<DeviceProfile, string, int> target)
        {
            double rawValue = Convert.ToDouble(message.Value, System.Globalization.CultureInfo.InvariantCulture);
            double normalized = message.Address.EndsWith("/volume", StringComparison.Ordinal)
                ? MixerFader.NormalizedFromDb(rawValue) : rawValue;
            fader.Value = (int)Math.Round(Math.Clamp(normalized, 0d, 1d) * 1000);
            fader.Enabled = true;
            return;
        }
        if (control is PanKnob pan && message.Address.EndsWith("/balpan", StringComparison.Ordinal))
        {
            pan.Value = Math.Clamp((int)Math.Round(Convert.ToDouble(message.Value, System.Globalization.CultureInfo.InvariantCulture) * 100), pan.Minimum, pan.Maximum);
            return;
        }
        SetControl(control, message.Value);
    }
    private void UpdateChannelValueDisplay(Control control)
    {
        if (control is MixerFader fader)
        {
            var label = fader.Parent?.Controls.OfType<Label>().FirstOrDefault(x => Equals(x.Tag, "fader-value"));
            if (label != null && fader.Tag is ValueTuple<DeviceProfile, string, int> target)
                label.Text = FaderDbText(fader.Value);
            else if (label != null) label.Text = FaderDbText(fader.Value);
        }
        else if (control is PanKnob pan)
        {
            var label = pan.Parent?.Controls.OfType<Label>().FirstOrDefault(x => Equals(x.Tag, "pan-value"));
            if (label != null) label.Text = pan.Value == 0 ? "C" : $"{(pan.Value < 0 ? "L" : "R")}{Math.Abs(pan.Value)}";
        }
    }
    private void DrainPendingUi()
    {
        if (pendingDevicePageRebuildUtc != DateTime.MinValue && DateTime.UtcNow >= pendingDevicePageRebuildUtc)
        {
            pendingDevicePageRebuildUtc = DateTime.MinValue;
            RebuildDevicePages();
        }
        int processed = 0;
        while (processed < 500 && oscQueue.TryDequeue(out var packet))
        {
            OnOsc(packet.Message, packet.Peer, packet.Port);
            processed++;
        }
        // Keep high-rate meter OSC traffic off the UI paint path; fader/status replies
        // still drain at 20 Hz, while the 90+ meter bars repaint at 10 Hz.
        if (++meterRefreshFrame % 2 == 0) foreach (var pair in pendingLevels.ToArray())
        {
            if (pendingLevels.TryRemove(pair.Key, out var packet)) UpdateMeter(packet.Message);
        }
        var newLines = new List<string>(32);
        while (newLines.Count < 250 && pendingLogs.TryDequeue(out var line)) newLines.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
        if (newLines.Count == 0) return;
        logLines.AddRange(newLines);
        if (logLines.Count > 300) logLines.RemoveRange(0, logLines.Count - 300);
        traffic.Lines = logLines.ToArray(); traffic.SelectionStart = traffic.TextLength; traffic.ScrollToCaret();
    }
    private void UpdateMeter(OscMessage message)
    {
        var parts = message.Address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts[0] != "level" || message.Value == null || !meters.TryGetValue(message.Address, out var meter)) return;
        try
        {
            float db = Convert.ToSingle(message.Value);
            int level = Math.Clamp((int)Math.Round((db + 60f) / 60f * 1000f), 0, 1000);
            if (meter.Level != level) meter.Level = level;
        }
        catch { }
    }
    private void SetCount(string bus, int count)
    {
        int current = bus == "input" ? active.Inputs : bus == "playback" ? active.Playback : active.Outputs;
        if (count <= current) return;
        if (bus == "input") active.Inputs = count; else if (bus == "playback") active.Playback = count; else active.Outputs = count;
        Save();
        // Coalesce a burst of newly discovered channel indices into one UI rebuild.
        pendingDevicePageRebuildUtc = DateTime.UtcNow.AddMilliseconds(500);
    }
    private void QueryAll(DeviceProfile device)
    {
        var discovery = new CountDiscovery(); discoveries[device] = discovery;
        // Preserve locally confirmed positions when this device does not send an initial direct fader dump.
        string devicePrefix = device.Name + "|";
        foreach (string key in receivedRouteLevels.Keys.Where(x => x.StartsWith(devicePrefix, StringComparison.Ordinal)).ToArray()) receivedRouteLevels.Remove(key);
        foreach (string key in trimBaseRouteLevels.Keys.Where(x => x.StartsWith(devicePrefix, StringComparison.Ordinal)).ToArray()) trimBaseRouteLevels.Remove(key);
        pendingRouteQueries.RemoveWhere(x => x.StartsWith(devicePrefix, StringComparison.Ordinal));
        directPanStates.RemoveWhere(x => x.StartsWith(devicePrefix, StringComparison.Ordinal));
        if (ReferenceEquals(active, device)) RefreshFaderAvailability();
        try
        {
            sender.Send(device.Host, device.SendPort, "/sendall", 1f); Log($"APP → /sendall  1  ({device.Name})");
            sender.Send(device.Host, device.SendPort, "/sendmix", 1f); Log($"APP → /sendmix  1  ({device.Name})");
            sender.Send(device.Host, device.SendPort, "/sendstate", 1f); Log($"APP → /sendstate  1  ({device.Name})");
        }
        catch (Exception ex) { Log("OSC query error: " + ex.Message); return; }
        _ = Task.Delay(2200).ContinueWith(_ =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() =>
            {
                if (!discoveries.TryGetValue(device, out var current) || !ReferenceEquals(current, discovery)) return;
                discoveries.Remove(device);
                bool channelCountsChanged = false;
                if (discovery.Max[0] >= 0 && device.Inputs != discovery.Max[0] + 1) { device.Inputs = discovery.Max[0] + 1; channelCountsChanged = true; }
                if (discovery.Max[1] >= 0 && device.Playback != discovery.Max[1] + 1) { device.Playback = discovery.Max[1] + 1; channelCountsChanged = true; }
                if (discovery.Max[2] >= 0 && device.Outputs != discovery.Max[2] + 1) { device.Outputs = discovery.Max[2] + 1; channelCountsChanged = true; }
                if (channelCountsChanged)
                {
                    Save();
                    RebuildDevicePages();
                    Log($"Discovered channel counts from /sendall: input {device.Inputs}, playback {device.Playback}, output {device.Outputs}.");
                }
                string prefix = device.Name + "|";
                foreach (string key in unavailableChannels.Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                    unavailableChannels.Remove(key);
                foreach (var (bus, count) in new[] { ("input", device.Inputs), ("playback", device.Playback), ("output", device.Outputs) })
                    for (int channel = 0; channel < count; channel++)
                        if (!discovery.RespondedChannels.Contains($"{bus}|{channel}"))
                            unavailableChannels.Add(ChannelKey(device, bus, channel));
                foreach (var (bus, count) in new[] { ("input", device.Inputs), ("playback", device.Playback) })
                    for (int channel = 0; channel < count; channel++)
                        TryApplyPendingChannelFader(device, bus, channel);
                foreach (string bus in new[] { "input", "playback", "output" })
                    if (busCanvases.TryGetValue(device.Name + ":" + bus, out var canvas)) canvas.RefreshChannelLayout();
                // /sendall is a state query. Rebuilding every strip when its final channel
                // index arrives causes a second full-screen paint shortly after startup.
                // Channel counts remain user/model configured; count edits rebuild explicitly.
                RefreshFaderAvailability();
                int faderCount = channelVolume.Keys.Count(x => x.StartsWith(device.Name + "|", StringComparison.Ordinal));
                int panCount = directPanStates.Count(x => x.StartsWith(device.Name + "|", StringComparison.Ordinal));
                int routeCount = receivedRouteLevels.Keys.Count(x => x.StartsWith(device.Name + "|", StringComparison.Ordinal));
                int unavailableCount = unavailableChannels.Count(x => x.StartsWith(device.Name + "|", StringComparison.Ordinal));
                Log($"State read {device.Name}: channel replies={discovery.RespondedChannels.Count}, unavailable channels hidden={unavailableCount}; direct Volume={faderCount}, Pan={panCount}; route fader readbacks={routeCount}.");
            });
        });
    }
    private void UpdateStereo(string bus, int ch, bool stereo)
    {
        stripStereo[active.Name + ":" + bus + ":" + ch] = stereo;
        if (busCanvases.TryGetValue(active.Name + ":" + bus, out var canvas)) canvas.RefreshChannelLayout();
        if (!strips.TryGetValue(active.Name + ":" + bus, out var list) || ch >= list.Count) return;
        if (ch + 1 < list.Count) list[ch + 1].Visible = !stereo;
    }
    private static void SetControl(Control control, object value)
    {
        try
        {
            switch (control)
            {
                case MixerFader f: f.Value = f.NormalizedOscValue
                    ? Math.Clamp((int)Math.Round(Convert.ToSingle(value) * (f.Maximum - f.Minimum) + f.Minimum), f.Minimum, f.Maximum)
                    : Math.Clamp((int)Math.Round(Convert.ToSingle(value)), f.Minimum, f.Maximum); break;
                case PanKnob k:
                    double pan = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
                    if (Equals(k.Tag, "output-pan")) pan = pan * 2 - 1;
                    k.Value = Math.Clamp((int)Math.Round(pan * 100), k.Minimum, k.Maximum); break;
                case ParameterKnob k: k.Value = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case CheckBox c: c.Checked = Convert.ToBoolean(value); break;
                case TextBox x: x.Text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case ComboBox c: c.SelectedIndex = Math.Clamp((int)Math.Round(Convert.ToDouble(value)), 0, Math.Max(0, c.Items.Count - 1)); break;
            }
        }
        catch { }
    }
    private void ToggleLearn()
    {
        if (learning) { CancelLearn(); return; }
        // MIDI Learn cannot receive controller movement unless checked inputs are open.
        // Re-open them here so a stopped connection after device refresh is not silent.
        if (midiInputConnections.Count == 0 && midiInputs.CheckedItems.Count > 0) ConnectMidi();
        if (midiInputConnections.Count == 0)
        {
            learnStatus.Text = "No MIDI input connected. Check MIDI devices in Settings and click Connect checked.";
            Log("MIDI Learn not started: no MIDI input connection is open.");
            return;
        }
        oldMappings.Clear(); foreach (var device in settings.Devices) oldMappings[device] = device.Mappings.ToDictionary(x => x.Key, x => new MidiMap { Kind = x.Value.Kind, Channel = x.Value.Channel, Number = x.Value.Number });
        learning = true; learnButton.Text = "Learning…"; applyButton.Enabled = cancelButton.Enabled = true;
        foreach (var canvas in busCanvases.Values) canvas.learningActive = true;
        learnStatus.Text = "Select a mixer component, then send a CC, pitch bend or note message.";
    }
    private void SelectLearn(string binding)
    {
        if (!learning) return; selectedBinding = binding; pendingLearn = true; learnStatus.Text = $"Selected {binding}. Send the MIDI message to assign it.";
    }
    private void RemoveLearn(string binding)
    {
        if (!learning) return;
        bool removed = false;
        foreach (var device in settings.Devices) removed |= device.Mappings.Remove(binding);
        if (selectedBinding == binding) { selectedBinding = ""; pendingLearn = false; }
        foreach (var canvas in busCanvases.Values) canvas.Invalidate();
        foreach (var pair in bindingByAddress)
            if (pair.Value == binding && controlByAddress.TryGetValue(pair.Key, out var control)) PaintLearned(control, false);
        Save();
        learnStatus.Text = removed ? $"Removed MIDI assignment for {binding}." : $"No MIDI assignment for {binding}.";
        Log(removed ? $"MIDI Learn removed {binding}." : $"MIDI Learn removal requested for unassigned {binding}.");
    }
    private void ApplyLearn()
    {
        learning = pendingLearn = false; selectedBinding = ""; learnButton.Text = "Start MIDI Learn"; applyButton.Enabled = cancelButton.Enabled = false;
        foreach (var canvas in busCanvases.Values) { canvas.learningActive = false; canvas.Invalidate(); }
        foreach (var pair in bindingByAddress) if (controlByAddress.TryGetValue(pair.Key, out var c)) PaintLearned(c, IsMapped(pair.Value));
        learnStatus.Text = "Learn mappings applied to all channels in each bus."; Save();
    }
    private void CancelLearn()
    {
        foreach (var device in settings.Devices) device.Mappings = oldMappings.GetValueOrDefault(device, new Dictionary<string, MidiMap>()).ToDictionary(x => x.Key, x => new MidiMap { Kind = x.Value.Kind, Channel = x.Value.Channel, Number = x.Value.Number });
        learning = pendingLearn = false; selectedBinding = "";
        foreach (var canvas in busCanvases.Values) { canvas.learningActive = false; canvas.Invalidate(); }
        learnButton.Text = "Start MIDI Learn"; applyButton.Enabled = cancelButton.Enabled = false;
        foreach (var pair in bindingByAddress) if (controlByAddress.TryGetValue(pair.Key, out var c)) PaintLearned(c, IsMapped(pair.Value));
        learnStatus.Text = "Temporary learn changes cancelled.";
    }
    private void RefreshMidi()
    {
        try
        {
            var inputSelection = midiListsInitialized
                ? midiInputs.CheckedItems.Cast<MidiDeviceChoice>().Select(x => x.Key).ToHashSet(StringComparer.Ordinal)
                : (settings.MidiInputs ?? []).ToHashSet(StringComparer.Ordinal);
            var outputSelection = midiListsInitialized
                ? midiOutputs.CheckedItems.Cast<MidiDeviceChoice>().Select(x => x.Key).ToHashSet(StringComparer.Ordinal)
                : (settings.MidiOutputs ?? []).ToHashSet(StringComparer.Ordinal);
            bool migrateInput = !midiListsInitialized && inputSelection.Count == 0 && !string.IsNullOrWhiteSpace(settings.MidiIn);
            bool migrateOutput = !midiListsInitialized && outputSelection.Count == 0 && !string.IsNullOrWhiteSpace(settings.MidiOut);
            FillMidiList(midiInputs, WinMmMidi.InputDevices(), inputSelection, migrateInput ? settings.MidiIn : null);
            FillMidiList(midiOutputs, WinMmMidi.OutputDevices(), outputSelection, migrateOutput ? settings.MidiOut : null);
            midiListsInitialized = true;
        }
        catch (Exception ex) { Log("MIDI enumeration error: " + ex.Message); }
    }

    private static void FillMidiList(CheckedListBox list, (int Index, string Name)[] devices, HashSet<string> selectedKeys, string legacyName)
    {
        var duplicateNames = devices.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Where(x => x.Count() > 1).Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        list.BeginUpdate();
        try
        {
            list.Items.Clear();
            foreach (var (index, name) in devices)
            {
                string display = duplicateNames.Contains(name) ? $"{name}  [MIDI {index + 1}]" : name;
                var choice = new MidiDeviceChoice(index, name, display);
                int itemIndex = list.Items.Add(choice);
                bool isSelected = selectedKeys.Contains(choice.Key) || legacyName != null && name.Equals(legacyName, StringComparison.OrdinalIgnoreCase);
                if (isSelected) list.SetItemChecked(itemIndex, true);
            }
        }
        finally { list.EndUpdate(); }
    }

    private void ConnectMidi()
    {
        DisposeMidiConnections();
        var selectedInputs = midiInputs.CheckedItems.Cast<MidiDeviceChoice>().ToArray();
        var selectedOutputs = midiOutputs.CheckedItems.Cast<MidiDeviceChoice>().ToArray();
        var availableInputs = WinMmMidi.InputDevices().ToDictionary(x => $"{x.Index}|{x.Name}");
        var availableOutputs = WinMmMidi.OutputDevices().ToDictionary(x => $"{x.Index}|{x.Name}");
        settings.MidiInputs = selectedInputs.Select(x => x.Key).ToList();
        settings.MidiOutputs = selectedOutputs.Select(x => x.Key).ToList();
        settings.MidiIn = selectedInputs.FirstOrDefault()?.Name ?? "";
        settings.MidiOut = selectedOutputs.FirstOrDefault()?.Name ?? "";
        int inputCount = 0, outputCount = 0;
        foreach (var selected in selectedInputs)
        {
            if (!availableInputs.TryGetValue(selected.Key, out var current)) { Log($"MIDI input is no longer available: {selected.Name}"); continue; }
            var connection = new WinMmMidi(); connection.Received += message => BeginInvoke(() => OnMidi(message)); connection.Error += Log;
            try { connection.OpenInput(current.Index); midiInputConnections.Add(connection); inputCount++; }
            catch (Exception ex) { connection.Dispose(); Log($"MIDI input '{selected.Name}': {ex.Message}"); }
        }
        foreach (var selected in selectedOutputs)
        {
            if (!availableOutputs.TryGetValue(selected.Key, out var current)) { Log($"MIDI output is no longer available: {selected.Name}"); continue; }
            var connection = new WinMmMidi(); connection.Error += Log;
            try { connection.OpenOutput(current.Index); midiOutputConnections.Add(connection); outputCount++; }
            catch (Exception ex) { connection.Dispose(); Log($"MIDI output '{selected.Name}': {ex.Message}"); }
        }
        Save(); Log($"MIDI connected: {inputCount} input(s), {outputCount} output(s).");
    }

    private void DisposeMidiConnections()
    {
        foreach (var connection in midiInputConnections) connection.Dispose();
        foreach (var connection in midiOutputConnections) connection.Dispose();
        midiInputConnections.Clear(); midiOutputConnections.Clear();
    }
    private void OnMidi(MidiInput message)
    {
        int type = message.Status & 0xf0, ch = message.Status & 0xf;
        string kind; int number; float normalized;
        if (type == 0xb0) { kind = "cc"; number = message.Data1; normalized = message.Data2 / 127f; }
        else if (type == 0xe0) { kind = "pb"; number = 0; normalized = ((message.Data2 << 7) | message.Data1) / 16383f; }
        else if (type == 0x90 || type == 0x80) { kind = "note"; number = message.Data1; normalized = type == 0x90 ? message.Data2 / 127f : 0; }
        else return;
        Log($"MIDI ← {kind} ch{ch + 1} #{number} = {normalized:0.000}");
        if (learning && pendingLearn)
        {
            foreach (var device in settings.Devices) device.Mappings[selectedBinding] = new MidiMap { Kind = kind, Channel = ch, Number = number };
            pendingLearn = false; learnStatus.Text = $"Assigned {selectedBinding} ← {kind} ch{ch + 1} #{number}; active temporarily";
            Log($"MIDI Learn assigned {selectedBinding} ← {kind} ch{ch + 1} #{number}.");
            foreach (var pair in bindingByAddress) if (pair.Value == selectedBinding && controlByAddress.TryGetValue(pair.Key, out var c)) PaintLearned(c, true);
            Save(); ApplyMidiBinding(selectedBinding, normalized); return;
        }
        bool matched = false;
        foreach (var pair in active.Mappings)
        {
            var map = pair.Value; if (map.Kind != kind || map.Channel != ch || map.Number != number) continue;
            matched = true;
            Log($"MIDI match ch{ch + 1} #{number} → {pair.Key}.");
            ApplyMidiBinding(pair.Key, normalized);
        }
        if (!matched) Log($"MIDI has no mapping: {kind} ch{ch + 1} #{number}.");
    }
    private void ApplyMidiBinding(string binding, float normalized)
    {
        var addresses = addressesByBinding.GetValueOrDefault(binding, []);
        if (binding.StartsWith("input:") || binding.StartsWith("playback:") || binding.StartsWith("output:"))
        {
            string[] bits = binding.Split(':'); string bus = bits[0], param = bits[1];
            foreach (var device in settings.Devices)
            {
                int count = bus == "input" ? device.Inputs : bus == "playback" ? device.Playback : device.Outputs;
                int firstChannel = param != "send" && bits.Length > 2 ? int.Parse(bits[2]) : 0;
                int channelEnd = param != "send" && bits.Length > 2 ? Math.Min(count, firstChannel + 1) : count;
                if (param == "send")
                {
                    int output = int.Parse(bits[2]); string oscBus = bus switch { "input" => "in", "playback" => "pb", _ => "output" };
                    if (unavailableChannels.Contains(ChannelKey(device, "output", output))) continue;
                    for (int n = 0; n < count; n++)
                    {
                        if (unavailableChannels.Contains(ChannelKey(device, bus, n))) continue;
                        SendTo(device, $"/mix/{oscBus}/{n}/{output}/faderlin", normalized);
                    }
                }
                else for (int n = firstChannel; n < channelEnd; n++)
                {
                    if (unavailableChannels.Contains(ChannelKey(device, bus, n))) continue;
                    if (param == "faderlin") { SendChannelFader(device, bus, n, (int)Math.Round(normalized * 1000)); ReflectMidiFader(device, bus, n, normalized); continue; }
                    if (param == "balpan" && bus is "input" or "playback") { SendChannelPan(device, bus, n, ScaleFor(param, normalized)); continue; }
                    string address = param is "balpan" or "faderlin" ? ChannelControlAddress(bus, n, param) : Address(bus, n, param);
                    float scaled = param == "balpan" ? ScaleFor(param, normalized) : normalized;
                    SendTo(device, address, IsToggle(param) ? normalized >= .5f : scaled);
                }
            }
        }
        else if (binding == "global:/groups/clear") foreach (var device in settings.Devices) ClearGroups(device);
        else if (addresses.Count > 0)
        {
            string address = addresses[0]; bool action = address.StartsWith("/durec/") || address.StartsWith("/snapshot/") || address.StartsWith("/mute") || address.StartsWith("/solo") || address.StartsWith("/fadergroup/") || address == "/controlroom/recall";
            foreach (var device in settings.Devices)
            {
                if (address.StartsWith("/durec/") && !HasDurec(device)) continue;
                SendTo(device, address, action ? 1f : normalized);
            }
        }
    }
    private void ClearGroups()
    {
        for (int i = 1; i <= 4; i++) foreach (var kind in new[] { "mutegroup", "sologroup", "fadergroup" }) Send($"/{kind}/{i}", 0f);
    }
    private void ClearGroups(DeviceProfile device)
    {
        for (int i = 1; i <= 4; i++) foreach (var kind in new[] { "mutegroup", "sologroup", "fadergroup" }) SendTo(device, $"/{kind}/{i}", 0f);
    }
    private static bool IsToggle(string param) => param is "mute" or "solo" or "phase" or "stereo" or "eq/enable" or "dynamics/enable" or "autolevel/enable" or "lowcut/enable";
    private static string FaderDbText(int linear)
    {
        double? db = MixerFader.DbFromNormalized(linear / 1000d);
        return db is null ? "−∞ dB" : db.Value.ToString("+0.0;-0.0;0.0", System.Globalization.CultureInfo.InvariantCulture) + " dB";
    }
    private static string FaderDbText(double db) => db <= -299d
        ? "−∞ dB"
        : db.ToString("+0.0;-0.0;0.0", System.Globalization.CultureInfo.InvariantCulture) + " dB";
    private static float ScaleFor(string param, float x) => param == "balpan" ? x * 2f - 1f : x;
    private void SendMidiFeedback(string address, object value)
    {
        if (midiOutputConnections.Count == 0 || value == null || !bindingByAddress.TryGetValue(address, out string binding) || !active.Mappings.TryGetValue(binding, out var map)) return;
        var parts = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        float x;
        try
        {
            float raw = Convert.ToSingle(value, System.Globalization.CultureInfo.InvariantCulture);
                    x = address.EndsWith("/volume", StringComparison.Ordinal) ? (float)Math.Clamp(MixerFader.NormalizedFromDb(raw) / FaderMaximumNormalized, 0d, 1d)
                : address.EndsWith("/faderlin", StringComparison.Ordinal) ? (float)Math.Clamp(raw / FaderMaximumNormalized, 0d, 1d)
                : address.EndsWith("/balpan", StringComparison.Ordinal) ? Math.Clamp((raw + 1f) / 2f, 0f, 1f)
                : Math.Clamp(raw, 0f, 1f);
        }
        catch { x = 0; }
        foreach (var midi in midiOutputConnections)
        {
            if (map.Kind == "cc") midi.Send(0xb0 | map.Channel, map.Number, (int)Math.Round(x * 127));
            else if (map.Kind == "note") midi.Send(0x90 | map.Channel, map.Number, (int)Math.Round(x * 127));
            else if (map.Kind == "pb") { int n = (int)Math.Round(x * 16383); midi.Send(0xe0 | map.Channel, n & 127, n >> 7); }
        }
    }
    private void SetStartup(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null) return;
            if (enabled) key.SetValue("TotalmixOSC", $"\"{Application.ExecutablePath}\""); else key.DeleteValue("TotalmixOSC", false);
        }
        catch (Exception ex) { Log("Startup setting error: " + ex.Message); }
    }
    private void Save()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!); File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception ex) { Log("Settings save error: " + ex.Message); }
    }
    private void Log(string message)
    {
        if (!IsDisposed) pendingLogs.Enqueue(message);
    }
    private void ShowWindow() { ShowInTaskbar = true; WindowState = FormWindowState.Maximized; Show(); Activate(); }
    private void HideToTray() { Save(); ShowInTaskbar = false; Hide(); tray.ShowBalloonTip(1000, "TotalMix OSC Controller", "The controller is still running in the notification area.", ToolTipIcon.Info); }
    private void ExitApp()
    {
        shuttingDown = true; Save(); Close(); Application.Exit();
    }
    private void Cleanup()
    {
        uiTimer.Stop(); uiTimer.Dispose(); Save(); DisposeMidiConnections();
        foreach (var receiver in receivers.Values) receiver.Dispose(); sender.Dispose(); tray.Visible = false; tray.Dispose();
    }
}

internal abstract class MeterControlBase : Control
{
    protected MeterControlBase()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        TabStop = true;
        ForeColor = Color.FromArgb(238, 243, 245);
    }
}

internal sealed class MixerFader : MeterControlBase
{
    private int value;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Horizontal { get; set; }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ScalarMode { get; set; }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool NormalizedOscValue { get; set; } = true;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Minimum { get; set; }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Maximum { get; set; } = 1000;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => value;
        set
        {
            int next = Math.Clamp(value, Minimum, Maximum);
            if (this.value == next) return;
            this.value = next; Invalidate(); ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public event EventHandler ValueChanged;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        const float designWidth = 54f, designHeight = 140f;
        float scale = Math.Min(ClientSize.Width / designWidth, ClientSize.Height / designHeight);
        if (scale <= 0) return;
        var state = e.Graphics.Save();
        e.Graphics.TranslateTransform((ClientSize.Width - designWidth * scale) / 2f, (ClientSize.Height - designHeight * scale) / 2f);
        e.Graphics.ScaleTransform(scale, scale);
        if (Horizontal)
        {
            // Use the same finished 54x140 drawing for horizontal faders by
            // rotating the drawing coordinate system, then scale it uniformly.
            e.Graphics.Restore(state);
            state = e.Graphics.Save();
            const float horizontalWidth = 140f, horizontalHeight = 54f;
            scale = Math.Min(ClientSize.Width / horizontalWidth, ClientSize.Height / horizontalHeight);
            if (scale <= 0) return;
            e.Graphics.TranslateTransform((ClientSize.Width - horizontalWidth * scale) / 2f, (ClientSize.Height - horizontalHeight * scale) / 2f);
            e.Graphics.ScaleTransform(scale, scale);
            int left = 9, right = 131, centerY = 27;
            using var hRail = new SolidBrush(Color.FromArgb(17, 22, 25)); e.Graphics.FillRectangle(hRail, left, centerY - 3, right - left, 6);
            using var hTicks = new Pen(Color.FromArgb(112, 129, 136));
            for (int i = 0; i <= 4; i++) { int x = left + (right - left) * i / 4; e.Graphics.DrawLine(hTicks, x, centerY + 6, x, centerY + 11); }
            float hValue = Maximum == Minimum ? 0 : (Value - Minimum) / (float)(Maximum - Minimum);
            int thumbX = left + (int)Math.Round(hValue * (right - left));
            using var hThumb = new SolidBrush(Color.FromArgb(0, 147, 219)); using var hEdge = new Pen(Color.FromArgb(155, 221, 250));
            var hCap = new Rectangle(thumbX - 13, centerY - 6, 26, 12); e.Graphics.FillRectangle(hThumb, hCap); e.Graphics.DrawRectangle(hEdge, hCap);
            e.Graphics.Restore(state);
            return;
        }
        int center = 27;
        int top = 9, bottom = 131;
        using var rail = new SolidBrush(Color.FromArgb(17, 22, 25));
        e.Graphics.FillRectangle(rail, center - 2, top, 4, bottom - top);
        using var ticks = new Pen(Color.FromArgb(112, 129, 136));
        if (ScalarMode)
        {
            foreach (double p in new[] { 0d, .25d, .5d, .75d, 1d })
            {
                int y = bottom - (int)Math.Round(p * (bottom - top));
                e.Graphics.DrawLine(ticks, center + 5, y, center + (p is 0d or .5d or 1d ? 17 : 12), y);
            }
        }
        else foreach (int db in new[] { -60, -40, -20, -10, -6, 0, 6 })
        {
            float p = (float)MixerFader.NormalizedFromDb(db);
            int y = bottom - (int)Math.Round(p * (bottom - top));
            e.Graphics.DrawLine(ticks, center + 5, y, center + (db is -60 or -20 or 0 or 6 ? 17 : 12), y);
        }
        float normalized = Maximum == Minimum ? 0 : (Value - Minimum) / (float)(Maximum - Minimum);
        int thumbY = bottom - (int)Math.Round(normalized * (bottom - top));
        var cap = new Rectangle(center - 15, thumbY - 6, 30, 12);
        using var thumb = new System.Drawing.Drawing2D.LinearGradientBrush(cap, Color.FromArgb(174, 185, 187), Color.FromArgb(71, 83, 87), System.Drawing.Drawing2D.LinearGradientMode.Vertical);
        using var edge = new Pen(Color.FromArgb(18, 23, 25));
        e.Graphics.FillRectangle(thumb, cap); e.Graphics.DrawRectangle(edge, cap);
        Point[] marker = [new Point(cap.Left - 5, thumbY), new Point(cap.Left - 1, thumbY - 4), new Point(cap.Left - 1, thumbY + 4)];
        using var markerBrush = new SolidBrush(Color.FromArgb(241, 181, 48)); e.Graphics.FillPolygon(markerBrush, marker);
        e.Graphics.Restore(state);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus(); base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { Capture = true; SetFromPoint(e.Location); }
    }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (Capture && e.Button == MouseButtons.Left) SetFromPoint(e.Location); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Capture = false; }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Value += Math.Sign(e.Delta) * Math.Max(1, (Maximum - Minimum) / 100); }
    public static double? DbFromNormalized(double normalized)
    {
        double position = Math.Clamp(normalized, 0d, 1d) * 1023d;
        double db = position >= 649d
            ? position * 0.0320855615d - 26.8235294118d
            : position * position * (-1d / 11033d) + position * 0.1497326203d - 65d;
        return db < -64.9d ? null : db;
    }
    public static double NormalizedFromDb(double db)
    {
        double position = db >= -6d
            ? (db + 26.8235294118d) / 0.0320855615d
            : 826d - Math.Sqrt(-34869d - 11033d * db);
        return Math.Clamp(position / 1023d, 0d, 1d);
    }
    private void SetFromPoint(Point point)
    {
        double normalized;
        if (Horizontal)
        {
            int left = 9, right = ClientSize.Width - 9;
            normalized = Math.Clamp((point.X - left) / (double)Math.Max(1, right - left), 0, 1);
        }
        else
        {
            int top = 9, bottom = ClientSize.Height - 9;
            normalized = Math.Clamp((bottom - point.Y) / (double)Math.Max(1, bottom - top), 0, 1);
        }
        Value = Minimum + (int)Math.Round(normalized * (Maximum - Minimum));
    }
}

internal sealed class ParameterKnob : MeterControlBase
{
    private double value;
    private int dragY;
    private double dragValue;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Label { get; set; } = "";
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Unit { get; set; } = "";
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public double Minimum { get; set; }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public double Maximum { get; set; } = 1;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public double Value
    {
        get => value;
        set
        {
            double next = Math.Clamp(value, Minimum, Maximum);
            if (Math.Abs(this.value - next) < 0.0001) return;
            this.value = next; Invalidate(); ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public event EventHandler ValueChanged;
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        const float designWidth = 78f, designHeight = 86f;
        float scale = Math.Min(ClientSize.Width / designWidth, ClientSize.Height / designHeight);
        if (scale <= 0) return;
        var state = e.Graphics.Save();
        e.Graphics.TranslateTransform((ClientSize.Width - designWidth * scale) / 2f, (ClientSize.Height - designHeight * scale) / 2f);
        e.Graphics.ScaleTransform(scale, scale);
        float cx = designWidth / 2f, cy = 27f;
        float radius = 22f;
        float start = 135f, sweep = 270f;
        using var track = new Pen(Color.FromArgb(100, 120, 128), Math.Max(3, radius * .12f));
        using var active = new Pen(Color.FromArgb(75, 188, 208), Math.Max(3, radius * .12f));
        var arc = new RectangleF(cx - radius, cy - radius, radius * 2, radius * 2);
        e.Graphics.DrawArc(track, arc, start, sweep);
        double normalized = Maximum <= Minimum ? 0 : Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1);
        if (normalized > 0.001) e.Graphics.DrawArc(active, arc, start, (float)(sweep * normalized));
        float angle = (float)((start + sweep * normalized) * Math.PI / 180d);
        using var face = new SolidBrush(Color.FromArgb(31, 39, 43));
        using var outline = new Pen(Color.FromArgb(130, 151, 160));
        e.Graphics.FillEllipse(face, cx - radius * .73f, cy - radius * .73f, radius * 1.46f, radius * 1.46f);
        e.Graphics.DrawEllipse(outline, cx - radius * .73f, cy - radius * .73f, radius * 1.46f, radius * 1.46f);
        using var needle = new Pen(Color.FromArgb(0, 174, 225), 2.5f);
        e.Graphics.DrawLine(needle, cx, cy, cx + MathF.Cos(angle) * radius * .55f, cy + MathF.Sin(angle) * radius * .55f);
        string valueText = Unit == "Hz" && Value >= 1000 ? (Value / 1000d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "k" :
            Value.ToString(Maximum <= 1 ? "0.00" : Maximum <= 10 ? "0.00" : "0.#", System.Globalization.CultureInfo.InvariantCulture);
        using var valueFont = new Font("Segoe UI", 8.5F, FontStyle.Bold);
        TextRenderer.DrawText(e.Graphics, valueText, valueFont, Rectangle.Round(new RectangleF(cx - radius * .72f, cy - 11, radius * 1.44f, 22)), ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        using var labelFont = new Font("Segoe UI", 8.5F);
        TextRenderer.DrawText(e.Graphics, Label, labelFont, new Rectangle(2, 51, (int)designWidth - 4, 17), ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        if (!string.IsNullOrEmpty(Unit) && Unit != "Hz")
            TextRenderer.DrawText(e.Graphics, Unit, labelFont, new Rectangle(2, 69, (int)designWidth - 4, 15), Color.FromArgb(170, 190, 197), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        e.Graphics.Restore(state);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e); Focus();
        if (e.Button == MouseButtons.Left) { dragY = e.Y; dragValue = Value; Capture = true; }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Capture && e.Button == MouseButtons.Left) Value = dragValue + (dragY - e.Y) * (Maximum - Minimum) / 140d;
    }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Capture = false; }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Value += Math.Sign(e.Delta) * (Maximum - Minimum) / 100d; }
}

internal sealed class PanKnob : MeterControlBase
{
    private int value;
    private int dragStartY, dragStartValue;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Minimum { get; set; } = -100;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Maximum { get; set; } = 100;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => value;
        set
        {
            int next = Math.Clamp(value, Minimum, Maximum);
            if (this.value == next) return;
            this.value = next; Invalidate(); ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public event EventHandler ValueChanged;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float cx = ClientSize.Width / 2f, cy = ClientSize.Height / 2f;
        float start = 135f, sweep = 270f;
        using var ticks = new Pen(Color.FromArgb(145, 162, 169), 1.5f);
        for (int i = 0; i <= 10; i++)
        {
            float a = (start + sweep * i / 10f) * MathF.PI / 180f;
            float r1 = 25, r2 = i == 5 ? 20 : 22;
            e.Graphics.DrawLine(ticks, cx + MathF.Cos(a) * r1, cy + MathF.Sin(a) * r1, cx + MathF.Cos(a) * r2, cy + MathF.Sin(a) * r2);
        }
        using var face = new SolidBrush(Color.FromArgb(31, 39, 43));
        using var outline = new Pen(Color.FromArgb(128, 148, 155), 1.5f);
        e.Graphics.FillEllipse(face, cx - 17, cy - 17, 34, 34); e.Graphics.DrawEllipse(outline, cx - 17, cy - 17, 34, 34);
        float normalized = Maximum == Minimum ? 0.5f : (Value - Minimum) / (float)(Maximum - Minimum);
        float needleAngle = (start + sweep * normalized) * MathF.PI / 180f;
        using var needle = new Pen(Color.FromArgb(0, 174, 225), 3f);
        e.Graphics.DrawLine(needle, cx, cy, cx + MathF.Cos(needleAngle) * 13, cy + MathF.Sin(needleAngle) * 13);
        using var center = new SolidBrush(Color.FromArgb(230, 237, 239)); e.Graphics.FillEllipse(center, cx - 2, cy - 2, 4, 4);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus(); base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { dragStartY = e.Y; dragStartValue = Value; Capture = true; }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Capture && e.Button == MouseButtons.Left)
            Value = dragStartValue + (int)Math.Round((dragStartY - e.Y) * (Maximum - Minimum) / 120d);
    }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Capture = false; }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Value += Math.Sign(e.Delta) * 2; }
    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Left or Keys.Down) Value--;
        else if (e.KeyCode is Keys.Right or Keys.Up) Value++;
        else base.OnKeyDown(e);
    }
}

internal sealed class MeterBar : Control
{
    private int level;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Vertical { get; set; }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Level
    {
        get => level;
        set { int next = Math.Clamp(value, 0, 1000); if (level == next) return; level = next; Invalidate(); }
    }
    public MeterBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var bounds = ClientRectangle; bounds.Inflate(-1, -2);
        using var background = new SolidBrush(Color.FromArgb(17, 22, 25)); e.Graphics.FillRectangle(background, bounds);
        if (Vertical)
        {
            int height = bounds.Height * level / 1000;
            int greenEnd = bounds.Height * 700 / 1000, yellowEnd = bounds.Height * 900 / 1000;
            int green = Math.Min(height, greenEnd);
            if (green > 0) { using var brush = new SolidBrush(Color.FromArgb(56, 184, 105)); e.Graphics.FillRectangle(brush, bounds.Left, bounds.Bottom - green, bounds.Width, green); }
            int yellow = Math.Max(0, Math.Min(height, yellowEnd) - greenEnd);
            if (yellow > 0) { using var brush = new SolidBrush(Color.FromArgb(235, 190, 55)); e.Graphics.FillRectangle(brush, bounds.Left, bounds.Bottom - greenEnd - yellow, bounds.Width, yellow); }
            int red = Math.Max(0, height - yellowEnd);
            if (red > 0) { using var brush = new SolidBrush(Color.FromArgb(220, 67, 57)); e.Graphics.FillRectangle(brush, bounds.Left, bounds.Bottom - height, bounds.Width, red); }
            using var verticalEdge = new Pen(Color.FromArgb(110, 128, 135)); e.Graphics.DrawRectangle(verticalEdge, bounds);
            return;
        }
        int width = bounds.Width * level / 1000;
        if (width > 0)
        {
            int greenEnd = bounds.Width * 700 / 1000, yellowEnd = bounds.Width * 900 / 1000;
            int green = Math.Min(width, greenEnd);
            if (green > 0) { using var brush = new SolidBrush(Color.FromArgb(56, 184, 105)); e.Graphics.FillRectangle(brush, bounds.Left, bounds.Top, green, bounds.Height); }
            int yellow = Math.Max(0, Math.Min(width, yellowEnd) - greenEnd);
            if (yellow > 0) { using var brush = new SolidBrush(Color.FromArgb(235, 190, 55)); e.Graphics.FillRectangle(brush, bounds.Left + greenEnd, bounds.Top, yellow, bounds.Height); }
            int red = Math.Max(0, width - yellowEnd);
            if (red > 0) { using var brush = new SolidBrush(Color.FromArgb(220, 67, 57)); e.Graphics.FillRectangle(brush, bounds.Left + yellowEnd, bounds.Top, red, bounds.Height); }
        }
        using var edge = new Pen(Color.FromArgb(110, 128, 135)); e.Graphics.DrawRectangle(edge, bounds);
    }
}
