using System.Diagnostics;

namespace Meowcrafting;

/// <summary>Download totals shown to the player.</summary>
public sealed record TransferProgress(long DoneBytes, long TotalBytes, double BytesPerSecond)
{
    /// <summary>Time left at the current speed, or null while the speed isn't known.</summary>
    public TimeSpan? Remaining => BytesPerSecond > 1024
        ? TimeSpan.FromSeconds(Math.Min(86_400, (TotalBytes - DoneBytes) / BytesPerSecond))
        : null;
}

/// <summary>Adds up parallel downloads and measures speed over the last few seconds.</summary>
internal sealed class TransferMeter(long totalBytes, IReadOnlyDictionary<string, long> alreadyDownloaded, Action<TransferProgress> report)
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReportEvery = TimeSpan.FromMilliseconds(250);

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<string, long> _files = new(alreadyDownloaded);
    private readonly Queue<(TimeSpan At, long Received)> _samples = new([(TimeSpan.Zero, 0L)]);
    private long _done = alreadyDownloaded.Values.Sum();
    private long _received; // this session only, so resumed bytes don't count as speed
    private TimeSpan _lastReport = -ReportEvery;

    /// <summary>Sets how many bytes of one file are on disk.</summary>
    public void Report(string file, long bytes)
    {
        lock (_gate)
        {
            long delta = bytes - _files.GetValueOrDefault(file);
            _files[file] = bytes;
            _done += delta;
            _received += Math.Max(0, delta);

            var now = _clock.Elapsed;
            if (now - _lastReport < ReportEvery && _done < totalBytes) return;
            _lastReport = now;
            _samples.Enqueue((now, _received));
            while (_samples.Count > 2 && now - _samples.Peek().At > Window) _samples.Dequeue();
            var (at, received) = _samples.Peek();
            double seconds = (now - at).TotalSeconds;
            report(new TransferProgress(_done, totalBytes, seconds > 0.5 ? (_received - received) / seconds : 0));
        }
    }
}

/// <summary>The drive doesn't have room for an update.</summary>
internal sealed class NotEnoughSpaceException(long requiredBytes, long freeBytes)
    : IOException($"Not enough disk space: {requiredBytes / (1024 * 1024)} MB needed, {freeBytes / (1024 * 1024)} MB free.")
{
    public long RequiredBytes { get; } = requiredBytes;
    public long FreeBytes { get; } = freeBytes;
}
