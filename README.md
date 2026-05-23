# Repro: UseArtifactsOutput + multi-target library + Android app → NETSDK1047 / MSB3030 / XALNS7028

A minimal repro for a chain of three errors that fire when a `UseArtifactsOutput=true`
repo has a library project multi-targeting `net10.0;net10.0-android36.1` and an Android
application (`AndroidApplication=true`) that references it.

Upstream issue: [dotnet/android#11464](https://github.com/dotnet/android/issues/11464)

## Environment

Reproduced with:

- .NET SDK `11.0.100-preview.4.26230.115`
- Workloads: `android 36.99.0-preview.4.137/11.0.100-preview.4`, `maui-windows`
- Microsoft.Android.Sdk.Windows `36.1.53`
- Windows 11

## Layout

```
.
├── Directory.Build.props      UseArtifactsOutput=true (the trigger)
├── Directory.Build.targets    three workarounds (commented out by default)
├── Repro.slnx                 solution with both projects
├── MyLib/                     multi-target library: net10.0;net10.0-android36.1
│   ├── MyLib.csproj
│   └── Greeter.cs
└── MyApp/                     android app + desktop console
    ├── MyApp.csproj
    ├── Program.cs             desktop entry (#if !ANDROID)
    └── MainActivity.cs        android entry (#if ANDROID)
```

## How to reproduce

```pwsh
dotnet build Repro.slnx -c Debug
```

With `Directory.Build.targets` empty (default), the build fails. Uncomment the
workarounds inside `Directory.Build.targets` one at a time to walk through the chain.

## The error chain

### 1. NETSDK1047 — `Assets file ... doesn't have a target for 'net10.0-android36.1/android-arm64'`

```
error NETSDK1047: Assets file '.../artifacts/obj/MyLib/project.assets.json' doesn't
have a target for 'net10.0-android36.1/android-arm64'. ... You may also need to
include 'android-arm64' in your project's RuntimeIdentifiers.
[MyLib.csproj::TargetFramework=net10.0-android36.1]
```

`MyLib` is a library — `RuntimeIdentifiers` isn't set in its csproj. When the Android
SDK's inner per-RID build of `MyLib` runs (kicked off by `MyApp`'s apk pipeline via
`_ComputeFilesToPublishForRuntimeIdentifiers`), `ResolvePackageAssets` requires
`net10.0-android36.1/android-arm64` in `project.assets.json` — but restore only
produced `net10.0-android36.1` (no RID) for `MyLib`.

**Workaround 1** (`_SetRIDsForRestoreProjectSpec` in `Directory.Build.targets`) forces
`RuntimeIdentifiers=android-arm64;android-x64` on the library during restore-spec
generation so the assets file gets the per-RID targets the inner build needs.

### 2. MSB3030 — `Could not copy ... obj/MyLib/release_net10.0-android36.1_android-x64/MyLib.dll because it was not found`

After workaround 1, restore succeeds and the inner per-RID build of `MyLib` begins.
The Android SDK invokes it with:

- `AppendRuntimeIdentifierToOutputPath=true` (shifts `OutputPath`/`OutDir` to a
  RID-suffixed path)
- `SkipCompilerExecution=true` (Roslyn exits immediately; no dll is produced)
- `_OuterOutputPath=<MyApp outer bin>` (overrides `OutDir` after evaluation)

`AppendRuntimeIdentifierToOutputPath=true` also shifts `@(IntermediateAssembly)` to the
RID-suffixed `obj` path. `SkipCompilerExecution=true` means no dll is written there.
`CopyFilesToOutputDirectory` then tries to copy `@(IntermediateAssembly)` and fails.

**Workaround 2** (`_SeedRidIntermediateAssemblyForAndroidLibraries`) copies the
already-built non-RID assembly (produced by the outer multi-target build of `MyLib`)
into the RID-suffixed `obj` dir so `CopyFilesToOutputDirectory` has a source.

### 3. XALNS7028 — `Could not load assembly 'MyLib, Version=0.0.0.0 ...'. Perhaps it doesn't exist in the Mono for Android profile?`

```
error XALNS7028: System.IO.FileNotFoundException: Could not load assembly 'MyLib, ...'.
                 Perhaps it doesn't exist in the Mono for Android profile?
                 File name: 'MyLib.dll'
   at Java.Interop.Tools.Cecil.DirectoryAssemblyResolver.Resolve(...)
   at Xamarin.Android.Tasks.AssemblyModifierPipeline.RunPipeline(...)
   at Xamarin.Android.Tasks.AssemblyModifierPipeline.RunTask()
[MyApp.csproj::TargetFramework=net10.0-android36.1]
```

After workaround 2, the dll exists in `obj`, gets copied to `bin`, and
`CopyFilesToOutputDirectory` succeeds. But the resolver in `LinkAssembliesNoShrink`
still can't find `MyLib.dll` — and the dll is right there in `MyApp`'s outer bin.

Root cause: `TargetPath` is a static property set at evaluation time from
`OutDir + TargetFileName`. The SDK's `DefaultOutputPaths.targets` sets it first using
the RID-suffixed `ArtifactsPivots`. The Android SDK's `AssemblyResolution.targets` then
overrides `OutDir` to `_OuterOutputPath` via a top-level `PropertyGroup` — but
`TargetPath` already has a value and its `Condition="'$(TargetPath)' == ''"` is no
longer true, so it isn't updated. `GetTargetPath` returns the stale RID-suffixed path,
which ends up in `@(ResolvedAssemblies)` as a search directory for the resolver. The
dll isn't there, and Cecil throws `FileNotFoundException`.

**Workaround 3** (`_FixLibraryTargetPathForInnerRidBuild`) runs
`BeforeTargets="GetTargetPathWithTargetPlatformMoniker"` and forcibly sets
`TargetPath` from the now-correct `OutDir`, so `@(ResolvedAssemblies)` points at the
right directory and the resolver succeeds.

## Why the asymmetry with VS

`dotnet build solution.slnx` triggers the apk pipeline for android apps and fires the
full chain. `dotnet build` of an android app project alone (or of a single TFM) often
doesn't reach `LinkAssembliesNoShrink` because the apk packaging targets are skipped —
so the same project that fails in VS may appear to build clean on the CLI.

## Workaround source

The three target definitions are taken from a real codebase
(`NoviLaunch/Directory.Build.targets`) where they were developed to keep Visual Studio
Rebuild All green. They are reproduced verbatim in this repro's
`Directory.Build.targets` (commented out by default) so each can be uncommented to
verify it advances the failure to the next link in the chain.

## What would fix this upstream

Likely needs three independent SDK fixes:

1. **NuGet restore for multi-target android libraries** — when a library project
   target framework includes an Android moniker, `_GenerateRestoreProjectSpec` should
   default `RuntimeIdentifiers` to the platform RIDs (`android-arm64;android-x64`) so
   the assets file gets the per-RID targets the SDK will later ask for.
2. **`SkipCompilerExecution=true` + `AppendRuntimeIdentifierToOutputPath=true`** —
   `CopyFilesToOutputDirectory` should either skip when there is no compile output, or
   the Android SDK should not shift `IntermediateAssembly` to a RID-suffixed path it
   never wrote to.
3. **`_OuterOutputPath` override** — when the Android SDK overrides `OutDir` after
   project evaluation, `TargetPath` should be recomputed (or `GetTargetPath` should
   read from `OutDir` rather than the cached `TargetPath`). Otherwise stale paths leak
   into `@(ResolvedAssemblies)`.
