using CommunityToolkit.Mvvm.ComponentModel;

namespace DoodleDrive.ViewModels;

public enum DownloadStatus { Pending, Downloading, Paused, Completed, Failed, Canceled }

/// <summary>Un fichier dans la file d'attente de téléchargement, avec sa progression.</summary>
public sealed partial class DownloadItemViewModel : ObservableObject
{
    public DownloadItemViewModel(string remotePath, string localPath, string displayName, DownloadGroup? group = null, long size = 0)
    {
        RemotePath = remotePath;
        LocalPath = localPath;
        FileName = displayName;
        Group = group;
        Size = size;
        group?.Items.Add(this);
    }

    /// <summary>Taille attendue (octets) : sert à la progression globale.</summary>
    public long Size { get; }

    /// <summary>Lot de transferts auquel appartient l'élément (progression globale « 3/5 »).</summary>
    public int Batch { get; set; }

    /// <summary>Jeton d'annulation du téléchargement en cours (recréé à chaque reprise).</summary>
    public CancellationTokenSource Cts { get; private set; } = new();

    public void ResetCts()
    {
        Cts.Dispose();
        Cts = new CancellationTokenSource();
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
    [NotifyPropertyChangedFor(nameof(CanPause))]
    [NotifyPropertyChangedFor(nameof(CanResume))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    private DownloadStatus _status = DownloadStatus.Pending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIndeterminate))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private double _progress;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>Actif = à terminer (en cours, en attente ou en pause).</summary>
    public bool IsActive => Status is DownloadStatus.Pending or DownloadStatus.Downloading or DownloadStatus.Paused;

    public bool CanPause => Status is DownloadStatus.Pending or DownloadStatus.Downloading;
    public bool CanResume => Status is DownloadStatus.Paused or DownloadStatus.Failed;
    public bool CanCancel => Status is DownloadStatus.Pending or DownloadStatus.Downloading or DownloadStatus.Paused or DownloadStatus.Failed;
    public bool IsIndeterminate => Status == DownloadStatus.Downloading && Progress <= 0;

    public string StatusText => Status switch
    {
        DownloadStatus.Pending => "En attente",
        DownloadStatus.Downloading => Progress > 0 ? $"{TransferText.Percent(Progress, Size)}" : "Téléchargement…",
        DownloadStatus.Paused => Progress > 0 ? $"En pause · {Progress:0} %" : "En pause",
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
    public bool AllCanceled => Items.Count > 0 && Items.All(i => i.Status == DownloadStatus.Canceled);
}

/// <summary>Texte de progression commun aux envois et téléchargements : « 42 % · 12,3 Mo / 29 Mo ».</summary>
public static class TransferText
{
    public static string Percent(double progress, long size)
    {
        var pct = Math.Clamp(progress, 0, 100);
        if (size <= 0) return $"{pct:0} %";
        var done = (long)(size * pct / 100.0);
        return $"{pct:0} % · {FileEntryViewModel.FormatSize(done)} / {FileEntryViewModel.FormatSize(size)}";
    }
}
