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

## Terrain

![A lake in front of a mountain ridge surrounded by forest](docs/images/mountains-and-lake.jpg)

- **Heightmap import:** 8-bit and 16-bit PNG, JPG, RAW and R16. You choose the width, length and height in metres.
- **Sculpting:** raise, lower, smooth, flatten, slope erosion and water erosion.
- **Stamps:** place any heightmap as a stamp, with size, rotation and blend controls.
- **Automatic texturing:** grass, soil and rock are painted by height and slope.
- **Undo and redo** for terrain, roads and water.

## Rivers

![A river running down a wooded valley towards the camera](docs/images/river.jpg)

Click a few points and build. The river carves its own bed, always flows downhill, and turns steep drops into waterfalls. Trees and grass are cleared from the water, and you can drag a river's points afterwards to reshape it.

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

Where a road crosses water, a bridge is built for you, with rails and pillars.

![A bridge carrying a road over a river](docs/images/bridge.jpg)

## Standing in the world

Press **M** and click the ground to place a marker, then press **V** to walk. These views are from 1.7 m above the ground, the eye height used in walk mode.

**On a lakeshore**

![Eye-level view across a lake to the forest on the far side](docs/images/standing-lakeshore.jpg)

**In tall grass on a hillside**

![Eye-level view through tall grass towards pine trees and clouds](docs/images/standing-meadow.jpg)

**Beside a road**

![Eye-level view from a grassy bank down to a road between the trees](docs/images/standing-roadside.jpg)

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
- **Bridges on steep rivers** can end up below the water. Cross where the river is fairly level.
- **Time, rain and fog controls** need a `WeatherSystem` in the scene. `Test_Agent.unity` has one and `Test.unity` does not.
- **EXR heightmaps** need the optional TinyEXR.NET library and the `RWB_ENABLE_TINYEXR` define. Use 16-bit PNG otherwise.

## Project layout

```
Assets/_Runtime-World-Builder/
├── Runtime/
│   ├── World/       terrain chunks, painting, vegetation, grass, weather
│   ├── Features/    roads, rivers, lakes, erosion, camera, walk mode
│   ├── Import/      heightmaps and texture sets
│   ├── Stamp/       heightmap stamps
│   └── Export/      world packages
├── UI/              the in-game interface (UI Toolkit)
├── Shaders/         water, road and sky
└── Scenes/          Test.unity is the one to open
```

## Credits

- Mountain Range heightmap by [Motion Forge Pictures](https://www.motionforgepictures.com) (CC0)
- [Kloofendal 48d Partly Cloudy sky](https://polyhaven.com/a/kloofendal_48d_partly_cloudy_puresky) from Poly Haven (CC0)
- Trees and terrain textures from Unity's URP Terrain Demo Scene
- [StandaloneFileBrowser](https://github.com/gkngkc/UnityStandaloneFileBrowser) for file dialogs
