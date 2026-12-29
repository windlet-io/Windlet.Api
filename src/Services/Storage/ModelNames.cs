using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Storage;

/// <summary>
/// The name of a file an order's output holds (Windlet.Ui#252): the one a person gave it with name-model, else one made from what the order
/// ran, the input file it read and then each of its template's arguments set otherwise than the template's own, by its title. An order run on an
/// earlier build of a template's own playground image (the same registry and repository, another digest) is read by that template; a public
/// image a template also runs, such as busybox, is matched only exactly.
/// </summary>
public static class ModelNames
{
    public const int NameMaxLength = 80;

    public const string Own = "own";

    public const string Made = "made";

    private const string Joint = " · ";

    public static string MadeOf(string order, string? image, IReadOnlyList<string> args, IReadOnlyList<string> inputs, StackCatalogue catalogue, string folder = "", OrderTemplate? ran = null)
    {
        var at = folder.TrimEnd('/') is { Length: > 0 } f ? Joint + f : "";
        var room = Math.Max(NameMaxLength - at.Length, NameMaxLength / 2);
        var template = TemplateOf(catalogue, image) ?? ran;
        var bare = $"Order {order[..Math.Min(6, order.Length)]}";
        if (template is null) return InputText.Sanitise(Cut((bare + at).Normalize(System.Text.NormalizationForm.FormC), NameMaxLength), NameMaxLength) ?? bare;
        var arguments = template.Arguments ?? [];
        var input = arguments.FirstOrDefault(a => a.Type == "input") is { } file ? ValueOf(args, file.Flag) : null;
        input ??= inputs.FirstOrDefault();
        var parts = new List<string>();
        if (input?[(input.LastIndexOf('/') + 1)..] is { Length: > 0 } fileName) parts.Add(fileName);
        foreach (var argument in arguments.Where(a => a.Type != "input"))
        {
            var value = ValueOf(args, argument.Flag);
            if (value is not null && value != template.DefaultOf(argument)) parts.Add($"{argument.Title} {value}");
        }
        var made = parts.Count == 0 ? template.Title : string.Join(Joint, parts);
        var head = InputText.Sanitise(Cut(made.Normalize(System.Text.NormalizationForm.FormC), room), NameMaxLength) ?? template.Title;
        return InputText.Sanitise(Cut((head + at).Normalize(System.Text.NormalizationForm.FormC), NameMaxLength), NameMaxLength) ?? head;
    }

    /// <summary>The template an order ran: the one of its exact image, else the one of the same playground repository.</summary>
    internal static OrderTemplate? TemplateOf(StackCatalogue catalogue, string? image) =>
        catalogue.Templates.FirstOrDefault(t => t.Image == image) ?? catalogue.Templates.FirstOrDefault(t => SameRepository(t.Image, image));

    internal static bool SameRepository(string template, string? image) =>
        image is { Length: > 0 } && StackCatalogue.IsPlaygroundRepository(template) && ImageRegistry.Of(template) == ImageRegistry.Of(image) && ImageRegistry.Repository(template) == ImageRegistry.Repository(image);

    private static string Cut(string text, int most)
    {
        if (text.Length <= most) return text;
        var info = new System.Globalization.StringInfo(text);
        var kept = new System.Text.StringBuilder();
        for (var i = 0; i < info.LengthInTextElements; i++)
        {
            var element = info.SubstringByTextElements(i, 1);
            if (kept.Length + element.Length > most - 1) break;
            kept.Append(element);
        }
        return kept.ToString().TrimEnd() + "…";
    }

    /// <summary>A path the market names: relative, with no backslash, control character, or empty, . or .. segment (its Ordering's own rule).</summary>
    public static bool Nameable(string path) =>
        path.Length is > 0 and <= 1024 && !path.Contains('\\') && !path.Any(char.IsControl) && path.Split('/').All(segment => segment is not ("" or "." or ".."));

    internal static string? ValueOf(IReadOnlyList<string> args, string flag)
    {
        for (var i = args.Count - 2; i >= 0; i--)
            if (args[i] == flag) return args[i + 1];
        return null;
    }
}
