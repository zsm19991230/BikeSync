using BikeSync.Core.Models;
using BikeSync.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace BikeSync.Tests;

public class CredentialVaultTests
{
    private static string NewRoot() =>
        Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task VaultStore_EncryptsPasswordAndRoundTrips()
    {
        var root = NewRoot();
        try
        {
            var paths = new AppPaths(root);
            var store = new JsonCredentialVaultStore(
                paths,
                new DpapiSecretProtector(),
                NullLogger<JsonCredentialVaultStore>.Instance);

            await store.SaveAsync(new[]
            {
                new VaultCredential
                {
                    Platform = PlatformId.MyWhoosh,
                    Username = "rider@example.com",
                    Password = "plain-text-password",
                    SavedAt = DateTimeOffset.Now,
                },
            });

            var raw = await File.ReadAllTextAsync(paths.CredentialVaultFile);
            Assert.DoesNotContain("plain-text-password", raw);
            Assert.Contains("protectedPassword", raw);

            var loaded = Assert.Single(await store.LoadAsync());
            Assert.Equal(PlatformId.MyWhoosh, loaded.Platform);
            Assert.Equal("rider@example.com", loaded.Username);
            Assert.Equal("plain-text-password", loaded.Password);
            Assert.True(loaded.AutoFill);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task VaultService_ReplacesCredentialForSamePlatformAndUsername()
    {
        var root = NewRoot();
        try
        {
            var service = CreateService(root);
            await service.InitializeAsync();

            var first = await service.SaveAsync(PlatformId.Xingzhe, " rider01 ", "old-password");
            var second = await service.SaveAsync(PlatformId.Xingzhe, "RIDER01", "new-password");

            var entry = Assert.Single(service.Entries);
            Assert.Equal(first.Id, second.Id);
            Assert.Equal(entry.Id, second.Id);
            Assert.Equal("new-password", entry.Password);
            Assert.Equal("RIDER01", entry.Username);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task VaultService_KeepsSeparateAccountsPerPlatform()
    {
        var root = NewRoot();
        try
        {
            var service = CreateService(root);
            await service.InitializeAsync();

            await service.SaveAsync(PlatformId.MyWhoosh, "a@example.com", "secret-a");
            await service.SaveAsync(PlatformId.IGpsport, "13800000000", "secret-b");

            Assert.Equal(2, service.Entries.Count);
            Assert.Equal("a@example.com", service.Find(PlatformId.MyWhoosh)?.Username);
            Assert.Equal("13800000000", service.Find(PlatformId.IGpsport)?.Username);
            Assert.Null(service.Find(PlatformId.Strava));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task VaultService_TogglesAutoFillAndRemovesEntries()
    {
        var root = NewRoot();
        try
        {
            var service = CreateService(root);
            await service.InitializeAsync();
            var saved = await service.SaveAsync(PlatformId.IGpsport, "rider02", "secret");

            Assert.True(saved.CanAutoLogin);

            await service.SetAutoFillAsync(saved.Id, false);
            var disabled = Assert.Single(service.Entries);
            Assert.False(disabled.AutoFill);
            Assert.False(disabled.CanAutoLogin);

            await service.RemoveAsync(saved.Id);
            Assert.Empty(service.Entries);

            // A fresh service instance must see the same state on disk.
            var reloaded = CreateService(root);
            await reloaded.InitializeAsync();
            Assert.Empty(reloaded.Entries);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static CredentialVaultService CreateService(string root)
    {
        var paths = new AppPaths(root);
        var store = new JsonCredentialVaultStore(
            paths,
            new DpapiSecretProtector(),
            NullLogger<JsonCredentialVaultStore>.Instance);
        return new CredentialVaultService(store, NullLogger<CredentialVaultService>.Instance);
    }
}
