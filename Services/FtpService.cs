using System.Globalization;
using DoodleDrive.Models;

namespace DoodleDrive.Services;

/// <summary>
/// Accès aux fichiers du drive. Depuis la migration API, cette classe est un adaptateur
/// mince au-dessus de <see cref="ApiClient"/> (mêmes signatures qu'avant pour ne rien
/// changer côté ViewModels) — plus aucune connexion FTP directe.
/// </summary>
public sealed class FtpService
{
    private readonly ApiClient _api;

    public FtpService(ApiClient api) => _api = api;

    /// <summary>Vérifie que le serveur/API répond et que la session est valide.</summary>
    public async Task TestConnectionAsync(CancellationToken ct = default)
    {
        await _api.MeAsync(ct);
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct = default)
    {
        path = FtpPathUtil.Normalize(path);
        var listing = await _api.ListAsync(path, ct);

        var result = new List<RemoteEntry>(listing.Entries.Count);
        foreach (var e in listing.Entries)
        {
            result.Add(new RemoteEntry
            {
                Name = e.Name,
                FullPath = FtpPathUtil.Combine(path, e.Name),
                IsDirectory = e.IsDir,
                Size = e.Size,
                Modified = ParseModified(e.Modified)
            });
        }
        return result;
    }

    /// <summary>Recherche par nom dans <paramref name="path"/> et tous ses sous-dossiers (côté serveur).</summary>
    public async Task<(IReadOnlyList<RemoteEntry> Entries, bool Truncated)> SearchAsync(
        string query, string path, CancellationToken ct = default)
    {
        var r = await _api.SearchAsync(query, FtpPathUtil.Normalize(path), ct);
        var list = r.Results.Select(h => new RemoteEntry
        {
            Name = h.Name,
            FullPath = FtpPathUtil.Normalize(h.Path),
            IsDirectory = h.IsDir,
            Size = h.Size,
            Modified = ParseModified(h.Modified)
        }).ToList();
        return (list, r.Truncated);
    }

    public async Task<bool> DirectoryExistsAsync(string path, CancellationToken ct = default)
    {
        try
        {
            await _api.ListAsync(FtpPathUtil.Normalize(path), ct);
            return true;
        }
        catch (ApiException)
        {
            return false;
        }
    }

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default)
    {
        path = FtpPathUtil.Normalize(path);
        return _api.MkdirAsync(FtpPathUtil.GetParent(path), FtpPathUtil.GetName(path), ct);
    }

    public Task DeleteFileAsync(string path, CancellationToken ct = default) =>
        _api.DeleteAsync(FtpPathUtil.Normalize(path), ct);

    public Task DeleteDirectoryAsync(string path, CancellationToken ct = default) =>
        _api.DeleteAsync(FtpPathUtil.Normalize(path), ct);

    public Task RenameAsync(string fromPath, string toPath, CancellationToken ct = default) =>
        _api.RenameAsync(FtpPathUtil.Normalize(fromPath), FtpPathUtil.GetName(toPath), ct);

    /// <summary>Déplace un fichier/dossier dans un autre dossier (le nom est conservé).</summary>
    public Task MoveAsync(string fromPath, string toDir, CancellationToken ct = default) =>
        _api.MoveAsync(FtpPathUtil.Normalize(fromPath), FtpPathUtil.Normalize(toDir), ct);

    /// <summary>Copie un fichier/dossier dans un autre dossier (renommé « (copie) » si conflit).</summary>
    public Task CopyAsync(string fromPath, string toDir, CancellationToken ct = default) =>
        _api.CopyAsync(FtpPathUtil.Normalize(fromPath), FtpPathUtil.Normalize(toDir), ct);

    public async Task<bool> UploadAsync(
        string localPath, string remotePath,
        IProgress<double>? progress = null, long? mtimeUnix = null, string? uploadId = null, CancellationToken ct = default)
    {
        remotePath = FtpPathUtil.Normalize(remotePath);
        uploadId ??= Guid.NewGuid().ToString("N");
        await _api.UploadFileChunkedAsync(FtpPathUtil.GetParent(remotePath), FtpPathUtil.GetName(remotePath),
            localPath, uploadId, progress, mtimeUnix, ct);
        return true;
    }

    /// <summary>Annule un envoi en cours côté serveur (supprime le fichier temporaire).</summary>
    public Task AbortUploadAsync(string remotePath, string uploadId, CancellationToken ct = default) =>
        _api.AbortUploadAsync(FtpPathUtil.GetParent(FtpPathUtil.Normalize(remotePath)), uploadId, ct);

    public async Task<bool> DownloadAsync(
        string remotePath, string localPath,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await _api.DownloadToFileAsync(FtpPathUtil.Normalize(remotePath), localPath, progress, ct);
        return true;
    }

    /// <summary>Téléchargement qui reprend un fichier partiel (pause / coupure).</summary>
    public Task DownloadResumableAsync(string remotePath, string localPath,
        IProgress<double>? progress = null, CancellationToken ct = default) =>
        _api.DownloadResumableAsync(FtpPathUtil.Normalize(remotePath), localPath, progress, ct);

    private static DateTime ParseModified(string? iso)
    {
        if (string.IsNullOrEmpty(iso)) return default;
        return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt.ToLocalTime()
            : default;
    }
}
