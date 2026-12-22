using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace LRN.ReportsApi.Security;

/// <summary>
/// Lets ASP.NET Core authorization sit behind the JWT gate in Program.cs (HIPAA checklist API-03).
///
/// <para>
/// The gate validates the token and sets <see cref="HttpContext.User"/>. This scheme adds no second
/// validation: it reports that user to the authorization middleware and answers its challenge (401)
/// and forbid (403) in the API's JSON shape. With a fallback policy requiring an authenticated user,
/// every endpoint is closed unless it is marked <c>[AllowAnonymous]</c> - a second, declarative layer
/// behind the gate's path allow-list.
/// </para>
/// </summary>
public sealed class LrnGateAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "LRNGate";

    public LrnGateAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var user = Context.User;
        return Task.FromResult(user?.Identity?.IsAuthenticated == true
            ? AuthenticateResult.Success(new AuthenticationTicket(user, SchemeName))
            : AuthenticateResult.NoResult());
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        await Response.WriteAsJsonAsync(new { message = "Unauthorized. Sign in through LRN Metrics and try again." });
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await Response.WriteAsJsonAsync(new { message = "You do not have access to this resource." });
    }
}
