// PatternScript.cs
// ----------------
// Compilation produces a standalone executable that reads one or more pattern CSVs to generate
// customized patterns of a subassembly in SOLIDWORKS. For each row in a CSV, the tool inserts the
// subassembly, selects the correct configuration, applies rotations and translations, renames the
// instance in the Feature Tree, and fixes it in place.
//
// Code was initially generated 2026-11-18 by Joe Silber (LBNL) using Gemini Pro initially, and then debugging
// and feature completion using LBNL cborg-coder.
//
// Input modes (decided by what the user picks in the first file dialog):
//   * One or more pattern CSV files  -> each CSV builds a NEW assembly, and a YAML config file is
//     generated mapping each CSV to its new assembly for future "update" runs.
//   * A YAML config file             -> the config maps pattern CSVs to EXISTING assemblies; each
//     assembly is opened, its previously patterned components are deleted, and the pattern is
//     rebuilt from the CSV.
//
// Top/bottom split: One pattern CSV can populate two half-assemblies for a given disk.
//   "top" contains those rows with y_mm > 0
//   "bottom" contains rows with y_mm <= 0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

class Program
{
    // Number of rows offered by the "First N rows" quick-test button in the
    // startup dialog. Automatically capped to the CSV's actual row count.
    const int MaxRowsForTest = 10;

    // One disk to pattern: its CSV, the assembly to build into (new or existing), and its name.
    class DiskJob
    {
        public string CsvPath;
        public string DiskName;      // prefix of the CSV filename, e.g. "ED0"
        public string AssemblyPath;  // new assembly to create, or existing one to update
        public bool UpdateExisting;
        public string YSplitMode = "all";   // "all", "top" (y_mm > 0), or "bottom" (y_mm <= 0)
    }

    [STAThread] // Required for OpenFileDialog
    static void Main()
    {
        // 1. Prompt for input files. The filter accepts CSVs and YAML; the run mode is
        //    decided by the extension of what the user picks.
        Log("Showing input file dialog...");
        var inputPaths = GetFiles("Select Pattern CSV File(s), or a YAML Config File",
            "Pattern CSV or YAML Config (*.csv;*.yml;*.yaml)|*.csv;*.yml;*.yaml|CSV Files (*.csv)|*.csv|YAML Config (*.yml;*.yaml)|*.yml;*.yaml");
        if (inputPaths == null || inputPaths.Length == 0) return;
        Log($"Input file(s) selected: {string.Join("; ", inputPaths)}");
        SetLogFolder(Path.GetDirectoryName(inputPaths[0]));

        // 2. Decide the run mode from what was picked.
        List<DiskJob> jobs;
        if (inputPaths.Length == 1 && IsYaml(inputPaths[0]))
        {
            // YAML mode: config maps pattern CSVs to existing assemblies to update.
            jobs = ReadYamlConfig(inputPaths[0]);
            if (jobs == null || jobs.Count == 0)
            {
                Console.WriteLine("YAML config contained no usable pattern-file entries.");
                return;
            }
            Log($"YAML config mode: {jobs.Count} disk(s) to update.");
        }
        else
        {
            // CSV mode: each CSV builds a new assembly; a YAML config is generated for next time.
            // Ask whether to split each disk into top/bottom half assemblies at y = 0.
            bool split = AskSplitTopBottom();
            Log($"Top/bottom split requested: {split}");

            jobs = new List<DiskJob>();
            foreach (string csv in inputPaths.Where(p => !IsYaml(p)))
            {
                // Disk name comes from the CSV filename prefix, e.g. "ED0" in "ED0_modules_cad.csv".
                string diskName = Path.GetFileNameWithoutExtension(csv).Split('_')[0];
                string outDir = Path.GetDirectoryName(csv);
                if (split)
                {
                    string topAsm = Path.Combine(outDir, $"{diskName}_TOP_{DateTime.Now:yyyy-MM-dd}.SLDASM");
                    string botAsm = Path.Combine(outDir, $"{diskName}_BOT_{DateTime.Now:yyyy-MM-dd}.SLDASM");
                    jobs.Add(new DiskJob { CsvPath = csv, DiskName = diskName, AssemblyPath = null, UpdateExisting = false, YSplitMode = "top" });
                    jobs.Add(new DiskJob { CsvPath = csv, DiskName = diskName, AssemblyPath = null, UpdateExisting = false, YSplitMode = "bottom" });
                    Log($"Disk '{diskName}': CSV={csv} -> new unsaved assemblies (suggested names {topAsm} for y_mm > 0 and {botAsm} for y_mm <= 0)");
                }
                else
                {
                    string outAsm = Path.Combine(outDir, $"{diskName}_{DateTime.Now:yyyy-MM-dd}.SLDASM");
                    jobs.Add(new DiskJob { CsvPath = csv, DiskName = diskName, AssemblyPath = null, UpdateExisting = false });
                    Log($"Disk '{diskName}': CSV={csv} -> new unsaved assembly (suggested name {outAsm})");
                }
            }
            if (jobs.Count == 0) { Console.WriteLine("No CSV files were selected."); return; }
        }

        Log("Connecting to running SOLIDWORKS instance...");
        SldWorks swApp;
        try { swApp = (SldWorks)Marshal.GetActiveObject("SldWorks.Application"); }
        catch { Console.WriteLine("SOLIDWORKS must be running first."); return; }
        Log("Connected to SOLIDWORKS.");

        // 5. Pick the subassembly or part to pattern from the documents ALREADY OPEN in
        //    SOLIDWORKS. This avoids browsing the filesystem entirely, which matters
        //    because Windchill-managed workspace folders are not accessible to file
        //    dialogs. The user is expected to have the component open beforehand.
        Log("Listing documents open in SOLIDWORKS...");
        var openDocs = ListOpenDocs(swApp);
        if (openDocs.Count == 0)
        {
            Console.WriteLine("No part or assembly documents are open in SOLIDWORKS.");
            Console.WriteLine("Open the subassembly/part you want to pattern (and any assemblies to update), then re-run.");
            return;
        }
        foreach (var d in openDocs) Log($"Open doc: {d.Title}  ({(d.Path.Length > 0 ? d.Path : "not saved")})");

        var subDoc = PickOpenDoc("Select Subassembly or Part to Pattern (from open SOLIDWORKS documents)", openDocs);
        if (subDoc == null) return;
        if (string.IsNullOrEmpty(subDoc.Path))
        {
            Console.WriteLine($"'{subDoc.Title}' has never been saved, so it has no file path to insert from.");
            Console.WriteLine("Save it first (e.g. via Windchill), then re-run the tool.");
            return;
        }
        string subAssyPath = subDoc.Path;
        string subTitle = subDoc.Title;
        Log($"Subassembly selected: {subTitle} ({subAssyPath})");

        // Configurations are read directly from the in-memory document - no disk access.
        string[] availableConfigs = (string[])subDoc.Model.GetConfigurationNames();
        Log($"Configurations: {string.Join(", ", availableConfigs)}");

        // 6. Ask how many rows to process per CSV (capped to the smallest CSV's row count).
        int minRows = int.MaxValue;
        foreach (var job in jobs)
        {
            int rows = CountCsvDataRows(job.CsvPath);
            if (rows < minRows) minRows = rows;
        }
        int maxRows = AskRowCount(minRows);
        if (maxRows < 0) return; // user closed the dialog

        // 7. Resolve the assembly template once (used for all new assemblies).
        string template = ResolveAssemblyTemplate(swApp);
        if (template == null && jobs.Any(j => !j.UpdateExisting))
        {
            Console.WriteLine("Error: could not find any .asmdot assembly template.");
            Console.WriteLine("Fix in SOLIDWORKS: Tools > Options > System Options > Default Templates, and set the assembly template.");
            return;
        }

        // 8. Run every disk job.
        var completedJobs = new List<DiskJob>();
        foreach (var job in jobs)
        {
            Log($"=== Disk '{job.DiskName}' ({(job.UpdateExisting ? "update existing" : "new assembly")}) ===");
            bool ok = job.UpdateExisting
                ? RunUpdateJob(swApp, job, subAssyPath, subTitle, availableConfigs, maxRows)
                : RunNewJob(swApp, job, subAssyPath, subTitle, availableConfigs, template, maxRows);
            if (ok) completedJobs.Add(job);
            else Log($"Disk '{job.DiskName}' FAILED; continuing with remaining disks.");
        }

        // 9. In CSV mode, write a YAML config mapping each completed CSV to its assembly.
        //    New assemblies are left UNSAVED in SOLIDWORKS - the user saves them (e.g. via
        //    Windchill) - so the config records the suggested name instead of a real path.
        if (completedJobs.Any(j => !j.UpdateExisting))
        {
            string yamlPath = Path.Combine(Path.GetDirectoryName(completedJobs[0].CsvPath),
                $"pattern_config_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.yml");
            WriteYamlConfig(yamlPath, completedJobs.Where(j => !j.UpdateExisting).ToList());
        }

        Log("Pattern generation complete!");
    }

    // ------------------------------------------------------------------
    // Per-disk execution
    // ------------------------------------------------------------------

    // Build a brand-new parent assembly from the CSV. The new assembly is left open and
    // UNSAVED in SOLIDWORKS - the user saves it themselves (e.g. via Windchill).
    static bool RunNewJob(SldWorks swApp, DiskJob job, string subAssyPath, string subTitle,
        string[] availableConfigs, string template, int maxRows)
    {
        var lines = ReadCsv(job.CsvPath);
        if (lines == null) return false;

        Log("Creating new parent assembly document...");
        var asmDoc = (ModelDoc2)swApp.NewDocument(template, 0, 0, 0);
        Log("New assembly document created.");
        if (asmDoc == null)
        {
            Log($"Error: Failed to create a new assembly document from template '{template}'.");
            return false;
        }

        bool ok = PatternIntoAssembly(swApp, (AssemblyDoc)asmDoc, asmDoc, job, subAssyPath, subTitle, availableConfigs, lines, maxRows);

        // Record the in-memory title (e.g. "Assem2") so the generated YAML config maps
        // this CSV to the assembly that was actually created. The document is unsaved,
        // so it has no path yet - only this title identifies it.
        if (ok)
        {
            job.AssemblyPath = asmDoc.GetTitle();
            Log($"Generated assembly title: {job.AssemblyPath}");
        }

        // Deliberately NOT saved or closed here: the user saves the assembly via
        // SOLIDWORKS/Windchill, which also keeps it visible for inspection.
        return ok;
    }

    // Update the assembly mapped in the YAML config: delete its previously patterned
    // components, and rebuild the pattern from the CSV. If the assembly is already open
    // in SOLIDWORKS, the in-memory document is used (no disk access); otherwise it is
    // opened from disk.
    static bool RunUpdateJob(SldWorks swApp, DiskJob job, string subAssyPath, string subTitle,
        string[] availableConfigs, int maxRows)
    {
        var lines = ReadCsv(job.CsvPath);
        if (lines == null) return false;

        ModelDoc2 asmDoc = null;
        // Prefer an already-open document: match by path first, then by title (the YAML
        // may record the in-memory title of an assembly that was never saved to disk).
        var open = FindOpenDoc(swApp, job.AssemblyPath) ?? FindOpenDoc(swApp, null, job.AssemblyPath);
        if (open != null)
        {
            asmDoc = open.Model;
            Log($"Using already-open assembly '{open.Title}' for '{job.AssemblyPath}'.");
        }
        else
        {
            if (string.IsNullOrEmpty(job.AssemblyPath) || !File.Exists(job.AssemblyPath))
            {
                Log($"Error: mapped assembly does not exist and is not open in SOLIDWORKS: {job.AssemblyPath}");
                return false;
            }

            int openErr = 0, openWarn = 0;
            Log($"Opening existing assembly {job.AssemblyPath}...");
            asmDoc = swApp.OpenDoc6(job.AssemblyPath, (int)swDocumentTypes_e.swDocASSEMBLY,
                (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref openErr, ref openWarn);
            Log($"OpenDoc6 returned. Error code: {openErr}, Warning code: {openWarn}");
            if (asmDoc == null)
            {
                Log($"Error: failed to open {job.AssemblyPath} (error code {openErr}).");
                return false;
            }
        }

        // Delete every component whose name starts with this disk's name (i.e. previously
        // patterned instances like "ED0 B600 R4 M2"). Other components are left alone.
        var asm = (AssemblyDoc)asmDoc;
        int deleted = 0;
        var comps = (object[])asm.GetComponents(false);
        if (comps != null)
        {
            foreach (Component2 comp in comps)
            {
                string name = comp != null ? comp.Name2 : null;
                if (string.IsNullOrEmpty(name)) continue;
                // Name2 is "<feature name>-<instance>"; the feature name is what we set.
                string featName = name.Split('-')[0];
                if (!featName.StartsWith(job.DiskName + " ", StringComparison.OrdinalIgnoreCase)) continue;

                if (asmDoc.Extension.SelectByID2(name, "COMPONENT", 0, 0, 0, false, 0, null,
                        (int)swSelectOption_e.swSelectOptionDefault))
                {
                    asmDoc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Children);
                    deleted++;
                }
            }
        }
        Log($"Deleted {deleted} previously patterned component(s) from {job.AssemblyPath}.");

        bool ok = PatternIntoAssembly(swApp, asm, asmDoc, job, subAssyPath, subTitle, availableConfigs, lines, maxRows);

        if (ok)
        {
            Log($"Saving updated assembly {job.AssemblyPath}...");
            int saveErr = 0, saveWarn = 0;
            asmDoc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref saveErr, ref saveWarn);
            Log($"Save3 returned. Error code: {saveErr}, Warning code: {saveWarn}");
            ok = saveErr == 0;
            if (!ok) Log($"Save failed with error code {saveErr}.");
        }

        // Only close documents we opened ourselves; leave user-open documents alone.
        if (open == null) { try { swApp.CloseDoc(asmDoc.GetTitle()); } catch { } }
        return ok;
    }

    // Shared patterning core: inserts, names, transforms and fixes one component per CSV row.
    // subAssyPath is the path of the already-open source document; AddComponent5 reuses
    // the in-memory copy, so no disk read of the component happens here.
    static bool PatternIntoAssembly(SldWorks swApp, AssemblyDoc asm, ModelDoc2 asmDoc, DiskJob job,
        string subAssyPath, string subTitle, string[] availableConfigs, string[] lines, int maxRows)
    {
        var headers = lines[0].Split(',').Select(h => h.Trim()).ToList();
        int C(string name) => headers.IndexOf(name); // Helper to get column index

        if (C("type_id") < 0 || C("Rx_deg") < 0 || C("x_mm") < 0 || C("row_index") < 0 || C("mod_index") < 0)
        {
            Log($"CSV is missing required headers (need type_id, Rx_deg, x_mm, row_index, mod_index): {job.CsvPath}");
            return false;
        }

        var math = (MathUtility)swApp.GetMathUtility();

        // Top/bottom split: keep only the rows belonging to this job's half of the disk.
        // y_mm <= 0 goes to the bottom half, y_mm > 0 goes to the top half.
        int yCol = C("y_mm");
        if (job.YSplitMode != "all" && yCol >= 0)
        {
            var kept = new List<string> { lines[0] };
            for (int i = 1; i < lines.Length; i++)
            {
                double y = D(lines[i].Split(',')[yCol]);
                bool isTop = y > 0;
                if (job.YSplitMode == "top" && isTop) kept.Add(lines[i]);
                if (job.YSplitMode == "bottom" && !isTop) kept.Add(lines[i]);
            }
            Log($"y_split_mode '{job.YSplitMode}': {kept.Count - 1} of {lines.Length - 1} rows kept.");
            lines = kept.ToArray();
        }

        // 6. Process the CSV rows
        asmDoc.FeatureManager.EnableFeatureTree = false; // Pause tree updates for speed
        try
        {
            Log($"Processing {lines.Length - 1} CSV rows for disk '{job.DiskName}'...");
            int lastRow = lines.Length - 1;
            if (maxRows > 0 && maxRows < lastRow)
            {
                lastRow = maxRows;
                Log($"LIMIT: patterning only the first {maxRows} data rows.");
            }

            for (int i = 1; i <= lastRow; i++)
            {
                var row = lines[i].Split(',');
                Log($"Row {i}/{lastRow}: type_id={row[C("type_id")]}");

                // Find matching configuration by checking if type_id is a substring.
                // Configurations whose name is "<type_id><suffix>" where the suffix starts
                // with '_' are marked as "do not use" (e.g. "B600_alt", "B600_old") and are
                // skipped, so only the plain config (e.g. "B600") is selected.
                string typeId = row[C("type_id")].Trim();
                string targetConfig = availableConfigs.FirstOrDefault(c =>
                {
                    int pos = c.IndexOf(typeId, StringComparison.OrdinalIgnoreCase);
                    if (pos < 0) return false;
                    string rest = c.Substring(pos + typeId.Length);
                    return rest.Length == 0 || rest[0] != '_';
                }) ?? availableConfigs[0];

                // Insert component. AddComponent5 reuses the in-memory document when the
                // path is already open in SOLIDWORKS, so no disk read happens here.
                // (There is no AddComponent overload taking a ModelDoc2 in this interop
                // version, so an unsaved source document cannot be inserted - Main
                // already rejects that case with a clear message.)
                var comp = asm.AddComponent5(subAssyPath,
                    (int)swAddComponentConfigOptions_e.swAddComponentConfigOptions_CurrentSelectedConfig,
                    "", true, targetConfig, 0, 0, 0);

                if (comp == null) continue;

                // Rename the component instance in the feature tree.
                // NOTE: the name must NOT end in "-<digits>" - SOLIDWORKS parses a
                // trailing dash-number as the instance suffix and strips it from the
                // base name (e.g. "..._M2-1" becomes "..._M2"). Hence "M{modIndex}".
                string rowId = row[C("row_index")];
                string modIndex = row[C("mod_index")];
                string newName = $"{job.DiskName} {typeId} R{rowId} M{modIndex}";

                // Rename the component's feature in the tree directly (the component
                // feature's name IS the component name). Component2.Name2 is unreliable
                // on freshly inserted components, so we go through the feature.
                string actualName = comp.Name2;
                try
                {
                    Feature feat = (Feature)asmDoc.FirstFeature();
                    while (feat != null)
                    {
                        if (feat.Name == actualName) { feat.Name = newName; break; }
                        feat = (Feature)feat.GetNextFeature();
                    }
                    Log($"Row {i}: renamed '{actualName}' -> '{comp.Name2}'");
                }
                catch (Exception ex)
                {
                    Log($"Row {i}: rename failed: {ex.Message}");
                }

                // Parse and convert units (deg to rad, mm to m)
                double rx = D(row[C("Rx_deg")]) * Math.PI / 180.0;
                double ry = D(row[C("Ry_deg")]) * Math.PI / 180.0;
                double rz = D(row[C("Rz_deg")]) * Math.PI / 180.0;
                
                double tx = D(row[C("x_mm")]) / 1000.0;
                double ty = D(row[C("y_mm")]) / 1000.0;
                double tz = D(row[C("z_mm")]) / 1000.0;

                // Build 16-element transform array (Rotation first, then translation)
                double cx = Math.Cos(rx), sx = Math.Sin(rx);
                double cy = Math.Cos(ry), sy = Math.Sin(ry);
                double cz = Math.Cos(rz), sz = Math.Sin(rz);

                double[] matrix = new double[16] {
                    cz*cy, cz*sy*sx - sz*cx, cz*sy*cx + sz*sx,
                    sz*cy, sz*sy*sx + cz*cx, sz*sy*cx - cz*sx,
                    -sy,   cy*sx,            cy*cx,
                    tx, ty, tz,
                    1, 0, 0, 0
                };

                // Apply transform
                comp.Transform2 = (MathTransform)math.CreateTransform(matrix);

                // Select the component and fix it in place
                comp.Select4(false, null, false);
                asm.FixComponent();
            }
        }
        finally
        {
            // Always turn the feature tree back on, even if it crashes
            asmDoc.FeatureManager.EnableFeatureTree = true; 
        }

        Log("Rebuilding assembly...");
        asmDoc.EditRebuild3();

        // Set the view to shaded (no edges)
        Log("Setting view mode to shaded...");
        try
        {
            // Direct compile-time call: with EmbedInteropTypes the compiler embeds
            // any interop member referenced in source, which is more reliable than
            // dynamic/reflection dispatch on SOLIDWORKS COM objects (which produced
            // misleading DISP_E_BADINDEX errors and no-op property getters).
            asmDoc.ViewDisplayShaded();
            Log("View mode set to shaded.");
        }
        catch (Exception ex)
        {
            Log($"Could not set shaded view mode: {ex.Message}");
        }

        // Zoom to fit
        Log("Zoom to fit...");
        try
        {
            var activeDoc = (ModelDoc2)swApp.ActiveDoc;
            if (activeDoc != null)
            {
                activeDoc.ViewZoomtofit2();
                Log("Zoom to fit done.");
            }
        }
        catch (Exception ex)
        {
            Log($"Could not zoom to fit: {ex.Message}");
        }

        return true;
    }

    // ------------------------------------------------------------------
    // Open-document helpers (avoid filesystem access for Windchill-managed files)
    // ------------------------------------------------------------------

    class OpenDocInfo
    {
        public ModelDoc2 Model;
        public string Title;   // e.g. "B600_module.SLDASM" - what the user sees
        public string Path;    // full path, or "" for never-saved documents
    }

    // List all part/assembly documents currently open in the SOLIDWORKS session.
    static List<OpenDocInfo> ListOpenDocs(SldWorks swApp)
    {
        var result = new List<OpenDocInfo>();
        var docs = (object[])swApp.GetDocuments();
        if (docs == null) return result;
        foreach (ModelDoc2 doc in docs)
        {
            if (doc == null) continue;
            int type = doc.GetType();
            if (type != (int)swDocumentTypes_e.swDocPART && type != (int)swDocumentTypes_e.swDocASSEMBLY) continue;
            result.Add(new OpenDocInfo { Model = doc, Title = doc.GetTitle(), Path = doc.GetPathName() ?? "" });
        }
        return result;
    }

    // Find an open document by path (case-insensitive) or, when path is null/empty,
    // by title. Returns null if not found.
    static OpenDocInfo FindOpenDoc(SldWorks swApp, string path, string title = null)
    {
        var docs = ListOpenDocs(swApp);
        if (!string.IsNullOrEmpty(path))
        {
            return docs.FirstOrDefault(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrEmpty(title))
        {
            return docs.FirstOrDefault(d => string.Equals(d.Title, title, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    // Dialog listing the open documents so the user can pick the one to pattern.
    static OpenDocInfo PickOpenDoc(string prompt, List<OpenDocInfo> docs)
    {
        OpenDocInfo chosen = null;

        using (var dlg = new Form
        {
            Text = "Pattern Tool",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true,
            MinimizeBox = false,
            MaximizeBox = false,
            ClientSize = new System.Drawing.Size(560, 260)
        })
        {
            var label = new Label
            {
                Text = prompt,
                AutoSize = true,
                Location = new System.Drawing.Point(15, 12)
            };

            var list = new ListBox
            {
                Location = new System.Drawing.Point(15, 38),
                Size = new System.Drawing.Size(530, 160),
                IntegralHeight = false
            };
            foreach (var d in docs)
            {
                string entry = d.Title + (d.Path.Length > 0 ? $"   [{d.Path}]" : "   [unsaved]");
                list.Items.Add(entry);
            }
            if (list.Items.Count > 0) list.SelectedIndex = 0;

            var okButton = new Button
            {
                Text = "OK",
                DialogResult = DialogResult.OK,
                Location = new System.Drawing.Point(360, 210),
                Size = new System.Drawing.Size(85, 30)
            };
            var cancelButton = new Button
            {
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                Location = new System.Drawing.Point(455, 210),
                Size = new System.Drawing.Size(85, 30)
            };

            okButton.Click += (s, e) => { chosen = list.SelectedIndex >= 0 ? docs[list.SelectedIndex] : null; dlg.Close(); };
            list.DoubleClick += (s, e) => { chosen = list.SelectedIndex >= 0 ? docs[list.SelectedIndex] : null; dlg.Close(); };
            dlg.AcceptButton = okButton;
            dlg.CancelButton = cancelButton;

            dlg.Controls.Add(label);
            dlg.Controls.Add(list);
            dlg.Controls.Add(okButton);
            dlg.Controls.Add(cancelButton);

            if (dlg.ShowDialog() != DialogResult.OK) return null;
        }
        return chosen;
    }

    // ------------------------------------------------------------------
    // YAML config file
    // ------------------------------------------------------------------

    static bool IsYaml(string path) =>
        path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase);

    // Minimal YAML reader for the config format this tool writes:
    //
    //   disks:
    //     - pattern: ED0_modules_cad.csv
    //       assembly: ED0_2026-12-04.SLDASM
    //     - pattern: ED1_modules_cad.csv
    //       assembly: ED1_TOP_2026-12-04.SLDASM
    //       y_split_mode: top
    //     - pattern: ED1_modules_cad.csv
    //       assembly: ED1_BOT_2026-12-04.SLDASM
    //       y_split_mode: bottom
    //
    // Paths are resolved relative to the config file's folder when not absolute.
    // y_split_mode is optional per entry: "all" (default), "top" (y_mm > 0), or
    // "bottom" (y_mm <= 0). Only "- pattern:" / "- assembly:" style entries are
    // understood; comments (#) and blank lines are ignored. Returns null if the file
    // can't be read.
    static List<DiskJob> ReadYamlConfig(string yamlPath)
    {
        string[] lines;
        try { lines = File.ReadAllLines(yamlPath); }
        catch (Exception ex) { Console.WriteLine($"Could not read YAML config: {ex.Message}"); return null; }

        string baseDir = Path.GetDirectoryName(Path.GetFullPath(yamlPath));
        var jobs = new List<DiskJob>();
        string currentPattern = null;
        string currentSplit = "all";

        foreach (var raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;

            int colon = line.IndexOf(':');
            if (colon < 0) continue;
            string key = line.Substring(0, colon).Trim();
            string value = line.Substring(colon + 1).Trim().Trim('"', '\'');

            if (key == "pattern")
            {
                currentPattern = ResolvePath(baseDir, value);
                currentSplit = "all";
            }
            else if (key == "y_split_mode" && currentPattern != null)
            {
                currentSplit = NormalizeSplitMode(value);
            }
            else if (key == "assembly" && currentPattern != null)
            {
                string diskName = Path.GetFileNameWithoutExtension(currentPattern).Split('_')[0];
                jobs.Add(new DiskJob
                {
                    CsvPath = currentPattern,
                    DiskName = diskName,
                    AssemblyPath = ResolvePath(baseDir, value),
                    UpdateExisting = true,
                    YSplitMode = currentSplit
                });
                currentPattern = null;
                currentSplit = "all";
            }
        }
        return jobs;
    }

    static string NormalizeSplitMode(string value)
    {
        string v = (value ?? "").Trim().ToLowerInvariant();
        if (v == "top" || v == "bottom") return v;
        if (v != "" && v != "all") Log($"Unrecognized y_split_mode '{value}' - using 'all'.");
        return "all";
    }

    static string ResolvePath(string baseDir, string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(baseDir, path));
    }

    static void WriteYamlConfig(string yamlPath, List<DiskJob> jobs)
    {
        var sw = new StringWriter();
        sw.WriteLine("# Pattern tool config: maps each pattern CSV to the assembly it built.");
        sw.WriteLine("# Re-pick this file in the tool to UPDATE these existing assemblies instead of making new ones.");
        sw.WriteLine("# New assemblies are left unsaved by the tool, so 'assembly:' holds the in-memory title");
        sw.WriteLine("# (e.g. Assem2). After you save an assembly (e.g. via Windchill), replace the title with");
        sw.WriteLine("# the saved file's path or name so update mode can find it on disk.");
        sw.WriteLine("disks:");
        foreach (var job in jobs)
        {
            sw.WriteLine($"  - pattern: {Path.GetFileName(job.CsvPath)}");
            sw.WriteLine($"    assembly: {Path.GetFileName(job.AssemblyPath)}");
            if (job.YSplitMode != "all")
                sw.WriteLine($"    y_split_mode: {job.YSplitMode}");
        }
        try
        {
            File.WriteAllText(yamlPath, sw.ToString());
            Log($"YAML config written: {yamlPath}");
        }
        catch (Exception ex)
        {
            Log($"Could not write YAML config: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    static string[] ReadCsv(string csvPath)
    {
        try
        {
            var lines = File.ReadAllLines(csvPath).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
            Log($"CSV read OK: {csvPath} ({lines.Length} lines including header).");
            return lines;
        }
        catch (Exception ex)
        {
            Log($"Could not read CSV {csvPath}: {ex.Message}");
            return null;
        }
    }

    static int CountCsvDataRows(string csvPath)
    {
        try { return File.ReadAllLines(csvPath).Count(l => !string.IsNullOrWhiteSpace(l)) - 1; }
        catch { return 0; }
    }

    static string ResolveAssemblyTemplate(SldWorks swApp)
    {
        string template = swApp.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateAssembly);
        Log($"Default assembly template preference: '{template}'");

        if (string.IsNullOrEmpty(template) || !File.Exists(template))
        {
            // Fallback: search the configured document template locations for an .asmdot file
            Log("Default template is empty or the file does not exist - searching template folders for an .asmdot file...");
            string templatesFolder = swApp.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swFileLocationsDocumentTemplates);
            Log($"Document templates folder preference: '{templatesFolder}'");

            template = null;
            if (!string.IsNullOrEmpty(templatesFolder))
            {
                foreach (string folder in templatesFolder.Split(';'))
                {
                    if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder.Trim())) continue;
                    var hits = Directory.EnumerateFiles(folder.Trim(), "*.asmdot", SearchOption.AllDirectories).ToList();
                    if (hits.Count > 0) { template = hits[0]; break; }
                }
            }
        }
        return template;
    }

    // Timestamped progress logging so hangs can be pinpointed to a specific call.
    // Also writes every line to pattern_run_log_<timestamp>.txt in the CSV's folder
    // (once known; earlier lines are buffered and flushed there afterwards).
    static readonly System.Collections.Generic.List<string> _logBuffer = new System.Collections.Generic.List<string>();
    static string _logFilePath = null;

    static void SetLogFolder(string folder)
    {
        _logFilePath = Path.Combine(folder,
            $"pattern_run_log_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
        if (_logBuffer.Count > 0)
        {
            File.AppendAllLines(_logFilePath, _logBuffer);
            _logBuffer.Clear();
        }
    }

    static void Log(string msg)
    {
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {msg}";
        Console.WriteLine(line);
        Console.Out.Flush();
        if (_logFilePath != null)
        {
            try { File.AppendAllText(_logFilePath, line + System.Environment.NewLine); }
            catch { /* never let logging break the run */ }
        }
        else
        {
            _logBuffer.Add(line);
        }
    }

    // Startup dialog: choose to process all CSV rows or just the first 10 (for quick tests).    // Returns 0 for all rows, the test-row count for the test run, or -1 if the user
    // closed/cancelled. totalRows is the number of data rows in the CSV, so the test
    // button can adapt if the file has fewer than 10 rows.
    static int AskRowCount(int totalRows)
    {
        int testCount = Math.Min(MaxRowsForTest, totalRows);
        int choice = -1;

        using (var dlg = new Form
        {
            Text = "Pattern Tool",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true,
            MinimizeBox = false,
            MaximizeBox = false,
            ClientSize = new System.Drawing.Size(320, 90)
        })
        {
            var label = new Label
            {
                Text = "How many CSV rows should be patterned (per disk)?",
                AutoSize = true,
                Location = new System.Drawing.Point(20, 15)
            };

            var allButton = new Button
            {
                Text = "All rows",
                DialogResult = DialogResult.Yes,
                Location = new System.Drawing.Point(20, 45),
                Size = new System.Drawing.Size(130, 30)
            };

            var testButton = new Button
            {
                Text = $"First {testCount} rows",
                DialogResult = DialogResult.No,
                Location = new System.Drawing.Point(165, 45),
                Size = new System.Drawing.Size(130, 30)
            };

            allButton.Click += (s, e) => { choice = 0; dlg.Close(); };
            testButton.Click += (s, e) => { choice = testCount; dlg.Close(); };

            dlg.Controls.Add(label);
            dlg.Controls.Add(allButton);
            dlg.Controls.Add(testButton);
            dlg.FormClosed += (s, e) => { if (choice < 0) choice = -1; };

            dlg.ShowDialog();
        }
        return choice;
    }

    // Dialog asking whether each pattern CSV should be split into top/bottom half
    // assemblies at y = 0 (y_mm <= 0 -> bottom, y_mm > 0 -> top).
    // Returns true for split, false for whole assemblies, and false if cancelled
    // (treated as "no split"; the user can just close the app if that's wrong).
    static bool AskSplitTopBottom()
    {
        bool split = false;

        using (var dlg = new Form
        {
            Text = "Pattern Tool",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true,
            MinimizeBox = false,
            MaximizeBox = false,
            ClientSize = new System.Drawing.Size(420, 120)
        })
        {
            var label = new Label
            {
                Text = "Split each disk into top/bottom half assemblies?\n(y_mm <= 0 -> bottom, y_mm > 0 -> top)",
                AutoSize = true,
                Location = new System.Drawing.Point(20, 15)
            };

            var splitButton = new Button
            {
                Text = "Split top/bottom",
                Location = new System.Drawing.Point(20, 60),
                Size = new System.Drawing.Size(180, 30)
            };

            var wholeButton = new Button
            {
                Text = "Whole assemblies",
                Location = new System.Drawing.Point(220, 60),
                Size = new System.Drawing.Size(180, 30)
            };

            splitButton.Click += (s, e) => { split = true; dlg.Close(); };
            wholeButton.Click += (s, e) => { split = false; dlg.Close(); };

            dlg.Controls.Add(label);
            dlg.Controls.Add(splitButton);
            dlg.Controls.Add(wholeButton);

            dlg.ShowDialog();
        }
        return split;
    }

    // Multi-select variant of GetFile.
    static string[] GetFiles(string title, string filter, bool multiselect = true)
    {
        using (var owner = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0 })
        using (var ofd = new OpenFileDialog { Title = title, Filter = filter, Multiselect = multiselect })
        {
            owner.Show();
            owner.Focus();
            var result = ofd.ShowDialog(owner);
            owner.Close();
            return result == DialogResult.OK ? ofd.FileNames : null;
        }
    }

    // Helper to safely parse strings to doubles regardless of region settings
    static double D(string val) => double.Parse(val.Trim(), CultureInfo.InvariantCulture);
}
