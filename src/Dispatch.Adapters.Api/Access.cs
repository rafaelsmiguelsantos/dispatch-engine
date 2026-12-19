using System.Globalization;
using System.Security.Claims;
using Dispatch.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Dispatch.Adapters.Api;

/// <summary>
/// Who can do what. The identity always comes from the token, never from the request: "sub" is the store's
/// name or the courier's number, and "role" says which of the two it is.
/// </summary>
public static class Access
{
    /// <summary>Sends orders and cancels its own.</summary>
    public const string Store = "store";

    /// <summary>Reports positions and answers offers, only for themselves.</summary>
    public const string Courier = "courier";

    internal static void AddAccess(this IServiceCollection services)
    {
        // Issuers and keys come from the standard section, Authentication:Schemes:Bearer. With none
        // configured no token is valid, so forgetting it closes the API instead of opening it.
        services.AddAuthentication().AddJwtBearer(options =>
        {
            options.MapInboundClaims = false; // "sub" and "role" keep the names they have in the token
            options.TokenValidationParameters.NameClaimType = "sub";
            options.TokenValidationParameters.RoleClaimType = "role";
        });
        services.AddAuthorizationBuilder()
            .AddPolicy(Store, policy => policy.RequireRole(Store).RequireAssertion(
                context => !string.IsNullOrWhiteSpace(context.User.Identity?.Name)))
            .AddPolicy(Courier, policy => policy.RequireRole(Courier).RequireAssertion(
                context => TryGetCourier(context.User, out _)))

            // For any endpoint that forgets to say who can call it.
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
    }

    /// <summary>Only after the courier policy, which guarantees the number.</summary>
    internal static CourierId Id(this ClaimsPrincipal courier) =>
        TryGetCourier(courier, out CourierId id) ? id : throw new InvalidOperationException("The token has no courier number.");

    private static bool TryGetCourier(ClaimsPrincipal user, out CourierId id)
    {
        bool valid = long.TryParse(user.Identity?.Name, NumberStyles.None, CultureInfo.InvariantCulture, out long number);
        id = new CourierId(number);
        return valid;
    }
}
