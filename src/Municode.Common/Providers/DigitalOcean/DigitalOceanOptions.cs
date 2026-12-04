namespace Municode.Common.Providers.DigitalOcean;

public class DigitalOceanOptions
{
    public const string SectionName = "DigitalOcean";
    public const string DefaultBaseUrl = "https://api.digitalocean.com/v2/";

    public string ApiToken { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    public string? ValidateEndpoint() =>
        string.Equals(string.IsNullOrWhiteSpace(BaseUrl) ? string.Empty : BaseUrl.TrimEnd('/') + "/", DefaultBaseUrl, StringComparison.Ordinal)
            ? null : $"Providers:DigitalOcean:BaseUrl must be {DefaultBaseUrl}.";
}
