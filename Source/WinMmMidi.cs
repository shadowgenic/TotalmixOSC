using System.Runtime.InteropServices;

namespace TotalmixOSC;

internal readonly record struct MidiInput(int Status, int Data1, int Data2);

internal sealed class WinMmMidi : IDisposable
{
    private const int MIM_DATA = 0x3C3;
    private const int CALLBACK_FUNCTION = 0x00030000;
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MidiCaps
    {
        public ushort Mid, Pid; public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public ushort Technology, Voices, Notes, ChannelMask; public uint Support;
    }
    private delegate void MidiInProc(IntPtr handle, uint message, IntPtr instance, IntPtr param1, IntPtr param2);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint midiInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint midiOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint midiInGetDevCaps(UIntPtr id, out MidiCaps caps, uint size);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint midiOutGetDevCaps(UIntPtr id, out MidiCaps caps, uint size);
    [DllImport("winmm.dll")] private static extern uint midiInOpen(out IntPtr handle, uint id, MidiInProc callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint midiInStart(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint midiInStop(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint midiInReset(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint midiInClose(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint midiOutOpen(out IntPtr handle, uint id, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint midiOutShortMsg(IntPtr handle, uint message);
    [DllImport("winmm.dll")] private static extern uint midiOutClose(IntPtr handle);

    private readonly MidiInProc callback;
    private IntPtr input = IntPtr.Zero, output = IntPtr.Zero;
    public event Action<MidiInput> Received;
    public event Action<string> Error;
    public WinMmMidi() { callback = OnMidi; }
    public static string[] Inputs() => InputDevices().Select(x => x.Name).ToArray();
    public static string[] Outputs() => OutputDevices().Select(x => x.Name).ToArray();
    public static (int Index, string Name)[] InputDevices() => Devices(true);
    public static (int Index, string Name)[] OutputDevices() => Devices(false);
    private static (int Index, string Name)[] Devices(bool isInput)
    {
        uint count = isInput ? midiInGetNumDevs() : midiOutGetNumDevs(); var result = new List<(int Index, string Name)>();
        for (uint i = 0; i < count; i++)
        {
            var rc = isInput ? midiInGetDevCaps((UIntPtr)i, out var caps, (uint)Marshal.SizeOf<MidiCaps>()) : midiOutGetDevCaps((UIntPtr)i, out caps, (uint)Marshal.SizeOf<MidiCaps>());
            if (rc == 0) result.Add(((int)i, caps.Name));
        }
        return result.ToArray();
    }
    public void OpenInput(int index)
    {
        CloseInput(); var rc = midiInOpen(out input, (uint)index, callback, IntPtr.Zero, CALLBACK_FUNCTION);
        if (rc != 0) throw new InvalidOperationException($"midiInOpen failed ({rc})");
        rc = midiInStart(input); if (rc != 0) { CloseInput(); throw new InvalidOperationException($"midiInStart failed ({rc})"); }
    }
    public void OpenOutput(int index)
    {
        CloseOutput(); var rc = midiOutOpen(out output, (uint)index, IntPtr.Zero, IntPtr.Zero, 0);
        if (rc != 0) throw new InvalidOperationException($"midiOutOpen failed ({rc})");
    }
    private void OnMidi(IntPtr handle, uint message, IntPtr instance, IntPtr p1, IntPtr p2)
    {
        if (message == MIM_DATA)
        {
            int packed = p1.ToInt32(); Received?.Invoke(new MidiInput(packed & 0xff, (packed >> 8) & 0x7f, (packed >> 16) & 0x7f));
        }
    }
    public void Send(int status, int data1, int data2)
    {
        if (output == IntPtr.Zero) return;
        uint packed = (uint)((status & 255) | ((data1 & 127) << 8) | ((data2 & 127) << 16));
        uint rc = midiOutShortMsg(output, packed); if (rc != 0) Error?.Invoke($"midiOutShortMsg failed ({rc})");
    }
    private void CloseInput()
    {
        if (input == IntPtr.Zero) return;
        midiInStop(input); midiInReset(input); midiInClose(input); input = IntPtr.Zero;
    }
    private void CloseOutput() { if (output != IntPtr.Zero) { midiOutClose(output); output = IntPtr.Zero; } }
    public void Dispose() { CloseInput(); CloseOutput(); }
}
