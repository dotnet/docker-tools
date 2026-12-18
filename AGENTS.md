# Repository guidance

This repository contains tooling for building and publishing container images.
The primary tool is ImageBuilder, a .NET CLI app that orchestrates container image builds.

## Project map

| Path | Purpose |
| --- | --- |
| `src/ImageBuilder/` | The ImageBuilder tool itself |
| `src/ImageBuilder.Models/` | Manifest and image metadata models |
| `src/ImageBuilder.Tests/` | General tests for ImageBuilder + Models + Common |
| `src/ImageBuilder.Updater/` | Automatically updates ImageBuilder in other consuming repos |
| `src/Infrastructure/Content/` | Source for shared infrastructure shipped in the next ImageBuilder |
| `eng/docker-tools/` | Shared infrastructure consumed by this repository |
| `eng/pipelines/` | This repo's Azure Pipelines definitions |

ImageBuilder commands implement `ICommand` and use `System.CommandLine`.
The manifest schema starts at `src/ImageBuilder.Models/Manifest/Manifest.cs`; generated image
metadata starts at `src/ImageBuilder/Models/Image/ImageArtifactDetails.cs`.

## Build and validation

- Build, test, and pack on Windows: `build.cmd`
- Build, test, and pack on Linux or macOS: `./build.sh`
- Format code: `.dotnet/dotnet format` (use `.dotnet/dotnet.exe` on Windows)
- Verify formatting without modifying files: `.dotnet/dotnet format --verify-no-changes`
- Run ImageBuilder locally after building: `.dotnet/dotnet run --project src/ImageBuilder -- --help` (use `.dotnet/dotnet.exe` on Windows).

See `src/README.md` for local ImageBuilder container-image build instructions.

## Repository invariants

- Make shared infrastructure changes in `src/Infrastructure/Content/`.
  They automatically flow to `eng/docker-tools/` through the ImageBuilder update process.
- Files under `eng/common/` come from [dotnet/arcade](https://github.com/dotnet/arcade).
  If you edit them here, they will be overwritten by automation.
- `publishConfig` is the source of truth for registry authentication.
  Registry service connections belong in `publishConfig.RegistryAuthentication`.
  Non-registry connections in pipelines may require using `additionalServiceConnections`.
- Jobs using `AzurePipelinesCredential` must include `reference-service-connections.yml` with only the connections they need.
  Templates supporting both Linux and Windows should accept and pass through a `dockerClientOS` parameter.

## Documentation

Update only the narrowest documentation affected by the change:

| Change | Documentation |
| --- | --- |
| Pipeline architecture, workflows, or capabilities | `eng/docker-tools/DEV-GUIDE.md` |
| ImageBuilder container-image build workflow | `src/README.md` |
| Manifest schema | `documentation/manifest-file.md` |
| Breaking change to shared infrastructure | `src/Infrastructure/Content/CHANGELOG.md` |
| Fundamental project or agent workflow | `AGENTS.md` |
