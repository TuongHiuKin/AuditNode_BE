using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace AuditNode.API.IntegrationTests.Fixtures;

/// <summary>
/// TestServer has no transport, so it leaves the source address empty. Forwarded-header trust is
/// decided from that address, so the tests must supply one before the API pipeline runs.
/// </summary>
internal sealed class RemoteAddressStartupFilter(string address) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, following) =>
        {
            // Per-request override, so one host can stand in for several callers.
            var source = context.Request.Headers.TryGetValue("X-Test-Remote-Ip", out var value)
                ? value.ToString()
                : address;
            if (System.Net.IPAddress.TryParse(source, out var parsed))
                context.Connection.RemoteIpAddress = parsed;

            await following();
        });
        next(app);
    };
}
