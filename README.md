# Runtime World Builder

**A terrain and world editor that runs inside the game, not just in the Unity Editor.**

Import a heightmap, sculpt it, draw rivers and roads across it, drop in lakes, then press one button and walk through the result in first person. Everything happens live in Play mode or in a built player.

![The editor with the Roads tool open: a road winds down a forested hillside and crosses a river on a bridge](docs/images/editor.jpg)

The landscape in these pictures was generated from one 8K mountain heightmap. The roads, rivers, lakes and bridge were all built by the tool, and every picture was rendered in the running app.

## What it does

| | |
|---|---|
| **Terrain** | Import heightmaps, sculpt with brushes, stamp mountains, extend the world in any direction |
| **Water** | Rivers that cut their own bed downhill, lakes, and mossy ponds |
| **Roads** | Asphalt roads and dirt tracks that follow the land, with automatic bridges |
| **Nature** | Automatic ground textures, trees, and GPU grass that moves in the wind |
| **Walk mode** | Drop a marker and explore your world at eye level |
| **World Editor** | The same tools in a Unity editor window, without pressing Play |
| **Import** | Open an exported world again, in the editor, in Play mode or in a build, and keep editing it |
| **Export** | Turn the finished world into a Unity folder with a demo scene, prefab, terrain data, textures and models |

## Terrain

![A lake in front of a mountain ridge surrounded by forest](docs/images/mountains-and-lake.jpg)

- **Heightmap import:** 8-bit and 16-bit PNG, JPG, RAW and R16. You choose the width, length and height in metres.
- **Sculpting:** raise, lower, smooth, flatten, slope erosion and water erosion.
- **Stamps:** place any heightmap as a stamp, with size, rotation and blend controls.
- **Automatic texturing:** grass, soil and rock are painted by height and slope.
- **Undo and redo** for terrain, roads and water.

## Rivers

![A river running down a wooded valley towards the camera](docs/images/river.jpg)

Click a few points and build. The river carves its own bed, always flows downhill, and turns steep drops into waterfalls. Its depth changes along the way, with deep pools in the bends and shallow stretches between them. When you reshape the land or build a road nearby, the river cuts itself back into the ground. Trees and grass are cleared from the water, and you can drag a river's points afterwards to reshape it.

## Lakes and ponds

![A blue lake with shallow edges, surrounded by pine forest](docs/images/lake.jpg)

One click digs the basin, shapes the shore and fills it to the level of the lowest bank. Ponds are smaller and shallower, with their own moss and duckweed surface.

![A small pond covered in duckweed, set in a grassy hollow](docs/images/pond.jpg)

## Roads

![A two-lane asphalt road curving through the forest](docs/images/asphalt-road.jpg)

Place points and the tool finds a sensible route between them. It winds around steep ground, limits the gradient, keeps curves drivable, and shapes the banks on each side. Roads can join and cross each other.

There are two surfaces: **asphalt** with lane markings, and a **dirt path** worn into the grass. Pick one with **Surface** on the `WorldEditorTool` component (dirt path is the default).

![A dirt track passing tall grass and pine trees](docs/images/dirt-road.jpg)

### Bridges

Where a road crosses water, a bridge is built for you. The road rises gently over the water and comes down the same way, with no step at either end. Two roads that cross the water close together keep their bridges apart. Solid rails on both sides keep vehicles and the walking player on the deck.

An asphalt road gets a concrete bridge with a paved deck and steel guard rails. A dirt track gets a wooden one with planks and trestle legs.

![A concrete bridge carrying an asphalt road over a river](docs/images/bridge.jpg)

![A wooden trestle bridge carrying a dirt track over a river](docs/images/bridge-wood.jpg)

### The sea

The terrain is an island. A shore slopes from its edges down to beaches, and the sea reaches the horizon. Both follow along when you reshape or extend the terrain.

![The whole terrain seen from the air as an island](docs/images/island.jpg)

![A sandy beach below grassy slopes](docs/images/coast.jpg)

## Exporting a world

1. On the **World** page, press **Export world...** and choose a folder and file name.
2. Stop Play mode. Unity cannot save scenes while playing, so the folder is created at that moment.
3. Open the scene in `Demo Scene/` and press **Play**.

If you export to a place inside `Assets`, the folder is created next to the file. Otherwise it goes to `Assets/Runtime World Builder/`.

```
<World name>/
├── <World name>.rwbworld   the whole world in one file
├── Demo Scene/             a ready scene with terrain, roads, water, trees, sky, sun and camera
├── Prefab/                 the world as one prefab, for any other scene
├── Terrain Data/           one asset per terrain chunk, editable with Unity's terrain tools
├── Terrain Layers/  Textures/  Materials/
├── Models/                 roads, bridges, rivers, lakes, sea and tree models
└── Vegetation/             tree prefabs
```

Everything in the folder is a copy, so you can change it without touching the original project. To open a `.rwbworld` file you received, go to **Tools > Runtime World Builder > Import World...** and choose **Create folder with demo scene**.

### Opening an exported world again

- **While playing, or in a built app:** press **Import / Export** at the bottom right, pick a world and confirm.
- **In the editor:** use the World Editor window below.

Terrain, roads, rivers and lakes come back, and roads and rivers keep their points, so you can still change them.

### Saving while you work

**Save...** and **Load...** on the **World** page ask for a folder. The world is saved in a folder with its own name, and saving the same name again replaces it. **Save** in the top bar writes to the same place again without asking.

## Editing without Play mode

Open **Tools > Runtime World Builder > World Editor**, then create a world or import a `.rwbworld` file.

| Tab | What it does |
|---|---|
| **World** | New world, heightmap, add rows of chunks |
| **Sculpt**, **Stamp** | Brushes and mountains, painted in the Scene view |
| **Roads & Water** | Draw roads, rivers, lakes and ponds, or drag the points of existing ones |
| **Import / Export** | Open and save `.rwbworld` files, or create the Unity folder |

Changes show at once and Ctrl+Z works. The world is only displayed in your open scene and never saved into it, so **export it to keep it**. An unexported world does survive script reloads, Play mode and editor restarts.

## Standing in the world

Press **M** and click the ground to place a marker, then press **V** to walk. These views are from 1.7 m above the ground, the eye height used in walk mode.

**On a lakeshore**

![Eye-level view across a lake to the forest on the far side](docs/images/standing-lakeshore.jpg)

**In tall grass on a hillside**

![Eye-level view through tall grass towards pine trees and clouds](docs/images/standing-meadow.jpg)

**Beside a road**

![Eye-level view from a grassy bank down to a road between the trees](docs/images/standing-roadside.jpg)

## Installing the World Editor in another project

The World Editor is a Unity package. You need Unity 6000.6 or newer, a URP project and Git. In **Window > Package Manager > + > Install package from git URL...** paste:

```
https://github.com/Shravankit/Runtime-World-Builder.git#v1.0.0
```

Then open **Tools > Runtime World Builder > World Editor**. The package holds the editor window only. For the in-game app, clone this project as described below.

To publish a new version, raise `version` in the package's `package.json`, commit, run `bash tools/tag-package.sh` and push the tag it creates.

## Getting started

**You need** Unity **6000.6.5f1** and [Git LFS](https://git-lfs.com), which stores the textures, models and images.

```bash
git lfs install
git clone https://github.com/Shravankit/Runtime-World-Builder.git
```

1. Open the project in Unity.
2. Open `Assets/_Runtime-World-Builder/Scenes/Test.unity`.
3. Press **Play**.

### Build your first world

1. **Import:** browse to a heightmap, set its size, and press **Import & build terrain**.
2. **Water:** choose River, click from high ground to low ground, and press **Create river**.
3. **Roads:** click points across the terrain and press **Build road**. Add rivers first, so that roads can bridge them.
4. **Walk:** press **M**, click the ground, then press **V**.

> **Tall mountains:** terrain is capped by **Max Height** in the `TerrainSettings` asset, which is 200 m by default. Raise it before importing anything taller, or the peaks will be cut flat. The pictures here used 520 m.

## Controls

| Action | Input |
|---|---|
| Fly | Hold right mouse + WASD (Q/E down/up, Shift faster) |
| Orbit / pan / zoom | Alt + left drag / middle drag / scroll |
| Frame the whole world | Home |
| Choose a tool | 1 to 8 |
| Brush or stamp size | + and - |
| Finish / undo last point / cancel | Enter / Backspace / Esc |
| Edit existing roads and rivers | E |
| Undo / redo | Ctrl+Z / Ctrl+Y |
| Place marker / walk | M / V |
| Hide the interface | H |

## Current limitations

- **Saving** keeps the terrain, but not roads, rivers or lakes.
- **World files from older versions** open with roads and rivers that cannot be edited.
- **The World Editor window** shows no GPU grass or weather. Undo steps are lost when scripts reload or you press Play.
- **Bridges on steep rivers** get long and tall, because the deck has to clear the highest water. Cross where the river is fairly level.
- **The sea and shore** are only scenery: you cannot walk on the shore.
- **Exported folders** take several hundred MB, because they hold full copies of the textures. They still need the package's shaders and scripts.
- **In a built app**, Export world writes only the `.rwbworld` file. The folder is made in the Unity Editor.
- **Grass** in an exported scene appears in Play mode only.
- **Time, rain and fog controls** need a `WeatherSystem` in the scene. `Test_Agent.unity` has one and `Test.unity` does not.
- **EXR heightmaps** need the optional TinyEXR.NET library and the `RWB_ENABLE_TINYEXR` define. Use 16-bit PNG otherwise.

## Project layout

```
Packages/com.shravankit.runtime-world-builder/   the installable package
├── Editor/          World Editor window, import and folder export
├── Runtime/         terrain, sculpting, stamps, roads, rivers, lakes, grass, world files
├── Shaders/         water, road, bridge and sky
└── Defaults/        ground textures, tree and settings for new worlds

Assets/_Runtime-World-Builder/                   the in-game app, which uses the package
├── Runtime/         tools, camera, walk mode, weather, save and load
├── UI/              the in-game interface (UI Toolkit)
└── Scenes/          Test.unity is the one to open
```

## Credits

- Mountain Range heightmap by [Motion Forge Pictures](https://www.motionforgepictures.com) (CC0)
- [Kloofendal 48d Partly Cloudy sky](https://polyhaven.com/a/kloofendal_48d_partly_cloudy_puresky) from Poly Haven (CC0)
- Bridge textures [Rough Wood](https://polyhaven.com/a/rough_wood) and [Concrete Wall 008](https://polyhaven.com/a/concrete_wall_008) from Poly Haven (CC0)
- Trees and terrain textures from Unity's URP Terrain Demo Scene
- [StandaloneFileBrowser](https://github.com/gkngkc/UnityStandaloneFileBrowser) for file dialogs
