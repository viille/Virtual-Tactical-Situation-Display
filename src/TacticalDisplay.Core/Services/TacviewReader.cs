using System.Globalization;
using System.IO.Compression;
using System.Text;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.Core.Services;

/// <summary>Reads a flight that <see cref="TacviewWriter"/> wrote.</summary>
public static class TacviewReader
{
    private const string OwnId = "1";
    private const double FeetPerMeter = 1 / 0.3048;
    private const long MaxCharacters = 1_000_000_000;

    /// <exception cref="InvalidDataException">The file is not a recording of VTSD. The message is for the user.</exception>
    public static FlightReplay ReadFile(string path)
    {
        // The recording of the present flight is still open for writing.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.ReadByte() != 'P' || file.ReadByte() != 'K')
        {
            file.Position = 0;
            using var text = new StreamReader(file, Encoding.UTF8);
            return Read(text);
        }

        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        var entry = archive.Entries.FirstOrDefault(entry => entry.Name.EndsWith(".acmi", StringComparison.OrdinalIgnoreCase)) ??
            throw new InvalidDataException("There is no recording in this file.");
        using var content = new StreamReader(entry.Open(), Encoding.UTF8);
        return Read(content);
    }

    /// <exception cref="InvalidDataException">The text is not a recording of VTSD. The message is for the user.</exception>
    public static FlightReplay Read(TextReader input)
    {
        var tracks = new Dictionary<string, ReplayTrack>(StringComparer.Ordinal);
        var finished = new List<ReplayTrack>();
        var events = new List<ReplayEvent>();
        DateTimeOffset? start = null;
        double? variation = null;
        var isOurs = false;
        double second = 0;
        long characters = 0;
        if (input.ReadLine()?.TrimStart('\uFEFF').StartsWith("FileType=text/acmi", StringComparison.Ordinal) != true)
            throw new InvalidDataException("This is not a Tacview file.");

        while (input.ReadLine() is { } line)
        {
            if ((characters += line.Length) > MaxCharacters) throw new InvalidDataException("The recording is too large.");
            if (line.Length == 0) continue;
            if (line[0] == '#')
            {
                if (Number(line.AsSpan(1)) is { } time) second = System.Math.Max(second, time);
                continue;
            }

            if (line[0] == '-')
            {
                if (!tracks.Remove(line[1..], out var gone)) continue;
                gone.EndSecond = second;
                finished.Add(gone);
                continue;
            }

            var comma = line.IndexOf(',', StringComparison.Ordinal);
            if (comma <= 0) continue;
            var (id, properties) = (line[..comma], line[(comma + 1)..].Split(','));
            if (id == "0")
            {
                var (name, value) = Split(properties[0]);
                switch (name)
                {
                    case "ReferenceTime":
                        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) start = time;
                        break;
                    case "DataRecorder":
                        isOurs = value.StartsWith("VTSD", StringComparison.Ordinal);
                        break;
                    case "Comments" when value.StartsWith(TacviewWriter.VariationText, StringComparison.Ordinal):
                        variation = Number(value.AsSpan(TacviewWriter.VariationText.Length));
                        break;
                    case "Event":
                        if (ReadEvent(value, second) is { } note) events.Add(note);
                        break;
                }

                continue;
            }

            if (!tracks.TryGetValue(id, out var track)) tracks[id] = track = new ReplayTrack($"REPLAY-{id}");
            ReadAircraft(track, properties, second);
        }

        if (!isOurs || start is null) throw new InvalidDataException("VTSD can replay only its own recordings.");
        var own = tracks.GetValueOrDefault(OwnId) ?? finished.FirstOrDefault(track => track.Id == $"REPLAY-{OwnId}");
        if (own is null || own.Samples.Count == 0) throw new InvalidDataException("The recording is empty.");
        return new FlightReplay(start.Value, second, own, finished.Concat(tracks.Values).Where(track => track != own && track.Samples.Count > 0).ToArray(), events, variation);
    }

    private static void ReadAircraft(ReplayTrack track, string[] properties, double second)
    {
        string? place = null;
        double? heading = null;
        foreach (var property in properties)
        {
            var (name, value) = Split(property);
            switch (name)
            {
                case "T": place = value; break;
                case "HDG": heading = Number(value); break;
                case "CallSign": track.Callsign = value; break;
                case "Name": track.AircraftType = value == "Unknown" ? null : value; break;
                case "Color": track.Color = value; break;
            }
        }

        if (place?.Split('|') is not { Length: >= 3 } parts || Number(parts[0]) is not { } longitude || Number(parts[1]) is not { } latitude || Number(parts[2]) is not { } altitude ||
            System.Math.Abs(latitude) > 90 || System.Math.Abs(longitude) > 180) return;
        double? pitch = null, bank = null;
        if (parts.Length >= 6) (bank, pitch, heading) = (Number(parts[3]), Number(parts[4]), Number(parts[5]));
        var sample = new ReplaySample(second, latitude, longitude, altitude * FeetPerMeter, heading, pitch, bank);
        if (track.Samples.Count > 0 && track.Samples[^1].Second >= second) track.Samples[^1] = sample;
        else track.Samples.Add(sample);
    }

    private static ReplayEvent? ReadEvent(string value, double second)
    {
        var parts = value.Split('|');
        var text = parts[^1].Trim();
        return parts[0] switch
        {
            "TakenOff" => new ReplayEvent(second, "TAKEOFF", true),
            "Landed" => new ReplayEvent(second, "LANDING", true),
            "Bookmark" when text.Length > 0 => new ReplayEvent(second, text, true),
            "Message" when text.Length > 0 => new ReplayEvent(second, text, false),
            _ => null
        };
    }

    private static (string Name, string Value) Split(string property)
    {
        var equals = property.IndexOf('=', StringComparison.Ordinal);
        return equals < 0 ? (property, string.Empty) : (property[..equals], property[(equals + 1)..]);
    }

    private static double? Number(ReadOnlySpan<char> text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;
}
