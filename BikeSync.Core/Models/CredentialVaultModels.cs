namespace BikeSync.Core.Models;

/// <summary>
/// A saved platform login. Only accounts that sign in with a username and password
/// live here; OAuth platforms obtain tokens from the browser flow instead.
/// The password is decrypted only in memory — the JSON store encrypts it with
/// Windows DPAPI before it touches the disk.
/// </summary>
public sealed record VaultCredential
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required PlatformId Platform { get; init; }
    public required string Username { get; init; }
    public string? Password { get; init; }

    /// <summary>
    /// When true the connect dialog is prefilled with these credentials and the
    /// platform card can re-login without any typing.
    /// </summary>
    public bool AutoFill { get; init; } = true;
    public DateTimeOffset SavedAt { get; init; } = DateTimeOffset.Now;

    public PlatformDescriptor Descriptor => PlatformCatalog.Get(Platform);

    public bool HasPassword => !string.IsNullOrEmpty(Password);

    public bool CanAutoLogin => AutoFill && !string.IsNullOrWhiteSpace(Username) && HasPassword;
}

public static class VaultPlatforms
{
    /// <summary>Platforms whose login form expects a username and password.</summary>
    public static bool SupportsPasswordLogin(PlatformId platform) => platform is
        PlatformId.MyWhoosh or PlatformId.IGpsport or PlatformId.Xingzhe;
}
