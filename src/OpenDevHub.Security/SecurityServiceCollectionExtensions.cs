using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace OpenDevHub.Security;

public static class SecurityServiceCollectionExtensions
{
    public const string LoginRateLimitPolicy = "login";

    public static IServiceCollection AddOpenDevHubSecurity(
        this IServiceCollection services,
        Action<SecurityOptions>? configure = null)
    {
        var opts = new SecurityOptions();
        configure?.Invoke(opts);

        services.Configure<SecurityOptions>(o =>
        {
            o.DataDirectory = opts.DataDirectory;
            o.VaultFileName = opts.VaultFileName;
            o.CookieName = opts.CookieName;
            o.RememberMeLifetime = opts.RememberMeLifetime;
        });

        services.AddSingleton<MasterVaultService>();
        services.AddSingleton<ISecretStore>(sp => sp.GetRequiredService<MasterVaultService>());
        services.AddHttpClient<OAuthDeviceFlowClient>();

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(cookie =>
            {
                cookie.Cookie.Name = opts.CookieName;
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SameSite = SameSiteMode.Lax;
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                cookie.ExpireTimeSpan = opts.RememberMeLifetime;
                cookie.SlidingExpiration = true;
                cookie.LoginPath = "/login";
                cookie.LogoutPath = "/logout";
                cookie.Events.OnRedirectToLogin = ctx =>
                {
                    if (ctx.Request.Path.StartsWithSegments("/api/mobile", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }
                    ctx.Response.Redirect(ctx.RedirectUri);
                    return Task.CompletedTask;
                };
            });

        services.AddAuthorization();

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddFixedWindowLimiter(LoginRateLimitPolicy, o =>
            {
                o.PermitLimit = 10;
                o.Window = TimeSpan.FromMinutes(1);
                o.QueueLimit = 0;
            });
        });

        return services;
    }
}
