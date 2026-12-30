using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Kugutsu.Hosting;

/// <summary>Another log writer held the directory lease for the whole wait.</summary>
internal sealed class LogLeaseTimeoutException() : IOException("The log directory lease timed out.");

/// <summary>Coordinates file rotation and retention across log writers in the same directory.</summary>
internal sealed class LogRetention
{
    private static readonly Regex ManagedName = new(
        @"^kugutsu(?:-proxy|-console-probe)?-\d{8}T\d{9}-[a-f0-9]{32}\.jsonl$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    /// <summary>Longest wait for the directory-wide lease. Heavy CPU load can delay other writers for several seconds.</summary>
    internal static readonly TimeSpan LeaseTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Longest interval between full directory scans while the known total stays one file below the limit.</summary>
    internal static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(10);
    private readonly TimeSpan _retention;
    private readonly long _totalBytes;
    private long _knownTotal;
    private long _writtenSinceScan;
    private long _lastScan;

    /// <summary>Creates an immutable policy from validated logging settings.</summary>
    public LogRetention(string directory, KugutsuOptions settings)
    {
        if (settings.LogRetentionDays is < 1 or > 365 || settings.LogFileSizeMiB is < 1 or > 100
            || settings.LogTotalSizeMiB is < 10 or > 1024 || settings.LogTotalSizeMiB < settings.LogFileSizeMiB)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "Invalid log retention settings.");
        }
        DirectoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        FileBytes = (long)settings.LogFileSizeMiB * 1024 * 1024;
        _totalBytes = (long)settings.LogTotalSizeMiB * 1024 * 1024;
        _retention = TimeSpan.FromDays(settings.LogRetentionDays);
    }

    /// <summary>Gets the normalized managed directory.</summary>
    public string DirectoryPath { get; }

    /// <summary>Gets the per-file UTF-8 byte limit.</summary>
    public long FileBytes { get; }

    /// <summary>Acquires the directory-wide file lease, waiting at most <see cref="LeaseTimeout"/>.</summary>
    public IDisposable Acquire()
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (TryAcquire() is { } lease) { return lease; }
            if (Stopwatch.GetElapsedTime(started) >= LeaseTimeout) { throw new LogLeaseTimeoutException(); }
            Thread.Sleep(25);
        }
    }

    /// <summary>Acquires the directory-wide file lease without waiting. Returns null while another writer holds it.</summary>
    public IDisposable? TryAcquire()
    {
        var leasePath = Path.Combine(DirectoryPath, ".kugutsu-logs.lock");
        try
        {
            if (File.Exists(leasePath) && (File.GetAttributes(leasePath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("The log lease must be a regular file.");
            }
            return new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) when (IsSharingViolation(exception)) { return null; }
    }

    /// <summary>
    /// Checks for expired files or an exceeded total without the lease, so that periodic cleanup
    /// does not block writers when there is nothing to delete.
    /// </summary>
    public bool NeedsCleanup()
    {
        var files = GetFiles();
        var cutoff = DateTime.UtcNow - _retention;
        return files.Any(file => file.LastWriteTimeUtc <= cutoff) || files.Sum(file => file.Length) > _totalBytes;
    }

    /// <summary>
    /// Makes the directory listing show the current size of a log that is still open. Windows otherwise
    /// updates the listed size only when a handle closes, and <see cref="GetFiles"/> relies on that size.
    /// </summary>
    public static void PublishSize(string path)
    {
        using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }

    /// <summary>
    /// Reserves bytes for the next record. Scans the directory only when the last scan is older than
    /// <see cref="ScanInterval"/> or the known total plus this writer's records since then would come within
    /// one file of the total limit, so each record does not enumerate every log while holding the lease.
    /// </summary>
    /// <remarks>The caller must hold the directory lease through the subsequent write.</remarks>
    public void Reserve(long requiredBytes)
    {
        if (_lastScan != 0 && requiredBytes >= 0 && requiredBytes <= FileBytes
            && Stopwatch.GetElapsedTime(_lastScan) < ScanInterval
            && _knownTotal + _writtenSinceScan + requiredBytes <= _totalBytes - FileBytes)
        {
            _writtenSinceScan += requiredBytes;
            return;
        }
        Prune(requiredBytes);
        _writtenSinceScan = requiredBytes;
    }

    /// <summary>Deletes expired and oldest closed logs while reserving bytes for the next record.</summary>
    /// <remarks>The caller must hold the directory lease through the subsequent write.</remarks>
    public void Prune(long requiredBytes)
    {
        if (requiredBytes < 0 || requiredBytes > FileBytes)
        {
            throw new IOException("A log record exceeds the configured file limit.");
        }

        var files = GetFiles();
        var cutoff = DateTime.UtcNow - _retention;
        long total = 0;
        var remaining = new List<FileInfo>();
        foreach (var file in files)
        {
            if (file.LastWriteTimeUtc <= cutoff && DeleteClosed(file)) { continue; }
            total = checked(total + file.Length);
            remaining.Add(file);
        }

        foreach (var file in remaining)
        {
            if (total <= _totalBytes - requiredBytes) { break; }
            var length = file.Length;
            if (DeleteClosed(file)) { total -= length; }
        }
        if (total > _totalBytes - requiredBytes)
        {
            throw new IOException("Active log files prevent enforcing the total log limit.");
        }
        _knownTotal = total;
        _writtenSinceScan = 0;
        _lastScan = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Reads names, sizes and times from the directory listing. Opening each of about 2000 files instead
    /// held the lease for over 30 seconds on a busy hard disk.
    /// </summary>
    private List<FileInfo> GetFiles()
    {
        var files = new List<FileInfo>();
        foreach (var file in new DirectoryInfo(DirectoryPath).EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly))
        {
            if (!ManagedName.IsMatch(file.Name)
                || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) { continue; }
            files.Add(file);
        }
        return files.OrderBy(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal).ToList();
    }

    private bool DeleteClosed(FileInfo file)
    {
        // Verify the absolute deletion target immediately before opening or deleting it.
        var fullPath = Path.GetFullPath(file.FullName);
        if (!string.Equals(Path.GetDirectoryName(fullPath), DirectoryPath, StringComparison.OrdinalIgnoreCase)
            || !ManagedName.IsMatch(Path.GetFileName(fullPath)))
        {
            throw new IOException("A log deletion target is outside the managed directory.");
        }
        try
        {
            if ((File.GetAttributes(fullPath) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) { return false; }
            // Live writers deny exclusive access and deletion. Never force-close their handles.
            using (var probe = new FileStream(fullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            File.Delete(fullPath);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (IOException exception) when (IsSharingViolation(exception)) { return false; }
    }

    private static bool IsSharingViolation(IOException exception) => (exception.HResult & 0xFFFF) is 32 or 33;
}
