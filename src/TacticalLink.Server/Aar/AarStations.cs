namespace TacticalLink.Server.Aar;

/// <summary>The places behind a tanker where a receiver can take fuel, and which of them can be used at the same time.</summary>
public static class AarStations
{
    public const string Left = "Left";
    public const string Right = "Right";
    public const string Center = "Center";
    public const string Boom = "Boom";

    /// <summary>All places of the tanker, from the left to the right.</summary>
    public static IReadOnlyList<string> Of(AarAircraftProfile tanker)
    {
        var stations = new List<string>();
        if (Has(tanker, "WingDrogue")) stations.Add(Left);
        if (Has(tanker, "Boom") || Has(tanker, "BoomDrogueAdapter")) stations.Add(Boom);
        if (Has(tanker, "CenterlineDrogue") || stations.Count == 0) stations.Add(Center);
        if (Has(tanker, "WingDrogue")) stations.Add(Right);
        return stations;
    }

    /// <summary>The places that fit the receiver, the best one first. An aircraft without known systems uses the middle alone.</summary>
    public static IReadOnlyList<string> For(AarAircraftProfile tanker, AarAircraftProfile receiver)
    {
        if (tanker.TankerSystems.Count == 0 || receiver.ReceiverSystems.Count == 0) return [Center];
        var stations = new List<string>();
        if (receiver.ReceiverSystems.Any(system => system.Method == "Probe"))
        {
            if (Has(tanker, "WingDrogue")) stations.AddRange([Left, Right]);
            if (Has(tanker, "CenterlineDrogue")) stations.Add(Center);
            if (Has(tanker, "BoomDrogueAdapter")) stations.Add(Boom);
        }
        if (receiver.ReceiverSystems.Any(system => system.Method == "BoomReceptacle") && Has(tanker, "Boom") && !stations.Contains(Boom)) stations.Add(Boom);
        return stations;
    }

    /// <summary>Only the two wing hoses are used at the same time; the boom and the center hose are used alone.</summary>
    public static bool CanUse(string station, IEnumerable<string> occupied) =>
        occupied.All(other => other != station && IsWing(other) && IsWing(station));

    public static bool IsWing(string station) => station is Left or Right;

    /// <summary>The tanker with only the systems of this place, so that the fuel rate of the boom does not apply to a hose.</summary>
    public static AarAircraftProfile WithOnly(AarAircraftProfile tanker, string station)
    {
        var systems = tanker.TankerSystems.Where(system => station switch
        {
            Left or Right => system.Method == "WingDrogue",
            Boom => system.Method is "Boom" or "BoomDrogueAdapter",
            _ => system.Method == "CenterlineDrogue"
        }).ToArray();
        return systems.Length == 0 ? tanker : tanker with { TankerSystems = systems };
    }

    private static bool Has(AarAircraftProfile tanker, string method) => tanker.TankerSystems.Any(system => system.Method == method);
}
