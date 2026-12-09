using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Municode.Api.Auth;
using Municode.Common.Data;
using Municode.Common.Models;
using Municode.Common.Services;

namespace Municode.Tests;

public sealed class AccountRecoveryApiTests : IAsyncLifetime
{
    private const string Console = "https://console.example.test";
    private const string Email = "owner@example.test";
    private static readonly string IdentityId = Guid.NewGuid().ToString("D");
    private readonly SqliteConnection connection = new($"Data Source=recovery-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
    private readonly BootstrapServiceTests.IdentityStore identities = new();
    private Factory factory = default!;
    private string code = default!;

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        factory = new Factory(connection, identities);
        factory.CreateClient().Dispose();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>();
        await db.Database.MigrateAsync();
        db.Users.Add(new() { Id = "owner", KratosIdentityId = IdentityId, Email = Email });
        await db.SaveChangesAsync();
        code = await scope.ServiceProvider.GetRequiredService<AccountRecoveryService>().IssueAsync("owner");
    }

    public async Task DisposeAsync()
    {
        await factory.DisposeAsync();
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task RedeemRequiresTheDashboardOriginAndAnExactBody()
    {
        using var foreign = Client(origin: "https://evil.example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await Redeem(foreign, code)).StatusCode);
        using var browser = Client();
        var extra = await browser.PostAsJsonAsync("/api/account/recovery-code/redeem",
            new { email = Email, recoveryCode = code, password = "New-synthetic-password", admin = "true" });
        Assert.Equal(HttpStatusCode.BadRequest, extra.StatusCode);
        Assert.Equal(0, identities.PasswordChanges);
    }

    [Fact]
    public async Task RedeemSetsThePasswordAndReturnsOnlyTheReplacementCode()
    {
        using var browser = Client();
        var wrong = await Redeem(browser, AccountRecoveryService.NewCode());
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("recovery_code_invalid", (await wrong.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("error").GetProperty("code").GetString());

        var response = await Redeem(browser, code);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["recoveryCode"], body.EnumerateObject().Select(x => x.Name));
        Assert.NotEqual(code, body.GetProperty("recoveryCode").GetString());
        Assert.Equal(1, identities.PasswordChanges);
        Assert.Equal(HttpStatusCode.BadRequest, (await Redeem(browser, code)).StatusCode);
    }

    [Fact]
    public async Task SignedInUsersRegenerateOnlyWithAFreshSignIn()
    {
        var (cookie, csrf) = await SignInAsync();
        using var browser = Client(cookie, csrf);
        var status = await browser.GetFromJsonAsync<JsonElement>("/api/account/recovery-code");
        Assert.True(status.GetProperty("configured").GetBoolean());
        var fresh = await browser.PostAsync("/api/account/recovery-code", null);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        var next = (await fresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryCode").GetString()!;
        Assert.Equal(HttpStatusCode.BadRequest, (await Redeem(Client(), code)).StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<WorkspaceDbContext>().BrowserSessions
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.CreatedAt, DateTimeOffset.UtcNow.AddMinutes(-16)));
        var stale = await browser.PostAsync("/api/account/recovery-code", null);
        Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Redeem(Client(), next)).StatusCode);

        using var anonymous = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/account/recovery-code", null)).StatusCode);
    }

    private async Task<(string Cookie, string Csrf)> SignInAsync()
    {
        string cookie;
        await using (var scope = factory.Services.CreateAsyncScope())
            cookie = (await scope.ServiceProvider.GetRequiredService<BrowserSessionService>()
                .CreateAsync("owner", IdentityId, Guid.NewGuid().ToString("D"), remembered: false, default)).Cookie;
        using var client = Client(cookie);
        var session = await client.GetFromJsonAsync<JsonElement>("/api/account/session");
        return (cookie, session.GetProperty("csrfToken").GetString()!);
    }

    private static Task<HttpResponseMessage> Redeem(HttpClient client, string recoveryCode) =>
        client.PostAsJsonAsync("/api/account/recovery-code/redeem",
            new { email = Email, recoveryCode, password = "New-synthetic-password" });

    private HttpClient Client(string? cookie = null, string? csrf = null, string origin = Console)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false, BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("Origin", origin);
        if (cookie is not null) client.DefaultRequestHeaders.Add("Cookie", "__Host-municode-session=" + cookie);
        if (csrf is not null) client.DefaultRequestHeaders.Add("X-Municode-CSRF", csrf);
        return client;
    }

    private sealed class Factory(SqliteConnection connection, IBootstrapIdentityStore identities) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development").ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite", ["Database:RunMigrationsOnStartup"] = "false",
                ["ConnectionStrings:Municode"] = connection.ConnectionString, ["Console:BaseUrl"] = Console,
                ["Cors:AllowedOrigins:0"] = Console, ["Kratos:PublicBaseUrl"] = "http://kratos:4433/",
                ["Kratos:DashboardOrigin"] = Console
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IKratosSessionValidator>();
                services.AddSingleton<IKratosSessionValidator>(new ActiveSessions());
                services.RemoveAll<IBootstrapIdentityStore>();
                services.AddSingleton(identities);
            });
        }
    }

    private sealed class ActiveSessions : IKratosSessionValidator
    {
        public Task<bool> IsSessionActiveAsync(string sessionId, string identityId, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task RevokeSessionAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
