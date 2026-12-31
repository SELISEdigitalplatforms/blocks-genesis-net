#pragma warning disable CA1707, CA2007 // same naming and await style as the other tests
using Blocks.Genesis;
using MongoDB.Bson;
using Moq;
using System.Net;
using XUnitTest.TestDoubles;

namespace XUnitTest.ApiVerificationChecks;

/// <summary>The captcha check: configuration choice, secret, provider answers, timeout (spec 6.6).</summary>
public class ApiVerificationCaptchaTests
{
    private const string Tenant = "t-prod";

    private sealed class Setup
    {
        public FakeCaptchaStore Store { get; } = new();

        public RecordingHandler Handler { get; } = new() { Respond = ApiVerificationKit.ProviderAnswer };

        public FakeHttpClientFactory Factory { get; }

        public ManualClock Clock { get; } = new();

        public CaptchaSecretState SecretState { get; } = new();

        public ApiVerificationCaptcha Captcha { get; }

        public Setup()
        {
            Factory = new FakeHttpClientFactory(Handler);
            Captcha = new ApiVerificationCaptcha(Store, Factory, Clock);
        }

        public Task<CaptchaResult> Verify(string token = ApiVerificationKit.GoodCaptcha, bool withSecretSource = true, CancellationToken cancellationToken = default) =>
            Captcha.VerifyAsync(Tenant, token, withSecretSource ? new FakeCaptchaSecret(SecretState) : null, cancellationToken);
    }

    // H3, P5: one POST to the recaptcha address with secret and response in the form, nothing secret in the address.
    [Fact]
    public async Task Recaptcha_ValidToken_OneCall_NoSecretInAddress()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());

        var result = await setup.Verify();

        Assert.Equal(CaptchaOutcome.Passed, result.Outcome);
        var request = Assert.Single(setup.Handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://www.google.com/recaptcha/api/siteverify", request.Uri.ToString());
        Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
        Assert.Equal("secret=" + ApiVerificationKit.CaptchaSecret + "&response=" + ApiVerificationKit.GoodCaptcha, request.Body);
        Assert.DoesNotContain(ApiVerificationKit.CaptchaSecret, request.Uri.ToString());
        Assert.DoesNotContain(ApiVerificationKit.GoodCaptcha, request.Uri.ToString());
        Assert.Equal([ApiVerificationCaptcha.HttpClientName], setup.Factory.Names);
        Assert.Equal(1, setup.SecretState.Calls);
    }

    [Theory]
    [InlineData("hcaptcha", "https://api.hcaptcha.com/siteverify")]
    [InlineData("HCaptcha", "https://api.hcaptcha.com/siteverify")]
    [InlineData("ReCaptcha", "https://www.google.com/recaptcha/api/siteverify")]
    public async Task Provider_CaseIgnored_RightAddress(string provider, string address)
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row(provider: provider));

        Assert.Equal(CaptchaOutcome.Passed, (await setup.Verify()).Outcome);
        Assert.Equal(address, Assert.Single(setup.Handler.Requests).Uri.ToString());
    }

    // The first enabled row by ItemId (ordinal) counts; an incomplete first one is not skipped (A4).
    [Fact]
    public async Task FirstEnabledRowByItemId_Counts_IncompleteNotSkipped()
    {
        var setup = new Setup();
        setup.Store.AddRow("b", FakeCaptchaStore.Row(provider: "hcaptcha"))
                   .AddRow("a", FakeCaptchaStore.Row(enabled: false))
                   .AddRow("B", FakeCaptchaStore.Row(siteKey: ""));

        var result = await setup.Verify();

        // Ordinal: "B" < "a" < "b"; "B" is enabled and incomplete.
        Assert.Equal(CaptchaResult.Unavailable("incomplete_configuration"), result);
        Assert.Empty(setup.Handler.Requests);
    }

    [Fact]
    public async Task RowThatCannotBeParsed_IsSkipped()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", new BsonDocument { { "IsEnable", "yes" }, { "Provider", "recaptcha" } })
                   .AddRow("b", new BsonDocument { { "IsEnable", true }, { "Provider", 5 } })
                   .AddRow("c", FakeCaptchaStore.Row(provider: "hcaptcha"));

        Assert.Equal(CaptchaOutcome.Passed, (await setup.Verify()).Outcome);
        Assert.Equal("https://api.hcaptcha.com/siteverify", Assert.Single(setup.Handler.Requests).Uri.ToString());
    }

    // H12: only the older document, enabled and complete: verified with its own secret, no secret source call.
    [Fact]
    public async Task OlderDocument_EnabledAndComplete_IsUsed()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row(enabled: false));
        setup.Store.Older = FakeCaptchaStore.OlderDocument();

        Assert.Equal(CaptchaOutcome.Passed, (await setup.Verify()).Outcome);
        var request = Assert.Single(setup.Handler.Requests);
        Assert.Equal("https://api.hcaptcha.com/siteverify", request.Uri.ToString());
        Assert.StartsWith("secret=older-secret&", request.Body);
        Assert.Equal(0, setup.SecretState.Calls);
    }

    // The older document counts only when isEnable is true; an enabled row means it is never read.
    [Theory]
    [InlineData("false")]
    [InlineData("yes")]
    [InlineData("")]
    public async Task OlderDocument_NotEnabled_NoConfiguration(string isEnable)
    {
        var setup = new Setup();
        setup.Store.Older = FakeCaptchaStore.OlderDocument(isEnable: isEnable);

        Assert.Equal(CaptchaResult.Unavailable("no_configuration"), await setup.Verify());
    }

    [Fact]
    public async Task EnabledRow_OlderDocumentNotRead()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        setup.Store.Older = FakeCaptchaStore.OlderDocument();

        await setup.Verify();

        Assert.Equal(0, setup.Store.OlderReads);
    }

    // A failed read is 503, not a reason to use the older document.
    [Fact]
    public async Task FailedRowRead_Unavailable_OlderNotUsed()
    {
        var setup = new Setup();
        setup.Store.RowsFailure = new TimeoutException("db");
        setup.Store.Older = FakeCaptchaStore.OlderDocument();

        Assert.Equal(CaptchaResult.Unavailable("configuration_read_failed"), await setup.Verify());
        Assert.Equal(0, setup.Store.OlderReads);
    }

    // C11: incomplete configurations; the two sources are never mixed.
    [Theory]
    [InlineData("other", "site", "secret-1")]
    [InlineData("", "site", "secret-1")]
    [InlineData("recaptcha", "", "secret-1")]
    [InlineData("recaptcha", "site", null)]
    public async Task IncompleteRow_Unavailable(string provider, string siteKey, string? secretId)
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row(provider: provider, siteKey: siteKey, secretId: secretId));
        setup.Store.Older = FakeCaptchaStore.OlderDocument(isEnable: "false");

        Assert.Equal(CaptchaResult.Unavailable("incomplete_configuration"), await setup.Verify());
        Assert.Empty(setup.Handler.Requests);
    }

    [Theory]
    [InlineData("recaptcha", "site", null)]
    [InlineData("recaptcha", "", "s")]
    [InlineData("none", "site", "s")]
    public async Task IncompleteOlderDocument_Unavailable(string provider, string siteKey, string? secret)
    {
        var setup = new Setup();
        setup.Store.Older = FakeCaptchaStore.OlderDocument(provider: provider, siteKey: siteKey, secret: secret);

        Assert.Equal(CaptchaResult.Unavailable("incomplete_configuration"), await setup.Verify());
    }

    // C11: no secret, an empty secret, a failing secret source or none registered.
    [Theory]
    [InlineData(null, false, true)]
    [InlineData("", false, true)]
    [InlineData("s", true, true)]
    [InlineData("s", false, false)]
    public async Task NoSecret_Unavailable(string? value, bool throws, bool withSource)
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        setup.SecretState.Value = value;
        setup.SecretState.Failure = throws ? new InvalidOperationException("vault") : null;

        Assert.Equal(CaptchaResult.Unavailable("no_secret"), await setup.Verify(withSecretSource: withSource));
        Assert.Empty(setup.Handler.Requests);
    }

    // C2 and every row of the answer table.
    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"success\":true}", (int)CaptchaOutcome.Passed)]
    [InlineData(HttpStatusCode.OK, "{\"success\":false}", (int)CaptchaOutcome.Invalid)]
    [InlineData(HttpStatusCode.OK, "{\"success\":false,\"error-codes\":[\"timeout-or-duplicate\"]}", (int)CaptchaOutcome.Invalid)]
    [InlineData(HttpStatusCode.OK, "{\"success\":false,\"error-codes\":[\"invalid-input-secret\"]}", (int)CaptchaOutcome.Unavailable)]
    [InlineData(HttpStatusCode.OK, "{\"success\":false,\"error-codes\":[\"missing-input-secret\"]}", (int)CaptchaOutcome.Unavailable)]
    [InlineData(HttpStatusCode.OK, "{\"success\":\"true\"}", (int)CaptchaOutcome.Unavailable)]
    [InlineData(HttpStatusCode.OK, "not json", (int)CaptchaOutcome.Unavailable)]
    [InlineData(HttpStatusCode.OK, "[true]", (int)CaptchaOutcome.Unavailable)]
    [InlineData(HttpStatusCode.Accepted, "{\"success\":true}", (int)CaptchaOutcome.Passed)]
    [InlineData(HttpStatusCode.InternalServerError, "{\"success\":true}", (int)CaptchaOutcome.Unavailable)]
    [InlineData(HttpStatusCode.Found, "{\"success\":true}", (int)CaptchaOutcome.Unavailable)]
    public async Task ProviderAnswers(HttpStatusCode status, string body, int expected)
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        setup.Handler.Respond = (_, _) => Task.FromResult(RecordingHandler.Json(status, body));

        Assert.Equal((CaptchaOutcome)expected, (await setup.Verify()).Outcome);
        Assert.Single(setup.Handler.Requests);
    }

    // C12: a connection error is 503 and is not repeated.
    [Fact]
    public async Task ConnectionError_Unavailable_NotRepeated()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        setup.Handler.Respond = (_, _) => throw new HttpRequestException("refused");

        Assert.Equal(CaptchaResult.Unavailable("provider_unreachable"), await setup.Verify());
        Assert.Single(setup.Handler.Requests);
    }

    // P6: 5 seconds in total, configuration and secret included.
    [Fact]
    public async Task SlowConfiguration_CountsIntoTheFiveSeconds()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        setup.Store.Gate = new TaskCompletionSource().Task;

        var call = setup.Verify();
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => setup.Store.RowReads == 1);
        setup.Clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(CaptchaResult.Unavailable("timeout"), await call);
        Assert.Empty(setup.Handler.Requests);
    }

    [Fact]
    public async Task SlowProvider_TimeoutAfterFiveSeconds_NotRepeated()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        var never = new TaskCompletionSource<HttpResponseMessage>();
        setup.Handler.Respond = (_, _) => never.Task;

        var call = setup.Verify();
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => setup.Handler.Requests.Count == 1);
        setup.Clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(call.IsCompleted);
        setup.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(CaptchaResult.Unavailable("timeout"), await call);
        Assert.Single(setup.Handler.Requests);
    }

    // The caller leaving is not turned into an answer.
    [Fact]
    public async Task CallerLeaves_Throws()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        setup.Store.Gate = new TaskCompletionSource().Task;
        using var aborted = new CancellationTokenSource();

        var call = setup.Verify(cancellationToken: aborted.Token);
        await aborted.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    // The store reads the key/value rows of the current environment and the older document of the tenant.
    [Fact]
    public async Task Store_ReadsKeyValueRowsAndOlderDocument()
    {
        var database = new MongoDB.Driver.MongoClient("mongodb://127.0.0.1:27017").GetDatabase("av-captcha-" + Guid.NewGuid().ToString("N"));
        try
        {
            var secrets = database.GetCollection<Blocks.Genesis.Entities.Iam.Secret>("Secrets");
            await secrets.InsertOneAsync(FakeCaptchaStore.OlderDocument());
            var provider = new Moq.Mock<IDbContextProvider>();
            provider.Setup(p => p.GetCollection<Blocks.Genesis.Entities.Iam.Secret>(Tenant, "Secrets")).Returns(secrets);
            var keyValues = new Moq.Mock<IKeyValueStore>();
            IReadOnlyList<KeyValueItem<BsonDocument>> rows = [];
            keyValues.Setup(k => k.GetAllAsync<BsonDocument>("captcha", null, true, It.IsAny<CancellationToken>())).ReturnsAsync(rows);
            var store = new ApiVerificationCaptchaStore(keyValues.Object, provider.Object);

            Assert.Same(rows, await store.ReadRowsAsync(CancellationToken.None));
            Assert.Equal("older-secret", (await store.ReadOlderDocumentAsync(Tenant, CancellationToken.None))!.KeyValuePairs["captchaSecret"]);
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }
}
