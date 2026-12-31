using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Blocks.Genesis;

/// <summary>The captcha token and MFA values of one request; null when missing.</summary>
internal sealed record ApiVerificationValues(string? CaptchaToken, string? MfaId, string? MfaCode)
{
    /// <summary>
    /// Reads the values: each header wins over its body field, an empty value counts as missing and query values are
    /// never read. The body is read only when a needed header is missing, and the API still reads it byte for byte.
    /// </summary>
    /// <remarks>
    /// Read bodies: a JSON object of at most 1 MB (chunked too; only non-empty strings count), and a form without a file
    /// whose <c>Content-Length</c> is at most 1 MB. Anything else gives the header values only, without an error.
    /// </remarks>
    public static async Task<ApiVerificationValues> ReadAsync(HttpRequest request, bool needCaptcha, bool needMfa, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var values = new ApiVerificationValues(
            needCaptcha ? Clean(request.Headers[ApiVerificationConstants.CaptchaTokenHeader]) : null,
            needMfa ? Clean(request.Headers[ApiVerificationConstants.MfaIdHeader]) : null,
            needMfa ? Clean(request.Headers[ApiVerificationConstants.MfaCodeHeader]) : null);

        var headersComplete = (!needCaptcha || values.CaptchaToken is not null) &&
                              (!needMfa || (values.MfaId is not null && values.MfaCode is not null));
        if (headersComplete)
        {
            return values;
        }

        var body = await ReadBodyFieldsAsync(request, cancellationToken).ConfigureAwait(false);
        if (body is null)
        {
            return values;
        }

        return new ApiVerificationValues(
            needCaptcha ? values.CaptchaToken ?? body.GetValueOrDefault(ApiVerificationConstants.CaptchaTokenField) : null,
            needMfa ? values.MfaId ?? body.GetValueOrDefault(ApiVerificationConstants.MfaIdField) : null,
            needMfa ? values.MfaCode ?? body.GetValueOrDefault(ApiVerificationConstants.MfaCodeField) : null);
    }

    private static async Task<Dictionary<string, string>?> ReadBodyFieldsAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) || !contentType.MediaType.HasValue)
        {
            return null;
        }

        var mediaType = contentType.MediaType.Value;
        if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            return request.ContentLength is > ApiVerificationConstants.MaxBodyBytes
                ? null
                : await ReadJsonAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var isForm = string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(mediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase);
        if (isForm && request.ContentLength is >= 0 and <= ApiVerificationConstants.MaxBodyBytes)
        {
            return await ReadFormAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<Dictionary<string, string>?> ReadJsonAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        // Buffered in memory up to 1 MB; no buffer limit, so a larger body still reaches the API complete.
        request.EnableBuffering(ApiVerificationConstants.MaxBodyBytes);
        try
        {
            var buffer = new byte[ApiVerificationConstants.MaxBodyBytes + 1];
            var length = 0;
            int read;
            while (length < buffer.Length &&
                   (read = await request.Body.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                length += read;
            }

            if (length > ApiVerificationConstants.MaxBodyBytes)
            {
                return null;
            }

            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && IsField(property.Name) &&
                    Clean(property.Value.GetString()) is { } value)
                {
                    fields[property.Name] = value;
                }
            }

            return fields;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    private static async Task<Dictionary<string, string>?> ReadFormAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering(ApiVerificationConstants.MaxBodyBytes);
        try
        {
            var form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            if (form.Files.Count > 0)
            {
                return null;
            }

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in new[] { ApiVerificationConstants.CaptchaTokenField, ApiVerificationConstants.MfaIdField, ApiVerificationConstants.MfaCodeField })
            {
                if (form.TryGetValue(name, out var raw) && raw.Count == 1 && Clean(raw) is { } value)
                {
                    fields[name] = value;
                }
            }

            return fields;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    private static bool IsField(string name) =>
        name is ApiVerificationConstants.CaptchaTokenField or ApiVerificationConstants.MfaIdField or ApiVerificationConstants.MfaCodeField;

    // No value gives an empty string and several are joined with commas.
    private static string? Clean(StringValues value) => Clean(value.ToString());

    private static string? Clean(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
