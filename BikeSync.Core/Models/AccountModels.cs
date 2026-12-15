using BikeSync.Core.Abstractions;

namespace BikeSync.Core.Models;

public sealed record AccountProfile(string UserId, string DisplayName, string? AvatarUrl = null);

/// <summary>Result of the last credential check for a stored account.</summary>
public enum CredentialState
{
    Unknown = 0,
    Valid = 1,
    Invalid = 2,
}

public static class CredentialStateRules
{
    /// <summary>
    /// True when the platform rejected the stored credential itself (expired login,
    /// revoked token or invalid API key) rather than failing for a transient reason.
    /// </summary>
    public static bool IsAuthenticationFailure(PlatformApiException exception) =>
        exception.StatusCode is 401 or 403 ||
        (exception.Platform == PlatformId.Strava && exception.StatusCode == 400);
}


/// <summary>
/// In-memory account with decrypted secrets. Never serialize this type directly;
/// the JSON account store encrypts every secret with Windows DPAPI first.
/// </summary>
public sealed record PlatformAccount
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required PlatformId Platform { get; init; }
    public required string UserId { get; init; }
    /// <summary>MyWhoosh 玩家标识，官网课程与训练日历接口使用该 ID。</summary>
    public string? WhooshId { get; init; }
    public required string DisplayName { get; init; }
    public string? AccessToken { get; init; }
    public string? RefreshToken { get; init; }
    public string? ApiKey { get; init; }
    public string? AuthToken { get; init; }
    /// <summary>Stable MyWhoosh client device id. Not a secret, but persisted for token continuity.</summary>
    public string? DeviceId { get; init; }
    public DateTimeOffset? AccessTokenExpiresAt { get; init; }
    public string? Scope { get; init; }
    public DateTimeOffset ConnectedAt { get; init; } = DateTimeOffset.Now;

    /// <summary>Last known validity of the stored credential. Persisted for offline display.</summary>
    public CredentialState CredentialState { get; init; } = CredentialState.Unknown;
    public DateTimeOffset? CredentialCheckedAt { get; init; }
    public string? CredentialError { get; init; }

    public bool IsCredentialInvalid => CredentialState == CredentialState.Invalid;

    public PlatformDescriptor Descriptor => PlatformCatalog.Get(Platform);

    public string AuthLabel => Platform switch
    {
        PlatformId.Strava => "OAuth",
        PlatformId.IntervalsIcu => "API Key",
        PlatformId.RideWithGps => "API Token",
        PlatformId.MyWhoosh => "账号登录",
        PlatformId.IGpsport => "账号登录",
        PlatformId.Xingzhe => "账号登录",
        _ => "已连接",
    };

    public bool IsAccessTokenExpired(DateTimeOffset? now = null) =>
        AccessTokenExpiresAt is { } expiry && expiry <= (now ?? DateTimeOffset.UtcNow).AddMinutes(5);

    public PlatformAccount WithTokens(
        string? accessToken,
        string? refreshToken,
        DateTimeOffset? expiresAt,
        string? scope = null) => this with
    {
        AccessToken = accessToken,
        RefreshToken = refreshToken ?? RefreshToken,
        AccessTokenExpiresAt = expiresAt,
        Scope = scope ?? Scope,
    };
}

public sealed record AccountConnectionResult(PlatformAccount Account, AccountProfile Profile);
