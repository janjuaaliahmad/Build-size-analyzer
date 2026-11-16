# Build Size Analyzer

Editor tool that answers **why the player is so large** without reading Unity’s build report by hand.

A scan walks what a player would actually pull in (scenes, `Resources`, `StreamingAssets`, and Addressables when that package is installed), then lists those assets by disk size and estimated texture/audio memory. Click a row and Unity highlights that file in the Project window.

Open it from **Tools → Build Size Analyzer**.

The scan **only reads** the project. It does not change import settings, move files, or delete anything.

---

## Why it helps

Build size usually jumps because of a few heavy assets, not because of code. Finding them in a 500 MB report is slow. This window is for the hour before a milestone when someone asks “what grew?”

It is useful when you need to:

- See which **folders and files** account for most of the included size
- Catch **the same texture saved twice** under different names
- Find **uncompressed textures and audio** that inflate disk or runtime memory
- Flag files that sit in a **`Resources` folder and still ship** even if nothing in the build references them
- Hand **CI a JSON/CSV snapshot** so size can be compared between builds

Disk numbers are **source file size**, not the compressed size inside the final player. Memory numbers are **estimates for textures and audio on the active build target**. Other types show `—` for memory.

---

## How to run a scan

1. Set the **active build target** you care about (Android, iOS, Standalone, and so on). Texture and audio estimates follow that target.
2. Open **Tools → Build Size Analyzer**.
3. Leave **Include scenes that are not in the build** off unless you want every scene under `Assets` treated as a root. Off is closer to a real player: only scenes enabled in **File → Build Settings**.
4. Click **Scan Project**. The first pass walks project references and can take a minute. You can cancel from the progress bar.
5. Click a file to ping it in the Project window. **Ping**, **Reveal**, and **Copy Path** are on the selection bar at the bottom. Double-click opens the asset.

**Export Report** writes three files next to each other (pick a folder **outside** `Assets` so Unity does not import them):

- `build-size-<timestamp>.json` — full snapshot (summary, assets, duplicates, issues)
- `build-size-assets-<timestamp>.csv` — one row per included asset
- `build-size-issues-<timestamp>.csv` — warnings and info (duplicates, uncompressed, unused Resources)

### CI / batchmode

```bash
Unity -batchmode -quit -projectPath <project> -executeMethod BuildSizeAnalyzer.BuildSizeAnalyzerCli.Export -buildSizeOutput BuildReports
```

- `-buildSizeOutput` is a folder. Relative paths are from the project root. Default is `BuildReports`.
- `-buildSizeAllScenes` treats every scene under `Assets` as a build root (same as the window checkbox).

---

## What a scan includes

| Root | What gets counted |
|---|---|
| Build scenes | Enabled scenes in Build Settings, plus everything they reference |
| `Resources` | Every file under a `Resources` folder (Unity ships the whole folder) |
| `StreamingAssets` | Copied into the player as-is |
| Addressables | Group entries and their dependencies, if the package is installed |

Skipped: `Editor` folders, `Editor Default Resources`, gizmos that are not under `Resources`, and script/asmdef files.

This project currently has **no Addressables package**. The report says groups were not scanned.

---

## Tabs

| Tab | What you are looking at |
|---|---|
| **Size** | Folder tree of included assets, largest folders first. Filter by search and “Over 1 MB / 10 MB”. |
| **Largest** | Top individual files by disk size. |
| **Duplicates** | Exact byte-for-byte copies of image files, including different filenames. **Waste** is extra copies that are actually included. Toggle **Only extra copies that ship** to hide copies that never make it into the player. |
| **Uncompressed** | Textures with compression off, audio stored as PCM or loaded with Decompress On Load, and textures with **Read/Write** enabled (CPU + GPU copy). Warnings start at 256 KB estimated memory (or disk if memory is unknown). |
| **Unused Resources** | Files under `Resources` that no included scene/Addressable references. They still ship because of the folder. Search scripts for `Resources.Load("…")` before deleting — string loads are invisible to this scan. |

The summary strip at the top is a one-line budget: included asset count, total disk, texture/audio memory, Resources size, duplicate waste, uncompressed counts, and unused Resources size.

---

## How to use the numbers

1. Start on **Size**. Expand the biggest folders. That is usually art, plugins, or a `Resources` dump.
2. Open **Largest** and ping the top files. Ask whether they need that resolution, format, or presence in the player.
3. Open **Duplicates**. Two copies of the same PNG under different names is wasted download size.
4. Open **Uncompressed**. Turning on texture compression or changing audio load type often cuts more size than deleting small prefabs.
5. Open **Unused Resources**. Move or delete files that are not loaded by code. Anything still needed should live next to the scene/prefab that uses it, not in `Resources`.

**Why** on the selection bar tells you *how* the file got in (build scene, Resources, StreamingAssets, Addressable). **Included by** lists a sample of the roots that pulled it.

---

## What this tool does not do

- It does not replace a player build or Unity’s official Build Report. Final APK/IPA size still depends on compression, stripping, and platform packing.
- It does not see `Resources.Load(string)` from code. Unused Resources can still be loaded at runtime by name.
- Plugins that Unity copies because of folder naming are counted only if a scan root references them.
- Estimated memory is textures and audio only, for the active build target at scan time. If you switch targets, scan again.

Fold out **About this report** in the window for the same caveats after a scan.

---

## Files

All editor-only. Nothing here is included in a player.

| File | Role |
|---|---|
| `Editor/BuildSizeAnalyzerWindow.cs` | Window, menu item, export UI |
| `Editor/BuildSizeScanner.cs` | Dependency walk, size/memory estimates, issues |
| `Editor/BuildSizeTree.cs` | Folder tree and tab lists |
| `Editor/BuildSizeReport.cs` | JSON/CSV data shapes |
| `Editor/BuildSizeExporter.cs` | File export + batchmode entry `BuildSizeAnalyzerCli.Export` |
