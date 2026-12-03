using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace DoodleDrive.Services;

/// <summary>Une mise à jour disponible (version plus récente que celle installée).</summary>
public sealed record UpdateAvailable(string VersionText, string? Notes, string? Sha256);

/// <summary>
/// Système de mise à jour : interroge le serveur (<c>/api/update</c>), compare à la version
/// installée, télécharge l'installeur (vérif SHA-256) puis le lance en silencieux.
/// </summary>
public sealed class UpdateService
{
    private readonly ApiClient _api;

    public UpdateService(ApiClient api) => _api = api;

    // ---------- État global (unique pour toute l'app) ----------
    // Empêche de relancer une vérification pendant qu'une autre, un téléchargement ou une
    // installation est en cours (sinon : mise à jour re-proposée puis plantage, l'installeur
    // étant écrasé pendant qu'il tourne).
    private int _busy;

    /// <summary>Vérification, téléchargement ou installation en cours.</summary>
    public bool IsBusy => Volatile.Read(ref _busy) != 0;

    /// <summary>Installation lancée : l'app va se fermer, plus rien ne doit être relancé.</summary>
    public bool IsInstalling { get; private set; }

    /// <summary>Étape en cours, affichée sur le bouton grisé (« Vérification… », « Téléchargement en cours… »).</summary>
    public string Phase { get; private set; } = string.Empty;

    public void SetPhase(string phase)
    {
        Phase = phase;
        BusyChanged?.Invoke();
    }

    /// <summary>Levé quand <see cref="IsBusy"/> change (pour griser le bouton des Paramètres).</summary>
    public event Action? BusyChanged;

    /// <summary>Réserve le « créneau » de mise à jour. Faux si une mise à jour est déjà en cours.</summary>
    public bool TryBegin()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return false;
        Phase = "Vérification…";
        BusyChanged?.Invoke();
        return true;
    }

    /// <summary>Libère le créneau (vérification sans suite, refus, échec). Jamais après le lancement de l'installeur.</summary>
    public void End()
    {
        if (IsInstalling) return;
        Volatile.Write(ref _busy, 0);
        BusyChanged?.Invoke();
    }

    /// <summary>Version de l'assembly courant (issue de &lt;Version&gt; dans le .csproj).</summary>
    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);

    public static string CurrentVersionText
    {
        get { var v = CurrentVersion; return $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}"; }
    }

    /// <summary>Renvoie les infos de mise à jour si une version plus récente existe, sinon null.</summary>
    public async Task<UpdateAvailable?> CheckAsync(CancellationToken ct = default)
    {
        var info = await _api.GetUpdateInfoAsync(ct);
        if (info is null || string.IsNullOrWhiteSpace(info.Version)) return null;
        if (!Version.TryParse(Pad(info.Version), out var remote)) return null;
        return IsNewer(remote, CurrentVersion)
            ? new UpdateAvailable(info.Version.Trim(), info.Notes, info.Sha256)
            : null;
    }

    /// <summary>Télécharge l'installeur dans le dossier temporaire (et vérifie son empreinte si fournie).</summary>
    public async Task<string> DownloadAsync(UpdateAvailable upd, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var dir = Path.Combine(Path.GetTempPath(), "DoodleDrive", "update");
        Directory.CreateDirectory(dir);
        var setup = Path.Combine(dir, "DoodleDrive-Setup.exe");

        await _api.DownloadAppInstallerAsync(setup, progress, ct);

        if (!string.IsNullOrWhiteSpace(upd.Sha256))
        {
            var actual = await ComputeSha256Async(setup, ct);
            if (!string.Equals(actual, upd.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(setup); } catch { /* nettoyage best-effort */ }
                throw new InvalidOperationException(
                    "L'intégrité de la mise à jour n'a pas pu être vérifiée (empreinte SHA-256 différente).");
            }
        }
        return setup;
    }

    /// <summary>Lance l'installeur en silencieux (il ferme puis relance l'app) et quitte l'application.</summary>
    public void InstallAndRestart(string setupPath)
    {
        IsInstalling = true; // le créneau reste pris jusqu'à la fermeture de l'app
        BusyChanged?.Invoke();
        Process.Start(new ProcessStartInfo(setupPath)
        {
            UseShellExecute = true,
            Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"
        });
        App.RequestExit();
    }

    // Compare uniquement Majeur.Mineur.Build (on ignore Revision, source de pièges).
    private static bool IsNewer(Version remote, Version current) =>
        (remote.Major, remote.Minor, Math.Max(remote.Build, 0))
            .CompareTo((current.Major, current.Minor, Math.Max(current.Build, 0))) > 0;

    // Complète en au moins 3 segments pour que Version.TryParse accepte "2.0" ou "2".
    private static string Pad(string v)
    {
        v = v.Trim();
        return v.Split('.').Length switch { 1 => v + ".0.0", 2 => v + ".0", _ => v };
    }

    private static async Task<string> ComputeSha256Async(string file, CancellationToken ct)
    {
        await using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(fs, ct);
        return Convert.ToHexString(hash);
    }
}
