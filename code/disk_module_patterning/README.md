# SOLIDWORKS CSV Pattern Tool

A standalone executable that reads a spreadsheet to generate a customized pattern of a subassembly in SOLIDWORKS. For each row in the CSV, the tool inserts the subassembly, selects the correct configuration, applies rotations and translations, renames the instance in the Feature Tree, and fixes it in place.

## Background
Code was initially generated 2026-11-18 by Joe Silber (LBNL) using Gemini Pro initially, and then debugging and feature completion using LBNL cborg-coder.

Initial intended usage is for patterning ePIC SVT Disk Modules per tiling patterns provided by Ernst Sichtermann (LBNL).

## Prerequisites
* **SOLIDWORKS** must be open and running on your machine before launching the tool.
* **.NET SDK** (only needed if you are compiling from source).

## Input CSV Format
The tool looks for specific column headers to map the data (column order does not matter). The required headers are:
* `type_id`: A string that matches (or is a substring of) the target configuration name in the subassembly.
* `Rx_deg`, `Ry_deg`, `Rz_deg`: Rotations in degrees.
* `x_mm`, `y_mm`, `z_mm`: Translations in millimeters.
* `row_index`, `mod_index`: Used to generate the Feature Tree name for the instance (e.g., `ED0 B600 R4 M2`).

The disk name in the Feature Tree name comes from the CSV filename prefix — whatever comes before the first underscore (e.g. `ED0` in `ED0_modules_cad.csv`).

*Note: Any additional columns in your CSV (like `face_id`) will be safely ignored.*

## Support for "extra" configurations in Solidworks subcomponents
It can be convenient to have "extra" configurations of the subcomponent in Solidworks, which are similarly identified by `type_id` but which are ignored by the patterning code. For this we have a special underscore case. It will skip any Solidworks configuration where in the configuration name, `type_id` is immediately followed by an underscore (`_`) character. E.g. if you have something like the following configurations:

* `B600: Narrow, 6-RSU, Outward, Left-handed`
* `B600_1: detailed, FPCs trimmed`
* `B600_2: detailed, FPCs untrimmed`

Then when searching for the config with `type_id` of `B600`, the first one would be the one that gets patterned, whereas the second two would be skipped by the patterning tool.

## Usage
1. Ensure SOLIDWORKS is running, and **open the subassembly or part you want to pattern** in SOLIDWORKS (this avoids browsing the filesystem, which matters because Windchill-managed workspace folders are not accessible to file dialogs).
2. Run the compiled `.exe`.
3. A file dialog will prompt you to select your input file(s). You can pick:
   * **One or more pattern CSV files** (multi-select) — each CSV builds a **new** assembly, and a YAML config file is generated mapping each CSV to the assembly it built.
   * **A YAML config file** — the config maps pattern CSVs to **existing** assemblies; each assembly is updated (preferably already open in SOLIDWORKS): its previously patterned components are deleted, and the pattern is rebuilt from the CSV.
4. A dialog lists the documents **already open in SOLIDWORKS** — pick the subassembly or part to pattern from that list (no file browsing).
5. A dialog will ask how many rows to process: **All rows**, or **First 10 rows** (quick test; the count is capped to the CSV's actual row count). This applies per disk.
6. The tool will automatically create (or update) the assemblies, process the CSVs, and build the patterns.
7. **New assemblies are left open and unsaved in SOLIDWORKS** — you save them yourself (e.g. via Windchill). The generated YAML config records a suggested name; update the `assembly:` entries after you save.

### Component naming
Each instance is renamed in the Feature Tree to `<disk_name> <type_id> R<row_index> M<mod_index>` (e.g. `ED0 B600 R4 M2`), where `<disk_name>` is the prefix of the CSV filename. (SOLIDWORKS appends its own `<1>`, `<2>`... instance suffix, which cannot be changed.) Note the name deliberately avoids a trailing dash-number (e.g. `M2-1`), because SOLIDWORKS would interpret that as the instance suffix and strip it. (This doesn't change the file name of the component.)

### YAML config file
When you pick one or more CSVs, the tool writes a `pattern_config_<date>_<time>.yml` next to them:

```yaml
# Pattern tool config: maps each pattern CSV to the assembly it built.
# Re-pick this file in the tool to UPDATE these existing assemblies instead of making new ones.
# New assemblies are left unsaved by the tool - save them (e.g. via Windchill) and
# update the 'assembly:' names below to match where you actually saved them.
disks:
  - pattern: ED0_modules_cad.csv
    assembly: ED0_2026-12-04.SLDASM
  - pattern: ED1_modules_cad.csv
    assembly: ED1_2026-12-04.SLDASM
```

Paths are resolved relative to the config file's folder when not absolute. You can hand-edit this file (e.g. to point at different assemblies); only `pattern:` / `assembly:` entries are read, and `#` comment lines are ignored. The `assembly:` values are used exactly as written — any names you enter there override the tool's `<disk>_<date>.SLDASM` naming convention.

### Top/bottom split
When picking CSV files, a dialog asks whether to split each disk into top/bottom half assemblies at y = 0.

The convention is that rows with `y_mm <= 0` go to the bottom half, whereas rows with `y_mm > 0` go to the top.

If split mode is chosen, a given pattern CSV populates **both** half assemblies: `ED0_TOP_<date>.SLDASM` gets the rows with `y_mm > 0`, and `ED0_BOT_<date>.SLDASM` gets the rows with `y_mm <= 0`. The generated YAML config records the split per entry with `y_split_mode: top` / `y_split_mode: bottom` (entries without it, or with `all`, pattern the whole disk). As above, the `assembly:` names in a hand-edited YAML file override this convention.

### Logging
Every run writes a timestamped log file `pattern_run_log_<date>_<time>.txt` into the same folder as the selected CSV file, containing the same output shown in the console.

### Known limitations
* The default assembly template preference in SOLIDWORKS must be valid; if it is missing, the tool falls back to searching the configured template folders for an `.asmdot` file.
* The subassembly/part to pattern must be **open in SOLIDWORKS** and **saved** (it needs a file path to insert from). Unsaved documents are rejected with a message.
* The view is set to shaded at the end of the run.

## Example files
A set of example / test files are provided [here](./examples).

| File | Description |
| ---- | ----------- |
| EC-1016-8228_DISK_MODULE_YYYY-MM-DD.SLDASM | Disk module subassembly which is to be patterned. |
| EC-1016-XXXX.SLDPRT | Several parts which are subcomponents of the example Disk Module assembly. |
| ED1_modules_cad_2026-11-11.csv | Pattern file, specifying locations, orientations, configurations, and ids. |
| pattern_run_log_2026-11-18_19-34-49.txt | Output log file from a test run I did. |
| Assem1 - example output.SLDASM | Output patterned assembly generated by a test run I did. |

## Compiling
If you were not provided a working `.exe` or need to recompile for some reason, do as follows. (Alternately you can run in the VS Code debugger, see below.)

1. You must have the [.NET SDK](https://dotnet.microsoft.com/download) installed on your system to compile the code.

2. Go to this repo folder in your terminal where the `.cs` and `.csproj` files live.

3. Do this: `dotnet build -c Release`

It will generate a `.exe` that you can run whenever you need it.

As of 2026-11-18, I was doing the compilation in VS Code, using .NET version 11.0. 

## Debugging
I installed the **C# Dev Kit** extension, which gives VS Code debugging support. Make sure SOLIDWORKS is already running in the background before you start, because your code immediately tries to connect to it and will exit if it is closed. Then, go to `Patternscript.cs` and press F5 on your keyboard or click the Run and Debug icon on the left sidebar and start the debugger.

## To-Do

- [ ] Possibly: single option box that shows files chosen, prefixes, etc.
- [ ] Possibly: handle case where you pattern such that `x_mm`, `y_mm`, `z_mm` correspond to a different reference point in the subcomponent than its origin. Probably by providing the script with the name of the alternate point.
- [ ] Main FPC patterning... current thoughts
  - basically 3 different kinds
  - 3x bridge fpc positions, 2x bridge fpc positions, 1x
  - the 1x kinds can have lots of configs, practically, as they are at edge and probably kosher to have copper traces from material standpoint
  - the 2x and 3x kinds we want to minimize configs, as they are aluminum
  - need to figure out how to specify and pattern these variants in CAD
  - can we do this programatically?
  - can the edge fpcs (the 1x) have loops in space to reduce # of configs?
  
- [x] Name disk in Feature Tree like "ED1" etc using file prefix.
  - 2026-11-23 mtg -- agreed, yes do this
  - stop carrying numeric disk index in CAD file
- [x] Resolve the `x_id` vs `mod_index` vs `Pos` question for identifying modules along a given row.
  - 2026-11-23 mtg -- generally make these like `B600 R4 M2` and use `mod_index`
  - rows go from top of disk (max +Y --> 0) to bottom (min -Y)
  - module numbers go from (min -X --> 0) to max +X
  - ignore `x_id`, which has something to do with IP
- [x] Support multiple input pattern files for multiple disks in one batch.
- [x] Have each pattern file able to make/update a separate assembly (or option to have separate or single assembly).
  - 2026-11-23 mtg -- make tool support updating existing set of disk assembly files
  - make a "map" or "config" file where user can enter one time the names of the SLDASM files that match up to names of pattern files
  - maybe config file includes search dirs for these files so we don't have to do file picker, though it's not too important
  - prob just YAML format, easy on my eyes
  - when in mode of making new set of assemblies, the tool also makes a new config file for your future use
  - "option" box in UI should prob preview what's about to happen (file matchups vs new asm, num of rows to process...)
  - if easier this UI could just be in the terminal, and ask yes/no whether to proceed (similarly number of rows to process could have terminal args "all" / "head" / some number)
- [x] Split disk assemblies into different top/bottom half assemblies.
  - 2026-11-23 chat -- we will assume y <= 0 goes to bottom half, y > 0 goes to top half.
  - config file must respect this `y_split_mode`, prob with some structured info like "top", "bottom", or "all"

