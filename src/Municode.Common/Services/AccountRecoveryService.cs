using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Municode.Common.Data;

namespace Municode.Common.Services;

public sealed class AccountRecoveryException(string code, int statusCode, string message) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;

    public static AccountRecoveryException Invalid() =>
        new("recovery_code_invalid", 400, "The email or recovery code is incorrect.");
}

/// <summary>
/// Email-free account recovery: a one-time code, shown once and stored only as a SHA-256 hash, that lets its holder
/// set a new password. Redeeming a code revokes every session and replaces the code.
/// </summary>
public sealed class AccountRecoveryService(WorkspaceDbContext db, IBootstrapIdentityStore identities, TimeProvider clock)
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int CodeLength = 20;
    public const int MinPasswordLength = 8;
    public const int MaxPasswordLength = 1024;

    /// <summary>A 100-bit Crockford base32 code formatted as XXXXX-XXXXX-XXXXX-XXXXX.</summary>
    public static string NewCode()
    {
        var chars = new char[CodeLength];
        for (var i = 0; i < CodeLength; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return string.Join('-', Enumerable.Range(0, CodeLength / 5).Select(i => new string(chars, i * 5, 5)));
    }

    /// <summary>Hashes the normalized code, so case, separators and Crockford look-alikes do not matter.</summary>
    public static string? Hash(string? code)
    {
        if (code is null || code.Length > 64) return null;
        var normalized = new StringBuilder(CodeLength);
        foreach (var raw in code)
        {
            if (raw is '-' or ' ') continue;
            var c = char.ToUpperInvariant(raw) switch { 'O' => '0', 'I' or 'L' => '1', var other => other };
            if (!Alphabet.Contains(c)) return null;
            normalized.Append(c);
        }
        return normalized.Length != CodeLength
            ? null
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(normalized.ToString())));
    }

    /// <summary>Replaces the user's code. The caller decides whether the requester may do so.</summary>
    public async Task<string> IssueAsync(string userId, CancellationToken ct = default)
    {
        var code = NewCode();
        var now = clock.GetUtcNow();
        var updated = await db.Users.Where(x => x.Id == userId)
            .ExecuteUpdateAsync(x => x.SetProperty(u => u.RecoveryCodeHash, Hash(code))
                .SetProperty(u => u.RecoveryCodeCreatedAt, now), ct);
        if (updated != 1) throw new InvalidOperationException("User not found.");
        return code;
    }

    /// <summary>Sets a new password for the account that holds the code and returns its replacement code.</summary>
    public async Task<string> RedeemAsync(string? email, string? code, string? password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 254) throw AccountRecoveryException.Invalid();
        if (password is null || password.Length is < MinPasswordLength or > MaxPasswordLength)
            throw new AccountRecoveryException("recovery_password_invalid", 400,
                $"Use a password with at least {MinPasswordLength} characters.");
        var hash = Hash(code);
        var normalizedEmail = email.Trim().ToLowerInvariant();
        var user = await db.Users.AsNoTracking()
            .Where(x => x.Email.ToLower() == normalizedEmail)
            .Select(x => new { x.Id, x.KratosIdentityId, x.RecoveryCodeHash, x.RecoveryCodeCreatedAt })
            .SingleOrDefaultAsync(ct);
        if (hash is null || user?.RecoveryCodeHash is null || user.KratosIdentityId is null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(user.RecoveryCodeHash)))
            throw AccountRecoveryException.Invalid();

        // Consume the code before any external mutation, so a concurrent redemption of the same code loses.
        var replacement = NewCode();
        var replacementHash = Hash(replacement);
        var now = clock.GetUtcNow();
        var swapped = await db.Users.Where(x => x.Id == user.Id && x.RecoveryCodeHash == hash)
            .ExecuteUpdateAsync(x => x.SetProperty(u => u.RecoveryCodeHash, replacementHash)
                .SetProperty(u => u.RecoveryCodeCreatedAt, now), ct);
        if (swapped != 1) throw AccountRecoveryException.Invalid();
        try
        {
            await RevokeLocalAsync(user.Id, ct);
            await identities.RevokeSessionsAsync(user.KratosIdentityId, ct);
            await identities.SetPasswordAsync(user.KratosIdentityId, password, ct);
            await identities.RevokeSessionsAsync(user.KratosIdentityId, ct);
            await RevokeLocalAsync(user.Id, ct);
        }
        catch
        {
            // The replacement was never shown; keep the user's saved code usable.
            await db.Users.Where(x => x.Id == user.Id && x.RecoveryCodeHash == replacementHash)
                .ExecuteUpdateAsync(x => x.SetProperty(u => u.RecoveryCodeHash, hash)
                    .SetProperty(u => u.RecoveryCodeCreatedAt, user.RecoveryCodeCreatedAt), CancellationToken.None);
            throw;
        }
        return replacement;
    }

    private Task RevokeLocalAsync(string userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.BrowserSessions.Where(x => x.UserId == userId && x.RevokedAt == null)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, now), ct);
    }
}
