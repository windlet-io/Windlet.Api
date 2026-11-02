using System.Text;

namespace Windlet.Services;

/// <summary>
/// The market's own reading of written text (Windlet.Market's Domain/Services/InputText): NFC, C0/C1 controls and the BOM
/// stripped, a lone surrogate refused, trimmed, then bounded. The edge reads it the same way, so what the market would drop
/// silently is refused here in words. A person's prose keeps its lines (multiline), as Windlet.Accounting's reading of it does.
/// </summary>
public static class InputText
{
    private const char ByteOrderMark = (char)0xFEFF;

    public static string? Sanitise(string? raw, int maxLength, bool multiline = false)
    {
        if (raw is null) return null;
        var text = raw.Normalize(NormalizationForm.FormC);
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return null;
                sb.Append(c).Append(text[++i]);
                continue;
            }
            if (char.IsLowSurrogate(c)) return null;
            if (c == ByteOrderMark) continue;
            if (char.IsControl(c))
            {
                if (multiline && c is '\t' or '\n' or '\r') sb.Append(c);
                continue;
            }
            sb.Append(c);
        }
        var result = sb.ToString().Trim();
        return result.Length == 0 || result.Length > maxLength ? null : result;
    }
}
