using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// An account's own training templates (windlet-io/Windlet.Ui#24): a template of the catalogue's shape that the account saved under a
/// name, held to the rules a catalogue template is held to, and kept by Windlet.Accounting as the JSON object written here.
/// </summary>
public static class SavedTemplates
{
    /// <summary>The most characters a saved template's JSON holds, Windlet.Accounting's bound.</summary>
    public const int MaxChars = 65536;

    public const int TitleMaxLength = 80;

    private const int UnitsACharacter = 16;

    /// <summary>The most args run-job takes: what a template's args and its resume's hold together.</summary>
    public const int ArgsMax = 64;

    public const int DescriptionMaxLength = 1024;

    /// <summary>The template a save-template command names, its title and description as plain text; a text that holds none is null.</summary>
    public static OrderTemplate Read(JsonObject data)
    {
        var whole = (JsonObject)data.DeepClone();
        // JSON Schema's integer is a number with no fraction: 600 and 600.0 alike, read as the integer.
        foreach (var field in new[] { "DeadlineSeconds", "DiskBytes", "JobMemoryBytes" })
            if (whole[field] is JsonValue number && number.TryGetValue<double>(out var value)) whole[field] = (long)value;
        var sent = whole.Deserialize<OrderTemplate>()!;
        // The schema bounds both in characters as a person counts them, each of which may take several of the units Sanitise counts.
        return sent with { Title = InputText.Sanitise(sent.Title, UnitsACharacter * TitleMaxLength)!, Description = InputText.Sanitise(sent.Description, UnitsACharacter * DescriptionMaxLength)! };
    }

    public static string Write(OrderTemplate template) => JsonSerializer.Serialize(template, Menu.Json);

    /// <summary>The account's templates as the catalogue's, those the catalogue holds a name of left out: the catalogue's is the one listed.</summary>
    public static IReadOnlyList<OrderTemplate> Of(IReadOnlyList<SavedTemplate> saved, StackCatalogue catalogue) =>
        saved.OrderBy(s => s.Name, StringComparer.Ordinal).Select(s => Parse(s.Json)).OfType<OrderTemplate>().Where(t => !Catalogued(catalogue, t.Name)).ToList();

    private static OrderTemplate? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<OrderTemplate>(json, Menu.Json) is { Name.Length: > 0, Image.Length: > 0, Args: not null, Title: not null, Description: not null } template ? template : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Catalogued(StackCatalogue catalogue, string name) =>
        catalogue.Templates.Any(t => t.Name == name) || catalogue.Stacks.Any(s => s.Name == name);

    /// <summary>Why the account cannot save this template, naming the field and the fix, or null when an order could take it as it is.</summary>
    public static string? Refusal(OrderTemplate template, string tenantId, StackCatalogue catalogue, AppSettings settings)
    {
        if (Catalogued(catalogue, template.Name))
            return $"Name: {template.Name} is a template of the platform's, and a template is told apart by its name. Choose another name.";
        if (string.IsNullOrEmpty(template.Title)) return $"Title: say what to call the template, in plain text of at most {TitleMaxLength} characters, none of them built from more than {UnitsACharacter} code units.";
        if (string.IsNullOrEmpty(template.Description)) return $"Description: say what the template does, in plain text of at most {DescriptionMaxLength} characters, none of them built from more than {UnitsACharacter} code units.";
        if (!ImageRegistry.Readable(template.Image))
            return "Image: this does not read as an image reference as Docker reads one, such as ghcr.io/acme/train:1.2 or busybox@sha256:<hex>. Name the image as its registry lists it, as run-job's Image.";
        var own = settings.Registry.Enabled && ImageRegistry.IsOn(template.Image, settings.Registry.Host);
        if (own && !ImageRegistry.IsInNamespace(template.Image, tenantId))
            return $"Image: on {settings.Registry.Host} an account's template runs only an image under its own id, {settings.Registry.Host}/{tenantId}/<repository>:<tag>. Push the image there (read get-registry) and name it; the platform's own images are the templates get-templates lists already.";
        if (!own && ImageRegistry.IsLocal(ImageRegistry.Of(template.Image)))
            return "Image: its registry is not a public one, which no node pulls from. Push the image to a public registry, or to the account's own (read get-registry), and name it there.";
        if (template.Args.Length + (template.Resume?.Length ?? 0) > ArgsMax)
            return $"Resume: Args and Resume hold {template.Args.Length + template.Resume!.Length} args together, and a continued run sends both: run-job takes {ArgsMax} at most. Shorten one.";
        if (template.Fault() is { } fault)
            return $"The template is not one an order could take as it is: {fault}. get-templates shows the platform's templates, held to the same rules.";
        return Write(template).Length > MaxChars ? $"The template is larger than {MaxChars} characters as JSON: shorten its args and descriptions." : null;
    }

    /// <summary>Whether two references name one repository of one registry.</summary>
    public static bool SameRepository(string template, string? image) =>
        image is { Length: > 0 } && ImageRegistry.Readable(image) && ImageRegistry.Of(template) == ImageRegistry.Of(image) && ImageRegistry.Repository(template) == ImageRegistry.Repository(image);

    /// <summary>
    /// The account's template an order ran: the one of its exact image, else the one of the same repository when that is the
    /// account's own on the platform's registry, where only it pushes. A public image is matched exactly alone, as the catalogue's is:
    /// another tag of it is anyone's.
    /// </summary>
    public static OrderTemplate? Ran(IReadOnlyList<OrderTemplate> own, string? image, string tenantId, AppSettings settings) =>
        own.FirstOrDefault(t => t.Image == image)
        ?? own.FirstOrDefault(t => IsOwnRepository(t.Image, tenantId, settings) && SameRepository(t.Image, image));

    /// <summary>Whether a run of one of two templates of an account could be taken for the other's (<see cref="Ran"/>): the same image, or one repository of the account's own on the platform's registry.</summary>
    public static bool Clash(OrderTemplate held, OrderTemplate saved, string tenantId, AppSettings settings) =>
        held.Image == saved.Image || (IsOwnRepository(held.Image, tenantId, settings) && SameRepository(held.Image, saved.Image));

    private static bool IsOwnRepository(string image, string tenantId, AppSettings settings) =>
        settings.Registry.Enabled && ImageRegistry.IsOn(image, settings.Registry.Host) && ImageRegistry.IsInNamespace(image, tenantId);
}
