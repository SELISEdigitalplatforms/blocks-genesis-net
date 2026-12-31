using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Blocks.Genesis;

/// <summary>
/// A failure the check answers with <c>503 verification_unavailable</c>; <see cref="Reason"/> is a fixed word for the log
/// line and never holds a value of the request.
/// </summary>
public sealed class ApiVerificationUnavailableException : Exception
{
    /// <summary>Creates the failure with the fixed word for the log line.</summary>
    public ApiVerificationUnavailableException(string reason)
        : base("API verification unavailable: " + reason)
    {
        Reason = reason;
    }

    /// <summary>Creates the failure with the reason <c>error</c>.</summary>
    public ApiVerificationUnavailableException()
        : this("error")
    {
    }

    /// <summary>Creates the failure with the reason <c>error</c> and keeps the cause.</summary>
    public ApiVerificationUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
        Reason = "error";
    }

    /// <summary>The fixed word for the log line.</summary>
    public string Reason { get; }
}

/// <summary>
/// The MFA check through blocks-iam (spec 6.7), for the user of the current request: <c>BLOCKS_IAM_BASE_URL</c>, the
/// access token that authentication accepted as bearer, <c>x-blocks-key</c> with the tenant the token was validated
/// with, and <c>x-blocks-idp</c> when the caller sent it. No cookie and no other header of the caller is forwarded,
/// redirects are not followed and nothing is repeated.
/// </summary>
internal sealed class HttpApiVerificationMfa : IApiVerificationMfa
{
    internal const string HttpClientName = "Blocks.ApiVerification.Mfa";

    private const string UnexpectedAnswer = "iam_answer";

    private static readonly MediaTypeHeaderValue JsonMediaType = new("application/json");

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IConfiguration? _configuration;

    public HttpApiVerificationMfa(IHttpClientFactory httpClientFactory, IHttpContextAccessor httpContextAccessor, IConfiguration? configuration = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
        _configuration = configuration;
    }

    public async Task<bool> GetStatusAsync(CancellationToken cancellationToken)
    {
        using var root = await SendAsync(HttpMethod.Get, ApiVerificationConstants.MfaStatusPath, content: null, cancellationToken).ConfigureAwait(false);
        if (root.RootElement.TryGetProperty("usable", out var usable) &&
            usable.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return usable.GetBoolean();
        }

        throw new ApiVerificationUnavailableException(UnexpectedAnswer);
    }

    public async Task<ApiVerificationMfaResult> VerifyAsync(string mfaId, string code, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["mfaId"] = mfaId, ["code"] = code });
        using var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = JsonMediaType;

        using var root = await SendAsync(HttpMethod.Post, ApiVerificationConstants.MfaVerifyPath, content, cancellationToken).ConfigureAwait(false);
        if (root.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String)
        {
            switch (result.GetString())
            {
                case "valid": return ApiVerificationMfaResult.Valid;
                case "invalid": return ApiVerificationMfaResult.Invalid;
                case "setup_required": return ApiVerificationMfaResult.SetupRequired;
                case "locked": return ApiVerificationMfaResult.Locked;
            }
        }

        throw new ApiVerificationUnavailableException(UnexpectedAnswer);
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        var context = _httpContextAccessor.HttpContext ?? throw new ApiVerificationUnavailableException("no_request");

        var baseUrl = DelegationTokenEndpointResolver.ResolveSetting(_configuration, DelegationConstants.IamBaseUrlKey);
        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(string.Join('/', baseUrl.TrimEnd('/'), path), UriKind.Absolute, out var address))
        {
            throw new ApiVerificationUnavailableException("no_iam_address");
        }

        var token = JwtBearerAuthenticationExtension.GetRequestAccessToken(context);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ApiVerificationUnavailableException("no_access_token");
        }

        var tenantId = JwtBearerAuthenticationExtension.GetRequestTenantId(context);
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ApiVerificationUnavailableException("no_tenant");
        }

        using var client = _httpClientFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(method, address) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation(BlocksConstants.BlocksKey, tenantId);
        var idp = context.Request.Headers[BlocksConstants.ThirdPartyIdpHeader].ToString();
        if (!string.IsNullOrWhiteSpace(idp))
        {
            request.Headers.TryAddWithoutValidation(BlocksConstants.ThirdPartyIdpHeader, idp);
        }

        using var response = await HttpService.SendProtocolAsync(client, request, activitySource: null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new ApiVerificationUnavailableException("iam_status");
        }

        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            throw new ApiVerificationUnavailableException(UnexpectedAnswer);
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new ApiVerificationUnavailableException(UnexpectedAnswer);
        }

        return document;
    }
}
