using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Storage;

/// <summary>
/// An account's models (Windlet.Ui#276): a folder of its storage that directly holds a marker file, each by its prefix ending in /. Trained here, a folder
/// of an order's stored output (orders/&lt;order&gt;/ for its root); uploaded, a folder under models/. The markers are a PEFT adapter's or a model's own
/// config, and the file each of the platform's servers loads; an uploaded folder counts by its results.md too. Its tags and name are what the account
/// said of it for the order or upload it was stored by (its anchor: for an upload, the upload of its first model file stored, its results.md only when it
/// holds none), so a folder whose model is stored again is another model, and new results in it are not.
/// </summary>
public static class Models
{
    public const string UploadsPrefix = "models/";
    public const string Order = "order";
    public const string Upload = "upload";
    /// <summary>The tag that hides a model: get-models leaves it out unless this tag is asked.</summary>
    public const string HiddenTag = "hidden";
    public const int TagsMost = 16;

    /// <summary>The tags that count toward <see cref="TagsMost"/>: every one but hidden, so any model can be hidden.</summary>
    public static int Counted(IEnumerable<string> tags) => tags.Count(t => t != HiddenTag);
    public const int ModelMaxLength = 1100;

    /// <summary>The most objects under models/, and of the results.md uploaded under orders/, read to list them, a page of the store at a time.</summary>
    public const int UploadsReadMost = 100_000;

    /// <summary>The most stored outputs read for their models: one more is asked to know there are more, within the most the store answers at once.</summary>
    public const int OutputsMost = 9_000;

    private const int PageMost = 1000;

    private static readonly string[] OwnMarkers = ["adapter_config.json", "config.json"];

    private static readonly System.Text.RegularExpressions.Regex TagPattern = new(@"\A[a-z0-9._-]{1,32}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool IsTag(string? tag) => tag is not null && TagPattern.IsMatch(tag);

    public const string TagRule = "1 to 32 of a-z, 0-9, '.', '_' and '-', such as synion, v5 or candidate";

    public static IReadOnlySet<string> MarkersOf(StackCatalogue catalogue) =>
        OwnMarkers.Concat(catalogue.Servers.Select(s => s.Loads)).Where(m => m is { Length: > 0 }).ToHashSet(StringComparer.Ordinal);

    public sealed record Listed(
        string Model, string Kind, string? Order, string Anchor, string? AnchorKey, string Folder, string Name, string Named, IReadOnlyList<string> Tags,
        DateTime StoredAt, DateTime? ExpiresAt, string Expiry, bool HasResults, bool FilesTruncated);

    public static string FolderOf(string path) => path[..(path.LastIndexOf('/') + 1)];

    private static string FileOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    public static string OfOutput(string order, string folder) => $"{ObjectKeys.OrdersPrefix}{order}/{folder}";

    /// <summary>A model's prefix as one is sent: relative, ending in /, with no backslash, control character, or empty, . or .. part.</summary>
    public static bool IsModel(string? model) =>
        model is { Length: > 1 and <= ModelMaxLength } && model.EndsWith('/') && !model.Contains('\\') && !model.Any(char.IsControl)
        && model[..^1].Split('/').All(segment => segment is not ("" or "." or ".."));

    public static ModelFact? FactOf(IReadOnlyDictionary<string, ModelFact> facts, string model, string anchor) =>
        facts.TryGetValue(model, out var fact) && fact.Anchor == anchor ? fact : null;

    public static Dictionary<string, ModelFact> ByModel(IEnumerable<ModelFact> facts) =>
        facts.GroupBy(f => f.Model, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

    /// <summary>
    /// The name of a folder of an order's output: the one the account gave its model, else one a person gave a file of it with name-model before names
    /// moved to the model (a marker's first), else the one made from its order.
    /// </summary>
    public static (string Name, string Named) NameOf(StoredOutput output, string folder, ModelFact? fact, IReadOnlySet<string> markers, StackCatalogue catalogue)
    {
        if (fact is { Named: true }) return fact.Name is { } own ? (own, ModelNames.Own) : (Made(output, folder, catalogue), ModelNames.Made);
        var earlier = (output.Names ?? []).Where(n => FolderOf(n.Path) == folder).OrderBy(n => markers.Contains(FileOf(n.Path)) ? 0 : 1).ThenBy(n => n.Path, StringComparer.Ordinal).FirstOrDefault();
        return earlier is not null ? (earlier.Name, ModelNames.Own) : (Made(output, folder, catalogue), ModelNames.Made);
    }

    private static string Made(StoredOutput output, string folder, StackCatalogue catalogue) =>
        ModelNames.MadeOf(output.Order, output.Image, output.Args ?? [], output.Inputs ?? [], catalogue, folder);

    /// <summary>Whether get-models lists a model for the tag asked: a hidden one only when the hidden tag is asked.</summary>
    public static bool Shows(Listed model, string? tag) =>
        tag is null ? !model.Tags.Contains(HiddenTag) : model.Tags.Contains(tag) && (tag == HiddenTag || !model.Tags.Contains(HiddenTag));

    public static (string Name, string Named) NameOfUpload(string model, ModelFact? fact) =>
        fact is { Named: true, Name: { } own } ? (own, ModelNames.Own) : (model.TrimEnd('/')[(model.TrimEnd('/').LastIndexOf('/') + 1)..], ModelNames.Made);

    /// <summary>
    /// The account's models, newest stored first and by prefix among the same instant, or false when the store could not be read; Cut when it holds more
    /// stored outputs or objects under models/ than are read at once, so a model past them is not listed.
    /// </summary>
    public static async Task<(bool Read, List<Listed> Models, bool Cut)> ListAsync(string tenant, IStorageStore storage, StorageExpiry.Defaults keep, StackCatalogue catalogue)
    {
        var (outputsRead, outputs) = await storage.TryListOutputsAsync(tenant, OutputsMost + 1);
        var (uploadsRead, uploads, uploadsCut) = await UploadsAsync(storage, tenant, UploadsPrefix);
        var (resultsRead, uploadedResults, _) = await UploadsAsync(storage, tenant, ObjectKeys.OrdersPrefix);
        if (!outputsRead || !uploadsRead || !resultsRead) return (false, [], false);
        var resultsOwn = uploadedResults.Where(o => o.Bytes > 0 && ObjectKeys.ModelResultsOf(o.Key) is not null).Select(o => FolderOf(o.Key)).ToHashSet(StringComparer.Ordinal);
        var outputsCut = outputs.Count > OutputsMost;
        var markers = MarkersOf(catalogue);
        var trained = outputs.Take(OutputsMost)
            .SelectMany(output => (output.Files ?? []).Where(f => markers.Contains(FileOf(f.Path))).Select(f => FolderOf(f.Path)).Distinct(StringComparer.Ordinal).Select(folder => (Output: output, Folder: folder)))
            .ToList();
        var uploadMarkers = markers.Append(ObjectKeys.ResultsName).ToHashSet(StringComparer.Ordinal);
        var uploaded = uploads.GroupBy(o => FolderOf(o.Key), StringComparer.Ordinal)
            .Select(folder => (Folder: folder, First: folder.Where(o => uploadMarkers.Contains(FileOf(o.Key))).OrderBy(o => markers.Contains(FileOf(o.Key)) ? 0 : 1).ThenBy(o => o.StoredAt).ThenBy(o => o.Key, StringComparer.Ordinal).FirstOrDefault()))
            .Where(u => u.First is not null).ToList();
        var (factsRead, factList) = await storage.TryListModelFactsAsync(tenant, trained.Select(t => OfOutput(t.Output.Order, t.Folder)).Concat(uploaded.Select(u => u.Folder.Key)).ToList());
        if (!factsRead) return (false, [], false);
        var facts = ByModel(factList);
        var listed = new List<Listed>();
        foreach (var (output, folder) in trained)
        {
            var files = output.Files ?? [];
            var expiry = StorageExpiry.Of(output, keep);
            var model = OfOutput(output.Order, folder);
            var fact = FactOf(facts, model, output.Order);
            var (name, named) = NameOf(output, folder, fact, markers, catalogue);
            var results = files.Any(f => f.Bytes > 0 && (f.Path == folder + ObjectKeys.ResultsName || f.Path == ObjectKeys.ResultsName)) || output.ResultsSetAt is not null || resultsOwn.Contains(model);
            listed.Add(new Listed(model, Order, output.Order, output.Order, null, folder, name, named, fact?.Tags ?? [], output.StoredAt ?? DateTime.MinValue, expiry.At, expiry.By, results, output.FilesTruncated));
        }
        foreach (var (folder, first) in uploaded)
        {
            var fact = FactOf(facts, folder.Key, first!.Upload);
            var (name, named) = NameOfUpload(folder.Key, fact);
            var expiry = StorageExpiry.Of(first, keep);
            listed.Add(new Listed(folder.Key, Upload, null, first.Upload, first.Key, folder.Key, name, named, fact?.Tags ?? [], first.StoredAt, expiry.At, expiry.By,
                folder.Any(o => o.Bytes > 0 && FileOf(o.Key) == ObjectKeys.ResultsName), false));
        }
        return (true, listed.OrderByDescending(m => m.StoredAt).ThenBy(m => m.Model, StringComparer.Ordinal).ToList(), outputsCut || uploadsCut);
    }

    private static async Task<(bool Read, List<StoredObject> Objects, bool Cut)> UploadsAsync(IStorageStore storage, string tenant, string prefix)
    {
        var all = new List<StoredObject>();
        string? after = null;
        while (true)
        {
            var (read, page) = await storage.TryListObjectsAsync(tenant, prefix, after, Math.Min(PageMost, UploadsReadMost + 1 - all.Count));
            if (!read) return (false, [], false);
            all.AddRange(page);
            if (all.Count > UploadsReadMost) return (true, all.Take(UploadsReadMost).ToList(), true);
            if (page.Count < PageMost || page.Count == 0) return (true, all, false);
            after = page[^1].Key;
        }
    }

    /// <summary>The model a prefix names among the account's, or null when it holds none of that prefix; Cut as <see cref="ListAsync"/> says.</summary>
    public static async Task<(bool Read, Listed? Model, bool Cut)> FindAsync(string tenant, string model, IStorageStore storage, StorageExpiry.Defaults keep, StackCatalogue catalogue)
    {
        var (read, models, cut) = await ListAsync(tenant, storage, keep, catalogue);
        return (read, read ? models.FirstOrDefault(m => m.Model == model) : null, cut);
    }

    /// <summary>What is said of a prefix the account holds no model of, naming the list's cut when there is one.</summary>
    public static string NoModel(string model, bool cut) =>
        $"the account holds no model {model}. get-models lists them" + (cut ? $"; it reads at most {OutputsMost} stored outputs and {UploadsReadMost} objects under {UploadsPrefix}, and this account holds more, so a model past them is not found" : "") + ".";

    /// <summary>The cursor of a row of get-models: when it was stored and its prefix, which the order of the list is by.</summary>
    public static string CursorOf(Listed model) => $"{model.StoredAt:O}|{model.Model}";

    public static bool After(Listed model, string cursor)
    {
        var bar = cursor.IndexOf('|');
        if (bar < 0 || !DateTime.TryParse(cursor[..bar], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at)) return true;
        var prefix = cursor[(bar + 1)..];
        return model.StoredAt < at || model.StoredAt == at && string.CompareOrdinal(model.Model, prefix) > 0;
    }

    public static bool IsCursor(string cursor) =>
        cursor.IndexOf('|') is > 0 and var bar && DateTime.TryParse(cursor[..bar], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out _);
}
