using AdPilot.Application.Identity;
using AdPilot.Domain;
using Microsoft.AspNetCore.Identity;

namespace AdPilot.Infrastructure.Identity;

/// <summary>
/// Framework PasswordHasher (PBKDF2-HMAC-SHA256, versioned format) —
/// decision 1 approved 2026-12-20. The versioned format allows
/// rehash-on-login upgrades, including a future Argon2id move.
/// </summary>
public sealed class FrameworkPasswordHasher : IPasswordHasher
{
    private readonly PasswordHasher<AppUser> _hasher = new();
    private readonly Lazy<string> _dummyHash;

    public FrameworkPasswordHasher()
    {
        // Real hash of a throwaway password, computed once, for the
        // login timing-equalisation path (design.md §2).
        _dummyHash = new Lazy<string>(() =>
            _hasher.HashPassword(new AppUser(), Guid.NewGuid().ToString("N")));
    }

    public string DummyHash => _dummyHash.Value;

    public string Hash(string password) =>
        _hasher.HashPassword(new AppUser(), password);

    public PasswordVerification Verify(string passwordHash, string password)
    {
        try
        {
            return _hasher.VerifyHashedPassword(new AppUser(), passwordHash, password) switch
            {
                PasswordVerificationResult.Success => PasswordVerification.Success,
                PasswordVerificationResult.SuccessRehashNeeded =>
                    PasswordVerification.SuccessRehashNeeded,
                _ => PasswordVerification.Failed,
            };
        }
        catch (FormatException)
        {
            // Corrupt/legacy hash value: fail closed, never throw to caller.
            return PasswordVerification.Failed;
        }
    }
}
