# EVA Pulse theme files (`.evatheme`) — schema 1

A theme changes the look of EVA Pulse (colours and a few bounded appearance values). It never changes behaviour,
layouts, data or network activity. Theme files are plain **UTF-8 JSON** and contain **data only**: no XAML, script,
DLL, font file, image, path, URL or resource reference is read or written.

Official examples: [`docs/themes/`](themes/) (Upper Deck, Clear Lab, Crystal Blue). They are loaded through the same
validator as any imported file.

## Structure

```json
{
  "schemaVersion": 1,
  "name": "My Theme",
  "author": "Optional",
  "colors": { "background": "#101820", "...": "#RRGGBB" },
  "appearance": { "surfaceOpacity": 1, "cornerRadius": 6 }
}
```

| Key | Type | Rule |
|---|---|---|
| `schemaVersion` | whole number | must be `1` (a newer schema is refused with a message) |
| `name` | text | required, 1–48 printable characters (made unique in My collection: "Name (2)") |
| `author` | text | optional, 1–48 printable characters |
| `colors` | object | required; known keys only (below) |
| `appearance` | object | optional; known keys only (below) |

Any other key is refused ("not supported by schema 1"): an unsupported setting is never accepted silently.

### Colours (`#RRGGBB`, opaque)

Required: `background`, `surface`, `border`, `accent`, `foreground`, `secondary`, `healthy`, `warning`.

Optional (derived from the required ones when absent): `error`, `inset` (instrument / chart background), `muted`
(stale, closed, unavailable), `hover`, `selection`, `focus`, `disabled`, `accentFill` (filled buttons and badges),
`onAccent` (text on `accentFill`), `notice`, `zone` (empty Workspace zone), `surfaceAlt` (alternating rows),
`series1`–`series4` (measurement series: gateway, Internet, DNS, upstream), `band24` (2.4 GHz badge).

Status colours (`healthy`, `warning`, `error`) grade a state; series colours identify a measurement. States are never
shown by colour alone (shapes and words too).

### Appearance

| Key | Range | Default | Effect |
|---|---|---|---|
| `surfaceOpacity` | 0.6 – 1 | 1 | panels drawn semi-transparent over the background (composited opacity; no blur) |
| `cornerRadius` | 0 – 12 | 6 | radius of inset panels and cards |
| `density` | 0.85 – 1.2 | 1 | inner spacing of Simple panels (never module minimum sizes or the saved layout) |
| `instrumentStroke` | 2 – 10 | 6 | thickness of instrument arcs |
| `glowIntensity` | 0 – 1 | 0.35 | glow of shown Dock icons |
| `motionIntensity` | 0 – 1 | 1 | decorative motion (0 = still; slower when lower). Windows' animation setting always wins |

Typography is **not** part of schema 1 (no font key is accepted; EVA Pulse uses Windows' Segoe UI / Cascadia Mono).

## Validation (before anything changes)

- File at most **16 KB**, JSON depth at most 4, no comments, no repeated keys.
- Types and ranges as above; numbers must be finite.
- **Contrast** (WCAG ratio), with the surface composited over the background:
  - foreground on background, on panels and on instruments ≥ 4.5:1
  - secondary text on panels ≥ 4.5:1
  - text on `accentFill` ≥ 4.5:1
  - accent (on panels and on the background), healthy, warning, error and muted on panels ≥ 3:1
- A refused file changes nothing: the active theme, the collections and the settings stay as they were. The Gallery
  shows the reasons.

## Where themes are kept

- The active theme id and **My collection** are saved in the settings file (`themes` section) with the settings'
  atomic save, in the existing location (`%APPDATA%\Clearcomputing\EVA Pulse`, or next to a portable copy). Each
  personal theme gets a generated id (`custom-<guid>`); the file name and the name inside the file are never used as a
  path.
- A saved personal theme that can no longer be read is kept unchanged in the settings file (and reported); it is not
  deleted.
- Old or missing settings mean **Upper Deck**. If the saved theme is missing or cannot be applied, Upper Deck is used
  and a notice says so.

## Import / export

- **Import…** (Theme Gallery): pick a `.evatheme` file; it is validated, then added to My collection under a unique
  name. It is **not** applied until you click it.
- **Export** (card button or right-click, or Space Shipyard's Export): any theme, official included, to a file you
  choose; Windows asks before overwriting. The file keeps the colours the theme **states** (the required ones and the
  optional ones it overrides); derived colours are derived again by the reader, so the theme reads back with the same
  palette and the same overrides (r5.4; r5.3 files that list every colour simply read as all overrides).

## Space Shipyard (r5.4)

The theme editor offers exactly the keys above, through the same builder and validator (`ThemeFile.Build`). A colour is
**Required**, an **Override** (an optional colour the theme states) or **Derived** (follows the required colours);
"derive again" removes an override. Nothing else (fonts, per-module settings, assets) can be set.
- **Duplicate** (right-click): a personal copy of any theme.
- **Remove** (right-click, personal themes only). Removing the active theme applies Upper Deck first.

## Transparency (r5.4.1 note)

`surfaceOpacity` lets the theme background show through panels **inside** EVA Pulse windows; it does not make windows
see-through. Real desktop transparency of detached windows is not part of schema 1; a schema-2 proposal (window and
border opacity, schema-1 files read unchanged) is described in ARCHITECTURE r5.4.1 and awaits validation.

