# Habilis Terminal plugins

Plugins built against the Habilis Terminal plugin SDK, as an outside developer would build them: this folder has its
own solution, build settings and package versions, and takes the SDK only as the `HabilisTerminal.Plugins.Sdk` NuGet
package from a local feed. Nothing here references the app's code. Design: `docs/plugins.md`.

| Plugin | Folder | Id | Prefix | Issue |
|---|---|---|---|---|
| SQS queues | `Habilis.Aws.Sqs` | `aws.sqs` | `sqs:` | #48 |
| Parameter Store | `Habilis.Aws.Ssm` | `aws.ssm` | `ssm:` | #448 |
| SageMaker training jobs | `Habilis.Aws.SageMaker` | `aws.sagemaker` | `sm:` | #47 |
| S3 browser | `Habilis.Aws.S3` | `aws.s3` | `s3:` | #46 |
| Demo (in-memory sample, no network) | `Habilis.Samples.Demo` | `samples.demo` | `demo:` | #49 |
| GPU monitor (local NVIDIA GPUs, SageMaker jobs) | `Habilis.Gpu` | `gpu.monitor` | `gpu:`, `gpu:sm` | #70 |
| Task Manager Details (local Windows processes) | `Habilis.TaskManager` | `task.manager` | `tasks:` | #182 |
| Network: computers and shared folders | `Habilis.Network` | `windows.network` | `net:` | #496 |
| FTP and SFTP servers as folders | `Habilis.Ftp` | `net.ftp` | `ftp:`, `sftp:`, `ftps:`, `ftpes:` | #499 |
| Archives as folders, on 7-Zip | `Habilis.Archives` | `habi.archives` | none: opens files | #51, #149 |
| File format sample | `Habilis.Samples.FileFormat` | `samples.fileformat` | none: opens `.habibundle` | #151 |

`Habilis.Aws.Common` holds what the AWS plugins share: profiles and credentials, regions, plain-language errors.

## Build

```
pwsh tools/plugins/Build-Plugins.ps1
```

It packs the SDK into `artifacts/nuget`, restores the plugins into `artifacts/packages`, builds and tests them, and
publishes each into `artifacts/plugins/<id>/` with its `plugin.json`. These plugins are standard: a release
copies them into the `plugins` folder next to `habi.exe` (issue #58). Install another plugin by copying its folder into
`%LOCALAPPDATA%\VoronkovLabs\HabilisTerminal\plugins\` (or the `plugins` folder next to a portable `habi.exe`).
`tools/ui/New-TestCopy.ps1` makes a test copy with archives, demo, GPU and Task Manager; `-WithPlugins` adds the AWS ones.

## Writing a plugin

The guide is [`docs/plugins.md`](../docs/plugins.md): a quick start, the rules, recipes. `tools/plugins/New-Plugin.ps1` makes a project, and `tools/plugins/habi-plugin.ps1` loads it into a running app ([`docs/plugin-api.md`](../docs/plugin-api.md)). In short:

1. A class library targeting `net10.0`, referencing `HabilisTerminal.Plugins.Sdk` with
   `PrivateAssets="all" ExcludeAssets="runtime"` (the host provides the SDK at run time).
2. One public class derived from `Plugin`; a provider class implementing `IPanelProvider` and the optional operation
   interfaces it supports.
3. A `plugin.json` next to the assembly: id, name, version, assembly file name, SDK version.
4. All UI through `IPluginHost.Dialogs`; settings through `IPluginHost.Settings` (never secrets); user-facing errors
   as `PluginException`.

`Habilis.Samples.Demo` shows every panel feature in one file; `Habilis.Samples.FileFormat` is a whole file format that opens as a folder.
