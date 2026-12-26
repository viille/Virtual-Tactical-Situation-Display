using System.IO;
using System.IO.Compression;
using System.Text;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;

namespace TacticalDisplay.App.Services;

/// <summary>Writes one flight to a file for Tacview. It is plain text during the flight, so that a crash does not lose it, and compressed at the end.</summary>
public sealed class FlightRecorder(string directory, string version)
{
    private const string TextExtension = ".txt.acmi";
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(10);
    private StreamWriter? _file;
    private TacviewWriter? _writer;
    private string _path = string.Empty;
    private DateTimeOffset _flushedAt;

    public bool IsRecording => _file is not null;
    /// <summary>The name that the file has at the end.</summary>
    public string FileName => Path.GetFileName(_path).Replace(TextExtension, ".zip.acmi", StringComparison.Ordinal);

    /// <exception cref="IOException">The file cannot be created.</exception>
    public void Start(DateTimeOffset now)
    {
        Directory.CreateDirectory(directory);
        var name = $"VTSD {now.ToLocalTime():yyyy-MM-dd HH.mm.ss}";
        _path = Path.Combine(directory, name + TextExtension);
        for (var number = 2; File.Exists(_path) || File.Exists(CompressedPath(_path)); number++) _path = Path.Combine(directory, $"{name} ({number}){TextExtension}");
        // Tacview may read the file during the flight.
        _file = new StreamWriter(new FileStream(_path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        _writer = new TacviewWriter(_file, version, now);
        _flushedAt = now;
    }

    public void Write(OwnshipState own, string callsign, string? aircraftType, double? fuelKg,
        IReadOnlyList<TrafficContactState> contacts, Func<string, TargetCategory> category, DateTimeOffset now)
    {
        _writer?.Write(own, callsign, aircraftType, fuelKg, contacts, category, now);
        if (now - _flushedAt < FlushInterval) return;
        _flushedAt = now;
        _file?.Flush();
    }

    public void WriteEvent(string kind, string text, DateTimeOffset now) => _writer?.WriteEvent(kind, text, now);

    /// <param name="keep">False when the aircraft never took off.</param>
    public Task StopAsync(bool keep)
    {
        if (_file is not { } file) return Task.CompletedTask;
        var path = _path;
        (_file, _writer) = (null, null);
        return Task.Run(() =>
        {
            file.Dispose();
            if (keep) Compress(path);
            else File.Delete(path);
        });
    }

    private static string CompressedPath(string path) => path[..^TextExtension.Length] + ".zip.acmi";

    private static void Compress(string path)
    {
        var target = CompressedPath(path);
        var temporary = target + ".tmp";
        try
        {
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create)) archive.CreateEntryFromFile(path, Path.GetFileName(path));
            File.Move(temporary, target);
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tacview opens the text file as well, so it stays.
            DataSourceDebugLog.Warn("Recording", $"Compressing failed | {ex.Message}");
            try { File.Delete(temporary); } catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
        }
    }
}
