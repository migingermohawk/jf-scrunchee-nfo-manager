using System.Collections.Generic;

namespace Jellyfin.Plugin.ScrunchNfoManager.Services;

/// <summary>
/// The mappings "Run now" asked for, waiting for their task to start. Each
/// task takes its own ids when it starts; one that finds none runs its
/// usual set (one-off and scheduled mappings).
/// </summary>
public sealed class RunNowQueue
{
    private readonly object _lock = new();
    private readonly Dictionary<string, HashSet<string>> _waiting = new();

    /// <summary>
    /// Asks for one mapping to run.
    /// </summary>
    /// <param name="taskKey">The task's key.</param>
    /// <param name="mappingId">The mapping's id.</param>
    public void Add(string taskKey, string mappingId)
    {
        lock (_lock)
        {
            if (!_waiting.TryGetValue(taskKey, out var ids))
            {
                ids = new HashSet<string>();
                _waiting[taskKey] = ids;
            }

            ids.Add(mappingId);
        }
    }

    /// <summary>
    /// Takes every id waiting for a task.
    /// </summary>
    /// <param name="taskKey">The task's key.</param>
    /// <returns>The ids, empty when none were waiting.</returns>
    public HashSet<string> Take(string taskKey)
    {
        lock (_lock)
        {
            return _waiting.Remove(taskKey, out var ids) ? ids : new HashSet<string>();
        }
    }
}
