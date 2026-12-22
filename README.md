# Doll Remolding Lab

An authoring app for 3DMigoto mods for **Girls' Frontline 2: Exilium** that fully supports model edits and/or replacement. Pick a character, an enemy, a weapon, or any game model, then replace, hide or retexture its meshes and build a standard, self-contained 3DMigoto mod folder.

The app reads the installed game's files to find every character, outfit, enemy and weapon, hands meshes to Blender for editing, and packs the results into the buffers, textures and `mod.ini` that make up a 3DMigoto mod. The game install itself is never modified.

As of version 1.0.0, methods have been discovered for GFL2: Exilium to be modded to include GPU skinning. Mods produced by Doll Remolding Lab 1.1.0 and higher support GPU skinning when it's enabled. This requires a compatible loader (based on XXMI 1.2.3 or higher), such as [Epiphyllum Mod Loader](https://github.com/TowerworksXVI/Epiphyllum-Mod-Loader) or [MIMITools](https://github.com/StarBobis/MIMITools). If either condition is not met, they automatically fall back to using CPU skinning.

**New to the Lab? Start with the [usage guide](https://docs.google.com/document/d/1ro1edRyNvT9rdRcQ_VapNkm8KevvTO9kpP-KeNpEa6Q/), a screenshot-led walkthrough from install to a working mod.** The [FAQ](FAQ.md) covers everything else.

## How it works

The window has three steps, in order.

### 1. Pick

A searchable tree of everything found in the installed game, under five tabs - **Characters**, **Enemies**, **Weapons**, **Support Teams**, and **Game Search** for loose models and images.

Check the outfits you want to edit, or check a character to take all of theirs at once. Double-click a row to open it in Edit.

### 2. Edit

The workbench, for one outfit or weapon at a time.

- **Replace a mesh.** Open a part in Blender to edit just that part. The armature carries every bone assigned to that part. Open it **with references** to bring in the rest of the outfit around it as reference material. Click **Send to Lab** in Blender's sidebar and the edit lands back in the app.
- **Edit multiple meshes at once.** "Open all parts in Blender" on an outfit lets you edit several meshes together, and sends all changed ones back to the app as their own edits.
- **Hide a mesh.** Delete a part's mesh in Blender and send it, or just hide it from the app. The built mod stops the game from drawing that part.
- **Retexture.** Drop a PNG onto a texture slot, select from your PC, or open the slot in an image editor and save. All available texture maps are handled per material. Textures authored on a donor mesh in Blender's shader editor are picked up too.
- **Adjust ramps and shaders.** Change how a material draws by disabling shaders or adjusting their values, and swapping ramp maps from other parts. Make skin draw like clothing.

Every edit is a plain file in the mod project folder. Each part may have any number of distinct edits, manageable separately.

### 3. Build

The change list is generated from the Edit pane: any of your edits can be included in the mod. By default, the first edit for each part will always show in game.

Any number of **toggle keys** may also be set up, as well as a mod-wide on/off key. Each key may control the state of any number of edits. Drag edits between key states / the Always panel to decide when they show.

Press the "Build" button, and the Lab will assemble a working 3DMigoto mod for you. Build writes the mod folder plus a `.zip` for sharing.

By default, built mods contain instructions for both GPU skinning and CPU skinning. The dropdown on the Build button can make a mod for only one of the two. If a mod replaces a face or a part with spring bones, GPU skinning is required.

### Install and Launch

**Install** copies the built mod into the `Mods\` folder beside the 3DMigoto loader set in Settings. It warns about already-installed copies before overwriting anything, and it never deletes a mod it didn't install. **Launch** starts the loader, waits for it, then starts the game. 3DMigoto has to hook the game as it starts, so the order matters.

## Requirements

- Windows 10 (22H2) or 11, x64.
- **Girls' Frontline 2: Exilium**, with game files downloaded (launched to main menu at least once).
- A GFL2-configured 3DMigoto loader, installed separately. Recommended: [Epiphyllum Mod Loader](https://github.com/TowerworksXVI/Epiphyllum-Mod-Loader), this app's companion mod manager. [MIMITools](https://github.com/StarBobis/MIMITools) is also supported. Other mod loaders may only run mods built in Compatibility Mode.
- **Blender**, for mesh editing only. Any Blender 4.x or 5.x works, validated on 4.3 and 5.1.
- An SSD is heavily recommended for performance. Large mod projects may exceed 100MB each.

## Install

Download the release zip and extract it anywhere. Run `Doll Remolding Lab.exe`.

Set paths for GF2_Exilium.exe and Blender if they weren't auto-detected. Optional: set the 3DMigoto path to Epiphyllum Mod Loader's `3DMigoto Loader.exe`, or the equivalent for any other 3DMigoto install.

The app runs in English or Simplified Chinese (machine translated) / 简体中文（机器翻译）. Choose the language on the first-run window, or later under **Language** in Settings. A change in Settings applies the next time the app starts.

On first run and after an update, there will be a short crawl on startup to gather character data. On the first Game Search after an update, the full game files will be crawled, which may take several minutes.

## Update

Extract over the existing folder.

## Blender integration

There is no separate addon to install. It will appear within the Blender windows opened by the app.

Opening a part launches Blender with the part already imported, on its own or with the rest of the outfit around it. The scene comes organized (`Mod` for what ships, `Reference` for scenery that never does), with all of the bones assigned to it on an armature. If the game keeps parts shrunk until an animation shows them, they open centered at the origin at full size; when you open all parts they sit in a `Shrunk Parts` collection that starts hidden. A **Doll Remolding Lab** panel will appear in the sidebar with a dropdown for where your changes go, and two buttons, **Check Mesh** and **Send to Lab**. Check Mesh warns about problems that would break the mod or likely mistakes. Send to Lab always exports with the right glTF settings.

## Toggle keys

A toggle key is set in the Build pane and written into the mod's `mod.ini` as a standard 3DMigoto `key =` binding. Modifiers are allowed (`F6`, `CTRL SHIFT H`).

- Any number can be set up as **key groups** in the application's Build pane. Any number of different states can be created, each with their own edits.
- Pressing the key toggles through each configured state in turn.
- A state can also have its own shortcut key, which jumps straight to that state from any other. States in different groups can share a shortcut, so one press sets them all.
- **F10** is 3DMigoto's own reload key: it reloads all installed mods without restarting the game. **F6** toggles all mods on/off on many loaders.

## Import mods

By default, mods created with Doll Remolding Lab can be imported and edited by other users. Use the Import button to select a folder or zip, or drag one in.

To disable this, you may uncheck "Editable by others" in the Build pane, or turn it off for new mods in Settings. This tool is for personal use and updating abandoned mods, and does not grant a license to modify or redistribute a creator's work without their permission.

## Known limits

- **One mod per outfit at a time.** Two mods that change the same meshes fight over the draw, and the app doesn't pick a winner. Install reports overlaps between mods it built, by folder name, so the choice is yours.
- **Mods are built against the current game version.** A game update that changes a character's meshes can break a built mod. Rebuild after an update.
- **Not every part can be mesh-replaced.** Faces lose their expressions. In Compatibility Mode, faces and parts with spring bones cannot be replaced. Hide and Retexture still work on them.

## The technique

Without GPU skinning turned on via mods, this game skins its characters before the GPU ever sees them, so ordinary 3DMigoto mesh replacement doesn't work: every draw arrives already posed, with no bones bound. In Compatibility Mode, the Lab recovers the live bone matrices from the posed vertices each frame and re-skins new geometry with them. [PALETTE_RECOVERY_GUIDE.md](PALETTE_RECOVERY_GUIDE.md) explains the whole technique in game-agnostic terms, including what it takes to implement it on another game with the same wall. (Though, honestly, just mod in GPU skinning if possible.)

## Disclaimer

Modding a game may violate its terms of service. Use this tool at your own risk. Any consequences of using a mod, up to and including action against a game account, are yours.

This is an unofficial, non-commercial fan project. It is not affiliated with, endorsed by, or connected to the publisher or developers of Girls' Frontline 2: Exilium, nor to the 3DMigoto project. All game assets, characters and trademarks belong to their respective owners. The app ships no game content. The mods provide no gameplay advantage.

## License

MIT. See [LICENSE](LICENSE).

Third-party components and their licenses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Credits

- [3DMigoto](https://github.com/bo3b/3Dmigoto) — the mod loader every mod this app builds runs on. Installed separately by the user, not redistributed here.
- [MIMITools](https://github.com/StarBobis/MIMITools) — an alternate supported mod launcher / modding tool, and the first to properly implement GPU skinning for GFL2.
- [Avalonia](https://avaloniaui.net/) — the UI framework the app is built on.
- [AssetsTools.NET](https://github.com/nesrak1/AssetsTools.NET) — reading Unity asset bundles.
- [SharpGLTF](https://github.com/vpenades/SharpGLTF) — glTF/glb import and export.
- [SixLabors.ImageSharp](https://github.com/SixLabors/ImageSharp) — image decode and encode.
- [DirectXTexNet](https://github.com/deng0/DirectXTexNet) — DirectXTex's BC7 compressor, run on the GPU.
- [BCnEncoder.Net](https://github.com/Nominom/BCnEncoder.NET) — BC texture compression on the CPU.
- [Math.NET Numerics](https://numerics.mathdotnet.com/) — the linear algebra behind bone-palette recovery.
- [Blender](https://www.blender.org/) — the mesh editor the bridge drives.
