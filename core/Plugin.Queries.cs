using WindowsTweakingFramework.Queries;

namespace WindowsTweakingFramework;

public abstract partial class Plugin
{
    // A foreign SDK can only answer a new confidence request between exchanges.
    internal virtual Task ConfidenceReady => Task.CompletedTask;

    protected QueryProcessor QueryProcessor(string id, Func<string, QueryPlan?> prepare)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        var processor = new QueryProcessor(this, id, prepare);
        return processor.ContributeTo(id);
    }

    protected QuerySession Query(string id, int maxResults = 1) => Query([id], maxResults);
    protected QuerySession Query(IEnumerable<string> ids, int maxResults = 1) => new(this, ids, maxResults);
}
