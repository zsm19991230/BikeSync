using System.Text.Json;
using BikeSync.Core.Abstractions;
using BikeSync.Core.Models;
using Microsoft.Extensions.Logging;

namespace BikeSync.Core.Services;

/// <summary>
/// Persists saved platform passwords in vault.json, encrypting every password with
/// Windows DPAPI so the file never contains plaintext credentials.
/// </summary>
public sealed class JsonCredentialVaultStore : ICredentialVaultStore
{
    private readonly AppPaths _paths;
    private readonly ISecretProtector _protector;
    private readonly ILogger<JsonCredentialVaultStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonCredentialVaultStore(
        AppPaths paths,
        ISecretProtector protector,
        ILogger<JsonCredentialVaultStore> logger)
    {
        _paths = paths;
        _protector = protector;
        _logger = logger;
    }

    public async Task<IReadOnlyList<VaultCredential>> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            VaultFile? file;
            try
            {
                file = await JsonFile.ReadAsync<VaultFile>(_paths.CredentialVaultFile, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                JsonFile.ArchiveCorrupt(_paths.CredentialVaultFile);
                _logger.LogError(ex, "Credential vault is corrupt and was archived.");
                return Array.Empty<VaultCredential>();
            }

            if (file?.Credentials is null)
            {
                return Array.Empty<VaultCredential>();
            }

            var credentials = new List<VaultCredential>(file.Credentials.Count);
            foreach (var stored in file.Credentials)
            {
                if (!Enum.TryParse<PlatformId>(stored.Platform, ignoreCase: true, out var platform))
                {
                    _logger.LogWarning("Skipping vault entry with unknown platform {Platform}.", stored.Platform);
                    continue;
                }

                try
                {
                    credentials.Add(new VaultCredential
                    {
                        Id = stored.Id == Guid.Empty ? Guid.NewGuid() : stored.Id,
                        Platform = platform,
                        Username = stored.Username ?? string.Empty,
                        Password = _protector.Unprotect(stored.ProtectedPassword ?? string.Empty),
                        AutoFill = stored.AutoFill,
                        SavedAt = stored.SavedAt,
                    });
                }
                catch (InvalidOperationException ex)
                {
                    // A password encrypted by another Windows user cannot be opened; skip
                    // the entry instead of failing every other saved login.
                    _logger.LogError(ex, "Skipping vault entry {EntryId} that could not be decrypted.", stored.Id);
                }
            }

            return credentials;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        IReadOnlyList<VaultCredential> credentials,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var file = new VaultFile
            {
                Version = 1,
                Credentials = credentials.Select(credential => new StoredCredential
                {
                    Id = credential.Id,
                    Platform = credential.Platform.ToString(),
                    Username = credential.Username,
                    ProtectedPassword = _protector.Protect(credential.Password ?? string.Empty),
                    AutoFill = credential.AutoFill,
                    SavedAt = credential.SavedAt,
                }).ToList(),
            };

            _paths.EnsureCreated();
            await JsonFile.WriteAtomicAsync(_paths.CredentialVaultFile, file, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class VaultFile
    {
        public int Version { get; set; }
        public List<StoredCredential> Credentials { get; set; } = new();
    }

    private sealed class StoredCredential
    {
        public Guid Id { get; set; }
        public string? Platform { get; set; }
        public string? Username { get; set; }
        public string? ProtectedPassword { get; set; }
        public bool AutoFill { get; set; } = true;
        public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.Now;
    }
}
