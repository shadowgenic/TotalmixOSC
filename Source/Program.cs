using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Text;

namespace TotalmixOSC;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        StartupDiagnostics.Write($"Program.Main entered; executable={Environment.ProcessPath}; args={string.Join(' ', args)}");
        if (args.Contains("--osc-self-test", StringComparer.OrdinalIgnoreCase))
        {
            try { Console.WriteLine(OscLoopbackSelfTest.Run()); }
            catch (Exception ex) { Console.Error.WriteLine("FAIL: " + ex); Environment.ExitCode = 1; }
            return;
        }
        if (args.Contains("--query-totalmix", StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var report = TotalMixQuery.Run();
                Console.WriteLine(report);
                if (report.StartsWith("NO RESPONSE", StringComparison.Ordinal)) Environment.ExitCode = 2;
                else if (report.StartsWith("FAIL", StringComparison.Ordinal)) Environment.ExitCode = 1;
            }
            catch (Exception ex) { Console.Error.WriteLine("TotalMix query failed: " + ex.Message); Environment.ExitCode = 1; }
            return;
        }
        if (args.Contains("--inspect-fader-state", StringComparer.OrdinalIgnoreCase))
        {
            try { Console.WriteLine(TotalMixQuery.InspectFaderState()); }
            catch (Exception ex) { Console.Error.WriteLine("Fader state inspection failed: " + ex.Message); Environment.ExitCode = 1; }
            return;
        }
        if (args.Length == 3 && args[0].Equals("--probe-channel-fader-paths", StringComparison.OrdinalIgnoreCase) &&
            args[1] is "input" or "playback" && int.TryParse(args[2], out int faderProbeChannel))
        {
            try { Console.WriteLine(TotalMixQuery.ProbeChannelFaderPaths(args[1], faderProbeChannel)); }
            catch (Exception ex) { Console.Error.WriteLine("Channel fader path probe failed: " + ex); Environment.ExitCode = 1; }
            return;
        }
        if (args.Length == 4 && args[0].Equals("--probe-sendchan", StringComparison.OrdinalIgnoreCase) &&
            args[1] is "input" or "playback" or "output" && int.TryParse(args[2], out int probeChannel))
        {
            try
            {
                object probeValue = args[3].ToLowerInvariant() switch
                {
                    "none" => null,
                    "zero" => 0f,
                    "one" => 1f,
                    _ => throw new ArgumentException("Value must be none, zero, or one.")
                };
                Console.WriteLine(TotalMixQuery.ProbeSendChannel(args[1], probeChannel, probeValue));
            }
            catch (Exception ex) { Console.Error.WriteLine("sendchan probe failed: " + ex.Message); Environment.ExitCode = 1; }
            return;
        }
        if (args.Length == 3 && args[0].Equals("--probe-set", StringComparison.OrdinalIgnoreCase) &&
            args[1].StartsWith('/') && float.TryParse(args[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float probeSetValue))
        {
            try { Console.WriteLine(TotalMixQuery.ProbeSet(args[1], probeSetValue)); }
            catch (Exception ex) { Console.Error.WriteLine("OSC set probe failed: " + ex.Message); Environment.ExitCode = 1; }
            return;
        }
        if (args.Contains("--verify-totalmix-controls", StringComparer.OrdinalIgnoreCase))
        {
            try { var report = TotalMixQuery.VerifyControls(); Console.WriteLine(report); if (report.StartsWith("FAIL", StringComparison.Ordinal)) Environment.ExitCode = 1; }
            catch (Exception ex) { Console.Error.WriteLine("TotalMix control verification failed: " + ex); Environment.ExitCode = 1; }
            return;
        }
        if (args.Length == 3 && args[0].Equals("--set-output-volume", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(args[1], out int outputChannel) && float.TryParse(args[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float outputDb))
        {
            using var sender = new OscSender();
            sender.Send("127.0.0.1", 7001, $"/output/{outputChannel}/volume", outputDb);
            Console.WriteLine($"Sent /output/{outputChannel}/volume = {outputDb:0.00} dB");
            return;
        }
        if (args.Length == 3 && args[0].Equals("--send-osc", StringComparison.OrdinalIgnoreCase) &&
            args[1].StartsWith('/') && float.TryParse(args[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float oscValue))
        {
            using var sender = new OscSender();
            sender.Send("127.0.0.1", 7001, args[1], oscValue);
            Console.WriteLine($"Sent {args[1]} = {oscValue:0.###}");
            return;
        }
        const string activationEventName = @"Local\TotalmixOSC.Activate";
        using var activationSignal = new EventWaitHandle(false, EventResetMode.AutoReset, activationEventName);
        using var instanceMutex = new Mutex(true, @"Local\TotalmixOSC.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            try { activationSignal.Set(); } catch (ObjectDisposedException) { }
            MainWindow.ActivateExistingInstance();
            return;
        }
        var application = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnMainWindowClose };
        application.DispatcherUnhandledException += (_, e) => StartupDiagnostics.Write($"DispatcherUnhandledException: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => StartupDiagnostics.Write($"UnhandledException: {e.ExceptionObject}");
        var window = new MainWindow(args.Contains("--minimized", StringComparer.OrdinalIgnoreCase));
        RegisteredWaitHandle activationWait = ThreadPool.RegisterWaitForSingleObject(activationSignal,
            (state, _) => ((MainWindow)state).RestoreFromSecondInstance(), window, Timeout.Infinite, false);
        try { StartupDiagnostics.Write("Application.Run begin"); application.Run(window); StartupDiagnostics.Write("Application.Run returned"); }
        finally { activationWait.Unregister(null); }
    }
}

internal static class TotalMixQuery
{
    public static string ProbeChannelFaderPaths(string bus, int channel)
    {
        if (channel < 0 || channel >= ReadExpectedCounts()[bus]) throw new ArgumentOutOfRangeException(nameof(channel));
        using var sender = new OscSender();
        var baseline = CaptureFaderState(bus, channel);
        var reports = new List<string>();
        var beforeValues = FaderValues(baseline);
        string routePrefix = $"/mix/{(bus == "input" ? "in" : "pb")}/{channel}/";
        string routeBaseline = string.Join(", ", beforeValues.Where(x => x.Key.StartsWith(routePrefix, StringComparison.Ordinal) && x.Key.EndsWith("/fader", StringComparison.Ordinal)).OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value:0.###}"));
        var candidates = new List<(string Address, float Value)>
        {
            ($"/{bus}/{channel}/faderlin", (float)FaderCurve.NormalizedFromDb(-15)),
            ($"/{bus}/{channel}/volume", .5f),
            ($"/{bus}/{channel}/volume", -15f),
            ($"/{bus}/{channel}/fader", -15f)
        };
        if (bus == "input" && channel == 0)
            candidates.AddRange(new[] { -65f, 3f, 0f, -30f }.Select(value => ("/input/0/volume", value)));

        foreach (var candidate in candidates)
        {
            sender.Send("127.0.0.1", 7001, candidate.Address, candidate.Value);
            Thread.Sleep(250);
            var after = CaptureFaderState(bus, channel);
            try
            {
                var changed = ChangedFaderValues(baseline, after);
                reports.Add($"{candidate.Address}={candidate.Value:0.###}: changed=[{(changed.Length == 0 ? "none" : string.Join(", ", changed.Select(x => $"{x.Address} {x.Before:0.###}->{x.After:0.###}")))}]");
            }
            finally
            {
                RestoreFaderValues(sender, baseline, after);
            }
            Thread.Sleep(250);
            var restored = CaptureFaderState(bus, channel);
            var notRestored = ChangedFaderValues(baseline, restored);
            reports.Add($"restore after {candidate.Address}={candidate.Value:0.###}: {(notRestored.Length == 0 ? "PASS" : "MISMATCH [" + string.Join(", ", notRestored.Select(x => x.Address)) + "]")}");
        }
        return $"Fader address probe for {bus}/{channel}; baseline fader values={beforeValues.Count}; channel route baseline=[{routeBaseline}]; direct faderlin=-15 dB, volume=0.5 and -15 dB, fader=-15 dB" + (bus == "input" && channel == 0 ? "; forum /input/0/volume sequence=-65, 3, 0, -30 dB" : "") + "; FX-send/record state is excluded." + Environment.NewLine + string.Join(Environment.NewLine, reports);
    }

    private static OscMessage[] CaptureFaderState(string bus, int channel)
    {
        var messages = new System.Collections.Concurrent.ConcurrentBag<OscMessage>();
        using var receiver = new OscReceiver(9001);
        receiver.Message += (message, _) =>
        {
            if (IsChannelParameter(message.Address, "fxsend") || IsChannelParameter(message.Address, "record")) return;
            if (IsChannelParameter(message.Address, "volume") || IsChannelParameter(message.Address, "faderlin") || IsMixRouteParameter(message.Address, "fader") || IsMixRouteParameter(message.Address, "faderlin")) messages.Add(message);
        };
        using var sender = new OscSender();
        sender.Send("127.0.0.1", 7001, "/sendall", 1f);
        sender.Send("127.0.0.1", 7001, "/sendmix", 1f);
        sender.Send("127.0.0.1", 7001, $"/sendchan/{bus}/{channel}", 1f);
        Thread.Sleep(2200);
        return messages.ToArray();
    }

    private static Dictionary<string, double> FaderValues(IEnumerable<OscMessage> messages) => messages
        .Where(x => x.Value != null && (IsChannelParameter(x.Address, "volume") || IsChannelParameter(x.Address, "faderlin") || IsMixRouteParameter(x.Address, "fader") || IsMixRouteParameter(x.Address, "faderlin")))
        .GroupBy(x => x.Address, StringComparer.Ordinal).Select(x => x.Last())
        .ToDictionary(x => x.Address, x => Convert.ToDouble(x.Value, System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal);

    private static (string Address, double Before, double After)[] ChangedFaderValues(OscMessage[] before, OscMessage[] after)
    {
        var a = FaderValues(before); var b = FaderValues(after);
        return a.Where(x => b.TryGetValue(x.Key, out double value) && Math.Abs(value - x.Value) > .02)
            .Select(x => (x.Key, x.Value, b[x.Key])).ToArray();
    }

    private static void RestoreFaderValues(OscSender sender, OscMessage[] baseline, OscMessage[] after)
    {
        var a = FaderValues(baseline); var b = FaderValues(after);
        foreach (var item in a)
            if (b.TryGetValue(item.Key, out double current) && Math.Abs(current - item.Value) > .02)
                sender.Send("127.0.0.1", 7001, item.Key, (float)item.Value);
    }

    public static string ProbeSet(string address, float value)
    {
        var messages = new System.Collections.Concurrent.ConcurrentBag<OscMessage>();
        using var receiver = new OscReceiver(9001);
        receiver.Message += (message, _) => messages.Add(message);
        using var sender = new OscSender();
        sender.Send("127.0.0.1", 7001, address, value);
        Thread.Sleep(500);
        var state = messages.Where(x => !x.Address.StartsWith("/level/", StringComparison.Ordinal))
            .OrderBy(x => x.Address, StringComparer.Ordinal).ToArray();
        int meters = messages.Count(x => x.Address.StartsWith("/level/", StringComparison.Ordinal));
        return $"Sent {address} = {value}; received state={state.Length}, meter={meters}:" + Environment.NewLine +
            string.Join(Environment.NewLine, state.Select(x => $"{x.Address} = {x.Value}"));
    }

    public static string ProbeSendChannel(string bus, int channel, object value)
    {
        var messages = new System.Collections.Concurrent.ConcurrentBag<OscMessage>();
        using var receiver = new OscReceiver(9001);
        receiver.Message += (message, _) => messages.Add(message);
        using var sender = new OscSender();
        string request = $"/sendchan/{bus}/{channel}";
        sender.Send("127.0.0.1", 7001, request, value);
        Thread.Sleep(250);
        var state = messages.Where(x => !x.Address.StartsWith("/level/", StringComparison.Ordinal))
            .OrderBy(x => x.Address, StringComparer.Ordinal).ToArray();
        int meters = messages.Count(x => x.Address.StartsWith("/level/", StringComparison.Ordinal));
        return $"Sent {request} {(value == null ? "(no argument)" : value)}; received state={state.Length}, meter={meters}:" + Environment.NewLine +
            string.Join(Environment.NewLine, state.Select(x => $"{x.Address} = {x.Value}"));
    }

    public static string InspectFaderState()
    {
        var messages = CaptureState();
        var direct = messages.Where(x => IsChannelParameter(x.Address, "volume") || IsChannelParameter(x.Address, "faderlin") || IsChannelParameter(x.Address, "balpan"))
            .GroupBy(x => x.Address, StringComparer.Ordinal).Select(x => x.Last()).OrderBy(x => x.Address, StringComparer.Ordinal)
            .Select(x => $"{x.Address} = {x.Value}");
        var routes = messages.Where(x => IsMixRouteParameter(x.Address, "fader") || IsMixRouteParameter(x.Address, "balpan"))
            .GroupBy(x => x.Address, StringComparer.Ordinal).Select(x => x.Last()).OrderBy(x => x.Address, StringComparer.Ordinal)
            .Select(x => $"{x.Address} = {x.Value}");
        var status = messages.Where(x => x.Address.StartsWith("/status/", StringComparison.Ordinal))
            .Select(x => $"{x.Address} = {x.Value}").Distinct();
        return "DIRECT CHANNEL VALUES:" + Environment.NewLine + string.Join(Environment.NewLine, direct) +
            Environment.NewLine + "MIX ROUTE VALUES:" + Environment.NewLine + string.Join(Environment.NewLine, routes) +
            Environment.NewLine + "STATUS:" + Environment.NewLine + string.Join(Environment.NewLine, status);
    }

    public static string VerifyControls()
    {
        var expected = ReadExpectedCounts();
        var initial = ReadControls();
        var required = expected.SelectMany(bus => Enumerable.Range(0, bus.Value)
            .SelectMany(n => new[] { $"/{bus.Key}/{n}/volume", $"/{bus.Key}/{n}/balpan" })).ToArray();
        var missing = required.Where(x => !initial.ContainsKey(x)).ToArray();
        using var sender = new OscSender();
        foreach (var item in initial)
        {
            if (item.Key.EndsWith("/volume", StringComparison.Ordinal) && item.Key.StartsWith("/output/", StringComparison.Ordinal))
            {
                double normalized = FaderCurve.NormalizedFromDb(item.Value);
                sender.Send("127.0.0.1", 7001, item.Key[..^"volume".Length] + "faderlin", (float)normalized);
            }
            else sender.Send("127.0.0.1", 7001, item.Key, (float)item.Value);
        }
        Thread.Sleep(300);
        var after = ReadControls();
        var mismatches = initial.Where(x => !after.TryGetValue(x.Key, out double actual) || Math.Abs(actual - x.Value) > (x.Key.EndsWith("/volume", StringComparison.Ordinal) ? .15 : .015))
            .Select(x => $"{x.Key}: {x.Value:0.###} -> {(after.TryGetValue(x.Key, out double actual) ? actual.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "no readback")}").ToArray();
        return $"{(missing.Length == 0 && mismatches.Length == 0 ? "PASS" : "FAIL")}: direct faderlin/pan writes checked against readback={initial.Count - mismatches.Length}/{initial.Count}; all-channel readback missing={missing.Length}/{required.Length} for input/playback/output={string.Join("/", expected.Select(x => x.Value))}; examples=[{string.Join(", ", missing.Take(12))}]; mismatches=[{string.Join("; ", mismatches)}].";
    }

    public static string Run()
    {
        var messages = CaptureState();
        if (messages.Length == 0) return "NO RESPONSE: no OSC packet arrived at 127.0.0.1:9001 after /sendall and /sendchan state-transmission triggers to 127.0.0.1:7001.";
        var controls = messages.Where(x => IsChannelParameter(x.Address, "volume") || IsChannelParameter(x.Address, "faderlin") || IsChannelParameter(x.Address, "balpan"))
            .GroupBy(x => x.Address, StringComparer.Ordinal).Select(x => x.Last()).ToArray();
        string counts = string.Join(", ", ReadExpectedCounts().Select(x => $"{x.Key}={x.Value}"));
        string direct = string.Join(", ", controls.Take(18).Select(x => $"{x.Address}={x.Value}"));
        var status = messages.FirstOrDefault(x => x.Address == "/status/device");
        int volumes = controls.Count(x => x.Address.EndsWith("/volume", StringComparison.Ordinal));
        int faderlin = controls.Count(x => x.Address.EndsWith("/faderlin", StringComparison.Ordinal));
        int pans = controls.Count(x => x.Address.EndsWith("/balpan", StringComparison.Ordinal));
        int routeFaders = messages.Count(x => IsMixRouteParameter(x.Address, "fader"));
        int routePans = messages.Count(x => IsMixRouteParameter(x.Address, "balpan"));
        var expected = ReadExpectedCounts();
        var required = expected.SelectMany(bus => Enumerable.Range(0, bus.Value)
            .SelectMany(n => new[] { $"/{bus.Key}/{n}/volume", $"/{bus.Key}/{n}/balpan" })).ToArray();
        var received = controls.Select(x => x.Address).ToHashSet(StringComparer.Ordinal);
        var missing = required.Where(x => !received.Contains(x)).ToArray();
        return $"{(missing.Length == 0 ? "PASS" : "FAIL")}: received {messages.Length} OSC messages; device={status.Value ?? "(no device status)"}; configured channels {counts}; direct channel controls Volume={volumes}, faderlin={faderlin}, balpan={pans}; per-output route readbacks fader={routeFaders}, pan={routePans}; missing direct values={missing.Length}/{required.Length} [{string.Join(", ", missing.Take(18))}]; samples=[{direct}]";
    }

    private static Dictionary<string, double> ReadControls() => CaptureState()
        .Where(x => IsChannelParameter(x.Address, "volume") || IsChannelParameter(x.Address, "balpan"))
        .GroupBy(x => x.Address, StringComparer.Ordinal).Select(x => x.Last())
        .ToDictionary(x => x.Address, x => Convert.ToDouble(x.Value, System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal);

    private static OscMessage[] CaptureState()
    {
        var messages = new System.Collections.Concurrent.ConcurrentBag<OscMessage>();
        using var receiver = new OscReceiver(9001);
        receiver.Message += (message, _) => messages.Add(message);
        using var sender = new OscSender();
        sender.Send("127.0.0.1", 7001, "/sendall", 1f);
        sender.Send("127.0.0.1", 7001, "/sendmix", 1f);
        sender.Send("127.0.0.1", 7001, "/sendstate", 1f);
        foreach (var (bus, count) in ReadExpectedCounts())
            for (int channel = 0; channel < count; channel++) { sender.Send("127.0.0.1", 7001, $"/sendchan/{bus}/{channel}", 1f); Thread.Sleep(20); }
        Thread.Sleep(2200);
        return messages.ToArray();
    }

    private static bool IsChannelParameter(string address, string parameter)
    {
        string[] p = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return p.Length == 3 && p[0] is "input" or "playback" or "output" && p[2] == parameter && int.TryParse(p[1], out _);
    }

    private static bool IsMixRouteParameter(string address, string parameter)
    {
        string[] p = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return p.Length == 5 && p[0] == "mix" && p[1] is "in" or "pb" && p[4] == parameter &&
            int.TryParse(p[2], out _) && int.TryParse(p[3], out _);
    }

    private static Dictionary<string, int> ReadExpectedCounts()
    {
        var counts = new Dictionary<string, int> { ["input"] = 30, ["playback"] = 30, ["output"] = 30 };
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TotalmixOSC", "settings.json");
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var device = doc.RootElement.GetProperty("Devices")[0];
            counts["input"] = device.GetProperty("Inputs").GetInt32();
            counts["playback"] = device.GetProperty("Playback").GetInt32();
            counts["output"] = device.GetProperty("Outputs").GetInt32();
        }
        catch { }
        return counts;
    }
}
internal static class OscLoopbackSelfTest
{
    public static string Run() => RunAsync().GetAwaiter().GetResult();
    private static async Task<string> RunAsync()
    {
        int receivePort;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) receivePort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        using var receiver = new OscReceiver(receivePort);
        using var simulator = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = new TaskCompletionSource<OscMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Message += (message, _) => result.TrySetResult(message);
        var peer = (IPEndPoint)simulator.Client.LocalEndPoint!;
        var task = Task.Run(async () =>
        {
            var incoming = await simulator.ReceiveAsync(cancel.Token);
            var request = OscCodec.Decode(incoming.Buffer).Single();
            var reply = OscCodec.Encode(request.Address, request.Value);
            await simulator.SendAsync(reply, new IPEndPoint(IPAddress.Loopback, receivePort), cancel.Token);
        });
        using var sender = new OscSender(); sender.Send("127.0.0.1", peer.Port, "/input/0/volume", .5f);
        var decoded = await result.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await task;
        if (decoded.Address != "/input/0/volume" || Math.Abs(Convert.ToSingle(decoded.Value) - .5f) > 0.001f)
            throw new InvalidOperationException("OSC loopback did not preserve the message/value.");
        foreach (double db in new[] { -60d, -20d, -6d, 0d, 3d, 6d })
        {
            double? roundTrip = FaderCurve.DbFromNormalized(FaderCurve.NormalizedFromDb(db));
            if (roundTrip is null || Math.Abs(roundTrip.Value - db) > 0.02)
                throw new InvalidOperationException($"Fader curve round trip failed at {db:0.0} dB.");
        }
        return $"PASS: OSC UDP loopback {decoded.Address} = {decoded.Value}";
    }
}
