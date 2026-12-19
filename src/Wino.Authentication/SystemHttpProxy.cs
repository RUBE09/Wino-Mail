using System;
using System.Net;
using System.Net.Http;

namespace Wino.Authentication;

/// <summary>
/// Applies the Windows user's system proxy to the HTTP clients used by authenticated providers.
/// Packaged apps do not reliably pick up the user's proxy configuration through the default handler.
/// </summary>
public static class SystemHttpProxy
{
    public static HttpClientHandler CreateHandler(bool allowAutoRedirect = true)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = allowAutoRedirect
        };

        Apply(handler);
        return handler;
    }

    public static void Apply(HttpClientHandler handler)
    {
        if (!OperatingSystem.IsWindows())
            return;

        handler.UseProxy = true;
        handler.Proxy = WebRequest.GetSystemWebProxy();
    }

    public static void UseForDefaultHttpClients()
    {
        if (OperatingSystem.IsWindows())
            HttpClient.DefaultProxy = WebRequest.GetSystemWebProxy();
    }
}
