# Runtime World Builder

A terrain editor window for Unity: sculpt, stamp mountains, draw roads, rivers and lakes with automatic bridges, and import or export whole worlds as `.rwbworld` files.

## Install

You need Unity **6000.6** or newer, a **URP** project, and [Git LFS](https://git-lfs.com) (run `git lfs install` once, before installing the package).

In Unity open **Window > Package Manager > + > Install package from git URL...** and paste:

```
https://github.com/Shravankit/Runtime-World-Builder.git?path=/Packages/com.shravankit.runtime-world-builder#v1.0.0
```

`#v1.0.0` is the version. Change it to install another [release](https://github.com/Shravankit/Runtime-World-Builder/releases).

## Use

1. Open **Tools > Runtime World Builder > World Editor**.
2. Create a world, or import a `.rwbworld` file.
3. Edit it in the Scene view. Ctrl+Z works.
4. On the **Import / Export** tab, export it as a `.rwbworld` file or as a folder with a demo scene and prefab.

The open world is only displayed in your scene and never saved into it, so export it to keep it. Exported scenes use this package's shaders and scripts, so keep the package installed.

To use your own ground textures, trees or world size, create the settings assets in your project's `Assets` folder. They are used before the package's defaults.

## Credits

- Trees and ground textures from Unity's URP Terrain Demo Scene
- Bridge textures [Rough Wood](https://polyhaven.com/a/rough_wood) and [Concrete Wall 008](https://polyhaven.com/a/concrete_wall_008) from Poly Haven (CC0)
