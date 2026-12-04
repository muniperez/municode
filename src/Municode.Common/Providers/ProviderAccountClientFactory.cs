using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Municode.Common.Data;
using Municode.Common.Models;
using Municode.Common.Providers.DigitalOcean;
using Municode.Common.Providers.Hetzner;
using Municode.Common.Providers.Vultr;
using Municode.Common.Services;

namespace Municode.Common.Providers;

// A new adapter instance captures one credential generation. Authorization is added
// per request by the adapters, never to shared transport default headers.
public class ProviderAccountClientFactory(
    WorkspaceDbContext db, ISecretStore secrets, IHttpClientFactory http,
    IOptions<HetznerOptions> hetzner, IOptions<DigitalOceanOptions> digitalOcean,
    IOptions<VultrOptions> vultr)
{
    public const string HttpClientName = "provider-accounts";

    public virtual async Task<IDevelopmentWorkspaceProvider> CreateAsync(string organizationId, string providerAccountId,
        CancellationToken ct, bool allowDisabled = true)
    {
        var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == providerAccountId && x.OrganizationId == organizationId, ct)
            ?? throw new ProviderCatalogException("provider_not_found", "Provider account was not found in this organization.");
        if (!allowDisabled && !account.Enabled)
            throw new ProviderCatalogException("provider_disabled", "This provider account is disabled for new allocation.");
        if (account.CredentialStoreProvider != OpenBaoSecretStore.ProviderName || string.IsNullOrWhiteSpace(account.CredentialPath))
            throw new SecretStoreUnavailableException("Provider account credentials are unavailable.");
        var credential = await secrets.GetAsync(new StoredSecretReference(account.CredentialStoreProvider,
            account.CredentialPath, account.CredentialVersion), ct);
        if (string.IsNullOrWhiteSpace(credential)) throw new SecretStoreUnavailableException("Provider account credentials are empty.");
        return CreateCandidate(account, credential);
    }

    public virtual IDevelopmentWorkspaceProvider CreateCandidate(ProviderAccount account, string credential)
    {
        if (account.ProviderType == CloudProvider.Hetzner && hetzner.Value.SimulatorOnly
            && !string.Equals(credential, HetznerOptions.SimulatorCredential, StringComparison.Ordinal))
            throw new ProviderCatalogException("provider_credential_invalid",
                "This installation routes Hetzner to a test-only simulator and accepts only the synthetic simulator credential.");
        var client = http.CreateClient(HttpClientName);
        return account.ProviderType switch
        {
            CloudProvider.Hetzner => new HetznerClient(client, new HetznerOptions
                { ApiToken = credential, BaseUrl = hetzner.Value.BaseUrl, SimulatorOnly = hetzner.Value.SimulatorOnly }),
            CloudProvider.DigitalOcean => new DigitalOceanClient(client, new DigitalOceanOptions
                { ApiToken = credential, BaseUrl = digitalOcean.Value.BaseUrl, ProjectId = account.ProjectId }),
            CloudProvider.Vultr => new VultrClient(client, new VultrOptions
                { ApiKey = credential, BaseUrl = vultr.Value.BaseUrl, DefaultOsId = account.DefaultOsId }),
            _ => throw new ProviderCatalogException("provider_type_unsupported", "This workspace provider type is not supported.")
        };
    }
}

public static class ProviderEndpointOptionsRegistration
{
    // Binds provider options and fails host startup when an endpoint violates the provider endpoint guard.
    public static IServiceCollection AddProviderEndpointOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<HetznerOptions>().Bind(configuration.GetSection("Providers:Hetzner")).ValidateOnStart();
        services.AddOptions<DigitalOceanOptions>().Bind(configuration.GetSection("Providers:DigitalOcean")).ValidateOnStart();
        services.AddOptions<VultrOptions>().Bind(configuration.GetSection("Providers:Vultr")).ValidateOnStart();
        services.AddSingleton<IValidateOptions<HetznerOptions>>(new ProviderEndpointValidator<HetznerOptions>(o => o.ValidateEndpoint()));
        services.AddSingleton<IValidateOptions<DigitalOceanOptions>>(new ProviderEndpointValidator<DigitalOceanOptions>(o => o.ValidateEndpoint()));
        services.AddSingleton<IValidateOptions<VultrOptions>>(new ProviderEndpointValidator<VultrOptions>(o => o.ValidateEndpoint()));
        return services;
    }

    private sealed class ProviderEndpointValidator<T>(Func<T, string?> validate) : IValidateOptions<T> where T : class
    {
        public ValidateOptionsResult Validate(string? name, T options) =>
            validate(options) is { } failure ? ValidateOptionsResult.Fail(failure) : ValidateOptionsResult.Success;
    }
}
