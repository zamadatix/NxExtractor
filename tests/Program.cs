using LibHac.Ncm;
using LibHac.Tools.Ncm;
using NxExtractor;

// dotnet run --project tests. Synthetic records and placeholders only.
const ulong game = 0x0100000000010000;
const ulong other = 0x0100000000020000;
static Cnmt Title(ContentMetaType type, ulong id, uint version = 0, ulong parent = game)
{
    using var stream = new MemoryStream(new byte[0x80]);
    using var writer = new BinaryWriter(stream);
    writer.Write(id);
    writer.Write(version);
    writer.Write((byte)type);
    stream.Position = 0xE;
    writer.Write((ushort)0x10);
    stream.Position = 0x20;
    writer.Write(type == ContentMetaType.Application ? id + 0x800 : parent);
    stream.Position = 0;
    return new Cnmt(stream);
}

static void Check(bool passed, string name)
{
    if (!passed) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}

var dir = Directory.CreateTempSubdirectory();
try
{
    var metadata = new Dictionary<string, List<Cnmt>>();
    string Add(string name, params Cnmt[] titles)
    {
        var path = Path.Combine(dir.FullName, name);
        File.WriteAllText(path, "");
        metadata[path] = titles.ToList();
        return path;
    }

    var app = Title(ContentMetaType.Application, game);
    var baseFile = Add("Game.XCI", app);
    var patch = Title(ContentMetaType.Patch, game + 0x800, 10);
    var newest = Add("a random name.NSZ", patch);
    Add("z duplicate.nsp", patch);
    Add("Game v999.nsp", Title(ContentMetaType.Patch, game + 0x800, 9));
    Add("different game.XCZ", Title(ContentMetaType.Patch, other + 0x800, 20, other));
    Add("other.nsp", Title(ContentMetaType.Application, other));
    var old = Add("DLC.nsp", Title(ContentMetaType.AddOnContent, game + 0x1001));
    var addon = Title(ContentMetaType.AddOnContent, game + 0x1001, 1);
    var latest = Add("renamed.xcz", addon);
    var pack = Add("pack.nsp", Title(ContentMetaType.AddOnContent, game + 0x1002),
        Title(ContentMetaType.AddOnContent, game + 0x1003));
    Add("mixed.nsp", Title(ContentMetaType.AddOnContent, game + 0x1004),
        Title(ContentMetaType.AddOnContent, other + 0x1001, 0, other));
    Add("bundle.nsp", app, Title(ContentMetaType.Patch, game + 0x800, 50));
    Add("ignored.nup", patch);
    Add("ignored.nx", addon);
    Directory.CreateDirectory(Path.Combine(dir.FullName, "sub"));
    Add("sub/newer.nsp", Title(ContentMetaType.Patch, game + 0x800, 100));
    var corrupt = Add("bad.nsp");
    var visited = new List<string>();
    List<Cnmt> Read(string path, CancellationToken token)
    {
        visited.Add(path);
        return path == corrupt ? throw new InvalidDataException() : metadata[path];
    }
    ContentDiscovery Scan(params string[] manual) => ContentDiscovery.Scan(baseFile, manual, Read, default);

    var result = Scan();
    Check(result.Update == newest, "highest numeric update, deterministic tie break");
    Check(result.Dlc.SequenceEqual([pack, latest]), "latest DLC per ID, disjoint packs, no mixed titles");
    Check(visited.Contains(corrupt) && visited.Count(p => p == baseFile) == 1 &&
        visited.All(p => ContentDiscovery.Supports(p) && Path.GetDirectoryName(p) == dir.FullName),
        "one folder, supported extensions only, unreadable sibling tolerated");
    Check(Scan(old).Dlc.SequenceEqual([pack]), "manual version takes priority");
    metadata[baseFile] = [app, patch, addon];
    result = Scan();
    Check(result.Update == null && result.Dlc.SequenceEqual([pack]), "exclude bundled versions");
    metadata[baseFile] = [app, Title(ContentMetaType.Patch, game + 0x800, 8)];
    Check(Scan().Update == newest, "upgrade an older bundled update");
    metadata[baseFile] = [app, Title(ContentMetaType.Application, other)];
    Check(Scan() == ContentDiscovery.Empty, "ambiguous base");
    Check(ContentDiscovery.Scan(corrupt, [], Read, default) == ContentDiscovery.Empty, "unreadable base");

    var dlc = new List<string>();
    string update = "";
    bool busy = false;
    var session = new DiscoverySession(dlc, () => update, s => update = s, value => busy = value,
        (_, _) => new(newest, [pack, latest]));
    Task Refresh(string path) => session.RefreshAsync(true, path, "test", "");
    await Refresh(baseFile);
    Check(!busy && update == newest && dlc.SequenceEqual([pack, latest]), "populate fields");
    update = "manual.nsp";
    session.AddManualDlc(pack);
    var pending = Refresh(baseFile);
    await Refresh("other.nx");
    await pending;
    Check(!busy && update == "manual.nsp" && dlc.SequenceEqual([pack]), "cancel stale discovery, keep manual choices");
    await session.RefreshAsync(false, baseFile, "test", "");
    Check(!busy && dlc.SequenceEqual([pack]), "disabled discovery");

    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    var slow = new DiscoverySession(dlc, () => update, s => update = s, value => busy = value, (_, _) =>
    {
        started.SetResult();
        release.Wait(TimeSpan.FromSeconds(5));
        return new(newest, [latest]);
    });
    update = "";
    pending = slow.RefreshAsync(true, baseFile, "test", "");
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await slow.RefreshAsync(true, "", "test", "");
    release.Set();
    await pending;
    Check(!busy && update == "" && dlc.SequenceEqual([pack]), "discard a result already in flight");

    var keys = dir.CreateSubdirectory("key files");
    string Write(string name, string contents)
    {
        var path = Path.Combine(keys.FullName, name);
        File.WriteAllText(path, contents);
        return path;
    }
    string zeros = new('0', 32);
    string prodRow = $"master_key_00 = {zeros}";
    string titleRow = $"{zeros} = {zeros}";
    var prod = Write("console.KEY", $"# placeholder\n\n{prodRow}\n");
    string FindTitle() => KeyDiscovery.Find(prod, true, default);
    Write("title.keys", "invalid");
    Write("empty.keys", "# just a comment");
    Write("short.key", $"{zeros} = 01");
    Write("other.keys", $"{zeros} = {new string('z', 32)}");
    Write("mixed.key", $"{titleRow}\n{prodRow}");
    Write("ignore.txt", titleRow);
    keys.CreateSubdirectory("nested");
    Write("nested/title.keys", titleRow);
    Check(FindTitle() == null, "ignore invalid files, mixed formats, other extensions and nested folders");
    Check(KeyDiscovery.Find(prod, false, default) == null, "never select the same file for both fields");
    var title = Write("renamed.Keys", titleRow);
    Check(FindTitle() == title, "find a renamed title file despite a malformed title.keys");
    Write("prod.keys", "header_key = 00");
    Write("unrelated.key", $"unrelated = {zeros}");
    Check(KeyDiscovery.Find(title, false, default) == prod, "recognize production fields and sizes in a .key file");
    Write("duplicate.key", titleRow);
    Check(FindTitle() == null, "leave ambiguous matches empty");
    var singular = Write("Title.key", titleRow);
    Check(FindTitle() == singular, "prefer the conventional .key name");
    var standard = Write("title.keys", titleRow);
    Check(FindTitle() == standard, "prefer the conventional .keys name");
    Check(KeyDiscovery.Find(Path.Combine(keys.FullName, "missing.key"), true, default) == null,
        "ignore a missing selected file");

    var lookup = new KeyDiscovery();
    string field = "";
    Task Select(bool enabled = true) => lookup.FillAsync(enabled, prod, true, () => field, path => field = path);
    await Select(false);
    Check(field == "", "disabled key discovery");
    field = "manual.keys";
    await Select();
    Check(field == "manual.keys", "preserve a filled path even if it is missing");
    field = "";
    pending = Select();
    field = "typed.key";
    await pending;
    Check(field == "typed.key", "preserve edits made during a lookup");
    field = "";
    pending = Select();
    lookup.Cancel();
    await pending;
    Check(field == "", "cancel a pending key lookup");
    field = "  ";
    await Select();
    Check(field == standard, "fill a blank key field");
}
finally { dir.Delete(true); }
