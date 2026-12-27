# Nib

A pen-first note-taking app for Windows 11. Nib is built around two promises: **ink that keeps up with the pen**,
and **a calm, native-feeling interface that stays out of the way**.

C# 14 · WinUI 3 (Windows App SDK 2.6.5) · .NET 10 · Win2D · SQLite · Rust (`nib_native.dll`) · Native AOT

## Contents

- [Highlights](#highlights)
- [Install](#install)
- [Build from source](#build-from-source)
- [Using Nib](#using-nib)
- [Appearance](#appearance)
- [Performance](#performance)
- [Settings](#settings)
- [Keyboard shortcuts](#keyboard-shortcuts)
- [Command-line options](#command-line-options)
- [Where your data lives](#where-your-data-lives)
- [Repository layout](#repository-layout)
- [How it works](#how-it-works)
- [Testing](#testing)
- [Known limitations](#known-limitations)
- [Acknowledgments](#acknowledgments)
- [Further documents](#further-documents)

## Highlights

- **Low-latency ink & Rust acceleration.** Nib has its own ink engine. The pen is read on a dedicated input thread and drawn straight
  into a Win2D swap chain with pointer prediction and phase-centered `Present(0)` pacing, so the UI thread never sits between the pen
  and the pixels. Heavy inner loops (stroke outlines, outline merging, fills, erasing, codec, shape matching, PDF/SVG export and
  handwriting inference) run in a bundled Rust library (`nib_native.dll`) with full C# fallbacks.
- **Selectable frame-rate & power modes.** Choose Battery saver (75%), Standard (100%), Low latency (150%) or Ultra-low latency (200%)
  relative to your display refresh rate — all keeping 0% CPU usage when idle.
- **Seven nibs and a highlighter, with real pen physics.** Ballpoint, fountain, pencil, brush, calligraphy, marker
  and watercolor, reacting to pressure, tilt and (for calligraphy) barrel twist.
- **Everything you need on one floating toolbar.** Pen, highlighter, eraser, lasso, text, sticky notes, shapes (40 snap shapes and arrows),
  fill bucket, undo and redo. Drag or throw it to any edge of the page, for either hand.
- **More than ink on a page.** Pictures, PDF pages to write on, sticky notes, tape that hides answers, links, layers,
  46 built-in templates and a template designer, and reusable elements.
- **On-device handwriting search & learning.** Windows handwriting recognition is paired with Nib's own English letter model
  that learns from your corrections — everything stays local on your PC.
- **Two pages side by side.** Read one page while you write on the other.
- **A two-column side menu.** A rail with your notebooks, Recent, Starred, Tags and sections, next to the page
  list of the section you're browsing. Pin it beside the page or let it float over the page.
- **Search everything with Ctrl+K.** Typed text, handwriting and page titles across all notebooks, recent pages, starred pages, tags and commands.
- **Two visual styles.** Fluent, the Windows 11 look with Mica, and Aurora, floating glass with depth and a
  pointer-tracked light. Both follow your accent color, your wallpaper or a color you pick.
- **Tuned to the hardware.** Performance profiles adjust worker threads, the tile cache and visual effects to
  the CPU and GPU, from a 15 W Kaby Lake laptop to a Lunar Lake 2-in-1.
- **Native AOT, per-user install.** A self-contained build that starts fast and installs without admin rights.

## Install

**Build, install and launch in one step:** close Nib, then run

```powershell
installer\build-and-install.cmd
```

It builds the MSI, closes Nib gracefully so it autosaves, installs the new build over the old one and relaunches
it. The result is written to `artifacts\build-status.txt` (`OK …`, `BUILD_FAILED` or `INSTALL_FAILED`). The full
logs are in `artifacts\build-log.txt` and `artifacts\install-log.txt`.

**Just the installer:**

```powershell
.\installer\build-installer.ps1                  # artifacts\Nib-<version>-x64.msi, runs on any x64 PC
.\installer\build-installer.ps1 -Cpu lunarlake   # tuned for Core Ultra 200V only (AVX2/BMI2/FMA)
.\installer\build-installer.ps1 -Platform ARM64
```

The MSI installs per user to `%LOCALAPPDATA%\Programs\Nib` (no admin rights needed) and adds a Start menu
shortcut. It upgrades in place when the version in `Directory.Build.props` goes up, and it never touches your
notebooks in `%LOCALAPPDATA%\Nib`. It's built with WiX 6, a repo-local tool pinned to 6.0.2 in
`dotnet-tools.json`, because WiX 7 asks for an OSMF EULA acceptance. The installer isn't signed, so SmartScreen
may warn.

## Build from source

You need Windows 10 2004 (19041) or later (Windows 11 recommended), the .NET 10 SDK or later, and Visual Studio 2026 with
the *WinUI application development* workload. The command line alone also works.

```powershell
# Debug build and run (x64; use -p:Platform=ARM64 on ARM devices)
dotnet build src\Nib.App -c Debug -p:Platform=x64
.\src\Nib.App\bin\x64\Debug\net10.0-windows10.0.22621.0\win-x64\Nib.exe

# Release build (what the checks below use)
dotnet build src\Nib.App -c Release -p:Platform=x64 -r win-x64

# Native AOT, self-contained, xcopy-deployable folder
dotnet publish src\Nib.App -c Release -r win-x64 -p:Platform=x64 -o artifacts\app-win-x64

# Native AOT tuned for a Core Ultra 200V (Lunar Lake), such as the Yoga 7 2-in-1's 256V
dotnet publish src\Nib.App -c Release -r win-x64 -p:Platform=x64 -p:NibCpu=lunarlake -o artifacts\app-yoga7
```

The AOT link step needs `vswhere` on PATH: add `C:\Program Files (x86)\Microsoft Visual Studio\Installer`.

**Optional — rebuild the Rust native library (`src\Nib.Native`):** a prebuilt `nib_native.dll` is bundled by `Nib.Core.csproj` (with automatic C# fallbacks if absent). To rebuild it yourself with Rust installed:

```powershell
$env:RUSTFLAGS = "-C target-cpu=x86-64-v3"
cargo build --release --manifest-path src\Nib.Native\Cargo.toml
```

The outline joining exists twice: change `src\Nib.Native\src\outline.rs` and `src\Nib.Core\Ink\OutlineMerger.cs` together. The
parity tests compare them.

In Visual Studio, open `Nib.sln`, choose **x64** or **ARM64**, set **Nib.App** as the startup project and press F5.

## Using Nib

### The window

| Area | What it does |
|---|---|
| **Top bar** | ☰ shows or hides the side menu. Next to it are the notebook › section breadcrumb and the page title (click to rename). The search pill in the middle opens Ctrl+K search. On the right are zoom (shown while zoomed), the page and view menu, and Settings. |
| **Side menu** | Left column: the notebook switcher (with a menu to create, rename, recolor, move, export or delete notebooks), Recent, Starred, Tags, and the sections of the current notebook with their color dots. Right column: the pages of the section you're browsing, with title and last-edited time; subpages are indented. Clicking a section browses it without leaving your page, and clicking a page opens it. Drag pages to reorder them, or drop them on a section to move them; sections reorder the same way. The search box at the top searches every notebook. **Pin** it beside the page (wide windows), or let it **float** over the page with a soft edge shadow. It can sit on the left or the right. |
| **Toolbar** | A floating dock over the page. Drag its handle to the top, bottom, left or right edge. Choose its buttons and their order in Settings › Look & layout. |
| **Minimap** | A small overview in the corner when the page is zoomed in or larger than the window. Drag the frame to move around the page. |
| **Section tabs** | An optional strip of section tabs above the page (View menu or Settings › Look & layout). |
| **Focus mode (F11)** | Hides the top bar and side menu. The toolbar becomes a dock that also carries navigation, zoom, the side menu and an exit button. |

### Tools

| Key | Tool | Notes |
|---|---|---|
| 1 | **Pen** | One slot with presets. Tap the active pen to choose the nib, color, width, pressure curve, tilt and stabilizer, with a live preview stroke. |
| 2 | **Highlighter** | Sits behind the ink. |
| 3 | **Eraser** | Stroke or pixel erasing, with an adjustable size. The pen's tail eraser always works. |
| 4 | **Lasso** | Select ink and text, then move, resize, rotate, recolor, cut, copy, paste or delete. A selection bar floats next to the selection. |
| 5 | **Text** | Text boxes with headings, bullets, numbering and spell check. A format bar has font, size, color, highlight, strikethrough, indent, links and clear formatting. |
| 6 | **Shapes** | Draw any of 40 shapes (lines, arrows, polygons, ellipses, stars, brackets and more) and hold the pen still for a moment to snap it clean. Lines and boxes lock to horizontal, vertical and 45° when close. Optionally fills closed shapes. |
| 7 | **Fill bucket** | Fills an enclosed area under the ink. Small gaps still count as closed. |
| | **Sticky note** | Tap the page for a note and type or write on it. Notes have their own colors. |
| | **Tape** | Cover an answer with a strip of tape; tap it to peek. |
| | **Ruler** | Ink snaps to its edge. Turn it with two fingers or the mouse wheel. |
| | **Insert space** | Drag down or right to push content away, up or left to pull it back (add it to the toolbar). |

**Nibs:** Ballpoint (even line, ignores tilt), Fountain (flat nib), Pencil (lean it to shade), Brush (press to
spread the bristles, lean to lay them flat), Calligraphy (a crisp chisel that turns with tilt and barrel twist),
Marker (a translucent felt tip that broadens when leaned), Watercolor (a pale wash under your ink: press for
pigment, lean to spread it). The highlighter has its own tool.

**Lasso extras:** turn handwriting into text (with Windows handwriting recognition, on this PC), or save the selection
as an element and put it on any page from the Insert menu.

**Pressure:** each pen has a pressure curve you can drag into shape.

**Colors:** every color popover (pen, highlighter, fill, selection) has the palette, up to six recent colors
shared by all tools, an eyedropper that picks a color from the page, and "More colors" for a full picker with
hex and RGB/HSV entry.

**Tags:** To Do (checkbox), Important, Question, Remember for later and Definition, on Ctrl+1 to Ctrl+5. The
Tags view in the side menu lists tagged items across notebooks.

### Pages

- Fixed pages (A4, A5 or Letter, portrait or landscape) that add sheets as you write, or an infinite
  canvas.
- Backgrounds: blank, lined, squares, dot grid, graph paper and Cornell notes, with adjustable spacing, paper
  color, line color and margin line. Set them per page, or as defaults for a section or notebook (Page setup).
- Undo and redo per page (1,000 steps, kept for the 32 most recently left pages).

- **Pictures and PDFs:** insert, paste or drop pictures; crop, turn and write over them. A PDF comes in as pages to
  write on.
- **Templates:** 46 built-in templates (to-do list, meeting notes, day and week plan, music, storyboard and more), a template designer, and saving any page of your own as a template.
- **Layers:** hide, lock or reorder them from the Layers panel.
- **Links:** to websites and to other pages. Right-click a page to copy its link.
- **Two pages side by side:** right-click a page and choose *Open at the side*, or use the page menu. Drag the strip
  between the pages, or double-click it for equal widths.
- **Deleting:** pages, sections and notebooks go to the recycle bin (bottom of the side menu). *Undo* in the message
  brings them straight back.

### Pen, touch and touchpad

- **Pen:** pressure, tilt and twist where the pen reports them. The barrel button can erase, lasso, right-click or
  do nothing. Hovering shows a pointer shaped like the nib (or a dot, crosshair or ring; see Settings › Pointer).
- **Touch:** two fingers pan and pinch-zoom with inertia. A two-finger tap undoes and a three-finger tap redoes.
  Fingers don't draw unless you turn on *Draw with finger*. Palm rejection ignores touch while the pen is near,
  for a short time after it leaves, and for contacts the size of a palm.
- **Touchpad:** two-finger scrolling and pinch-zoom track your fingers 1:1.
- **Mouse:** the wheel scrolls and Ctrl+wheel zooms.

### Search (Ctrl+K)

The search palette has tabs for All, Recent, Starred (favorites), Tags and Commands. Type to jump to any page in
any notebook, or run commands such as new page, background, toolbar position, focus mode or export.

### Export and backup

- Export a page, section or notebook as **PDF** (vector ink, highlighter and pencil blended like on screen),
  **PNG** (96 to 600 dpi) or **SVG**, with or without the paper pattern. Exports either ask where to save or go
  straight to a folder (Settings › Saving & export).
- Back up all notebooks to one `.nibpkg` file and restore from it.
- An automatic backup once a day keeps the last 7 (Settings › Saving & export).
- Move the notebook folder to another drive or OneDrive. Network drives are refused, because the database can be
  damaged there.

## Appearance

The theme and accent color are in **Settings › Look & layout**, the visual style in **Settings › Performance**. All apply live.

| Setting | Choices |
|---|---|
| **App theme** | Follow Windows, Light or Dark. |
| **Accent color** | **Windows accent color** (default; leans a little toward the wallpaper), **Wallpaper colors**, or a **Custom color** from the color picker. It applies to both visual styles. With Wallpaper or Custom, the top bar takes a wash of the chosen color so it blends with the side menu. |
| **Visual style** | **Auto** (Aurora with the Immersive profile, Fluent otherwise), **Fluent** or **Aurora**. Ultra Fast always shows Fluent. |
| **Dark pages** | Show pages inverted in the dark theme (exports keep the real colors), optionally on pure black for OLED panels. |

The visual style, window material and animations are in **Settings › Performance**, with everything else that costs speed or power.

### Fluent

The Windows 11 look: Mica or Acrylic chrome tinted by your accent and wallpaper, acrylic menus and flyouts, and a
calm tonal hierarchy from the title bar to the popovers.

### Aurora

A spatial glass style inspired by visionOS and adapted to Windows 11. It keeps Segoe and the Fluent icons, sits on
Mica, and puts accent indicators where Windows does.

- A deep backdrop gradient with soft color glows in your accent and secondary hue.
- Thin frosted panels (side menu, toolbar, minimap, selection bar, search palette, menus) with bright glass edges,
  a capsule toolbar with round buttons, and pill-shaped search and toasts.
- **Pointer light:** a soft highlight lights each panel under its content and follows the mouse or a hovering
  pen. The compositor places it from Windows' own pointer position, so tracking needs no app code per move and
  costs nothing while the pointer is elsewhere.
- **Depth:** the toolbar and minimap float on layered shadows. Small controls lift slightly while the pointer is
  over them (a critically damped spring, no wobble), and the minimap card rises with a deeper shadow. Large panels
  brighten their edge instead of scaling, fully when keyboard focus is inside.
- **Readable:** every palette is computed for the chosen color, so text meets WCAG AA (4.5:1) and focus edges meet
  3:1 for any accent. Unit tests check this for nine accents. Pages and ink keep their own colors; only the chrome
  changes, because Nib is a reading and writing app first.
- **Accessible motion:** touch never moves the light or lifts controls. With Windows' *Animation effects* off, the
  light stays still and nothing lifts. With *Transparency effects* off, surfaces turn solid.

## Performance

**Settings › Performance** works like a game's graphics menu. Pick a preset, or change any option with its arrows (or the
← and → keys):

| Preset | Quality profile | Anti-aliasing | Frame rate limit | V-Sync | Boost while writing | Animations |
|---|---|---|---|---|---|---|
| **Auto** (default) | Auto | Standard | The display's own | – | On | On |
| **Battery** | Ultra Fast | Standard | 75% | – | Off | Off |
| **Performance** | Auto | Standard | 200% | Off | On | On |
| **Quality** | Immersive | SSAA 4× | The display's own | – | On | On |
| **Custom** | Your own mix, remembered when you try a preset | | | | | |

Changing an option switches to **Custom**. The Smoothness, Visuals and Power use bars estimate what the options come to; they are
not measurements. An option that has no effect with the others is greyed out, with the reason next to it.

The window material is Mica, Mica Alt, Acrylic or a solid color (Aurora brings its own backdrop). Animations have a master switch,
plus pane transitions, overlays, smooth page zoom and scroll, and button feedback, at Snappy, Normal or Relaxed pace.
**This device** shows the detected hardware and the resulting tuning.

### Profiles

**Settings › Performance › Quality profile.** Ink latency is the top priority in every profile.

| Profile | What it does |
|---|---|
| **Auto** (default) | Tuned to the detected hardware. On Lunar Lake (Core Ultra 200V) the ink thread is pinned to the P-cores while writing, there are 4 workers and the display refresh rate is boosted. On a 15 W ULV CPU (i5-8250U, UHD 620) it uses 2 workers, a lean tile cache and thermal-safe pacing, and it backs off on battery saver. |
| **Balanced** | Full visual quality with low-latency ink on any PC. |
| **Ultra Fast** | The lowest CPU, GPU and memory use: solid chrome and overlays, animations off, no wallpaper decoding, a throttled minimap and a lean cache. |
| **Immersive** | Balanced's ink and cache budgets, every translucent surface kept on (even on battery saver), and the Aurora style when the visual style is Auto. |

*Boost while writing* raises the display refresh rate and pins ink to the performance cores while the pen is
near. Stroke prediction adapts to the display's refresh rate and frame-rate mode automatically, or you can set a fixed horizon.

### Anti-aliasing

**Settings › Performance › Anti-aliasing** sets how smooth the edges of ink are on screen. Exports are not affected.

| Level | What it does | Average edge error |
|---|---|---|
| **Off** | Hard pixel edges. | 44 of 255 |
| **Standard** (default) | Direct2D's own smoothing. | 10 |
| **SSAA 4×** | Draws finished ink at twice the size in each direction and scales it down. | 3 |
| **SSAA 16×** | The same at four times the size. | 0.6 |

The error compares each level with the same strokes drawn eight times larger. Finished ink is kept in tiles, so supersampling costs
only when tiles are drawn, not on every frame. The stroke under the pen has Standard smoothing and gets the chosen level when you lift the pen.

### Frame rate & power modes

**Settings › Performance › Frame rate limit.** The menu shows the FPS for your display. Every mode stays at **0% CPU when idle**.

| Mode | Target FPS (60 / 120 Hz) | What it does |
|---|---|---|
| **Battery saver (75%)** | 45 / 90 FPS | High-resolution timer pacing, Windows EcoQoS + normal ink-thread priority, no 120 Hz DRR boost, no P-core pinning, wider hover deadband (1.5 px), 50 ms scroll UI throttle, 3 s idle GPU surface trim, solid backdrop/overlays, lean tile/cache budgets (≤ 2 workers, no shadows/wallpaper/glow, ~15 Hz minimap). |
| **Standard (100%)** | 60 / 120 Hz | Default. Compositor-clock pacing with a mid-refresh phase offset and `Present(0)` to eliminate 3-frame FIFO backlog and VBlank drift slips. |
| **Low latency (150%)** | 90 / 180 FPS | Oversampled high-resolution timer pacing with `Present(0)` so DWM always scans out the freshest frame before VBlank. |
| **Ultra-low latency (200%)** | 120 / 240 FPS | Maximum responsiveness for fast ink, erase, pan and zoom on active frames; zero overhead while idle. |

**V-Sync** matters only in the 150% and 200% modes. Off (the default), each frame is shown the moment it is ready, like in a game,
so the page follows the pen and fingers more closely, but fast motion can show a tear line. On, pictures are always whole, and
Windows holds most motion to the display's own rate.

Measured on a 60 Hz screen at 200% (target 120): 117–120 FPS for writing, erasing, scrolling and zooming. With the 240 FPS target
of a 120 Hz screen, simulated on the same PC: 240 FPS for touchpad scrolling and 215 for writing.

## Settings

| Section | What's there |
|---|---|
| **Performance** | Presets or a custom mix: frame rate limit (75% / 100% / 150% / 200%), V-Sync, quality profile, boost while writing, stroke prediction, anti-aliasing, visual style, window material, animations, the detected device with its active tuning, debug overlay (see [Performance](#performance)). |
| **Look & layout** | Theme, accent color, dark pages (see [Appearance](#appearance)), toolbar position, button size, buttons and their order, side menu side, pinned side menu, section tabs, minimap. |
| **Pen & touch** | Eraser type and size, barrel button, shape snapping (hold time, angle lock), tilt on or off, dead zone, axis flips, handwriting search and its language, draw with finger, palm rejection delay and size, two- and three-finger taps. |
| **Pointer** | Style (nib outline, dot, crosshair, ring, none), size, color, opacity, thickness, center dot, show while drawing, and the Windows cursor over the page. |
| **Saving & export** | Notebook folder, backup and restore, automatic backups, how long the recycle bin keeps things, export format, PNG resolution, paper pattern, save location. |
| **Shortcuts** | Click a box and press the new key combination; duplicates are refused. |
| **About** | Version and data folder. |

## Keyboard shortcuts

These are the defaults, which follow OneNote where it has an equivalent. Change them in Settings › Shortcuts;
menus always show the current key next to each command.

| Shortcut | Action |
|---|---|
| Ctrl+K | Search and quick switch |
| Ctrl+N / Ctrl+Alt+N | New page / new subpage |
| Ctrl+T | New section |
| Ctrl+PgUp / Ctrl+PgDn | Previous / next page |
| Ctrl+Alt+[ / Ctrl+Alt+] | Promote / demote page |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Ctrl+X / Ctrl+C / Ctrl+V / Delete | Cut / copy / paste / delete the selection |
| Ctrl+1 … Ctrl+9 | Apply tag 1 to 9 |
| Ctrl+Alt+Plus / Ctrl+Alt+Minus / Ctrl+Alt+0 | Zoom in / out / actual size |
| Ctrl+Shift+E | Export |
| Ctrl+Shift+B | Show or hide the side menu |
| F11 | Focus mode |
| 1 to 7 | Pen, highlighter, eraser, lasso, text, shapes, fill bucket |
| Esc | Close search or the floating side menu, or leave focus mode |
| Ctrl+Alt+Shift+F12 | Debug overlay (frame time, ink latency, UI stalls) |

## Command-line options

| Option | Effect |
|---|---|
| `--data <folder>` | Use another data folder (for testing on a copy of your notebooks). |
| `--overlay` | Start with the debug overlay shown. |
| `--perf --perf-out <folder> --perf-scenario <name>` | Run the performance harness used by `perf\run-perf.ps1`. |
| `--wait-for <ms>` | Wait before starting (used by the harness). |
| `--ui-check <folder>` | Development check, always with `--data` on a scratch copy. It renders the window in every theme, material, visual style and side-menu mode to PNGs and contact sheets, probes hit-testing across the side menu, checks the title box, runs a short navigation script, writes `report.txt` and exits. |

## Where your data lives

`%LOCALAPPDATA%\Nib\` holds:

- `notebooks.db`: all notebooks, sections, pages and ink (SQLite)
- `settings.json`: your settings
- `crash.log`: written only if something goes wrong

The installed app is in `%LOCALAPPDATA%\Programs\Nib`. Uninstalling or upgrading never touches your data.

## Repository layout

```
src/Nib.Core          platform-independent engine: ink, geometry, model, editing, layout, codec, PDF/SVG export, perf
src/Nib.Storage       SQLite (the OS's winsqlite3), schema, background reader/writer, autosave
src/Nib.Native        Rust library for the heavy inner loops (stroke outlines, fills, codec, export); C# fallbacks exist
src/Nib.App           WinUI 3 app: ink engine, Win2D rendering, shell (toolbar, side menu, palette, menus), windowing
tests/Nib.Core.Tests  xUnit tests, including CPU budgets and WCAG contrast checks
tests/Nib.PerfRunner  launches the AOT build, injects pen/touch/keys, enforces the perf targets
perf/                 perf-targets.json, run-perf.ps1, Nib.wprp (ETW profile for WPA)
installer/            WiX MSI definition, build-installer.ps1, build-and-install.cmd
docs/                 architecture, roadmap, OneNote parity, test checklist, Yoga 7 tuning
```

## How it works

- **Threads.** The UI thread runs XAML and never touches ink or pixels. A dedicated **ink thread** takes pen and
  touch input from the swap chain panel, builds the wet stroke and renders. A **pacer** thread sleeps when idle and
  wakes either on the compositor clock (phase-centered mid-refresh for 100% mode) or a high-resolution waitable timer
  (for 75%, 150% and 200% modes). Precision Touchpad pan and pinch run through Windows' `InteractionTracker` for 1:1
  responsiveness without blocking on Nib.
- **Fast launch & rendering.** The graphics device and last-opened page load in parallel with window creation
  (`CreateEarly` / `OpenEarly`). Pages render into 512 × 512 GPU-cached tiles using `Present(0)` (with fallback to
  `Present()`) so superseded frames are replaced instead of queued. Kept strokes are joined into few outlines and written as Direct2D paths in Rust
  (`outline.rs`, with `OutlineMerger` as the C# fallback), and
  predicted points draw as a live tail that's never stored.
- **Native acceleration.** `src/Nib.Native` (`nib_native.dll`, compiled with `opt-level = 3`, fat LTO and
  `x86-64-v3`) accelerates stroke geometry, region fills, eraser math, NIB1 codec, `InkPack`, shape matching, PDF/SVG
  stroke emitters and dense neural inference, with matching C# fallbacks and parity tests.
- **Pen models.** One geometry builder turns points into filled outlines for every nib, shared by the screen
  renderer and the PDF/SVG exporters, so exports match what you see.
- **Storage.** The custom **NIB1** stroke format takes about 6 bytes per point (8 with tilt) and keeps pressure,
  tilt, twist, timing and the pen's dynamics with every stroke. SQLite saves run on their own writer thread, and
  automatic backups pack ink compactly with `InkPack`.
- **Handwriting safety.** A recognition request that Windows never answers is given up after 10 seconds and tried again, so it
  can't block the others. A page that can't be read keeps the words search already had. Windows recognizer enumeration is cached once on an MTA thread, serialized with active
  recognition, and the underlying inking/WinML DLLs are pinned against premature unload in Native AOT builds.
- **Shell styling.** `Shell\DesignTokens.cs` holds every surface, border and accent brush and restyles them in
  place when the theme, accent or style changes. `Shell\UiAnimator.cs` runs all UI motion on the compositor,
  interruptibly and with no layout passes. `Shell\GlassEffects.cs` adds Aurora's light, edges and depth.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the full design.

## Testing

```powershell
# Unit tests: core, storage, native parity and export (638 tests), including CPU budgets and contrast checks
dotnet test tests\Nib.Core.Tests -c Release

# Full performance gate: unit tests, AOT publish and an automated perf run; exit code 0 means every target was met
.\perf\run-perf.ps1 -Label "my device"

# Targeted PerfRunner checks (frame pacing, launch speed, drawing accuracy, per-tool cost, repeated closing)
$runner = "tests\Nib.PerfRunner\bin\Release\net10.0-windows\Nib.PerfRunner.exe"
& $runner --app <Nib.exe> --frames --notes <notes-copy> --low-latency 75|off|150|200 --out <out>
& $runner --app <Nib.exe> --startup 6 --notes <notes-copy> --low-latency off --out <out>
& $runner --app <Nib.exe> --drawing --theme dark --low-latency 200 --out <out>
& $runner --app <Nib.exe> --pen --settings <settings.json> --out <out>   # is the ink under the pen? run it with display scaling on
& $runner --app <Nib.exe> --tools --low-latency 200 --out <out>
& $runner --app <Nib.exe> --closing 30 --low-latency 200 --out <out>

# Visual check without touching your real notebooks (covers themes, materials, Aurora/Fluent, window sizes, exports & features)
Copy-Item "$env:LOCALAPPDATA\Nib\notebooks.db*" C:\Temp\nib-data\
.\src\Nib.App\bin\x64\Release\net10.0-windows10.0.22621.0\win-x64\Nib.exe --data C:\Temp\nib-data --ui-check C:\Temp\nib-ui
```

The Release build is expected to compile with **0 warnings**. Pen-to-pixel latency should also be confirmed with
the camera procedure in [docs/TEST-CHECKLIST.md](docs/TEST-CHECKLIST.md), since software timers can't see the
display pipeline.

## Known limitations

- Text is exported to PDF as glyph outlines: it looks exact, but it can't be selected or searched in the PDF.
- Ink to Math, tables, printing and importing from OneNote are on the roadmap.
- Handwriting search needs a handwriting language installed in Windows. Text inside pictures and PDFs isn't searched.
- Page content isn't exposed to Narrator yet; the toolbar, side menu and dialogs are.
- The installer is unsigned.

## Acknowledgments

- Nib's on-device English letter model (`src/Nib.Core/Writing/letters.bin`) was trained using **UJI Pen Characters v2** (licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)).

## Further documents

| Document | What it covers |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Stack choices, projects, threading, rendering pipeline, data model, file format |
| [docs/ROADMAP.md](docs/ROADMAP.md) | What's built, and what comes next |
| [docs/ONENOTE-PARITY.md](docs/ONENOTE-PARITY.md) | Each OneNote feature: done, planned or excluded, with reasons |
| [docs/TEST-CHECKLIST.md](docs/TEST-CHECKLIST.md) | Perf targets, camera latency procedure, pen, palm, taskbar, DPI, monitor and export tests |
| [docs/DEVICE-YOGA7.md](docs/DEVICE-YOGA7.md) | Tuning for the Lenovo Yoga 7 2-in-1 14ILL10 (Core Ultra 7 256V, OLED, Yoga Pen) |
