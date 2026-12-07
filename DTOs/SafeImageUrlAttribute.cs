using System.ComponentModel.DataAnnotations;

namespace ShopSphere.Api.DTOs;

public sealed class SafeImageUrlAttribute : ValidationAttribute
{
    public override bool IsValid(object? value)
    {
        if (value == null || string.IsNullOrWhiteSpace(value.ToString()))
            return true;

        var text = value.ToString()!;

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return uri.Scheme == Uri.UriSchemeHttp ||
                   uri.Scheme == Uri.UriSchemeHttps;
        }

        return text.StartsWith(
                   "/images/",
                   StringComparison.OrdinalIgnoreCase)
               && !text.StartsWith("//")
               && !text.Contains("..")
               && !text.Contains('\\');
    }
}