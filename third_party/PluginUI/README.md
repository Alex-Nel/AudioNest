# PluginUI hosting compatibility build

## Provenance and scope

- Upstream: https://github.com/asm8086/PluginUI
- Revision: `8c3e7ef6d3b7c854245fa08d060a9d0c2b785fe5`
- Baseline: the source revision recorded in both PluginUI hosting 0.5.0 NuGet packages.
- License: MIT; see the unmodified `LICENSE` and individual source headers.
- Imported directories: `src/PluginUI.Host` and `src/PluginUI.Host.Vst2`,
  relocated directly below this directory. No other upstream projects are imported.

These libraries replace the x64-only NuGet binaries on **every** AudioNest platform.
The full contents of the two library directories are kept to preserve their public
APIs and internal dependencies, including upstream audio/graph/bridge helpers.
AudioNest does not thereby enable or promise the upstream Windows bridge features.
The unrelated PluginUI UI framework and retired VST 2 SDK are not included.

## Local changes

1. Add `Directory.Build.props`, importing AudioNest's common build properties and
   explicitly selecting `AnyCPU` without `Prefer32Bit`.
2. Preserve assembly names and `0.5.0.0` assembly/file versions; identify the local
   build as `0.5.0+audionest.anycpu.1` (the SDK may append the repository commit).
3. Disable NuGet packing in both projects to avoid publishing a modified library
   under upstream's package identity.

All `.cs` and `PACKAGE.md` files are unchanged from the pinned source revision.
Upstream root build settings, release tooling, and global configuration are not
imported. No DLL header patching or NuGet cache modification is used.
Both licenses are still copied into AudioNest build/publish output.

## Architecture audit and limits

- There are no x86/AVX-specific intrinsic dependencies in these two libraries.
  Managed vector operations are selected by the runtime.
- Native pointers use pointer-sized types; VST 2 declarations and VST 3 vtables
  still need ABI execution tests on each supported architecture.
- Windows P/Invokes and named-memory bridge helpers exist upstream. Registration
  checks the OS before looking for Windows bridge executables; AudioNest rejects
  known-incompatible plugin architectures before native loading. The current
  upstream architecture reader recognizes PE files, not Mach-O binaries.
- macOS bundle resolution, Mach-O architecture detection, module entry/exit, and
  Cocoa plugin editor integration remain separate porting milestones. AnyCPU is
  **not** a claim that native macOS VST hosting already works.

`PluginCompatibilityTests` inspects actual output PE/CLR headers and exercises
both assembly loading and registry startup without loading a native plugin.
Keep Windows native-fixture tests and AOT smoke tests passing when updating this
copy, and run ARM64 CI before claiming execution support.

## Updating

Choose a reviewed upstream commit, export only the two library directories and
license, compare against this revision, and reapply the small project changes
above. Record the new revision and local changes here. Do not silently copy
upstream's moving default branch or automatically fetch sources during a build.
