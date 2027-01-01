#pragma warning disable CA1707, CA2007 // same naming and await style as the other tests
using Blocks.Genesis;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using System.Net;
using XUnitTest.TestDoubles;

namespace XUnitTest.ApiVerificationChecks;

/// <summary>reCAPTCHA v3: the settings row (spec 6.1), which version is checked (6.2), the v3 check (6.4) and its budget (P4, P5).</summary>
public class ApiVerificationCaptchaV3Tests
{
    private const string Tenant = "t-prod";
    private const string Action = "os_secret_get_value";
    private const string Token = "v3-token-value";

    private sealed class Setup
    {
        public FakeCaptchaStore Store { get; } = new();

        public RecordingHandler Handler { get; } = new() { Respond = (_, _) => Task.FromResult(RecordingHandler.Json(HttpStatusCode.OK, ApiVerificationKit.V3Answer(0.9, Action))) };

        public FakeHttpClientFactory Factory { get; }

        public ManualClock Clock { get; } = new();

        public Mock<IApiVerificationCaptchaSecret> Secret { get; } = new();

        public ApiVerificationCaptcha Captcha { get; }

        public Setup()
        {
            Factory = new FakeHttpClientFactory(Handler);
            Captcha = new ApiVerificationCaptcha(Store, Factory, Clock);
            Secret.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(ApiVerificationKit.CaptchaSecret);
        }

        public Setup Answer(string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            Handler.Respond = (_, _) => Task.FromResult(RecordingHandler.Json(status, body));
            return this;
        }

        /// <summary>One call as the middleware makes it: one budget for the settings read and the check.</summary>
        public async Task<(CaptchaV3Read Read, CaptchaResult? Result)> Run(bool withSecretSource = true, CancellationToken cancellationToken = default)
        {
            using var budget = Captcha.StartBudget();
            var read = await Captcha.ReadV3Async(Tenant, budget, cancellationToken);
            if (read.Failure is not null)
            {
                return (read, null);
            }

            var result = await Captcha.VerifyAsync(Tenant, Token, read.Settings, Action, withSecretSource ? Secret.Object : null, budget, cancellationToken);
            return (read, result);
        }
    }

    private static CaptchaV3Read Parse(params BsonValue[] values) =>
        ApiVerificationCaptcha.ParseV3(values.Select((v, i) => new KeyValueEntry { ItemId = "row-" + i, Key = "captcha-v3", Value = v }));

    // ---- 6.1: the settings row ----

    [Fact]
    public void NoRow_Off()
    {
        var read = ApiVerificationCaptcha.ParseV3([]);

        Assert.Null(read.Settings);
        Assert.Null(read.Failure);
    }

    [Fact]
    public void Complete_On_WithItsValues()
    {
        var read = Parse(FakeCaptchaStore.V3Row(threshold: 0.7));

        Assert.Null(read.Failure);
        Assert.Equal(new CaptchaV3Settings("example-site-key", "v3-secret-id", 0.7), read.Settings);
    }

    // Off, also when other fields are missing; null counts as missing; unknown fields are ignored.
    [Fact]
    public void NotEnabled_Off_AlsoWhenFieldsAreMissing()
    {
        Assert.Null(Parse(new BsonDocument()).Settings);
        Assert.Null(Parse(new BsonDocument()).Failure);
        Assert.Null(Parse(new BsonDocument { { "IsEnable", false } }).Failure);
        Assert.Null(Parse(new BsonDocument { { "IsEnable", BsonNull.Value }, { "CaptchaKey", BsonNull.Value }, { "SecretId", BsonNull.Value }, { "Threshold", BsonNull.Value } }).Failure);
        Assert.Null(Parse(FakeCaptchaStore.V3Row(enabled: false, threshold: 7)).Failure);
        Assert.Null(Parse(FakeCaptchaStore.V3Row(enabled: null)).Settings);

        var withUnknown = FakeCaptchaStore.V3Row();
        withUnknown.Add("Provider", 5).Add("Extra", new BsonArray { 1 });
        Assert.NotNull(Parse(withUnknown).Settings);
    }

    // C5: enabled with a missing site key, secret ID or threshold (null and white space count as missing).
    [Theory]
    [InlineData(null, "s", false)]
    [InlineData("", "s", false)]
    [InlineData("   ", "s", false)]
    [InlineData("k", null, false)]
    [InlineData("k", " ", false)]
    [InlineData("k", "s", true)]
    public void Enabled_MissingField_Incomplete(string? siteKey, string? secretId, bool noThreshold)
    {
        var row = FakeCaptchaStore.V3Row(siteKey: siteKey, secretId: secretId);
        if (noThreshold)
        {
            row.Remove("Threshold");
        }

        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"), Parse(row));
    }

    [Fact]
    public void Enabled_NullFields_Incomplete()
    {
        var row = new BsonDocument { { "IsEnable", true }, { "CaptchaKey", BsonNull.Value }, { "SecretId", "s" }, { "Threshold", 0.5 } };
        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"), Parse(row));
        row["CaptchaKey"] = "k";
        row["Threshold"] = BsonNull.Value;
        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"), Parse(row));
    }

    // C5: outside 0.0 to 1.0 or not a finite number; 0.0 and 1.0 are inside.
    [Theory]
    [InlineData(-0.0001)]
    [InlineData(1.0001)]
    [InlineData(-1.0)]
    [InlineData(2.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Threshold_OutsideRangeOrNotFinite_Incomplete(double threshold)
    {
        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"), Parse(FakeCaptchaStore.V3Row(threshold: threshold)));
    }

    [Fact]
    public void Threshold_Decimal128_NotFiniteOrHuge_Incomplete()
    {
        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"), Parse(FakeCaptchaStore.V3Row(threshold: new BsonDecimal128(Decimal128.QNaN))));
        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"), Parse(FakeCaptchaStore.V3Row(threshold: new BsonDecimal128(Decimal128.PositiveInfinity))));
        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"), Parse(FakeCaptchaStore.V3Row(threshold: new BsonDecimal128(Decimal128.Parse("1E+6000")))));
        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"), Parse(FakeCaptchaStore.V3Row(threshold: new BsonInt64(2))));
        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"), Parse(FakeCaptchaStore.V3Row(threshold: new BsonInt32(-1))));
    }

    // H10: every BSON number type gives the same number.
    [Fact]
    public void Threshold_EveryNumberType_SameNumber()
    {
        Assert.Equal(1.0, Parse(FakeCaptchaStore.V3Row(threshold: new BsonInt32(1))).Settings!.Threshold);
        Assert.Equal(0.0, Parse(FakeCaptchaStore.V3Row(threshold: new BsonInt64(0))).Settings!.Threshold);
        Assert.Equal(0.5, Parse(FakeCaptchaStore.V3Row(threshold: new BsonDouble(0.5))).Settings!.Threshold);
        Assert.Equal(0.5, Parse(FakeCaptchaStore.V3Row(threshold: new BsonDecimal128(Decimal128.Parse("0.5")))).Settings!.Threshold);
        Assert.Equal(0.3, Parse(FakeCaptchaStore.V3Row(threshold: new BsonDecimal128(Decimal128.Parse("0.3")))).Settings!.Threshold);
        Assert.Equal(1.0, Parse(FakeCaptchaStore.V3Row(threshold: new BsonDecimal128(Decimal128.Parse("1.000")))).Settings!.Threshold);
    }

    // C6 and A2: a field of the wrong type is damaged, also when IsEnable is false.
    [Theory]
    [InlineData("IsEnable", true)]
    [InlineData("IsEnable", false)]
    [InlineData("CaptchaKey", true)]
    [InlineData("CaptchaKey", false)]
    [InlineData("SecretId", true)]
    [InlineData("SecretId", false)]
    [InlineData("Threshold", true)]
    [InlineData("Threshold", false)]
    public void WrongFieldType_Damaged(string field, bool enabled)
    {
        var row = FakeCaptchaStore.V3Row(enabled: enabled);
        row[field] = field == "IsEnable" ? new BsonString("true") : field == "Threshold" ? new BsonString("0.5") : new BsonInt32(1);

        Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), Parse(row));
    }

    [Fact]
    public void Threshold_BooleanOrDocument_Damaged()
    {
        Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), Parse(FakeCaptchaStore.V3Row(threshold: BsonBoolean.True)));
        Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), Parse(FakeCaptchaStore.V3Row(threshold: new BsonDocument("v", 0.5))));
    }

    // C6: Value missing, null or not a document.
    [Fact]
    public void ValueNotADocument_Damaged()
    {
        Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), Parse(BsonNull.Value));
        Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), Parse(new BsonString("{\"IsEnable\":false}")));
        Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), Parse(new BsonArray()));
        Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), Parse(BsonBoolean.False));
        Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), ApiVerificationCaptcha.ParseV3([new KeyValueEntry { ItemId = "a", Key = "captcha-v3" }]));
    }

    // C16: only the first row by ItemId (ordinal) counts, also when it is off, incomplete or damaged.
    [Fact]
    public void FirstRowByItemId_Counts_WhateverItsContent()
    {
        KeyValueEntry Row(string id, BsonValue value) => new() { ItemId = id, Key = "captcha-v3", Value = value };

        // Ordinal: "B" < "a" < "b".
        Assert.Null(ApiVerificationCaptcha.ParseV3([Row("a", FakeCaptchaStore.V3Row()), Row("B", FakeCaptchaStore.V3Row(enabled: false))]).Settings);
        Assert.Equal(CaptchaV3Read.Unusable("v3_incomplete"),
            ApiVerificationCaptcha.ParseV3([Row("b", FakeCaptchaStore.V3Row()), Row("a", FakeCaptchaStore.V3Row(siteKey: null))]));
        Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"),
            ApiVerificationCaptcha.ParseV3([Row("a", FakeCaptchaStore.V3Row()), Row("B", BsonNull.Value)]));
        Assert.Equal("first", ApiVerificationCaptcha.ParseV3([Row("b", FakeCaptchaStore.V3Row(siteKey: "second")), Row("B", FakeCaptchaStore.V3Row(siteKey: "first"))]).Settings!.SiteKey);
    }

    // ---- 6.2: which version is checked ----

    // C6: a failed read is 503, never off; today's configuration is not read.
    [Fact]
    public async Task ReadFails_Unusable_TodaysConfigurationNotRead()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        setup.Store.V3Failure = new MongoException("down");

        var (read, _) = await setup.Run();

        Assert.Equal(CaptchaV3Read.Unusable("v3_read_failed"), read);
        Assert.Equal(0, setup.Store.RowReads);
        Assert.Equal(0, setup.Store.OlderReads);
        Assert.Empty(setup.Handler.Requests);
    }

    // The settings are read from the environment the check uses.
    [Fact]
    public async Task Read_UsesTheEnvironmentOfTheCheck()
    {
        var setup = new Setup();

        await setup.Run();

        Assert.Equal([Tenant], setup.Store.V3Tenants);
    }

    // H2: v3 off uses today's configuration and today's answer.
    [Fact]
    public async Task Off_TodaysCheck()
    {
        var setup = new Setup().Answer("{\"success\":true}");
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row(enabled: false));

        var (read, result) = await setup.Run();

        Assert.Null(read.Settings);
        Assert.Equal(CaptchaResult.Passed, result);
        Assert.Equal(1, setup.Store.RowReads);
        Assert.Equal("secret=" + ApiVerificationKit.CaptchaSecret + "&response=" + Token, Assert.Single(setup.Handler.Requests).Body);
        setup.Secret.Verify(s => s.GetAsync("secret-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    // C7: v3 on: today's rows and older document are never read, whatever the answer.
    [Theory]
    [InlineData("{\"success\":true,\"score\":0.9,\"action\":\"os_secret_get_value\"}")]
    [InlineData("{\"success\":true,\"score\":0.1,\"action\":\"os_secret_get_value\"}")]
    [InlineData("{\"success\":false}")]
    [InlineData("not json")]
    public async Task On_TodaysConfigurationNeverRead(string answer)
    {
        var setup = new Setup().Answer(answer);
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        setup.Store.Older = FakeCaptchaStore.OlderDocument();
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row());

        await setup.Run();

        Assert.Equal(0, setup.Store.RowReads);
        Assert.Equal(0, setup.Store.OlderReads);
    }

    // H8: nothing is cached; every call reads the settings again and follows the new state.
    [Fact]
    public async Task SettingsChange_FollowedFromTheNextCall()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());

        Assert.Null((await setup.Run()).Read.Settings);
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row(threshold: 0.95));
        Assert.Equal(CaptchaResult.Rejected("low_score", 0.9), (await setup.Run()).Result);
        setup.Store.V3Rows[0].Value = FakeCaptchaStore.V3Row(threshold: 0.9);
        Assert.Equal(CaptchaOutcome.Passed, (await setup.Run()).Result!.Value.Outcome);
        setup.Store.V3Rows[0].Value = FakeCaptchaStore.V3Row(enabled: false);
        Assert.Null((await setup.Run()).Read.Settings);
        setup.Store.V3Rows.Clear();
        Assert.Null((await setup.Run()).Read.Settings);

        Assert.Equal(5, setup.Store.V3Reads);
    }

    // ---- 6.4: the v3 check ----

    // P4: one secret request for SecretId and one POST to siteverify with secret and response; nothing secret in the address.
    [Fact]
    public async Task On_OneSecretRequest_OneCall()
    {
        var setup = new Setup();
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row());

        var (_, result) = await setup.Run();

        Assert.Equal(CaptchaResult.PassedWith(0.9), result);
        var request = Assert.Single(setup.Handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://www.google.com/recaptcha/api/siteverify", request.Uri.ToString());
        Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
        Assert.Equal("secret=" + ApiVerificationKit.CaptchaSecret + "&response=" + Token, request.Body);
        Assert.DoesNotContain(ApiVerificationKit.CaptchaSecret, request.Uri.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, request.Uri.ToString(), StringComparison.Ordinal);
        Assert.Equal([ApiVerificationCaptcha.HttpClientName], setup.Factory.Names);
        setup.Secret.Verify(s => s.GetAsync("v3-secret-id", It.IsAny<CancellationToken>()), Times.Once);
        setup.Secret.VerifyNoOtherCalls();
    }

    // C8: no secret, an empty one, a failing source or none registered: 503, no call.
    [Theory]
    [InlineData(null, false, true)]
    [InlineData("", false, true)]
    [InlineData("s", true, true)]
    [InlineData("s", false, false)]
    public async Task NoSecret_Unavailable_NoCall(string? value, bool throws, bool withSource)
    {
        var setup = new Setup();
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row());
        if (throws)
        {
            setup.Secret.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("vault"));
        }
        else
        {
            setup.Secret.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(value);
        }

        Assert.Equal(CaptchaResult.Unavailable("no_secret"), (await setup.Run(withSecretSource: withSource)).Result);
        Assert.Empty(setup.Handler.Requests);
        Assert.Equal(0, setup.Store.RowReads);
    }

    // Every row of the table in 6.4, with the logged reason and the score.
    [Theory]
    // 1: 503 as today.
    [InlineData(HttpStatusCode.InternalServerError, "{\"success\":true,\"score\":0.9,\"action\":\"os_secret_get_value\"}", 2, "provider_status", null)]
    [InlineData(HttpStatusCode.Found, "{\"success\":true,\"score\":0.9,\"action\":\"os_secret_get_value\"}", 2, "provider_status", null)]
    [InlineData(HttpStatusCode.OK, "not json", 2, "provider_answer", null)]
    [InlineData(HttpStatusCode.OK, "[{\"success\":true}]", 2, "provider_answer", null)]
    [InlineData(HttpStatusCode.OK, "{\"score\":0.9,\"action\":\"os_secret_get_value\"}", 2, "provider_answer", null)]
    [InlineData(HttpStatusCode.OK, "{\"success\":\"true\",\"score\":0.9,\"action\":\"os_secret_get_value\"}", 2, "provider_answer", null)]
    // 2: a secret error is 503.
    [InlineData(HttpStatusCode.OK, "{\"success\":false,\"error-codes\":[\"invalid-input-secret\"]}", 2, "provider_secret_rejected", null)]
    [InlineData(HttpStatusCode.OK, "{\"success\":false,\"error-codes\":[\"missing-input-secret\"],\"score\":0.9}", 2, "provider_secret_rejected", null)]
    // 3: success false.
    [InlineData(HttpStatusCode.OK, "{\"success\":false,\"error-codes\":[\"invalid-input-response\"]}", 1, "provider_rejected", null)]
    [InlineData(HttpStatusCode.OK, "{\"success\":false,\"error-codes\":[\"timeout-or-duplicate\"],\"score\":0.7,\"action\":\"x\"}", 1, "provider_rejected", 0.7)]
    // 4: no numeric score.
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"action\":\"os_secret_get_value\"}", 1, "no_score", null)]
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":\"0.9\",\"action\":\"os_secret_get_value\"}", 1, "no_score", null)]
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":null,\"action\":\"os_secret_get_value\"}", 1, "no_score", null)]
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":1e400,\"action\":\"os_secret_get_value\"}", 1, "no_score", null)]
    // 5: the action is missing, not a string or another API's; it comes before the score.
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":0.9}", 1, "wrong_action", 0.9)]
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":0.9,\"action\":5}", 1, "wrong_action", 0.9)]
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":0.9,\"action\":\"os_secret_delete\"}", 1, "wrong_action", 0.9)]
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":0.1,\"action\":\"os_secret_get_value_\"}", 1, "wrong_action", 0.1)]
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":0.9,\"action\":\"\"}", 1, "wrong_action", 0.9)]
    // 6: below the threshold (0.5).
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":0.49,\"action\":\"os_secret_get_value\"}", 1, "low_score", 0.49)]
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":0,\"action\":\"os_secret_get_value\"}", 1, "low_score", 0.0)]
    // 7: passed, at or above the threshold; the action in another letter case (H5).
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":0.5,\"action\":\"OS_secret_get_value\"}", 0, "passed", 0.5)]
    [InlineData(HttpStatusCode.OK, "{\"success\":true,\"score\":0.9,\"action\":\"os_secret_get_value\",\"hostname\":\"x\"}", 0, "passed", 0.9)]
    [InlineData(HttpStatusCode.Accepted, "{\"success\":true,\"score\":1,\"action\":\"OS_SECRET_GET_VALUE\"}", 0, "passed", 1.0)]
    public async Task ProviderAnswers(HttpStatusCode status, string body, int outcome, string reason, double? score)
    {
        var setup = new Setup().Answer(body, status);
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row());

        var (_, result) = await setup.Run();

        Assert.Equal(new CaptchaResult((CaptchaOutcome)outcome, reason, score), result);
        Assert.Single(setup.Handler.Requests);
    }

    // H4: equal to the threshold passes, also at 0.0 and 1.0; just below it does not.
    [Theory]
    [InlineData(0.0, 0.0, true)]
    [InlineData(1.0, 1.0, true)]
    [InlineData(0.7, 0.7, true)]
    [InlineData(1.0, 0.9, false)]
    [InlineData(0.0001, 0.0, false)]
    public async Task ScoreAtTheThreshold_Passes(double threshold, double score, bool passes)
    {
        var setup = new Setup().Answer(ApiVerificationKit.V3Answer(score, Action));
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row(threshold: threshold));

        var (_, result) = await setup.Run();

        Assert.Equal(passes ? CaptchaResult.PassedWith(score) : CaptchaResult.Rejected("low_score", score), result);
    }

    [Fact]
    public async Task Decimal128Threshold_ComparedAsTheSameNumber()
    {
        var setup = new Setup().Answer(ApiVerificationKit.V3Answer(0.3, Action));
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row(threshold: new BsonDecimal128(Decimal128.Parse("0.3"))));

        Assert.Equal(CaptchaOutcome.Passed, (await setup.Run()).Result!.Value.Outcome);
    }

    // C8: a connection error is 503 and is not repeated.
    [Fact]
    public async Task ConnectionError_Unavailable_NotRepeated()
    {
        var setup = new Setup();
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row());
        setup.Handler.Respond = (_, _) => throw new HttpRequestException("refused");

        Assert.Equal(CaptchaResult.Unavailable("provider_unreachable"), (await setup.Run()).Result);
        Assert.Single(setup.Handler.Requests);
    }

    // ---- P5: 5 seconds for settings, secret and Google together ----

    [Fact]
    public async Task SlowSettingsRead_CountsIntoTheFiveSeconds()
    {
        var setup = new Setup();
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row());
        var release = new TaskCompletionSource();
        setup.Store.V3Gate = release.Task;
        var never = new TaskCompletionSource<HttpResponseMessage>();
        setup.Handler.Respond = (_, _) => never.Task;

        var call = setup.Run();
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => setup.Store.V3Reads == 1);
        setup.Clock.Advance(TimeSpan.FromSeconds(3));
        release.SetResult();
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => setup.Handler.Requests.Count == 1);
        setup.Clock.Advance(TimeSpan.FromSeconds(1.9));
        Assert.False(call.IsCompleted);
        setup.Clock.Advance(TimeSpan.FromSeconds(0.1));

        Assert.Equal(CaptchaResult.Unavailable("timeout"), (await call).Result);
        Assert.Single(setup.Handler.Requests);
    }

    [Fact]
    public async Task SettingsReadSilentFor5Seconds_Timeout()
    {
        var setup = new Setup();
        setup.Store.V3Gate = new TaskCompletionSource().Task;

        var call = setup.Run();
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => setup.Store.V3Reads == 1);
        setup.Clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(CaptchaV3Read.Unusable("timeout"), (await call).Read);
        Assert.Equal(0, setup.Store.RowReads);
    }

    // With v3 off, the v3 read counts into the 5 seconds of today's check.
    [Fact]
    public async Task Off_SlowSettingsRead_CountsIntoTodaysFiveSeconds()
    {
        var setup = new Setup();
        setup.Store.AddRow("a", FakeCaptchaStore.Row());
        var release = new TaskCompletionSource();
        setup.Store.V3Gate = release.Task;
        var never = new TaskCompletionSource<HttpResponseMessage>();
        setup.Handler.Respond = (_, _) => never.Task;

        var call = setup.Run();
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => setup.Store.V3Reads == 1);
        setup.Clock.Advance(TimeSpan.FromSeconds(4));
        release.SetResult();
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => setup.Handler.Requests.Count == 1);
        setup.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(CaptchaResult.Unavailable("timeout"), (await call).Result);
    }

    [Fact]
    public async Task SlowSecret_CountsIntoTheFiveSeconds()
    {
        var setup = new Setup();
        setup.Store.AddV3Row("a", FakeCaptchaStore.V3Row());
        var asked = 0;
        setup.Secret.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => { Interlocked.Increment(ref asked); return new TaskCompletionSource<string?>().Task; });

        var call = setup.Run();
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => Volatile.Read(ref asked) == 1);
        setup.Clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(CaptchaResult.Unavailable("timeout"), (await call).Result);
        Assert.Empty(setup.Handler.Requests);
    }

    [Fact]
    public async Task CallerLeavesDuringSettingsRead_Throws()
    {
        var setup = new Setup();
        setup.Store.V3Gate = new TaskCompletionSource().Task;
        using var aborted = new CancellationTokenSource();

        var call = setup.Run(cancellationToken: aborted.Token);
        await ApiVerificationPipelineTestsAccess.WaitUntil(() => setup.Store.V3Reads == 1);
        await aborted.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    // ---- The store, with MongoDB like the existing store test ----

    // The right collection and key in the environment's database; a row with a null value is kept and counts as damaged.
    [Fact]
    public async Task Store_ReadsV3RowsOfTheEnvironment_NullValueKeptAsDamaged()
    {
        var database = new MongoClient("mongodb://127.0.0.1:27017").GetDatabase("av-captcha-v3-" + Guid.NewGuid().ToString("N"));
        try
        {
            var collection = database.GetCollection<KeyValueEntry>("KeyValueStores");
            await collection.InsertManyAsync(
            [
                new KeyValueEntry { ItemId = "b", Key = "captcha-v3", Value = FakeCaptchaStore.V3Row() },
                new KeyValueEntry { ItemId = "a", Key = "captcha-v3", Value = BsonNull.Value },
                new KeyValueEntry { ItemId = "c", Key = "captcha", Value = FakeCaptchaStore.Row() },
                new KeyValueEntry { ItemId = "d", Key = "captcha-v3-other", Value = FakeCaptchaStore.V3Row() },
            ]);
            await database.GetCollection<BsonDocument>("KeyValueStores").InsertOneAsync(new BsonDocument { { "_id", "e" }, { "Key", "captcha-v3" } });

            var provider = new Mock<IDbContextProvider>(MockBehavior.Strict);
            provider.Setup(p => p.GetCollection<KeyValueEntry>(Tenant, "KeyValueStores")).Returns(collection);
            var store = new ApiVerificationCaptchaStore(Mock.Of<IKeyValueStore>(MockBehavior.Strict), provider.Object);

            var rows = await store.ReadV3RowsAsync(Tenant, CancellationToken.None);

            Assert.Equal(["a", "b", "e"], rows.Select(r => r.ItemId).Order(StringComparer.Ordinal));
            Assert.True(rows.Single(r => r.ItemId == "a").Value.IsBsonNull);
            Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), ApiVerificationCaptcha.ParseV3(rows));
            Assert.Equal(CaptchaV3Read.Unusable("v3_damaged"), ApiVerificationCaptcha.ParseV3(rows.Where(r => r.ItemId == "e")));
            Assert.Equal(0.5, ApiVerificationCaptcha.ParseV3(rows.Where(r => r.ItemId == "b")).Settings!.Threshold);
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName);
        }
    }
}
