using WindowsTweakingFramework.Queries;

namespace WindowsTweakingFramework;

public abstract partial class Plugin
{
    // A foreign SDK can only answer a new confidence request between exchanges.
    internal virtual Task ConfidenceReady => Task.CompletedTask;

    protected QueryProcessor QueryProcessor(string id, Func<string, QueryMatch?> match)
    {
        var processor = new QueryProcessor(this, id, match);
        return processor.ContributeTo(id);
    }

    protected QueryProcessor QueryProcessor(string id, Func<string, double> confidence,
        Func<string, QueryResult> process) =>
        QueryProcessor(id, text => Match(confidence(text), () => process(text)));

    protected QueryProcessor QueryProcessor(string id, Func<string, double> confidence,
        Func<string, CancellationToken, ValueTask<QueryResult>> process) =>
        QueryProcessor(id, text => Match(confidence(text), token => process(text, token)));

    protected static QueryMatch Match(double confidence, Func<QueryResult> process) =>
        new(confidence, _ => new(process()));
    protected static QueryMatch Match(double confidence, Func<CancellationToken, ValueTask<QueryResult>> process) =>
        new(confidence, process);

    protected QuerySession Queries(string id, int maxResults = 1) => Queries([id], maxResults);
    protected QuerySession Queries(IEnumerable<string> ids, int maxResults = 1) => new(this, ids, maxResults);
}
