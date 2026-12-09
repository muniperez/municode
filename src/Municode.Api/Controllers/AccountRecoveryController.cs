using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Municode.Api.Auth;
using Municode.Api.Extensions;
using Municode.Common.Contracts;
using Municode.Common.Data;
using Municode.Common.Services;
using static Municode.Api.Controllers.EndpointResults;

namespace Municode.Api.Controllers;

public sealed record RecoveryCodeStatusResponse(bool Configured, DateTimeOffset? CreatedAt);
public sealed record RecoveryCodeResponse(string RecoveryCode);

[ApiController]
[Route("api/account/recovery-code")]
public sealed class AccountRecoveryController(
    AccountRecoveryService recovery,
    BrowserSessionService sessions,
    WorkspaceDbContext db,
    IOptions<KratosOptions> options,
    TimeProvider clock) : ControllerBase
{
    public const int BodyLimit = 8 * 1024;
    /// <summary>Generating a code is as strong as changing the password, so it needs a fresh sign-in.</summary>
    public static readonly TimeSpan FreshSignIn = TimeSpan.FromMinutes(15);
    private static readonly string[] RedeemFields = ["email", "recoveryCode", "password"];

    [Authorize]
    [HttpGet]
    public async Task<IResult> Status(CancellationToken cancellationToken)
    {
        NoStore();
        var session = await CurrentSessionAsync(cancellationToken);
        if (session is null) return Unauthenticated();
        var user = await db.Users.AsNoTracking().Where(x => x.Id == session.UserId)
            .Select(x => new { x.RecoveryCodeHash, x.RecoveryCodeCreatedAt }).SingleAsync(cancellationToken);
        return Results.Ok(new RecoveryCodeStatusResponse(user.RecoveryCodeHash is not null, user.RecoveryCodeCreatedAt));
    }

    [Authorize]
    [HttpPost]
    public async Task<IResult> Generate(CancellationToken cancellationToken)
    {
        NoStore();
        var session = await CurrentSessionAsync(cancellationToken);
        if (session is null) return Unauthenticated();
        if (clock.GetUtcNow() - session.CreatedAt > FreshSignIn)
            return EndpointResults.Problem("reauthentication_required",
                "Sign out and sign in again, then generate a new recovery code within 15 minutes.", 403);
        return Results.Ok(new RecoveryCodeResponse(await recovery.IssueAsync(session.UserId, cancellationToken)));
    }

    [AllowAnonymous]
    [HttpPost("redeem")]
    [EnableRateLimiting(SetupTransportExtensions.AccountRecoveryPolicy)]
    public async Task<IResult> Redeem(CancellationToken cancellationToken)
    {
        NoStore();
        var origin = Request.Headers.Origin;
        if (origin.Count != 1 || !string.Equals(origin.ToString(), options.Value.DashboardOrigin, StringComparison.Ordinal) ||
            !Uri.TryCreate(options.Value.DashboardOrigin, UriKind.Absolute, out var dashboard) ||
            dashboard.Scheme != Uri.UriSchemeHttps)
            return EndpointResults.Problem("csrf_invalid", "Request origin is invalid.", 403);
        if (Request.Headers.ContainsKey("Authorization") || Request.QueryString.HasValue || !Request.HasJsonContentType())
            return Invalid();
        if (Request.ContentLength > BodyLimit) return Invalid();

        Dictionary<string, string> values;
        try
        {
            await using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > BodyLimit) return Invalid();
                buffer.Write(chunk, 0, read);
            }
            using var body = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
            if (body.RootElement.ValueKind != JsonValueKind.Object) return Invalid();
            var properties = body.RootElement.EnumerateObject().ToArray();
            if (properties.Length != RedeemFields.Length ||
                properties.Any(x => !RedeemFields.Contains(x.Name, StringComparer.Ordinal) || x.Value.ValueKind != JsonValueKind.String) ||
                properties.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != RedeemFields.Length)
                return Invalid();
            values = properties.ToDictionary(x => x.Name, x => x.Value.GetString()!, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is JsonException or BadHttpRequestException)
        {
            return Invalid();
        }

        try
        {
            var code = await recovery.RedeemAsync(values["email"], values["recoveryCode"], values["password"], cancellationToken);
            return Results.Ok(new RecoveryCodeResponse(code));
        }
        catch (AccountRecoveryException exception)
        {
            return EndpointResults.Problem(exception.Code, exception.Message, exception.StatusCode);
        }
        catch (BootstrapException)
        {
            // Never forward identity-service details into public diagnostics.
            return EndpointResults.Problem("auth_unavailable", "Identity service is temporarily unavailable.", 503);
        }
    }

    private async Task<Municode.Common.Models.BrowserSession?> CurrentSessionAsync(CancellationToken cancellationToken)
    {
        var principal = RequirePrincipal(HttpContext);
        if (!principal.IsDashboardUser || principal.UserId is null || principal.BrowserSessionId is null) return null;
        var session = await sessions.FindByIdAsync(principal.BrowserSessionId, cancellationToken);
        return session is null || session.UserId != principal.UserId || session.RevokedAt is not null ? null : session;
    }

    private void NoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
    }

    private static IResult Invalid() =>
        EndpointResults.Problem("recovery_request_invalid", "The recovery form is invalid.", 400);

    private static IResult Unauthenticated() =>
        EndpointResults.Problem("unauthenticated", "A browser session is required.", StatusCodes.Status401Unauthorized);
}
