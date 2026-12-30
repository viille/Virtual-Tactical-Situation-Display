using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using KejoObjectTester;
using TacticalDisplay.Core.Math;
using static KejoObjectTester.SimConnect;

const uint positionDefinition = 1, disabledDefinition = 2, userRequest = 1, groundListRequest = 2, boatListRequest = 3, firstObjectRequest = 100, removeRequest = 50;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var logPath = Path.Combine(AppContext.BaseDirectory, "kejo-object-test.log");
var ground = new List<(string Title, string Livery)>();
var boats = new List<(string Title, string Livery)>();
var spawned = new Dictionary<uint, Spawned>();
var sent = new Dictionary<uint, string>();
var nextRequest = firstObjectRequest;
var distanceM = 60.0;
(double Latitude, double Longitude)? fixedPlace = null;
Position? user = null;
IReadOnlyList<(string Title, string Livery)> shown = [];
var quit = false;

Log("KEJO object test. It puts an ambulance or a boat into MSFS 2024 and removes it again.");
Log("Start a flight first and wait until you are in the aircraft.");
IntPtr handle;
for (var attempt = 0; ; attempt++)
{
    if (SimConnect_Open(out handle, "KEJO object test", IntPtr.Zero, 0, IntPtr.Zero, 0) == 0) break;
    if (attempt == 0) Log("Waiting for MSFS 2024. Press Ctrl+C to stop.");
    Thread.Sleep(3000);
}
Log("Connected.");

foreach (var (name, unit) in new[] { ("PLANE LATITUDE", "degrees"), ("PLANE LONGITUDE", "degrees"), ("PLANE ALTITUDE", "feet"), ("PLANE HEADING DEGREES TRUE", "degrees"), ("GROUND ALTITUDE", "feet"), ("PLANE PITCH DEGREES", "degrees"), ("PLANE BANK DEGREES", "degrees") })
    Send($"define {name}", SimConnect_AddToDataDefinition(handle, positionDefinition, name, unit, DataFloat64, 0, uint.MaxValue));
Send("define SIM DISABLED", SimConnect_AddToDataDefinition(handle, disabledDefinition, "SIM DISABLED", "Bool", DataInt32, 0, uint.MaxValue));
Send("read own position", SimConnect_RequestDataOnSimObject(handle, userRequest, positionDefinition, UserObject, PeriodSecond, 0, 0, 0, 0));
Send("list ground vehicles", SimConnect_EnumerateSimObjectsAndLiveries(handle, groundListRequest, TypeGround));
Send("list boats", SimConnect_EnumerateSimObjectsAndLiveries(handle, boatListRequest, TypeBoat));
Help();

// The keyboard is read on its own thread, so that the answers of the simulator are handled while the user types.
var input = new BlockingCollection<string>();
new Thread(() =>
{
    while (Console.ReadLine() is { } line) input.Add(line.Trim());
    input.CompleteAdding();
}) { IsBackground = true }.Start();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; input.TryAdd("x"); };

while (!quit && !input.IsCompleted)
{
    Receive();
    if (input.TryTake(out var line, 100) && line.Length > 0) Execute(line);
}

RemoveAll();
Thread.Sleep(500);
SimConnect_Close(handle);
Log($"Closed. The log is {logPath}");
return 0;

void Help() => Log("""

    a            find ambulances          b            list boats
    f WORD       find a vehicle or boat   1, 2, 3 ...  create that one from the list
    m METERS     distance in front of your aircraft, 60 at first
    p LAT LON    create at this place instead, such as p 60.1500 24.9500     p   back to in front of you
    s            show where the created objects are and how far they have moved
    d            stop the simulation of the created objects (SIM DISABLED), if they drive away
    r            remove all                x            remove all and close
    """);

void Execute(string line)
{
    Log($"> {line}", echo: false);
    var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    switch (words[0].ToLowerInvariant())
    {
        case "a": Show(ground, "ambulance"); break;
        case "b": Show(boats, ""); break;
        case "f" when words.Length > 1: Show([.. ground, .. boats], string.Join(' ', words[1..])); break;
        case "m" when words.Length == 2 && double.TryParse(words[1], out var meters) && meters is >= 10 and <= 20000:
            (distanceM, fixedPlace) = (meters, null);
            Log($"Objects are created {distanceM:0} m in front of you.");
            break;
        case "p" when words.Length == 1: fixedPlace = null; Log($"Objects are created {distanceM:0} m in front of you."); break;
        case "p" when words.Length == 3 && double.TryParse(words[1].TrimEnd(','), out var lat) && double.TryParse(words[2], out var lon) && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180:
            fixedPlace = (lat, lon);
            Log($"Objects are created at {lat:0.00000} {lon:0.00000}.");
            break;
        case "s": Status(); break;
        case "d": Disable(); break;
        case "r": RemoveAll(); break;
        case "x": quit = true; break;
        default:
            if (int.TryParse(words[0], out var number) && number >= 1 && number <= shown.Count) Create(shown[number - 1]);
            else Help();
            break;
    }
}

void Show(IReadOnlyList<(string Title, string Livery)> models, string word)
{
    shown = models.Where(model => $"{model.Title} {model.Livery}".Contains(word, StringComparison.OrdinalIgnoreCase)).Distinct().Take(60).ToArray();
    Log(shown.Count == 0 ? $"Nothing found. The simulator has listed {ground.Count} vehicles and {boats.Count} boats. Try f WORD." : "Type a number to create it:");
    for (var i = 0; i < shown.Count; i++) Log($"  {i + 1,2}  {shown[i].Title}{(shown[i].Livery.Length > 0 ? $"  [{shown[i].Livery}]" : "")}");
}

void Create((string Title, string Livery) model)
{
    if (user is not { } own) { Log("Your position is not known yet. Is the flight running?"); return; }
    var place = fixedPlace ?? GeoMath.DestinationPoint(own.Latitude, own.Longitude, own.HeadingDeg, distanceM / 1852);
    var position = new InitPosition { Latitude = place.Item1, Longitude = place.Item2, AltitudeFt = own.GroundAltitudeFt, Heading = (own.HeadingDeg + 90) % 360, OnGround = 1 };
    var request = nextRequest++;
    spawned[request] = new Spawned(model.Title);
    Log($"Creating {model.Title} at {place.Item1:0.00000} {place.Item2:0.00000}");
    Send($"create {model.Title}", SimConnect_AICreateSimulatedObject_EX1(handle, model.Title, model.Livery, position, request));
}

void Status()
{
    if (user is { } own) Log($"You: {own.Latitude:0.00000} {own.Longitude:0.00000}, ground {own.GroundAltitudeFt:0.0} ft");
    if (spawned.Count == 0) Log("No objects.");
    foreach (var item in spawned.Values)
        Log(item is { First: { } first, Last: { } last }
            ? $"{item.Title}: moved {Meters(first, last):0.0} m, altitude {last.AltitudeFt:0.0} ft (ground {last.GroundAltitudeFt:0.0}), pitch {last.PitchDeg:0.0}, bank {last.BankDeg:0.0}, {(user is { } me ? $"{Meters(me, last):0} m from you" : "")}"
            : $"{item.Title}: {(item.ObjectId is null ? "not created" : "created, no position yet")}");
}

void Disable()
{
    foreach (var item in spawned.Values)
        if (item.ObjectId is { } id) Send($"SIM DISABLED for {item.Title}", SimConnect_SetDataOnSimObject(handle, disabledDefinition, id, 0, 0, sizeof(int), 1));
    Log("Asked the simulator to stop them. Check with s.");
}

void RemoveAll()
{
    foreach (var item in spawned.Values)
        if (item.ObjectId is { } id) Send($"remove {item.Title}", SimConnect_AIRemoveObject(handle, id, removeRequest));
    if (spawned.Count > 0) Log("Asked the simulator to remove all. Check that they are gone.");
    spawned.Clear();
}

void Receive()
{
    while (!quit && SimConnect_GetNextDispatch(handle, out var data, out var size) == 0 && data != IntPtr.Zero && size >= 12)
    {
        var packet = new byte[size];
        Marshal.Copy(data, packet, 0, (int)size);
        uint Number(int index) => BitConverter.ToUInt32(packet, index * 4);
        switch (Number(2))
        {
            case RecvQuit:
                Log("MSFS was closed.");
                spawned.Clear();
                quit = true;
                break;
            case RecvException:
                Log($"ERROR {Number(3)}: {DescribeException(Number(3))} | {sent.GetValueOrDefault(Number(4), "unknown call")}");
                break;
            case RecvAssignedObjectId when spawned.TryGetValue(Number(3), out var item):
                item.ObjectId = Number(4);
                Log($"CREATED {item.Title}, object {item.ObjectId}. Look at it in the simulator, then type s.");
                Send($"read position of {item.Title}", SimConnect_RequestDataOnSimObject(handle, Number(3), positionDefinition, Number(4), PeriodSecond, 0, 0, 0, 0));
                break;
            case RecvAssignedObjectId when Number(3) >= firstObjectRequest:
                // Removed before the simulator had answered.
                Send("remove a late object", SimConnect_AIRemoveObject(handle, Number(4), removeRequest));
                break;
            case RecvSimobjectData when size >= 40 + Marshal.SizeOf<Position>():
                var position = MemoryMarshal.Read<Position>(packet.AsSpan(40));
                if (Number(3) == userRequest) user = position;
                else if (spawned.TryGetValue(Number(3), out var moved)) (moved.First, moved.Last) = (moved.First ?? position, position);
                break;
            default:
                // The number of this message differs between the documentation and the SDK, so the request tells it.
                if (size < 28 || Number(2) is not (38 or 39) || Number(3) is not (groundListRequest or boatListRequest)) break;
                var list = Number(3) == groundListRequest ? ground : boats;
                list.AddRange(ReadModels(packet));
                if (Number(5) + 1 >= Number(6)) Log($"The simulator listed {list.Count} {(list == ground ? "ground vehicles" : "boats")}.");
                break;
        }
    }
}

void Send(string what, int result)
{
    if (SimConnect_GetLastSentPacketID(handle, out var id) == 0) sent[id] = what;
    if (result != 0) Log($"ERROR 0x{result:X8} | {what}");
}

void Log(string text, bool echo = true)
{
    if (echo) Console.WriteLine(text);
    try { File.AppendAllText(logPath, $"{DateTime.UtcNow:HH:mm:ss} {text}{Environment.NewLine}"); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
}

static double Meters(Position from, Position to) => GeoMath.DistanceNm(from.Latitude, from.Longitude, to.Latitude, to.Longitude) * 1852;

internal sealed class Spawned(string title)
{
    public string Title { get; } = title;
    public uint? ObjectId { get; set; }
    public Position? First { get; set; }
    public Position? Last { get; set; }
}
