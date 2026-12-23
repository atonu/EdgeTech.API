using System.Text.RegularExpressions;
using EdgeTech.API.Models;

namespace EdgeTech.API.Services;

/// <summary>
/// Resolution and indoor/outdoor use, read from what the admin already typed. Only for products in camera categories,
/// so a "waterproof" power adapter is not listed as an outdoor camera.
/// </summary>
public static partial class CameraTraits
{
    /// <summary>For example "2MP", or null.</summary>
    public static string? Resolution(Product product, Category? category)
    {
        if (!IsCamera(category)) return null;
        var match = Megapixels().Match(product.Name);
        if (!match.Success) match = Megapixels().Match(product.ShortDescription ?? "");
        return match.Success ? $"{match.Groups[1].Value}MP" : null;
    }

    /// <summary>"indoor", "outdoor" or null. The product name decides before the details do.</summary>
    public static string? Placement(Product product, Category? category)
    {
        if (!IsCamera(category)) return null;
        var details = $"{product.ShortDescription} {string.Join(' ', product.Specifications.Select(s => $"{s.Key} {s.Value}"))}";
        foreach (var text in new[] { product.Name, details })
        {
            if (Outdoor().IsMatch(text)) return "outdoor";
            if (Indoor().IsMatch(text)) return "indoor";
        }
        return null;
    }

    private static bool IsCamera(Category? category) => category?.Slug.Contains("camera", StringComparison.OrdinalIgnoreCase) == true;

    [GeneratedRegex(@"(?<![\d.])(\d{1,2})\s*-?(?:MP\b|MP\+|Mega\s?pixel)", RegexOptions.IgnoreCase)]
    private static partial Regex Megapixels();
    [GeneratedRegex(@"\boutdoor\b|\bIP6[5-8]\b|weather\s?proof|water\s?proof", RegexOptions.IgnoreCase)]
    private static partial Regex Outdoor();
    [GeneratedRegex(@"\bindoor\b", RegexOptions.IgnoreCase)]
    private static partial Regex Indoor();
}
