using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Foragent.Agent.Tests;

/// <summary>
/// Listens to every <see cref="ActivitySource"/> in the process, records each
/// finished activity's names, tags, events, links' tags, baggage and status,
/// and makes every activity record all data. Used to prove secrets never
/// reach a trace. Process-wide: activities from other tests running in
/// parallel are captured too, which only widens the sweep.
/// </summary>
internal sealed class ActivityCapture : IDisposable
{
    private readonly ConcurrentQueue<string> _activities = new();
    private readonly ActivityListener _listener;

    public ActivityCapture()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => _activities.Enqueue(Describe(activity)),
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public int Count => _activities.Count;

    /// <summary>Sources seen so far, for the positive control.</summary>
    public string AllText() => string.Join(Environment.NewLine, _activities);

    public void Dispose() => _listener.Dispose();

    private static string Describe(Activity activity)
    {
        var sb = new StringBuilder();
        sb.Append(activity.Source.Name).Append(" | ").Append(activity.OperationName).Append(" | ").Append(activity.DisplayName);
        foreach (var tag in activity.TagObjects)
            sb.Append(" | ").Append(tag.Key).Append('=').Append(tag.Value);
        foreach (var item in activity.Baggage)
            sb.Append(" | baggage ").Append(item.Key).Append('=').Append(item.Value);
        foreach (var activityEvent in activity.Events)
        {
            sb.Append(" | event ").Append(activityEvent.Name);
            foreach (var tag in activityEvent.Tags)
                sb.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
        }
        foreach (var link in activity.Links)
        {
            foreach (var tag in link.Tags ?? [])
                sb.Append(" | link ").Append(tag.Key).Append('=').Append(tag.Value);
        }
        sb.Append(" | status ").Append(activity.Status).Append(' ').Append(activity.StatusDescription);
        return sb.ToString();
    }
}
