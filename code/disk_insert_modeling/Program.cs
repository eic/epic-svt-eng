// Program.cs
// ----------
// Entry point for DiskInsertTool. Connects to the running SOLIDWORKS session,
// loads module_params.yaml, and runs the requested mode.
//
// Geometry operations act on in-memory documents. Reference parts are opened
// read-only for each inspection run and closed without saving. YAML settings
// control CAD-file handling and screenshot export after each build.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace DiskInsertTool
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            try { return Run(args); }
            catch (Exception ex)
            {
                Log.Error(ex.Message);
                Log.Info(ex.ToString());
                return 1;
            }
        }

        static int Run(string[] args)
        {
            string mode = args.Length > 0 && !args[0].StartsWith("--") ? args[0].ToLowerInvariant() : "dump";
            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string projectDirectory = Path.GetFullPath(Path.Combine(exeDir, "..", "..", ".."));
            string yamlPath = Arg(args, "--params") ?? Path.Combine(projectDirectory, "module_params.yaml");

            Log.SetFolder(Path.Combine(exeDir, "logs"));
            Log.Info($"DiskInsertTool mode={mode} params='{yamlPath}'");

            var prm = ModuleParams.Load(yamlPath);
            Log.Info("Module parameters: " + prm);

            var sw = SwSession.Connect();
            Log.Info($"Connected to SOLIDWORKS {sw.App.RevisionNumber()}");

            // build: recreate the insert geometry from scratch in a NEW unsaved part.
            if (mode == "build")
            {
                            ModelDoc2 newPart = null;
                            string newPartTitle = null;
                            try
                            {
                                newPart = VariantBuilder.NewPart(sw.App);
                                newPartTitle = newPart.GetTitle();
                                int buildNumber = prm.NextBuildCount();
                                prm.SaveBuildCount(yamlPath);
                                Log.Info($"New part '{newPartTitle}' created (build {buildNumber}).");

                                var builder = new VariantBuilder(sw.App, newPart);
                                builder.BuildCore(new InsertGeometry
                                {
                                    BendRadius = prm.CorrugationFilletRadius,
                                    ExternalFilletRadius = prm.ExternalFilletRadius,
                                    InternalFilletRadius = prm.InternalFilletRadius,
                                    GlueJointChamferLengthX = prm.GlueJointChamferLengthX,
                                    GlueJointChamferHeightY = prm.GlueJointChamferHeightY,
                                    InletBossOuterDiameter = prm.InletBossOuterDiameter,
                                    InletClearanceHoleDiameter = prm.InletClearanceHoleDiameter,
                                    TopBodyRgb = prm.TopBodyRgb,
                                    BottomBodyRgb = prm.BottomBodyRgb,
                                    InletHoleDiameterAt = prm.InletHoleDiameterAt
                                }, prm);
                                // BuildCore applies the validated finishing and
                                // glue-joint pipelines exactly once.
                                Log.Info($"Build {buildNumber} complete; cad_file_handling_after_build={prm.CadFileHandlingAfterBuild}, " +
                                         $"save_screenshot_after_build={prm.SaveScreenshotAfterBuild}.");
                                return 0;
                            }
                            finally
                            {
                                if (newPartTitle != null)
                                {
                                    if (prm.SaveScreenshotAfterBuild)
                                    {
                                        try { SaveIsometricJpg(newPart, exeDir, prm.BuildCount); }
                                        catch (Exception ex) { Log.Error($"Could not save isometric screenshot: {ex.Message}"); }
                                    }

                                    bool shouldSave = prm.CadFileHandlingAfterBuild == "save_close" ||
                                                      prm.CadFileHandlingAfterBuild == "save_open";
                                    if (shouldSave)
                                    {
                                        try { SaveGeneratedPart(newPart, exeDir, prm.BuildCount); }
                                        catch (Exception ex) { Log.Error($"Could not save generated part: {ex.Message}"); }
                                    }

                                    bool shouldClose = prm.CadFileHandlingAfterBuild == "save_close" ||
                                                       prm.CadFileHandlingAfterBuild == "discard";
                                    if (shouldClose)
                                    {
                                        try
                                        {
                                            // SaveAs2 can rename the in-memory document to the exported
                                            // SLDPRT filename. Close the current title, not just PartN.
                                            string currentTitle = newPart.GetTitle();
                                            sw.App.CloseDoc(currentTitle);
                                            Log.Info(prm.CadFileHandlingAfterBuild == "discard"
                                                ? $"Closed generated part '{currentTitle}' without saving."
                                                : $"Closed generated part '{currentTitle}' after saving.");
                                        }
                                        catch (Exception ex) { Log.Error($"Could not close generated part '{newPartTitle}': {ex.Message}"); }
                                    }
                                    else Log.Info(shouldSave
                                        ? $"Generated part '{newPart.GetTitle()}' saved and left open."
                                        : $"Generated part '{newPart.GetTitle()}' left open without saving.");
                                }
                            }
            }

            if (mode == "testblockfillet")
                        {
                            TestBlockFillet(sw.App);
                            return 0;
                        }

            if (mode == "chamfer-visualize")
            {
                string testPath = prm.ReadyToTestChamfersPath;
                if (!Path.IsPathRooted(testPath))
                {
                    testPath = Path.Combine(projectDirectory, testPath.Replace('/', Path.DirectorySeparatorChar));
                }
                testPath = Path.GetFullPath(testPath);
                var active = (ModelDoc2)sw.App.ActiveDoc;
                if (prm.ShouldUsePreexistingTestFileForGlueJointChamfersSelection &&
                    (active == null || !active.GetTitle().Equals("ready-to-test-chamfers.SLDPRT", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!File.Exists(testPath)) { Log.Error($"Chamfer test file not found: {testPath}"); return 2; }
                    int openError = 0, openWarning = 0;
                    Log.Info($"Opening chamfer test file: {testPath}");
                    active = (ModelDoc2)sw.App.OpenDoc6(testPath, (int)swDocumentTypes_e.swDocPART,
                        (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref openError, ref openWarning);
                    if (active == null) { Log.Error($"Could not open chamfer test file; err={openError} warn={openWarning}"); return 2; }
                }
                int activateError = 0;
                sw.App.ActivateDoc3(active.GetTitle(), false,
                    (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateError);
                new VariantBuilder(sw.App, active).ProcessGlueJointChamferEdges(prm);
                return 0;
            }

            // highlight: run the YAML-controlled channel finishing-fillet mode.
            // Open the prepared test document automatically when requested.
            if (mode == "highlight")
            {
                var active = (ModelDoc2)sw.App.ActiveDoc;
                if (prm.ShouldUsePreexistingTestFileForFinishingFilletsSelection &&
                    (active == null || !active.GetTitle().Equals("ready-to-test-fillets.SLDPRT", StringComparison.OrdinalIgnoreCase)))
                {
                    string testPath = prm.ReadyToTestFilletsPath;
                    if (!Path.IsPathRooted(testPath))
                    {
                        testPath = Path.Combine(projectDirectory, testPath.Replace('/', Path.DirectorySeparatorChar));
                    }
                    testPath = Path.GetFullPath(testPath);
                    if (!File.Exists(testPath))
                    {
                        Log.Error($"Prepared finishing test file not found: {testPath}");
                        return 2;
                    }
                    Log.Info($"Opening prepared finishing test file: {testPath}");
                    int openError = 0, openWarning = 0;
                    active = (ModelDoc2)sw.App.OpenDoc6(testPath, (int)swDocumentTypes_e.swDocPART,
                        (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref openError, ref openWarning);
                    if (active == null)
                    {
                        Log.Error($"Could not open prepared finishing test file; err={openError} warn={openWarning}");
                        return 2;
                    }
                    int activateError = 0;
                    sw.App.ActivateDoc3(active.GetTitle(), false,
                        (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateError);
                }
                if (active == null) { Log.Error("No active document in SOLIDWORKS."); return 2; }
                Log.Info($"Channel finishing visualizeOnly={prm.ShouldOnlyVisualizeFinishingFillets}, " +
                         $"usePreexistingTestFile={prm.ShouldUsePreexistingTestFileForFinishingFilletsSelection}, document='{active.GetTitle()}'.");
                var rebuildErrors = SwSession.FeaturesWithErrors(active);
                Log.Info($"Pre-finishing rebuild errors: {(rebuildErrors.Count == 0 ? "none" : string.Join("; ", rebuildErrors))}");
                active.EditRebuild3();
                new VariantBuilder(sw.App, active).ProcessChannelFilletEdges(prm);
                return 0;
            }

                        // --open <path>: open a fresh read-only reference for this inspection run.
            string openPath = Arg(args, "--open");
                        if (openPath == null)
                        {
                            Log.Error("Inspection modes require --open <reference SLDPRT> so the reference is fresh.");
                            return 2;
                        }

                        ModelDoc2 reference = null;
                        string referenceTitle = null;
                        try
            {
                            Log.Info($"Opening fresh read-only reference: {openPath}");
                int err = 0, warn = 0;
                            reference = (ModelDoc2)sw.App.OpenDoc6(openPath, (int)swDocumentTypes_e.swDocPART,
                    (int)(swOpenDocOptions_e.swOpenDocOptions_ReadOnly | swOpenDocOptions_e.swOpenDocOptions_Silent),
                    "", ref err, ref warn);
                            if (reference == null) { Log.Error($"OpenDoc6 failed, err={err} warn={warn}"); return 4; }
                            referenceTitle = reference.GetTitle();
                            int activateError = 0;
                            sw.App.ActivateDoc3(referenceTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateError);
                            Log.Info($"Using fresh reference '{referenceTitle}'.");

                            switch (mode)
                            {
                                case "dump":
                                    Dump(reference);
                                    return 0;
                                case "trace":
                                    Trace(reference);
                                    return 0;
                                case "testcut":
                                    TestCut(reference);
                                    return 0;
                                                                case "testfillet":
                                                                    TestFillet(reference);
                                                                    return 0;
                                default:
                                    Log.Error($"Unknown mode '{mode}'.");
                                    return 3;
                            }
                        }
                        finally
            {
                            if (referenceTitle != null)
                            {
                                try { sw.App.CloseDoc(referenceTitle); Log.Info("Fresh reference closed without saving."); }
                                catch (Exception ex) { Log.Error($"Could not close reference '{referenceTitle}': {ex.Message}"); }
                            }
            }
        }

        static void Dump(ModelDoc2 model)
        {
            Log.Info("=== Configurations ===");
            string active = SwSession.ActiveConfigName(model);
            foreach (var c in SwSession.GetConfigNames(model))
                Log.Info($"  {c}{(c == active ? "   (active)" : "")}");

            Log.Info("=== Equations / global variables ===");
            foreach (var e in SwSession.GetEquations(model)) Log.Info("  " + e);

            Log.Info("=== Solid bodies ===");
            foreach (var b in SwSession.DescribeBodies(model)) Log.Info(b);

            Log.Info("=== Feature tree (name | type | suppressed) with dimensions in mm/deg ===");
            var skipTypes = new HashSet<string> { "CommentsFolder", "FavoriteFolder", "HistoryFolder", "SelectionSetFolder",
                "SensorFolder", "DocsFolder", "DetailCabinet", "NotesAreaFtrFolder", "InkMarkupFolder", "SurfaceBodyFolder",
                "SolidBodyFolder", "EnvFolder", "AmbientLight", "DirectionLight", "EqnFolder", "MaterialFolder" };
            var seenSketches = new HashSet<string>();
            foreach (var f in SwSession.TopLevelFeatures(model))
            {
                string type = f.GetTypeName2();
                if (skipTypes.Contains(type)) continue;
                bool sup = false; try { sup = f.IsSuppressed(); } catch { }
                Log.Info($"  {f.Name} | {type}{(sup ? " | SUPPRESSED" : "")}");
                foreach (var line in SwSession.DescribeFeatureData(f)) Log.Info(line);
                if (type == "ProfileFeature" && seenSketches.Add(f.Name))
                    foreach (var line in SwSession.DescribeSketch(f)) Log.Info(line);
                var dd = (DisplayDimension)f.GetFirstDisplayDimension();
                while (dd != null)
                {
                    var dim = (Dimension)dd.GetDimension2(0);
                    if (dim != null)
                    {
                        bool ang = dim.GetType() == (int)swDimensionParamType_e.swDimensionParamTypeDoubleAngular;
                        double v = ang ? dim.SystemValue * 180 / Math.PI : dim.SystemValue * 1000;
                        Log.Info($"      {dim.FullName.Split('@')[0]}@{dim.FullName.Split('@')[1]} = {v:0.####}{(ang ? " deg" : " mm")}");
                    }
                    dd = (DisplayDimension)f.GetNextDisplayDimension(dd);
                }
            }

            Log.Info("=== Features with rebuild errors ===");
            var bad = SwSession.FeaturesWithErrors(model);
            if (bad.Count == 0) Log.Info("  none");
            foreach (var b in bad) Log.Info("  " + b);
        }

        // Roll back through the reference part one feature at a time and report the
        // solid bodies after each, so we know the exact intermediate state to reproduce.
        static void Trace(ModelDoc2 model)
        {
            var feats = SwSession.TopLevelFeatures(model)
                .Where(f => f.GetTypeName2() != "ProfileFeature" && f.GetTypeName2() != "RefPlane" &&
                            f.GetTypeName2() != "FtrFolder" && f.GetTypeName2() != "OriginProfileFeature" &&
                            f.GetTypeName2() != "RefAxis")
                .ToList();
            var fm = model.FeatureManager;
            string only = System.Environment.GetEnvironmentVariable("DISK_TRACE_ONLY");
                        var wanted = (only ?? "").Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            foreach (var f in feats)
            {
                            if (wanted.Count > 0 && !wanted.Any(w => string.Equals(w, f.Name, StringComparison.OrdinalIgnoreCase))) continue;
                bool sup = false; try { sup = f.IsSuppressed(); } catch { }
                if (sup) continue;
                bool before = System.Environment.GetEnvironmentVariable("DISK_TRACE_BEFORE") == "1";
                var rollbackPosition = before
                    ? swMoveRollbackBarTo_e.swMoveRollbackBarToBeforeFeature
                    : swMoveRollbackBarTo_e.swMoveRollbackBarToAfterFeature;
                if (!fm.EditRollback((int)rollbackPosition, f.Name))
                { Log.Info($"  rollback to '{f.Name}' failed"); continue; }
                Log.Info($"--- {(before ? "before" : "after")} {f.Name} ---");
                                foreach (var line in SwSession.DescribeFeatureData(f)) Log.Info(line);
                                                if (System.Environment.GetEnvironmentVariable("DISK_TRACE_FACES") == "1")
                                                    foreach (var line in SwSession.DescribeBodyFaces(model)) Log.Info(line);
                                                if (System.Environment.GetEnvironmentVariable("DISK_TRACE_EDGES") == "1")
                                                    foreach (var line in SwSession.DescribeBodyEdges(model)) Log.Info(line);
                foreach (var b in SwSession.DescribeBodies(model)) Log.Info(b);
            }
            fm.EditRollback((int)swMoveRollbackBarTo_e.swMoveRollbackBarToEnd, "");
        }

        static void SaveGeneratedPart(ModelDoc2 model, string exeDir, int buildNumber)
                {
                    string folder = Path.Combine(exeDir, "generated_parts");
                    Directory.CreateDirectory(folder);
                    string file = Path.Combine(folder,
                        $"{DateTime.Now:yyyyMMdd_HHmmss}_try{buildNumber}.SLDPRT");
                    int errors = 0, warnings = 0;
                    bool saved = model.Extension.SaveAs2(
                        file,
                        (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                        (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                        null, "", false, ref errors, ref warnings);
                    if (!saved || !File.Exists(file))
                        throw new InvalidOperationException($"SLDPRT export failed (errors={errors}, warnings={warnings}).");
                    Log.Info($"Generated part saved: {file}");
                }

                static void SaveIsometricJpg(ModelDoc2 model, string exeDir, int buildNumber)
                {
                    string folder = Path.Combine(exeDir, "renders");
                    Directory.CreateDirectory(folder);
                    string file = Path.Combine(folder,
                        $"{DateTime.Now:yyyyMMdd_HHmmss}_try{buildNumber}.jpg");

                    model.ShowNamedView2("", (int)swStandardViews_e.swIsometricView);
                    model.ViewZoomtofit2();
                    int errors = 0, warnings = 0;
                    bool saved = model.Extension.SaveAs2(
                        file,
                        (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                        (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                        null, "", false, ref errors, ref warnings);
                    if (!saved || !File.Exists(file))
                        throw new InvalidOperationException($"JPG export failed (errors={errors}, warnings={warnings}).");
                    Log.Info($"Isometric screenshot: {file}");
                }

                static void TestCut(ModelDoc2 model)
                        {
                            string rollback = System.Environment.GetEnvironmentVariable("DISK_TESTCUT_AFTER");
                            if (!string.IsNullOrEmpty(rollback))
                                model.FeatureManager.EditRollback((int)swMoveRollbackBarTo_e.swMoveRollbackBarToAfterFeature, rollback);
                            var ext = model.Extension;
                            model.ClearSelection2(true);
                            if (!ext.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0))
                                throw new InvalidOperationException("Front Plane selection failed.");
                            var sm = model.SketchManager;
                            sm.InsertSketch(true);
                            sm.AddToDB = true;
                            sm.CreateCornerRectangle(-0.361, 0, 0, 0.361, 0.5, 0);
                            sm.AddToDB = false;
                            sm.InsertSketch(true);
                            model.ClearSelection2(true);
                            var sketches = SwSession.TopLevelFeatures(model).Where(f => f.GetTypeName2() == "ProfileFeature").ToList();
                            var sk = sketches.Last();
                            Log.Info($"Test sketch: {sk.Name}; config={model.ConfigurationManager.ActiveConfiguration.Name}; bodies={((object[])((PartDoc)model).GetBodies2((int)swBodyType_e.swSolidBody, false)).Length}");
                            model.ClearSelection2(true);
                            if (!sk.Select2(false, 0))
                                throw new InvalidOperationException("Sketch selection failed.");
                            var f = model.FeatureManager.FeatureCut4(
                                false, false, false,
                                (int)swEndConditions_e.swEndCondThroughAllBoth, (int)swEndConditions_e.swEndCondThroughAll,
                                0, 0, false, false, false, false, 0, 0,
                                false, false, false, false,
                                false, false, true, false, false, false,
                                (int)swStartConditions_e.swStartSketchPlane, 0, false, false);
                            Log.Info("Test cut returned: " + (f == null ? "null" : f.Name));
                            model.ClearSelection2(true);
                        }

                        static void TestFillet(ModelDoc2 model)
                                {
                                    var body = ((object[])((PartDoc)model).GetBodies2((int)swBodyType_e.swSolidBody, false))
                                        .Cast<Body2>().FirstOrDefault();
                                    if (body == null) throw new InvalidOperationException("Reference body not found.");
                                    var edge = ((object[])body.GetEdges()).Cast<Edge>().FirstOrDefault(e =>
                                    {
                                        var p0 = ((Vertex)e.GetStartVertex()).GetPoint();
                                        var p1 = ((Vertex)e.GetEndVertex()).GetPoint();
                                        return Math.Abs(p0[2] * 1000 + 0.2) < 0.01 && Math.Abs(p1[2] * 1000 + 0.2) < 0.01;
                                    });
                                    if (edge == null) throw new InvalidOperationException("Reference edge not found.");
                                    model.ClearSelection2(true);
                                    ((Entity)edge).Select4(true, null);
                                    double[] radii = { 0.0005 };
            double[] setbacks = { 0.0 };
            double[] pointRadii = { 0.0005 };
                                                var f = model.FeatureManager.IFeatureFillet(0, 0.0005, 0, 0, 1,
                                                    ref radii[0], 0, ref setbacks[0], 0, ref pointRadii[0]);
                                    Log.Info("Reference fillet returned: " + (f == null ? "null" : f.Name));
                                    model.ClearSelection2(true);
                                }

                                static void TestBlockFillet(SldWorks app)
                                        {
                                            var doc = VariantBuilder.NewPart(app);
                                            string title = doc.GetTitle();
                                            try
                                            {
                                                doc.ClearSelection2(true);
                                                doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
                                                var sm = doc.SketchManager;
                                                sm.InsertSketch(true);
                                                sm.AddToDB = true;
                                                sm.CreateCornerRectangle(-0.01, -0.01, 0, 0.01, 0.01, 0);
                                                sm.AddToDB = false;
                                                sm.InsertSketch(true);
                                                doc.ClearSelection2(true);
                                                var sk = SwSession.TopLevelFeatures(doc).Last(f => f.GetTypeName2() == "ProfileFeature");
                                                sk.Select2(false, 0);
                                                var boss = doc.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0,
                                                    false, false, false, false, 0, 0, false, false, false, false,
                                                    true, false, false, 0, 0, false);
                                                if (boss == null) throw new InvalidOperationException("Block boss failed.");
                                                var body = ((object[])((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, false))
                                                    .Cast<Body2>().First();
                                                var edge = ((object[])body.GetEdges()).Cast<Edge>().First();
                                                doc.ClearSelection2(true);
                                                ((Entity)edge).Select4(true, null);
                                                double[] radii = { 0.0005 };
                double[] setbacks = { 0.0 };
                double[] pointRadii = { 0.0005 };
                var f = doc.FeatureManager.IFeatureFillet(0, 0.0005, 0, 0, 1,
                    ref radii[0], 0, ref setbacks[0], 0, ref pointRadii[0]);
                                                Log.Info("Block fillet returned: " + (f == null ? "null" : f.Name));
                                            }
                                            finally { app.CloseDoc(title); }
                                        }

                                        static string Arg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }
    }
}
