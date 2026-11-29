using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Municode.Common.Data;

namespace Municode.Common.Services;

public static class OrganizationSlug
{
    public const int MaxLength = 63;

    public static string Normalize(string? name)
    {
        var normalized = name is null ? "" : name.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(normalized.Length);
        var separatorPending = false;
        foreach (var character in normalized)
        {
            if (character is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (separatorPending && builder.Length > 0)
                    builder.Append('-');
                builder.Append(character);
                separatorPending = false;
            }
            else
            {
                separatorPending = builder.Length > 0;
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length == 0)
            slug = "organization";
        return slug.Length <= MaxLength ? slug : slug[..MaxLength].Trim('-');
    }

    public static async Task<string> ResolveAsync(WorkspaceDbContext db, string name,
        string? explicitSlug, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(explicitSlug))
        {
            if (await db.Organizations.AnyAsync(x => x.Slug.ToLower() == explicitSlug.ToLower(), ct))
                throw new OrganizationSlugTakenException();
            return explicitSlug;
        }

        var baseSlug = Normalize(name);
        for (var suffix = 1; suffix < 10000; suffix++)
        {
            var candidate = suffix == 1
                ? baseSlug
                : WithSuffix(baseSlug, "-" + suffix);
            if (!await db.Organizations.AnyAsync(x => x.Slug.ToLower() == candidate.ToLower(), ct))
                return candidate;
        }
        throw new OrganizationSlugTakenException();
    }

    public static string WithSuffix(string baseSlug, string suffix)
    {
        var length = Math.Min(baseSlug.Length, MaxLength - suffix.Length);
        return baseSlug[..length].Trim('-') + suffix;
    }
}

public sealed class OrganizationSlugTakenException : Exception;
