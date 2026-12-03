using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DoodleDrive.Models;
using DoodleDrive.Services;
using DoodleDrive.Views;
using DoodleDrive.Views.Dialogs;

namespace DoodleDrive.ViewModels;

public enum SortField { Name, Modified, Size, Kind }

/// <summary>Navigateur de fichiers : arbre latéral, fil d'Ariane, grille/liste, upload/download, partage.</summary>
public sealed partial class FilesViewModel : ObservableObject
{
    private readonly DatabaseService _db;
    private readonly FtpService _ftp;
    private readonly ThumbnailService _thumbnails;
    private readonly DialogService _dialogs;
    private readonly NotificationService _notify;
    private readonly Session _session;
    private readonly AppConfigService _configService;

    private List<(Folder Folder, FolderAccessLevel Access)> _accessible = new();
    private readonly List<FileEntryViewModel> _allEntries = new();

    // Presse-papiers interne (Couper/Copier/Coller).
    private readonly List<FileEntryViewModel> _clipboard = new();
    private bool _clipboardCut;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _openCts;
    private CancellationTokenSource? _searchCts;
    private bool _isProcessingUploads;
    private bool _isProcessingDownloads;

    // Historique précédent/suivant (boutons latéraux de la souris, comme l'Explorateur).
    private readonly Stack<string> _backHistory = new();
    private readonly Stack<string> _forwardHistory = new();
    private bool _isHistoryNavigation;
    private bool _hasNavigated;

    public FilesViewModel(
        DatabaseService db, FtpService ftp, ThumbnailService thumbnails, DialogService dialogs,
        NotificationService notify, Session session, AppConfigService configService)
    {
        _db = db;
        _ftp = ftp;
        _thumbnails = thumbnails;
        _dialogs = dialogs;
        _notify = notify;
        _session = session;
        _configService = configService;

        _isGridView = !string.Equals(configService.Current.DefaultView, "List", StringComparison.OrdinalIgnoreCase);

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        NavigateUpCommand = new AsyncRelayCommand(NavigateUpAsync, CanNavigateUp);
        NavigateBackCommand = new AsyncRelayCommand(NavigateBackAsync, () => _backHistory.Count > 0 && !IsBusy);
        NavigateForwardCommand = new AsyncRelayCommand(NavigateForwardAsync, () => _forwardHistory.Count > 0 && !IsBusy);
        NavigateToCommand = new AsyncRelayCommand<string?>(NavigateToAsync);
        OpenEntryCommand = new AsyncRelayCommand<FileEntryViewModel?>(OpenEntryAsync);
        NewFolderCommand = new AsyncRelayCommand(NewFolderAsync, () => CanWriteCurrent && !IsBusy);
        RenameCommand = new AsyncRelayCommand<FileEntryViewModel?>(RenameAsync);
        RenameSelectedCommand = new AsyncRelayCommand(() => SelectedEntries.Count == 1 ? RenameAsync(SelectedEntries[0]) : Task.CompletedTask);
        DeleteSelectedCommand = new AsyncRelayCommand(DeleteSelectedAsync, () => HasSelection && CanWriteCurrent);
        DownloadSelectedCommand = new AsyncRelayCommand(DownloadSelectedAsync, () => HasSelection && CanReadCurrent);
        UploadFilesCommand = new AsyncRelayCommand(UploadFilesAsync, () => CanWriteCurrent && !IsBusy);
        PreviewCommand = new AsyncRelayCommand<FileEntryViewModel?>(PreviewAsync);
        ManageAccessCommand = new AsyncRelayCommand(ManageAccessCurrentAsync, () => CanManageCurrent);
        ManageAccessForEntryCommand = new AsyncRelayCommand<FileEntryViewModel?>(ManageAccessForEntryAsync);
        ShareCommand = new AsyncRelayCommand<FileEntryViewModel?>(ShareAsync);
        CopyPathCommand = new RelayCommand<FileEntryViewModel?>(CopyPath);
        CopyCurrentPathCommand = new RelayCommand(() => CopyToClipboard(CurrentPath));
        ToggleViewCommand = new RelayCommand(() => IsGridView = !IsGridView);
        SetSortCommand = new RelayCommand<string?>(SetSort);
        ClearSearchCommand = new RelayCommand(() => SearchText = string.Empty);
        GlobalSearchCommand = new AsyncRelayCommand(() => RunGlobalSearchAsync(CurrentPath));
        SearchWholeDriveCommand = new AsyncRelayCommand(
            () => RunGlobalSearchAsync(FtpPathUtil.Normalize(_configService.Current.FtpRootPath)));
        CloseSearchCommand = new AsyncRelayCommand(CloseSearchAsync);
        CancelSearchCommand = new RelayCommand(CancelSearch);
        OpenLocationCommand = new AsyncRelayCommand<FileEntryViewModel?>(OpenLocationAsync);
        ToggleQueueCommand = new RelayCommand(() => IsQueueOpen = !IsQueueOpen);
        ToggleQueueFullScreenCommand = new RelayCommand(() => IsQueueFullScreen = !IsQueueFullScreen);
        ClearQueueCommand = new RelayCommand(ClearQueue);
        CancelAllTransfersCommand = new RelayCommand(CancelAllTransfers);
        PauseDownloadCommand = new RelayCommand<DownloadItemViewModel?>(PauseDownload);
        ResumeDownloadCommand = new RelayCommand<DownloadItemViewModel?>(ResumeDownload);
        CancelDownloadCommand = new RelayCommand<DownloadItemViewModel?>(CancelDownload);
        CancelUploadCommand = new RelayCommand<UploadItemViewModel?>(CancelUpload);
        PauseUploadCommand = new RelayCommand<UploadItemViewModel?>(PauseUpload);
        ResumeUploadCommand = new AsyncRelayCommand<UploadItemViewModel?>(ResumeUploadAsync);
        CancelOpenCommand = new RelayCommand(() => _openCts?.Cancel());
        ZoomInCommand = new RelayCommand(() => Zoom = Math.Min(MaxZoom, Zoom + 0.15));
        ZoomOutCommand = new RelayCommand(() => Zoom = Math.Max(MinZoom, Zoom - 0.15));
        CutCommand = new RelayCommand<FileEntryViewModel?>(entry => SetClipboard(entry, cut: true));
        CopyCommand = new RelayCommand<FileEntryViewModel?>(entry => SetClipboard(entry, cut: false));
        PasteCommand = new AsyncRelayCommand(PasteAsync, () => HasClipboard && CanWriteCurrent);
        ShowPropertiesCommand = new RelayCommand<FileEntryViewModel?>(ShowProperties);

        _zoom = Math.Clamp(configService.Current.GridZoom <= 0 ? 1.0 : configService.Current.GridZoom, MinZoom, MaxZoom);

        // La connexion serveur a changé (édition dans les Paramètres) : on recharge l'arbre.
        _configService.ConnectionChanged += OnConnectionChanged;
    }

    // ----- Zoom de la vue grille -----
    private const double MinZoom = 0.6;
    private const double MaxZoom = 2.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridItemWidth))]
    [NotifyPropertyChangedFor(nameof(GridItemHeight))]
    [NotifyPropertyChangedFor(nameof(GridGlyphSize))]
    [NotifyPropertyChangedFor(nameof(ZoomPercent))]
    private double _zoom = 1.0;

    public double GridItemWidth => Math.Round(158 * Zoom);
    public double GridItemHeight => Math.Round(150 * Zoom);
    public double GridGlyphSize => Math.Round(46 * Zoom);
    public string ZoomPercent => $"{Zoom * 100:0} %";

    partial void OnZoomChanged(double value)
    {
        var c = _configService.Current;
        c.GridZoom = value;
        _configService.Save(c);
    }

    /// <summary>Mémorise le choix vue grille/liste pour les prochaines sessions.</summary>
    partial void OnIsGridViewChanged(bool value)
    {
        var c = _configService.Current;
        c.DefaultView = value ? "Grid" : "List";
        _configService.Save(c);
    }

    private void OnConnectionChanged() => App.Dispatch(() => _ = ReloadForConnectionChangeAsync());

    private async Task ReloadForConnectionChangeAsync()
    {
        _backHistory.Clear();
        _forwardHistory.Clear();
        try
        {
            await InitializeAsync();
        }
        catch (Exception ex)
        {
            _notify.Error("Rechargement impossible", ex.Message);
        }
    }

    // ----- Commandes -----
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand NavigateUpCommand { get; }
    public AsyncRelayCommand NavigateBackCommand { get; }
    public AsyncRelayCommand NavigateForwardCommand { get; }
    public AsyncRelayCommand<string?> NavigateToCommand { get; }
    public AsyncRelayCommand<FileEntryViewModel?> OpenEntryCommand { get; }
    public AsyncRelayCommand NewFolderCommand { get; }
    public AsyncRelayCommand<FileEntryViewModel?> RenameCommand { get; }

    /// <summary>F2 : renomme l'élément sélectionné (un seul).</summary>
    public AsyncRelayCommand RenameSelectedCommand { get; }
    public AsyncRelayCommand DeleteSelectedCommand { get; }
    public AsyncRelayCommand DownloadSelectedCommand { get; }
    public AsyncRelayCommand UploadFilesCommand { get; }
    public AsyncRelayCommand<FileEntryViewModel?> PreviewCommand { get; }
    public AsyncRelayCommand ManageAccessCommand { get; }
    public AsyncRelayCommand<FileEntryViewModel?> ManageAccessForEntryCommand { get; }
    public AsyncRelayCommand<FileEntryViewModel?> ShareCommand { get; }
    public RelayCommand<FileEntryViewModel?> CopyPathCommand { get; }
    public RelayCommand CopyCurrentPathCommand { get; }
    public RelayCommand ToggleViewCommand { get; }
    public RelayCommand<string?> SetSortCommand { get; }
    public RelayCommand ClearSearchCommand { get; }
    public AsyncRelayCommand GlobalSearchCommand { get; }
    public AsyncRelayCommand SearchWholeDriveCommand { get; }
    public AsyncRelayCommand CloseSearchCommand { get; }
    public RelayCommand CancelSearchCommand { get; }

    /// <summary>Recherche en cours (affiche « Annuler la recherche » sur l'indicateur).</summary>
    [ObservableProperty] private bool _isSearching;

    /// <summary>Interrompt la recherche en cours (le serveur arrête aussi son parcours).</summary>
    public void CancelSearch() => _searchCts?.Cancel();
    public AsyncRelayCommand<FileEntryViewModel?> OpenLocationCommand { get; }

    // ----- Recherche dans les sous-dossiers (côté serveur) -----
    /// <summary>Vrai quand la zone principale affiche des résultats de recherche (et non un dossier).</summary>
    [ObservableProperty] private bool _isSearchResults;
    [ObservableProperty] private string _searchResultsTitle = string.Empty;
    [ObservableProperty] private bool _canWidenSearch;
    public RelayCommand ToggleQueueCommand { get; }
    public RelayCommand ToggleQueueFullScreenCommand { get; }
    public RelayCommand ClearQueueCommand { get; }
    public RelayCommand CancelAllTransfersCommand { get; }
    public RelayCommand<DownloadItemViewModel?> PauseDownloadCommand { get; }
    public RelayCommand<DownloadItemViewModel?> ResumeDownloadCommand { get; }
    public RelayCommand<DownloadItemViewModel?> CancelDownloadCommand { get; }

    // ----- Progression GLOBALE des transferts (indicateur compact quand la file est fermée) -----
    private int _uploadBatch, _downloadBatch;
    private System.Windows.Threading.DispatcherTimer? _transferTimer;

    public bool HasActiveTransfers => HasActiveUploads || HasActiveDownloads;
    public bool HasTransferHistory => Uploads.Count > 0 || Downloads.Count > 0;

    /// <summary>« Envoi : 3/5 fichiers » (lot en cours).</summary>
    public string UploadSummaryText => Summary(Uploads.Where(u => u.Batch == _uploadBatch && u.Status != UploadStatus.Canceled)
        .Select(u => (u.Status == UploadStatus.Completed, u.Size, u.Progress)).ToList(), "Envoi", out _);
    public double UploadSummaryPercent { get { Summary(Uploads.Where(u => u.Batch == _uploadBatch && u.Status != UploadStatus.Canceled)
        .Select(u => (u.Status == UploadStatus.Completed, u.Size, u.Progress)).ToList(), "", out var pct); return pct; } }

    public string DownloadSummaryText => Summary(Downloads.Where(d => d.Batch == _downloadBatch && d.Status != DownloadStatus.Canceled)
        .Select(d => (d.Status == DownloadStatus.Completed, d.Size, d.Progress)).ToList(), "Téléchargement", out _);
    public double DownloadSummaryPercent { get { Summary(Downloads.Where(d => d.Batch == _downloadBatch && d.Status != DownloadStatus.Canceled)
        .Select(d => (d.Status == DownloadStatus.Completed, d.Size, d.Progress)).ToList(), "", out var pct); return pct; } }

    /// <summary>Texte « Libellé : n/total fichiers — 70 % » ; pourcentage pondéré par la taille des fichiers.</summary>
    private static string Summary(List<(bool Done, long Size, double Progress)> items, string label, out double percent)
    {
        var total = items.Count;
        var done = items.Count(i => i.Done);
        long bytes = items.Sum(i => Math.Max(i.Size, 1));
        double sent = items.Sum(i => Math.Max(i.Size, 1) * (i.Done ? 100 : i.Progress) / 100.0);
        percent = bytes > 0 ? Math.Min(100, sent * 100.0 / bytes) : 0;
        return total == 0 ? string.Empty : $"{label} : {done}/{total} fichier{(total > 1 ? "s" : "")} — {percent:0} %";
    }

    private void RaiseTransferSummary()
    {
        OnPropertyChanged(nameof(HasActiveUploads));
        OnPropertyChanged(nameof(HasActiveDownloads));
        OnPropertyChanged(nameof(HasActiveTransfers));
        OnPropertyChanged(nameof(HasTransferHistory));
        OnPropertyChanged(nameof(UploadSummaryText));
        OnPropertyChanged(nameof(UploadSummaryPercent));
        OnPropertyChanged(nameof(DownloadSummaryText));
        OnPropertyChanged(nameof(DownloadSummaryPercent));
    }

    /// <summary>Rafraîchit l'indicateur global ~3 fois par seconde tant qu'un transfert tourne.</summary>
    private void EnsureTransferTimer()
    {
        if (_transferTimer is null)
        {
            _transferTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _transferTimer.Tick += (_, _) =>
            {
                RaiseTransferSummary();
                if (!HasActiveTransfers) _transferTimer!.Stop();
            };
        }
        _transferTimer.Start();
        RaiseTransferSummary();
    }

    /// <summary>Nouveau lot si rien n'était en cours (la progression « 3/5 » repart de zéro).</summary>
    private int NextUploadBatch() => HasActiveUploads ? _uploadBatch : ++_uploadBatch;
    private int NextDownloadBatch() => HasActiveDownloads ? _downloadBatch : ++_downloadBatch;

    /// <summary>« Vider » : retire de la file tout ce qui est terminé (réussi, échoué, annulé). Les transferts actifs restent.</summary>
    private void ClearQueue()
    {
        for (var i = Uploads.Count - 1; i >= 0; i--)
            if (!Uploads[i].IsActive) Uploads.RemoveAt(i);
        for (var i = Downloads.Count - 1; i >= 0; i--)
            if (!Downloads[i].IsActive) Downloads.RemoveAt(i);
        RaiseTransferSummary();
    }

    private void CancelAllTransfers()
    {
        var active = Uploads.Count(u => u.IsActive) + Downloads.Count(d => d.IsActive);
        if (active == 0) return;
        if (!_dialogs.Confirm("Tout annuler", $"Annuler les {active} transfert(s) en cours ou en attente ?", "Tout annuler", destructive: true))
            return;
        foreach (var u in Uploads.Where(u => u.IsActive).ToList()) CancelUpload(u);
        foreach (var d in Downloads.Where(d => d.IsActive).ToList()) CancelDownload(d);
        RaiseTransferSummary();
    }

    // ----- Téléchargement : pause / reprise / annulation -----
    private void PauseDownload(DownloadItemViewModel? item)
    {
        if (item is null || !item.CanPause) return;
        item.Status = DownloadStatus.Paused;
        item.Cts.Cancel(); // le fichier partiel est gardé : la reprise demandera seulement la suite
    }

    private void ResumeDownload(DownloadItemViewModel? item)
    {
        if (item is null || !item.CanResume) return;
        item.ResetCts();
        item.ErrorMessage = null;
        item.Status = DownloadStatus.Pending;
        if (item.Group is { IsFinalized: true } g && (Directory.Exists(g.StagingPath) || File.Exists(g.StagingPath)))
            g.IsFinalized = false; // l'élément pourra prendre son vrai nom une fois complété
        IsQueueOpen = true;
        EnsureTransferTimer();
        _ = ProcessDownloadQueueAsync();
    }

    private void CancelDownload(DownloadItemViewModel? item)
    {
        if (item is null || !item.CanCancel) return;
        var wasRunning = item.Status == DownloadStatus.Downloading;
        item.Status = DownloadStatus.Canceled;
        item.Cts.Cancel();
        if (!wasRunning)
        {
            TryDeleteFile(item.LocalPath);
            if (item.Group is { IsFinalized: false, IsFinished: true } g) FinalizeDownloadGroup(g);
        }
        // En cours : la boucle de téléchargement supprime le fichier partiel à l'arrêt.
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort */ }
    }
    public RelayCommand<UploadItemViewModel?> CancelUploadCommand { get; }
    public RelayCommand<UploadItemViewModel?> PauseUploadCommand { get; }
    public AsyncRelayCommand<UploadItemViewModel?> ResumeUploadCommand { get; }
    public RelayCommand CancelOpenCommand { get; }
    public RelayCommand ZoomInCommand { get; }
    public RelayCommand ZoomOutCommand { get; }
    public RelayCommand<FileEntryViewModel?> CutCommand { get; }
    public RelayCommand<FileEntryViewModel?> CopyCommand { get; }
    public AsyncRelayCommand PasteCommand { get; }
    public RelayCommand<FileEntryViewModel?> ShowPropertiesCommand { get; }

    // ----- Collections -----
    public ObservableCollection<FileEntryViewModel> Entries { get; } = new();
    public ObservableCollection<BreadcrumbItem> Breadcrumb { get; } = new();
    public ObservableCollection<UploadItemViewModel> Uploads { get; } = new();
    public ObservableCollection<DownloadItemViewModel> Downloads { get; } = new();

    // ----- État -----
    [ObservableProperty] private string _currentPath = "/";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isGridView;
    /// <summary>File « Transferts » (envois + téléchargements) affichée.</summary>
    [ObservableProperty] private bool _isQueueOpen;

    /// <summary>File « Transferts » en plein écran (masque la liste des fichiers).</summary>
    [ObservableProperty] private bool _isQueueFullScreen;

    /// <summary>Vrai pendant un chargement annulable (prévisualisation / ouverture d'un fichier).</summary>
    [ObservableProperty] private bool _isLoadingContent;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _hasClipboard;
    [ObservableProperty] private FolderAccessLevel _currentAccess = FolderAccessLevel.None;
    [ObservableProperty] private string _emptyMessage = "Ce dossier est vide.";

    private SortField _sortField = SortField.Name;
    private bool _sortAscending = true;

    public bool IsAdmin => _session.IsAdmin;
    public bool HasSelection => SelectedCount > 0;
    public bool CanWriteCurrent => _session.IsAdmin || CurrentAccess.CanWrite();
    public bool CanReadCurrent => _session.IsAdmin || CurrentAccess.CanRead();
    public bool CanManageCurrent { get; private set; }
    public bool IsEntriesEmpty => Entries.Count == 0 && !IsBusy;
    public bool HasActiveUploads => Uploads.Any(u => u.IsActive);
    public bool HasActiveDownloads => Downloads.Any(d => d.IsActive);
    public string CurrentAccessLabel => CurrentAccess switch
    {
        FolderAccessLevel.Owner => "Propriétaire",
        FolderAccessLevel.Write => "Écriture",
        FolderAccessLevel.Read => "Lecture seule",
        FolderAccessLevel.Traverse => "Dossier de passage",
        _ => _session.IsAdmin ? "Administrateur" : "Aucun accès"
    };

    // =====================================================================
    //  Chargement initial / arbre des dossiers
    // =====================================================================

    public async Task InitializeAsync()
    {
        await LoadAccessAsync();

        // Comportement automatique : premier dossier attribué (racine FTP pour l'admin).
        var auto = _session.IsAdmin
            ? FtpPathUtil.Normalize(_configService.Current.FtpRootPath)
            : _userRoots.FirstOrDefault() ?? FtpPathUtil.Normalize(_configService.Current.FtpRootPath);

        // Priorité : chemin par défaut (fixé par un admin) -> automatique. Le dernier chemin
        // visité n'est volontairement PAS restauré à l'ouverture : avec plusieurs connexions
        // FTP il peut appartenir à un autre serveur, et l'arborescence doit repartir de zéro.
        var start = auto;
        foreach (var candidate in new[] { _session.CurrentUser?.DefaultPath })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var path = FtpPathUtil.Normalize(candidate);
            if (AccessForPath(path) == FolderAccessLevel.None) continue;
            try
            {
                if (!await _ftp.DirectoryExistsAsync(path)) continue;
            }
            catch
            {
                continue;
            }
            start = path;
            break;
        }

        await NavigateToAsync(start);
    }

    /// <summary>
    /// Charge les dossiers accessibles (droits « couloir ») utilisés par tous les contrôles d'accès,
    /// et les dossiers racines de l'utilisateur (point de départ). Anciennement : construction de l'arbre.
    /// </summary>
    public async Task LoadAccessAsync()
    {
        try
        {
            if (_session.IsAdmin)
            {
                var all = await _db.GetAllFoldersAsync();
                _accessible = all.Select(f => (f, FolderAccessLevel.Owner)).ToList();
                _userRoots = new List<string>();
            }
            else
            {
                _accessible = (await _db.GetAccessibleFoldersAsync(_session.UserId)).ToList();
                var accessibleIds = _accessible.Select(a => a.Folder.Id).ToHashSet();
                // Racines = dossiers accessibles dont le parent n'est pas lui-même accessible.
                _userRoots = _accessible
                    .Where(a => a.Folder.ParentId is not int pid || !accessibleIds.Contains(pid))
                    .OrderBy(a => a.Folder.Name)
                    .Select(a => a.Folder.FtpPath)
                    .ToList();
            }
        }
        catch (Exception ex)
        {
            _notify.Error("Chargement des droits d'accès impossible", ex.Message);
        }
    }

    /// <summary>Dossiers racines accessibles à l'utilisateur (vide pour un admin).</summary>
    private List<string> _userRoots = new();

    // =====================================================================
    //  Navigation FTP
    // =====================================================================

    private bool CanNavigateUp() =>
        !IsBusy && CurrentPath != BreadcrumbRootFor(CurrentPath);

    private async Task NavigateUpAsync()
    {
        var root = BreadcrumbRootFor(CurrentPath);
        if (CurrentPath == root) return;
        await NavigateToAsync(FtpPathUtil.GetParent(CurrentPath));
    }

    private async Task NavigateToAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        path = FtpPathUtil.Normalize(path);
        if (IsSearching) CancelSearch();

        if (!_session.IsAdmin && AccessForPath(path) == FolderAccessLevel.None)
        {
            _notify.Warning("Accès refusé", "Vous n'avez pas accès à ce dossier.");
            return;
        }

        IsBusy = true;
        try
        {
            var entries = await _ftp.ListAsync(path);

            // Alimente l'historique (sauf refresh, navigation d'historique ou 1er chargement).
            if (!_isHistoryNavigation && _hasNavigated && CurrentPath != path)
            {
                _backHistory.Push(CurrentPath);
                _forwardHistory.Clear();
            }
            _hasNavigated = true;

            CurrentPath = path;
            CurrentAccess = AccessForPath(path);
            await UpdateManageStateAsync(path);
            BuildBreadcrumb(path);

            // En mode « couloir » (ancêtre d'un dossier autorisé), on ne montre que
            // les sous-dossiers menant à un dossier autorisé : ni les autres dossiers,
            // ni les fichiers du dossier de passage.
            var corridorOnly = !_session.IsAdmin && CurrentAccess == FolderAccessLevel.Traverse;

            _allEntries.Clear();
            foreach (var e in entries)
            {
                if (corridorOnly && (!e.IsDirectory || !IsCorridorDirectory(e.FullPath)))
                    continue;

                var vm = new FileEntryViewModel(e);
                vm.PropertyChanged += EntryPropertyChanged;
                _allEntries.Add(vm);
            }

            EmptyMessage = corridorOnly
                ? "Vous n'avez accès qu'à certains dossiers de ce chemin."
                : "Ce dossier est vide.";

            IsSearchResults = false;    // (avant SearchText : évite de relancer le dossier)
            SearchText = string.Empty; // on repart d'une recherche vierge à chaque dossier
            ApplyFilterAndSort();
            StartThumbnailLoading();
            _ = SaveLastPathAsync(path); // mémorisé pour la prochaine connexion (PC ou mobile)
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _notify.Error("Navigation impossible", ex.Message);
        }
        finally
        {
            IsBusy = false;
            RaiseContextChanged();
        }
    }

    private Task RefreshAsync() => NavigateToAsync(CurrentPath);

    private async Task NavigateBackAsync()
    {
        if (_backHistory.Count == 0) return;
        var target = _backHistory.Pop();
        _forwardHistory.Push(CurrentPath);
        _isHistoryNavigation = true;
        try
        {
            await NavigateToAsync(target);
        }
        finally
        {
            _isHistoryNavigation = false;
        }
    }

    private async Task NavigateForwardAsync()
    {
        if (_forwardHistory.Count == 0) return;
        var target = _forwardHistory.Pop();
        _backHistory.Push(CurrentPath);
        _isHistoryNavigation = true;
        try
        {
            await NavigateToAsync(target);
        }
        finally
        {
            _isHistoryNavigation = false;
        }
    }

    private async Task SaveLastPathAsync(string path)
    {
        try
        {
            await _db.UpdateUserLastPathAsync(_session.UserId, path);
        }
        catch
        {
            // Mémorisation best-effort : ne doit jamais gêner la navigation.
        }
    }

    private void BuildBreadcrumb(string path)
    {
        Breadcrumb.Clear();
        var root = BreadcrumbRootFor(path);
        var items = FtpPathUtil.Breadcrumb(path, root).ToList();
        for (var i = 0; i < items.Count; i++)
        {
            Breadcrumb.Add(new BreadcrumbItem
            {
                Name = items[i].Name,
                Path = items[i].Path,
                IsLast = i == items.Count - 1
            });
        }
    }

    private string BreadcrumbRootFor(string path)
    {
        // Racine FTP pour tout le monde : l'utilisateur peut ainsi remonter le
        // « couloir » (patate/eco+/…) jusqu'à ses dossiers autorisés.
        return FtpPathUtil.Normalize(_configService.Current.FtpRootPath);
    }

    /// <summary>
    /// Niveau d'accès effectif sur un chemin :
    /// - <b>Owner/Write/Read</b> si le chemin est dans un dossier autorisé (ou un de ses descendants) ;
    /// - <b>Traverse</b> si le chemin est un ancêtre d'un dossier autorisé (couloir vers celui-ci) ;
    /// - <b>None</b> sinon.
    /// </summary>
    private FolderAccessLevel AccessForPath(string path)
    {
        if (_session.IsAdmin) return FolderAccessLevel.Owner;

        // 1) Chemin situé dans un dossier autorisé (ou un descendant) -> accès complet hérité.
        var best = FolderAccessLevel.None;
        foreach (var (folder, access) in _accessible)
        {
            if (FtpPathUtil.IsWithin(path, folder.FtpPath) && access > best)
                best = access;
        }
        if (best != FolderAccessLevel.None) return best;

        // 2) Chemin ancêtre d'un dossier autorisé -> simple traversée (couloir).
        foreach (var (folder, _) in _accessible)
        {
            if (FtpPathUtil.IsWithin(folder.FtpPath, path) && folder.FtpPath != FtpPathUtil.Normalize(path))
                return FolderAccessLevel.Traverse;
        }

        return FolderAccessLevel.None;
    }

    /// <summary>Vrai si <paramref name="dirPath"/> est un dossier du couloir (ancêtre ou égal d'un dossier autorisé).</summary>
    private bool IsCorridorDirectory(string dirPath)
    {
        dirPath = FtpPathUtil.Normalize(dirPath);
        foreach (var (folder, _) in _accessible)
        {
            if (FtpPathUtil.IsWithin(folder.FtpPath, dirPath)) // le dossier autorisé est dans/égal à dirPath
                return true;
        }
        return false;
    }

    private Task UpdateManageStateAsync(string path)
    {
        // Gérer les accès : admin partout, sinon le propriétaire de l'espace (son home et tout ce qu'il contient).
        CanManageCurrent = _session.IsAdmin || AccessForPath(path) == FolderAccessLevel.Owner;
        ManageAccessCommand.NotifyCanExecuteChanged();
        return Task.CompletedTask;
    }

    // =====================================================================
    //  Recherche / tri
    // =====================================================================

    partial void OnSearchTextChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) CancelSearch();
        // Effacer la recherche pendant l'affichage de résultats : retour au dossier.
        if (IsSearchResults && string.IsNullOrWhiteSpace(value))
        {
            _ = CloseSearchAsync();
            return;
        }
        ApplyFilterAndSort();
    }

    /// <summary>Recherche par nom dans <paramref name="scope"/> et tous ses sous-dossiers (Entrée dans la recherche).</summary>
    private async Task RunGlobalSearchAsync(string scope)
    {
        var q = SearchText.Trim();
        if (q.Length < 2)
        {
            _notify.Info("Recherche", "Tapez au moins 2 caractères.");
            return;
        }

        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        IsSearching = true;
        IsBusy = true;
        try
        {
            var (results, truncated) = await _ftp.SearchAsync(q, scope, cts.Token);
            // Annulée entre-temps (texte effacé, autre dossier, autre page) : on n'affiche rien.
            if (cts.IsCancellationRequested) return;

            _thumbCts?.Cancel();
            _allEntries.Clear();
            foreach (var e in results)
            {
                var vm = new FileEntryViewModel(e) { LocationText = FtpPathUtil.ToDisplay(FtpPathUtil.GetParent(e.FullPath)) };
                vm.PropertyChanged += EntryPropertyChanged;
                _allEntries.Add(vm);
            }

            var root = FtpPathUtil.Normalize(_configService.Current.FtpRootPath);
            var where = scope == root ? "tout le drive" : $"« {FtpPathUtil.GetName(scope)} » et ses sous-dossiers";
            SearchResultsTitle = results.Count == 0
                ? $"Aucun résultat pour « {q} » dans {where}"
                : $"{results.Count}{(truncated ? "+" : "")} résultat(s) pour « {q} » dans {where}"
                  + (truncated ? " — affinez la recherche pour tout voir" : "");
            CanWidenSearch = scope != root;
            EmptyMessage = "Aucun résultat.";
            IsSearchResults = true;
            SelectedCount = 0;
            ApplyFilterAndSort();
            StartThumbnailLoading();
        }
        catch (OperationCanceledException)
        {
            // Recherche annulée : rien à signaler.
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested) _notify.Error("Recherche impossible", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
                IsSearching = false;
                IsBusy = false;
                RaiseContextChanged();
            }
            cts.Dispose();
        }
    }

    private async Task CloseSearchAsync()
    {
        IsSearchResults = false;
        SearchText = string.Empty;
        await NavigateToAsync(CurrentPath);
    }

    /// <summary>Ouvre le dossier qui contient un résultat de recherche, et le sélectionne.</summary>
    private async Task OpenLocationAsync(FileEntryViewModel? entry)
    {
        if (entry is null) return;
        var name = entry.Name;
        await NavigateToAsync(FtpPathUtil.GetParent(entry.FullPath));
        var target = _allEntries.FirstOrDefault(e => e.Name == name);
        if (target is not null) target.IsSelected = true;
    }

    private void SetSort(string? field)
    {
        if (!Enum.TryParse<SortField>(field, out var parsed)) return;
        if (_sortField == parsed) _sortAscending = !_sortAscending;
        else { _sortField = parsed; _sortAscending = true; }
        ApplyFilterAndSort();
    }

    private void ApplyFilterAndSort()
    {
        IEnumerable<FileEntryViewModel> query = _allEntries;

        if (!IsSearchResults && !string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            query = query.Where(e => e.Name.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        // Dossiers d'abord, puis tri sur le champ choisi.
        Comparison<FileEntryViewModel> comparison = _sortField switch
        {
            SortField.Modified => (a, b) => a.Modified.CompareTo(b.Modified),
            SortField.Size => (a, b) => a.Size.CompareTo(b.Size),
            SortField.Kind => (a, b) => string.Compare(a.KindText, b.KindText, StringComparison.OrdinalIgnoreCase),
            _ => (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
        };

        var list = query.ToList();
        list.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            var r = comparison(a, b);
            return _sortAscending ? r : -r;
        });

        Entries.Clear();
        foreach (var e in list) Entries.Add(e);
        OnPropertyChanged(nameof(IsEntriesEmpty));
    }

    // =====================================================================
    //  Vignettes (chargées en tâche de fond)
    // =====================================================================

    private void StartThumbnailLoading()
    {
        _thumbCts?.Cancel();
        _thumbCts = new CancellationTokenSource();
        var ct = _thumbCts.Token;
        var targets = _allEntries.Where(e => e.CanHaveThumbnail).ToList();

        _ = Task.Run(async () =>
        {
            foreach (var entry in targets)
            {
                if (ct.IsCancellationRequested) return;
                var thumb = await _thumbnails.LoadImageThumbnailAsync(entry.Entry, ct: ct);
                if (thumb is not null && !ct.IsCancellationRequested)
                    App.Dispatch(() => entry.Thumbnail = thumb);
            }
        }, ct);
    }

    // =====================================================================
    //  Sélection
    // =====================================================================

    private void EntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileEntryViewModel.IsSelected))
        {
            SelectedCount = _allEntries.Count(x => x.IsSelected);
            RaiseContextChanged();
        }
    }

    private IReadOnlyList<FileEntryViewModel> SelectedEntries => _allEntries.Where(e => e.IsSelected).ToList();

    private void RaiseContextChanged()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanWriteCurrent));
        OnPropertyChanged(nameof(CanReadCurrent));
        OnPropertyChanged(nameof(CanManageCurrent));
        OnPropertyChanged(nameof(CurrentAccessLabel));
        OnPropertyChanged(nameof(IsEntriesEmpty));
        OnPropertyChanged(nameof(HasActiveUploads));
        OnPropertyChanged(nameof(HasActiveDownloads));
        NewFolderCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        DownloadSelectedCommand.NotifyCanExecuteChanged();
        UploadFilesCommand.NotifyCanExecuteChanged();
        PasteCommand.NotifyCanExecuteChanged();
        ManageAccessCommand.NotifyCanExecuteChanged();
        NavigateUpCommand.NotifyCanExecuteChanged();
        NavigateBackCommand.NotifyCanExecuteChanged();
        NavigateForwardCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value) => RaiseContextChanged();
    partial void OnCurrentAccessChanged(FolderAccessLevel value) => RaiseContextChanged();
    partial void OnHasClipboardChanged(bool value) => PasteCommand.NotifyCanExecuteChanged();

    // =====================================================================
    //  Ouverture / prévisualisation
    // =====================================================================

    private async Task OpenEntryAsync(FileEntryViewModel? entry)
    {
        if (entry is null) return;
        if (entry.IsDirectory)
        {
            await NavigateToAsync(entry.FullPath);
            return;
        }

        if (entry.Kind == FileKind.Image)
        {
            await PreviewAsync(entry);
            return;
        }

        await OpenFileExternallyAsync(entry);
    }

    private async Task PreviewAsync(FileEntryViewModel? entry)
    {
        if (entry is null || entry.IsDirectory) return;
        if (entry.Kind != FileKind.Image)
        {
            await OpenFileExternallyAsync(entry);
            return;
        }

        try
        {
            IsBusy = true;
            IsLoadingContent = true;
            _openCts = new CancellationTokenSource();
            var temp = Path.Combine(Path.GetTempPath(), "DoodleDrive", "preview");
            Directory.CreateDirectory(temp);
            var local = Path.Combine(temp, entry.Name);
            var ok = await _ftp.DownloadAsync(entry.FullPath, local, null, _openCts.Token);
            if (!ok) { _notify.Error("Prévisualisation impossible", entry.Name); return; }

            var window = new PreviewWindow(entry.Name, local);
            App.SetOwner(window);
            window.Show();
        }
        catch (OperationCanceledException)
        {
            // Chargement annulé par l'utilisateur : rien à signaler.
        }
        catch (Exception ex)
        {
            _notify.Error("Prévisualisation impossible", ex.Message);
        }
        finally
        {
            _openCts?.Dispose();
            _openCts = null;
            IsLoadingContent = false;
            IsBusy = false;
        }
    }

    private async Task OpenFileExternallyAsync(FileEntryViewModel entry)
    {
        try
        {
            IsBusy = true;
            IsLoadingContent = true;
            _openCts = new CancellationTokenSource();
            var temp = Path.Combine(Path.GetTempPath(), "DoodleDrive", "open");
            Directory.CreateDirectory(temp);
            var local = Path.Combine(temp, entry.Name);
            var ok = await _ftp.DownloadAsync(entry.FullPath, local, null, _openCts.Token);
            if (!ok) { _notify.Error("Ouverture impossible", entry.Name); return; }

            Process.Start(new ProcessStartInfo(local) { UseShellExecute = true });
        }
        catch (OperationCanceledException)
        {
            // Chargement annulé par l'utilisateur : rien à signaler.
        }
        catch (Exception ex)
        {
            _notify.Error("Ouverture impossible", ex.Message);
        }
        finally
        {
            _openCts?.Dispose();
            _openCts = null;
            IsLoadingContent = false;
            IsBusy = false;
        }
    }

    // =====================================================================
    //  Opérations dossiers/fichiers
    // =====================================================================

    private async Task NewFolderAsync()
    {
        var name = _dialogs.Prompt("Nouveau dossier", "Nom du dossier :", "Nouveau dossier");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = SanitizeName(name);

        var remotePath = FtpPathUtil.Combine(CurrentPath, name);
        try
        {
            IsBusy = true;
            if (await _ftp.DirectoryExistsAsync(remotePath))
            {
                _notify.Warning("Dossier existant", $"« {name} » existe déjà ici.");
                return;
            }

            await _ftp.CreateDirectoryAsync(remotePath);
            await RegisterFolderAsync(remotePath);
            _notify.Success("Dossier créé", name);
            await NavigateToAsync(CurrentPath);
            await LoadAccessAsync();
        }
        catch (Exception ex)
        {
            _notify.Error("Création impossible", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<int?> RegisterFolderAsync(string remotePath)
    {
        try
        {
            var existing = await _db.GetFolderByPathAsync(remotePath);
            if (existing is not null) return existing.Id;

            var parentPath = FtpPathUtil.GetParent(remotePath);
            var parent = parentPath == remotePath ? null : await _db.GetFolderByPathAsync(parentPath);
            return await _db.CreateFolderAsync(FtpPathUtil.GetName(remotePath), remotePath, parent?.Id, _session.UserId);
        }
        catch (Exception ex)
        {
            _notify.Warning("Enregistrement du dossier en base incomplet", ex.Message);
            return null;
        }
    }

    private async Task RenameAsync(FileEntryViewModel? entry)
    {
        if (entry is null || !CanWriteCurrent) return;

        var newName = _dialogs.Prompt("Renommer", "Nouveau nom :", entry.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName == entry.Name) return;
        newName = SanitizeName(newName);

        var oldPath = entry.FullPath;
        var newPath = FtpPathUtil.Combine(CurrentPath, newName);
        try
        {
            IsBusy = true;
            await _ftp.RenameAsync(oldPath, newPath);

            if (entry.IsDirectory)
            {
                var folder = await _db.GetFolderByPathAsync(oldPath);
                if (folder is not null)
                    await _db.RenameFolderAsync(folder.Id, oldPath, newPath, newName);
            }

            _notify.Success("Renommé", newName);
            await NavigateToAsync(CurrentPath);
            await LoadAccessAsync();
        }
        catch (Exception ex)
        {
            _notify.Error("Renommage impossible", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeleteSelectedAsync()
    {
        var items = SelectedEntries;
        if (items.Count == 0 || !CanWriteCurrent) return;

        var label = items.Count == 1 ? $"« {items[0].Name} »" : $"{items.Count} éléments";
        if (!_dialogs.Confirm("Mettre à la corbeille",
                $"Mettre {label} à la corbeille ?\n\nVous pourrez restaurer pendant 30 jours depuis l'onglet Corbeille.",
                "Mettre à la corbeille", destructive: true))
            return;

        // Un dossier supprimé est-il lié à une synchronisation ? Si oui, proposer de la retirer aussi.
        var deletedDirs = items.Where(i => i.IsDirectory).Select(i => FtpPathUtil.Normalize(i.FullPath)).ToList();
        var affectedSyncs = new List<ApiSyncFolder>();
        var removeSyncs = false;
        if (deletedDirs.Count > 0)
        {
            try
            {
                var syncs = await _db.GetSyncFoldersAsync();
                affectedSyncs = syncs.Where(s => deletedDirs.Any(d =>
                    FtpPathUtil.Normalize(s.RemotePath) == d || FtpPathUtil.IsWithin(s.RemotePath, d))).ToList();
            }
            catch { /* info indisponible : on ne bloque pas la suppression */ }

            if (affectedSyncs.Count > 0)
            {
                var machines = affectedSyncs.Select(s => s.MachineName).Distinct().ToList();
                var detail = affectedSyncs.Count == 1
                    ? $"Une synchronisation (machine « {machines[0]} ») est liée à cet emplacement."
                    : $"{affectedSyncs.Count} synchronisations (machines : {string.Join(", ", machines)}) sont liées à cet emplacement.";
                removeSyncs = _dialogs.Confirm("Synchronisation liée",
                    $"{detail}\n\nRetirer aussi la/les synchronisation(s) ? Les dossiers locaux sur les machines ne sont pas supprimés.",
                    "Retirer la synchro", destructive: true);
            }
        }

        IsBusy = true;
        var errors = 0;
        foreach (var item in items)
        {
            try
            {
                if (item.IsDirectory)
                {
                    await _ftp.DeleteDirectoryAsync(item.FullPath);
                    await _db.DeleteFoldersByPathAsync(item.FullPath);
                }
                else
                {
                    await _ftp.DeleteFileAsync(item.FullPath);
                }
            }
            catch (Exception ex)
            {
                errors++;
                _notify.Error("Suppression impossible", $"{item.Name} : {ex.Message}");
            }
        }
        IsBusy = false;

        if (removeSyncs)
        {
            foreach (var s in affectedSyncs)
            {
                try { await _db.DeleteSyncFolderAsync(s.Id); }
                catch (Exception ex) { _notify.Error("Retrait de la synchro impossible", ex.Message); }
            }
            _notify.Info("Synchronisation retirée", $"{affectedSyncs.Count} synchronisation(s) retirée(s).");
        }

        if (errors == 0) _notify.Success("Mis à la corbeille", label);
        await NavigateToAsync(CurrentPath);
        await LoadAccessAsync();
    }

    private async Task DownloadSelectedAsync()
    {
        var items = SelectedEntries;
        if (items.Count == 0) return;

        var dest = _dialogs.PickDownloadFolder(_configService.Current.LastDownloadFolder);
        if (dest is null) return;

        var c = _configService.Current;
        c.LastDownloadFolder = dest;
        _configService.Save(c);

        // Construit la file (les dossiers sont explorés récursivement). On n'active pas
        // IsBusy : la navigation reste libre pendant que la file se télécharge en fond.
        // Chaque élément choisi est d'abord écrit sous un nom réservé « Nom.doodle » (dossier ou
        // fichier), puis renommé seulement quand il est complet (FinalizeDownloadGroup).
        var newItems = new List<DownloadItemViewModel>();
        var groups = new List<DownloadGroup>();
        try
        {
            foreach (var item in items)
            {
                var group = new DownloadGroup(Path.Combine(dest, item.Name), item.IsDirectory);
                // Reste d'un essai interrompu : on repart de zéro.
                if (File.Exists(group.StagingPath)) File.Delete(group.StagingPath);
                else if (Directory.Exists(group.StagingPath)) Directory.Delete(group.StagingPath, recursive: true);
                groups.Add(group);
                if (item.IsDirectory)
                    await EnqueueDownloadDirectoryAsync(item.FullPath, group.StagingPath, newItems, group);
                else
                    newItems.Add(new DownloadItemViewModel(item.FullPath, group.StagingPath, item.Name, group, item.Size));
            }
        }
        catch (Exception ex)
        {
            _notify.Error("Préparation du téléchargement impossible", ex.Message);
            return;
        }

        // Dossiers vides : rien à attendre, ils prennent leur nom tout de suite.
        foreach (var g in groups.Where(g => g.Items.Count == 0)) FinalizeDownloadGroup(g);

        if (newItems.Count == 0) return;
        var batch = NextDownloadBatch();
        foreach (var it in newItems) { it.Batch = batch; Downloads.Add(it); }
        IsQueueOpen = true;
        EnsureTransferTimer();
        _ = ProcessDownloadQueueAsync();
    }

    private async Task EnqueueDownloadDirectoryAsync(string remoteDir, string localDir, List<DownloadItemViewModel> sink,
        DownloadGroup? group = null)
    {
        Directory.CreateDirectory(localDir);
        var entries = await _ftp.ListAsync(remoteDir);
        foreach (var e in entries)
        {
            if (e.IsDirectory)
                await EnqueueDownloadDirectoryAsync(e.FullPath, Path.Combine(localDir, e.Name), sink, group);
            else
                sink.Add(new DownloadItemViewModel(e.FullPath, Path.Combine(localDir, e.Name), e.Name, group, e.Size));
        }
    }

    /// <summary>
    /// Élément complet : « Nom.doodle » prend son vrai nom (ou « Nom (2) » si le nom est déjà pris).
    /// En cas d'échec, on garde « Nom.doodle » : visiblement incomplet, et relancer le téléchargement le remplace.
    /// </summary>
    private void FinalizeDownloadGroup(DownloadGroup g)
    {
        if (g.IsFinalized) return;
        g.IsFinalized = true;
        var name = Path.GetFileName(g.FinalPath);
        if (g.AllCanceled)
        {
            try
            {
                if (Directory.Exists(g.StagingPath)) Directory.Delete(g.StagingPath, recursive: true);
                else if (File.Exists(g.StagingPath)) File.Delete(g.StagingPath);
            }
            catch { /* best-effort */ }
            return;
        }
        if (g.HasFailures)
        {
            _notify.Warning("Téléchargement incomplet",
                $"« {name} » est resté sous le nom « {name}{DownloadGroup.Extension} » (des fichiers ont échoué). Relancez le téléchargement pour le compléter.");
            return;
        }
        try
        {
            var target = UniqueLocalPath(g.FinalPath, g.IsDirectory);
            if (g.IsDirectory) Directory.Move(g.StagingPath, target);
            else File.Move(g.StagingPath, target);
            if (target != g.FinalPath)
                _notify.Info("Nom déjà pris", $"« {name} » existait déjà : enregistré sous « {Path.GetFileName(target)} ».");
        }
        catch (Exception ex)
        {
            _notify.Error("Renommage impossible", $"{name}{DownloadGroup.Extension} : {ex.Message}");
        }
    }

    /// <summary>« Nom », sinon « Nom (2) », « Nom (3) »… (avant l'extension pour un fichier).</summary>
    private static string UniqueLocalPath(string path, bool isDirectory)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = isDirectory ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var ext = isDirectory ? string.Empty : Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    private async Task ProcessDownloadQueueAsync()
    {
        if (_isProcessingDownloads) return;
        _isProcessingDownloads = true;
        OnPropertyChanged(nameof(HasActiveDownloads));
        try
        {
            while (true)
            {
                var item = Downloads.FirstOrDefault(d => d.Status == DownloadStatus.Pending);
                if (item is null) break;

                item.Status = DownloadStatus.Downloading;
                var progress = new Progress<double>(p => { if (item.Status == DownloadStatus.Downloading) item.Progress = p; });
                try
                {
                    await _ftp.DownloadResumableAsync(item.RemotePath, item.LocalPath, progress, item.Cts.Token);
                    item.Progress = 100;
                    item.Status = DownloadStatus.Completed;
                }
                catch (OperationCanceledException)
                {
                    // Pause (fichier partiel gardé) ou annulation (fichier partiel supprimé).
                    if (item.Status == DownloadStatus.Downloading) item.Status = DownloadStatus.Canceled;
                    if (item.Status == DownloadStatus.Canceled) TryDeleteFile(item.LocalPath);
                }
                catch (Exception ex)
                {
                    item.ErrorMessage = ex.Message;
                    item.Status = DownloadStatus.Failed;
                }

                if (item.Group is { IsFinalized: false, IsFinished: true } g) FinalizeDownloadGroup(g);
            }

            // Bilan du lot en cours (l'historique de la file n'est plus vidé à la fermeture).
            var lot = Downloads.Where(d => d.Batch == _downloadBatch).ToList();
            var done = lot.Count(d => d.Status == DownloadStatus.Completed);
            var failed = lot.Count(d => d.Status == DownloadStatus.Failed);
            if (!Downloads.Any(d => d.IsActive) && done + failed > 0)
            {
                if (failed == 0) _notify.Success("Téléchargement terminé", $"{done} fichier(s) enregistré(s).");
                else _notify.Warning("Téléchargement terminé avec erreurs", $"{done} réussi(s), {failed} échoué(s).");
            }
        }
        finally
        {
            _isProcessingDownloads = false;
            OnPropertyChanged(nameof(HasActiveDownloads));
        }
    }

    // =====================================================================
    //  Déplacement interne (glisser-déposer d'une sélection vers un dossier)
    // =====================================================================

    /// <summary>
    /// Déplace des éléments (fichiers/dossiers) vers <paramref name="destDir"/> — appelé par la vue
    /// lors d'un glisser-déposer interne (sur un dossier de la grille ou un nœud de l'arbre).
    /// Ignore les éléments déjà dans la cible et refuse de déplacer un dossier dans lui-même.
    /// </summary>
    public async Task MoveEntriesAsync(IReadOnlyList<FileEntryViewModel> items, string destDir)
    {
        if (items is null || items.Count == 0) return;
        destDir = FtpPathUtil.Normalize(destDir);

        if (!_session.IsAdmin && !AccessForPath(destDir).CanWrite())
        {
            _notify.Warning("Déplacement refusé", "Vous n'avez pas les droits d'écriture sur le dossier de destination.");
            return;
        }

        var toMove = new List<FileEntryViewModel>();
        foreach (var item in items)
        {
            if (FtpPathUtil.GetParent(item.FullPath) == destDir) continue; // déjà dans la cible
            if (item.IsDirectory &&
                (FtpPathUtil.Normalize(item.FullPath) == destDir || FtpPathUtil.IsWithin(destDir, item.FullPath)))
            {
                _notify.Warning("Déplacement impossible", $"« {item.Name} » ne peut pas être déplacé dans lui-même.");
                continue;
            }
            toMove.Add(item);
        }
        if (toMove.Count == 0) return;

        IsBusy = true;
        var errors = 0;
        foreach (var item in toMove)
        {
            try
            {
                await _ftp.MoveAsync(item.FullPath, destDir);
            }
            catch (Exception ex)
            {
                errors++;
                _notify.Error("Déplacement impossible", $"{item.Name} : {ex.Message}");
            }
        }
        IsBusy = false;

        if (errors == 0)
            _notify.Success("Déplacé", toMove.Count == 1
                ? $"« {toMove[0].Name} » → {FtpPathUtil.GetName(destDir)}"
                : $"{toMove.Count} éléments → {FtpPathUtil.GetName(destDir)}");

        await NavigateToAsync(CurrentPath);
        await LoadAccessAsync();
    }

    // =====================================================================
    //  Presse-papiers : Couper / Copier / Coller
    // =====================================================================

    /// <summary>Éléments visés par une action : la sélection si l'élément en fait partie, sinon lui seul.</summary>
    private List<FileEntryViewModel> BuildActionSet(FileEntryViewModel? entry)
    {
        var sel = _allEntries.Where(e => e.IsSelected).ToList();
        if (entry is null) return sel;
        return entry.IsSelected && sel.Count > 0 ? sel : new List<FileEntryViewModel> { entry };
    }

    /// <summary>Affiche les métadonnées de la sélection (ou de l'élément visé).</summary>
    private void ShowProperties(FileEntryViewModel? entry)
    {
        var set = BuildActionSet(entry);
        if (set.Count == 0) return;
        var dialog = new PropertiesDialog(set);
        App.SetOwner(dialog);
        dialog.ShowDialog();
    }

    private void SetClipboard(FileEntryViewModel? entry, bool cut)
    {
        var set = BuildActionSet(entry);
        if (set.Count == 0) return;
        _clipboard.Clear();
        _clipboard.AddRange(set);
        _clipboardCut = cut;
        HasClipboard = true;
        _notify.Info(cut ? "Coupé" : "Copié",
            set.Count == 1 ? set[0].Name : $"{set.Count} éléments");
    }

    private async Task PasteAsync()
    {
        if (_clipboard.Count == 0) return;
        if (!CanWriteCurrent)
        {
            _notify.Warning("Collage refusé", "Vous n'avez pas les droits d'écriture ici.");
            return;
        }

        var items = _clipboard.ToList();
        if (_clipboardCut)
        {
            await MoveEntriesAsync(items, CurrentPath);
            _clipboard.Clear();
            HasClipboard = false; // couper = collage unique
        }
        else
        {
            await CopyEntriesAsync(items, CurrentPath);
        }
    }

    /// <summary>Copie des éléments vers <paramref name="destDir"/> (le serveur ajoute « (copie) » si conflit).</summary>
    public async Task CopyEntriesAsync(IReadOnlyList<FileEntryViewModel> items, string destDir)
    {
        if (items is null || items.Count == 0) return;
        destDir = FtpPathUtil.Normalize(destDir);

        if (!_session.IsAdmin && !AccessForPath(destDir).CanWrite())
        {
            _notify.Warning("Copie refusée", "Vous n'avez pas les droits d'écriture sur le dossier de destination.");
            return;
        }

        var toCopy = new List<FileEntryViewModel>();
        foreach (var item in items)
        {
            if (item.IsDirectory &&
                (FtpPathUtil.Normalize(item.FullPath) == destDir || FtpPathUtil.IsWithin(destDir, item.FullPath)))
            {
                _notify.Warning("Copie impossible", $"« {item.Name} » ne peut pas être copié dans lui-même.");
                continue;
            }
            toCopy.Add(item);
        }
        if (toCopy.Count == 0) return;

        IsBusy = true;
        var errors = 0;
        foreach (var item in toCopy)
        {
            try
            {
                await _ftp.CopyAsync(item.FullPath, destDir);
            }
            catch (Exception ex)
            {
                errors++;
                _notify.Error("Copie impossible", $"{item.Name} : {ex.Message}");
            }
        }
        IsBusy = false;

        if (errors == 0)
            _notify.Success("Copié", toCopy.Count == 1 ? $"« {toCopy[0].Name} »" : $"{toCopy.Count} éléments");

        await NavigateToAsync(CurrentPath);
        await LoadAccessAsync();
    }

    // =====================================================================
    //  Upload (sélecteur + glisser-déposer)
    // =====================================================================

    private async Task UploadFilesAsync()
    {
        var files = _dialogs.PickFilesToUpload();
        if (files is null || files.Length == 0) return;
        await HandleDropAsync(files);
    }

    /// <summary>Appelé par la vue lors d'un glisser-déposer (fichiers et/ou dossiers locaux).</summary>
    public async Task HandleDropAsync(IEnumerable<string> localPaths)
    {
        if (!CanWriteCurrent)
        {
            _notify.Warning("Envoi refusé", "Vous n'avez pas les droits d'écriture sur ce dossier.");
            return;
        }

        var newItems = new List<UploadItemViewModel>();
        foreach (var path in localPaths)
        {
            if (Directory.Exists(path))
                await EnqueueDirectoryAsync(path, CurrentPath, newItems);
            else if (File.Exists(path))
                newItems.Add(new UploadItemViewModel(path, FtpPathUtil.Combine(CurrentPath, Path.GetFileName(path)), Path.GetFileName(path)));
        }

        if (newItems.Count == 0) return;
        var batch = NextUploadBatch();
        foreach (var item in newItems) { item.Batch = batch; Uploads.Add(item); }
        IsQueueOpen = true;
        EnsureTransferTimer();
        await ProcessUploadQueueAsync();
    }

    /// <summary>Annule un envoi (supprime le fichier temporaire côté serveur).</summary>
    private void CancelUpload(UploadItemViewModel? item)
    {
        if (item is null) return;
        item.Status = UploadStatus.Canceled;
        item.Cts.Cancel();
        _ = _ftp.AbortUploadAsync(item.RemotePath, item.UploadId); // best-effort
    }

    /// <summary>Met un envoi en pause (garde la progression côté serveur pour reprendre).</summary>
    private void PauseUpload(UploadItemViewModel? item)
    {
        if (item is null) return;
        item.Status = UploadStatus.Paused;
        item.Cts.Cancel(); // arrête l'envoi en cours ; le .part serveur est conservé
    }

    /// <summary>Reprend un envoi en pause ou échoué (repart d'où le serveur s'était arrêté).</summary>
    private async Task ResumeUploadAsync(UploadItemViewModel? item)
    {
        if (item is null) return;
        item.ResetCts();
        item.ErrorMessage = null;
        item.Status = UploadStatus.Pending;
        IsQueueOpen = true;
        EnsureTransferTimer();
        await ProcessUploadQueueAsync();
    }

    private async Task EnqueueDirectoryAsync(string localDir, string remoteParent, List<UploadItemViewModel> sink)
    {
        var name = SanitizeName(Path.GetFileName(localDir.TrimEnd(Path.DirectorySeparatorChar)));
        var remoteDir = FtpPathUtil.Combine(remoteParent, name);
        try
        {
            await _ftp.CreateDirectoryAsync(remoteDir);
            await RegisterFolderAsync(remoteDir);
        }
        catch (Exception ex)
        {
            _notify.Error("Création de dossier distante impossible", ex.Message);
            return;
        }

        foreach (var file in Directory.GetFiles(localDir))
            sink.Add(new UploadItemViewModel(file, FtpPathUtil.Combine(remoteDir, Path.GetFileName(file)), Path.GetFileName(file)));

        foreach (var sub in Directory.GetDirectories(localDir))
            await EnqueueDirectoryAsync(sub, remoteDir, sink);
    }

    private async Task ProcessUploadQueueAsync()
    {
        if (_isProcessingUploads) return;
        _isProcessingUploads = true;
        try
        {
            while (true)
            {
                var item = Uploads.FirstOrDefault(u => u.Status == UploadStatus.Pending);
                if (item is null) break;

                item.Status = UploadStatus.Uploading;
                var progress = new Progress<double>(p => item.Progress = p);
                try
                {
                    await _ftp.UploadAsync(item.LocalPath, item.RemotePath, progress, null, item.UploadId, item.Cts.Token);
                    item.Progress = 100;
                    item.Status = UploadStatus.Completed;
                }
                catch (OperationCanceledException)
                {
                    // Pause / annulation demandée : le statut a déjà été posé par la commande.
                    if (item.Status == UploadStatus.Uploading) item.Status = UploadStatus.Canceled;
                }
                catch (Exception ex)
                {
                    item.ErrorMessage = ex.Message;
                    item.Status = UploadStatus.Failed;
                }

                // Rafraîchit si l'envoi (terminé) concerne le dossier courant.
                if (item.Status == UploadStatus.Completed && FtpPathUtil.GetParent(item.RemotePath) == CurrentPath)
                    await NavigateToAsync(CurrentPath);
            }

            var lot = Uploads.Where(u => u.Batch == _uploadBatch).ToList();
            var done = lot.Count(u => u.Status == UploadStatus.Completed);
            var failed = lot.Count(u => u.Status == UploadStatus.Failed);
            var stillActive = Uploads.Any(u => u.IsActive); // pauses éventuelles restantes
            if (!stillActive && done + failed > 0)
            {
                if (failed == 0) _notify.Success("Envoi terminé", $"{done} fichier(s) envoyé(s).");
                else _notify.Warning("Envoi terminé avec erreurs", $"{done} réussi(s), {failed} échoué(s).");
            }

            await LoadAccessAsync();
        }
        finally
        {
            _isProcessingUploads = false;
            OnPropertyChanged(nameof(HasActiveUploads));
        }
    }

    // =====================================================================
    //  Partage / permissions
    // =====================================================================

    private Task ManageAccessCurrentAsync() => OpenPermissionsForPathAsync(CurrentPath);

    private Task ManageAccessForEntryAsync(FileEntryViewModel? entry) =>
        entry is null || !entry.IsDirectory ? Task.CompletedTask : OpenPermissionsForPathAsync(entry.FullPath);

    /// <summary>
    /// Ouvre le panneau de partage pour un chemin FTP. En tant qu'admin, un dossier
    /// non encore enregistré en base est enregistré à la volée (permet d'attribuer
    /// n'importe quel dossier du disque à un utilisateur).
    /// </summary>
    private async Task OpenPermissionsForPathAsync(string path)
    {
        var folder = await EnsureManageableFolderAsync(path);
        if (folder is null)
        {
            _notify.Warning("Gestion des accès impossible",
                "Vous ne pouvez gérer les accès que des dossiers de votre espace (votre dossier personnel et ce qu'il contient).");
            return;
        }

        var vm = new PermissionsDialogViewModel(_db, _notify, _session, folder);
        await vm.LoadAsync();
        var dialog = new PermissionsDialog(vm);
        App.SetOwner(dialog);
        dialog.ShowDialog();

        // Le partage a pu changer l'accès d'utilisateurs : on rafraîchit l'arbre.
        await LoadAccessAsync();
    }

    private async Task<Folder?> EnsureManageableFolderAsync(string path)
    {
        // Admin : partout. Utilisateur : uniquement dans son espace (niveau « Propriétaire »).
        if (!_session.IsAdmin && AccessForPath(path) != FolderAccessLevel.Owner) return null;

        var folder = await _db.GetFolderByPathAsync(path);
        if (folder is not null) return folder;

        // Pas encore enregistré : dossier synthétique. L'API l'enregistre à la 1ère permission.
        return new Folder
        {
            Id = 0,
            Name = FtpPathUtil.GetName(path),
            FtpPath = FtpPathUtil.Normalize(path),
            OwnerId = _session.UserId
        };
    }

    // =====================================================================
    //  Divers
    // =====================================================================

    private void CopyPath(FileEntryViewModel? entry)
    {
        if (entry is not null) CopyToClipboard(entry.FullPath);
    }

    /// <summary>
    /// Crée un lien de partage public pour un fichier (aperçu ou téléchargement, avec
    /// expiration), l'enregistre en base et copie l'URL dans le presse-papiers.
    /// </summary>
    private async Task ShareAsync(FileEntryViewModel? entry)
    {
        if (entry is null) return;

        var baseUrl = _configService.Current.ShareBaseUrl?.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            _notify.Warning("Partage non configuré",
                "Renseignez l'URL du serveur de partage dans Paramètres (section Partage).");
            return;
        }

        var dialog = new ShareDialog(entry.Name, entry.IsDirectory);
        App.SetOwner(dialog);
        if (dialog.ShowDialog() != true) return;

        try
        {
            // Le serveur génère le jeton (via l'API) et l'enregistre.
            int? days = dialog.ExpiresAtUtc is { } e
                ? Math.Max(1, (int)Math.Ceiling((e - DateTime.UtcNow).TotalDays))
                : null;
            var token = await _db.CreateShareAsync(entry.FullPath, dialog.Mode, entry.IsDirectory, days,
                dialog.Password, dialog.MaxDownloads);

            // Lien personnalisé par utilisateur : /u/<identifiant>/<jeton>.
            var userSegment = Uri.EscapeDataString(
                string.IsNullOrWhiteSpace(_session.UserName) ? "user" : _session.UserName);
            var url = $"{baseUrl.TrimEnd('/')}/u/{userSegment}/{token}";
            CopyToClipboard(url);
            var kind = dialog.Mode switch { "download" => "Téléchargement", "upload" => "Boîte de dépôt", _ => "Aperçu" };
            if (dialog.Password is not null) kind += " · protégé par mot de passe";
            if (dialog.MaxDownloads is { } m) kind += $" · {m} téléchargement(s) max";
            _notify.Success("Lien de partage créé", $"{kind} — copié dans le presse-papiers.");
        }
        catch (Exception ex)
        {
            _notify.Error("Partage impossible", ex.Message);
        }
    }

    private void CopyToClipboard(string path)
    {
        try
        {
            System.Windows.Clipboard.SetText(path);
            _notify.Success("Chemin copié", path);
        }
        catch (Exception ex)
        {
            // Le presse-papiers Windows peut être momentanément verrouillé par une autre app.
            _notify.Error("Copie impossible", ex.Message);
        }
    }

    private static string SanitizeName(string name)
    {
        name = name.Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name.Replace('/', '_').Replace('\\', '_');
    }

    partial void OnIsQueueOpenChanged(bool value)
    {
        if (!value) IsQueueFullScreen = false;
        RaiseTransferSummary();
    }
}
