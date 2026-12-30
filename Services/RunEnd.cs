using System;
using System.Threading;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// How a run ended, as the plugin page shows it with the run's duration.
/// </summary>
internal static class RunEnd
{
    /// <summary>The run went through every title.</summary>
    public const string Finished = "Finished";

    /// <summary>The run was stopped before the end.</summary>
    public const string Stopped = "Stopped";

    /// <summary>The run broke off with an error.</summary>
    public const string Failed = "Failed";

    /// <summary>
    /// How a run that threw <paramref name="error"/> ended: stopped when
    /// the task was cancelled, failed otherwise.
    /// </summary>
    /// <param name="error">What the run threw.</param>
    /// <param name="cancellationToken">The task's cancellation token.</param>
    /// <returns><see cref="Stopped"/> or <see cref="Failed"/>.</returns>
    public static string For(Exception error, CancellationToken cancellationToken) =>
        error is OperationCanceledException && cancellationToken.IsCancellationRequested ? Stopped : Failed;
}
