using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DoodleDrive.Services;

namespace DoodleDrive.ViewModels;

/// <summary>Un dossier que quelqu'un m'a partagé.</summary>
public sealed class SharedFolderRowViewModel(ApiSharedFolder f)
{
    public string Name => f.Name;
    public string FtpPath => FtpPathUtil.Normalize(f.FtpPath);
    public string LocationText => FtpPathUtil.ToDisplay(FtpPathUtil.GetParent(FtpPath));
    public bool CanWrite => string.Equals(f.Permission, "write", StringComparison.OrdinalIgnoreCase);
    public string AccessText => CanWrite ? "Lecture et écriture" : "Lecture seule";
    public string SharedByText => string.IsNullOrWhiteSpace(f.SharedBy) ? "Partagé avec vous" : $"Partagé par {f.SharedBy}";
}

/// <summary>Onglet « Partagés avec moi » : dossiers que d'autres utilisateurs m'ont ouverts.</summary>
public sealed partial class SharedWithMeViewModel : ObservableObject
{
    private readonly ApiClient _api;
    private readonly NotificationService _notify;

    public SharedWithMeViewModel(ApiClient api, NotificationService notify)
    {
        _api = api;
        _notify = notify;
        RefreshCommand = new AsyncRelayCommand(() => LoadAsync());
        OpenCommand = new RelayCommand<SharedFolderRowViewModel?>(r => { if (r is not null) OpenRequested?.Invoke(r.FtpPath); });
    }

    /// <summary>Ouvrir un dossier partagé dans « Mes fichiers » (géré par le Shell).</summary>
    public event Action<string>? OpenRequested;

    public ObservableCollection<SharedFolderRowViewModel> Items { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(IsFirstLoading))]
    [NotifyPropertyChangedFor(nameof(HasLoadError))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(HasLoadError))]
    private string? _loadError;

    private bool _hasLoaded;

    public bool IsFirstLoading => IsBusy && Items.Count == 0;
    public bool HasLoadError => !IsBusy && LoadError is not null && Items.Count == 0;
    public bool IsEmpty => _hasLoaded && !IsBusy && Items.Count == 0 && LoadError is null;

    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand<SharedFolderRowViewModel?> OpenCommand { get; }

    public async Task LoadAsync(bool silent = false)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var list = await _api.GetSharedWithMeAsync();
            Items.Clear();
            foreach (var f in list) Items.Add(new SharedFolderRowViewModel(f));
            _hasLoaded = true;
            LoadError = null;
        }
        catch (Exception ex)
        {
            LoadError = ex.Message;
            if (!silent) _notify.Error("Chargement des dossiers partagés impossible", ex.Message);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(IsFirstLoading));
            OnPropertyChanged(nameof(HasLoadError));
        }
    }
}
