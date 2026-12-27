using TacticalDisplay.App.Data;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class MsfsAarTankPriorityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vtsd-tanks-" + Guid.NewGuid().ToString("N"));
    private const string Airbus = """
        [FUEL_SYSTEM]
        Version = Latest
        Tank.1 = Name:Center#Capacity:2179#UnusableCapacity:0#Position:-4.5,0,1#Priority:1#OutputOnlyLines:A,B ; centre
        Tank.2 = Name:LeftInner   #Capacity: 1816   #UnusableCapacity:16 #Priority: 2
        Tank.3 = Name:RightInner	#Capacity:1816	#Priority:2
        """;

    [Theory]
    [InlineData(@"SimObjects\Airplanes\Test\aircraft.CFG")]
    [InlineData(@"D:\Any\Community\package\SimObjects\Airplanes\Test\flight_model.air")]
    public void ReadsTheOrderOfTheLoadedAircraft(string file)
    {
        Write(@"Community/package/SimObjects/Airplanes/Test/flight_model.cfg", Airbus);
        Assert.Equal(new Dictionary<string, int> { ["tank-1"] = 1, ["tank-2"] = 2, ["tank-3"] = 2 }, Read(file, 2179, 1800, 1816));
    }

    [Fact]
    public void VariantReplacesTheCommonValues()
    {
        Write(@"Community2024/package/SimObjects/Airplanes/Test/common/config/flight_model.cfg", Airbus);
        Write(@"Community2024/package/SimObjects/Airplanes/Test/presets/x/LongRange/config/flight_model.cfg", "Tank.1 = Name:Center#Capacity:3000#Priority:5");
        const string file = @"SimObjects\Airplanes\Test\presets\x\LongRange\config\aircraft.cfg";
        Assert.Equal(5, Read(file, 3000, 1816, 1816)!["tank-1"]);
        Assert.Equal(1, Read(file, 2179, 1816, 1816)!["tank-1"]);
    }

    [Fact]
    public void OrderStaysUnknownWhenItIsNotCertain()
    {
        const string file = @"SimObjects\Airplanes\Test\aircraft.cfg";
        Assert.Null(Read(file, 2179, 1816, 1816));
        Write(@"Community/package/SimObjects/Airplanes/Test/flight_model.cfg", Airbus);
        Assert.Null(Read(file, 9999, 1816, 1816));
        Assert.Null(Read(file, 2179, 1816, 1816, 100));
        Assert.Null(Read(null, 2179, 1816, 1816));
        Assert.Null(Read(@"SimObjects\Airplanes\..\aircraft.cfg", 2179, 1816, 1816));
        Write(@"Community/other/SimObjects/Airplanes/Test/flight_model.cfg", Airbus.Replace("Priority:1", "Priority:9"));
        Assert.Null(Read(file, 2179, 1816, 1816));
    }

    [Fact]
    public void LegacyOrderIsReadByName()
    {
        var fuel = new AarBridgeFuelState { Tanks = [new() { TankId = "center" }, new() { TankId = "left-main" }, new() { TankId = "right-main" }] };
        var order = MsfsTankPriorityReader.Parse(["fuel_tank_priority = Center1, LeftMain-RightMain"], fuel);
        Assert.Equal(new Dictionary<string, int> { ["center"] = 1, ["left-main"] = 2, ["right-main"] = 2 }, order);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private IReadOnlyDictionary<string, int>? Read(string? file, params double[] gallons)
    {
        Directory.CreateDirectory(Path.Combine(_root, "Community2024"));
        return new MsfsTankPriorityReader(() => file, () => Path.Combine(_root, "Community2024")).Read(new AarBridgeFuelState
        {
            FuelWeightPerGallonLb = 6.7,
            Tanks = [.. gallons.Select((value, index) => new AarBridgeFuelTank { TankId = $"tank-{index + 1}", CapacityKg = value * 6.7 * 0.45359237 })]
        });
    }

    private void Write(string path, string text)
    {
        var file = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }
}
