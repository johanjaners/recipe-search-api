using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RecipeSearch.Api.Contracts.Requests;
using RecipeSearch.Api.Controllers;
using RecipeSearch.Api.Extensions;
using RecipeSearch.Application.Interfaces;
using RecipeSearch.Domain.Models;

namespace RecipeSearch.Tests.Services;

public class RequestControlsTests
{
    private static Mock<IRecipeSearchService> Search()
    {
        var service = new Mock<IRecipeSearchService>();
        service.Setup(x => x.SearchAsync(It.IsAny<RecipeSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new InterpretedQuery(), Array.Empty<RankedRecipeResult>()));
        return service;
    }

    [Fact]
    public async Task MaximumFieldLengths_AreAccepted()
    {
        var search = Search();
        var controller = new RecipeController(search.Object);
        var request = new RecipeSearchRequest
        {
            Query = new string('q', 500),
            Language = new string('e', 35),
            Ingredients = Enumerable.Repeat(new string('i', 100), 20).ToList()
        };

        var result = await controller.Search(request, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result.Result);
        search.Verify(x => x.SearchAsync(It.IsAny<RecipeSearchQuery>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("query")]
    [InlineData("language")]
    [InlineData("count")]
    [InlineData("ingredient")]
    public async Task OversizedField_IsRejectedBeforeSearch(string field)
    {
        var search = Search();
        var controller = new RecipeController(search.Object);
        var request = new RecipeSearchRequest
        {
            Query = new string('q', field == "query" ? 501 : 1),
            Language = new string('e', field == "language" ? 36 : 2),
            Ingredients = Enumerable.Repeat(new string('i', field == "ingredient" ? 101 : 1),
                field == "count" ? 21 : 1).ToList()
        };

        var result = await controller.Search(request, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        search.Verify(x => x.SearchAsync(It.IsAny<RecipeSearchQuery>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(
        Mock<IRecipeSearchService>? search = null,
        string? trustedProxy = null,
        bool simulateIis = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var values = new Dictionary<string, string?>();
        if (trustedProxy is not null)
        {
            values["ReverseProxy:KnownProxies:0"] = trustedProxy;
        }
        builder.Configuration.AddInMemoryCollection(values);
        builder.Services.AddRequestControls(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(RecipeController).Assembly);
        builder.Services.AddSingleton((search ?? Search()).Object);

        var app = builder.Build();
        if (simulateIis)
        {
            app.UseForwardedHeaders();
        }
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.TryGetValue("X-Test-Peer", out var value))
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(value.ToString());
            }
            await next();
        });
        app.UseRequestControlsForwarding();
        app.UseRouting();
        app.UseRateLimiter();
        app.MapControllers();
        app.MapGet("/rate-test", () => Results.Ok()).RequireRateLimiting("api");
        app.MapGet("/scheme-test", (HttpContext context) => Results.Text(context.Request.Scheme));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        return (app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private static async Task<HttpStatusCode> GetAsync(HttpClient client, string peer, string forwarded)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/rate-test");
        request.Headers.Add("X-Test-Peer", peer);
        request.Headers.Add("X-Forwarded-For", forwarded);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task UntrustedForwardedAddresses_CannotEvadePerClientLimit()
    {
        var (app, client) = await StartAsync(trustedProxy: "192.0.2.1");
        await using var disposableApp = app;
        using (client)
        {
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "192.0.2.2", $"203.0.113.{i + 1}"));
            }
            Assert.Equal(HttpStatusCode.TooManyRequests, await GetAsync(client, "192.0.2.2", "203.0.113.99"));
            Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "192.0.2.3", "203.0.113.99"));
        }
    }

    [Fact]
    public async Task TrustedProxy_SeparatesClients()
    {
        var (app, client) = await StartAsync(trustedProxy: "192.0.2.1");
        await using var disposableApp = app;
        using (client)
        {
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "192.0.2.1", "203.0.113.1"));
            }
            Assert.Equal(HttpStatusCode.TooManyRequests,
                await GetAsync(client, "192.0.2.1", "203.0.113.200, 203.0.113.1"));
            Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "192.0.2.1", "203.0.113.2"));
        }
    }

    [Fact]
    public async Task IisSchemeForwarding_RemainsEnabledWithoutTrustingClientAddresses()
    {
        var (app, client) = await StartAsync(simulateIis: true);
        await using var disposableApp = app;
        using (client)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/scheme-test");
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-For", "203.0.113.1");
            using var response = await client.SendAsync(request);
            Assert.Equal("https", await response.Content.ReadAsStringAsync());

            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "192.0.2.2", $"203.0.113.{i + 1}"));
            }
            Assert.Equal(HttpStatusCode.TooManyRequests, await GetAsync(client, "192.0.2.2", "203.0.113.99"));
        }
    }

    [Theory]
    [InlineData("192.0.2.1", "https")]
    [InlineData("192.0.2.2", "http")]
    public async Task SchemeForwarding_RequiresConfiguredProxy(string peer, string expectedScheme)
    {
        var (app, client) = await StartAsync(trustedProxy: "192.0.2.1");
        await using var disposableApp = app;
        using (client)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/scheme-test");
            request.Headers.Add("X-Test-Peer", peer);
            request.Headers.Add("X-Forwarded-Proto", "https");
            using var response = await client.SendAsync(request);
            Assert.Equal(expectedScheme, await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task BodySizeLimit_IsEnforcedBeforeSearch()
    {
        var search = Search();
        var (app, client) = await StartAsync(search);
        await using var disposableApp = app;
        using (client)
        {
            const string prefix = "{\"query\":\"fish\",\"padding\":\"";
            const string suffix = "\"}";
            var padding = new string('x', 16 * 1024 - prefix.Length - suffix.Length + 1);
            using var content = new StringContent(prefix + padding + suffix, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/api/Recipe/search", content);

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            search.Verify(x => x.SearchAsync(It.IsAny<RecipeSearchQuery>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task BodyAtSizeLimit_IsAccepted()
    {
        var search = Search();
        var (app, client) = await StartAsync(search);
        await using var disposableApp = app;
        using (client)
        {
            const string prefix = "{\"query\":\"fish\",\"padding\":\"";
            const string suffix = "\"}";
            var padding = new string('x', 16 * 1024 - prefix.Length - suffix.Length);
            using var content = new StringContent(prefix + padding + suffix, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/api/Recipe/search", content);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            search.Verify(x => x.SearchAsync(It.IsAny<RecipeSearchQuery>(), It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public void AutomaticForwardedHeaders_AreRejected()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ForwardedHeaders_Enabled"] = "true"
        }).Build();

        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRequestControls(configuration));
    }
}
