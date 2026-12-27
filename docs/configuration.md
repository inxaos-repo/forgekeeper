# Configuration Reference

Forgekeeper is configured via environment variables, `appsettings.json`, or a combination of both. Environment variables take precedence and use the `__` (double underscore) separator for nested values.

## Environment Variables

### Required

| Variable | Description | Example |
|----------|-------------|---------|
| `ConnectionStrings__ForgeDb` | PostgreSQL connection string | `Host=postgres;Port=5432;Database=forgekeeper;Username=forgekeeper;Password=forgekeeper` |
| `Storage__BasePaths__0` | Root path to your 3D printing collection | `/mnt/3dprinting` |

### Recommended

| Variable | Description | Default |
|----------|-------------|---------|
| `FORGEKEEPER_ENCRYPTION_KEY` | Key for encrypting stored plugin secrets. Generate with `openssl rand -hex 32` | (none — secrets stored unencrypted) |
| `Security__ApiKey` | API key for authenticating requests (via `X-Api-Key` header). If unset, all requests are allowed. | (none — open access) |

### Storage

| Variable | Description | Default |
|----------|-------------|---------|
| `Storage__BasePaths__0` | Primary library path | (required) |
| `Storage__ThumbnailDir` | Thumbnail directory name (relative to base path) | `.thumbnails` |
| `Forgekeeper__PluginsDirectory` | Path to scraper plugin DLLs | `/app/plugins` |
| `Forgekeeper__SourcesDirectory` | Path to sources directory | `{BasePath}/sources` |

### Thumbnails

| Variable | Description | Default |
|----------|-------------|---------|
| `Thumbnails__Enabled` | Enable/disable thumbnail generation | `true` |
| `Thumbnails__Renderer` | Thumbnail renderer (`stl-thumb`) | `stl-thumb` |
| `Thumbnails__Size` | Thumbnail dimensions (pixels or `WxH`) | `256` |
| `Thumbnails__Format` | Output format | `webp` |

### Search

| Variable | Description | Default |
|----------|-------------|---------|
| `Search__MinTrigramSimilarity` | Minimum pg_trgm similarity score for fuzzy search (0.0-1.0). Lower = more results, less precise. | `0.3` |

### Import

| Variable | Description | Default |
|----------|-------------|------|
| `Import__WatchDirectories__0` | First directory to auto-scan for imports (repeat for more) | (none) |
| `Import__AutoImportEnabled` | Enable automatic import processing on a schedule | `false` |
| `Import__IntervalMinutes` | How often to check watch directories (minutes) | `30` |

### Plugins

| Variable | Description | Default |
|----------|-------------|------|
| `Forgekeeper__HotReloadEnabled` | Enable hot-reload of plugins without service restart | `false` |
| `Plugins__RegistryUrl` | URL for the community plugin registry JSON | `https://raw.githubusercontent.com/forgekeeper/plugin-registry/main/registry.json` |
| `Plugins__RegistryCacheHours` | How long to cache the registry locally (hours) | `24` |
| `Plugins__AutoUpdate__Enabled` | Enable background update checks | `false` |
| `Plugins__AutoUpdate__IntervalHours` | How often to check for updates (hours) | `24` |
| `Plugins__AutoUpdate__Mode` | `notify` (badge only) or `apply` (auto-install compatible) | `notify` |
| `Plugins__PreferBundled` | `true` = image-bundled plugins (`/app/plugins`) win over `/data/plugins`. Set `true` in prod. | `false` |
| `Scanner__RepairNonUtf8Names` | Rename file names that aren't valid UTF-8 to valid UTF-8 on disk; otherwise warn and keep them (#82) | `false` |

Per-plugin settings (`DRY_RUN`, `MAX_ITEMS`, `MAX_UNZIP_BACKLOG`, `SYNC_INTERVAL_HOURS`, …) are stored in the
`plugin_configs` table, not env vars. MMF keys are listed in [mmf-plugin.md](mmf-plugin.md).

### ASP.NET Core

| Variable | Description | Default |
|----------|-------------|---------|
| `ASPNETCORE_ENVIRONMENT` | Runtime environment (`Development`, `Production`) | `Production` |
| `ASPNETCORE_URLS` | Listen URLs | `http://+:5000` |

### Logging (Serilog)

| Variable | Description | Default |
|----------|-------------|---------|
| `Serilog__MinimumLevel__Default` | Default log level | `Information` |
| `Serilog__MinimumLevel__Override__Microsoft` | Microsoft framework log level | `Warning` |
| `Serilog__MinimumLevel__Override__Microsoft.EntityFrameworkCore` | EF Core log level | `Warning` |

## appsettings.json Structure

```json
{
  "ConnectionStrings": {
    "ForgeDb": "Host=localhost;Port=5432;Database=forgekeeper;Username=forgekeeper;Password=forgekeeper"
  },
  "Storage": {
    "BasePaths": ["/mnt/3dprinting"],
    "ThumbnailDir": ".thumbnails"
  },
  "Forgekeeper": {
    "PluginsDirectory": "/app/plugins",
    "SourcesDirectory": "/mnt/3dprinting/sources"
  },
  "Thumbnails": {
    "Enabled": true,
    "Renderer": "stl-thumb",
    "Size": "256",
    "Format": "webp"
  },
  "Search": {
    "MinTrigramSimilarity": 0.3
  },
  "Import": {
    "WatchDirectories": [],
    "AutoImportEnabled": false,
    "IntervalMinutes": 30
  },
  "Plugins": {
    "HotReloadEnabled": false,
    "RegistryUrl": "https://raw.githubusercontent.com/forgekeeper/plugin-registry/main/registry.json",
    "RegistryCacheHours": 24,
    "AutoUpdate": {
      "Enabled": false,
      "IntervalHours": 24,
      "Mode": "notify"
    }
  },
  "Security": {
    "ApiKey": null
  },
  "Serilog": {
    "MinimumLevel": {
      "Default": "Information",
      "Override": {
        "Microsoft": "Warning",
        "Microsoft.EntityFrameworkCore": "Warning"
      }
    },
    "WriteTo": [
      { "Name": "Console" }
    ]
  }
}
```

## Docker Compose Configuration

### .env File

```env
# Path to your 3D printing collection
LIBRARY_PATH=/path/to/your/3d-printing-collection

# Encryption key for stored secrets
FORGEKEEPER_ENCRYPTION_KEY=change-me-to-something-random
```

### docker-compose.yml (Environment Section)

```yaml
services:
  forgekeeper:
    environment:
      - ConnectionStrings__ForgeDb=Host=postgres;Port=5432;Database=forgekeeper;Username=forgekeeper;Password=forgekeeper
      - Storage__BasePaths__0=/library
      - FORGEKEEPER_ENCRYPTION_KEY=change-me-to-something-random
      - ASPNETCORE_ENVIRONMENT=Production
      - ASPNETCORE_URLS=http://+:5000
      - Thumbnails__Size=256
      - Search__MinTrigramSimilarity=0.3
    volumes:
      - ${LIBRARY_PATH:-./sample-library}:/library
      - ./plugins:/app/plugins
      - forgekeeper-data:/data
```

## Kubernetes Configuration

### ConfigMap

```yaml
apiVersion: v1
kind: ConfigMap
metadata:
  name: forgekeeper-config
  namespace: forgekeeper
data:
  ConnectionStrings__ForgeDb: "Host=forgekeeper-db-rw;Port=5432;Database=forgekeeper;Username=forgekeeper;Password=forgekeeper"
  Storage__BasePaths__0: "/mnt/3dprinting"
  Storage__ThumbnailDir: ".thumbnails"
  Forgekeeper__PluginsDirectory: "/app/plugins"
  Forgekeeper__SourcesDirectory: "/mnt/3dprinting/sources"
  Thumbnails__Enabled: "true"
  Thumbnails__Renderer: "stl-thumb"
  Thumbnails__Size: "256x256"
  Thumbnails__Format: "webp"
  Search__MinTrigramSimilarity: "0.3"
  ASPNETCORE_ENVIRONMENT: "Production"
  ASPNETCORE_URLS: "http://+:5000"
  Serilog__MinimumLevel__Default: "Information"
```

### Secrets

Store sensitive values in Kubernetes Secrets (or use sealed-secrets / external-secrets):

```yaml
apiVersion: v1
kind: Secret
metadata:
  name: forgekeeper-secrets
  namespace: forgekeeper
type: Opaque
stringData:
  FORGEKEEPER_ENCRYPTION_KEY: "your-generated-key-here"
  Security__ApiKey: "your-api-key-here"
```

## Security: API Key Authentication

When `Security:ApiKey` is set, all API requests (except `/health` and `/swagger`) require the key in the `X-Api-Key` header:

```bash
# With API key configured
curl -H "X-Api-Key: your-api-key" http://localhost:5000/api/v1/models

# Without API key configured — all requests are allowed
curl http://localhost:5000/api/v1/models
```

The middleware (`ApiKeyMiddleware`) checks for the `X-Api-Key` header on every request. If no API key is configured in settings, all requests pass through (backward compatibility).

### Best Practices

- Always set an API key in production
- Use `FORGEKEEPER_ENCRYPTION_KEY` to protect stored plugin credentials
- In Kubernetes, use Secrets (not ConfigMaps) for sensitive values
- Generate keys with `openssl rand -hex 32`

## Open file / folder (Windows paths)

The model page has buttons to open a file or its folder. To make the copied paths work on Windows, map the
container library root to the Windows share:

| Setting | Env var | Default | Notes |
|---|---|---|---|
| `Library:WindowsPathPrefix` | `Library__WindowsPathPrefix` | unset | e.g. `\\samba.k8s.inxaos.com\warehousepool\3d printing` (or `W:\3d printing` if mapped) |
| `Library:LinuxRoot` | `Library__LinuxRoot` | first `Storage:BasePaths` | Container path that the prefix replaces (`/library` in k8s) |
| `Library:WindowsCharMap` | `Library__WindowsCharMap` | unset | Replaces characters Windows doesn't allow in names. Must equal Samba's `catia:mappings` (below) |
| `Library:SambaShortNames` | `Library__SambaShortNames` | `false` | Uses Samba's short name for names Windows still can't open (below) |
| `Library:EnableExplorerProtocol` | `Library__EnableExplorerProtocol` | `false` | Unsupported. Shows the `forgekeeper-open://` Explorer buttons and `file://` link. Leave off. |

In the inxaos cluster, `/library` is NFS `192.168.4.10:/warehousepool/3d printing`. The `samba` deployment
(LB `192.168.2.178`, `samba.k8s.inxaos.com`) serves the same tree as share `warehousepool`, and arrakis has it mapped as `W:`.

### Names Windows can't open

Names on disk can contain characters Windows doesn't allow (`| : * ? " < > \`). Without a mapping, Samba shows those
as short codes such as `V22JNZ~M`, so a path with the real name doesn't open. Give Samba and Forgekeeper **the same value**:

```
# smb.conf, [global] (needs "catia" in vfs objects)
catia:mappings = 0x22:0xff02,0x2a:0xff0a,0x3a:0x2236,0x3c:0xff1c,0x3e:0xff1e,0x3f:0xfe56,0x5c:0xff3c,0x7c:0xa6
# Forgekeeper
Library__WindowsCharMap=0x22:0xff02,0x2a:0xff0a,0x3a:0x2236,0x3c:0xff1c,0x3e:0xff1e,0x3f:0xfe56,0x5c:0xff3c,0x7c:0xa6
Library__SambaShortNames=true
```

| On disk | `"` | `*` | `:` | `<` | `>` | `?` | `\` | `\|` |
|---|---|---|---|---|---|---|---|---|
| In Windows | ＂ | ＊ | ∶ | ＜ | ＞ | ﹖ | ＼ | ¦ |

- Nothing on disk is renamed, and `basePath`, `absolutePath`, scans and downloads keep the real names. Only the Windows paths change.
- **Pick characters that no existing name uses.** Samba turns the lookalike back into the original on every open, so a
  file that really has that character in its name stops opening over SMB.
- A bad value is ignored as a whole and logged as an error at startup; `GET /api/v1/files/path-mapping` shows it too.
- A mapping can't fix a name that ends in a space or a dot, or a reserved name such as `CON`. Samba keeps showing those as
  short codes. With `Library__SambaShortNames=true`, the copied path has the same code (`Unsupported ` becomes `UWJAGP~Y`), so
  it opens. This needs Samba's defaults, `mangling method = hash2` and `mangle prefix = 1`.
- `GET /api/v1/files/browse` also accepts a copied Windows path and turns it back into the real one.

How the buttons behave:
- **Open** (PDF and images only): `GET /api/v1/variants/{id}/download?inline=true` opens in a new tab.
- **Download**: streams the file as an attachment. In Chrome, clicking the finished download opens it in the default app (the slicer for STL).
- **Copy path** / **Copy folder** / **📋 Copy folder path**: copy the Windows path, or the container path if no prefix is set. This always works.
- To open in Explorer, copy the path and paste it into Explorer (Win+E, Ctrl+L, Ctrl+V).

The **Explorer** / **🗂️ Open in Explorer** (`forgekeeper-open://`) buttons and the **file:// link** are hidden by default.
Chrome blocks `file://` from https pages, and the Explorer handler in `docs/tools/windows-open-handler/` is unsupported.
They only appear with `Library__EnableExplorerProtocol=true`, and the API leaves `openFolderUrl`, `baseFileUrl`,
`revealUrl` and `fileUrl` null otherwise.

Downloads are restricted to paths inside the model folder and a configured library root. Anything outside returns 403.
`GET /api/v1/files/path-mapping` shows the active mapping.
