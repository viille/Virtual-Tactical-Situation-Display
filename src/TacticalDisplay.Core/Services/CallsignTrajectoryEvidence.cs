using TacticalDisplay.Core.Math;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>
/// Collects where each simulator contact was compared with each pilot, over several VATSIM updates.
/// Aircraft in a formation are too close to tell apart one by one, but the shape of the whole formation is the same
/// in the simulator and on VATSIM. A delay moves all of them equally, so it does not disturb the comparison.
/// Not thread safe.
/// </summary>
public sealed class CallsignTrajectoryEvidence
{
    /// <summary>Farther than this from its pilot, a contact needs proof that the two fly the same way for a while.</summary>
    public const double FarMatchNm = 5;

    // Ten minutes: a formation is easy to tell apart when it joins up, and that must not be forgotten while it stays tight.
    private const int MaxSamples = 40;
    private const int MaxGroupSize = 8;
    // A large formation that needs more tries than this is too tight to tell apart anyway.
    private const int MaxSearchSteps = 5000;
    private const double SlowSpeedKt = 40;
    // How much less likely, as a natural logarithm, every other solution must be.
    private const double RequiredMargin = 7;
    private const double MaxPairCost = 10;
    // One odd position must not decide anything alone.
    private const double MaxSpreadCostPerSample = 4;
    // Less than the required margin: the drawn model can be a substitute, so the type alone never decides.
    private const double WrongTypeCost = 6;
    private const double UnmatchedCost = 20;
    private const int FarMatchSamples = 4;
    private const double FarMatchMaxDriftNm = 0.6;
    private const double ContradictionDriftNm = 3;
    private static readonly TimeSpan FarMatchDuration = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MaxSampleAge = TimeSpan.FromSeconds(75);

    private readonly Dictionary<(string Contact, string Callsign), Pair> _pairs = [];
    private readonly Dictionary<string, string[]> _possible = new(StringComparer.OrdinalIgnoreCase);

    // Trying every order of a large formation takes time, and nothing changes between two VATSIM updates.
    private static readonly TimeSpan MaxDecisionAge = TimeSpan.FromSeconds(15);
    private Dictionary<string, string?>? _decisions;
    private DateTimeOffset _decidedAt;

    /// <summary>
    /// The callsigns that remain for each aircraft that the last <see cref="Resolve"/> could not tell apart.
    /// Holds only aircraft that certainly are one of these.
    /// </summary>
    public IReadOnlyDictionary<string, string[]> Possible => _possible;

    public static string KeyOf(TrafficContactState contact) => $"{contact.Id}@{contact.Generation}";

    public void Clear()
    {
        _pairs.Clear();
        _possible.Clear();
        _decisions = null;
    }

    /// <summary>Drops what was learned about a contact and a callsign whose owner became known in another way.</summary>
    public void Forget(string contactKey, string? callsign)
    {
        foreach (var key in _pairs.Keys.Where(key => string.Equals(key.Contact, contactKey, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key.Callsign, callsign, StringComparison.OrdinalIgnoreCase)).ToArray())
            _pairs.Remove(key);
        _decisions = null;
    }

    /// <summary>Adds the pilot positions that are new since the previous call.</summary>
    /// <param name="confirmed">The callsign a contact already has. That pair is followed even when it stops matching.</param>
    public void Observe(
        IReadOnlyList<TrafficContactState> contacts,
        IReadOnlyDictionary<string, TrafficContactState[]> history,
        IReadOnlyList<VatsimPilotCandidate> pilots,
        Func<string, string?> confirmed)
    {
        var active = contacts.Select(KeyOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newest = contacts.Count == 0 ? DateTimeOffset.MinValue : contacts.Max(contact => contact.Timestamp);
        foreach (var pair in _pairs.Where(pair => !active.Contains(pair.Key.Contact) || newest - pair.Value.LastUpdated > TimeSpan.FromSeconds(120)).ToArray())
        {
            _pairs.Remove(pair.Key);
            _decisions = null;
        }

        foreach (var contact in contacts)
        {
            var key = KeyOf(contact);
            var ownCallsign = confirmed(key);
            foreach (var pilot in pilots)
            {
                if (pilot.LastUpdated is not { } updated) continue;
                var isOwn = string.Equals(ownCallsign, pilot.Callsign, StringComparison.OrdinalIgnoreCase);
                if (!isOwn && System.Math.Abs(contact.AltitudeFt - pilot.AltitudeFt) > 3000) continue;
                var pairKey = (key, pilot.Callsign);
                if (_pairs.TryGetValue(pairKey, out var pair) && pair.LastUpdated >= updated) continue;
                if (VatsimCallsignMatcher.FindSurroundedContact(contact, history, updated) is not { } past) continue;
                // A pair that matched once is followed also when the two move apart, because that shows who is who.
                if (!isOwn && pair is null && !VatsimCallsignMatcher.InspectMatch(past, pilot).IsMatch) continue;
                if (pair is null) _pairs[pairKey] = pair = new Pair(key, pilot.Callsign);
                pair.ContactType = AircraftTypeMatcher.Normalize(contact.AircraftType);
                pair.PilotType = AircraftTypeMatcher.Normalize(pilot.AircraftType);
                pair.Add(past, pilot, updated);
                _decisions = null;
            }
        }
    }

    /// <summary>True when a contact far from its pilot has kept the same distance and direction to it.</summary>
    public bool IsFarMatchProven(string contactKey, string callsign) =>
        _pairs.TryGetValue((contactKey, callsign), out var pair) && pair.Samples.Count >= FarMatchSamples &&
        pair.Samples[^1].Time - pair.Samples[0].Time >= FarMatchDuration && pair.MaxDriftNm <= FarMatchMaxDriftNm;

    /// <summary>True when a contact has clearly flown away from the pilot whose callsign it has.</summary>
    public bool IsContradicted(string contactKey, string callsign) =>
        _pairs.TryGetValue((contactKey, callsign), out var pair) && pair.Contradictions >= 2;

    /// <summary>
    /// Decides the contacts that are close to others or on the ground.
    /// A null callsign means that the aircraft cannot be told apart yet. Contacts that are not in the result are not decided here.
    /// </summary>
    public IReadOnlyDictionary<string, string?> Resolve(DateTimeOffset now)
    {
        if (_decisions is not null && (now - _decidedAt).Duration() < MaxDecisionAge) return _decisions;
        var decisions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        _possible.Clear();
        var candidates = _pairs.Values.Where(pair => now - pair.LastUpdated <= MaxSampleAge && pair.IsClose).ToList();
        while (candidates.Count > 0)
        {
            var group = TakeGroup(candidates);
            var contacts = group.Select(pair => pair.Contact).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var callsigns = group.Select(pair => pair.Callsign).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var slow = group.All(pair => pair.IsSlow);
            if (!slow && (contacts.Length < 2 || callsigns.Length < 2)) continue;
            foreach (var contact in contacts) decisions[contact] = null;
            foreach (var pair in group)
                pair.TypeCost = pair.ContactType is not null && pair.PilotType is not null && !AircraftTypeMatcher.IsSame(pair.ContactType, pair.PilotType) &&
                    group.Any(other => AircraftTypeMatcher.IsSame(pair.ContactType, other.PilotType)) ? WrongTypeCost : 0;
            var solved = slow ? SolveOnGround(group, contacts, callsigns) : SolveFormation(group, contacts, callsigns);
            foreach (var (contact, callsign) in solved) decisions[contact] = callsign;
        }
        (_decisions, _decidedAt) = (decisions, now);
        return decisions;
    }

    private static List<Pair> TakeGroup(List<Pair> candidates)
    {
        var group = new List<Pair> { candidates[^1] };
        candidates.RemoveAt(candidates.Count - 1);
        for (var i = 0; i < group.Count; i++)
        {
            var current = group[i];
            for (var j = candidates.Count - 1; j >= 0; j--)
            {
                if (candidates[j].Contact != current.Contact && candidates[j].Callsign != current.Callsign) continue;
                group.Add(candidates[j]);
                candidates.RemoveAt(j);
            }
        }
        return group;
    }

    /// <summary>Parked and taxiing aircraft are drawn where VATSIM has them, so their positions can be compared directly.</summary>
    private static IEnumerable<(string Contact, string Callsign)> SolveOnGround(List<Pair> group, string[] contacts, string[] callsigns) =>
        VatsimCallsignMatcher.FindBestAssignment(group.Select(pair => new VatsimCallsignMatcher.MatchCandidate(
                    Array.IndexOf(contacts, pair.Contact), Array.IndexOf(callsigns, pair.Callsign), pair.Cost(0, 0, 0) + pair.TypeCost)).ToArray(),
                RequiredMargin, UnmatchedCost)
            .Select(match => (contacts[match.ContactIndex], callsigns[match.PilotIndex]));

    /// <summary>Tries every way to pair the formation, each with the common shift that fits it best.</summary>
    private IEnumerable<(string Contact, string Callsign)> SolveFormation(List<Pair> group, string[] contacts, string[] callsigns)
    {
        if (System.Math.Max(contacts.Length, callsigns.Length) > MaxGroupSize) return [];
        var byContact = contacts.Length <= callsigns.Length;
        var rows = (byContact ? contacts : callsigns)
            .Select(name => group.Where(pair => (byContact ? pair.Contact : pair.Callsign) == name)
                .OrderBy(pair => pair.SpreadCost + pair.TypeCost).ToArray())
            .OrderBy(options => options.Length)
            .ToArray();
        var solutions = new List<(double Cost, Pair[] Pairs)>();
        var best = double.PositiveInfinity;
        var chosen = new Pair[rows.Length];
        var steps = 0;
        Search(0);
        if (solutions.Count == 0) return [];
        if (steps > MaxSearchSteps)
        {
            if (byContact)
                foreach (var contact in contacts)
                    _possible[contact] = group.Where(pair => pair.Contact == contact).Select(pair => pair.Callsign).ToArray();
            return [];
        }

        var winner = solutions.MinBy(solution => solution.Cost);
        if (ShapeCost(winner.Pairs) > MaxPairCost * rows.Length) return [];
        var likely = solutions.Where(solution => solution.Cost < winner.Cost + RequiredMargin).ToArray();
        // With more aircraft than pilots, someone here is not on VATSIM and cannot be named after the flight.
        if (byContact)
            foreach (var contact in contacts)
                _possible[contact] = likely.SelectMany(solution => solution.Pairs).Where(pair => pair.Contact == contact)
                    .Select(pair => pair.Callsign).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return winner.Pairs
            .Where(pair => likely.All(solution => solution.Pairs.Contains(pair)))
            .Select(pair => (pair.Contact, pair.Callsign))
            .ToArray();

        void Search(int row)
        {
            if (++steps > MaxSearchSteps) return;
            // Adding an aircraft never lowers the cost, so a bad start can be left at once.
            var cost = ShapeCost(chosen.AsSpan(0, row));
            for (var i = 0; i < row; i++) cost += chosen[i].SpreadCost + chosen[i].TypeCost;
            if (cost > best + RequiredMargin) return;
            if (row == rows.Length)
            {
                best = System.Math.Min(best, cost);
                solutions.Add((cost, chosen.ToArray()));
                return;
            }
            foreach (var pair in rows[row])
            {
                var used = false;
                for (var i = 0; i < row; i++) used |= chosen[i].Contact == pair.Contact || chosen[i].Callsign == pair.Callsign;
                if (used) continue;
                chosen[row] = pair;
                Search(row + 1);
            }
        }
    }

    private static double ShapeCost(ReadOnlySpan<Pair> pairs)
    {
        if (pairs.Length < 2) return 0;
        // Each axis on its own: the weighted mean is the shift that gives the lowest cost.
        double aw = 0, a = 0, cw = 0, c = 0, hw = 0, h = 0;
        foreach (var pair in pairs)
        {
            aw += 1 / pair.AlongVariance; a += pair.Along / pair.AlongVariance;
            cw += 1 / pair.CrossVariance; c += pair.Cross / pair.CrossVariance;
            hw += 1 / pair.HeightVariance; h += pair.Height / pair.HeightVariance;
        }
        double cost = 0;
        foreach (var pair in pairs) cost += pair.Cost(a / aw, c / cw, h / hw);
        return cost;
    }

    private readonly record struct Sample(DateTimeOffset Time, double East, double North, double Along, double Cross, double Height, double SpeedKt);

    private sealed class Pair(string contact, string callsign)
    {
        private const double RandomAlong = 0.06;
        private const double RandomCross = 0.03;
        private const double RandomHeight = 60;
        private const double SteadyDelaySeconds = 0.7;

        public string Contact { get; } = contact;
        public string Callsign { get; } = callsign;
        public List<Sample> Samples { get; } = [];
        public DateTimeOffset LastUpdated { get; private set; } = DateTimeOffset.MinValue;
        public int Contradictions { get; private set; }
        public string? ContactType { get; set; }
        public string? PilotType { get; set; }
        public double TypeCost { get; set; }

        /// <summary>
        /// How much the position of the contact beside this pilot has varied. It stays the same for the right pilot,
        /// but changes for the others whenever the formation joins up, changes places, or splits.
        /// </summary>
        public double SpreadCost { get; private set; }
        public double Along { get; private set; }
        public double Cross { get; private set; }
        public double Height { get; private set; }
        public bool IsSlow => Samples[^1].SpeedKt < SlowSpeedKt;
        public double MaxDriftNm
        {
            get
            {
                var (east, north) = (Samples.Average(sample => sample.East), Samples.Average(sample => sample.North));
                return Samples.Max(sample => Length(sample.East - east, sample.North - north));
            }
        }

        // Moving traffic is drawn a few seconds late. Next to the runway there is no such shift, and the stands are close to each other.
        public bool IsClose => Contradictions == 0 && System.Math.Abs(Height) <= 1000 &&
            Length(Along, Cross) <= (IsSlow ? 0.08 : 0.3 + Samples[^1].SpeedKt * 8 / 3600);

        // The first part shrinks with more updates. The second is a steady error of one aircraft, which more updates do not remove.
        // Along the flight path that error is mostly time: some aircraft are drawn later than others.
        public double AlongVariance => IsSlow
            ? Variance(0.008, 0.005) + Square(Samples[^1].SpeedKt * 1.5 / 3600)
            : Variance(RandomAlong, 0.03) + Square(Samples[^1].SpeedKt * SteadyDelaySeconds / 3600);
        public double CrossVariance => IsSlow ? Variance(0.008, 0.005) : Variance(RandomCross, 0.02);
        public double HeightVariance => IsSlow ? Variance(300, 300) : Variance(RandomHeight, 50);

        public double Cost(double along, double cross, double height) =>
            (Square(Along - along) / AlongVariance + Square(Cross - cross) / CrossVariance + Square(Height - height) / HeightVariance) / 2;

        public void Add(TrafficContactState past, VatsimPilotCandidate pilot, DateTimeOffset updated)
        {
            LastUpdated = updated;
            var longitude = past.LongitudeDeg - pilot.LongitudeDeg;
            longitude -= 360 * System.Math.Floor((longitude + 180) / 360);
            var east = longitude * 60 * System.Math.Cos(pilot.LatitudeDeg * System.Math.PI / 180);
            var north = (past.LatitudeDeg - pilot.LatitudeDeg) * 60;
            if (Samples.Count > 0 && Length(east - Samples.Average(sample => sample.East), north - Samples.Average(sample => sample.North)) > ContradictionDriftNm)
            {
                Contradictions++;
                return;
            }
            Contradictions = 0;
            var heading = pilot.HeadingDeg * System.Math.PI / 180;
            var (sin, cos) = (System.Math.Sin(heading), System.Math.Cos(heading));
            Samples.Add(new Sample(updated, east, north, east * sin + north * cos, east * cos - north * sin,
                past.AltitudeFt - pilot.AltitudeFt, System.Math.Max(past.SpeedKt ?? pilot.GroundspeedKt, pilot.GroundspeedKt)));
            if (Samples.Count > MaxSamples) Samples.RemoveAt(0);
            // An aircraft that has just started moving or stopped is not comparable with its earlier samples.
            if (Samples.Any(sample => sample.SpeedKt < SlowSpeedKt != IsSlow)) Samples.RemoveAll(sample => sample.SpeedKt < SlowSpeedKt != IsSlow);
            Along = Samples.Average(sample => sample.Along);
            Cross = Samples.Average(sample => sample.Cross);
            Height = Samples.Average(sample => sample.Height);
            SpreadCost = IsSlow ? 0 : Samples.Sum(sample => System.Math.Min(MaxSpreadCostPerSample, (
                Square((sample.Along - Along) / RandomAlong) + Square((sample.Cross - Cross) / RandomCross) + Square((sample.Height - Height) / RandomHeight)) / 2));
        }

        private double Variance(double random, double steady) => Square(random) / Samples.Count + Square(steady);
        private static double Square(double value) => value * value;
        private static double Length(double x, double y) => System.Math.Sqrt(x * x + y * y);
    }
}
