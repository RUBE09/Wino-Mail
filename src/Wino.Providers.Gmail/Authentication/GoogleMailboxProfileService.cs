#nullable enable
using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using Wino.Authentication;
using Wino.Core.Domain.Interfaces;

namespace Wino.Providers.Gmail.Authentication;

public sealed class GoogleMailboxProfileService : IGoogleMailboxProfileService
{
    private const string UserInfoUrl = "https://openidconnect.googleapis.com/v1/userinfo";
    private const string GmailProfileUrl = "https://gmail.googleapis.com/gmail/v1/users/me/profile";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly ILogger Logger = Log.ForContext<GoogleMailboxProfileService>();

    private readonly HttpClient _httpClient;

    public GoogleMailboxProfileService() : this(new HttpClient(SystemHttpProxy.CreateHandler(), disposeHandler: true))
    {
    }

    public GoogleMailboxProfileService(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    public async Task<string?> GetMailboxAddressAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return null;

        var address = await TryGetEmailAsync(
            "Google userinfo",
            UserInfoUrl,
            accessToken,
            GoogleUserInfoJsonContext.Default.GoogleUserInfoResponse,
            response => response.Email,
            cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(address))
            return address.Trim();

        address = await TryGetEmailAsync(
            "Gmail profile",
            GmailProfileUrl,
            accessToken,
            GmailProfileJsonContext.Default.GmailProfileResponse,
            response => response.EmailAddress,
            cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(address) ? null : address.Trim();
    }

    private async Task<string?> TryGetEmailAsync<TResponse>(
        string source,
        string url,
        string accessToken,
        JsonTypeInfo<TResponse> responseType,
        Func<TResponse, string?> emailSelector,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await _httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Logger.Information("The {Source} request answered {StatusCode}.", source, (int)response.StatusCode);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var document = await JsonSerializer
                .DeserializeAsync(stream, responseType, timeout.Token)
                .ConfigureAwait(false);

            return document is null ? null : emailSelector(document);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Information("The {Source} request did not complete ({ErrorType}).", source, ex.GetType().Name);
            return null;
        }
    }
}

internal sealed class GoogleUserInfoResponse
{
    [JsonPropertyName("email")]
    public string? Email { get; set; }
}

internal sealed class GmailProfileResponse
{
    [JsonPropertyName("emailAddress")]
    public string? EmailAddress { get; set; }
}

[JsonSerializable(typeof(GoogleUserInfoResponse))]
internal partial class GoogleUserInfoJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(GmailProfileResponse))]
internal partial class GmailProfileJsonContext : JsonSerializerContext;
