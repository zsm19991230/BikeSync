using BikeSync.Core.Abstractions;
using BikeSync.Core.Models;
using Microsoft.Extensions.Logging;

namespace BikeSync.Core.Services;

/// <summary>
/// In-memory view of the local credential vault. Keeps saved logins available so the
/// connect dialogs can prefill them and an expired login can be renewed without typing.
/// </summary>
public sealed class CredentialVaultService
{
    private readonly ICredentialVaultStore _store;
    private readonly ILogger<CredentialVaultService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<VaultCredential> _credentials = new();

    public CredentialVaultService(ICredentialVaultStore store, ILogger<CredentialVaultService> logger)
    {
        _store = store;
        _logger = logger;
    }

    public event EventHandler? Changed;

    public bool IsInitialized { get; private set; }

    public IReadOnlyList<VaultCredential> Entries => _credentials
        .OrderByDescending(c => c.SavedAt)
        .ToArray();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var loaded = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        _credentials = loaded.ToList();
        IsInitialized = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Most recently saved credential for the platform, if any.</summary>
    public VaultCredential? Find(PlatformId platform) => _credentials
        .Where(c => c.Platform == platform)
        .OrderByDescending(c => c.SavedAt)
        .FirstOrDefault();

    /// <summary>
    /// Saves a login, replacing an earlier entry for the same platform and username so
    /// a changed password overwrites the old one instead of piling up duplicates.
    /// </summary>
    public async Task<VaultCredential> SaveAsync(
        PlatformId platform,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        var credential = new VaultCredential
        {
            Platform = platform,
            Username = username.Trim(),
            Password = password,
            AutoFill = true,
            SavedAt = DateTimeOffset.Now,
        };

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = _credentials.FirstOrDefault(c =>
                c.Platform == platform &&
                string.Equals(c.Username, credential.Username, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                credential = credential with { Id = existing.Id };
                _credentials[_credentials.IndexOf(existing)] = credential;
            }
            else
            {
                _credentials.Add(credential);
            }

            await _store.SaveAsync(_credentials, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        _logger.LogInformation("Saved vault credential for {Platform}.", platform);
        Changed?.Invoke(this, EventArgs.Empty);
        return credential;
    }

    public async Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var removed = _credentials.RemoveAll(c => c.Id == id);
            if (removed == 0)
            {
                return;
            }

            await _store.SaveAsync(_credentials, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetAutoFillAsync(
        Guid id,
        bool autoFill,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var index = _credentials.FindIndex(c => c.Id == id);
            if (index < 0)
            {
                return;
            }

            _credentials[index] = _credentials[index] with { AutoFill = autoFill };
            await _store.SaveAsync(_credentials, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
