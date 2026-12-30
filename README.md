# Deviant
<p align="center">
  <img
    src="https://github.com/user-attachments/assets/b6f4a03f-a6ba-4240-aafd-710982a67787"
    alt="Deviant header"
    width="1280"
  />
</p>

<p align="center">
    [WIP] Browse, preview, and export game assets from Quantic Dream's <i>Detroit: Become Human</i>
</p>

## Requirements

1. Windows (64-bit).
2. A legal copy of *Detroit: Become Human*

## Getting started
Since **Deviant** is in such an early and unstable state, normal releases will not be put out until the program is somewhat reliable. 
For now, you will have to build the program yourself, or download a build from [GitHub Actions](https://github.com/Detroit-Become-Human-Readable/Deviant/actions/workflows/ci.yml).

1. Download the Windows package from an [Actions run](https://github.com/Detroit-Become-Human-Readable/Deviant/actions/workflows/ci.yml) and extract the ZIP.
2. Run `Deviant.exe`.
3. Select your installation on Home, or open an archive index from Advanced.

The download includes the runtime and audio utilities. Keep the extracted files together, including the `tools` folder.

## Features

1. Browse archives and search or filter resources.
2. Play audio and export original files, WAV, or OGG.
3. Search strings, compare languages, and export JSON or CSV.
4. Preview textures and DDS images, inspect channels and mip levels, and export PNG or original files.
5. View supported scenes and models in 3D.
6. Follow resource references in a list or graph.
7. Inspect shaders, animation records, and raw data.
8. Save bookmarks, collections, aliases, and filters.
## Screenshots
<img width="2560" height="1388" alt="Main menu" src="https://github.com/user-attachments/assets/7608db12-c42d-4241-845c-52df1de94ed0" />
<img width="2560" height="1388" alt="Audio playback menu" src="https://github.com/user-attachments/assets/35bfe955-8bc6-4417-9fd3-121c4d34b3c6" />
<img width="2560" height="1388" alt="Scene viewer" src="https://github.com/user-attachments/assets/cdfb3aea-df2b-498a-b128-fdc1755685a2" />
<img width="2560" height="1388" alt="Flowchart viewer" src="https://github.com/user-attachments/assets/0d9b33ae-4500-4b7d-a8c9-04458f96b97d" />
<img width="2560" height="1388" alt="Bink Video playback" src="https://github.com/user-attachments/assets/1b4001dd-1752-4e15-a474-2a079230ff11" />
<img width="2560" height="1388" alt="Model viewer" src="https://github.com/user-attachments/assets/49cbd8e2-9469-4deb-9382-be94f6ec2323" />
<img width="2560" height="1388" alt="Text resource viewer" src="https://github.com/user-attachments/assets/f471e150-e515-47c8-bc35-5a16b5805718" />

*Interface subject to change*

## Using the app

Choose a section on Home or in Explorer. You can browse available results while indexing continues. Select an item to preview it or export it directly.

### Export queue

Open **Exports** to see jobs saved in your library. Add items from these views.

- In **Scenes**, open **Export**, choose selection, loaded scene or all regions next to **Add to queue**, then click it. The job saves the scope, placement, merge and visibility choices. All regions uses source visibility unless you include hidden items.
- In **Characters** or **Models**, choose a variant and detail level, then click **Queue FBX**. Use direct export for an imported pose.
- In **Textures**, choose **Queue original** for the stored binary resource. Use the image preview for converted images.
- In **Audio**, select clips or all matches, choose an output folder and format, then choose **Add to queue** in the review window.

**Run waiting** runs the current batch in order. You can hide the panel and keep browsing. **Pause** stops the active job and leaves later jobs waiting. After restarting, open the same archive revision and choose **Resume selected**. FBX writing restarts using available verified material data.

For queued audio, Deviant saves a receipt for each clip before publishing the file. On resume, it checks the source and output against the receipt, exports missing clips and marks verified files as recovered in the report. If a file changed, move it aside or choose a new destination.

Queued exports keep existing files. If a destination is occupied, select the failed job, choose **Change destination** and click **Run waiting**. Removing a job keeps its files.

For the full archive list, open Advanced:

1. Choose **Open index** or **Open folder**. A folder must contain exactly one index.
2. Filter by package, type, ID, or text.
3. Select resources, then choose **Export selected** or **Export all matching**.
4. Review the file count and size, then choose an output folder.

Existing files are kept unless you choose to replace them. Cancelling an export keeps completed files. The export report lists completed, failed, cancelled, and skipped files.

In Audio, press Space to play or pause and Left/Right to seek. Save alias edits when you're done.

Cache settings let you change the cache location, limit preview storage, and clear or rebuild cached data. Saved aliases stay in your library.

## Command Line

Pass an `.idx` file or a folder containing exactly one `.idx` file with `--input`.

```text
deviant list --input <index-or-directory> [filters] [--offset 0] [--limit 100] [--json]
deviant inspect --input <index-or-directory> [filters] [--ordinal <n[,n...]>] [--json]
deviant verify --input <index-or-directory> [--full-content] [--json]
deviant extract --input <index-or-directory> --output <directory> (--all | filters) [--ordinal <n[,n...]>] [--overwrite] [--json]
```

`--type`, `--id`, `--package`
Filter by a decimal or `0x` hexadecimal value.

`--search <text>`
Search catalog metadata and volume names.

`--ordinal <n[,n...]>`
Select records by their zero-based ordinal. You can repeat this option or separate values with commas.

`--all`
Extract every resource. Otherwise, provide at least one filter or ordinal.

`--overwrite`
Replace existing output files.

`--full-content`
Hash the index, referenced volumes, and present sidecars during verification.

`--cache <directory>`
Choose a cache location. The default is `%LOCALAPPDATA%/Deviant/cache`. Keep cache and export folders outside the archive source folder.

`--json`
Print machine-readable output.

`--cancel-after <milliseconds>`
Cancel after the given time. Ctrl+C also cancels an operation.

Exit codes are `0` for success, `1` for usage or source errors, `2` for partial or invalid results, and `130` for a cancelled export with a completed manifest.

## Building from source

Requires the .NET 10 SDK and Windows. The flowchart renderer also requires Node 24.24.0 and pnpm 11.25.0 to build from source; the shipped app uses the installed WebView2 Runtime (the native event list remains available without it).

```powershell
dotnet build Deviant.slnx -c Release
```

The build creates:

- `artifacts/Deviant/Deviant.exe`
- `artifacts/Deviant-win-x64.zip`
- `artifacts/Deviant-source.zip`

The first source build downloads and builds the audio utilities. Later builds reuse them. To compile without packaging, add `-p:GenerateDesktopArtifacts=false`.

To compile without packaging:

```powershell
dotnet build Deviant.slnx -c Release -p:GenerateDesktopArtifacts=false
```

To publish the CLI:

```powershell
./scripts/Publish-Cli.ps1
```

## AI Disclaimer

**Deviant** was developed with assistance from AI tools.

## Important note

This tool is not affiliated with Quantic Dream. We don't provide any of *Detroit: Become Human*'s assets, you must own a purchased copy of the game to use this tool properly.

<hr>

<p align="center">
  <img
    src="https://github.com/user-attachments/assets/992b242b-2b5c-405b-8af5-3354b98c0455"
    alt="Processing animation"
    width="256"
  />
</p>

<p align="center">
  <i><b>Designed by</b> Cyber<b>Life</b>, disassembled by <b>Deviants.</b></i>
</p>
