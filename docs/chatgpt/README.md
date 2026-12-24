# Cloakroom in ChatGPT

Cloakroom's MCP server (`/mcp`) works as a private ChatGPT app. Each person connects their own Cloakroom account, so ChatGPT only ever sees that person's wardrobe.

## Connect

Each person does this once, on ChatGPT on the web, signed in to their own ChatGPT account:

1. Open Cloakroom, go to **Settings → ChatGPT** and copy the MCP URL. It's your Cloakroom address followed by `/mcp`, for example `https://cloakroom.adamratzman.com/mcp`.
2. Go to [chatgpt.com/plugins](https://chatgpt.com/plugins), select **+**, then **Add custom MCP server**.
3. Name it `Cloakroom`, paste the MCP URL as the server URL and choose **OAuth** for authentication. Cloakroom registers ChatGPT as a client on its own, so leave the client ID and secret empty.
4. Read the warning, select **I understand and want to continue**, then **Create as a plugin**.
5. Install it from your [personal plugins](https://chatgpt.com/plugins?view=personal).
6. In a new chat, type `@` and pick **Cloakroom**. If ChatGPT shows separate Chat and Work options, choose **Work**.
7. Sign in to Cloakroom when ChatGPT asks, and approve access for your account.

If you don't see **Add custom MCP server**, your ChatGPT plan or workspace doesn't allow custom apps yet. On a workspace plan, an admin has to allow it. Older ChatGPT versions called this Developer mode, under Settings → Apps.

After Cloakroom is updated, open the plugin's details page in ChatGPT and select **Refresh** so ChatGPT picks up new tools and instructions.

To disconnect, remove the plugin in ChatGPT, or revoke the connection in Cloakroom under **Settings → ChatGPT**.

## What's here

| Path | What it is |
| --- | --- |
| `plugin.json` | Plugin manifest: name, description, icon and starter prompts |
| `mcp.json` | The MCP server and its OAuth endpoints. Uses `cloakroom.adamratzman.com`. Replace it with your own address if you host your own |
| `skills/cloakroom/SKILL.md` | How ChatGPT should work with Cloakroom. The server also sends this as its instructions |
| `assets/` | The app icon, copied from `src/web/wwwroot/icons` |

Adding the server URL as above is enough for a private app. `plugin.json` and `mcp.json` are only needed if you package Cloakroom as a plugin ZIP.

## How it behaves

- **Reads and writes.** Every tool says whether it only reads, whether it overwrites or removes something, and whether it fetches pages from the web. ChatGPT asks before running anything that changes your wardrobe. Approving a photo, deleting, archiving and stopping a share are marked as overwrites.
- **Widgets.** Three small cards render inside the chat. They don't load anything from the internet; photos arrive with the tool result.
  - `render_photo_review`: the original photo beside the current draft and its revision number, with **Approve**, **Keep original** and **Request a change**. Approve sends the revision number and garment version you were shown, so an out-of-date card can't approve a newer draft.
  - `render_garments`: pieces, saved outfits and suggested looks as cards, each with **Open in Cloakroom**.
  - `render_packing_list`: a trip's packing list you can tick off. Ticks save straight to Cloakroom.
- **Continuity.** Every result has the record's id and a link that opens the same record in the app. If something changed in the app since ChatGPT last looked, the write is refused and ChatGPT shows the current version first.

The tool hints, status text and widgets live in `src/api/features/McpApp.cs` and `McpWidgetHtml.cs`.
