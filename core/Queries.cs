namespace WindowsTaskbarFramework.Queries;

public sealed record QueryMatch(double Confidence, Func<CancellationToken, ValueTask<QueryResult>> Process);
public sealed record QueryInput(Action<float, float>? RightDrag = null, Action<float>? Scroll = null, string? Hint = null);
public sealed record QueryResult(string Title, Action<DrawContext> Preview,
    Func<IPaletteAction, bool>? Action = null, string ActionLabel = "Run", QueryInput? Input = null);

public sealed class QueryProcessor
{
    private readonly Plugin owner;
    internal Func<string, QueryMatch?> Match { get; }
    public string Id { get; }

    internal QueryProcessor(Plugin owner, string id, Func<string, QueryMatch?> match) =>
        (this.owner, Id, Match) = (owner, id, match);

    public QueryProcessor ContributeTo(string id)
    {
        owner.Screen.Contributions.Add(owner, id, this);
        return this;
    }
}

/// <summary>One independent search on the consumer's screen. Completed results stay in score order.</summary>
public sealed class QuerySession : IDisposable
{
    private readonly Plugin consumer;
    private readonly Dictionary<string, Contributions<QueryProcessor>> sources;
    private readonly int limit;
    private readonly Signal<IReadOnlyList<QueryPreview>> results = new([]);
    private CancellationTokenSource? active;
    private string? text;
    private int revision;
    private bool disposed;
    public event Action? Changed;
    public IReadOnlyList<QueryPreview> Results => results.Value;

    internal QuerySession(Plugin consumer, IEnumerable<string> ids, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        this.consumer = consumer;
        this.limit = limit;
        var registry = consumer.Screen.Contributions;
        sources = ids.Distinct().ToDictionary(id => id, id => registry.Register<QueryProcessor>(consumer, id));
        registry.Changed += OnProvidersChanged;
        consumer.Cleanup += Dispose;
    }

    private void OnProvidersChanged(string id)
    {
        if (!sources.ContainsKey(id) || text == null || consumer.Stopping.IsCancellationRequested) return;
        var previous = text;
        Reset();
        int scheduled = revision;
        // Wait until registration or teardown is complete before running plugin code.
        consumer.Screen.PostWindowAction(() =>
        {
            if (disposed || revision != scheduled) return;
            Search(previous);
            Notify();
        });
    }

    private void Notify()
    {
        try { Changed?.Invoke(); }
        catch (Exception e) { consumer.Screen.ReportFailure?.Invoke(consumer.Id, e); }
    }

    public IReadOnlyList<QueryPreview> Search(string query)
    {
        ContributionRegistry.VerifyThread(consumer);
        ObjectDisposedException.ThrowIf(disposed, this);
        consumer.Stopping.ThrowIfCancellationRequested();
        if (text == query) return Results;
        Reset();
        if (string.IsNullOrWhiteSpace(query)) return Results;
        text = query;
        active = new();
        var token = active.Token;
        HashSet<QueryProcessor> seen = [];
        List<(Contribution<QueryProcessor> Source, QueryMatch Match)> candidates = [];
        foreach (var source in sources.Values.SelectMany(s => s.Get()).ToArray())
            source.TryInvoke(p =>
            {
                if (seen.Add(p) && p.Match(query) is { Confidence: > 0 and <= 1 } match)
                    candidates.Add((source, match));
            });

        int rank = 0;
        foreach (var (source, match) in candidates.OrderByDescending(c => c.Match.Confidence).Take(limit))
        {
            if (token.IsCancellationRequested) break;
            int position = rank++;
            source.TryInvoke(processor =>
            {
                var pending = match.Process(token);
                if (pending.IsCompletedSuccessfully) Publish(pending.Result);
                else _ = CompleteAsync(pending, source, token, Publish);
            });

            void Publish(QueryResult result)
            {
                if (token.IsCancellationRequested) return;
                var preview = new QueryPreview(source, result, match.Confidence, position, token);
                results.Value = Results.Append(preview).OrderBy(p => p.Rank).ToArray();
            }
        }
        return Results;
    }

    private async Task CompleteAsync(ValueTask<QueryResult> pending, Contribution<QueryProcessor> source,
        CancellationToken token, Action<QueryResult> publish)
    {
        try
        {
            var result = await pending.ConfigureAwait(false);
            if (token.IsCancellationRequested) return;
            await consumer.Screen.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested) return;
                publish(result);
                Notify();
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) consumer.Screen.ReportFailure?.Invoke(source.Owner.Id, error);
        }
    }

    public void Reset()
    {
        ContributionRegistry.VerifyThread(consumer);
        revision++;
        text = null;
        results.Value = [];
        var previous = active;
        active = null;
        if (previous == null) return;
        try { previous.Cancel(); }
        catch (AggregateException e) { consumer.Screen.ReportFailure?.Invoke(consumer.Id, e); }
        finally { previous.Dispose(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        ContributionRegistry.VerifyThread(consumer);
        disposed = true;
        consumer.Screen.Contributions.Changed -= OnProvidersChanged;
        consumer.Cleanup -= Dispose;
        Changed = null;
        Reset();
    }
}

/// <summary>All callbacks expire together on query change or provider removal.</summary>
public sealed class QueryPreview
{
    private readonly Contribution<QueryProcessor> source;
    private readonly QueryResult result;
    private readonly CancellationToken token;
    internal int Rank { get; }
    public double Confidence { get; }
    public string Title => result.Title;
    public PluginMetadata Owner => source.Owner;
    internal QueryPreview(Contribution<QueryProcessor> source, QueryResult result, double confidence,
        int rank, CancellationToken token) =>
        (this.source, this.result, Confidence, Rank, this.token) = (source, result, confidence, rank, token);

    private bool Invoke(Action action) => !token.IsCancellationRequested && source.TryInvoke(_ => action());

    public PaletteResult? Render(DrawContext area)
    {
        if (!Invoke(() => result.Preview(area))) return null;
        var input = result.Input;
        return new(Title, result.Action == null ? null : Run, result.ActionLabel, Confidence,
            input?.RightDrag is not { } drag ? null : (target, dx, dy) =>
                Invoke(() => { drag(dx, dy); result.Preview(target); }),
            input?.Scroll is not { } scroll ? null : (target, steps) =>
                Invoke(() => { scroll(steps); result.Preview(target); }), input?.Hint);
    }

    public bool Run(IPaletteAction action)
    {
        bool close = false;
        return Invoke(() => close = result.Action?.Invoke(action) == true) && close;
    }
}
