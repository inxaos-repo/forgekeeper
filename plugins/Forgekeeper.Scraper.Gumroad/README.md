# Forgekeeper Gumroad plugin (`gumroad`)

Syncs the files from your **Gumroad buyer library** (things you bought) into
`sources/gumroad/<creator>/<product>/`.

Gumroad's public API and its MCP server are seller-only; they don't expose buyer
downloads. This plugin reads the same pages the browser uses:

| Step | Request | Data |
|------|---------|------|
| Library | `GET https://gumroad.com/library[?page=N]` (+ `?show_archived_only=true`) | Inertia `data-page` JSON: `props.results[]` = `{product{name,creator{name,profile_url},thumbnail_url}, purchase{id,download_url,variants}}`, `props.pagination{page,pages}` |
| Content page | `GET https://gumroad.com/d/<token>` | `props.purchase{id,product_id,product_permalink,variant_id,created_at,product_long_url}`, `props.content.content_items[]` (`type=file`: `id,file_name,extension,file_size,download_url`) |
| File | `GET https://gumroad.com/r/<token>/product_files?product_file_ids[]=<id>` | 302 to a signed `files.gumroad.com` URL |

One Forgekeeper model per purchase (`externalId` = purchase id). Purchases with a
variant get the variant in the folder name, e.g. `Supply Outpost (STL + Supports)`.

## Auth

Set **Gumroad Website Session** (`GUMROAD_SESSION`, stored encrypted in the DB) to the
`remember_user_token` cookie value from a logged-in gumroad.com browser, or a full
`Cookie:` header. The cookie is only sent to `gumroad.com`, never to the file CDN.
A login redirect or HTML instead of a file stops the sync as *auth expired*.

```bash
curl -X PUT $FK/api/v1/plugins/gumroad/config -H 'content-type: application/json' \
  -d '{"GUMROAD_SESSION":"<remember_user_token value>"}'
```

## Settings

| Key | Default | Meaning |
|-----|---------|---------|
| `DRY_RUN` | `true` | List what would be downloaded; no files written |
| `NEW_ONLY` | `true` | Skip purchases already in the library (by `externalId`) |
| `MAX_ITEMS` | `25` | Max purchases per sync (0 = unlimited) |
| `DELAY_MS` | `2000` | Pause between requests |
| `INCLUDE_ARCHIVED` | `true` | Also sync purchases you archived in Gumroad |
| `EXTRACT_ARCHIVES` | `true` | Extract `.zip` files into `<zip name>/` next to the zip (zip-slip safe, skips `__MACOSX`) |
| `DELETE_ARCHIVES` | `false` | Delete the zip after a successful extraction |
| `MIN_FREE_GB` | `20` | Refuse a purchase if free space < download size (x2 when extracting) + this |

DRY_RUN / NEW_ONLY / MAX_ITEMS / failed-ledger are applied by the host (`PluginHostService`), as for MMF.

## Re-sync

`POST /api/v1/plugins/gumroad/sync` with `DRY_RUN=false`. Re-runs are idempotent:
already-synced purchases are skipped (NEW_ONLY), and files already on disk with the
expected size are not downloaded again. Then run a library scan so new models are indexed.
