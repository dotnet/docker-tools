# Examples

## How to run an example scenario

Build the [Tree](./Tree/manifest.json) scenario:

```pwsh
$env:IMAGEBUILDER_PREVIEW = 1
dotnet run --project src\ImageBuilder -- buildx src\ImageBuilder.Models.Examples\Tree\manifest.json --no-cache
```
