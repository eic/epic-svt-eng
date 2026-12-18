# DiskInsertTool

`DiskInsertTool` is a Windows/.NET Framework application that drives a running
SOLIDWORKS session through its COM API. It provides a WinForms geometry-builder GUI
and command-line modes.

As of this writing (2026-12-17), its purpose is to programmatically recreate
the EC-1016-7741 partial-disk prototype insert as a new multibody part, including
finishing features and single-body export configurations. The idea is that future
versions could then extend into programmitcally generating larger and more complex
versions of the model but with the same geometric features.

The tool also contains inspection and experimental commands used while developing
the geometry and edge-selection logic.

## Current status

The GUI supports progressive construction through step 0 and 13 ordered geometry
stage buttons, plus **Run all steps**. The `build` command runs the same complete pipeline
from scratch. The `cad_file_handling_after_build` setting controls whether a part
produced by Run All or `build` is saved and whether it remains open.

The current geometry targets the partial-disk prototype. Several dimensions,
positions, body counts, and feature scopes remain specific to that design.

## Requirements

- Windows with SOLIDWORKS running before the tool is launched. If it is not running,
  a warning dialog asks the user to start SOLIDWORKS and relaunch DiskInsertTool.
- Code was developed and tested on Solidworks 2024.
- .NET Framework 4.8, x64.
- A .NET SDK capable of building the project.
- SOLIDWORKS interop assemblies at the paths specified in
  [DiskInsertTool.csproj](DiskInsertTool.csproj). The default paths are under
  `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\api\redist`.
- `YamlDotNet` 16.3.0, restored through NuGet.

Build the Release executable from this directory:

```powershell
dotnet build -c Release
```

The executable is located in `bin/Release/net48`. Both development and executable
runs use the project-level [default_config.yaml](default_config.yaml) by default;
no separate runtime copy is created.

## Geometry-builder GUI

Launch the GUI with `gui`, or run the executable without arguments:

```powershell
.\bin\Release\net48\DiskInsertTool.exe gui
```

The window contains step 0 followed by the 13 geometry stage buttons in pipeline
order, with a configuration area to the right of each button. Existing YAML dimensions are editable for the
corrugation, ring outer radius, inlet features, and finishing features; other rows
are placeholders for future stage-specific settings. GUI edits apply to the current
session and do not rewrite the YAML values. A green check mark appears beside each
step after it completes successfully.

**Load YAML...** opens a file picker for an alternate configuration and updates the
GUI fields. **Save config snapshot** writes the current GUI configuration to the
`configs` folder as `disk_insert_run_log_<timestamp>_config<N>.yaml`, using the run
log's timestamp and incrementing N for each snapshot in the session. Header comments
record both the run-start timestamp and the individual snapshot-save timestamp.

- **Run all steps** runs the complete sequence, increments the build counter,
  and applies the configured CAD-file and screenshot behavior. A drop-down selects
  **Create new part** or one of the currently open SOLIDWORKS parts. The list refreshes
  automatically whenever the drop-down opens.
- **Step 0** creates a new part and makes it the GUI's current part.
- **Stages 1–13** operate on the GUI's current part. If none exists, they use the
  active SOLIDWORKS part, allowing work on a prepared or previously saved part.
- Individual stage buttons do not save, close, or increment the build counter.
  Run each stage only when its prerequisite geometry is present.
- The Run All section includes the **CAD file after build** drop-down and independent
  **Save isometric screenshot** checkbox. A horizontal divider separates it from the
  **Step-by-step build** section.

## Main build command

```powershell
.\bin\Release\net48\DiskInsertTool.exe build
```

An alternate parameter file can be supplied with `--params`:

```powershell
.\bin\Release\net48\DiskInsertTool.exe build --params .\path\to\default_config.yaml
```

The build creates a new unsaved part in the running SOLIDWORKS session and performs
these operations in order:

1. Create one corrugated profile and thin-extrude it.
2. Pattern the corrugated sheet along Y.
3. Revolve the annular ring.
4. Subtract the corrugated sheet from the ring to create arc bodies.
5. Keep the bodies associated with the prototype insert.
6. Trim those bodies to the prototype Y band.
7. Shell the bodies, including the required through-shell variants.
8. Apply the position-dependent X trims for positions 11, 12, and 13.
9. Add the bottom and top joining plates, producing four joined bodies.
10. Name and color the bodies `TOP-R`, `TOP-L`, `BOT-R`, and `BOT-L`.
11. Add inlet bosses, inlet holes, and joining-plate clearance holes.
12. Add channel finishing fillets and glue-joint chamfers, or their diagnostic
    sketches when visualization is enabled.
13. Create derived configurations named `TOP-R`, `TOP-L`, `BOT-R`, and `BOT-L`.
    Each configuration keeps one body for export; `Default` retains all four.

Rebuild errors are checked after the major stages. Body information and feature
selection details are written to the run log.

At the end of a build, `cad_file_handling_after_build` controls the generated CAD
document:

- `save_close`: save the SLDPRT, then close the document.
- `discard`: close the document without saving the SLDPRT.
- `save_open`: save the SLDPRT and leave the document open.
- `keep_open_nosave`: leave the document open without saving the SLDPRT.

The independent `save_screenshot_after_build` boolean controls whether an isometric
JPG is saved after each build. It applies to every CAD-file handling mode, including
`discard` and `keep_open_nosave`.

The build counter is incremented before the geometry build and saved in the selected
YAML file.

## Parameters

[default_config.yaml](default_config.yaml) contains lengths in millimeters and RGB
colors as 8-bit values.

Currently connected to geometry generation:

- `ring_outer_radius`
- `corrugation_height`
- `corrugation_pitch`
- `corrugation_fillet_radius`
- `thin_wall_out` and `thin_wall_in`
- `external_fillet_radius` and `internal_fillet_radius`
- `glue_joint_chamfer_length_x` and `glue_joint_chamfer_height_y`
- `inlet_boss_outer_diameter` and `inlet_clearance_hole_diameter`
- `inlet_hole_diameters_by_position`, linearly interpolated between adjacent
  position definitions
- `top_body_rgb` and `bottom_body_rgb`

Loaded, validated, and logged, but **not yet used to drive geometry**:

- `module_length_x`
- `module_min_width_y` and `module_max_width_y`
- `module_offset_x` and `module_offset_y`

Many other dimensions are currently defined in `InsertGeometry` or directly in the
feature-construction methods in [VariantBuilder.cs](VariantBuilder.cs). These include
the corrugation pitch and height, ring inner radius, Y-band limits, shell thickness,
position trims, joining-plate profiles, and inlet coordinates.

Generated sketch segments are fixed after creation. YAML and GUI dimensions drive
the generated coordinates directly; the tool does not add sketch dimensions.
New parts use millimeters with three decimal places.

The annular ring thickness is derived automatically as
`corrugation_height + thin_wall_out + thin_wall_in`. For example, a height of 7 mm
and wall thicknesses of 0.4 and 0.1 mm produce a 7.5 mm ring.

### Development controls

- `should_only_visualize_finishing_fillets`: when `true`, create hidden 3D sketches
  showing the channel-fillet selection stages instead of creating fillets.
- `should_only_visualize_glue_joint_chamfers`: when `true`, create hidden diagnostic
  sketches instead of actual chamfers.
- `should_use_preexisting_test_file_for_finishing_fillets_selection` and
  `should_use_preexisting_test_file_for_glue_joint_chamfers_selection`: allow the
  corresponding standalone finishing command to open a prepared test part.
- `ready_to_test_fillets_path` and `ready_to_test_chamfers_path`: paths to those
  prepared parts, relative to the project directory unless absolute.
- `proto_edges_mode`: enables additional prototype-specific internal-fillet edges.
- `proto_internal_y_values`, `proto_internal_bodies`, and `proto_y_tolerance_mm`:
  control those additional edge selections.
- `build_count`: counter included in generated filenames.
- `cad_file_handling_after_build`: `save_close`, `discard`, `save_open`, or
  `keep_open_nosave`, as described above.
- `save_screenshot_after_build`: `true` to save an isometric JPG after each build;
  `false` to skip screenshot export.

The default YAML currently creates both actual finishing fillets and glue-joint
chamfers.

## Standalone finishing commands

These commands operate on the active SOLIDWORKS document, or open the configured
prepared part when its corresponding option is enabled.

```powershell
.\bin\Release\net48\DiskInsertTool.exe highlight
.\bin\Release\net48\DiskInsertTool.exe chamfer-visualize
```

- `highlight` runs the channel-fillet edge classifier. Depending on the YAML setting,
  it creates fillets or hidden sketches for the successive selection stages.
- `chamfer-visualize` selects glue-joint edges from planar YZ trim faces. Depending
  on the YAML setting, it creates chamfers or hidden diagnostic sketches.

These commands do not automatically save or close the active part.
Prepared example parts are in
[partial_disk_proto_manually_built_examples](partial_disk_proto_manually_built_examples).

## Reference inspection and experiments

Inspection commands require `--open` with a reference SLDPRT path. The reference is
opened read-only and closed without saving at the end of the run.

```powershell
.\bin\Release\net48\DiskInsertTool.exe dump --open .\path\to\reference.SLDPRT
.\bin\Release\net48\DiskInsertTool.exe trace --open .\path\to\reference.SLDPRT
.\bin\Release\net48\DiskInsertTool.exe testcut --open .\path\to\reference.SLDPRT
.\bin\Release\net48\DiskInsertTool.exe testfillet --open .\path\to\reference.SLDPRT
```

- `dump` logs configurations, equations, bodies, feature definitions, sketches,
  dimensions, and rebuild errors.
- `trace` rolls through the feature tree and reports intermediate bodies. Optional
  environment variables are `DISK_TRACE_ONLY`, `DISK_TRACE_BEFORE`,
  `DISK_TRACE_FACES`, and `DISK_TRACE_EDGES`.
- `testcut` and `testfillet` are development experiments that modify only the
  temporary in-memory reference document.
- `testblockfillet` is a separate experiment that creates and closes a simple new
  part; it does not require `--open`.

## Source layout

- [Program.cs](Program.cs): command-line and GUI startup, reference inspection,
  generated file export, and small API experiments.
- [BuildForm.cs](BuildForm.cs): progressive-build window, stage configuration fields,
  and GUI execution state.
- [BuildStages.cs](BuildStages.cs): ordered stage definitions and shared stage dispatch.
- [VariantBuilder.cs](VariantBuilder.cs): geometry stages, body operations,
  finishing-edge selection, inlet features, and export configurations.
- [Params.cs](Params.cs): YAML loading, validation, interpolation, snapshots, and
  build-counter persistence.
- [SwSession.cs](SwSession.cs): SOLIDWORKS connection and reusable inspection helpers.
- [Log.cs](Log.cs): timestamped console and file logging.
- [inspect_interop.ps1](inspect_interop.ps1): development helper for inspecting COM
  interop APIs.

## Generated output

Runtime output is written below `bin/Release/net48`:

- `logs/disk_insert_run_log_*.txt`: timestamped run logs.
- `configs/disk_insert_run_log_*_config<N>.yaml`: GUI configuration snapshots.
- `renders/*_try<build>.jpg`: isometric build screenshots.
- `generated_parts/*_try<build>.SLDPRT`: generated parts.

These output directories are excluded from version control. There is no automated
geometry test suite; current verification relies on rebuild checks, logged body and
feature information, generated files, and visual inspection in SOLIDWORKS.
