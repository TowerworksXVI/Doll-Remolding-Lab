# FAQ

## The Lab

**Is this vibe coded?**
Yes. Deliberately, as a learning experience. 

With that said, I am a professional doing this in my spare time, and this is a serious project. There is some jank, but I work to remove it where I see it. This would be on my resume if I didn't know exactly what we're all doing with it.

**What can I mod?**
Textures and meshes, for all of every character's outfits, weapons, enemies, and loose objects / images.

**Why do I need this?**
Now, honestly, you don't. Multiple ways have been found to turn GPU skinning on for this game, and traditional modding workflows work just as well.

But if you're new to 3DMigoto modding, you might find this an easy and convenient way to get started without having to worry about the details of coding the actual mod, and to focus on the actual Blender modelling.

**Where do the mods show?** 
Everywhere I could find. Refitting room, dorm, crew deck, combat, reflections, distant LODs. 

**What servers does it work on?**
The Lab and the mods have been tested on Darkwinter and CN, and should work on Haoplay. Please report via GitHub if you have any issues.

**Will this get my account banned?**
Mod at your own risk. Nothing is ever guaranteed.

But with that said, the mods cannot alter gameplay or game files in any way, and the Lab does not hook any running process. 3DMigoto and the GPU skinning switch are more invasive, but as far as I'm aware no bans have occurred.

**Do I need Blender?**
Technically, no. Actually, yes.

You can edit textures and hide meshes without Blender. But you do need it for the cool stuff. Any 4.x or 5.x version works, validated on 4.3 and 5.1.

**Why can't I find this character / outfit?**
I probably don't know where it is. You may be able to find it through the Game Search tab on the Pick page. Feel free to send requests for any *adult* character, and I'll take a look.

**Can I charge for mods I make with this?**
Yes. I'd like it if at least some of your mods ended up free eventually - my main goal for this tool was to grow the GFL2 modding ecosystem - but the Lab comes with no obligations. 

**Can I edit someone else's mod?**
By default, yes, using the Import feature on the main page. You can opt your mods out by unchecking "Editable by others" for a mod, or permanently in Settings. This does *not* give you a license to redistribute any mods or their content without the author's permission.

**Only Girls' Frontline 2? What about other games?**
Most F2P/gacha games use GPU skinning and are serviced fine by existing modding workflows. Most non-F2P games allow less roundabout modding techniques. And now, not even GFL2 really needs special methods. 

If you'd like to extend this to another game with this particular combination of CPU skinning and Unity bundle setup, the basic technique is described in [the palette recovery guide](PALETTE_RECOVERY_GUIDE.md). But if you can work out how to enable GPU skinning, that's probably far easier.

**Who are you anyway?**
Nobody you've heard of, and nobody from any existing modding or data-mining scene. Not associated with any game developers, GFL2 or otherwise. 

This is a throwaway GitHub dedicated purely to this project, to separate it from my day job. I'm just a guy who needed a side project to play around with AI on, I wanted to see more mods for GFL2, and the project succeeded further than I expected and grew somewhat out of my control. 

## The Mods

**How do I install a mod?**
Install a GFL2 3DMigoto mod loader. Preferably, install one descending from the XXMI branch, and enable GPU skinning on GFL2. ([Epiphyllum Mod Loader](https://github.com/TowerworksXVI/Epiphyllum-Mod-Loader) recommended; MIMITools should work as well.) Put the mod in its mods folder, then launch the game with 3DMigoto active (or reload with F10).

**What's the difference between GPU skinning and Compatibility Mode?**
GPU skinning for GFL2 must be turned on through some external method, typically your mod loader. If you don't have that active, the Compatibility Mode build should still work, but may run slower or experience occasional model issues.

**Does it change my game files?**
3DMigoto operates at runtime only, and the Lab only ever reads them. But the GPU skinning switch may alter one game file to change a setting, depending on method.

**Does it hurt performance?**
I measured no framerate drop for GPU skinning mods on a modern PC, beyond 3DMigoto itself. I've optimized Compatibility Mode where possible, but it will likely be slower. If you experience unbearable lag on slow systems, please report your specs and the mod in question.

**My mod broke after a game update. Why?**
The game files changed, so the hashes changed. Rebuild it in the Lab and it should be good to go, unless the outfit received major edits.

**Mobile?**
No. Never happening. 3DMigoto-like applications don't work on mobile. 