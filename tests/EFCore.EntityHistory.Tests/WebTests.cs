using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EFCore.EntityHistory.Tests;

/// <summary>The actor in a web application, set up as the README says.</summary>
public class WebTests(Database database) : DatabaseTest(database)
{
    [Fact]
    public async Task The_middleware_of_the_README_names_a_user_of_a_scheme_that_is_not_the_default()
    {
        await using var app = await StartAsync(services => services.AddEntityHistory<ShopContext>(), app =>
        {
            app.UseAuthentication();
            app.UseAuthorization();

            // Copied from the README.
            app.Use((http, next) =>
            {
                if (http.User.Identity?.Name is { } name)
                {
                    http.RequestServices.GetRequiredService<UnitOfWork>().Actor = name;
                }

                return next(http);
            });
            // End of the copy.
        });

        var card = Guid.NewGuid();
        await SaveCardAsync(app, card, user: "Ann");

        Assert.Equal("Ann", (await LastLogOfAsync(card)).Actor);
    }

    [Fact]
    public async Task The_registration_of_the_README_names_a_user_of_a_scheme_that_is_not_the_default()
    {
        await using var app = await StartAsync(
            services =>
            {
                // Copied from the README.
                services.AddHttpContextAccessor();
                services.AddEntityHistory<ShopContext>(options =>
                    options.Actor = services => services.GetRequiredService<IHttpContextAccessor>().HttpContext?.User.Identity?.Name);
                // End of the copy.
            },
            app =>
            {
                app.UseAuthentication();
                app.UseAuthorization();
            });

        var card = Guid.NewGuid();
        await SaveCardAsync(app, card, user: "Ann");

        Assert.Equal("Ann", (await LastLogOfAsync(card)).Actor);
    }

    /// <summary>
    /// An application with two ways to sign in. The endpoint only takes the second one, which isn't the default, so the
    /// user is known when the request is authorized and not earlier.
    /// </summary>
    private async Task<WebApplication> StartAsync(Action<IServiceCollection> addEntityHistory, Action<WebApplication> useMiddleware)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<ShopContext>(o => o.UseSqlServer(Database.ConnectionString));
        addEntityHistory(builder.Services);
        builder.Services.AddAuthentication("First")
            .AddScheme<AuthenticationSchemeOptions, HeaderHandler>("First", null)
            .AddScheme<AuthenticationSchemeOptions, HeaderHandler>("Second", null);
        builder.Services.AddAuthorization(o =>
            o.AddPolicy("Second only", policy => policy.AddAuthenticationSchemes("Second").RequireAuthenticatedUser()));

        var app = builder.Build();
        useMiddleware(app);
        app.MapPost("/cards/{id}", async (Guid id, ShopContext context) =>
        {
            context.Add(new GiftCard { Id = id });
            await context.SaveChangesAsync();
        }).RequireAuthorization("Second only");

        await app.StartAsync();
        return app;
    }

    private static async Task SaveCardAsync(WebApplication app, Guid card, string user)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/cards/{card}");
        request.Headers.Add("Second-User", user);
        using var response = await app.GetTestClient().SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Signs in the user that the header named after the scheme gives, like <c>Second-User: Ann</c>.</summary>
    private sealed class HeaderHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[$"{Scheme.Name}-User"].FirstOrDefault() is not { } name)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
