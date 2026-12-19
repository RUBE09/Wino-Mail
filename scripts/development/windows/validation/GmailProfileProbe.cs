#:project ../../../../src/Wino.Providers.Gmail/Wino.Providers.Gmail.csproj
#:property TargetFramework=net11.0

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Wino.Providers.Gmail.Authentication;

static class Program
{
    static void Check(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException($"FAIL: {name}");
        Console.WriteLine($"PASS: {name}");
    }

    static async Task Main()
    {
        var primaryHandler = new ProbeHandler(
            "{\"email\":\"primary@example.com\"}",
            HttpStatusCode.OK,
            HttpStatusCode.OK,
            "{\"emailAddress\":\"fallback@example.com\"}");
        var primaryService = new GoogleMailboxProfileService(new HttpClient(primaryHandler));
        var primary = await primaryService.GetMailboxAddressAsync("test-token");
        Check(primary == "primary@example.com", "userinfo success keeps primary path");
        Check(primaryHandler.RequestedUrls.Count == 1, "Gmail profile not called after userinfo success");

        var fallbackHandler = new ProbeHandler(
            null,
            HttpStatusCode.OK,
            HttpStatusCode.OK,
            "{\"emailAddress\":\"fallback@example.com\"}");
        var fallbackService = new GoogleMailboxProfileService(new HttpClient(fallbackHandler));
        var fallback = await fallbackService.GetMailboxAddressAsync("test-token");
        Check(fallback == "fallback@example.com", "Gmail profile returns address after userinfo timeout");
        Check(fallbackHandler.RequestedUrls.Count == 2, "both profile endpoints were attempted");

        var deniedHandler = new ProbeHandler(
            "{\"error\":\"userinfo denied\"}",
            HttpStatusCode.Forbidden,
            HttpStatusCode.OK,
            "{\"emailAddress\":\"fallback@example.com\"}");
        var deniedService = new GoogleMailboxProfileService(new HttpClient(deniedHandler));
        var denied = await deniedService.GetMailboxAddressAsync("test-token");
        Check(denied == "fallback@example.com", "Gmail profile handles non-success userinfo response");

        var missingHandler = new ProbeHandler(
            "{\"error\":\"userinfo invalid\"}",
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Unauthorized,
            "{\"error\":\"invalid\"}");
        var missingService = new GoogleMailboxProfileService(new HttpClient(missingHandler));
        var missing = await missingService.GetMailboxAddressAsync("test-token");
        Check(missing is null, "no address when both profile endpoints fail");
    }
}

sealed class ProbeHandler(string? userInfoJson, HttpStatusCode userInfoStatus, HttpStatusCode gmailStatus, string gmailJson) : HttpMessageHandler
{
    public List<string> RequestedUrls { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        RequestedUrls.Add(url);

        if (url.Contains("openidconnect.googleapis.com", StringComparison.Ordinal))
        {
            if (userInfoJson is null)
                throw new TaskCanceledException("simulated userinfo timeout");

            return Task.FromResult(new HttpResponseMessage(userInfoStatus)
            {
                Content = new StringContent(userInfoJson)
            });
        }

        if (url.Contains("gmail.googleapis.com", StringComparison.Ordinal))
        {
            return Task.FromResult(new HttpResponseMessage(gmailStatus)
            {
                Content = new StringContent(gmailJson)
            });
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
