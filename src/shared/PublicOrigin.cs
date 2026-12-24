using Microsoft.Extensions.Configuration;

namespace Cloakroom;

// The address people use for Cloakroom, like https://cloakroom.example.com, from the AppHost's public-origin parameter.
// Links, emails and OAuth metadata use it, so they don't depend on which host a request reached the app through.
// Unset (local runs), callers fall back to the address of the request.
public static class PublicOrigin
{
    public const string Key = "Cloakroom:PublicOrigin";

    public static string? From(IConfiguration? configuration) => Normalize(configuration?[Key]);

    public static string? Normalize(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.Host.Length > 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
}
