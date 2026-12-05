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
                    jobs.Add(new DiskJob { CsvPath = csv, DiskName = diskName, AssemblyPath = topAsm, UpdateExisting = false, YSplitMode = "top" });
                    jobs.Add(new DiskJob { CsvPath = csv, DiskName = diskName, AssemblyPath = botAsm, UpdateExisting = false, YSplitMode = "bottom" });
                    Log($"Disk '{diskName}': CSV={csv} -> new assemblies {topAsm} (y_mm > 0) and {botAsm} (y_mm <= 0)");
                }
                else
                {
                    string outAsm = Path.Combine(outDir, $"{diskName}_{DateTime.Now:yyyy-MM-dd}.SLDASM");
                    jobs.Add(new DiskJob { CsvPath = csv, DiskName = diskName, AssemblyPath = outAsm, UpdateExisting = false });
                    Log($"Disk '{diskName}': CSV={csv} -> new assembly {outAsm}");
                }
            }
            if (jobs.Count == 0) { Console.WriteLine("No CSV files were selected."); return; }
        }

        Log("Showing subassembly file dialog... (if this seems stuck, check for a hidden dialog window)");
        string subAssyPath = GetFile("Select Subassembly or Part to Pattern",
            "All SOLIDWORKS Files (*.sldasm;*.sldprt)|*.sldasm;*.sldprt|SOLIDWORKS Assembly (*.sldasm)|*.sldasm|SOLIDWORKS Part (*.sldprt)|*.sldprt");
        if (string.IsNullOrEmpty(subAssyPath)) return;
        Log($"Subassembly selected: {subAssyPath}");

        // 3. Ask how many rows to process per CSV (capped to the smallest CSV's row count).
        int minRows = int.MaxValue;
        foreach (var job in jobs)
        {
            int rows = CountCsvDataRows(job.CsvPath);
            if (rows < minRows) minRows = rows;
        }
        int maxRows = AskRowCount(minRows);
        if (maxRows < 0) return; // user closed the dialog

        // 4. Connect to SOLIDWORKS
        Log("Connecting to running SOLIDWORKS instance...");
        SldWorks swApp;
        try { swApp = (SldWorks)Marshal.GetActiveObject("SldWorks.Application"); }
        catch { Console.WriteLine("SOLIDWORKS must be running first."); return; }
        Log("Connected to SOLIDWORKS.");

        // 5. Pre-load subassembly or part silently to read configurations
        int docType = subAssyPath.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase) 
            ? (int)swDocumentTypes_e.swDocPART 
            : (int)swDocumentTypes_e.swDocASSEMBLY;

        int err = 0, warn = 0;
        Log($"Opening {subAssyPath} silently... (large assemblies can take a while; watch the SOLIDWORKS window for dialogs)");
        var subModel = swApp.OpenDoc6(subAssyPath, docType,
            (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref err, ref warn);
        Log($"OpenDoc6 returned. Error code: {err}, Warning code: {warn}");
        
        if (subModel == null)
        {
            Console.WriteLine($"Failed to open the component. Error code: {err}");
            return;
        }

        string[] availableConfigs = (string[])subModel.GetConfigurationNames();

        // 6. Resolve the assembly template once (used for all new assemblies).
        string template = ResolveAssemblyTemplate(swApp);
        if (template == null && jobs.Any(j => !j.UpdateExisting))
        {
            Console.WriteLine("Error: could not find any .asmdot assembly template.");
            Console.WriteLine("Fix in SOLIDWORKS: Tools > Options > System Options > Default Templates, and set the assembly template.");
            return;
        }

        // 7. Run every disk job.
        var completedJobs = new List<DiskJob>();
        foreach (var job in jobs)
        {
            Log($"=== Disk '{job.DiskName}' ({(job.UpdateExisting ? "update existing" : "new assembly")}) ===");
            bool ok = job.UpdateExisting
                ? RunUpdateJob(swApp, job, subAssyPath, availableConfigs, maxRows)
                : RunNewJob(swApp, job, subAssyPath, availableConfigs, template, maxRows);
            if (ok) completedJobs.Add(job);
            else Log($"Disk '{job.DiskName}' FAILED; continuing with remaining disks.");
        }

        // 8. In CSV mode, write a YAML config mapping each completed CSV to its new assembly.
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

    // Build a brand-new parent assembly from the CSV, then save it to job.AssemblyPath.
    static bool RunNewJob(SldWorks swApp, DiskJob job, string subAssyPath, string[] availableConfigs,
        string template, int maxRows)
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

        bool ok = PatternIntoAssembly(swApp, (AssemblyDoc)asmDoc, asmDoc, job, subAssyPath, availableConfigs, lines, maxRows);

        if (ok)
        {
            Log($"Saving new assembly as {job.AssemblyPath}...");
            int saveErr = 0, saveWarn = 0;
            asmDoc.Extension.SaveAs3(job.AssemblyPath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref saveErr, ref saveWarn);
            Log($"SaveAs3 returned. Error code: {saveErr}, Warning code: {saveWarn}");
            ok = saveErr == 0;
            if (!ok) Log($"Save failed with error code {saveErr}.");
        }

        // Close the new assembly document to keep SOLIDWORKS responsive across a batch.
        try { swApp.CloseDoc(asmDoc.GetTitle()); } catch { }
        return ok;
    }

    // Open the existing assembly mapped in the YAML config, delete its previously patterned
    // components, and rebuild the pattern from the CSV.
    static bool RunUpdateJob(SldWorks swApp, DiskJob job, string subAssyPath, string[] availableConfigs, int maxRows)
    {
        if (!File.Exists(job.AssemblyPath))
        {
            Log($"Error: mapped assembly does not exist: {job.AssemblyPath}");
            return false;
        }

        var lines = ReadCsv(job.CsvPath);
        if (lines == null) return false;

        int openErr = 0, openWarn = 0;
        Log($"Opening existing assembly {job.AssemblyPath}...");
        var asmDoc = (ModelDoc2)swApp.OpenDoc6(job.AssemblyPath, (int)swDocumentTypes_e.swDocASSEMBLY,
            (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref openErr, ref openWarn);
        Log($"OpenDoc6 returned. Error code: {openErr}, Warning code: {openWarn}");
        if (asmDoc == null)
        {
            Log($"Error: failed to open {job.AssemblyPath} (error code {openErr}).");
            return false;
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

        bool ok = PatternIntoAssembly(swApp, asm, asmDoc, job, subAssyPath, availableConfigs, lines, maxRows);

        if (ok)
        {
            Log($"Saving updated assembly {job.AssemblyPath}...");
            int saveErr = 0, saveWarn = 0;
            asmDoc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref saveErr, ref saveWarn);
            Log($"Save3 returned. Error code: {saveErr}, Warning code: {saveWarn}");
            ok = saveErr == 0;
            if (!ok) Log($"Save failed with error code {saveErr}.");
        }

        try { swApp.CloseDoc(asmDoc.GetTitle()); } catch { }
        return ok;
    }

    // Shared patterning core: inserts, names, transforms and fixes one component per CSV row.
    static bool PatternIntoAssembly(SldWorks swApp, AssemblyDoc asm, ModelDoc2 asmDoc, DiskJob job,
        string subAssyPath, string[] availableConfigs, string[] lines, int maxRows)
    {
        var headers = lines[0].Split(',').Select(h => h.Trim()).ToList();
        int C(string name) => headers.IndexOf(name); // Helper to get column index

        if (C("type_id") < 0 || C("Rx_deg") < 0 || C("x_mm") < 0 || C("row_id") < 0 || C("mod_index") < 0)
        {
            Log($"CSV is missing required headers (need type_id, Rx_deg, x_mm, row_id, mod_index): {job.CsvPath}");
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

                // Find matching configuration by checking if type_id is a substring
                string typeId = row[C("type_id")];
                string targetConfig = availableConfigs.FirstOrDefault(c => 
                    c.IndexOf(typeId, StringComparison.OrdinalIgnoreCase) >= 0) ?? availableConfigs[0];

                // Insert component
                var comp = asm.AddComponent5(subAssyPath, 
                    (int)swAddComponentConfigOptions_e.swAddComponentConfigOptions_CurrentSelectedConfig, 
                    "", true, targetConfig, 0, 0, 0);

                if (comp == null) continue;

                // Rename the component instance in the feature tree.
                // NOTE: the name must NOT end in "-<digits>" - SOLIDWORKS parses a
                // trailing dash-number as the instance suffix and strips it from the
                // base name (e.g. "..._M2-1" becomes "..._M2"). Hence "M{modIndex}".
                string rowId = row[C("row_id")];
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

    // Helper to open a single-file dialog, forced to appear on top of all other windows
    // (a console app has no owner window, so dialogs can otherwise hide behind
    // SOLIDWORKS / VS Code).
    static string GetFile(string title, string filter)
    {
        var paths = GetFiles(title, filter, multiselect: false);
        return paths != null && paths.Length > 0 ? paths[0] : null;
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
