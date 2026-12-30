using LibHac.Common.Keys;

namespace NxExtractor;

// Una búsqueda por ventana. Cualquier edición de las dos rutas invalida la anterior.
internal sealed class KeyDiscovery
{
    private CancellationTokenSource _pending;

    public void Cancel()
    {
        _pending?.Cancel();
        _pending = null;
    }

    public async Task FillAsync(bool enabled, string selected, bool findTitle,
        Func<string> getOther, Action<string> setOther)
    {
        Cancel();
        selected = selected?.Trim();
        if (!enabled || !string.IsNullOrWhiteSpace(getOther()) || !IsKeyFile(selected)) return;

        using var pending = new CancellationTokenSource();
        _pending = pending;
        var token = pending.Token;
        try
        {
            await Task.Delay(150, token);
            var path = await Task.Run(() => Find(selected, findTitle, token), token);
            if (path != null && !token.IsCancellationRequested && string.IsNullOrWhiteSpace(getOther()))
                setOther(path);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        finally
        {
            if (_pending == pending) _pending = null;
        }
    }

    private static bool IsKeyFile(string path) => Path.GetExtension(path)?.ToLowerInvariant() is ".key" or ".keys";

    internal static string Find(string selected, bool findTitle, CancellationToken token)
    {
        if (!File.Exists(selected)) return null;
        var source = new FileInfo(selected);
        var name = findTitle ? "title" : "prod";
        var groups = source.Directory.EnumerateFiles()
            .Where(f => IsKeyFile(f.Name) && !ContentDiscovery.Paths.Equals(source.FullName, f.FullName))
            .GroupBy(f => f.Name.Equals(name + ".keys", StringComparison.OrdinalIgnoreCase) ? 2
                : f.Name.Equals(name + ".key", StringComparison.OrdinalIgnoreCase) ? 1 : 0);

        // Preferir el nombre habitual. Si hay varios candidatos equivalentes, no adivinar.
        foreach (var group in groups.OrderByDescending(g => g.Key))
        {
            var matches = group.Where(f => Matches(f, findTitle, token)).Take(2).ToArray();
            if (matches.Length != 0) return matches.Length == 1 ? matches[0].FullName : null;
        }
        return null;
    }

    private static readonly List<KeyInfo> ProdFields = KeySet.CreateKeyInfoList();
    private static readonly KeySet Layout = new();
    private const int MaxCandidateBytes = 16 * 1024 * 1024;

    private static bool IsHex(ReadOnlySpan<char> text) =>
        !text.IsEmpty && text.Length % 2 == 0 && !text.ContainsAnyExcept("0123456789abcdefABCDEF");

    private static bool Matches(FileInfo file, bool title, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length is 0 or > MaxCandidateBytes)
                return false;

            bool found = false;
            foreach (var row in File.ReadLines(file.FullName))
            {
                token.ThrowIfCancellationRequested();
                var line = row.AsSpan().Trim();
                if (line.IsEmpty || line[0] is '#' or ';') continue;
                int sep = line.IndexOfAny('=', ',');
                if (sep <= 0) return false;
                var field = line[..sep].TrimEnd();
                var value = line[(sep + 1)..].TrimStart();
                if (!IsHex(value)) return false;

                if (field.Length == 32 && IsHex(field))
                {
                    if (!title || value.Length != 32) return false;
                    found = true;
                    continue;
                }
                if (title) return false;

                // Sólo comprobar el formato según LibHac, sin cargar ni guardar los valores.
                foreach (var info in ProdFields)
                {
                    if (!info.Matches(field, out int index, out _)) continue;
                    if (value.Length != info.Getter(Layout, index).Length * 2) return false;
                    found = true;
                    break;
                }
            }
            return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
