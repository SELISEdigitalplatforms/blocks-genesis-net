#pragma warning disable CA1707, CA2007 // test naming and await style, as the tests next to this file
using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;
using XUnitTest.TestDoubles;
using static XUnitTest.MemberAccessChecks.FeatureGuardListTests;

namespace XUnitTest.MemberAccessChecks;

/// <summary>Spec 6.7: loading the document, keeping the last good copy, and the startup comparison.</summary>
public class FeatureGuardListLoaderTests
{
    private const string Key = "project-feature-guards:example-service";

    private readonly ManualClock _clock = new();
    private readonly RecordingLogger _logs = new();
    private readonly Mock<IKeyValueStore> _store = new();
    private readonly IBlocksSecret _secret = Mock.Of<IBlocksSecret>(s => s.ServiceName == "example-service");

    private FeatureGuardListLoader NewLoader() => new(_store.Object, _secret, _clock, _logs);

    private void Returns(ProjectFeatureGuards? document) =>
        _store.Setup(s => s.GetAsync<ProjectFeatureGuards>(Key, false, It.IsAny<CancellationToken>())).ReturnsAsync(document);

    private void Throws(Exception exception) =>
        _store.Setup(s => s.GetAsync<ProjectFeatureGuards>(Key, false, It.IsAny<CancellationToken>())).ThrowsAsync(exception);

    private int Reads() => _store.Invocations.Count(i => i.Method.Name == nameof(IKeyValueStore.GetAsync));

    [Fact]
    public async Task SuccessfulRead_UsesTheRootStoreKeyAndLogsItFound()
    {
        Returns(GuardDocuments.Example());
        using var loader = NewLoader();

        Assert.True(await loader.LoadOnceAsync(CancellationToken.None));

        Assert.NotNull(loader.Current);
        Assert.Equal(Key, loader.Key);
        _store.Verify(s => s.GetAsync<ProjectFeatureGuards>(Key, false, It.IsAny<CancellationToken>()), Times.Once);
        var found = Assert.Single(_logs.WithId(8304));
        Assert.Equal(LogLevel.Information, found.Level);
        Assert.Contains($"found under key {Key}", found.Message);
    }

    // H12: a missing document is logged once with the exact key, and nothing is in use.
    [Fact]
    public async Task MissingDocument_IsLoggedOnceWithTheKey()
    {
        Returns(null);
        using var loader = NewLoader();

        Assert.False(await loader.LoadOnceAsync(CancellationToken.None));
        Assert.False(await loader.LoadOnceAsync(CancellationToken.None));

        Assert.Null(loader.Current);
        var missing = Assert.Single(_logs.WithId(8304));
        Assert.Equal(LogLevel.Warning, missing.Level);
        Assert.Contains($"missing under key {Key}", missing.Message);
    }

    // C7: a later read that fails or does not parse keeps the last good copy, with one warning.
    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(FormatException))]
    public async Task FailedLaterRead_KeepsTheLastGoodCopy(Type failure)
    {
        Returns(GuardDocuments.Example());
        using var loader = NewLoader();
        await loader.LoadOnceAsync(CancellationToken.None);
        var good = loader.Current;

        Throws((Exception)Activator.CreateInstance(failure)!);
        Assert.False(await loader.LoadOnceAsync(CancellationToken.None));

        Assert.Same(good, loader.Current);
        var warning = Assert.Single(_logs.WithId(8308));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains(failure.Name, warning.Message);
        Assert.Contains("KeepsLastGoodCopy=True", warning.Message);
    }

    [Fact]
    public async Task DocumentRemovedLater_KeepsTheLastGoodCopy()
    {
        Returns(GuardDocuments.Example());
        using var loader = NewLoader();
        await loader.LoadOnceAsync(CancellationToken.None);
        var good = loader.Current;

        Returns(null);
        await loader.LoadOnceAsync(CancellationToken.None);

        Assert.Same(good, loader.Current);
        Assert.Contains(_logs.WithId(8304), e => e.Level == LogLevel.Warning && e.Message.Contains("KeepsLastGoodCopy=True"));
    }

    // C3 precondition: a first read that fails leaves no list.
    [Fact]
    public async Task FailedFirstRead_LeavesNoList()
    {
        Throws(new FormatException("bad document"));
        using var loader = NewLoader();

        Assert.False(await loader.LoadOnceAsync(CancellationToken.None));

        Assert.Null(loader.Current);
        Assert.DoesNotContain("bad document", Assert.Single(_logs.WithId(8308)).Message);
    }

    // 6.7: read when started, every 30 s until the first success, then every 5 minutes (H10).
    [Fact]
    public void Timer_RetriesEvery30SecondsThenRefreshesEvery5Minutes()
    {
        Throws(new TimeoutException());
        using var loader = NewLoader();
        loader.Start(() => []);
        loader.Start(() => []); // later calls do nothing
        Assert.Equal(1, _clock.PendingTimers);

        _clock.Advance(TimeSpan.Zero);
        Assert.Equal(1, Reads());
        _clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(1, Reads());
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, Reads());

        Returns(GuardDocuments.With(("GET /api/a", ["first"])));
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(3, Reads());
        Assert.Equal(["first"], loader.Current!.Find("GET", Ep("api/a", ["GET"])));

        // H10: the changed document is in use within 5 minutes, without a restart.
        Returns(GuardDocuments.With(("GET /api/a", ["second"])));
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(3, Reads());
        _clock.Advance(TimeSpan.FromMinutes(4.5));
        Assert.Equal(4, Reads());
        Assert.Equal(["second"], loader.Current!.Find("GET", Ep("api/a", ["GET"])));
    }

    [Fact]
    public void Dispose_StopsTheTimer()
    {
        Returns(GuardDocuments.Example());
        var loader = NewLoader();
        loader.Start(() => []);

        loader.Dispose();
        loader.Start(() => []);

        Assert.Equal(0, _clock.PendingTimers);
    }

    // H12: each covered endpoint the document does not list, with the exact entry to add; each entry matching nothing.
    [Fact]
    public async Task FirstSuccess_ComparesTheDocumentWithTheEndpoints()
    {
        Returns(GuardDocuments.Example());
        using var loader = NewLoader();
        Endpoint[] endpoints =
        [
            Ep("api/secrets", ["GET"], name: "example::secret::gets"),       // listed by name
            Ep("api/os/Webhooks/Save", ["POST"]),                             // listed by route
            Ep("api/data/gateway"),                                           // listed by ANY
            Ep("api/iam/me", ["GET"]),                                        // listed open
            Ep("api/os/Webhooks/Delete", ["DELETE"], display: "Delete hook"), // not listed
            Ep("api/os/things", ["GET", "PUT"]),                              // not listed, two methods
            Ep("api/os/everything"),                                          // not listed, no method
            Ep("api/public", ["GET"], anonymous: true),                       // anonymous: skipped
            Ep("{*path}"),                                                    // page shell: skipped
        ];
        loader.Start(() => endpoints);

        await loader.LoadOnceAsync(CancellationToken.None);

        var notListed = _logs.WithId(8305).Select(e => e.Message).ToList();
        Assert.Equal(4, notListed.Count);
        Assert.All(_logs.WithId(8305), e => Assert.Equal(LogLevel.Warning, e.Level));
        Assert.Contains(notListed, m => m.Contains("Delete hook") && m.Contains("\"DELETE /api/os/Webhooks/Delete\""));
        Assert.Contains(notListed, m => m.Contains("\"GET /api/os/things\""));
        Assert.Contains(notListed, m => m.Contains("\"PUT /api/os/things\""));
        Assert.Contains(notListed, m => m.Contains("\"ANY /api/os/everything\""));

        var unmatched = Assert.Single(_logs.WithId(8306));
        Assert.Equal(LogLevel.Information, unmatched.Level);
        Assert.Contains("\"example::secret::get-value\"", unmatched.Message);

        // Not repeated on later reads.
        await loader.LoadOnceAsync(CancellationToken.None);
        Assert.Equal(4, _logs.WithId(8305).Count);
    }

    [Fact]
    public void Compare_RouteEntryForAnotherMethodOrRoute_IsUnmatched()
    {
        using var loader = NewLoader();
        var list = FeatureGuardList.Compile(GuardDocuments.With(("POST /api/a", ["x"]), ("GET /api/b", ["x"]), ("GET /api/c", ["x"])));

        loader.Compare(list, [Ep("api/a", ["GET"]), Ep("api/b"), new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "no route")]);

        var unmatched = _logs.WithId(8306).Select(e => e.Message).ToList();
        Assert.Equal(2, unmatched.Count);
        Assert.Contains(unmatched, m => m.Contains("\"POST /api/a\""));
        Assert.Contains(unmatched, m => m.Contains("\"GET /api/c\""));
    }

    // An exit endpoint is never refused, so it needs no entry; a document that still lists it is not reported either.
    [Fact]
    public void Compare_ExitEndpoint_NeedsNoEntryAndKeepsAnExistingOne()
    {
        using var loader = NewLoader();
        var list = FeatureGuardList.Compile(GuardDocuments.With(("GET /api/session", ["open"])));

        loader.Compare(list, [Ep("api/session", ["GET"], exit: true), Ep("api/leave", ["POST"], exit: true), Ep("api/other", ["GET"])]);

        Assert.Contains("\"GET /api/other\"", Assert.Single(_logs.WithId(8305)).Message);
        Assert.Empty(_logs.WithId(8306));
    }

    [Fact]
    public async Task EndpointSourceThatThrows_DoesNotFailTheRead()
    {
        Returns(GuardDocuments.Example());
        using var loader = NewLoader();
        loader.Start(() => throw new InvalidOperationException("no endpoints"));

        Assert.True(await loader.LoadOnceAsync(CancellationToken.None));
        Assert.Empty(_logs.WithId(8305));
    }

    [Fact]
    public void Constructor_RejectsNullDependencies()
    {
        Assert.Throws<ArgumentNullException>(() => new FeatureGuardListLoader(null!, _secret, _clock, null));
        Assert.Throws<ArgumentNullException>(() => new FeatureGuardListLoader(_store.Object, null!, _clock, null));
        Assert.Throws<ArgumentNullException>(() => new FeatureGuardListLoader(_store.Object, _secret, null!, null));
        using var loader = new FeatureGuardListLoader(_store.Object, _secret, _clock, null);
        Assert.Throws<ArgumentNullException>(() => loader.Start(null!));
    }
}
