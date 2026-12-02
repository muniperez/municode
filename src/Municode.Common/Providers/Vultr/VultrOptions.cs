namespace Municode.Common.Providers.Vultr;

public class VultrOptions
{
    public const string SectionName = "Vultr";
    public const string DefaultBaseUrl = "https://api.vultr.com/v2/";

    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public int? DefaultOsId { get; set; } = 2284;

    public string? ValidateEndpoint() =>
        string.Equals(string.IsNullOrWhiteSpace(BaseUrl) ? string.Empty : BaseUrl.TrimEnd('/') + "/", DefaultBaseUrl, StringComparison.Ordinal)
            ? null : $"Providers:Vultr:BaseUrl must be {DefaultBaseUrl}.";
}
