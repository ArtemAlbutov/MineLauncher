using CommunityToolkit.Mvvm.ComponentModel;
using MineLauncher.Core.Auth;

namespace MineLauncher.App.ViewModels;

public partial class AccountItemViewModel : ObservableObject
{
    public AccountItemViewModel(StoredAccount account, string providerName, bool requiresRelogin = false)
    {
        Update(account, providerName, requiresRelogin);
    }

    public StoredAccount Account { get; private set; } = null!;

    public string Id => Account.Id;

    /// <summary>Label shown in the account picker: "Microsoft · Nick".</summary>
    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private bool _requiresRelogin;

    /// <summary>Short provider label for the top bar and account cards ("Ely.by", "Microsoft", "Офлайн").</summary>
    public string ProviderName { get; private set; } = string.Empty;

    public string Username => Account.Username;

    /// <summary>One-line account state used instead of the long skin-service hint.</summary>
    public string AccountSubtitle => RequiresRelogin
        ? $"{ProviderName} · требуется вход"
        : $"{ProviderName} · сессия активна";

    public void Update(StoredAccount account, string providerName, bool requiresRelogin)
    {
        Account = account;
        DisplayName = $"{providerName} · {account.Username}";
        RequiresRelogin = requiresRelogin;
        ProviderName = providerName;
        OnPropertyChanged(nameof(Id));
        OnPropertyChanged(nameof(ProviderName));
        OnPropertyChanged(nameof(Username));
        OnPropertyChanged(nameof(AccountSubtitle));
    }

    public override string ToString() => DisplayName;
}
