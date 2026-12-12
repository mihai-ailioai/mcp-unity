## MCP Unity — AI Agent Guide (MCP Package)

### Purpose (what this repo is)
**MCP Unity** exposes Unity Editor capabilities to MCP-enabled clients by running:
- **Unity-side “client” (C# Editor scripts)**: a WebSocket server inside the Unity Editor that executes tools/resources.
- **Node-side “server” (TypeScript)**: an MCP stdio server that registers MCP tools/resources and forwards requests to Unity over WebSocket.

### How it works (high-level data flow)
- **MCP client** ⇄ (stdio / MCP SDK) ⇄ **Node server** (`Server~/src/index.ts`)
- **Node server** ⇄ (WebSocket JSON-RPC-ish) ⇄ **Unity Editor** (`Editor/UnityBridge/McpUnityServer.cs` + `McpUnitySocketHandler.cs`)
- **Tool/Resource names must match exactly** across Node and Unity (typically `lower_snake_case`).

### Key defaults & invariants
- **Unity WebSocket endpoint**: `ws://localhost:8090/McpUnity` by default.
- **Config file**: `ProjectSettings/McpUnitySettings.json` (written/read by Unity; read opportunistically by Node).
- **Execution thread**: WebSocket callbacks queue work for `EditorApplication.update` on the **Unity main thread**. Keep Unity API access on that thread and keep synchronous work short.

### Repo layout (where to change what)
```
/
├── Editor/                       # Unity Editor package code (C#)
│   ├── Tools/                    # Tools (inherit McpToolBase)
│   ├── Resources/                # Resources (inherit McpResourceBase)
│   ├── UnityBridge/              # WebSocket server + message routing
│   ├── Services/                 # Test/log services used by tools/resources
│   └── Utils/                    # Shared helpers (config, logging, workspace integration)
├── Server~/                      # Node MCP server (TypeScript, ESM)
│   ├── src/index.ts              # Registers tools/resources/prompts with MCP SDK
│   ├── src/tools/                # MCP tool definitions (zod schema + handler)
│   ├── src/resources/            # MCP resource definitions
│   └── src/unity/mcpUnity.ts      # WebSocket client that talks to Unity
└── server.json                   # MCP registry metadata (name/version/package)
```

### Quickstart (local dev)
- **Unity side**
  - Open the Unity project that has this package installed.
  - Ensure the server is running (auto-start is controlled by `McpUnitySettings.AutoStartServer`).
  - Settings persist in `ProjectSettings/McpUnitySettings.json`.
  - Unity startup does **not** block on `npm install` / `npm run build`; if `Server~/node_modules` or `Server~/build/index.js` is missing and Node.js is available, Unity starts a background install/build and continues opening. If Node.js is unavailable or background install fails, the Server window shows a warning and `Force Install Server` remains available.

- **Node side (build)**
  - `cd Server~ && npm run build`
  - The MCP entrypoint is `Server~/build/index.js` (published as an MCP stdio server).

- **Node side (debug/inspect)**
  - `cd Server~ && npm run inspector` to use the MCP Inspector.

### Configuration (Unity ↔ Node bridge)
The Unity settings file is the shared contract:
- **Path**: `ProjectSettings/McpUnitySettings.json`
- **Fields**
  - **Port** (default **8090**): Unity WebSocket server port.
  - **RequestTimeoutSeconds** (default **10**): Node request timeout (Node reads this if the settings file is discoverable).
  - **AllowRemoteConnections** (default **false**): Unity binds to `0.0.0.0` when enabled; otherwise `localhost`.
  - **EnableInfoLogs**: Unity console logging verbosity.
  - **NpmExecutablePath**: optional npm path for Unity-driven install/build.

The generated `mcp-unity-server.mjs` sets the working directory to the Unity project root and prefers the package selected in `Library/PackageManager/projectResolution.json`. Node reads `ProjectSettings/McpUnitySettings.json` from that root. When launching Node directly, use the Unity project root as the working directory. If no settings are found, Node falls back to:
- **host**: `localhost`
- **port**: `8090`
- **timeout**: `10s`

**Bridge authentication (2.1.0+)**:
- Require authentication even on loopback. The editor creates `Library/McpUnity/bridge-token`; the matching Node client reads it from the project root. Keep secrets and raw request/response payloads out of bridge diagnostics.
- Remote use additionally requires `AllowRemoteConnections=true`, `UNITY_HOST` and an explicit credential (`MCP_UNITY_AUTH_TOKEN` or `MCP_UNITY_AUTH_TOKEN_PATH`). Use a protected network or tunnel; the WebSocket itself is not encrypted.

### Adding a new capability

### Add a tool
1. **Unity (C#)**
   - Add `Editor/Tools/<YourTool>Tool.cs` inheriting `McpToolBase`.
   - Set `Name` to the MCP tool name (recommended: `lower_snake_case`).
   - Implement:
     - `Execute(JObject parameters)` for synchronous work, or
     - set `IsAsync = true` and implement `ExecuteAsync(JObject parameters, TaskCompletionSource<JObject> tcs)` for long-running operations.
   - Register it in `Editor/UnityBridge/McpUnityServer.cs` (`RegisterTools()`).

2. **Node (TypeScript)**
   - Add `Server~/src/tools/<yourTool>Tool.ts`.
   - Register the tool in `Server~/src/index.ts`.
   - Use a zod schema for params; forward to Unity using the same `method` string:
     - `mcpUnity.sendRequest({ method: toolName, params: {...} })`

3. **Build**
   - `cd Server~ && npm run build`

### Add a resource
1. **Unity (C#)**
   - Add `Editor/Resources/<YourResource>Resource.cs` inheriting `McpResourceBase`.
   - Set `Name` (method string) and `Uri` (e.g. `unity://...`).
   - Implement `Fetch(...)` or `FetchAsync(...)`.
   - Register in `Editor/UnityBridge/McpUnityServer.cs` (`RegisterResources()`).

2. **Node (TypeScript)**
   - Add `Server~/src/resources/<yourResource>.ts`, register in `Server~/src/index.ts`.
   - Forward to Unity via `mcpUnity.sendRequest({ method: resourceName, params: {} })`.

### Logging & debugging
- **Unity**
  - Uses `McpUnity.Utils.McpLogger` (info logs gated by `EnableInfoLogs`).
  - Connection lifecycle is managed in `Editor/UnityBridge/McpUnityServer.cs` (domain reload & playmode transitions stop/restart the server).

- **Node**
  - Logging is controlled by env vars:
    - `LOGGING=true` enables console logging.
    - `LOGGING_FILE=true` writes `log.txt` in the Node process working directory.

### Common pitfalls
- **Port mismatch**: Unity default is **8090**; update docs/config if you change it.
- **Name mismatch**: Node `toolName`/`resourceName` must equal Unity `Name` exactly, or Unity responds `unknown_method`.
- **Long main-thread work**: synchronous `Execute()` blocks the Unity editor; use async patterns for heavy operations.
- **Missing Node.js / dependencies**: Unity now opens without blocking. On machines with Node.js, missing `Server~/node_modules` or `Server~/build/index.js` is repaired in the background; otherwise MCP stays unavailable until Node.js is installed and `Force Install Server` is run.
- **Remote connections**: Unity must bind `0.0.0.0` (`AllowRemoteConnections=true`) and Node must target the correct host (`UNITY_HOST`).
- **Unity domain reload**: the server stops during script reloads and may restart; avoid relying on persistent in-memory state across reloads.
- **Multiplayer Play Mode**: Clone instances automatically skip server startup; only the main editor hosts the MCP server.
- **`Server~` directory ignored by git**: The `Server~` directory name ends with `~`, which is matched by common global gitignore rules (e.g. `*~` in `~/.gitignore_global`). When adding new or modified files under `Server~/`, you **must** use `git add -f "Server~/path/to/file"` to force-add them. Existing tracked files are unaffected; this only matters for **new** files.
- **Missing `.meta` files for C# scripts**: Every `.cs` file under `Editor/` **must** have a corresponding `.cs.meta` file committed to git. Unity packages are immutable folders — Unity cannot auto-generate meta files for them. Without a meta file, the script is silently ignored. Format: `fileFormatVersion: 2\nguid: <32-char-hex>`. Generate a unique GUID (e.g. `python3 -c "import uuid; print(uuid.uuid4().hex[:32])"`) for each new file.
- **Schema compatibility across clients**: avoid reusing the same nested Zod object instance for multiple sibling fields (for example `position`, `rotation`, `scale`). Some MCP clients fail on local refs like `#/properties/position`; prefer creating a fresh nested schema per field.

### Context Engine integration (semantic search)
- **What it does**: Indexes project scripts, prefabs, and optionally scenes using the [Augment Context Engine SDK](https://docs.augmentcode.com/context-services/sdk/overview) for semantic search by AI agents.
- **Architecture**: Unity collects asset documents via `collect_project_assets` and sends them to the Node MCP server, which indexes them via `DirectContext` from `@augmentcode/auggie-sdk`. Search is handled by the `search_project` MCP tool.
- **Authentication**: Requires `auggie login` (stores session at `~/.augment/session.json`). Auto-detected by the SDK.
- **Incremental indexing**: The SDK automatically skips unchanged files. State is persisted to `Library/.augment-context-state.json`. Call `index_project` with a `paths` array to update only specific files after editing (no full re-index needed).
- **Trigger**: Manual — AI agent calls the `index_project` MCP tool, or from the Context Engine tab in the MCP Unity editor window.
- **Editor window**: The `Context Engine` tab shows auth status from `~/.augment/session.json`, folder/scope settings, and a dry-run preview button that tells users to run `index_project` from their AI agent.
- **Document shape**: Unity returns `{ path, contents }` documents where `path` is the Unity asset path and `contents` is full file text or compact JSON summaries.
- **Content**: Full `.cs` source for scripts, summary JSON (via `GameObjectToSummaryJObject`) for prefabs/scenes.
- **Settings** (in `McpUnitySettings`): `ContextEngineIndexFolders`, `ContextEngineIndexScenes`, `ContextEngineLastIndexedTimestamp`.
- **Implementation**: `Editor/Tools/CollectProjectAssetsTool.cs` handles folder resolution and asset collection; `Server~/src/services/contextEngine.ts` wraps the SDK; `Server~/src/tools/indexProjectTool.ts` orchestrates collection + indexing; `Server~/src/tools/searchProjectTool.ts` handles search queries.

### Release/version bump checklist
- Update versions consistently:
  - Unity package `package.json` (`version`)
  - Node server `Server~/package.json`, `Server~/package-lock.json` (root versions), and `Server~/src/index.ts` (MCP server version)
  - MCP registry `server.json` (`version` + npm identifier/version)
- Rebuild Node output: `cd Server~ && npm run build`

### Available tools (current)
- `execute_menu_item` — Execute Unity menu items
- `select_gameobject` — Select GameObjects in hierarchy
- `update_gameobject` — Update or create GameObject properties. When creating under a UI parent (with RectTransform), automatically adds RectTransform to the new child
- `update_component` — Update or add components on GameObjects
- `add_package` — Install packages via Package Manager
- `run_tests` — Run Unity Test Runner tests
- `send_console_log` — Send logs to Unity console
- `add_asset_to_scene` — Add assets to scene
- `create_prefab` — Create prefabs with optional scripts
- `create_scene` — Create and save new scenes
- `load_scene` — Load scenes (single or additive)
- `delete_scene` — Delete scenes and remove from Build Settings
- `save_scene` — Save current scene (with optional Save As)
- `get_scene_info` — Get active scene info and loaded scenes list
- `unload_scene` — Unload scene from hierarchy
- `get_gameobject` — Get detailed GameObject info
- `get_console_logs` — Retrieve Unity console logs
- `recompile_scripts` — Recompile all project scripts
- `duplicate_gameobject` — Duplicate GameObjects with optional rename/reparent
- `delete_gameobject` — Delete GameObjects from scene
- `reparent_gameobject` — Change GameObject parent in hierarchy
- `create_material` — Create materials with specified shader
- `assign_material` — Assign materials to Renderer components
- `modify_material` — Modify material properties (colors, floats, textures)
- `get_material_info` — Get material details including all properties
- `create_primitive` — Create primitive GameObjects (Cube, Sphere, Capsule, Cylinder, Plane, Quad)
- `create_tag` — Create new tags in the Unity Tag Manager
- `remove_component` — Remove components from GameObjects
- `set_rect_transform` — Set RectTransform layout with presets (stretch, center, top-left, etc.) and raw property overrides
- `save_as_prefab` — Save existing scene GameObjects as prefab assets with variant support
- `create_scriptable_object` — Create ScriptableObject assets with optional initial field values
- `get_scriptable_object` — Read all user-defined field values from a ScriptableObject asset by path or GUID
- `update_scriptable_object` — Update fields on existing ScriptableObject assets by path or GUID
- `move_asset` — Move/relocate assets to a new path in the AssetDatabase (auto-creates destination folders)
- `rename_asset` — Rename assets in-place via AssetDatabase
- `copy_asset` — Copy assets to a new path (optional auto-generated unique path)
- `delete_asset` — Delete assets via AssetDatabase (trash by default, optional permanent delete)
- `get_import_settings` — Read import settings from any asset's AssetImporter (includes platform overrides for texture/audio)
- `update_import_settings` — Update import settings on any AssetImporter via reflection, with platform override support for TextureImporter and AudioImporter
- `get_prefab_info` — Get detailed information about a prefab asset by path without entering Prefab Mode (hierarchy, components, variant metadata). `summary: true` returns a lightweight listing with name, instanceId, and component type names per child (no deduplication, no property details). Supports `rootPath` to inspect a subtree, `namePattern`/`componentType` filters to search for matching GameObjects (returns flat list instead of full hierarchy). **Note:** instanceIds from this tool are NOT valid inside `modify_prefab` (different object graph); use `objectPath` instead
- `modify_prefab` — Modify a prefab asset headlessly via batched operations (same format as batch_execute) using LoadPrefabContents isolated editing context. Supports `find_gameobjects` and `add_asset_to_scene` as sub-operations for searching within and nesting prefabs. **Important:** `instanceId`/`newParentId` params are rejected in sub-operations — always use `objectPath`/`newParent` path strings. **Same-name siblings:** use bracket-index syntax in objectPath to disambiguate, e.g. `Parent/Child[0]`, `Parent/Child[2]` (zero-based). Without an index, the first match is returned. This syntax works in all tools that accept objectPath, both in scenes and prefabs
- `setup_animation_clip` — Create or update AnimationClip assets with curves, keyframes, tangents, events, and loop settings (upsert by propertyPath+type+relativePath match, removals via removeCurves/removeEvents)
- `setup_animator_controller` — Create or update AnimatorController assets with parameters, layers, states, transitions, and conditions (upsert states by name+layerIndex, parameters by name, transitions additive, removals via removeStates/removeTransitions/removeParameters/removeLayers)
- `get_animator_info` — Inspect Animator component on a GameObject: controller path, parameters, layers with states and transitions, optional clip details (curve bindings, events)
- `find_gameobjects` — Search scene hierarchy by component type, name pattern, tag, layer, and optional root scope
- `control_editor` — Control Unity play mode state (play, pause, unpause, stop, step) with automatic domain reload handling
- `get_editor_state` — Get editor state snapshot (play mode, compilation status, active scene, build platform, Unity version)
- `collect_project_assets` — Collect project scripts, prefabs, and optional scenes as `{ path, contents }` documents for Context Engine indexing
- `index_project` — Index Unity project assets for semantic search via Augment Context Engine. Full re-index when called with no args; incremental update when called with `paths` array (e.g. after editing files)
- `search_project` — Semantic search over indexed Unity project assets (scripts, prefabs, scenes)

### Available resources (current)
- `unity://menu-items` — List of available menu items
- `unity://scenes-hierarchy` — Current scene hierarchy
- `unity://gameobject/{id}` — GameObject details by ID or path
- `unity://logs` — Unity console logs
- `unity://packages` — Installed and available packages
- `unity://assets` — Asset database information
- `unity://tests/{testMode}` — Test Runner test information

### Update policy (for agents)
- Update this file when:
  - tools/resources/prompts are added/removed/renamed,
  - config shape or default ports/paths change,
  - the bridge protocol changes (request/response contract).
- Keep it **high-signal**: where to edit code, how to run/build/debug, and the invariants that prevent subtle breakage.
