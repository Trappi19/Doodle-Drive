using DoodleDrive.Models;

namespace DoodleDrive.Services;

/// <summary>Contexte de l'utilisateur connecté, partagé entre les ViewModels.</summary>
public sealed class Session
{
    public User? CurrentUser { get; private set; }

    public bool IsAuthenticated => CurrentUser is not null;

    public bool IsAdmin => CurrentUser?.IsAdmin ?? false;

    public int UserId => CurrentUser?.Id ?? 0;

    public string UserName => CurrentUser?.Username ?? string.Empty;

    /// <summary>Photo de profil (null = initiale sur fond coloré).</summary>
    public System.Windows.Media.Imaging.BitmapSource? Avatar { get; private set; }

    /// <summary>Identifiant ou photo changés : la barre latérale se met à jour.</summary>
    public event Action? Changed;

    public void SignIn(User user) => CurrentUser = user;

    public void SignOut()
    {
        CurrentUser = null;
        Avatar = null;
    }

    public void SetUsername(string username)
    {
        if (CurrentUser is not { } u) return;
        CurrentUser = new User
        {
            Id = u.Id, Username = username, PasswordHash = u.PasswordHash, Role = u.Role,
            CreatedAt = u.CreatedAt, DefaultPath = u.DefaultPath, LastPath = u.LastPath
        };
        Changed?.Invoke();
    }

    public void SetAvatar(System.Windows.Media.Imaging.BitmapSource? avatar)
    {
        Avatar = avatar;
        Changed?.Invoke();
    }
}
