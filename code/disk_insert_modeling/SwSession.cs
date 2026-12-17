// SwSession.cs
// ------------
// Thin wrapper around the SOLIDWORKS COM API. It connects to the running SOLIDWORKS
// session and works exclusively with the part document that is already open in
// memory: nothing is read from or written to disk here. (Windchill-managed workspace
// files are not accessible to file dialogs, so the user opens the part first.)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace DiskInsertTool
{
    public class OpenDocInfo
    {
        public ModelDoc2 Model;
        public string Title;   // e.g. "EC-1016-7741.SLDPRT" - what the user sees
        public string Path;    // full path, or "" for never-saved documents
        public bool IsPart;
    }

    public class FeatureInfo
    {
        public string Name;
        public string TypeName;
        public bool Suppressed;
        public int Depth;
        public List<DimensionInfo> Dimensions = new List<DimensionInfo>();
    }

    public class DimensionInfo
    {
        public string FullName;   // e.g. "D1@Sketch8"
        public double ValueMm;    // for angles this is degrees
        public bool IsAngle;
    }

    public class SwSession
    {
        public SldWorks App { get; private set; }

        public static SwSession Connect()
        {
            SldWorks app;
            try { app = (SldWorks)Marshal.GetActiveObject("SldWorks.Application"); }
            catch (COMException)
            {
                throw new InvalidOperationException("SOLIDWORKS must be running before launching this tool.");
            }
            return new SwSession { App = app };
        }

        // ------------------------------------------------------------------
        // Open documents
        // ------------------------------------------------------------------

        public List<OpenDocInfo> ListOpenDocs()
        {
            var result = new List<OpenDocInfo>();
            var docs = (object[])App.GetDocuments();
            if (docs == null) return result;
            foreach (ModelDoc2 doc in docs)
            {
                if (doc == null) continue;
                int type = doc.GetType();
                if (type != (int)swDocumentTypes_e.swDocPART && type != (int)swDocumentTypes_e.swDocASSEMBLY) continue;
                result.Add(new OpenDocInfo
                {
                    Model = doc,
                    Title = doc.GetTitle(),
                    Path = doc.GetPathName() ?? "",
                    IsPart = type == (int)swDocumentTypes_e.swDocPART
                });
            }
            return result;
        }

        // Find the open PART whose title contains the given text (case-insensitive).
        // Returns all matches so the caller can disambiguate.
        public List<OpenDocInfo> FindOpenParts(string titleContains)
        {
            return ListOpenDocs()
                .Where(d => d.IsPart && d.Title.IndexOf(titleContains, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
        }

        public void Activate(OpenDocInfo doc)
        {
            int err = 0;
            App.ActivateDoc3(doc.Title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref err);
        }

        // ------------------------------------------------------------------
        // Configurations
        // ------------------------------------------------------------------

        public static string[] GetConfigNames(ModelDoc2 model) =>
            ((string[])model.GetConfigurationNames()) ?? new string[0];

        public static string ActiveConfigName(ModelDoc2 model) =>
            model.ConfigurationManager.ActiveConfiguration?.Name ?? "";

        public static bool ShowConfig(ModelDoc2 model, string name) =>
            model.ShowConfiguration2(name);

        // Add a configuration derived from the given parent (or top-level if parent
        // is null/empty). Returns the configuration or null on failure. If a config
        // with that name already exists it is returned instead of being recreated.
        public static Configuration AddDerivedConfig(ModelDoc2 model, string name, string parent, string comment)
        {
            if (GetConfigNames(model).Any(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase)))
                return (Configuration)model.GetConfigurationByName(name);

            int opts = (int)(swConfigurationOptions2_e.swConfigOption_SuppressByDefault |
                             swConfigurationOptions2_e.swConfigOption_InheritProperties);
            return model.ConfigurationManager.AddConfiguration2(
                name, comment ?? "", "", opts, parent ?? "", "", true);
        }

        public static bool DeleteConfig(ModelDoc2 model, string name) =>
            model.DeleteConfiguration2(name);

        // ------------------------------------------------------------------
        // Feature tree
        // ------------------------------------------------------------------

        public static IEnumerable<Feature> TopLevelFeatures(ModelDoc2 model)
        {
            var f = (Feature)model.FirstFeature();
            while (f != null)
            {
                yield return f;
                f = (Feature)f.GetNextFeature();
            }
        }

        public static IEnumerable<Feature> SubFeatures(Feature parent)
        {
            var f = (Feature)parent.GetFirstSubFeature();
            while (f != null)
            {
                yield return f;
                f = (Feature)f.GetNextSubFeature();
            }
        }

        // Depth-first walk of the whole tree, including folder contents and sketches.
        public static IEnumerable<FeatureInfo> WalkFeatures(ModelDoc2 model)
        {
            foreach (var f in TopLevelFeatures(model))
                foreach (var info in Walk(f, 0))
                    yield return info;
        }

        static IEnumerable<FeatureInfo> Walk(Feature f, int depth)
        {
            yield return Describe(f, depth);
            foreach (var sub in SubFeatures(f))
                foreach (var info in Walk(sub, depth + 1))
                    yield return info;
        }

        static FeatureInfo Describe(Feature f, int depth)
        {
            var info = new FeatureInfo
            {
                Name = f.Name,
                TypeName = f.GetTypeName2(),
                Depth = depth
            };
            try { info.Suppressed = f.IsSuppressed(); } catch { }

            var dd = (DisplayDimension)f.GetFirstDisplayDimension();
            while (dd != null)
            {
                var dim = (Dimension)dd.GetDimension2(0);
                if (dim != null)
                {
                    bool isAngle = dim.GetType() == (int)swDimensionParamType_e.swDimensionParamTypeDoubleAngular;
                    double sys = dim.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is double[] arr && arr.Length > 0
                        ? arr[0] : dim.SystemValue;
                    info.Dimensions.Add(new DimensionInfo
                    {
                        FullName = dim.FullName,
                        IsAngle = isAngle,
                        ValueMm = isAngle ? sys * 180.0 / Math.PI : sys * 1000.0
                    });
                }
                dd = (DisplayDimension)f.GetNextDisplayDimension(dd);
            }
            return info;
        }

        public static Feature FindFeature(ModelDoc2 model, string name)
        {
            foreach (var f in TopLevelFeatures(model))
            {
                if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) return f;
                foreach (var s in SubFeatures(f))
                    if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) return s;
            }
            return null;
        }

        // Suppress/unsuppress a feature in the given configurations only
        // (null/empty -> the active configuration).
        public static bool SetSuppressed(ModelDoc2 model, string featureName, bool suppress, params string[] configs)
        {
            var f = FindFeature(model, featureName);
            if (f == null) throw new ArgumentException($"Feature not found: '{featureName}'");
            int state = suppress
                ? (int)swFeatureSuppressionAction_e.swSuppressFeature
                : (int)swFeatureSuppressionAction_e.swUnSuppressFeature;
            if (configs == null || configs.Length == 0)
                return f.SetSuppression2(state, (int)swInConfigurationOpts_e.swThisConfiguration, null);
            return f.SetSuppression2(state, (int)swInConfigurationOpts_e.swSpecifyConfiguration, configs);
        }

        // ------------------------------------------------------------------
        // Dimensions
        // ------------------------------------------------------------------

        // Set a dimension by its full name, e.g. "D1@Sketch8", in millimeters
        // (degrees for angular dimensions). Applies to the given configurations,
        // or the active one when none are given.
        public static void SetDimension(ModelDoc2 model, string fullName, double value, params string[] configs)
        {
            var dim = (Dimension)model.Parameter(fullName);
            if (dim == null) throw new ArgumentException($"Dimension not found: '{fullName}'");
            bool isAngle = dim.GetType() == (int)swDimensionParamType_e.swDimensionParamTypeDoubleAngular;
            double sys = isAngle ? value * Math.PI / 180.0 : value / 1000.0;
            int rc = (configs == null || configs.Length == 0)
                ? dim.SetSystemValue3(sys, (int)swInConfigurationOpts_e.swThisConfiguration, null)
                : dim.SetSystemValue3(sys, (int)swInConfigurationOpts_e.swSpecifyConfiguration, configs);
            if (rc != (int)swSetValueReturnStatus_e.swSetValue_Successful)
                throw new InvalidOperationException($"SetSystemValue3('{fullName}', {value}) returned {(swSetValueReturnStatus_e)rc}");
        }

        public static double GetDimensionMm(ModelDoc2 model, string fullName)
        {
            var dim = (Dimension)model.Parameter(fullName);
            if (dim == null) throw new ArgumentException($"Dimension not found: '{fullName}'");
            bool isAngle = dim.GetType() == (int)swDimensionParamType_e.swDimensionParamTypeDoubleAngular;
            return isAngle ? dim.SystemValue * 180.0 / Math.PI : dim.SystemValue * 1000.0;
        }

        // ------------------------------------------------------------------
        // Deep inspection: sketch geometry and feature definitions
        // ------------------------------------------------------------------

        // Lines describing every segment of a sketch feature, in sketch coordinates
        // (mm), plus the sketch->model transform so we can place it later.
        public static List<string> DescribeSketch(Feature f)
        {
            var lines = new List<string>();
            var sk = f.GetSpecificFeature2() as Sketch;
            if (sk == null) return lines;

            try
            {
                var xf = (MathTransform)sk.ModelToSketchTransform;
                var inv = (MathTransform)xf.Inverse();
                var a = (double[])inv.ArrayData;
                // rows = axes of sketch X,Y,Z in model coords, then origin (m -> mm)
                lines.Add($"    plane: X=({a[0]:0.###},{a[1]:0.###},{a[2]:0.###}) Y=({a[3]:0.###},{a[4]:0.###},{a[5]:0.###}) " +
                          $"N=({a[6]:0.###},{a[7]:0.###},{a[8]:0.###}) origin_mm=({a[9] * 1000:0.###},{a[10] * 1000:0.###},{a[11] * 1000:0.###})");
            }
            catch { }

            var segs = (object[])sk.GetSketchSegments();
            if (segs != null)
            {
                foreach (SketchSegment s in segs)
                {
                    string kind;
                    string geo = "";
                    bool construction = false;
                    try { construction = s.ConstructionGeometry; } catch { }
                    switch ((swSketchSegments_e)s.GetType())
                    {
                        case swSketchSegments_e.swSketchLINE:
                            {
                                var l = (SketchLine)s;
                                var p0 = (SketchPoint)l.GetStartPoint2();
                                var p1 = (SketchPoint)l.GetEndPoint2();
                                kind = "LINE";
                                geo = $"({p0.X * 1000:0.####},{p0.Y * 1000:0.####}) -> ({p1.X * 1000:0.####},{p1.Y * 1000:0.####})";
                                break;
                            }
                        case swSketchSegments_e.swSketchARC:
                            {
                                var arc = (SketchArc)s;
                                var c = (SketchPoint)arc.GetCenterPoint2();
                                var p0 = (SketchPoint)arc.GetStartPoint2();
                                var p1 = (SketchPoint)arc.GetEndPoint2();
                                bool isCircle = arc.IsCircle() != 0;
                                kind = isCircle ? "CIRCLE" : "ARC";
                                geo = $"c=({c.X * 1000:0.####},{c.Y * 1000:0.####}) r={arc.GetRadius() * 1000:0.####}";
                                if (!isCircle)
                                    geo += $" ({p0.X * 1000:0.####},{p0.Y * 1000:0.####}) -> ({p1.X * 1000:0.####},{p1.Y * 1000:0.####}) dir={arc.GetRotationDir()}";
                                break;
                            }
                        case swSketchSegments_e.swSketchSPLINE:
                            kind = "SPLINE"; break;
                        case swSketchSegments_e.swSketchELLIPSE:
                            kind = "ELLIPSE"; break;
                        case swSketchSegments_e.swSketchTEXT:
                            kind = "TEXT"; break;
                        default:
                            kind = "SEG" + s.GetType(); break;
                    }
                    lines.Add($"    {(construction ? "[constr] " : "")}{kind} {geo}  len={s.GetLength() * 1000:0.####}");
                }
            }
            return lines;
        }

        // Human-readable definition of extrude / revolve / pattern / shell / fillet / chamfer features.
        public static List<string> DescribeFeatureData(Feature f)
        {
            var lines = new List<string>();
            object def = null;
            try { def = f.GetDefinition(); } catch { }
            if (def == null) return lines;

            try
            {
                switch (def)
                {
                    case ExtrudeFeatureData2 e:
                        e.AccessSelections(null, null);
                        lines.Add($"    extrude: boss={e.IsBossFeature()} thin={e.IsThinFeature()} " +
                                  $"end1={(swEndConditions_e)e.GetEndCondition(true)} depth1={e.GetDepth(true) * 1000:0.###} " +
                                  $"end2={(swEndConditions_e)e.GetEndCondition(false)} depth2={e.GetDepth(false) * 1000:0.###} " +
                                  $"rev={e.ReverseDirection} bothDir={e.BothDirections} merge={e.Merge} flip={e.FlipSideToCut} " +
                                  $"scope={e.FeatureScope} auto={e.AutoSelect} scopeBodies={e.GetFeatureScopeBodiesCount()}");
                        try
                        {
                            var scopeBodies = e.FeatureScopeBodies as object[];
                            if (scopeBodies != null)
                                foreach (Body2 body in scopeBodies)
                                    if (body != null) lines.Add($"    scope body: {body.Name}");
                                                        int scopeCount = e.GetFeatureScopeBodiesCount();
                                                        for (int i = 0; i < scopeCount; i++)
                                                        {
                                                            var body = e.IGetFeatureScopeBodies(i);
                                                            if (body != null) lines.Add($"    indexed scope body: {body.Name}");
                                                        }
                        }
                        catch (Exception ex) { lines.Add($"    scope bodies read failed: {ex.Message}"); }
                        if (e.IsThinFeature())
                            lines.Add($"    thin: type={(swThinWallType_e)e.ThinWallType} t1={e.GetWallThickness(true) * 1000:0.###} t2={e.GetWallThickness(false) * 1000:0.###} cap={e.CapEnds}");
                        e.ReleaseSelectionAccess();
                        break;
                    case RevolveFeatureData2 r:
                        r.AccessSelections(null, null);
                        lines.Add($"    revolve: angle1={r.GetRevolutionAngle(true) * 180 / Math.PI:0.###} type={r.Type} merge={r.Merge} reverse={r.ReverseDirection} axisType={r.GetAxisType()}");
                        try
                        {
                            var axis = r.Axis;
                            if (axis != null)
                            {
                                var af = axis as Feature;
                                if (af != null) lines.Add($"    axis feature: {af.Name} | {af.GetTypeName2()}");
                                var ss = axis as SketchSegment;
                                if (ss != null)
                                {
                                    var sl = ss as SketchLine;
                                    if (sl != null)
                                    {
                                        var p0 = (SketchPoint)sl.GetStartPoint2();
                                        var p1 = (SketchPoint)sl.GetEndPoint2();
                                        lines.Add($"    axis line: ({p0.X * 1000:0.###},{p0.Y * 1000:0.###}) -> ({p1.X * 1000:0.###},{p1.Y * 1000:0.###})");
                                    }
                                }
                            }
                        }
                        catch (Exception ex) { lines.Add($"    axis read failed: {ex.Message}"); }
                        r.ReleaseSelectionAccess();
                        break;
                    case LinearPatternFeatureData lp:
                        lp.AccessSelections(null, null);
                        lines.Add($"    lpattern: count1={lp.D1TotalInstances} spacing1={lp.D1Spacing * 1000:0.###} rev1={lp.D1ReverseDirection} " +
                                  $"count2={lp.D2TotalInstances} spacing2={lp.D2Spacing * 1000:0.###} geomPattern={lp.GeometryPattern}");
                        lp.ReleaseSelectionAccess();
                        break;
                    case ShellFeatureData sh:
                        sh.AccessSelections(null, null);
                        lines.Add($"    shell: t={sh.Thickness * 1000:0.###} direction={sh.Direction} facesRemoved={sh.FacesRemovedCount} multi={sh.GetMultipleThicknessFacesCount()}");
                        var removed = (object[])sh.FacesRemoved;
                        if (removed != null)
                            foreach (Face2 face in removed)
                            {
                                var bx = (double[])face.GetBox();
                                var n = (double[])face.Normal;
                                var surf = (Surface)face.GetSurface();
                                lines.Add($"      removed face: {(surf.IsPlane() ? "plane" : surf.IsCylinder() ? "cyl" : "other")} n=({n[0]:0.##},{n[1]:0.##},{n[2]:0.##}) " +
                                          $"box=[{bx[0] * 1000:0.##},{bx[1] * 1000:0.##},{bx[2] * 1000:0.##}]..[{bx[3] * 1000:0.##},{bx[4] * 1000:0.##},{bx[5] * 1000:0.##}]");
                            }
                        sh.ReleaseSelectionAccess();
                        break;
                    case CombineBodiesFeatureData cb:
                        cb.AccessSelections(null, null);
                        lines.Add($"    combine: op={(swCombineBodiesOperationType_e)cb.OperationType} tools={cb.GetBodiesToCombineCount()}");
                        try
                        {
                            var mb = cb.MainBody as Body2;
                            if (mb != null) lines.Add($"    main body: {mb.Name}");
                            var tb = cb.BodiesToCombine as object[];
                            if (tb != null) foreach (Body2 b in tb) if (b != null) lines.Add($"    tool body: {b.Name}");
                        }
                        catch (Exception ex) { lines.Add($"    combine bodies read failed: {ex.Message}"); }
                        cb.ReleaseSelectionAccess();
                        break;
                    case DeleteBodyFeatureData db:
                        db.AccessSelections(null, null);
                        lines.Add($"    delete/keep: keep={db.KeepBodies} count={db.GetBodiesCount()}");
                        db.ReleaseSelectionAccess();
                        break;
                    case SimpleFilletFeatureData2 fi:
                        fi.AccessSelections(null, null);
                        lines.Add($"    fillet: r={fi.DefaultRadius * 1000:0.###} edges={fi.GetEdgeCount()} type={fi.Type} " +
                                  $"multiple={fi.IsMultipleRadius} omit={fi.OmitAttachedEdges} asymmetric={fi.AsymmetricFillet} " +
                                  $"overflow={fi.OverflowType} propagate={fi.PropagateToTangentFaces} roundCorners={fi.RoundCorners}");
                        try
                        {
                            for (int i = 0; i < fi.GetEdgeCount(); i++)
                            {
                                var edge = fi.IGetEdges(i);
                                if (edge == null) continue;
                                var p0 = ((Vertex)edge.GetStartVertex()).GetPoint();
                                var p1 = ((Vertex)edge.GetEndVertex()).GetPoint();
                                lines.Add($"      fillet edge: ({p0[0] * 1000:0.##},{p0[1] * 1000:0.##},{p0[2] * 1000:0.##}) -> " +
                                          $"({p1[0] * 1000:0.##},{p1[1] * 1000:0.##},{p1[2] * 1000:0.##})");
                            }
                        }
                        catch (Exception ex) { lines.Add($"      fillet edges read failed: {ex.Message}"); }
                        fi.ReleaseSelectionAccess();
                        break;
                    case ChamferFeatureData2 ch:
                        ch.AccessSelections(null, null);
                        lines.Add($"    chamfer: type={ch.Type} edges={ch.GetEdgeCount()}");
                        try
                        {
                            for (int i = 0; i < ch.GetEdgeCount(); i++)
                            {
                                var edge = ch.IGetEdges(i);
                                if (edge == null) continue;
                                var p0 = ((Vertex)edge.GetStartVertex()).GetPoint();
                                var p1 = ((Vertex)edge.GetEndVertex()).GetPoint();
                                lines.Add($"      chamfer edge: ({p0[0] * 1000:0.##},{p0[1] * 1000:0.##},{p0[2] * 1000:0.##}) -> " +
                                          $"({p1[0] * 1000:0.##},{p1[1] * 1000:0.##},{p1[2] * 1000:0.##})");
                            }
                        }
                        catch (Exception ex) { lines.Add($"      chamfer edges read failed: {ex.Message}"); }
                        ch.ReleaseSelectionAccess();
                        break;
                }
            }
            catch (Exception ex)
            {
                lines.Add($"    (definition read failed: {ex.Message})");
            }
            return lines;
        }

        public static List<string> DescribeBodyFaces(ModelDoc2 model)
                {
                    var lines = new List<string>();
                    var bodies = ((object[])((PartDoc)model).GetBodies2((int)swBodyType_e.swSolidBody, false))
                        .Cast<Body2>().ToList();
                    foreach (var body in bodies)
                    {
                        var box = (double[])body.GetBodyBox();
                        if (Math.Abs(box[0] * 1000) < 300 || Math.Abs(box[3] * 1000) > 430 ||
                            box[1] * 1000 < 160 || box[1] * 1000 > 250) continue;
                        lines.Add($"  face list for {body.Name}:");
                        foreach (Face2 face in (object[])body.GetFaces())
                        {
                            var fb = (double[])face.GetBox();
                            var n = (double[])face.Normal;
                            var surf = (Surface)face.GetSurface();
                            string kind = surf.IsPlane() ? "plane" : surf.IsCylinder() ? "cyl" : "other";
                            lines.Add($"    {kind} n=({n[0]:0.##},{n[1]:0.##},{n[2]:0.##}) " +
                                      $"box=[{fb[0] * 1000:0.##},{fb[1] * 1000:0.##},{fb[2] * 1000:0.##}].." +
                                      $"[{fb[3] * 1000:0.##},{fb[4] * 1000:0.##},{fb[5] * 1000:0.##}] area={face.GetArea() * 1e6:0.##}");
                        }
                    }
                    return lines;
                }

        public static List<string> DescribeBodyEdges(ModelDoc2 model)
        {
            var lines = new List<string>();
            var bodies = ((object[])((PartDoc)model).GetBodies2((int)swBodyType_e.swSolidBody, false))
                .Cast<Body2>().ToList();
            foreach (var body in bodies)
            {
                var box = (double[])body.GetBodyBox();
                if (Math.Abs(box[0] * 1000) < 300 || Math.Abs(box[3] * 1000) > 430 ||
                    box[1] * 1000 < 160 || box[1] * 1000 > 250) continue;
                lines.Add($"  edge list for {body.Name}:");
                foreach (Edge edge in (object[])body.GetEdges())
                {
                    var start = edge.GetStartVertex() as Vertex;
                    var end = edge.GetEndVertex() as Vertex;
                    if (start == null || end == null) continue;
                    var p0 = start.GetPoint() as double[];
                    var p1 = end.GetPoint() as double[];
                    if (p0 == null || p1 == null) continue;
                    double dx = (p1[0] - p0[0]) * 1000;
                    double dy = (p1[1] - p0[1]) * 1000;
                    double dz = (p1[2] - p0[2]) * 1000;
                    if (Math.Abs(dy) > 0.01 || Math.Abs(dz) > 0.01 || Math.Abs(dx) < 1) continue;
                    var adjacent = edge.GetTwoAdjacentFaces2() as object[];
                    string faces = "";
                    if (adjacent != null)
                        foreach (Face2 face in adjacent)
                        {
                            var fb = (double[])face.GetBox();
                            var surf = (Surface)face.GetSurface();
                            string kind = surf.IsPlane() ? "plane" : surf.IsCylinder() ? "cyl" : "other";
                            faces += $" [{kind} box=({fb[0] * 1000:0.##},{fb[1] * 1000:0.##},{fb[2] * 1000:0.##})..({fb[3] * 1000:0.##},{fb[4] * 1000:0.##},{fb[5] * 1000:0.##})]";
                        }
                    lines.Add($"    X edge ({p0[0] * 1000:0.###},{p0[1] * 1000:0.###},{p0[2] * 1000:0.###}) -> " +
                              $"({p1[0] * 1000:0.###},{p1[1] * 1000:0.###},{p1[2] * 1000:0.###}) len={Math.Abs(dx):0.###}{faces}");
                }
            }
            return lines;
        }

                public static List<string> DescribeBodies(ModelDoc2 model)
        {
            var lines = new List<string>();
            var part = model as PartDoc;
            if (part == null) return lines;
            var bodies = (object[])part.GetBodies2((int)swBodyType_e.swSolidBody, false);
            if (bodies == null) return lines;
            foreach (Body2 b in bodies)
            {
                if (b == null) continue;
                var box = (double[])b.GetBodyBox();
                var mp = (double[])b.GetMassProperties(1.0);
                lines.Add($"  {b.Name}: faces={b.GetFaceCount()} box_mm=[{box[0] * 1000:0.##},{box[1] * 1000:0.##},{box[2] * 1000:0.##}]..[{box[3] * 1000:0.##},{box[4] * 1000:0.##},{box[5] * 1000:0.##}] " +
                          $"vol_mm3={mp[3] * 1e9:0.##} com_mm=({mp[0] * 1000:0.##},{mp[1] * 1000:0.##},{mp[2] * 1000:0.##})");
            }
            return lines;
        }

        // ------------------------------------------------------------------
        // Equations, bodies, rebuild
        // ------------------------------------------------------------------

        public static List<string> GetEquations(ModelDoc2 model)
        {
            var result = new List<string>();
            var mgr = (EquationMgr)model.GetEquationMgr();
            if (mgr == null) return result;
            int n = mgr.GetCount();
            for (int i = 0; i < n; i++)
            {
                string eq = mgr.get_Equation(i);
                string val = "";
                try { val = mgr.get_Value(i).ToString(); } catch { }
                bool global = false;
                try { global = mgr.get_GlobalVariable(i); } catch { }
                result.Add($"{(global ? "[global] " : "")}{eq}{(val.Length > 0 ? "  = " + val : "")}");
            }
            return result;
        }

        public static List<string> GetSolidBodyNames(ModelDoc2 model)
        {
            var names = new List<string>();
            var part = model as PartDoc;
            if (part == null) return names;
            var bodies = (object[])part.GetBodies2((int)swBodyType_e.swSolidBody, false);
            if (bodies == null) return names;
            foreach (Body2 b in bodies)
                if (b != null) names.Add(b.Name);
            return names;
        }

        // Full rebuild. Returns true when SOLIDWORKS reports no rebuild errors.
        public static bool Rebuild(ModelDoc2 model)
        {
            bool ok = model.ForceRebuild3(false);
            return ok;
        }

        // Collect names of features that currently have rebuild errors/warnings.
        public static List<string> FeaturesWithErrors(ModelDoc2 model)
        {
            var bad = new List<string>();
            foreach (var f in TopLevelFeatures(model))
            {
                CheckError(f, bad);
                foreach (var s in SubFeatures(f)) CheckError(s, bad);
            }
            return bad;
        }

        static void CheckError(Feature f, List<string> bad)
        {
            try
            {
                bool isWarning;
                int code = f.GetErrorCode2(out isWarning);
                if (code != (int)swFeatureError_e.swFeatureErrorNone)
                    bad.Add($"{f.Name} ({(isWarning ? "warning" : "error")} {(swFeatureError_e)code})");
            }
            catch { }
        }
    }
}
