using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DoodleDrive.Models;
using DoodleDrive.Services;

namespace DoodleDrive.ViewModels;

/// <summary>
/// Navigateur de dossiers du drive (pour choisir un emplacement en ligne).
/// Admin : tout le drive depuis la racine. Utilisateur : SES dossiers (ceux qu'on lui a attribués
/// ou partagés), pas la racine — qui n'est pour lui qu'un dossier de passage où il ne peut rien créer.
/// </summary>
public sealed partial class RemoteFolderPickerViewModel : ObservableObject
{
    private readonly FtpService _ftp;
    private readonly ApiClient _api;
    private readonly string _rootPath;

    public RemoteFolderPickerViewModel(FtpService ftp, ApiClient api, string rootPath, string localFolderName)
    {
        _ftp = ftp;
        _api = api;
        _rootPath = FtpPathUtil.Normalize(rootPath);
        LocalFolderName = localFolderName;
    }

    public ObservableCollection<FolderNode> Roots { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChoose))]
    [NotifyPropertyChangedFor(nameof(SelectionHint))]
    private FolderNode? _selectedNode;

    [ObservableProperty] private bool _isBusy;

    /// <summary>Erreur de chargement affichée dans le dialogue (au lieu d'un arbre vide muet).</summary>
    [ObservableProperty] private string? _loadError;

    /// <summary>Créer un sous-dossier au nom du dossier local (comportement « uploader le dossier »).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionHint))]
    private bool _createSubfolder = true;

    public string LocalFolderName { get; }

    /// <summary>On ne peut choisir qu'un dossier où l'on a le droit d'écrire.</summary>
    public bool CanChoose => SelectedNode is { IsPlaceholder: false } n && n.AccessLevel.CanWrite();

    public string SelectionHint => SelectedNode is null
        ? "Sélectionnez un dossier."
        : !CanChoose
            ? "Lecture seule : vous ne pouvez pas créer de synchronisation dans ce dossier."
            : $"Emplacement : {FtpPathUtil.ToDisplay(ResolvedPath)}";

    /// <summary>Chemin en ligne choisi, sous-dossier compris si l'option est cochée.</summary>
    public string? ResolvedPath
    {
        get
        {
            if (SelectedNode is null) return null;
            var basePath = SelectedNode.FtpPath;
            return CreateSubfolder ? FtpPathUtil.Combine(basePath, LocalFolderName) : basePath;
        }
    }

    public async Task LoadAsync()
    {
        IsBusy = true;
        LoadError = null;
        try
        {
            Roots.Clear();
            var acc = await _api.GetAccessibleAsync();
            if (acc.IsAdmin)
            {
                var root = CreateNode("Tout le drive", _rootPath, FolderAccessLevel.Owner, lazy: false);
                Roots.Add(root);
                await LoadChildrenAsync(root);
                root.IsExpanded = true;
                SelectedNode = root;
                return;
            }

            // Utilisateur : ses dossiers « racines » (dont le parent ne lui est pas lui-même accessible).
            var ids = acc.Folders.Select(f => f.Id).ToHashSet();
            var tops = acc.Folders
                .Where(f => f.ParentId is not int pid || !ids.Contains(pid))
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var f in tops)
                Roots.Add(CreateNode(f.Name, FtpPathUtil.Normalize(f.FtpPath), ParseAccess(f.Access), lazy: true));

            if (Roots.Count == 0)
            {
                LoadError = "Aucun dossier ne vous est attribué sur le drive. Demandez à l'administrateur de vous en partager un.";
                return;
            }
            // Pré-sélection : le premier dossier où l'on peut écrire.
            SelectedNode = Roots.FirstOrDefault(r => r.AccessLevel.CanWrite()) ?? Roots[0];
            SelectedNode.IsSelected = true;
        }
        catch (Exception ex)
        {
            LoadError = $"Impossible de charger les dossiers : {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static FolderAccessLevel ParseAccess(string? s) =>
        Enum.TryParse<FolderAccessLevel>(s, ignoreCase: true, out var a) ? a : FolderAccessLevel.Read;

    private async Task LoadChildrenAsync(FolderNode node)
    {
        node.ChildrenLoaded = true;
        try
        {
            var dirs = (await _ftp.ListAsync(node.FtpPath))
                .Where(e => e.IsDirectory)
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            node.Children.Clear();
            // Les sous-dossiers héritent du niveau d'accès du dossier parent.
            foreach (var d in dirs)
                node.Children.Add(CreateNode(d.Name, d.FullPath, node.AccessLevel, lazy: true));
            LoadError = null;
        }
        catch (Exception ex)
        {
            node.ChildrenLoaded = false; // échec : on pourra réessayer au prochain dépliage
            node.IsExpanded = false;
            LoadError = $"Impossible d'ouvrir « {node.Name} » : {ex.Message}";
        }
    }

    private FolderNode CreateNode(string name, string path, FolderAccessLevel access, bool lazy)
    {
        var node = new FolderNode(new Folder { Id = 0, Name = name, FtpPath = path }, access)
        {
            ChildrenLoaded = !lazy,
            IsExpanded = false
        };
        if (lazy) node.Children.Add(FolderNode.CreatePlaceholder());
        node.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FolderNode.IsExpanded) && node.IsExpanded && !node.ChildrenLoaded)
                _ = LoadChildrenAsync(node);
        };
        return node;
    }
}

/// <summary>Visible pour un dossier en lecture seule (cadenas dans le sélecteur).</summary>
public sealed class ReadOnlyAccessToVisibilityConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is FolderAccessLevel a && !a.CanWrite() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
