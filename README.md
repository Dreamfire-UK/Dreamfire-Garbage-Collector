# Dreamfire Garbage Collector

A Unity 6 asset folder for a managed garbage collection scheduler and a standalone player benchmark. The scheduler is inspired by the collection policy observed in the decompiled Hollow Knight: Silksong `GCManager`; it is an adaptation, not a drop-in copy of the game's systems.

## Project layout

- Unity asset folder: [`DreamfireGarbageCollector/`](DreamfireGarbageCollector/)
- Scheduler: [`ManagedGcScheduler.cs`](DreamfireGarbageCollector/Scripts/ManagedGcScheduler.cs)
- Benchmark: [`GcLoadBenchmark.cs`](DreamfireGarbageCollector/Scripts/GcLoadBenchmark.cs)
- Sample scene: [`ManagedGcScheduler.unity`](DreamfireGarbageCollector/Scenes/ManagedGcScheduler.unity)

Copy `DreamfireGarbageCollector/` into the `Assets/` folder of a Unity project using **Unity 6000.4.0f1** with the **Input System** package installed. Preserve the `.meta` files so the scene keeps its prefab and script references. This repository contains the asset folder, not a complete Unity project. To run the sample, add `Assets/DreamfireGarbageCollector/Scenes/ManagedGcScheduler.unity` to Build Settings and build a standalone player.

## How the scheduler works

In a nonincremental standalone player, the scheduler changes Unity's GC mode from `Enabled` to `Disabled`. It temporarily enables GC for an explicit, blocking collection, then restores `Disabled`. Disabling the component restores automatic GC. The scheduler does not take control in the Unity Editor or in an incremental GC build. Only one active scheduler can own the mode.

- The default managed memory threshold is **12.102% of reported system RAM**, clamped to **384–1024 MB** at startup. Set `Managed Budget Mb` above zero in the Inspector to override it. The threshold is a collection trigger, **not a hard memory limit**.
- With the default settings, the scheduler samples `Profiler.GetMonoUsedSizeLong()` every second. When usage exceeds the threshold, it collects at most once per second. If memory remains above the threshold after collection, threshold collections pause until usage falls below the rearm level. An explicit collection can still be requested.
- If five threshold collections occur within roughly eight minutes, the threshold increases by 10% to reduce repeated collection stalls. The 1024 MB setting caps the **initial automatic threshold**; subsequent increases are not capped.
- After five minutes without meaningful keyboard, mouse button, or gamepad input, it can perform a compacting collection every two minutes when managed usage is at least half the threshold. Other input systems can call `NotifyActivity()`.
- On scene unload, it waits for `Resources.UnloadUnusedAssets()` and then collects. `CleanupAfterSceneUnload()` is also available to a scene transition routine.

`Collect()` requests a collection unless `DisabledManualCollect` is set. `CollectNow()` forces one while this component owns GC mode. The component exposes collection counts, before and after managed usage, collection duration, and the effective threshold for diagnostics.

Because automatic GC is disabled while the scheduler runs, managed memory can continue growing if objects remain referenced or collection cannot keep up with allocation. Profile both managed and total process memory on each target platform before using this policy in a game.

## Run the benchmark

The benchmark runs **only in a standalone player** and reports one mode per launch. Build the sample scene, then run separate launches with these arguments (replace `Player.exe` with your build's executable):

| Mode | Build setting | Command |
| --- | --- | --- |
| Scheduler | Use Incremental GC **off** | `Player.exe -gcbench=on` |
| Unity automatic GC | Use Incremental GC **off** | `Player.exe -gcbench=off` |
| Unity incremental GC | Use Incremental GC **on** in a separate build | `Player.exe -gcbench=incremental` |

Add `-gcbench-workload=burst` to any launch for the burst and cleanup workload. With no command argument, the sample scene's Inspector setting chooses the mode. The benchmark rejects a mode that does not match the build's incremental GC setting.

The default workload allocates about **1 MB per frame**, retains 30 frames, warms up for 60 frames, and measures 3,600 frames at a target of 60 FPS. Search the player log for `GC run` to see average, p95, p99 and worst frame times; slow frame counts; peak managed, managed heap reserved and Unity reserved memory; cleanup time; and GC event measurements when profiler markers are available. Run each mode on the same hardware and build configuration. No benchmark results are included in this repository.
