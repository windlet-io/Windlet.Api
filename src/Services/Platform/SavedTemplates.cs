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

    public const int DescriptionMaxLength = 1024;

    /// <summary>The template a save-template command names, its title and description as plain text; a text that holds none is null.</summary>
    public static OrderTemplate Read(JsonObject data)
    {
        var sent = data.Deserialize<OrderTemplate>()!;
        return sent with { Title = InputText.Sanitise(sent.Title, TitleMaxLength)!, Description = InputText.Sanitise(sent.Description, DescriptionMaxLength)! };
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
        if (string.IsNullOrEmpty(template.Title)) return "Title: say what to call the template, in plain text.";
        if (string.IsNullOrEmpty(template.Description)) return "Description: say what the template does, in plain text.";
        if (!ImageRegistry.Readable(template.Image))
            return "Image: this does not read as an image reference as Docker reads one, such as ghcr.io/acme/train:1.2 or busybox@sha256:<hex>. Name the image as its registry lists it, as run-job's Image.";
        var own = settings.Registry.Enabled && ImageRegistry.IsOn(template.Image, settings.Registry.Host);
        if (own && !ImageRegistry.IsInNamespace(template.Image, tenantId))
            return $"Image: on {settings.Registry.Host} an account's template runs only an image under its own id, {settings.Registry.Host}/{tenantId}/<repository>:<tag>. Push the image there (read get-registry) and name it; the platform's own images are the templates get-templates lists already.";
        if (!own && ImageRegistry.IsLocal(ImageRegistry.Of(template.Image)))
            return "Image: its registry is not a public one, which no node pulls from. Push the image to a public registry, or to the account's own (read get-registry), and name it there.";
        if (template.Fault() is { } fault)
            return $"The template is not one an order could take as it is: {fault}. get-templates shows the platform's templates, held to the same rules.";
        return Write(template).Length > MaxChars ? $"The template is larger than {MaxChars} characters as JSON: shorten its args and descriptions." : null;
    }

    /// <summary>The account's template an order ran: the one of its exact image, else the one of the same repository.</summary>
    public static OrderTemplate? Ran(IReadOnlyList<OrderTemplate> own, string? image) =>
        own.FirstOrDefault(t => t.Image == image)
        ?? own.FirstOrDefault(t => image is { Length: > 0 } && ImageRegistry.Readable(image) && ImageRegistry.Of(t.Image) == ImageRegistry.Of(image) && ImageRegistry.Repository(t.Image) == ImageRegistry.Repository(image));
}
