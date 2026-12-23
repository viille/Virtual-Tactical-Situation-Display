using System.Reflection.PortableExecutable;

namespace TacticalDisplay.Updater;

internal enum StartupResult { Started, StillRunning, Exited }

/// <summary>Replaces the app executable and keeps the previous one until the new one has proved that it starts.</summary>
internal sealed class UpdateInstallation
{
    private readonly string _targetPath;
    private readonly string _backupPath;
    private readonly string _stagedPath;
    private readonly string _rejectedPath;

    public UpdateInstallation(string targetPath)
    {
        _targetPath = targetPath;
        _backupPath = Sibling("previous");
        _stagedPath = Sibling("update");
        _rejectedPath = Sibling("failed");

        string Sibling(string tag) => Path.Combine(
            Path.GetDirectoryName(targetPath)!,
            $"{Path.GetFileNameWithoutExtension(targetPath)}.{tag}{Path.GetExtension(targetPath)}");
    }

    /// <summary>Puts the new executable in place. If this throws, the previous executable is back whenever the disk allowed it.</summary>
    public void Install(string sourcePath)
    {
        try
        {
            File.Copy(sourcePath, _stagedPath, overwrite: true);
            // Without a target, the backup is the only working copy: an earlier attempt could not put it back.
            if (File.Exists(_targetPath)) File.Move(_targetPath, _backupPath, overwrite: true);
            File.Move(_stagedPath, _targetPath);
        }
        catch
        {
            if (!File.Exists(_targetPath) && File.Exists(_backupPath)) TryMove(_backupPath, _targetPath);
            TryDelete(_stagedPath);
            throw;
        }
    }

    public void Commit() => TryDelete(_backupPath);

    /// <summary>
    /// False for a damaged or cut-off file. Windows answers such a file with an error window that blocks the updater until
    /// someone closes it, so it must be found before the file is started.
    /// </summary>
    public static bool IsCompleteProgram(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new PEReader(stream);
            var headers = reader.PEHeaders;
            return headers.PEHeader is not null && !headers.IsDll && headers.CoffHeader.Machine == Machine.Amd64 &&
                headers.SectionHeaders.All(section => (long)section.PointerToRawData + section.SizeOfRawData <= stream.Length);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Restores the previous executable; false when it could not be done and the new one is still in place.</summary>
    public bool RollBack()
    {
        if (!File.Exists(_backupPath)) return false;
        // Renaming works where deleting does not, for example while a virus scanner holds the file.
        if (File.Exists(_targetPath) && !TryMove(_targetPath, _rejectedPath)) return false;
        if (!TryMove(_backupPath, _targetPath))
        {
            TryMove(_rejectedPath, _targetPath);
            return false;
        }

        TryDelete(_rejectedPath);
        return true;
    }

    /// <summary>Waits until the app confirms its start. The app restarts itself once under its watchdog, so short gaps are normal.</summary>
    public static StartupResult WaitForStartup(
        Func<bool> confirmed, Func<bool> isRunning, Action<TimeSpan> wait, TimeSpan timeout, TimeSpan exitTolerance)
    {
        var step = TimeSpan.FromMilliseconds(250);
        var notRunningFor = TimeSpan.Zero;
        for (var elapsed = TimeSpan.Zero; elapsed < timeout; elapsed += step)
        {
            if (confirmed()) return StartupResult.Started;
            notRunningFor = isRunning() ? TimeSpan.Zero : notRunningFor + step;
            if (notRunningFor >= exitTolerance) return StartupResult.Exited;
            wait(step);
        }

        return confirmed() ? StartupResult.Started : notRunningFor == TimeSpan.Zero ? StartupResult.StillRunning : StartupResult.Exited;
    }

    /// <summary>For versions that cannot confirm: accepts the start once the app has kept running for the given time.</summary>
    public static Func<bool> StaysRunning(Func<bool> isRunning, TimeSpan duration, Func<TimeSpan> clock)
    {
        TimeSpan? since = null;
        return () =>
        {
            if (!isRunning())
            {
                since = null;
                return false;
            }

            since ??= clock();
            return clock() - since >= duration;
        };
    }

    private static bool TryMove(string from, string to)
    {
        try
        {
            File.Move(from, to, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
