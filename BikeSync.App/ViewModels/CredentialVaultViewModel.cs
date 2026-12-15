using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using BikeSync.App.Services;
using BikeSync.Core.Models;
using BikeSync.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BikeSync.App.ViewModels;

public sealed partial class VaultEntryViewModel : ObservableObject
{
    private readonly CredentialVaultViewModel _owner;

    public VaultEntryViewModel(VaultCredential credential, CredentialVaultViewModel owner)
    {
        _owner = owner;
        Id = credential.Id;
        Descriptor = credential.Descriptor;
        Username = credential.Username;
        Password = credential.Password ?? string.Empty;
        SavedAt = credential.SavedAt;
        _autoFill = credential.AutoFill;
    }

    public Guid Id { get; }
    public PlatformDescriptor Descriptor { get; }
    public string Username { get; }
    public string Password { get; }
    public DateTimeOffset SavedAt { get; }

    public string Name => Descriptor.DisplayName;
    public string BrandColor => Descriptor.BrandColor;
    public string Initial => PlatformCatalog.Initial(Descriptor.Id);
    public string AccountLabel => string.IsNullOrWhiteSpace(Username) ? "未记录账号" : Username;
    public string SavedAtText => $"保存于 {SavedAt.LocalDateTime:yyyy-MM-dd HH:mm}";
    public string SecretDisplay => IsRevealed ? Password : new string('•', 12);
    public string RevealText => IsRevealed ? "隐藏" : "显示";
    public bool HasPassword => Password.Length > 0;

    [ObservableProperty]
    private bool _isRevealed;

    [ObservableProperty]
    private bool _autoFill;

    partial void OnIsRevealedChanged(bool value)
    {
        OnPropertyChanged(nameof(SecretDisplay));
        OnPropertyChanged(nameof(RevealText));
    }

    partial void OnAutoFillChanged(bool value) => _owner.SetAutoFill(this, value);
}

public sealed partial class CredentialVaultViewModel : ObservableObject, IPageAware
{
    private readonly CredentialVaultService _vault;
    private readonly NavigationService _navigation;
    private readonly NotificationService _notifications;

    public CredentialVaultViewModel(
        CredentialVaultService vault,
        NavigationService navigation,
        NotificationService notifications)
    {
        _vault = vault;
        _navigation = navigation;
        _notifications = notifications;
        _vault.Changed += (_, _) => Rebuild();
        Rebuild();
    }

    public ObservableCollection<VaultEntryViewModel> Entries { get; } = new();

    public bool IsEmpty => Entries.Count == 0;
    public string CountText => Entries.Count == 0 ? "密码箱为空" : $"已保存 {Entries.Count} 条登录凭据";

    public Task OnNavigatedToAsync()
    {
        Rebuild();
        return Task.CompletedTask;
    }

    private void Rebuild()
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(Rebuild);
            return;
        }

        Entries.Clear();
        foreach (var credential in _vault.Entries)
        {
            Entries.Add(new VaultEntryViewModel(credential, this));
        }

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CountText));
    }

    [RelayCommand]
    private void ToggleReveal(VaultEntryViewModel? entry)
    {
        if (entry is not null)
        {
            entry.IsRevealed = !entry.IsRevealed;
        }
    }

    [RelayCommand]
    private async Task RemoveAsync(VaultEntryViewModel? entry)
    {
        if (entry is null)
        {
            return;
        }

        try
        {
            await _vault.RemoveAsync(entry.Id);
            _notifications.Success($"已从密码箱移除 {entry.Name} 的登录凭据。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _notifications.Error("删除凭据失败：" + ex.Message);
        }
    }

    [RelayCommand]
    private void OpenAccounts() => _navigation.Navigate(AppPage.Accounts);

    internal void SetAutoFill(VaultEntryViewModel entry, bool enabled)
    {
        _ = SetAutoFillAsync(entry, enabled);
    }

    private async Task SetAutoFillAsync(VaultEntryViewModel entry, bool enabled)
    {
        try
        {
            await _vault.SetAutoFillAsync(entry.Id, enabled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _notifications.Error("保存自动填入设置失败：" + ex.Message);
        }
    }
}
