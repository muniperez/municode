using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Municode.Api.Controllers;
using Municode.Common.Contracts;
using Municode.Common.Data;
using Municode.Common.Models;
using Municode.Common.Services;

namespace Municode.Tests;

public sealed class OrganizationCreationTests
{
    [Fact]
    public async Task DerivedAndExplicitSlugsPreserveCompatibilityAndResolveCollisions()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = fixture.CreateDb();
        var controller = Controller();
        Assert.Equal("example", Created(await Create(controller, db, new("Example"))).Slug);
        Assert.Equal("example-2", Created(await Create(controller, db, new("Example"))).Slug);
        Assert.Equal("custom_slug", Created(await Create(controller, db, new("Different", "custom_slug"))).Slug);
        Assert.IsType<Conflict<ErrorResponse>>(await Create(controller, db, new("Another", "custom_slug")));
        Assert.IsType<BadRequest<ErrorResponse>>(await Create(controller, db, new("Invalid", "BAD slug")));
        Assert.Equal(new[] { "custom_slug", "example", "example-2" },
            await db.Organizations.OrderBy(x => x.Slug).Select(x => x.Slug).ToArrayAsync());
    }

    [Fact]
    public async Task OverlappingRequestsRetryARealSlugUniquenessViolation()
    {
        await using var fixture = await Fixture.CreateAsync();
        var blocker = new PauseFirstSave();
        await using var firstDb = fixture.CreateDb(blocker);
        await using var secondDb = fixture.CreateDb();
        var first = Create(Controller(), firstDb, new("Same Name"));
        await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        IResult second;
        try
        {
            second = await Create(Controller(), secondDb, new("Same Name"));
        }

        finally
        {
            blocker.Release.TrySetResult();
        }

        Assert.Equal("same-name", Created(second).Slug);
        Assert.Equal("same-name-2", Created(await first).Slug);
        Assert.Equal(2, blocker.SaveCount);
        await using var observer = fixture.CreateDb();
        Assert.Equal(2, await observer.Organizations.CountAsync());
        Assert.Equal(2, await observer.OrganizationMembers.CountAsync());
    }

    [Fact]
    public async Task OverlappingExplicitSlugRequestReturnsConflict()
    {
        await using var fixture = await Fixture.CreateAsync();
        var blocker = new PauseFirstSave();
        await using var firstDb = fixture.CreateDb(blocker);
        await using var secondDb = fixture.CreateDb();
        var first = Create(Controller(), firstDb, new("First", "explicit_slug"));
        await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            Assert.Equal("explicit_slug", Created(await Create(Controller(), secondDb, new("Second", "explicit_slug"))).Slug);
        }
        finally
        {
            blocker.Release.TrySetResult();
        }
        Assert.IsType<Conflict<ErrorResponse>>(await first);
        Assert.Equal(1, blocker.SaveCount);
    }

    [Fact]
    public void PostgreSqlRetryRequiresTheOrganizationsSlugUniqueIndex()
    {
        static DbUpdateException Failure(string table, string constraint, string code = PostgresErrorCodes.UniqueViolation) =>
            new("Database update failed", new PostgresException("synthetic", "ERROR", "ERROR", code,
                tableName: table, constraintName: constraint));
        Assert.True(OrganizationsController.IsSlugUniqueViolation(Failure("organizations", "IX_organizations_slug")));
        Assert.False(OrganizationsController.IsSlugUniqueViolation(Failure("organizations", "PK_organizations")));
        Assert.False(OrganizationsController.IsSlugUniqueViolation(Failure("other", "IX_organizations_slug")));
        Assert.False(OrganizationsController.IsSlugUniqueViolation(Failure("organizations", "IX_organizations_slug", "23503")));
    }

    [Fact]
    public async Task UnrelatedForeignKeyViolationPropagatesWithoutRetryOrSlugConflict()
    {
        await using var fixture = await Fixture.CreateAsync();
        var counter = new CountSaves();
        await using var db = fixture.CreateDb(counter);
        var error = await Assert.ThrowsAsync<DbUpdateException>(
            () => Create(Controller("missing-user"), db, new("Example")));
        Assert.Equal(787, Assert.IsType<SqliteException>(error.InnerException).SqliteExtendedErrorCode);
        Assert.Equal(1, counter.SaveCount);
    }

    private static Task<IResult> Create(OrganizationsController controller, WorkspaceDbContext db, CreateOrganizationRequest request) =>
        controller.CreateOrganization(request, db, new IdGenerator(), TimeProvider.System, CancellationToken.None);

    private static OrganizationResponse Created(IResult result) =>
        Assert.IsType<Created<OrganizationResponse>>(result).Value!;

    private static OrganizationsController Controller(string userId = "user") => new()
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("auth_kind", "browser_session"), new Claim(ClaimTypes.NameIdentifier, userId)], "test"))
            }
        }
    };

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection anchor = new($"Data Source=organizations-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False;Foreign Keys=True");

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            await fixture.anchor.OpenAsync();
            await using var db = fixture.CreateDb();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new User { Id = "user", KratosIdentityId = "identity", Email = "user@example.test" });
            await db.SaveChangesAsync();
            return fixture;
        }

        public WorkspaceDbContext CreateDb(params IInterceptor[] interceptors) => new(
            new DbContextOptionsBuilder<WorkspaceDbContext>()
                .UseSqlite(anchor.ConnectionString)
                .AddInterceptors(interceptors)
                .Options);

        public ValueTask DisposeAsync() => anchor.DisposeAsync();
    }

    private class CountSaves : SaveChangesInterceptor
    {
        public int SaveCount { get; protected set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            SaveCount++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class PauseFirstSave : CountSaves
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            SaveCount++;
            if (SaveCount == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
