using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;

namespace RecipeSearch.Api.Extensions;

public static class RequestControlsExtensions
{
    public static IServiceCollection AddRequestControls(this IServiceCollection services, IConfiguration configuration)
    {
        if (string.Equals(configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Disable automatic forwarded headers and configure explicit trusted proxies.");
        }

        var knownProxies = configuration.GetSection("ReverseProxy:KnownProxies").GetChildren()
            .Select(entry => IPAddress.TryParse(entry.Value, out var address)
                ? address
                : throw new InvalidOperationException("ReverseProxy:KnownProxies must contain valid IP addresses."))
            .ToArray();

        // Preserve IIS scheme forwarding without implicitly trusting forwarded client IPs.
        services.PostConfigure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
        });

        var clientForwarding = new ForwardedHeadersOptions
        {
            ForwardedHeaders = knownProxies.Length == 0
                ? ForwardedHeaders.None
                : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };
        clientForwarding.KnownProxies.Clear();
        clientForwarding.KnownIPNetworks.Clear();
        foreach (var address in knownProxies)
        {
            clientForwarding.KnownProxies.Add(address);
        }
        services.AddSingleton(clientForwarding);

        services.AddRateLimiter(options =>
        {
            options.AddPolicy("api", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        });

        return services;
    }

    public static IApplicationBuilder UseRequestControlsForwarding(this IApplicationBuilder app) =>
        app.UseForwardedHeaders(app.ApplicationServices.GetRequiredService<ForwardedHeadersOptions>());
}
