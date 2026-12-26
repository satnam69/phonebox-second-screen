using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PhoneBox.Agent;

/// <summary>What builtin:second-screen needs from a virtual display driver.</summary>
internal interface IVirtualDisplayDriver : IDisposable
{
    /// <summary>Plugs in a virtual monitor and returns its index.</summary>
    int Add();
    void Remove(int index);
    /// <summary>The driver unplugs its monitors unless it hears this more often than every 100 ms.</summary>
    bool Ping();
}

/// <summary>
/// builtin:second-screen: a virtual monitor that the phone shows through the Camera widget's screen view.
/// The monitor lives only while the agent pings the driver, so it never outlasts the agent.
/// </summary>
internal sealed class SecondScreen(Func<IVirtualDisplayDriver?> open, Action extendDesktop)
{
    private const int PingMs = 20;
    /// <summary>After a gap this long (sleep, hibernation) the driver has already dropped the monitor.</summary>
    private const int LostMs = 2000;

    private readonly object _gate = new();
    private Session? _session;

    private sealed class Session(IVirtualDisplayDriver driver, int index)
    {
        public readonly IVirtualDisplayDriver Driver = driver;
        public readonly int Index = index;
        public readonly ManualResetEventSlim Stop = new();
        public Thread? Pinger;
    }

    public static SecondScreen Create() => new(ParsecDisplayDriver.Open, ParsecDisplayDriver.ExtendDesktop);

    public bool On { get { lock (_gate) return _session is not null; } }

    public void Toggle()
    {
        Session? running;
        lock (_gate)
        {
            running = _session;
            _session = null;
        }
        // outside the lock: ending waits for the ping thread, which takes the lock itself when the driver is lost
        if (running is not null) { End(running); return; }
        lock (_gate)
        {
            if (_session is not null) return; // another tap has just added one
            var driver = open() ?? throw new InvalidOperationException(
                "second screen needs Windows and the Parsec Virtual Display Driver");
            int index;
            try { index = driver.Add(); }
            catch { driver.Dispose(); throw; }
            var session = new Session(driver, index);
            session.Pinger = new Thread(() => KeepAlive(session)) { IsBackground = true, Name = "second-screen", Priority = ThreadPriority.Highest };
            _session = session;
            session.Pinger.Start();
        }
        // outside the lock: Windows takes a moment to arrange a new monitor
        extendDesktop();
    }

    private void KeepAlive(Session session)
    {
        var last = Environment.TickCount64;
        while (!session.Stop.Wait(PingMs))
        {
            var now = Environment.TickCount64;
            if (now - last > LostMs || !session.Driver.Ping()) break;
            last = now;
        }
        // a session that a tap has already taken is ended by that tap
        lock (_gate)
        {
            if (!ReferenceEquals(_session, session)) return;
            _session = null;
        }
        End(session);
    }

    private static void End(Session session)
    {
        session.Stop.Set();
        if (session.Pinger != Thread.CurrentThread) session.Pinger?.Join();
        try { session.Driver.Remove(session.Index); }
        catch (InvalidOperationException) { } // already gone
        session.Driver.Dispose();
    }
}

/// <summary>
/// The Parsec Virtual Display Driver (installed by Parsec, or on its own from parsec-vdd).
/// Control codes from parsec-vdd by Nguyen Duy, see THIRD-PARTY-NOTICES.txt.
/// </summary>
internal sealed class ParsecDisplayDriver : IVirtualDisplayDriver
{
    private const uint IoctlAdd = 0x0022e004, IoctlRemove = 0x0022a008, IoctlUpdate = 0x0022a00c;

    private readonly SafeFileHandle _device;
    // the ping thread and a remove must not overlap on one synchronous handle
    private readonly object _io = new();

    private ParsecDisplayDriver(SafeFileHandle device) => _device = device;

    public static IVirtualDisplayDriver? Open()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var adapter = new Guid("00b41627-04c4-429e-a26e-0265cf50c8fa");
        if (CM_Get_Device_Interface_List_Size(out var length, ref adapter, null, 0) != 0 || length <= 1) return null;
        var list = new char[length];
        if (CM_Get_Device_Interface_List(ref adapter, null, list, length, 0) != 0) return null;
        var path = new string(list).Split('\0')[0];
        if (path.Length == 0) return null;
        var device = CreateFile(path, 0xC0000000 /* read | write */, 3 /* share both */, 0, 3 /* open existing */, 0, 0);
        if (!device.IsInvalid) return new ParsecDisplayDriver(device);
        device.Dispose();
        return null;
    }

    public int Add() => Control(IoctlAdd, 0, out var index) ? index : throw new InvalidOperationException("the virtual display driver did not add a monitor");

    // the driver reads the index as 16-bit big endian
    public void Remove(int index)
    {
        if (!Control(IoctlRemove, (ushort)(((index & 0xFF) << 8) | ((index >> 8) & 0xFF)), out _))
            throw new InvalidOperationException("the virtual display driver did not remove the monitor");
    }

    public bool Ping() => Control(IoctlUpdate, 0, out _);

    private bool Control(uint code, ushort argument, out int result)
    {
        var input = new byte[32];
        BitConverter.TryWriteBytes(input, argument);
        lock (_io) return DeviceIoControl(_device, code, input, input.Length, out result, sizeof(int), out _, 0);
    }

    public void Dispose() => _device.Dispose();

    /// <summary>Windows may remember a new monitor as a copy of the main one; a second screen has to extend it.</summary>
    public static void ExtendDesktop()
    {
        if (!OperatingSystem.IsWindows()) return;
        Thread.Sleep(1500);
        _ = SetDisplayConfig(0, 0, 0, 0, 0x80 /* apply */ | 0x04 /* extend */);
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_List_SizeW")]
    private static extern int CM_Get_Device_Interface_List_Size(out int length, ref Guid interfaceClass, string? deviceId, int flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_ListW")]
    private static extern int CM_Get_Device_Interface_List(ref Guid interfaceClass, string? deviceId, char[] buffer, int length, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string path, uint access, int share, nint security, int creation, int flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, out int output, int outputSize, out int returned, nint overlapped);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint paths, nint pathArray, uint modes, nint modeArray, uint flags);
}
