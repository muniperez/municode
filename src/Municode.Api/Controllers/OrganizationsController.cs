using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Municode.Api.Auth;
using Municode.Common.Data;
using Municode.Common.Contracts;
using Municode.Common.Models;
using Municode.Api.Providers;
using Municode.Api.Services;
using Municode.Common.Services;
using Municode.Common.Validation;
using static Municode.Api.Controllers.EndpointResults;

namespace Municode.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/[controller]")]
public sealed class OrganizationsController : ControllerBase
{
    [HttpGet]
    public async Task<IResult> ListOrganizations([FromServices] WorkspaceDbContext db, CancellationToken cancellationToken)
    {
        var principal = RequirePrincipal(HttpContext);
        if (!principal.IsDashboardUser || principal.UserId is null)
        {
            return EndpointResults.Forbidden();
        }

        var organizations = await db.OrganizationMembers
            .Include(x => x.Organization)
            .Where(x => x.UserId == principal.UserId)
            .Select(x => x.Organization.ToResponse())
            .ToListAsync(cancellationToken);

        return Results.Ok(organizations);
    }

    [HttpPost]
    public async Task<IResult> CreateOrganization([FromBody] CreateOrganizationRequest request, [FromServices] WorkspaceDbContext db, [FromServices] IIdGenerator ids, [FromServices] TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var principal = RequirePrincipal(HttpContext);
        if (!principal.IsDashboardUser || principal.UserId is null)
        {
            return EndpointResults.Forbidden();
        }

        var validation = ControlPlaneValidation.ValidateOrganization(request);
        if (!validation.IsValid)
        {
            return EndpointResults.ValidationProblem("Organization request is invalid.", validation);
        }

        string slug;
        try
        {
            slug = await OrganizationSlug.ResolveAsync(db, request.Name, request.Slug, cancellationToken);
        }
        catch (OrganizationSlugTakenException)
        {
            return EndpointResults.Conflict("organization_slug_taken", "Organization slug is already taken.");
        }

        var now = timeProvider.GetUtcNow();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var organization = new Organization
            {
                Id = ids.NewId("org"),
                Name = request.Name,
                Slug = slug,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Organizations.Add(organization);
            db.OrganizationMembers.Add(new OrganizationMember
            {
                Id = ids.NewId("mem"),
                OrganizationId = organization.Id,
                UserId = principal.UserId,
                Role = OrganizationRole.Owner,
                CreatedAt = now,
                UpdatedAt = now
            });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return Results.Created($"/api/organizations/{organization.Id}", organization.ToResponse());
            }
            catch (DbUpdateException exception) when (IsSlugUniqueViolation(exception))
            {
                db.ChangeTracker.Clear();
                if (!string.IsNullOrWhiteSpace(request.Slug) || attempt == 99)
                    return EndpointResults.Conflict("organization_slug_taken", "Organization slug is already taken.");
                try
                {
                    slug = await OrganizationSlug.ResolveAsync(db, request.Name, null, cancellationToken);
                }
                catch (OrganizationSlugTakenException)
                {
                    return EndpointResults.Conflict("organization_slug_taken", "An organization slug could not be allocated.");
                }
            }
        }
        return EndpointResults.Conflict("organization_slug_taken", "An organization slug could not be allocated.");
    }

    internal static bool IsSlugUniqueViolation(DbUpdateException exception) =>
        exception.InnerException switch
        {
            SqliteException sqlite => sqlite.SqliteExtendedErrorCode == 2067 &&
                sqlite.Message.Contains("'UNIQUE constraint failed: organizations.slug'", StringComparison.Ordinal),
            PostgresException postgres => postgres.SqlState == PostgresErrorCodes.UniqueViolation &&
                postgres.TableName == "organizations" && postgres.ConstraintName == "IX_organizations_slug",
            _ => false
        };

    [HttpGet("{organizationId}")]
    public async Task<IResult> GetOrganization([FromRoute] string organizationId, [FromServices] WorkspaceDbContext db, [FromServices] ControlPlaneAuthorization authorization, CancellationToken cancellationToken)
    {
        var principal = RequirePrincipal(HttpContext);
        if (!await authorization.CanAccessOrganizationAsync(principal.ToActorIdentity(), organizationId, OrganizationAction.ReadWorkspaces, cancellationToken))
        {
            return EndpointResults.Forbidden();
        }

        var organization = await db.Organizations.SingleOrDefaultAsync(x => x.Id == organizationId, cancellationToken);
        return organization is null ? EndpointResults.NotFound("organization_not_found", "Organization was not found.") : Results.Ok(organization.ToResponse());
    }
}
