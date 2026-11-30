using BikeSync.Core.Abstractions;
using BikeSync.Core.Models;
using Microsoft.Extensions.Logging;

namespace BikeSync.Core.Services;

/// <summary>
/// Verifies stored platform credentials in the background so an expired login is
/// visible on the connection page before the user starts a sync.
/// </summary>
public sealed class AccountHealthService
{
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private const int MaxConcurrency = 3;

    private readonly AccountService _accounts;
    private readonly IProviderRegistry _providers;
    private readonly SyncService _sync;
    private readonly ILogger<AccountHealthService> _logger;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private DateTimeOffset _lastRunAt = DateTimeOffset.MinValue;

    public AccountHealthService(
        AccountService accounts,
        IProviderRegistry providers,
        SyncService sync,
        ILogger<AccountHealthService> logger)
    {
        _accounts = accounts;
        _providers = providers;
        _sync = sync;
        _logger = logger;
    }

    /// <summary>
    /// Revalidates every stored account. Repeated automatic calls within a short
    /// window are skipped to avoid hammering platform APIs.
    /// </summary>
    public async Task CheckAllAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        if (!await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (!force && DateTimeOffset.Now - _lastRunAt < RecheckInterval)
            {
                return;
            }

            _lastRunAt = DateTimeOffset.Now;
            var accountIds = _accounts.Accounts.Select(a => a.Id).ToArray();
            using var throttle = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
            await Task.WhenAll(accountIds.Select(async accountId =>
            {
                await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await ValidateAsync(accountId, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    throttle.Release();
                }
            })).ConfigureAwait(false);
        }
        finally
        {
            _runGate.Release();
        }
    }

    /// <summary>Checks one account and persists the resulting credential state.</summary>
    public async Task ValidateAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var account = _accounts.Find(accountId);
        if (account is null)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            // Refreshes short-lived Strava tokens first; other platforms return as-is.
            var fresh = await _sync.GetFreshAccountAsync(accountId, timeout.Token).ConfigureAwait(false);
            var provider = _providers.Get(fresh.Platform);
            if (provider is IAccountCredentialValidator validator)
            {
                await validator.ValidateCredentialsAsync(fresh, timeout.Token).ConfigureAwait(false);
            }
            else
            {
                await provider.GetProfileAsync(fresh, timeout.Token).ConfigureAwait(false);
            }

            await SetStateAsync(accountId, CredentialState.Valid, null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Credential check timed out for {Platform}/{UserId}.",
                account.Platform,
                account.UserId);
        }
        catch (PlatformApiException ex) when (CredentialStateRules.IsAuthenticationFailure(ex))
        {
            _logger.LogInformation(
                "Stored credential for {Platform}/{UserId} is no longer valid.",
                account.Platform,
                account.UserId);
            await SetStateAsync(accountId, CredentialState.Invalid, ex.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Network hiccups or app-level configuration problems are not expired logins.
            _logger.LogWarning(
                ex,
                "Could not validate the credential for {Platform}/{UserId}.",
                account.Platform,
                account.UserId);
        }
    }

    private async Task SetStateAsync(Guid accountId, CredentialState state, string? error)
    {
        try
        {
            await _accounts
                .SetCredentialStateAsync(accountId, state, error, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not persist the credential state for {AccountId}.", accountId);
        }
    }
}
