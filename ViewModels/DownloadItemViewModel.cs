using CommunityToolkit.Mvvm.ComponentModel;

namespace DoodleDrive.ViewModels;

public enum DownloadStatus { Pending, Downloading, Completed, Failed, Canceled }

/// <summary>Un fichier dans la file d'attente de téléchargement, avec sa progression.</summary>
public sealed partial class DownloadItemViewModel : ObservableObject
{
    public DownloadItemViewModel(string remotePath, string localPath, string displayName, DownloadGroup? group = null)
    {
        RemotePath = remotePath;
        LocalPath = localPath;
        FileName = displayName;
        Group = group;
        group?.Items.Add(this);
    }

    public string RemotePath { get; }
    public string LocalPath { get; }
    public string FileName { get; }

    /// <summary>Élément sélectionné (fichier ou dossier) dont ce fichier fait partie.</summary>
    public DownloadGroup? Group { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(IsIndeterminate))]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    private DownloadStatus _status = DownloadStatus.Pending;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string? _errorMessage;

    public bool IsActive => Status is DownloadStatus.Pending or DownloadStatus.Downloading;
    public bool IsIndeterminate => Status == DownloadStatus.Downloading && Progress <= 0;

    public string StatusText => Status switch
    {
        DownloadStatus.Pending => "En attente",
        DownloadStatus.Downloading => "Téléchargement…",
        DownloadStatus.Completed => "Terminé",
        DownloadStatus.Failed => ErrorMessage is null ? "Échec" : $"Échec : {ErrorMessage}",
        DownloadStatus.Canceled => "Annulé",
        _ => string.Empty
    };
}

/// <summary>
/// Un élément téléchargé tel que l'utilisateur l'a choisi (fichier ou dossier entier). Tant que
/// le téléchargement n'est pas fini, il est écrit sous un nom réservé « Nom.doodle » ; il ne prend
/// son vrai nom qu'une fois TOUS ses fichiers reçus : on ne peut donc pas l'utiliser à moitié.
/// </summary>
public sealed class DownloadGroup(string finalPath, bool isDirectory)
{
    public const string Extension = ".doodle";

    public string FinalPath { get; } = finalPath;
    public string StagingPath { get; } = finalPath + Extension;
    public bool IsDirectory { get; } = isDirectory;
    public List<DownloadItemViewModel> Items { get; } = new();
    public bool IsFinalized { get; set; }

    public bool IsFinished => Items.All(i => !i.IsActive);
    public bool HasFailures => Items.Any(i => i.Status is DownloadStatus.Failed or DownloadStatus.Canceled);
}
