using System.Collections.Concurrent;
using System.IO;
using NAudio.Wave;
using TacticalDisplay.Core.Models;

namespace TacticalDisplay.App.Services;

/// <summary>Plays the built-in alert clips. A computer without a working sound device only goes without the sound.</summary>
public sealed class AlertSoundPlayer : IDisposable
{
    private static readonly ConcurrentDictionary<(AlertCall Alert, AlertSoundMode Mode), TimeSpan> Lengths = new();

    private readonly object _lock = new();
    private WaveOutEvent? _output;
    private int _request;

    /// <summary>The names of the sound devices, which Windows cuts to 31 characters.</summary>
    public static IReadOnlyList<string> GetDevices()
    {
        try
        {
            return Enumerable.Range(0, WaveInterop.waveOutGetNumDevs()).Select(GetDeviceName).Where(name => name.Length > 0).Distinct().ToArray();
        }
        catch (Exception ex)
        {
            DataSourceDebugLog.Warn("Sound", $"Sound devices cannot be listed | {ex.Message}");
            return [];
        }
    }

    public void Play(AlertCall alert, AlertSoundMode mode, double volume, string device)
    {
        if (mode == AlertSoundMode.Off || volume <= 0) return;
        var request = Interlocked.Increment(ref _request);
        // Opening a sound device can take a while, for example with a sleeping wireless headset, so the lock is never taken on the caller's thread.
        _ = Task.Run(() =>
        {
            try
            {
                var (sound, format) = CreateSound(alert, mode, volume);
                lock (_lock)
                {
                    if (request != Volatile.Read(ref _request)) return;
                    CloseOutput();
                    var output = _output = new WaveOutEvent { DeviceNumber = FindDevice(device) };
                    output.PlaybackStopped += (_, _) =>
                    {
                        // Other programs may want the device for themselves.
                        lock (_lock)
                            if (ReferenceEquals(_output, output)) CloseOutput();
                    };
                    output.Init(new RawSourceWaveStream(new MemoryStream(sound), format));
                    output.Play();
                }
            }
            catch (Exception ex)
            {
                DataSourceDebugLog.Warn("Sound", $"Alert cannot be played | alert={alert.Sound} device={device} {ex.Message}");
            }
        });
    }

    public void Stop()
    {
        var request = Interlocked.Increment(ref _request);
        _ = Task.Run(() =>
        {
            try
            {
                lock (_lock)
                    if (request == Volatile.Read(ref _request)) CloseOutput();
            }
            catch (Exception ex)
            {
                DataSourceDebugLog.Warn("Sound", $"Alert cannot be stopped | {ex.Message}");
            }
        });
    }

    public void Dispose() => Stop();

    public static TimeSpan GetLength(AlertCall alert, AlertSoundMode mode) => Lengths.GetOrAdd((alert, mode), static key =>
    {
        var (sound, format) = CreateSound(key.Alert, key.Mode, 1);
        return TimeSpan.FromSeconds((double)sound.Length / format.AverageBytesPerSecond);
    });

    internal static (byte[] Sound, WaveFormat Format) CreateSound(AlertCall alert, AlertSoundMode mode, double volume)
    {
        var (tone, voice) = alert.Sound switch
        {
            AlertSound.AdizAhead => ("tone-1", "adiz-ahead"),
            AlertSound.AdizTurnAway => ("tone-2", "adiz-turn-away"),
            AlertSound.BorderTurnAway => ("tone-2", "border-turn-away"),
            AlertSound.TurnAway => ("tone-3", "turn-away"),
            AlertSound.AreaAhead => ("tone-1", "area-ahead"),
            AlertSound.AreaLimit => ("tone-1", "area-limit"),
            AlertSound.Altitude => ("tone-1", "altitude"),
            AlertSound.AreaClosing15 => ("tone-1", "area-closing-15"),
            AlertSound.AreaClosing5 => ("tone-1", "area-closing-5"),
            AlertSound.RefuelingRequest => ("tone-1", "refuel-request"),
            AlertSound.Contact => ("tone-1", "contact"),
            AlertSound.Disconnect => ("tone-1", "disconnect"),
            AlertSound.RefuelingComplete => ("tone-1", "refuel-complete"),
            AlertSound.Breakaway => ("tone-3", "breakaway"),
            AlertSound.BingoSoon => ("tone-1", "bingo-soon"),
            AlertSound.Bingo => ("tone-2", "bingo"),
            AlertSound.FuelFlow => ("tone-1", "fuel-flow"),
            AlertSound.RefuelingStopped => ("tone-2", "refuel-stopped"),
            AlertSound.RefuelingContinues => ("tone-1", "refuel-continue"),
            _ => throw new ArgumentOutOfRangeException(nameof(alert))
        };
        using var sound = new MemoryStream();
        WaveFormat? format = null;
        string[] clips = mode != AlertSoundMode.ToneAndVoice ? [tone]
            : alert.Station is "Left" or "Right" or "Boom" or "Center" ? [tone, alert.Station.ToLowerInvariant(), voice]
            : [tone, voice];
        foreach (var clip in clips)
        {
            using var stream = typeof(AlertSoundPlayer).Assembly.GetManifestResourceStream($"TacticalDisplay.App.Sounds.{clip}.wav")
                ?? throw new InvalidOperationException($"The clip {clip} is missing");
            using var reader = new WaveFileReader(stream);
            format = reader.WaveFormat;
            reader.CopyTo(sound);
        }

        var bytes = sound.ToArray();
        // The ear hears loudness roughly as the square of the level.
        var gain = Math.Clamp(volume, 0, 1) * Math.Clamp(volume, 0, 1);
        for (var i = 0; i + 1 < bytes.Length; i += 2)
            BitConverter.TryWriteBytes(bytes.AsSpan(i), (short)(BitConverter.ToInt16(bytes, i) * gain));
        return (bytes, format!);
    }

    private static int FindDevice(string name)
    {
        const int windowsDefault = -1;
        if (string.IsNullOrEmpty(name)) return windowsDefault;
        for (var i = 0; i < WaveInterop.waveOutGetNumDevs(); i++)
            if (GetDeviceName(i) == name) return i;
        return windowsDefault;
    }

    private static string GetDeviceName(int number) =>
        WaveInterop.waveOutGetDevCaps(number, out var capabilities, System.Runtime.InteropServices.Marshal.SizeOf<WaveOutCapabilities>()) == NAudio.MmResult.NoError
            ? capabilities.ProductName
            : string.Empty;

    private void CloseOutput()
    {
        var output = _output;
        _output = null;
        output?.Dispose();
    }
}
