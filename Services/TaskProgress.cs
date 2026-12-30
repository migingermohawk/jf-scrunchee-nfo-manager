using System;
using System.Diagnostics;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// Progress for one of this plugin's scheduled tasks, as Jellyfin shows it
/// on the plugin page and on Dashboard > Scheduled Tasks. A task runs one
/// or more parts (its mappings); each part reports how far through its own
/// titles it is, from 0 to 1, and this turns that into the task's overall
/// percentage: (part + fraction) / parts. Reports are passed on only when
/// the value has moved by at least a whole percent, or a second has passed,
/// so a library of thousands of titles doesn't flood Jellyfin.
/// </summary>
internal sealed class TaskProgress
{
    private readonly IProgress<double> _target;
    private readonly int _parts;
    private readonly TimeSpan _minInterval;
    private readonly Stopwatch _sinceLastReport = Stopwatch.StartNew();
    private double _last = -1;

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskProgress"/> class.
    /// </summary>
    /// <param name="target">The progress Jellyfin gave the task, in percent.</param>
    /// <param name="parts">How many parts (mappings) the task runs; at least 1.</param>
    /// <param name="minInterval">How long a value that moved by less than a percent waits; a second when not given.</param>
    public TaskProgress(IProgress<double> target, int parts, TimeSpan? minInterval = null)
    {
        _target = target;
        _parts = Math.Max(1, parts);
        _minInterval = minInterval ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>
    /// The progress for part <paramref name="index"/> (0-based), taking how
    /// far through that part the run is, from 0 to 1.
    /// </summary>
    /// <param name="index">Which part.</param>
    /// <returns>A progress that reports into the task's overall percentage.</returns>
    public IProgress<double> Part(int index) =>
        new Callback(fraction => Report((index + Math.Clamp(fraction, 0, 1)) * 100.0 / _parts));

    /// <summary>
    /// Marks part <paramref name="index"/> as finished.
    /// </summary>
    /// <param name="index">Which part.</param>
    public void PartDone(int index) => Report((index + 1) * 100.0 / _parts);

    /// <summary>
    /// Reports the task as finished (100%).
    /// </summary>
    public void Done() => Report(100);

    private void Report(double percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        if (percent <= _last)
        {
            return;
        }

        if (percent < 100 && percent - _last < 1 && _sinceLastReport.Elapsed < _minInterval)
        {
            return;
        }

        _last = percent;
        _sinceLastReport.Restart();
        _target.Report(percent);
    }

    /// <summary>
    /// Reports straight away on the calling thread, unlike
    /// <see cref="Progress{T}"/>, which posts each report to the thread pool
    /// and can deliver them out of order.
    /// </summary>
    private sealed class Callback(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    /// <summary>
    /// Reports how far through <paramref name="total"/> steps a loop is, as a
    /// fraction from 0 to 1. Does nothing without a progress.
    /// </summary>
    /// <param name="progress">The part's progress, or <see langword="null"/>.</param>
    /// <param name="done">Steps done so far.</param>
    /// <param name="total">All steps.</param>
    internal static void Step(IProgress<double>? progress, int done, int total)
    {
        if (progress is not null && total > 0)
        {
            progress.Report((double)done / total);
        }
    }
}
