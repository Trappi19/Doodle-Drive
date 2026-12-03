using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DoodleDrive.Services;
using Wpf.Ui.Appearance;

namespace DoodleDrive.ViewModels;

/// <summary>
/// Paramètres : apparence, démarrage, adresse du serveur (API) et réinitialisation de la connexion.
/// Depuis la migration API, l'app ne se connecte plus directement à MariaDB/FTP : ces sections
/// ont été retirées (tout passe par l'URL du serveur ci-dessous).
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppConfigService _configService;
    private readonly NotificationService _notify;
    private readonly Session _session;
    private readonly DialogService _dialogs;
    private readonly ApiClient _api;
    private readonly UpdateService _update;

    public SettingsViewModel(AppConfigService configService, NotificationService notify,
        Session session, DialogService dialogs, ApiClient api, UpdateService update)
    {
        _api = api;
        _update = update;
        _configService = configService;
        _notify = notify;
        _session = session;
        _dialogs = dialogs;

        var c = configService.Current;
        _theme = c.Theme; _defaultView = c.DefaultView;
        _launchAtStartup = StartupRegistration.IsEnabled();
        _openWindowOnStartup = c.OpenWindowOnStartup;
        _shareBaseUrl = c.ShareBaseUrl;
        _preferDirect = c.PreferDirect;

        SaveCommand = new RelayCommand(Save);
        ResetConnectionCommand = new RelayCommand(ResetConnection);
        CheckUpdatesCommand = new RelayCommand(() => CheckUpdatesRequested?.Invoke(), () => !_update.IsBusy);
        _update.BusyChanged += () => App.Dispatch(() =>
        {
            CheckUpdatesCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CheckUpdatesText));
        });
        CopyWebDavCommand = new RelayCommand(CopyWebDav);
        ChangeAvatarCommand = new AsyncRelayCommand(ChangeAvatarAsync);
        RemoveAvatarCommand = new AsyncRelayCommand(RemoveAvatarAsync, () => _session.Avatar is not null);
        ChangeUsernameCommand = new AsyncRelayCommand(ChangeUsernameAsync);
        ChangePasswordCommand = new AsyncRelayCommand(ChangePasswordAsync);
        _session.Changed += () => App.Dispatch(() =>
        {
            OnPropertyChanged(nameof(Avatar));
            OnPropertyChanged(nameof(HasAvatar));
            OnPropertyChanged(nameof(Initials));
            OnPropertyChanged(nameof(CurrentUsername));
            RemoveAvatarCommand.NotifyCanExecuteChanged();
        });
        MapDriveCommand = new RelayCommand(MapDrive);
    }

    /// <summary>Demande la déconnexion (après réinitialisation de la connexion serveur).</summary>
    public event Action? SignOutRequested;

    /// <summary>Le réglage « accès direct » a changé (appliqué par le Shell).</summary>
    public event Action<bool>? PreferDirectChanged;

    /// <summary>Demande une vérification de mise à jour (traitée par le Shell).</summary>
    public event Action? CheckUpdatesRequested;

    public RelayCommand SaveCommand { get; }
    public RelayCommand ResetConnectionCommand { get; }
    public RelayCommand CheckUpdatesCommand { get; }

    /// <summary>Libellé du bouton : indique quand une mise à jour est déjà en cours (bouton grisé).</summary>
    public string CheckUpdatesText => _update.IsInstalling ? "Installation en cours…"
        : _update.IsBusy ? _update.Phase : "Rechercher des mises à jour";
    public RelayCommand CopyWebDavCommand { get; }

    // ----- Mon compte -----
    public AsyncRelayCommand ChangeAvatarCommand { get; }
    public AsyncRelayCommand RemoveAvatarCommand { get; }
    public AsyncRelayCommand ChangeUsernameCommand { get; }
    public AsyncRelayCommand ChangePasswordCommand { get; }

    public System.Windows.Media.Imaging.BitmapSource? Avatar => _session.Avatar;
    public bool HasAvatar => Avatar is not null;
    public string Initials => string.IsNullOrEmpty(_session.UserName) ? "?" : _session.UserName[..1].ToUpperInvariant();
    public string CurrentUsername => _session.UserName;

    [ObservableProperty] private string _newUsername = string.Empty;
    [ObservableProperty] private string _usernameCurrentPassword = string.Empty;
    [ObservableProperty] private string _currentPassword = string.Empty;
    [ObservableProperty] private string _newPassword = string.Empty;
    [ObservableProperty] private string _confirmPassword = string.Empty;
    [ObservableProperty] private bool _isAccountBusy;

    private async Task ChangeAvatarAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choisir une photo de profil",
            Filter = "Images|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp;*.tif;*.tiff|Tous les fichiers|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        IsAccountBusy = true;
        try
        {
            byte[] png;
            try { png = await Task.Run(() => AvatarImage.PrepareFromFile(dlg.FileName)); }
            catch { _notify.Error("Image illisible", "Choisissez une image JPG, PNG, GIF ou BMP."); return; }
            await _api.UploadAvatarAsync(png);
            _session.SetAvatar(AvatarImage.FromPng(png));
            _notify.Success("Photo de profil mise à jour");
        }
        catch (Exception ex) { _notify.Error("Envoi de la photo impossible", ex.Message); }
        finally { IsAccountBusy = false; }
    }

    private async Task RemoveAvatarAsync()
    {
        try
        {
            await _api.DeleteAvatarAsync();
            _session.SetAvatar(null);
            _notify.Success("Photo de profil retirée");
        }
        catch (Exception ex) { _notify.Error("Suppression impossible", ex.Message); }
    }

    private async Task ChangeUsernameAsync()
    {
        var name = NewUsername.Trim();
        if (name.Length == 0) { _notify.Warning("Identifiant", "Saisissez le nouvel identifiant."); return; }
        if (UsernameCurrentPassword.Length == 0) { _notify.Warning("Identifiant", "Saisissez votre mot de passe actuel pour confirmer."); return; }

        IsAccountBusy = true;
        try
        {
            var applied = await _api.ChangeUsernameAsync(UsernameCurrentPassword, name);
            _session.SetUsername(applied);
            var c = _configService.Current;
            if (c.RememberMe) { c.RememberedUsername = applied; _configService.Save(c); }
            NewUsername = string.Empty;
            UsernameCurrentPassword = string.Empty;
            _notify.Success("Identifiant modifié", $"Connectez-vous désormais avec « {applied} ».");
        }
        catch (Exception ex) { _notify.Error("Changement d'identifiant impossible", ex.Message); }
        finally { IsAccountBusy = false; }
    }

    private async Task ChangePasswordAsync()
    {
        if (CurrentPassword.Length == 0 || NewPassword.Length == 0)
        { _notify.Warning("Mot de passe", "Remplissez le mot de passe actuel et le nouveau."); return; }
        if (NewPassword.Length < 6) { _notify.Warning("Mot de passe", "Le nouveau mot de passe doit faire au moins 6 caractères."); return; }
        if (NewPassword != ConfirmPassword) { _notify.Warning("Mot de passe", "La confirmation ne correspond pas au nouveau mot de passe."); return; }

        IsAccountBusy = true;
        try
        {
            await _api.ChangePasswordAsync(CurrentPassword, NewPassword);
            // Nouveau jeton : on le garde pour la connexion automatique (l'ancien n'est plus valable).
            var c = _configService.Current;
            if (c.RememberMe && !string.IsNullOrEmpty(c.ApiToken)) { c.ApiToken = _api.Token ?? string.Empty; _configService.Save(c); }
            CurrentPassword = NewPassword = ConfirmPassword = string.Empty;
            _notify.Success("Mot de passe modifié", "Vos autres appareils devront se reconnecter.");
        }
        catch (Exception ex) { _notify.Error("Changement de mot de passe impossible", ex.Message); }
        finally { IsAccountBusy = false; }
    }
    public RelayCommand MapDriveCommand { get; }

    /// <summary>
    /// Adresse WebDAV à utiliser comme lecteur réseau. Admin : directement le dossier racine affiché
    /// (préfixe technique sauté) ; utilisateur : racine du drive (il y retrouve ses dossiers).
    /// </summary>
    public string WebDavUrl
    {
        get
        {
            var baseUrl = (_configService.Current.ShareBaseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (baseUrl.Length == 0) return string.Empty;
            var root = _session.IsAdmin && !string.IsNullOrEmpty(FtpPathUtil.DisplayRoot) ? FtpPathUtil.DisplayRoot : "/";
            var encoded = string.Join('/', root.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
            return $"{baseUrl}/dav/{encoded}{(encoded.Length > 0 ? "/" : "")}";
        }
    }

    private void CopyWebDav()
    {
        if (string.IsNullOrEmpty(WebDavUrl)) return;
        try
        {
            System.Windows.Clipboard.SetText(WebDavUrl);
            _notify.Success("Adresse copiée", WebDavUrl);
        }
        catch (Exception ex) { _notify.Error("Copie impossible", ex.Message); }
    }

    /// <summary>Copie l'adresse puis ouvre l'assistant Windows « Connecter un lecteur réseau ».</summary>
    private void MapDrive()
    {
        CopyWebDav();
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "rundll32.exe", "shell32.dll,SHHelpShortcuts_RunDLL Connect") { UseShellExecute = true });
        }
        catch (Exception ex) { _notify.Error("Ouverture impossible", ex.Message); }
    }

    /// <summary>Version installée (affichée dans la section Mises à jour).</summary>
    public string AppVersion => UpdateService.CurrentVersionText;

    /// <summary>Seul un admin peut voir/modifier l'adresse du serveur (les users ne choisissent pas leur point d'entrée).</summary>
    public bool IsAdmin => _session.IsAdmin;

    public IReadOnlyList<string> ThemeOptions { get; } = new[] { "System", "Light", "Dark" };
    public IReadOnlyList<string> ViewOptions { get; } = new[] { "Grid", "List" };

    [ObservableProperty] private string _defaultView;
    [ObservableProperty] private bool _launchAtStartup;
    [ObservableProperty] private bool _openWindowOnStartup;
    [ObservableProperty] private string _shareBaseUrl;
    [ObservableProperty] private string _theme;
    [ObservableProperty] private bool _preferDirect;

    /// <summary>Appliqué et enregistré immédiatement.</summary>
    partial void OnPreferDirectChanged(bool value)
    {
        var c = _configService.Current;
        c.PreferDirect = value;
        _configService.Save(c);
        PreferDirectChanged?.Invoke(value);
    }

    partial void OnThemeChanged(string value) => ApplyTheme(value);

    /// <summary>Applique immédiatement le lancement au démarrage (clé Run utilisateur).</summary>
    partial void OnLaunchAtStartupChanged(bool value)
    {
        try
        {
            StartupRegistration.SetEnabled(value);
            _notify.Success(
                "Démarrage automatique",
                value ? "Doodle Drive se lancera à l'ouverture de session." : "Désactivé.");
        }
        catch (Exception ex)
        {
            _notify.Error("Réglage impossible", ex.Message);
        }
    }

    /// <summary>Persiste immédiatement l'option (elle est lue au prochain démarrage de Windows).</summary>
    partial void OnOpenWindowOnStartupChanged(bool value)
    {
        var c = _configService.Current;
        c.OpenWindowOnStartup = value;
        _configService.Save(c);
    }

    public static void ApplyTheme(string theme)
    {
        switch (theme)
        {
            case "Light":
                ApplicationThemeManager.Apply(ApplicationTheme.Light);
                break;
            case "Dark":
                ApplicationThemeManager.Apply(ApplicationTheme.Dark);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme();
                break;
        }
    }

    private void Save()
    {
        var c = _configService.Current;

        var serverChanged = c.ShareBaseUrl != (ShareBaseUrl?.Trim() ?? string.Empty);

        c.Theme = Theme; c.DefaultView = DefaultView;
        c.OpenWindowOnStartup = OpenWindowOnStartup;
        c.ShareBaseUrl = ShareBaseUrl?.Trim() ?? string.Empty;
        _configService.Save(c);
        _notify.Success("Paramètres enregistrés");

        if (serverChanged) _configService.NotifyConnectionChanged();
    }

    /// <summary>
    /// Réinitialise l'adresse du serveur puis déconnecte l'utilisateur. Accessible à tous
    /// (un utilisateur bloqué peut ainsi repartir de zéro).
    /// </summary>
    private void ResetConnection()
    {
        if (!_dialogs.Confirm(
                "Réinitialiser la connexion",
                "L'adresse du serveur sera effacée et vous serez déconnecté. Continuer ?",
                "Réinitialiser et déconnecter", destructive: true))
            return;

        _configService.ResetServerConfig();
        SignOutRequested?.Invoke();
    }
}
