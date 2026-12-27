namespace WindowsTweakingFramework.Queries;

/// <summary>Score now, then run only if selected. Capture parsed input in the callback.</summary>
public sealed record QueryPlan(double Confidence, Func<CancellationToken, ValueTask<QueryResult>> Process)
{
    public QueryPlan(double confidence, Func<QueryResult> process) : this(confidence, _ => new(process()))
        => ArgumentNullException.ThrowIfNull(process);
}
public sealed record QueryInput(Action<float, float>? RightDrag = null, Action<float>? Scroll = null, string? Hint = null);
public sealed record QueryResult(string Title, Action<DrawContext> Preview,
    Func<IPaletteAction, bool>? Action = null, string ActionLabel = "Run", QueryInput? Input = null)
{
    public QueryResult(string text) : this(text, area => area.Text(text, 20, Colors.White, alignment: Alignment.Center)) { }
}

public sealed class QueryProcessor
{
    private readonly Plugin owner;
    internal Func<string, QueryPlan?> Prepare { get; }
    internal Task ConfidenceReady => owner.ConfidenceReady;
    public string Id { get; }

    internal QueryProcessor(Plugin owner, string id, Func<string, QueryPlan?> prepare) =>
        (this.owner, Id, Prepare) = (owner, id, prepare);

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
    private readonly Desktop.CallbackScope scope;
    private readonly Dictionary<string, Contributions<QueryProcessor>> sources;
    private readonly int limit;
    private readonly Signal<IReadOnlyList<QueryPreview>> results = new([]);
    private CancellationTokenSource? active;
    private string? text;
    private int revision;
    private bool disposed;
    private Action? changed;
    public event Action? Changed
    {
        add { ContributionRegistry.VerifyThread(consumer); ObjectDisposedException.ThrowIf(disposed, this); changed += value; }
        remove { ContributionRegistry.VerifyThread(consumer); changed -= value; }
    }
    public IReadOnlyList<QueryPreview> Results => results.Value;

    internal QuerySession(Plugin consumer, IEnumerable<string> ids, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ContributionRegistry.VerifyThread(consumer);
        consumer.Stopping.ThrowIfCancellationRequested();
        this.consumer = consumer;
        this.limit = limit;
        scope = consumer.CaptureScope();
        var registry = consumer.Screen.Contributions;
        ArgumentNullException.ThrowIfNull(ids);
        var names = ids.Distinct().ToArray();
        if (names.Length == 0) throw new ArgumentException("Provide at least one query source.", nameof(ids));
        foreach (var name in names) ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(ids));
        sources = names.ToDictionary(id => id, id => registry.Register<QueryProcessor>(consumer, id));
        registry.Changed += OnProvidersChanged;
        scope.Cleanup.Add(Dispose);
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
            if (disposed || scope.Closed || revision != scheduled) return;
            using var restore = scope.Enter();
            Search(previous);
            Notify();
        });
    }

    private void Notify()
    {
        if (disposed || scope.Closed) return;
        using var restore = scope.Enter();
        try { changed?.Invoke(); }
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
        Dictionary<QueryProcessor, Contribution<QueryProcessor>> providers = [];
        foreach (var source in sources.Values.SelectMany(s => s.Get()).ToArray())
            source.InvokeProvider(p => providers.TryAdd(p, source));
        var busy = providers.Keys.Select(p => p.ConfidenceReady).Where(t => !t.IsCompleted).ToArray();
        if (busy.Length != 0)
        {
            _ = RetryAsync();
            return Results;
        }

        async Task RetryAsync()
        {
            try
            {
                do
                {
                    await Task.WhenAll(busy).WaitAsync(token);
                    busy = providers.Keys.Select(p => p.ConfidenceReady).Where(t => !t.IsCompleted).ToArray();
                } while (busy.Length != 0);
            }
            catch (OperationCanceledException) { return; }
            if (token.IsCancellationRequested || scope.Closed) return;
            using var restore = scope.Enter();
            ScoreAndProcess(providers.Values, query, token);
            if (Results.Count > 0) Notify();
        }

        ScoreAndProcess(providers.Values, query, token);
        return Results;
    }

    private void ScoreAndProcess(IEnumerable<Contribution<QueryProcessor>> providers, string query, CancellationToken token)
    {
        List<(Contribution<QueryProcessor> Source, QueryPlan Plan)> candidates = [];
        foreach (var source in providers)
            source.InvokeProvider(p =>
            {
                if (p.Prepare(query) is { Confidence: > 0 and <= 1 } match)
                    candidates.Add((source, match));
            });
        int rank = 0;
        foreach (var (source, match) in candidates.OrderByDescending(c => c.Plan.Confidence).Take(limit))
        {
            if (token.IsCancellationRequested) break;
            int position = rank++;
            source.InvokeProvider(processor =>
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
        foreach (var preview in Results) preview.Expire();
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
        scope.Cleanup.Remove(Dispose);
        changed = null;
        Reset();
    }
}

/// <summary>All callbacks expire together on query change or provider removal.</summary>
public sealed class QueryPreview
{
    private readonly Contribution<QueryProcessor> source;
    private QueryResult? result;
    private readonly CancellationToken token;
    internal int Rank { get; }
    public double Confidence { get; }
    public string Title { get; }
    public PluginMetadata Owner => source.Owner;
    internal QueryPreview(Contribution<QueryProcessor> source, QueryResult result, double confidence,
        int rank, CancellationToken token) =>
        (this.source, this.result, Title, Confidence, Rank, this.token) = (source, result, result.Title, confidence, rank, token);

    internal void Expire() => result = null;
    private bool Invoke(Action<QueryResult> action) => !token.IsCancellationRequested &&
        result is { } current && source.InvokeProvider(_ => action(current));

    public PaletteResult? Render(DrawContext area)
    {
        if (!Invoke(r => r.Preview(area)) || result is not { } current) return null;
        var input = current.Input;
        return new(Title, current.Action == null ? null : Run, current.ActionLabel, Confidence,
            input?.RightDrag == null ? null : (target, dx, dy) =>
                Invoke(r => { r.Input!.RightDrag!(dx, dy); r.Preview(target); }),
            input?.Scroll == null ? null : (target, steps) =>
                Invoke(r => { r.Input!.Scroll!(steps); r.Preview(target); }), input?.Hint);
    }

    public bool Run(IPaletteAction action)
    {
        bool close = false;
        return Invoke(r => close = r.Action?.Invoke(action) == true) && close;
    }
}
