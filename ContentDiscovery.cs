using System.Collections;
using LibHac.Ncm;
using LibHac.Tools.Ncm;

namespace NxExtractor;

internal sealed record ContentDiscovery(string Update, string[] Dlc)
{
    public static readonly ContentDiscovery Empty = new(null, Array.Empty<string>());
    internal static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool Supports(string path) =>
        Path.GetExtension(path)?.ToLowerInvariant() is ".nsp" or ".nsz" or ".xci" or ".xcz";

    public static ContentDiscovery Find(ExtractOptions options, CancellationToken token)
    {
        if (!File.Exists(options.BaseFile) || !File.Exists(options.ProdKeys)) return Empty;
        try
        {
            using var reader = new Extractor(options, null, null);
            return Scan(options.BaseFile, options.DlcFiles, reader.ReadMetadata, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Claves o carpeta no disponibles. La selección manual sigue funcionando.
            return Empty;
        }
    }

    internal static ContentDiscovery Scan(string baseFile, IEnumerable<string> manualDlc,
        Func<string, CancellationToken, List<Cnmt>> readMetadata, CancellationToken token)
    {
        List<Cnmt> Read(string path)
        {
            token.ThrowIfCancellationRequested();
            try { return readMetadata(path, token); }
            // Un contenedor ilegible no debe impedir la detección de los demás.
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                return new();
            }
        }

        if (!Supports(baseFile)) return Empty;
        string game = Path.GetFullPath(baseFile);
        var bundled = Read(game);
        var apps = bundled.Where(t => t.Type == ContentMetaType.Application).ToList();
        if (apps.Count != 1 || apps[0].TitleId == 0) return Empty;
        ulong appId = apps[0].TitleId;
        uint? version = bundled.Where(t => t.ApplicationTitleId == appId && t.Type == ContentMetaType.Patch)
            .Max(t => (uint?)t.TitleVersion.Version);
        string update = null;
        var claimed = new HashSet<ulong>();
        var skip = new HashSet<string>(Paths) { game };
        foreach (var path in manualDlc.Where(Supports))
        {
            if (!skip.Add(Path.GetFullPath(path))) continue;
            foreach (var title in Read(path)) claimed.Add(title.TitleId);
        }

        var packs = new List<(string Path, List<Cnmt> Titles)>();
        var latest = new Dictionary<ulong, uint>();
        foreach (var title in bundled.Where(t => t.Type == ContentMetaType.AddOnContent))
            latest[title.TitleId] = Math.Max(latest.GetValueOrDefault(title.TitleId), title.TitleVersion.Version);

        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(game)!))
        {
            token.ThrowIfCancellationRequested();
            if (!Supports(path) || skip.Contains(path)) continue;
            var titles = Read(path);
            // Se extrae el archivo entero. No elegir recopilaciones con otros juegos o un segundo base.
            if (titles.Count == 0 || titles.Any(t => t.ApplicationTitleId != appId)) continue;
            if (titles.Count == 1 && titles[0].Type == ContentMetaType.Patch)
            {
                uint candidate = titles[0].TitleVersion.Version;
                if (version == null || candidate > version ||
                    (candidate == version && update != null && Paths.Compare(path, update) < 0))
                {
                    version = candidate;
                    update = path;
                }
            }
            else if (titles.All(t => t.Type == ContentMetaType.AddOnContent && !claimed.Contains(t.TitleId)))
            {
                packs.Add((path, titles));
                foreach (var t in titles)
                    latest[t.TitleId] = Math.Max(latest.GetValueOrDefault(t.TitleId), t.TitleVersion.Version);
            }
        }

        // No repetir contenido ya incluido ni añadir un paquete que sobrescriba una versión nueva.
        foreach (var t in bundled.Where(t => t.Type == ContentMetaType.AddOnContent))
            if (t.TitleVersion.Version == latest[t.TitleId]) claimed.Add(t.TitleId);
        var dlc = new List<string>();
        foreach (var pack in packs.OrderByDescending(p => p.Titles.Count).ThenBy(p => p.Path, Paths))
        {
            if (pack.Titles.Any(t => claimed.Contains(t.TitleId) || t.TitleVersion.Version < latest[t.TitleId])) continue;
            dlc.Add(pack.Path);
            foreach (var t in pack.Titles) claimed.Add(t.TitleId);
        }
        return new(update, dlc.ToArray());
    }
}

// Estado por ventana, compartido por WinForms y Avalonia. Sólo se modifica en el hilo de la interfaz.
internal sealed class DiscoverySession(IList dlc, Func<string> getUpdate, Action<string> setUpdate,
    Action<bool> showBusy, Func<ExtractOptions, CancellationToken, ContentDiscovery> find = null)
{
    private CancellationTokenSource _pending;
    private string _autoUpdate;
    private readonly HashSet<string> _autoDlc = new(ContentDiscovery.Paths);
    public bool IsBusy => _pending != null;

    public void AddManualDlc(string path)
    {
        _autoDlc.Remove(path);
        if (!dlc.Cast<string>().Contains(path, ContentDiscovery.Paths)) dlc.Add(path);
    }

    public void Cancel()
    {
        _pending?.Cancel();
        _pending = null;
    }

    public async Task RefreshAsync(bool enabled, string game, string prod, string title)
    {
        Cancel();
        if (_autoUpdate != null && ContentDiscovery.Paths.Equals(_autoUpdate, getUpdate())) setUpdate("");
        _autoUpdate = null;
        foreach (string path in _autoDlc) dlc.Remove(path);
        _autoDlc.Clear();

        game = game?.Trim();
        if (!enabled || !ContentDiscovery.Supports(game) || string.IsNullOrWhiteSpace(prod))
        {
            showBusy(false);
            return;
        }

        using var pending = new CancellationTokenSource();
        _pending = pending;
        var token = pending.Token;
        showBusy(true);
        try
        {
            // Esperar a que se termine de escribir la ruta antes de acceder al disco.
            await Task.Delay(250, token);
            var options = new ExtractOptions { BaseFile = game, ProdKeys = prod.Trim(), TitleKeys = title?.Trim() };
            ContentDiscovery result;
            do
            {
                options.DlcFiles = dlc.Cast<string>().ToList();
                result = await Task.Run(() => (find ?? ContentDiscovery.Find)(options, token), token);
                token.ThrowIfCancellationRequested();
            } while (!options.DlcFiles.SequenceEqual(dlc.Cast<string>()));

            if (result.Update != null && string.IsNullOrWhiteSpace(getUpdate()))
            {
                _autoUpdate = result.Update;
                setUpdate(_autoUpdate);
            }
            foreach (string path in result.Dlc)
            {
                _autoDlc.Add(path);
                dlc.Add(path);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_pending == pending)
            {
                _pending = null;
                showBusy(false);
            }
        }
    }
}
