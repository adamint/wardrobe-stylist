# Wardrobe Stylist

A wardrobe styling app built with [Aspire](https://aspire.dev). Every app here is a .NET [file-based app](https://learn.microsoft.com/dotnet/core/sdk/file-based-apps), with no `.csproj` files.

| Path | What it is |
| --- | --- |
| `apphost.cs` | Aspire AppHost that wires up the API and web frontend |
| `src/api/api.cs` | Minimal API for wardrobe items and outfit suggestions (in-memory for now) |
| `src/web/web.cs` | Web frontend that serves the UI and forwards `/api/*` to the API |

## Run

Requires the .NET 10 SDK and the [Aspire CLI](https://aspire.dev/get-started/install-cli/).

```bash
aspire start
```
