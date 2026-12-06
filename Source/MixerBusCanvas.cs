using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace TotalmixOSC;

// Retained WPF surface; WPF composes this vector scene through its Direct3D renderer.
// Only strips intersecting the horizontal ScrollViewer viewport are drawn.
internal sealed class MixerBusCanvas : FrameworkElement
{
    public const double DesignHeight = 300d;
    private const double BaseStripWidth = 112;
    private double uiScale = 1d;
    private double StripWidth => BaseStripWidth * uiScale;
    private static readonly Brush PanelBrush = FrozenBrush(48, 59, 65);
    private static readonly Brush HeaderBrush = FrozenBrush(62, 76, 83);
    private static readonly Brush TextBrush = FrozenBrush(238, 243, 245);
    private static readonly Brush AccentBrush = FrozenBrush(0, 164, 208);
    private static readonly Brush LearnedBrush = FrozenBrush(0, 220, 100);
    private static readonly Brush KnobBrush = FrozenBrush(195, 205, 208);
    private static readonly Pen BorderPen = FrozenPen(100, 119, 127);
    private static readonly Pen RailPen = FrozenPen(17, 22, 25, 5);
    private static readonly Pen TickPen = FrozenPen(104, 134, 146);
    private static readonly Typeface Typeface = new("Segoe UI");

    private readonly int channelCount;
    private readonly double maximumDb;
    private readonly double maximumNormalized;
    private readonly Func<int, string> getName;
    private readonly Func<int, double> getFaderDb;
    private readonly Func<int, double> getPan;
    private readonly Func<int, bool> getMute;
    private readonly Func<int, bool> getSolo;
    private readonly Func<int, string, bool> isLearned;
    private readonly Func<int, bool> isHidden;
    private readonly List<int> visibleChannels = new();
    private readonly Action<int, string> learn;
    private readonly Action<int, string> unlearn;
    private readonly Action<int, int> setFader;
    private readonly Action<int, int> setPan;
    private readonly Action<int, string> toggle;
    private readonly Action<int> details;
    private readonly DispatcherTimer redrawTimer;
    private readonly VisualCollection visuals;
    private readonly Dictionary<int, DrawingVisual> channelVisuals = new();
    private readonly HashSet<int> dirtyChannels = new();
    private readonly HashSet<int> renderedChannels = new();
    private readonly HashSet<int> staleChannels = new();
    private bool renderWholeLayout;
    private ScrollViewer scrollViewer;
    private int dragChannel = -1;
    private int pendingToggleChannel = -1;
    private string pendingToggleParam = "";
    private bool draggingPan;

    public MixerBusCanvas(int count, double height, double maximumDb, Func<int, string> getName,
        Func<int, double> getFaderDb, Func<int, double> getPan,
        Func<int, bool> getMute, Func<int, bool> getSolo, Func<int, string, bool> isLearned,
        Func<int, bool> isHidden, Action<int, string> learn, Action<int, string> unlearn,
        Action<int, int> setFader, Action<int, int> setPan, Action<int, string> toggle, Action<int> details,
        double initialUiScale = 1d)
    {
        channelCount = count; this.maximumDb = maximumDb; maximumNormalized = FaderCurve.NormalizedFromDb(maximumDb); this.getName = getName; this.getFaderDb = getFaderDb;
        this.getPan = getPan; this.getMute = getMute; this.getSolo = getSolo;
        this.isLearned = isLearned; this.isHidden = isHidden; this.learn = learn; this.unlearn = unlearn;
        this.setFader = setFader; this.setPan = setPan; this.toggle = toggle; this.details = details;
        uiScale = Math.Clamp(initialUiScale, .5d, 1.6d);
        Height = height; Focusable = true; SnapsToDevicePixels = true; UseLayoutRounding = true;
        redrawTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        redrawTimer.Tick += (_, _) => RenderDirtyChannels();
        visuals = new VisualCollection(this);
        Loaded += (_, _) => AttachScrollViewer();
        SizeChanged += (_, _) => QueueVisibleChannels();
        RefreshChannelLayout();
    }

    public bool learningActive { get; set; }

    public double UiScale
    {
        get => uiScale;
        set
        {
            double next = Math.Clamp(value, .5d, 1.6d);
            if (Math.Abs(uiScale - next) < .001d) return;
            uiScale = next;
            Width = Math.Max(1, visibleChannels.Count * StripWidth);
            QueueVisibleChannels();
        }
    }

    protected override int VisualChildrenCount => visuals.Count;
    protected override Visual GetVisualChild(int index) => visuals[index];

    // Queue a whole visible-strip refresh. OSC bursts are coalesced at 30 fps.
    public void Invalidate() => QueueVisibleChannels(force: true);

    public void InvalidateChannel(int channel)
    {
        if (!channelVisuals.ContainsKey(channel)) return;
        if (IsChannelInViewport(channel))
        {
            dirtyChannels.Add(channel);
            StartRedrawTimer();
        }
        else staleChannels.Add(channel);
    }

    public void RefreshChannelLayout()
    {
        visibleChannels.Clear();
        for (int ch = 0; ch < channelCount; ch++)
            if (!isHidden(ch)) visibleChannels.Add(ch);
        Width = Math.Max(1, visibleChannels.Count * StripWidth);
        visuals.Clear(); channelVisuals.Clear(); dirtyChannels.Clear(); renderedChannels.Clear(); staleChannels.Clear();
        for (int slot = 0; slot < visibleChannels.Count; slot++)
        {
            int channel = visibleChannels[slot];
            var visual = new DrawingVisual(); channelVisuals[channel] = visual; visuals.Add(visual);
        }
        renderWholeLayout = true;
        foreach (int channel in visibleChannels) dirtyChannels.Add(channel);
        RenderDirtyChannels();
    }

    private void AttachScrollViewer()
    {
        for (DependencyObject node = VisualTreeHelper.GetParent(this); node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollViewer viewer && !ReferenceEquals(scrollViewer, viewer))
            {
                if (scrollViewer != null) scrollViewer.ScrollChanged -= OnScrollChanged;
                scrollViewer = viewer;
                scrollViewer.ScrollChanged += OnScrollChanged;
                QueueVisibleChannels();
                break;
            }
        }
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e) => QueueVisibleChannels();

    private void QueueVisibleChannels(bool force = false)
    {
        double left = scrollViewer?.HorizontalOffset ?? 0;
        double right = scrollViewer == null ? Math.Min(12, visibleChannels.Count) * StripWidth : left + scrollViewer.ViewportWidth;
        int first = Math.Max(0, (int)(left / StripWidth));
        int last = Math.Min(visibleChannels.Count - 1, (int)Math.Ceiling(right / StripWidth));
        for (int slot = first; slot <= last; slot++)
        {
            int channel = visibleChannels[slot];
            if (force || !renderedChannels.Contains(channel) || staleChannels.Contains(channel)) dirtyChannels.Add(channel);
        }
        StartRedrawTimer();
    }

    private bool IsChannelInViewport(int channel)
    {
        int slot = visibleChannels.IndexOf(channel);
        if (slot < 0) return false;
        if (scrollViewer == null) return slot < 12;
        double left = scrollViewer.HorizontalOffset, right = left + scrollViewer.ViewportWidth;
        return slot * StripWidth + StripWidth > left && slot * StripWidth < right;
    }

    private void StartRedrawTimer()
    {
        if (dirtyChannels.Count > 0 && !redrawTimer.IsEnabled) redrawTimer.Start();
    }

    private void RenderDirtyChannels()
    {
        redrawTimer.Stop();
        if (dirtyChannels.Count == 0) return;
        var batch = renderWholeLayout ? dirtyChannels.ToArray() : dirtyChannels.Where(IsChannelInViewport).ToArray();
        foreach (int channel in batch) dirtyChannels.Remove(channel);
        if (batch.Length == 0) return;
        foreach (int channel in batch)
        {
            if (!channelVisuals.TryGetValue(channel, out var visual)) continue;
            int slot = visibleChannels.IndexOf(channel);
            using var dc = visual.RenderOpen();
            dc.PushTransform(new ScaleTransform(uiScale, uiScale));
            DrawChannel(dc, channel, slot);
            dc.Pop();
            renderedChannels.Add(channel);
            staleChannels.Remove(channel);
        }
        renderWholeLayout = false;
    }

    private void DrawChannel(DrawingContext dc, int ch, int slot)
    {
        double x = slot * BaseStripWidth + 3, y = 3, w = BaseStripWidth - 6, h = DesignHeight - 6;
        dc.DrawRectangle(PanelBrush, BorderPen, new Rect(x, y, w, h));
        dc.DrawRectangle(HeaderBrush, BorderPen, new Rect(x + 5, y + 5, w - 10, 30));
        DrawText(dc, getName(ch), new Rect(x + 7, y + 6, w - 14, 28), 14, true, true);

        var panRect = new Rect(x + (w - 44) / 2, y + 40, 44, 44);
        dc.DrawEllipse(null, BorderPen, new Point(panRect.X + 22, panRect.Y + 22), 22, 22);
        if (isLearned(ch, "balpan")) dc.DrawEllipse(null, FrozenPen(0, 220, 100, 3), new Point(panRect.X + 22, panRect.Y + 22), 22, 22);
        double pan = Math.Clamp(getPan(ch), -1d, 1d);
        double panPercent = Math.Round(Math.Abs(pan) * 100d);
        DrawText(dc, panPercent == 0 ? "C" : pan < 0 ? $"L{panPercent:0}" : $"R{panPercent:0}", new Rect(panRect.X, panRect.Y + 12, panRect.Width, 22), 13, true, true);

        double toggleWidth = (w - 18) / 2;
        DrawButton(dc, new Rect(x + 5, y + 96, toggleWidth, 30), "M", getMute(ch), isLearned(ch, "mute"));
        DrawButton(dc, new Rect(x + 13 + toggleWidth, y + 96, toggleWidth, 30), "S", getSolo(ch), isLearned(ch, "solo"));
        double top = y + 136, bottom = y + h - 46, faderX = x + 31;
        dc.DrawLine(RailPen, new Point(faderX, top), new Point(faderX, bottom));
        int[] ticks = [-60, -40, -20, -10, -6, 0, 6];
        foreach (int tickDb in ticks.Where(db => db <= maximumDb))
        {
            double ty = bottom - FaderCurve.NormalizedFromDb(tickDb) / maximumNormalized * (bottom - top);
            dc.DrawLine(TickPen, new Point(faderX + 8, ty), new Point(faderX + 17, ty));
        }
        double db = getFaderDb(ch);
        double normalized = FaderCurve.NormalizedFromDb(Math.Clamp(db, -64.8, maximumDb)) / maximumNormalized;
        double fy = bottom - normalized * (bottom - top);
        dc.DrawRectangle(KnobBrush, BorderPen, new Rect(faderX - 13, fy - 7, 27, 14));
        if (isLearned(ch, "faderlin")) dc.DrawRectangle(null, FrozenPen(0, 220, 100, 3), new Rect(faderX - 18, top - 3, 36, bottom - top + 6));
        dc.DrawRectangle(HeaderBrush, null, new Rect(x + 5, y + h - 40, 80, 22));
        DrawText(dc, $"{Math.Clamp(db, -64.8, maximumDb):0.0} dB", new Rect(x + 6, y + h - 40, 78, 22), 13, true, true);
        DrawButton(dc, new Rect(x + w - 48, top, 43, 30), "⚙", false, false);
        DrawButton(dc, new Rect(x + w - 48, top + 36, 43, 30), "EQ", false, false);
        DrawButton(dc, new Rect(x + w - 48, top + 72, 43, 30), "D", false, false);
    }

    private void DrawButton(DrawingContext dc, Rect rect, string label, bool active, bool learned)
    {
        dc.DrawRectangle(active ? AccentBrush : HeaderBrush, learned ? FrozenPen(0, 220, 100) : BorderPen, rect);
        DrawText(dc, label, rect, 13, true, true);
    }

    private void DrawText(DrawingContext dc, string value, Rect rect, double size, bool center, bool bold)
    {
        var text = new FormattedText(value, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
            bold ? new Typeface(Typeface.FontFamily, FontStyles.Normal, FontWeights.SemiBold, Typeface.Stretch) : Typeface,
            size, TextBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { TextAlignment = center ? TextAlignment.Center : TextAlignment.Left, Trimming = TextTrimming.CharacterEllipsis, MaxTextWidth = Math.Max(1, rect.Width) };
        double y = rect.Y + Math.Max(0, (rect.Height - text.Height) / 2);
        dc.DrawText(text, new Point(rect.X, y));
    }

    private static Brush FrozenBrush(byte r, byte g, byte b) { var brush = new SolidColorBrush(Color.FromRgb(r, g, b)); brush.Freeze(); return brush; }
    private static Pen FrozenPen(byte r, byte g, byte b, double width = 1)
    { var pen = new Pen(FrozenBrush(r, g, b), width); pen.Freeze(); return pen; }

    protected override void OnMouseDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        Focus();
        if (visibleChannels.Count == 0) { base.OnMouseDown(e); return; }
        var physicalPoint = e.GetPosition(this); var point = new Point(physicalPoint.X / uiScale, physicalPoint.Y / uiScale);
        int slot = Math.Clamp((int)(point.X / BaseStripWidth), 0, visibleChannels.Count - 1);
        int ch = visibleChannels[slot], lx = (int)(point.X % BaseStripWidth), ly = (int)point.Y;
        if (learningActive)
        {
            string part = ly >= 96 && ly < 126 ? (lx < 56 ? "mute" : "solo")
                : ly >= 40 && ly < 90 && lx >= 30 && lx < 82 ? "balpan"
                : ly >= 130 && ly < DesignHeight - 45 && lx >= 15 && lx < 50 ? "faderlin"
                : "details";
            if (e.ChangedButton == System.Windows.Input.MouseButton.Right) unlearn(ch, part);
            else if (e.ChangedButton == System.Windows.Input.MouseButton.Left) learn(ch, part);
            e.Handled = true; return;
        }
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        // Handle toggle presses before raising the routed MouseDown event. Letting the
        // parent ScrollViewer observe the press and the captured release caused a second
        // routed interaction on some hosts.
        if (ly >= 96 && ly < 126)
        {
            pendingToggleChannel = ch; pendingToggleParam = lx < 56 ? "mute" : "solo";
            CaptureMouse(); e.Handled = true; return;
        }
        base.OnMouseDown(e);
        if (ly >= 40 && ly < 90 && lx >= 30 && lx < 82) { draggingPan = true; dragChannel = ch; UpdatePan(point.X); CaptureMouse(); }
        else if (ly >= 130 && ly < DesignHeight - 45 && lx >= 15 && lx < 50) { draggingPan = false; dragChannel = ch; UpdateFader(point.Y); CaptureMouse(); }
        else if (ly >= 139 && ly < 245 && lx > BaseStripWidth - 54) details(ch);
        e.Handled = true;
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e); if (dragChannel < 0 || !IsMouseCaptured) return;
        var physicalPoint = e.GetPosition(this); var point = new Point(physicalPoint.X / uiScale, physicalPoint.Y / uiScale);
        if (draggingPan) UpdatePan(point.X); else UpdateFader(point.Y);
    }

    protected override void OnMouseUp(System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton == System.Windows.Input.MouseButton.Left && pendingToggleChannel >= 0)
        {
            var physicalPoint = e.GetPosition(this); var point = new Point(physicalPoint.X / uiScale, physicalPoint.Y / uiScale);
            int slot = point.X < 0 ? -1 : (int)(point.X / BaseStripWidth);
            int channel = slot >= 0 && slot < visibleChannels.Count ? visibleChannels[slot] : -1;
            int localX = point.X < 0 ? -1 : (int)(point.X % BaseStripWidth);
            string releasedParam = point.Y >= 96 && point.Y < 126 ? (localX < 56 ? "mute" : "solo") : "";
            if (channel == pendingToggleChannel && releasedParam == pendingToggleParam)
                toggle(pendingToggleChannel, pendingToggleParam);
            pendingToggleChannel = -1; pendingToggleParam = "";
            if (IsMouseCaptured) ReleaseMouseCapture();
            e.Handled = true; return;
        }
        base.OnMouseUp(e);
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        dragChannel = -1; draggingPan = false; ReleaseMouseCapture();
    }

    private void UpdateFader(double y)
    {
        double top = 3 + 136, bottom = DesignHeight - 3 - 46;
        double n = Math.Clamp((bottom - y) / Math.Max(1, bottom - top), 0d, 1d);
        setFader(dragChannel, (int)Math.Round(n * maximumNormalized * 1000));
    }

    private void UpdatePan(double x)
    {
        double localX = x % BaseStripWidth, center = 56;
        double pan = Math.Clamp((localX - center) / 24d, -1d, 1d);
        setPan(dragChannel, (int)Math.Round(pan * 100));
    }
}
