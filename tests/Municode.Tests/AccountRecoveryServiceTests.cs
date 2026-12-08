using Microsoft.EntityFrameworkCore;
using Municode.Common.Contracts;
using Municode.Common.Models;
using Municode.Common.Services;

namespace Municode.Tests;

public sealed class AccountRecoveryServiceTests
{
    private const string Installation = "installation-test";
    private const string Operation = "operation-test";
    private const string Email = "operator@example.test";

    private static async Task<(BootstrapServiceTests.Fixture Fixture, AccountRecoveryService Recovery, string Code)> SetupAsync()
    {
        var fixture = await BootstrapServiceTests.Fixture.CreateAsync();
        var output = new BootstrapServiceTests.TokenOutput();
        await fixture.Service.PrepareAsync(Installation, Operation, output);
        var result = await fixture.Service.CompleteBrowserAsync(Installation,
            new CompleteSetupRequest(output.Token!, Email, "Synthetic-password-123!", null, "operator", null));
        return (fixture, new AccountRecoveryService(fixture.Db, fixture.Identities, fixture.Clock), result.RecoveryCode!);
    }

    [Fact]
    public async Task BrowserSetupIssuesACodeAndStoresOnlyItsHash()
    {
        var (fixture, _, code) = await SetupAsync();
        await using var _fixture = fixture;
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{5}(-[0-9A-HJKMNP-TV-Z]{5}){3}$", code);
        var user = await fixture.Db.Users.AsNoTracking().SingleAsync();
        Assert.Equal(AccountRecoveryService.Hash(code), user.RecoveryCodeHash);
        Assert.NotEqual(code, user.RecoveryCodeHash);
        Assert.Equal(fixture.Clock.Now, user.RecoveryCodeCreatedAt);
    }

    [Fact]
    public async Task HostSetupNeverIssuesACode()
    {
        await using var fixture = await BootstrapServiceTests.Fixture.CreateAsync();
        var output = new BootstrapServiceTests.TokenOutput();
        await fixture.Service.PrepareAsync(Installation, Operation, output);
        var result = await fixture.Service.CompleteHostAsync(Installation, Operation,
            new CompleteSetupRequest(output.Token!, Email, "Synthetic-password-123!", null, "operator", null));
        Assert.Null(result.RecoveryCode);
        Assert.Null((await fixture.Db.Users.AsNoTracking().SingleAsync()).RecoveryCodeHash);
    }

    [Fact]
    public async Task RedeemingResetsThePasswordRevokesSessionsAndRotatesTheCode()
    {
        var (fixture, recovery, code) = await SetupAsync();
        await using var _fixture = fixture;
        var userId = (await fixture.Db.Users.AsNoTracking().SingleAsync()).Id;
        fixture.Db.BrowserSessions.Add(new BrowserSession
        {
            Id = "bs_one", UserId = userId, KratosIdentityId = "kratos", KratosSessionId = "kratos-session",
            TokenHash = "token", CsrfTokenHash = "csrf", CreatedAt = fixture.Clock.Now, LastSeenAt = fixture.Clock.Now,
            ExpiresAt = fixture.Clock.Now.AddDays(1), IdleExpiresAt = fixture.Clock.Now.AddDays(1), RenewedAt = fixture.Clock.Now
        });
        await fixture.Db.SaveChangesAsync();

        // Case, spacing, and Crockford look-alikes are normalized.
        var typed = " " + code.ToLowerInvariant().Replace('0', 'o').Replace("-", " ") + " ";
        var replacement = await recovery.RedeemAsync("Operator@Example.TEST", typed, "New-synthetic-password");

        Assert.NotEqual(code, replacement);
        Assert.Equal(1, fixture.Identities.PasswordChanges);
        Assert.Equal(2, fixture.Identities.Revocations);
        Assert.NotNull((await fixture.Db.BrowserSessions.AsNoTracking().SingleAsync()).RevokedAt);
        Assert.Equal(AccountRecoveryService.Hash(replacement), (await fixture.Db.Users.AsNoTracking().SingleAsync()).RecoveryCodeHash);
        var reused = await Assert.ThrowsAsync<AccountRecoveryException>(() =>
            recovery.RedeemAsync(Email, code, "Another-synthetic-password"));
        Assert.Equal("recovery_code_invalid", reused.Code);
        await recovery.RedeemAsync(Email, replacement, "Another-synthetic-password");
        Assert.Equal(2, fixture.Identities.PasswordChanges);
    }

    [Fact]
    public async Task UnknownEmailsAndWrongCodesFailTheSameWay()
    {
        var (fixture, recovery, code) = await SetupAsync();
        await using var _fixture = fixture;
        var wrongCode = await Assert.ThrowsAsync<AccountRecoveryException>(() =>
            recovery.RedeemAsync(Email, AccountRecoveryService.NewCode(), "New-synthetic-password"));
        var unknown = await Assert.ThrowsAsync<AccountRecoveryException>(() =>
            recovery.RedeemAsync("someone@example.test", code, "New-synthetic-password"));
        var malformed = await Assert.ThrowsAsync<AccountRecoveryException>(() =>
            recovery.RedeemAsync(Email, "not-a-code!", "New-synthetic-password"));
        Assert.All(new[] { wrongCode, unknown, malformed }, error =>
            Assert.Equal((wrongCode.Code, wrongCode.Message, 400), (error.Code, error.Message, error.StatusCode)));
        var shortPassword = await Assert.ThrowsAsync<AccountRecoveryException>(() => recovery.RedeemAsync(Email, code, "short"));
        Assert.Equal("recovery_password_invalid", shortPassword.Code);
        Assert.Equal(0, fixture.Identities.PasswordChanges);
    }

    [Fact]
    public async Task IdentityFailureKeepsTheSavedCodeUsable()
    {
        var (fixture, recovery, code) = await SetupAsync();
        await using var _fixture = fixture;
        fixture.Identities.FailPasswordChange = true;
        await Assert.ThrowsAsync<BootstrapException>(() => recovery.RedeemAsync(Email, code, "New-synthetic-password"));
        Assert.Equal(AccountRecoveryService.Hash(code), (await fixture.Db.Users.AsNoTracking().SingleAsync()).RecoveryCodeHash);
        fixture.Identities.FailPasswordChange = false;
        await recovery.RedeemAsync(Email, code, "New-synthetic-password");
        Assert.Equal(1, fixture.Identities.PasswordChanges);
    }

    [Fact]
    public async Task IssuingReplacesThePreviousCode()
    {
        var (fixture, recovery, code) = await SetupAsync();
        await using var _fixture = fixture;
        var userId = (await fixture.Db.Users.AsNoTracking().SingleAsync()).Id;
        var next = await recovery.IssueAsync(userId);
        await Assert.ThrowsAsync<AccountRecoveryException>(() => recovery.RedeemAsync(Email, code, "New-synthetic-password"));
        await recovery.RedeemAsync(Email, next, "New-synthetic-password");
    }
}
