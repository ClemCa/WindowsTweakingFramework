using WindowsTweakingFramework.BuiltIn;
using WindowsTweakingFramework.Queries;

namespace WindowsTweakingFramework.Tests;

public class QueryTests
{
    [Plugin("reader")]
    public sealed class Reader : Plugin
    {
        public static QuerySession Search = null!;
        public override void Initialize() => Search = Query(["group", "first", Taskbar.Queries], maxResults: 2);
    }

    [Plugin("provider")]
    public sealed class Provider : Plugin
    {
        public static int Calls;
        public static CancellationToken Token;
        public static TaskCompletionSource<QueryResult> Pending = null!;
        public override void Initialize()
        {
            Calls = 0;
            Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            QueryProcessor("low", _ => new(.1, () => throw new Exception("Unselected processor ran"))).ContributeTo("group");
            QueryProcessor("first", text => new(.9, () =>
            {
                Calls++;
                return new QueryResult(text, _ => { });
            })).ContributeTo("group");
            QueryProcessor("second", text => new(.9, token =>
            {
                Token = token;
                return text == "slow" ? new(Pending.Task) : new(new QueryResult("second", _ => { }));
            })).ContributeTo("group");
        }
    }

    [Fact]
    public async Task ScoresBeforeProcessingDeduplicatesAndExpiresRetainedResults()
    {
        await using var host = new ScreenFixture(typeof(Reader), typeof(Provider));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("reader");
            host.Manager.Load("provider");
            var session = Reader.Search;
            var hits = session.Search("one");
            Assert.Equal(["one", "second"], hits.Select(h => h.Title));
            Assert.Same(hits, session.Search("one"));
            Assert.Equal(1, Provider.Calls);
            host.Manager.Unload("provider");
            Assert.Empty(session.Results);
            Assert.Null(hits[0].Render(new(Hosting.Engine.Instance.GetScreen(host.Screen.Monitor.Id))));
        });
    }

    [Fact]
    public async Task ChangingTextCancelsPendingWorkAndOnlyPublishesCurrentResults()
    {
        await using var host = new ScreenFixture(typeof(Provider), typeof(Reader));
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("provider");
            host.Manager.Load("reader");
            var session = Reader.Search;
            Assert.Single(session.Search("slow"));
            var token = Provider.Token;
            session.Search("next");
            Assert.True(token.IsCancellationRequested);
            var stale = Provider.Pending;
            Provider.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Search("slow");
            session.Changed += () => published.TrySetResult();
            stale.SetResult(new("stale", _ => { }));
            Provider.Pending.SetResult(new("current", _ => { }));
        });
        await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Screen.InvokeAsync(() => Assert.Equal(["slow", "current"], Reader.Search.Results.Select(p => p.Title)));
    }
}
