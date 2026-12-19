# OneNote feature parity

Status: **done** = in this MVP · **v1** / **v2** = planned phase (see `ROADMAP.md`) · **excluded** = not
planned (reason given). "Partial" notes explain what part of a feature is done and what remains.

## Pen and ink

| OneNote feature | Status | Notes |
|---|---|---|
| Pens with color and thickness | done | Up to 8 favorite pens on the toolbar, with a live preview in the pen flyout. |
| Pressure sensitivity | done | Full device range, per-pen curve (linear/soft/firm), thinnest-line ratio, pressure off switch. |
| Tilt | done | Fountain nib angle, pencil shading and highlighter shape follow tilt. Per-pen sensitivity, 0 = off. |
| Pencil | done | Pressure → opacity, tilt → wider and lighter. Exported to PDF as vector multiply ink. |
| Highlighter | done | Chisel tip, always shows behind ink, and passes over the same spot don't build up darker. |
| Custom pressure curve / calibration | done | Partial: drag the points of the curve per pen. The calibration screen comes in v1. |
| Stroke smoothing | done | One-Euro stabilizer per pen; 0 passes raw input through. |
| Stroke eraser, point eraser (sizes) | done | Stroke and pixel erasers; the pixel eraser splits strokes and keeps their dynamics. |
| Pen tail eraser, barrel button | done | Barrel button can be eraser, lasso, right-click or nothing. |
| Lasso select: move, resize, rotate | done | Also recolor, copy, cut, paste and delete. |
| Lasso → convert to text (Ink to Text) | done | Windows handwriting recognition, offline. One undo brings the ink back. |
| Ink to Shape | done | Hold at the end of a stroke: line, arrow, circle, ellipse, rectangle or triangle. |
| Ink to Math (equation + LaTeX/linear) | v1 | |
| Math assistant (solve, graph) | excluded | Excluded by the brief (math solving/graphing assistant). |
| Ruler | done | Ink snaps to its edge; turns with two fingers or the mouse wheel. |
| Protractor | excluded | Excluded by the brief. |
| Insert Space | done | Both directions: push down/right, pull up/left. |
| Undo/redo | done | 1,000 steps per page. Two-finger tap undoes, three-finger tap redoes. |
| Draw with touch toggle | done | "Draw with finger" in Settings. |
| Palm rejection | done | Touch is ignored while the pen hovers, for 450 ms after it leaves, and for palm-sized contacts. |
| Galaxy/rainbow/glitter pens | excluded | Excluded by the brief (novelty pen effects). |
| Brush/calligraphy pens | excluded | Excluded by the brief. The fountain pen covers thick/thin writing. |
| Ink replay | excluded | Excluded by the brief. |
| Scratch-out and other ink gestures | excluded | Excluded by the brief (cause accidental edits). |
| Hover cursor | done | Sized and shaped like the current nib. Shows an eraser circle when erasing. |
| Low-latency inking | done | Built to beat OneNote, but not yet measured on hardware. Use the camera procedure in `TEST-CHECKLIST.md` §2 to compare the two side by side. |

## Organization

| OneNote feature | Status | Notes |
|---|---|---|
| Notebooks, sections, section colors | done | |
| Section groups | v1 | Storage and model are done in the MVP; the sidebar UI comes in v1. |
| Pages, subpages, promote/demote | done | Moving a page carries its subpages. |
| Drag-and-drop reorder | done | Within a list. |
| Drag pages/sections between sections and notebooks | v1 | The MVP has **Move to section…** and **Move to notebook…** commands. |
| Navigation pane, collapsible | done | Can sit on either side. Overlays the page on narrow or portrait windows. |
| Page thumbnails | done | A button above the page list switches between titles and previews. |
| Recent pages | done | |
| Favorites | done | Star any page; the list is in the sidebar. |
| Tags: To Do, Important, Question, … with Ctrl+1–9 | done | Five built-in tags on Ctrl+1–5; Ctrl+6–9 are free for custom tags. |
| Custom tags | v1 | Storage is done; the editor UI comes in v1. |
| Tag summary (Find Tags) | done | Across all notebooks, grouped by tag. Tapping an item opens its page. |
| Search: typed text and titles | done | In Ctrl+K and the side menu; opens the page at the place found. |
| Search: handwriting | done | Read in the background with Windows handwriting recognition, on this PC only. Can be turned off. |
| Search: text in images/PDFs (OCR) | v1 | |
| Search scopes (page/section/notebook/all) | v1 | |
| Links to notebooks/sections/pages/paragraphs | done | Partial: links to pages and websites. Notebooks, sections, paragraphs and `[[page]]` come in v1. |
| Quick Notes (global shortcut, Unfiled section) | v1 | The Unfiled section already exists in storage. |
| Recycle bin (60 days) | done | Pages, sections and notebooks; kept 60 days by default (30, 60, 180 or forever). Undo right after deleting. |
| Page versions | v2 | |
| Password-protected sections | v2 | AES-GCM with an Argon2id key, auto-lock on idle. |
| Sync (OneDrive) | v2 | Through any sync folder, with per-object conflict handling. Left out of the December 2026 batch at Ivaylo's request. |
| Real-time co-authoring, author marks | excluded | Needs a server. Local-first is a core goal; v2 folder sync covers one person on several devices. |

## Text and page content

| OneNote feature | Status | Notes |
|---|---|---|
| Type anywhere, movable note containers | done | Tap or click anywhere with the text tool. Tapping existing text edits it. |
| Bold / italic / underline | done | Ctrl+B / I / U. |
| Font, size, color, highlight, strikethrough | done | Format bar over the text being edited. |
| Heading styles | done | Heading 1–3 in the overflow menu. |
| Bullets and numbering | done | |
| Indent, clear formatting | done | In the format bar. |
| Format painter | excluded | Excluded by the brief. |
| Tables (insert, resize, rows/columns) | v1 | |
| Table sorting/shading | excluded | Excluded by the brief. |
| Spell check | done | Windows spell checker in the text editor. |
| Find and replace on page | v1 | |
| Date/time stamp | excluded | Excluded by the brief. |
| Images and pasted screenshots | done | Insert, paste or drop; move, resize, turn, crop, write on top. |
| File attachments (icons) | v1 | |
| File printouts (PDF/Office pages as backgrounds) | done | Partial: PDF pages to write on. Office files print to PDF first. |
| Audio recording synced with notes | excluded | Skipped at Ivaylo's request (December 2026). |
| Video recording | excluded | Excluded by the brief. |
| Screen clipping | excluded | Excluded by the brief: pasting from Snipping Tool is enough (paste in v1). |
| Dictate | excluded | Excluded by the brief: Windows Win+H already works in text containers. |
| Read Aloud / Immersive Reader | excluded | Excluded by the brief. |
| Embedded Excel/Visio/Loop components | excluded | Needs the Office runtime inside the page, which costs responsiveness. Attach the file instead (v1). |
| Page templates (save page as template) | done | Eleven built in, plus your own. |
| OneNote template packs | excluded | Excluded by the brief. |
| Stickers | excluded | Clutter; the same kind of feature as the brief's novelty exclusions. |

## Backgrounds and view

| OneNote feature | Status | Notes |
|---|---|---|
| Page color | done | Plus a separate line color. |
| Rule lines: narrow/college/wide | done | |
| Grid / squares | done | Any size in mm. |
| Dot grid, graph paper (major/minor), Cornell | done | |
| Margin line on/off | done | |
| Custom image or PDF page as background | done | PDF pages come in as pages to write on. |
| Music staff, calligraphy backgrounds | excluded | Excluded by the brief. |
| Paper size A4/A5/Letter, portrait/landscape | done | Fixed pages add sheets as you write. |
| Custom paper size | v1 | Supported by the model; the setup UI comes in v1. |
| Infinite canvas | done | |
| Defaults per notebook/section/page | done | Page setup applies to the page, section or notebook. |
| Zoom: page width, 100%, fit page | done | Pinch zoom with inertia, settling to crisp tile levels. |
| Full page / focus mode | done | F11. |
| Dark mode with inverted page | done | Display only; exports keep the real colors. |
| Rotate view | excluded | Excluded by the brief. |
| Docked window / side note | excluded | Excluded by the brief. Two pages can be open side by side inside Nib. |
| Toolbar position, left-handed mode | done | Toolbar docks top, bottom, left or right; the sidebar goes left or right. |

## Export, import, print

| OneNote feature | Status | Notes |
|---|---|---|
| Export PDF | done | Vector ink with pressure and tilt variation, background optional, page/section/notebook, white-space page breaks for infinite pages. Text is exported as outlines (not selectable) until v1. |
| Export native backup format (.onepkg) | done | `.nibpkg`: all notebooks in one file, plus an automatic backup once a day. |
| Export PNG, SVG | done | PNG from 96 to 600 dpi. |
| Export Markdown (handwriting → text) | v1 | |
| Export JPG, DOCX | excluded | Excluded by the brief. PNG and PDF cover these uses. |
| Print | v1 | Windows print dialog, rendered from the vector pipeline. |
| Import PDF / images | done |  |
| Import OneNote (.one/.onepkg, PDF/DOCX export) | v1 | |

## App and workflow

| OneNote feature | Status | Notes |
|---|---|---|
| Autosave | done | Every change, 300 ms debounce, per-stroke rows, WAL journal. |
| Crash recovery | done | A crash loses at most the debounce window. Unhandled exceptions go to `crash.log`. |
| OneNote keyboard shortcuts | done | Ctrl+N, Ctrl+Alt+N, Ctrl+T, Ctrl+1–9, Ctrl+Alt+[ ], Ctrl+PgUp/PgDn and more. Ctrl+K comes with links in v1. |
| Remappable shortcuts | done | Partial: remaps are read from `settings.json` today; the settings UI comes in v1. |
| Snap layouts, split screen | done | Standard window; layout reflows within one frame. |
| Remember window per monitor | done | Placement is stored relative to each monitor's work area. |
| Taskbar/keyboard-safe layout | done | Every taskbar edge, auto-hide, touch keyboard and handwriting panel. |
| Screen reader labels, keyboard navigation | done | Partial: toolbar, sidebar and dialogs are labeled and keyboard-navigable. Page content for Narrator comes in v1. |
| High contrast | v1 | The XAML shell follows high contrast already; page rendering follows in v1. |
| Copilot / AI features | excluded | Not requested, and would need a cloud service in a local-first app. |
| Email page / Send to OneNote | excluded | Export to PDF and attach the file. The Windows share sheet is enough. |

## Not in OneNote

| Feature | Notes |
|---|---|
| Sticky notes | Like in Whiteboard: tap for a note, nine colors, type or write on it. |
| Tape | Hides an answer until you tap it. |
| Layers | Hide, lock, rename and reorder. Templates keep their form on a locked layer. |
| Saved elements | Keep a drawing and put it on any page. |
| Two pages side by side | Both can be written on; each keeps its own undo. |
