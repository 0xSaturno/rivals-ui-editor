# <img src=".github/icon.png" width="32" alt=""> Rivals UI Editor

[![Release](https://img.shields.io/github/v/release/0xSaturno/rivals-ui-editor.svg?style=flat-square)](https://github.com/0xSaturno/rivals-ui-editor/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/0xSaturno/rivals-ui-editor/total.svg?style=flat-square)](https://github.com/0xSaturno/rivals-ui-editor/releases)
[![Issues](https://img.shields.io/github/issues/0xSaturno/rivals-ui-editor.svg?style=flat-square)](https://github.com/0xSaturno/rivals-ui-editor/issues)
[![CI Status](https://img.shields.io/github/actions/workflow/status/0xSaturno/rivals-ui-editor/release.yml?label=CI)](https://github.com/0xSaturno/rivals-ui-editor/actions)

A Windows and Linux editor for Marvel Rivals UI art: animated nameplates, banners, sprays, emojis, champion icons and vector hero silhouettes. It opens assets straight from your game files, lets you edit them with a live preview, and exports patched `.uasset` files for your mod.

![Editing an animated nameplate in Rivals UI Editor](.github/screenshot.png)

## Features

**Animated nameplates (Spine 4.0)**

- Animate with keyframes, a curve editor, auto-key, auto-IK and onion skinning
- Edit bones, layers, meshes and vertex weights
- Swap sprites, add PNG layers, or repack the whole atlas
- Add GIFs and videos as timeline clips, and one-click motion presets such as breathing, sway and glow
- Compare your edit with the original side by side
- Start from a blank nameplate template

**Banners, sprays, emojis, champion icons and vectors**

- Replace them with an image, GIF, video, PNG sequence or finished sprite sheet
- Fit, zoom, pan and trim; sprite sheets are built for you
- Pictures for the hero silhouettes (`T_Vec_*`) are converted to the game's vector format

**Preview and export**

- Preview banners and nameplates inside the in-game player widget
- Export onto the original asset or a different one
- Also exports `.skel`, `.atlas`, Spine JSON, PNG, PNG sequences and animated GIF

## Requirements

- Windows 10 or 11, or Linux with a desktop (64-bit)
- [.NET 8 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
- Marvel Rivals installed
- FFmpeg, only for importing video (on Windows, the app can install it for you)
- On Linux, the ICU, ICE and SM libraries. On Debian or Ubuntu: `sudo apt install libicu-dev libice6 libsm6`

## Download

Get the latest zip from [Releases](https://github.com/0xSaturno/rivals-ui-editor/releases/latest), extract it and run `rivals-ui-editor.exe`. On Linux, get the `linux-x64.tar.gz` and run `rivals-ui-editor`. Dropping files into the window does not work there yet, so use the buttons.

## Getting started

1. Start the app. It looks for your game folder and downloads the mapping file (`.usmap`) it needs. If either is missing, set it in **Settings**.
2. Pick an asset in the explorer and edit it.
3. Open the **Export** tab, choose which game asset to replace and an output folder, then export.
4. Install the exported folder with a mod tool like Repak X, which packs it for you.

Nameplates can be saved as `.ruiproj` projects. Banners, sprays, emojis, icons and vectors can't, so export them before closing.

Press `F1` in the app for all shortcuts.

## Credits

- [UAssetTool](https://github.com/XzantGaming/UassetToolRivals) (GPL-3.0) for reading and writing game assets. See its [notices](vendor/UAssetToolRivals/NOTICE.md).
- [Kari.UI](https://github.com/0xSaturno/Kari.UI), my own Avalonia theme and control library, for the interface.

> All Marvel Rivals game assets used in this project are property of Marvel and NetEase Games. This project is not affiliated with Marvel or NetEase in any way and is not used for profit.
