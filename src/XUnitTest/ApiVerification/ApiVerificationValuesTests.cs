#pragma warning disable CA1707, CA2007 // same naming and await style as the other middleware tests
using Blocks.Genesis;
using Microsoft.AspNetCore.Http;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using XUnitTest.Middlewares;
using static XUnitTest.Middlewares.ApiVerificationPipelineTests;

namespace XUnitTest.ApiVerificationChecks;

/// <summary>Reading the captcha and MFA values from headers and bodies, and the API still reading the body (spec 6.5).</summary>
[Collection("BlocksAuthStaticState")]
public class ApiVerificationValuesTests
{
    private const string User = "tenant_id=t-prod;user_id=u1";

    private static DefaultHttpContext Request(string? contentType, byte[]? body, bool withLength = true, IDictionary<string, string>? headers = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = contentType;
        if (body is not null)
        {
            context.Request.Body = new NonSeekableStream(body);
            if (withLength)
            {
                context.Request.ContentLength = body.Length;
            }
        }

        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }

    private static async Task<string> RemainingBody(HttpRequest request)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    // H6: the header wins over the body, separately for each value.
    [Fact]
    public async Task Header_WinsOverBody_PerValue()
    {
        var json = "{\"blocksCaptchaToken\":\"body-captcha\",\"blocksMfaId\":\"body-id\",\"blocksMfaCode\":\"body-code\"}";
        var context = Request("application/json", Encoding.UTF8.GetBytes(json), headers: new Dictionary<string, string>
        {
            [ApiVerificationConstants.CaptchaTokenHeader] = " header-captcha ",
            [ApiVerificationConstants.MfaCodeHeader] = "header-code",
        });

        var values = await ApiVerificationValues.ReadAsync(context.Request, needCaptcha: true, needMfa: true, CancellationToken.None);

        Assert.Equal(new ApiVerificationValues("header-captcha", "body-id", "header-code"), values);
        Assert.Equal(json, await RemainingBody(context.Request));
    }

    // All needed headers present: the body is not read at all.
    [Fact]
    public async Task HeadersComplete_BodyUntouched()
    {
        var body = new NonSeekableStream(Encoding.UTF8.GetBytes("{\"blocksCaptchaToken\":\"x\"}"));
        var context = Request("application/json", null, headers: new Dictionary<string, string> { [ApiVerificationConstants.CaptchaTokenHeader] = "h" });
        context.Request.Body = body;

        var values = await ApiVerificationValues.ReadAsync(context.Request, needCaptcha: true, needMfa: false, CancellationToken.None);

        Assert.Equal("h", values.CaptchaToken);
        Assert.Same(body, context.Request.Body);
        Assert.Equal(0, body.BytesRead);
    }

    // Query values are never read; empty and blank values count as missing.
    [Fact]
    public async Task QueryIgnored_BlankIsMissing()
    {
        var context = Request("application/json", Encoding.UTF8.GetBytes("{\"blocksCaptchaToken\":\"   \"}"),
            headers: new Dictionary<string, string> { [ApiVerificationConstants.MfaIdHeader] = "  " });
        context.Request.QueryString = new QueryString("?blocksCaptchaToken=q&X-Blocks-Captcha-Token=q&blocksMfaId=q");

        var values = await ApiVerificationValues.ReadAsync(context.Request, true, true, CancellationToken.None);

        Assert.Equal(new ApiVerificationValues(null, null, null), values);
    }

    // H4: JSON with and without Content-Length (chunked); the API reads the identical body.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Json_WithAndWithoutLength_ReadAndBodyIdentical(bool withLength)
    {
        var json = "{\"other\":[1,2,3],\"blocksMfaId\":\"c1\",\"blocksMfaCode\":\"012345\",\"blocksCaptchaToken\":\"t\"}";
        var context = Request("application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), withLength);

        var values = await ApiVerificationValues.ReadAsync(context.Request, true, true, CancellationToken.None);

        Assert.Equal(new ApiVerificationValues("t", "c1", "012345"), values);
        Assert.Equal(json, await RemainingBody(context.Request));
    }

    // Only non-empty strings count, so a number is missing and a code keeps its leading zeros.
    [Fact]
    public async Task Json_NumberInsteadOfString_IsMissing()
    {
        var json = "{\"blocksMfaId\":\"c1\",\"blocksMfaCode\":12345,\"blocksCaptchaToken\":true}";
        var context = Request("application/json", Encoding.UTF8.GetBytes(json));

        var values = await ApiVerificationValues.ReadAsync(context.Request, true, true, CancellationToken.None);

        Assert.Equal(new ApiVerificationValues(null, "c1", null), values);
    }

    // Exactly 1 MB is read; one byte more is passed on unread, also without Content-Length.
    [Theory]
    [InlineData(0, true, true)]
    [InlineData(0, false, true)]
    [InlineData(1, true, false)]
    [InlineData(1, false, false)]
    public async Task Json_SizeLimit(int extra, bool withLength, bool expectRead)
    {
        var prefix = "{\"blocksCaptchaToken\":\"t\",\"pad\":\"";
        var suffix = "\"}";
        var padding = ApiVerificationConstants.MaxBodyBytes + extra - prefix.Length - suffix.Length;
        var json = prefix + new string('p', padding) + suffix;
        var bytes = Encoding.UTF8.GetBytes(json);
        Assert.Equal(ApiVerificationConstants.MaxBodyBytes + extra, bytes.Length);
        var context = Request("application/json", bytes, withLength);

        var values = await ApiVerificationValues.ReadAsync(context.Request, true, false, CancellationToken.None);

        Assert.Equal(expectRead ? "t" : null, values.CaptchaToken);
        Assert.Equal(json, await RemainingBody(context.Request));
    }

    // C14: broken JSON, JSON that is not an object, or another type: headers only, body unchanged.
    [Theory]
    [InlineData("application/json", "{\"blocksCaptchaToken\":\"t\"")]
    [InlineData("application/json", "[{\"blocksCaptchaToken\":\"t\"}]")]
    [InlineData("application/json", "\"blocksCaptchaToken\"")]
    [InlineData("text/plain", "{\"blocksCaptchaToken\":\"t\"}")]
    [InlineData("application/xml", "<blocksCaptchaToken>t</blocksCaptchaToken>")]
    [InlineData(null, "{\"blocksCaptchaToken\":\"t\"}")]
    public async Task OtherBodies_HeadersOnly_BodyUnchanged(string? contentType, string body)
    {
        var context = Request(contentType, Encoding.UTF8.GetBytes(body));

        var values = await ApiVerificationValues.ReadAsync(context.Request, true, false, CancellationToken.None);

        Assert.Null(values.CaptchaToken);
        Assert.Equal(body, await RemainingBody(context.Request));
    }

    // H5: a url-encoded form is read and stays readable.
    [Fact]
    public async Task UrlEncodedForm_Read_AndStillReadable()
    {
        var body = "name=x&blocksCaptchaToken=t&blocksMfaId=c1&blocksMfaCode=012345";
        var context = Request("application/x-www-form-urlencoded", Encoding.UTF8.GetBytes(body));

        var values = await ApiVerificationValues.ReadAsync(context.Request, true, true, CancellationToken.None);

        Assert.Equal(new ApiVerificationValues("t", "c1", "012345"), values);
        Assert.Equal("x", (await context.Request.ReadFormAsync())["name"]);
        Assert.Equal(body, await RemainingBody(context.Request));
    }

    // A form without Content-Length, or over 1 MB, is not read.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Form_WithoutLengthOrTooLarge_NotRead(bool withLength, int extra)
    {
        var start = "blocksCaptchaToken=t&pad=";
        var body = start + new string('p', ApiVerificationConstants.MaxBodyBytes + extra - start.Length);
        var context = Request("application/x-www-form-urlencoded", Encoding.UTF8.GetBytes(body), withLength);

        var values = await ApiVerificationValues.ReadAsync(context.Request, true, false, CancellationToken.None);

        Assert.Null(values.CaptchaToken);
        Assert.Equal(body, await RemainingBody(context.Request));
    }

    // Multipart forms: read without a file; with a file only the headers count.
    [Theory]
    [InlineData(false, "t")]
    [InlineData(true, null)]
    public async Task MultipartForm_FileDecides(bool withFile, string? expected)
    {
        using var form = new MultipartFormDataContent("boundary-1");
        form.Add(new StringContent("t"), ApiVerificationConstants.CaptchaTokenField);
        if (withFile)
        {
            form.Add(new ByteArrayContent([1, 2, 3]), "upload", "a.bin");
        }

        var bytes = await form.ReadAsByteArrayAsync();
        var context = Request(form.Headers.ContentType!.ToString(), bytes);

        var values = await ApiVerificationValues.ReadAsync(context.Request, true, false, CancellationToken.None);

        Assert.Equal(expected, values.CaptchaToken);
        Assert.Equal(bytes, await ReadAllBytes(context.Request.Body));
    }

    // A broken multipart body: headers only, no error of its own.
    [Fact]
    public async Task BrokenMultipart_HeadersOnly()
    {
        var bytes = Encoding.UTF8.GetBytes("--b\r\nnot a part");
        var context = Request("multipart/form-data; boundary=b", bytes);

        var values = await ApiVerificationValues.ReadAsync(context.Request, true, false, CancellationToken.None);

        Assert.Null(values.CaptchaToken);
        Assert.Equal(bytes, await ReadAllBytes(context.Request.Body));
    }

    // H4 end to end: the API receives the complete JSON body, also chunked.
    [Fact]
    public async Task Pipeline_ChunkedJson_ApiReadsCompleteBody()
    {
        await using var host = await AvHost.StartAsync();
        const string json = "{\"blocksCaptchaToken\":\"good-captcha-token\",\"blocksMfaId\":\"c1\",\"blocksMfaCode\":\"012345\",\"x\":1}";
        var content = new StreamContent(new NonSeekableStream(Encoding.UTF8.GetBytes(json)));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/delete", User, content: content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(json, host.Probe.Body);
    }

    // H5 end to end: the values in a form are accepted and the API still reads the form.
    [Fact]
    public async Task Pipeline_Form_ApiReadsForm()
    {
        await using var host = await AvHost.StartAsync();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["name"] = "x",
            [ApiVerificationConstants.CaptchaTokenField] = "good-captcha-token",
        });

        var response = await host.SendAsync(HttpMethod.Post, "/api/av-test/form", User, content: form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("x", host.Probe.Form["name"]);
        Assert.Equal("good-captcha-token", host.Probe.Form[ApiVerificationConstants.CaptchaTokenField]);
    }

    // C14 end to end: a body over 1 MB is passed on complete and only headers count.
    [Fact]
    public async Task Pipeline_LargeBody_PassedOnComplete()
    {
        await using var host = await AvHost.StartAsync();
        var json = "{\"blocksCaptchaToken\":\"good-captcha-token\",\"pad\":\"" + new string('p', ApiVerificationConstants.MaxBodyBytes) + "\"}";

        var refused = await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User, body: json);
        await AssertRefusal(refused, HttpStatusCode.Forbidden, "verification_required", "captcha");

        var passed = await host.SendAsync(HttpMethod.Post, "/api/av-test/captcha", User,
            new Dictionary<string, string> { [ApiVerificationConstants.CaptchaTokenHeader] = "good-captcha-token" }, json);
        Assert.Equal(HttpStatusCode.OK, passed.StatusCode);
        Assert.Equal(json, host.Probe.Body);
    }

    private static async Task<byte[]> ReadAllBytes(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    /// <summary>A request body as a server delivers it: readable once, not seekable.</summary>
    internal sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);

        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, Math.Min(count, 4096));
            BytesRead += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer[..Math.Min(buffer.Length, 4096)], cancellationToken);
            BytesRead += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
