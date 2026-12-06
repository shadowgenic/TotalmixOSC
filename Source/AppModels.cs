namespace TotalmixOSC;

internal sealed class DeviceProfile
{
    public string Name { get; set; } = "New device";
    public bool NameCustomized { get; set; }
    public string Model { get; set; } = "";
    public string Host { get; set; } = "127.0.0.1";
    public int SendPort { get; set; } = 7001;
    public int ReceivePort { get; set; } = 9001;
    public int Inputs { get; set; } = 1;
    public int Playback { get; set; } = 1;
    public int Outputs { get; set; } = 1;
    public int SubmixOutput { get; set; }
    public Dictionary<string, MidiMap> Mappings { get; set; } = new();
}

internal sealed class MidiMap
{
    public string Kind { get; set; } = "cc";
    public int Channel { get; set; }
    public int Number { get; set; }
}

internal sealed class AppSettings
{
    public List<DeviceProfile> Devices { get; set; } = [new DeviceProfile()];
    public string MidiIn { get; set; } = "";
    public string MidiOut { get; set; } = "";
    public List<string> MidiInputs { get; set; } = [];
    public List<string> MidiOutputs { get; set; } = [];
    public bool Startup { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool StartMinimized { get; set; } = true;
    public bool MeterDisplay { get; set; } = true;
    public bool FaderMaxZeroDb { get; set; } = true;
}

internal static class FaderCurve
{
    public static double? DbFromNormalized(double value)
    {
        double position = Math.Clamp(value, 0d, 1d) * 1023d;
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
}
