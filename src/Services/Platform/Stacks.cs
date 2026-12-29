using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace Windlet.Services.Platform;

/// <summary>The open model a stack has baked in: its name, the licence its weights are under and where they come from.</summary>
public sealed record StackModel(string Name, string Licence, string Source, string Quantisation);

/// <summary>How an agent drives a stack: what its arguments are, what it prints, and an example of each.</summary>
public sealed record StackUsage(string Args, string Output, string[] ExampleArgs);

/// <summary>
/// One stack (Windlet.Ui#53): a runner with an open model baked in, kept by the platform in its registry's stacks namespace and pinned
/// by digest, so what runs is what was reviewed. A renter orders it by its image like any other; only the catalogue's exact
/// reference is taken.
/// </summary>
public sealed record Stack(
    string Name,
    string Description,
    string Image,
    StackModel Model,
    long MemoryBytes,
    StackUsage Usage,
    string? Measured = null)
{
    /// <summary>Why the stack is not one an order could take as it is, naming it, or null: it names the device memory it needs, an own card's floor.</summary>
    public string? Fault() => MemoryBytes > 0 ? null : $"{Name}: names no memory_bytes, the device memory it needs";
}

/// <summary>
/// A runtime every node keeps (Windlet.Ui#60): an image a stack, or an account's own image, is built <c>FROM</c>, so a node that holds
/// it downloads only the layers built on it. <c>From</c> is its public reference, the one to build from, and <c>Image</c> the
/// platform's copy of it on its registry, the same manifest by the same digest, which the nodes pull.
/// </summary>
public sealed record Runtime(string Name, string Description, string From, string Image);

/// <summary>
/// A ready starting point for an order: what it runs and how long it may take, on any of the account's own cards (get-menu's own_models). <c>Contract</c> is the
/// version of the image contract it meets (<see cref="TemplateContract"/>), and <c>Resume</c>, when it can continue from an earlier
/// run, the args to add to its own with <c>{dir}</c> once, filled with the folder that run's output unpacks to, and <c>ResumeFile</c>
/// the file that output must hold for it to be continued, as get-storage's files_named finds it. <c>JobMemoryBytes</c> is the host
/// memory a run of it holds, run-job's, when it names one. An account's own (<see cref="SavedTemplates"/>) has the same shape.
/// </summary>
public sealed record OrderTemplate(string Name, string Title, string Description, string Image, string[] Args, int DeadlineSeconds, TemplateArgument[]? Arguments = null, long? DiskBytes = null, string? Contract = null, string[]? Resume = null, string? ResumeFile = null, TemplateMeasure[]? Measures = null, long? JobMemoryBytes = null)
{
    public const long JobMemoryBytesMin = 1L << 30;

    public const long JobMemoryBytesMax = 1L << 40;

    public static readonly string[] ArgumentTypes = ["integer", "number", "text", "input", "choice"];

    public const int ChoicesMax = 20;

    public static readonly string[] Betters = ["higher", "lower"];

    private static readonly Regex MeasureShape = new(@"^[a-z][a-z0-9_]{0,31}\z", RegexOptions.CultureInvariant);

    private static readonly Regex ChoiceShape = new(@"^[A-Za-z0-9][A-Za-z0-9._:@/+-]{0,127}\z", RegexOptions.CultureInvariant);

    public const string InputRoot = "/input/";

    public string? DefaultOf(TemplateArgument argument)
    {
        var at = Array.IndexOf(Args, argument.Flag);
        return at >= 0 && at + 1 < Args.Length ? Args[at + 1] : null;
    }

    private static readonly Regex Integer = new(@"^-?[0-9]+\z", RegexOptions.CultureInvariant);

    private static readonly Regex Number = new(@"^-?[0-9]+(\.[0-9]+)?([eE][-+]?[0-9]+)?\z", RegexOptions.CultureInvariant);

    public string? Fault()
    {
        if (Args is null || Args.Length == 0) return $"{Name}: has no args";
        if (DiskBytes is < 1 or > ServerTemplate.DiskBytesMax) return $"{Name}: disk_bytes is not 1 to {ServerTemplate.DiskBytesMax}";
        if (JobMemoryBytes is < JobMemoryBytesMin or > JobMemoryBytesMax) return $"{Name}: job_memory_bytes is not {JobMemoryBytesMin} to {JobMemoryBytesMax}, which run-job's JobMemoryBytes takes";
        var arguments = Arguments ?? [];
        foreach (var a in arguments)
        {
            if (string.IsNullOrEmpty(a.Flag) || !a.Flag.StartsWith('-')) return $"{Name}: argument {a.Flag} is not a flag";
            if (arguments.Count(x => x.Flag == a.Flag) != 1) return $"{Name}: {a.Flag} is explained more than once";
            if (Args.Count(x => x == a.Flag) != 1) return $"{Name}: {a.Flag} is not in args exactly once";
            if (string.IsNullOrEmpty(a.Title) || string.IsNullOrEmpty(a.Description)) return $"{Name}: {a.Flag} has no title or description";
            if (!ArgumentTypes.Contains(a.Type)) return $"{Name}: {a.Flag} has type {a.Type}, not one of {string.Join(", ", ArgumentTypes)}";
            var value = DefaultOf(a);
            var numeric = a.Type is "integer" or "number";
            if (value is null || (value.StartsWith('-') && !(numeric && value.Length > 1 && char.IsAsciiDigit(value[1])))) return $"{Name}: {a.Flag} has no value after it in args";
            if (!numeric && (a.Min is not null || a.Max is not null)) return $"{Name}: {a.Flag} is {a.Type} and takes no range";
            if (a.Type == "input" && !IsInput(value)) return $"{Name}: {a.Flag} is an input whose default is not a key under {InputRoot}";
            if (a.Example is { } example && (a.Type != "input" || ExampleFault(example) is not null)) return $"{Name}: {a.Flag} has an example that {(a.Type != "input" ? "only an input takes" : ExampleFault(example))}";
            if (a.Type != "choice" && a.Choices is not null) return $"{Name}: {a.Flag} is {a.Type} and takes no choices";
            if (a.Type == "choice" && ChoicesFault(a.Choices, value) is { } wrong) return $"{Name}: {a.Flag} {wrong}";
            if (!numeric) continue;
            if (!Number.IsMatch(value) || !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) return $"{Name}: {a.Flag} has the default {value}, not a number";
            if (a.Type == "integer" && (!Integer.IsMatch(value) || (a.Min is { } lo && lo != Math.Floor(lo)) || (a.Max is { } hi && hi != Math.Floor(hi)))) return $"{Name}: {a.Flag} is an integer with a default or range that is not whole";
            if (a.Min is not { } min || a.Max is not { } max || !double.IsFinite(min) || !double.IsFinite(max) || min > max) return $"{Name}: {a.Flag} needs a min no larger than its max";
            if (number < min || number > max) return $"{Name}: {a.Flag} has the default {value} outside {min}..{max}";
        }
        if (MeasuresFault(Name, Measures ?? []) is { } measureFault) return measureFault;
        if (TemplateContract.Occurrences(Args, TemplateContract.DirPlaceholder) != 0) return $"{Name}: {TemplateContract.DirPlaceholder} is in args, where nothing fills it: only resume holds it";
        if (Resume is not null && (Resume.Length == 0 || TemplateContract.Occurrences(Resume, TemplateContract.DirPlaceholder) != 1)) return $"{Name}: resume does not hold {TemplateContract.DirPlaceholder} exactly once";
        if (Resume is not null && Resume.FirstOrDefault(r => r is not null && r.StartsWith('-') && Args.Contains(r)) is { } twice) return $"{Name}: resume's {twice} is in args already";
        if ((Resume is null) != (ResumeFile is null)) return $"{Name}: resume and resume_file go together";
        if (ResumeFile is not null && !ServerTemplate.FileName.IsMatch(ResumeFile)) return $"{Name}: resume_file names no one file";
        return TemplateContract.Refusal(Name, Contract);
    }

    private static string? ChoicesFault(string[]? choices, string value)
    {
        if (choices is null || choices.Length < 2 || choices.Length > ChoicesMax) return $"is a choice with no list of 2 to {ChoicesMax} choices";
        if (choices.Any(c => c is null || !ChoiceShape.IsMatch(c))) return "has a choice that is not one plain word of letters, digits and . _ : @ / + -";
        if (choices.Distinct(StringComparer.Ordinal).Count() != choices.Length) return "names a choice more than once";
        return choices.Contains(value, StringComparer.Ordinal) ? null : $"has the default {value}, not one of its choices";
    }

    public const long ExampleBytesMax = 1L << 30;

    private static readonly Regex Sha256Hex = new("^[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);

    private static string? ExampleFault(TemplateExample example)
    {
        if (string.IsNullOrEmpty(example.Title)) return "has no title";
        if (!Uri.TryCreate(example.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(url.UserInfo)) return "is not an https address";
        if (example.Bytes is < 1 or > ExampleBytesMax) return $"is not 1 B to {ExampleBytesMax} B";
        if (example.Sha256 is null || !Sha256Hex.IsMatch(example.Sha256)) return "has no lowercase SHA-256";
        return null;
    }

    private static bool IsInput(string value) =>
        value.StartsWith(InputRoot, StringComparison.Ordinal)
        && value[InputRoot.Length..] is var key
        && Storage.ObjectKeys.Refusal(key, "Inputs") is null;

    internal static string? MeasuresFault(string name, TemplateMeasure[] measures)
    {
        foreach (var m in measures)
        {
            if (m is null) return $"{name}: a measure is null";
            if (string.IsNullOrEmpty(m.Name) || !MeasureShape.IsMatch(m.Name)) return $"{name}: measure {m.Name} is not a name a training line may hold";
            if (measures.Count(x => x?.Name == m.Name) != 1) return $"{name}: measure {m.Name} is explained more than once";
            if (string.IsNullOrEmpty(m.Title) || string.IsNullOrEmpty(m.Description)) return $"{name}: measure {m.Name} has no title or description";
            if (m.Better is not null && !Betters.Contains(m.Better)) return $"{name}: measure {m.Name} is better {m.Better}, not one of {string.Join(", ", Betters)}";
        }
        return null;
    }
}

/// <summary>A model server: loads one file, named in its args by <c>{file}</c>, and answers the chat shape of the contract it names on its port.</summary>
public sealed record ServerTemplate(string Name, string Title, string Description, string Image, string Loads, string[] Args, int Port, int DeadlineSeconds, long DiskBytes, string? Contract = null)
{
    public const string FilePlaceholder = "{file}";

    public const int LowestPort = 1024;

    public const int DeadlineSecondsMax = 604800;

    public const long DiskBytesMax = 10995116277760;

    private static readonly Regex NameShape = new("^[a-z0-9][a-z0-9-]{0,63}\\z", RegexOptions.CultureInvariant);

    internal static readonly Regex Pinned = new("^[^@\\s]+@sha256:[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);

    internal static readonly Regex FileName = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\\z", RegexOptions.CultureInvariant);

    public string? Fault()
    {
        if (Name is null || !NameShape.IsMatch(Name)) return $"{Name}: a server's name is lowercase letters, digits and hyphens";
        if (string.IsNullOrEmpty(Title) || string.IsNullOrEmpty(Description)) return $"{Name}: has no title or description";
        if (Image is null || !Pinned.IsMatch(Image)) return $"{Name}: its image is not pinned by its digest";
        if (Loads is null || !FileName.IsMatch(Loads)) return $"{Name}: loads names no one file";
        if (Args is null || TemplateContract.Occurrences(Args, FilePlaceholder) != 1) return $"{Name}: {FilePlaceholder} is not in args exactly once";
        if (Port is < LowestPort or > 65535) return $"{Name}: port {Port} is not {LowestPort} to 65535, which run-job's Port takes";
        if (DeadlineSeconds is < 1 or > DeadlineSecondsMax) return $"{Name}: deadline_seconds is not 1 to {DeadlineSecondsMax}";
        if (DiskBytes is < 1 or > DiskBytesMax) return $"{Name}: disk_bytes is not 1 to {DiskBytesMax}";
        return TemplateContract.Refusal(Name, Contract);
    }
}

/// <summary>
/// A model scorer (Windlet.Ui#253): loads one file, named in its args by <c>{file}</c>, scores it on an evaluation file named by <c>{eval}</c>,
/// and prints its score as one training line of the contract it names, with the measures it lists.
/// </summary>
public sealed record ScorerTemplate(string Name, string Title, string Description, string Image, string Loads, string[] Args, int DeadlineSeconds, long DiskBytes, TemplateMeasure[] Measures, string? Contract = null)
{
    public const string EvalPlaceholder = "{eval}";

    public string? Fault()
    {
        var asServer = new ServerTemplate(Name, Title, Description, Image, Loads, (Args ?? []).Where(a => a != EvalPlaceholder).ToArray(), ServerTemplate.LowestPort, DeadlineSeconds, DiskBytes, Contract).Fault();
        if (asServer is not null) return asServer.Replace("a server's", "a scorer's");
        if (TemplateContract.Occurrences(Args!, EvalPlaceholder) != 1) return $"{Name}: {EvalPlaceholder} is not in args exactly once";
        if (Measures is null || Measures.Length == 0) return $"{Name}: a scorer lists its measures";
        if (OrderTemplate.MeasuresFault(Name, Measures) is { } measureFault) return measureFault;
        if (Measures[0].Better is null) return $"{Name}: its first measure, the score models are compared by, is not better higher or lower";
        return null;
    }

    /// <summary>
    /// The value an order of this scorer gave the placeholder: the value after the flag the placeholder follows in its args, wherever
    /// the order put that flag, or for a placeholder that follows no flag the order's arg at its place when both hold as many; else null.
    /// </summary>
    public string? ValueIn(IReadOnlyList<string> orderArgs, string placeholder)
    {
        var at = Array.IndexOf(Args, placeholder);
        if (at < 0) return null;
        if (at > 0 && Args[at - 1].StartsWith('-'))
        {
            var flag = orderArgs.ToList().IndexOf(Args[at - 1]);
            return flag >= 0 && flag + 1 < orderArgs.Count ? orderArgs[flag + 1] : null;
        }
        return orderArgs.Count == Args.Length ? orderArgs[at] : null;
    }
}

public sealed record TemplateArgument(string Flag, string Title, string Description, string Type, double? Min = null, double? Max = null, TemplateExample? Example = null, string[]? Choices = null);

public sealed record TemplateExample(string Title, string Url, long Bytes, string Sha256);

/// <summary>A measure a template's training lines hold, said for a person: its name on the line, what to call it, what it measures in a sentence, and which way is better, <c>higher</c> or <c>lower</c>; none for a setting or a reading that is no score.</summary>
public sealed record TemplateMeasure(string Name, string Title, string Description, string? Better = null);

/// <summary>The platform's stacks and the runtimes the nodes keep, read from <c>stacks.json</c> beside the host.</summary>
public sealed class StackCatalogue
{
    /// <summary>The registry namespace the stacks live in: no account's (an account's is its id), and pushed by administrators alone.</summary>
    public const string Namespace = "stacks";

    /// <summary>The registry namespace the Playground's images live in, its templates' and servers': no account's, and pushed by administrators alone.</summary>
    public const string PlaygroundNamespace = "playground";

    public List<Stack> Stacks { get; init; } = [];

    public List<Runtime> Runtimes { get; init; } = [];

    public List<OrderTemplate> Templates { get; init; } = [];

    public List<ServerTemplate> Servers { get; init; } = [];

    public List<ScorerTemplate> Scorers { get; init; } = [];

    /// <summary>Whether a recipe step reading <paramref name="query"/> leads anywhere: get-stacks only while a stack is listed, so run-a-model is not published over an empty list (Windlet.Ui#216).</summary>
    public bool Leads(string query) => query != "get-stacks" || Stacks.Count > 0;

    /// <summary>The catalogue at <paramref name="path"/>, refused whole when an entry is one an order could not take as it is, naming every fault, so the host never serves it.</summary>
    public static StackCatalogue Load(string path)
    {
        if (!File.Exists(path)) return new StackCatalogue();
        var catalogue = JsonSerializer.Deserialize<StackCatalogue>(File.ReadAllText(path), Menu.Json) ?? new StackCatalogue();
        var faults = catalogue.Stacks.Select(s => s.Fault()).Concat(catalogue.Templates.Select(t => t.Fault())).Concat(catalogue.Servers.Select(s => s.Fault())).Concat(catalogue.Scorers.Select(s => s.Fault())).OfType<string>().ToList();
        if (faults.Count > 0) throw new InvalidDataException($"{path}: {string.Join("; ", faults)}");
        return catalogue;
    }

    /// <summary>The stack whose image is exactly <paramref name="reference"/>, the registry's host compared as Docker does.</summary>
    public Stack? Find(string reference) =>
        Stacks.FirstOrDefault(s => string.Equals(Normalised(s.Image), Normalised(reference), StringComparison.Ordinal));

    /// <summary>
    /// The runtimes a node is given a pull of on the registry at <paramref name="registryHost"/>: those whose copy is on it, in
    /// their own repository. Only these are listed by get-runtimes, so a node keeps what it can pull.
    /// </summary>
    public IEnumerable<Runtime> RuntimesOn(string registryHost) =>
        Runtimes.Where(r => ImageRegistry.IsOn(r.Image, registryHost) && IsOwnRepository(r));

    /// <summary>The runtime of that name of those <see cref="RuntimesOn"/> lists.</summary>
    public Runtime? FindRuntime(string name, string registryHost) =>
        RuntimesOn(registryHost).FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.Ordinal));

    /// <summary>
    /// Whether a runtime's copy is its own repository, <c>stacks/&lt;its name&gt;</c>, and no stack's: a node's pull of a runtime
    /// never opens a stack's weights, which are pulled for an order of it alone, nor anything outside the stacks namespace.
    /// </summary>
    public bool IsOwnRepository(Runtime runtime)
    {
        var repository = ImageRegistry.Repository(runtime.Image);
        return repository == $"{Namespace}/{runtime.Name}"
            && !Stacks.Any(s => string.Equals(ImageRegistry.Repository(s.Image), repository, StringComparison.Ordinal));
    }

    /// <summary>Whether a reference's repository is in the stacks namespace, <c>stacks/&lt;repository&gt;</c>.</summary>
    public static bool IsStackRepository(string reference) => InNamespace(ImageRegistry.Repository(reference));

    /// <summary>Whether a repository's name is in the stacks namespace.</summary>
    public static bool InNamespace(string repository) => Within(repository, Namespace);

    /// <summary>Whether a reference's repository is in the Playground's namespace, <c>playground/&lt;repository&gt;</c>.</summary>
    public static bool IsPlaygroundRepository(string reference) => InPlayground(ImageRegistry.Repository(reference));

    /// <summary>Whether a repository's name is in the Playground's namespace.</summary>
    public static bool InPlayground(string repository) => Within(repository, PlaygroundNamespace);

    /// <summary>Whether a repository's name is in a namespace of the platform's, which administrators alone push to.</summary>
    public static bool IsPlatformRepository(string repository) => InNamespace(repository) || InPlayground(repository);

    /// <summary>Whether a template or a server runs exactly <paramref name="reference"/>, pinned by its digest, the registry's host compared as Docker does.</summary>
    public bool PinsPlayground(string reference) =>
        Templates.Select(t => t.Image).Concat(Servers.Select(s => s.Image)).Concat(Scorers.Select(s => s.Image))
            .Any(image => ServerTemplate.Pinned.IsMatch(image) && string.Equals(Normalised(image), Normalised(reference), StringComparison.Ordinal));

    private static bool Within(string repository, string space) =>
        repository.Length > space.Length + 1 && repository.StartsWith(space + "/", StringComparison.Ordinal);

    private static string Normalised(string reference)
    {
        var slash = reference.IndexOf('/');
        return slash < 0 ? reference : reference[..slash].ToLowerInvariant() + reference[slash..];
    }
}
