using System.Runtime.InteropServices;
using System.Text;

namespace KejoObjectTester;

/// <summary>The few SimConnect calls that the trial needs. The numbers are those of SimConnect.h of the MSFS 2024 SDK.</summary>
internal static class SimConnect
{
    public const uint RecvException = 1, RecvQuit = 3, RecvSimobjectData = 8, RecvAssignedObjectId = 12;
    public const uint TypeBoat = 4, TypeGround = 5;
    public const uint PeriodNever = 0, PeriodSecond = 4;
    public const uint DataInt32 = 1, DataFloat64 = 4;
    public const uint UserObject = 0;
    private const string Dll = "SimConnect.dll";

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct InitPosition
    {
        public double Latitude, Longitude, AltitudeFt, Pitch, Bank, Heading;
        public uint OnGround, Airspeed;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Position
    {
        public double Latitude, Longitude, AltitudeFt, HeadingDeg, GroundAltitudeFt, PitchDeg, BankDeg;
    }

    [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern int SimConnect_Open(out IntPtr handle, string name, IntPtr window, uint userEvent, IntPtr eventHandle, uint config);
    [DllImport(Dll)] public static extern int SimConnect_Close(IntPtr handle);
    [DllImport(Dll)] public static extern int SimConnect_GetNextDispatch(IntPtr handle, out IntPtr data, out uint size);
    [DllImport(Dll)] public static extern int SimConnect_GetLastSentPacketID(IntPtr handle, out uint id);
    [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern int SimConnect_AddToDataDefinition(IntPtr handle, uint definition, string name, string unit, uint type, float epsilon, uint datumId);
    [DllImport(Dll)] public static extern int SimConnect_RequestDataOnSimObject(IntPtr handle, uint request, uint definition, uint objectId, uint period, uint flags, uint origin, uint interval, uint limit);
    [DllImport(Dll)] public static extern int SimConnect_SetDataOnSimObject(IntPtr handle, uint definition, uint objectId, uint flags, uint count, uint unitSize, in int data);
    [DllImport(Dll)] public static extern int SimConnect_EnumerateSimObjectsAndLiveries(IntPtr handle, uint request, uint type);
    [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern int SimConnect_AICreateSimulatedObject_EX1(IntPtr handle, string title, string livery, InitPosition position, uint request);
    [DllImport(Dll)] public static extern int SimConnect_AIRemoveObject(IntPtr handle, uint objectId, uint request);

    /// <summary>Reads one packet of a model list: a header of seven numbers, then a title and a livery of 256 bytes each.</summary>
    public static IEnumerable<(string Title, string Livery)> ReadModels(byte[] packet)
    {
        const int header = 28, text = 256;
        var count = BitConverter.ToUInt32(packet, 16);
        for (var i = 0; i < count && header + (i + 1) * 2 * text <= packet.Length; i++)
            yield return (Text(header + i * 2 * text), Text(header + (i * 2 + 1) * text));

        string Text(int start)
        {
            var end = Array.IndexOf(packet, (byte)0, start, text);
            return Encoding.UTF8.GetString(packet, start, (end < 0 ? start + text : end) - start);
        }
    }

    public static string DescribeException(uint code) => code switch
    {
        3 => "unknown object ID",
        7 => "name not recognized",
        11 => "too many objects",
        22 => "the object could not be created",
        24 => "operation not valid for this type of object",
        33 => "outside the reality bubble (too far away)",
        34 => "object container error",
        35 => "object AI error",
        45 => "internal error",
        _ => "see SIMCONNECT_EXCEPTION in the SDK documentation"
    };
}
