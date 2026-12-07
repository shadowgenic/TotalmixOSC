using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TotalmixOSC;

internal sealed class ChannelEditorWindow : Window
{
    private static readonly Brush WindowBrush = new SolidColorBrush(Color.FromRgb(22, 28, 30));
    private static readonly Brush CardBrush = new SolidColorBrush(Color.FromRgb(31, 39, 42));
    private static readonly Brush FieldBrush = new SolidColorBrush(Color.FromRgb(12, 16, 17));
    private static readonly Brush ForegroundBrush = new SolidColorBrush(Color.FromRgb(222, 229, 229));
    private static readonly Brush SecondaryBrush = new SolidColorBrush(Color.FromRgb(133, 160, 166));
    private static readonly Brush AccentBrush = new SolidColorBrush(Color.FromRgb(220, 132, 65));

    private readonly Action<string, object> send;
    private readonly Dictionary<string, TextBox> valueFields = new(StringComparer.Ordinal);
    private readonly string bus;
    private readonly int channel;

    public ChannelEditorWindow(Window owner, string bus, int channel, string name, string pageName, string model, string view,
        IReadOnlyDictionary<string, object> values, Action<string, object> send)
    {
        this.bus = bus;
        this.channel = channel;
        this.send = send;
        Title = $"{name} — {ViewTitle(view)}";
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 870;
        Height = 650;
        MinWidth = 620;
        MinHeight = 440;
        Background = WindowBrush;
        Foreground = ForegroundBrush;
        FontFamily = new FontFamily("Segoe UI");

        var root = new DockPanel { LastChildFill = true, Margin = new Thickness(14) };
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 12), LastChildFill = false };
        DockPanel.SetDock(header, Dock.Top);
        var heading = new StackPanel();
        heading.Children.Add(new TextBlock { Text = name, FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = ForegroundBrush });
        heading.Children.Add(new TextBlock { Text = $"{pageName}  ·  {BusName(bus)} {channel + 1}", FontSize = 12, Foreground = SecondaryBrush, Margin = new Thickness(0, 2, 0, 0) });
        header.Children.Add(heading);
        var close = MakeButton("Close", 82);
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        root.Children.Add(header);

        var tabs = new TabControl { Background = WindowBrush, BorderThickness = new Thickness(0), Foreground = ForegroundBrush };
        foreach (var (tabName, groups) in BuildGroups(bus, channel, model, values))
        {
            var item = new TabItem { Header = tabName, Background = CardBrush, Foreground = ForegroundBrush, BorderBrush = new SolidColorBrush(Color.FromRgb(78, 97, 101)), Padding = new Thickness(14, 7, 14, 7) };
            item.Content = BuildPage(groups, values);
            tabs.Items.Add(item);
            if (tabName == ViewTitle(view)) tabs.SelectedItem = item;
        }
        root.Children.Add(tabs);
        Content = root;
    }

    public void RefreshValue(string address, object value)
    {
        if (!valueFields.TryGetValue(address, out var field) || field.IsKeyboardFocusWithin) return;
        field.Text = ToText(value);
    }

    private UIElement BuildPage((string Name, string[] Parameters)[] groups, IReadOnlyDictionary<string, object> values)
    {
        var wrap = new WrapPanel { Margin = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var group in groups)
        {
            var card = new GroupBox
            {
                Header = group.Name,
                Foreground = ForegroundBrush,
                Background = CardBrush,
                BorderBrush = new SolidColorBrush(Color.FromRgb(74, 91, 95)),
                Margin = new Thickness(5),
                Padding = new Thickness(9),
                MinWidth = 350,
                MaxWidth = 410
            };
            var rows = new StackPanel();
            foreach (string parameter in group.Parameters)
            {
                string address = $"/{bus}/{channel}/{parameter}";
                values.TryGetValue(address, out object value);
                rows.Children.Add(BuildParameter(parameter, address, value));
            }
            card.Content = rows;
            wrap.Children.Add(card);
        }
        return new ScrollViewer
        {
            Content = wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = WindowBrush,
            CanContentScroll = true
        };
    }

    private UIElement BuildParameter(string parameter, string address, object value)
    {
        if (IsToggle(parameter))
        {
            var check = new CheckBox
            {
                Content = Label(parameter),
                IsChecked = value != null && ToBool(value),
                Foreground = ForegroundBrush,
                Margin = new Thickness(2, 5, 2, 5),
                FontSize = 13,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            check.Checked += (_, _) => send(address, true);
            check.Unchecked += (_, _) => send(address, false);
            return check;
        }

        var row = new Grid { Margin = new Thickness(2, 3, 2, 3), MinHeight = 32 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(114) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        var label = new TextBlock
        {
            Text = Label(parameter),
            Foreground = ForegroundBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 8, 0),
            ToolTip = address
        };
        row.Children.Add(label);
        var field = new TextBox
        {
            Text = value == null ? "" : ToText(value),
            Background = FieldBrush,
            Foreground = ForegroundBrush,
            BorderBrush = new SolidColorBrush(Color.FromRgb(81, 101, 105)),
            Padding = new Thickness(6, 3, 6, 3),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 13,
            ToolTip = value == null ? "No value received yet" : address
        };
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        valueFields[address] = field;
        var set = MakeButton("Set", 56);
        set.Margin = new Thickness(6, 0, 0, 0);
        set.Click += (_, _) => SendField(address, field.Text);
        field.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { SendField(address, field.Text); e.Handled = true; } };
        Grid.SetColumn(set, 2);
        row.Children.Add(set);
        return row;
    }

    private void SendField(string address, string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return;
        object value = float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float number) && float.IsFinite(number)
            ? number : raw;
        send(address, value);
    }

    private static Button MakeButton(string text, double width)
    {
        var button = new Button
        {
            Content = text,
            Width = width,
            Height = 30,
            Padding = new Thickness(8, 3, 8, 3),
            Background = CardBrush,
            Foreground = ForegroundBrush,
            BorderBrush = new SolidColorBrush(Color.FromRgb(95, 119, 123)),
            BorderThickness = new Thickness(1),
            FontSize = 12,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        return button;
    }

    private static IEnumerable<(string Name, (string Name, string[] Parameters)[] Groups)> BuildGroups(string bus, int channel, string model, IReadOnlyDictionary<string, object> values)
    {
        string[] common = ["msproc", "phase", "width", "pfl", "delay", "color", "stereo"];
        string preampPrefix = $"/input/{channel}/";
        int preampCount = model.Contains("Fireface UFX", StringComparison.OrdinalIgnoreCase) ? 4
            : model.Contains("Fireface UCX", StringComparison.OrdinalIgnoreCase) || model.Contains("Babyface", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        bool hasPreamp = channel < preampCount || new[] { "gain", "48v", "instrument", "pad", "autoset" }.Any(parameter => values.ContainsKey(preampPrefix + parameter));
        (string Name, string[] Parameters)[] settingsGroups = bus switch
        {
            "input" => hasPreamp
                ? [("Preamp", ["gain", "48v", "instrument", "pad", "autoset"]), ("Channel", common)]
                : [("Channel", common)],
            "playback" => [("Playback", ["playchan", .. common])],
            "output" => [("Output routing", ["reflevel", "fxreturn", "crossfeed", "loopback", "talkbacksel"]), ("Channel", ["phase", "width", "delay", "color", "stereo"])],
            _ => [("Channel", common)]
        };
        yield return ("Settings", settingsGroups);
        var eqGroups = new List<(string Name, string[] Parameters)>
        {
            ("Low Cut", ["lowcut/enable", "lowcut/freq", "lowcut/slope"]),
            ("3 band EQ", ["eq/enable", "eq/band1type", "eq/band1gain", "eq/band1freq", "eq/band1q", "eq/band2gain", "eq/band2freq", "eq/band2q", "eq/band3type", "eq/band3gain", "eq/band3freq", "eq/band3q"])
        };
        if (bus == "output")
            eqGroups.Add(("Room EQ", ["roomeq/enable", .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"roomeq/band{i}gain", $"roomeq/band{i}freq", $"roomeq/band{i}q" }), "roomeq/band1type", "roomeq/band8type", "roomeq/band9type"]));
        yield return ("EQ", eqGroups.ToArray());
        yield return ("Dynamics", [
            ("Dynamics", ["dynamics/enable", "dynamics/gain", "dynamics/attack", "dynamics/release"]),
            ("Compressor", ["dynamics/compthres", "dynamics/compratio"]),
            ("Expander", ["dynamics/expthres", "dynamics/expratio"]),
            ("Auto Level", ["autolevel/enable", "autolevel/maxgain", "autolevel/headroom", "autolevel/risetime"])
        ]);
    }

    private static bool IsToggle(string parameter) => parameter is "48v" or "instrument" or "pad" or "autoset" or "msproc" or "phase" or "stereo" or "pfl" or "eq/enable" or "lowcut/enable" or "roomeq/enable" or "dynamics/enable" or "autolevel/enable";
    private static bool ToBool(object value)
    {
        try { return Convert.ToBoolean(value, CultureInfo.InvariantCulture); }
        catch { return Convert.ToDouble(value, CultureInfo.InvariantCulture) != 0; }
    }
    private static string ToText(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    private static string BusName(string bus) => bus switch { "input" => "Hardware Inputs", "playback" => "Software Playback", _ => "Hardware Outputs" };
    private static string ViewTitle(string view) => view switch { "EQ" => "EQ", "Dynamics" => "Dynamics", _ => "Settings" };
    private static string Label(string parameter)
    {
        if (parameter.StartsWith("eq/band", StringComparison.Ordinal) || parameter.StartsWith("roomeq/band", StringComparison.Ordinal))
        {
            var match = System.Text.RegularExpressions.Regex.Match(parameter, @"band(\d+)(gain|freq|q|type)$");
            if (match.Success)
            {
                string scope = parameter.StartsWith("roomeq/", StringComparison.Ordinal) ? "Room EQ " : "";
                string suffix = match.Groups[2].Value switch { "gain" => "Gain", "freq" => "Frequency", "q" => "Q", _ => "Type" };
                return $"{scope}Band {match.Groups[1].Value} {suffix}";
            }
        }
        return parameter switch
        {
            "lowcut/enable" => "Enable low cut", "lowcut/freq" => "Frequency", "lowcut/slope" => "Slope",
            "dynamics/enable" => "Enable dynamics", "dynamics/gain" => "Makeup gain", "dynamics/attack" => "Attack",
            "dynamics/release" => "Release", "dynamics/compthres" => "Threshold", "dynamics/compratio" => "Ratio",
            "dynamics/expthres" => "Threshold", "dynamics/expratio" => "Ratio",
            "autolevel/enable" => "Enable auto level", "autolevel/maxgain" => "Maximum gain", "autolevel/headroom" => "Headroom", "autolevel/risetime" => "Rise time",
            "eq/enable" => "Enable EQ", "roomeq/enable" => "Enable Room EQ", "48v" => "48 V phantom power",
            "pfl" => "PFL", "msproc" => "MS processing", "playchan" => "Playback channel", "reflevel" => "Reference level",
            "fxreturn" => "FX return", "talkbacksel" => "Talkback select", "autoset" => "AutoSet", "gain" => "Preamp gain",
            "instrument" => "Instrument", "pad" => "Pad", "phase" => "Phase invert", "stereo" => "Stereo link",
            "width" => "Stereo width", "delay" => "Delay", "color" => "Color", "crossfeed" => "Crossfeed", "loopback" => "Loopback",
            _ => LabelWords(parameter)
        };
    }

    private static string LabelWords(string parameter)
    {
        string label = parameter.Replace("lowcut", "Low Cut", StringComparison.Ordinal)
            .Replace("roomeq", "Room EQ", StringComparison.Ordinal)
            .Replace("dynamics", "Dynamics", StringComparison.Ordinal)
            .Replace("autolevel", "Auto Level", StringComparison.Ordinal)
            .Replace("eq", "EQ", StringComparison.Ordinal);
        label = System.Text.RegularExpressions.Regex.Replace(label, @"band(\d+)", "Band $1", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(label.Replace('/', ' ').Replace('_', ' '));
    }
}
