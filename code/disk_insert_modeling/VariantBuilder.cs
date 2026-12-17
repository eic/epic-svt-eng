// VariantBuilder.cs
// -----------------
// Rebuilds the EC-1016-7741 "partial disk proto insert" geometry from scratch in a
// NEW in-memory part, following the recipe extracted from the reference part:
//
//   1. Sketch2 on Right Plane: one corrugation period (6 mm tall, R5 bends, 45 deg,
//      pitch p), extruded as a thin feature (0.2 / 0.1 mm) 1000 mm midplane along X.
//   2. LPattern1: 13 copies of that sheet along +Y at pitch p.
//   3. Revolve1: annular ring R400..R458 (6.3 mm thick) around the X axis, 180 deg.
//   4. Combine1 (subtract): ring minus sheet -> 50 corrugated annular bodies.
//   5. Delete/Keep: retain the 10 prototype bodies.
//   6. Cut-Extrude "trim edge inserts": keep only the Y band 170.262..246.762.
//   7. Ten 0.8 mm shells, then cuts at positions 11/12/13 (|X|=374/361/351).
//
// All lengths in this file are in millimetres; they are converted to metres at the
// API boundary. Program.cs handles screenshots, periodic SLDPRT export, and closure.

using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace DiskInsertTool
{
    public class InsertGeometry
    {
        // Corrugation profile (Sketch2)
        public double SiliconWidth = 18.516;      // "w"
        public double InactiveEdge = 0.55;        // "a"
        public double OverlapMargin = 0.03;       // "b"
        public double Pitch => 2 * (SiliconWidth - 2 * InactiveEdge * (1 + OverlapMargin)); // "p" = 34.766
        public double CorrugationHeight = 6.0;    // D2@Sketch2
        public double BendRadius = 5.0;           // D3@Sketch2
        public double BendAngleDeg = 45.0;        // D4@Sketch2
        public double SheetLengthX = 1000.0;      // Extrude-Thin2 midplane length
        public double WallOut = 0.2;              // Extrude-Thin2 t1
        public double WallIn = 0.1;               // Extrude-Thin2 t2
        public int PatternCount = 13;             // LPattern1

        // Ring (Sketch6 / Revolve1)
        public double RingInnerR = 400.0;
        public double RingOuterR = 458.0;
        public double RingZmin = -0.1;            // sketch X; model Z = -sketch X
                public double RingZmax = 6.2;             // gives model Z = -6.2 .. +0.1

        // Y-band trim (Sketch14)
        public double BandCenterY = 208.512;
        public double BandWidthY = 76.5;

        // Module position trims (Sketch8/9/10): half-width in X of each rectangular cut
        public double[] PositionTrimHalfX = { 374.0, 361.0, 351.0 };
        public double PositionTrimYmax = 500.0;

                // Arc layout: index 0 is the lower-Y close-out, indices 1..3 are the
                // main sequence (positions 11..13), and index 4 is the upper close-out.
                public int FirstMainArcIndex = 1;
                public int LastMainArcIndex = 3;
                public int UpperCloseOutArcIndex = 4;
                public double FirstArcY = 160.07;
                public double ArcPitchY = 17.383;

                // Finishing dimensions are supplied by module_params.yaml.
                public double ExternalFilletRadius = 0.5;
                public double InternalFilletRadius = 0.5;
                public double GlueJointChamferLengthX = 0.6;
                public double GlueJointChamferHeightY = 0.2;
                public double InletBossOuterDiameter = 12.0;
                public double InletClearanceHoleDiameter = 14.0;
        public int[] TopBodyRgb = { 255, 128, 128 };
        public int[] BottomBodyRgb = { 128, 255, 255 };
                public Func<int, double> InletHoleDiameterAt = position => position == 11 ? 9.0 : position == 13 ? 8.5 : 8.75;
            }

            enum ArcSide
            {
                Right = 1,
                Left = -1
            }

            sealed class ArcBody
            {
                public ArcSide Side;
                public int Index;
                public Body2 Body;
                public bool IsCloseOut;
                public bool ThruShell;

                public string Label => $"{(Side == ArcSide.Right ? "arc_right" : "arc_left")}[{Index}]";
    }

    public class VariantBuilder
    {
        readonly SldWorks _app;
        readonly ModelDoc2 _doc;
        readonly FeatureManager _fm;
        readonly SketchManager _sm;
        readonly ModelDocExtension _ext;
        const double MM = 0.001;

        public ModelDoc2 Model => _doc;

        public VariantBuilder(SldWorks app, ModelDoc2 newPart)
        {
            _app = app;
            _doc = newPart;
            _fm = _doc.FeatureManager;
            _sm = _doc.SketchManager;
            _ext = _doc.Extension;
        }

        // Visualize glue-joint chamfer candidates on each body. The candidate
        // edges are exactly the edges of planar YZ faces produced by the
        // "trim to module at position ..." cuts. No chamfers are created.
        public void ProcessGlueJointChamferEdges(ModuleParams prm)
        {
            bool visualize = prm.ShouldOnlyVisualizeGlueJointChamfers;
            if (visualize) RemoveChamferDiagnosticSketches();
            var trimHalfX = new[] { 374.0, 361.0, 351.0 };
            foreach (var name in new[] { "TOP-R", "BOT-R", "BOT-L", "TOP-L" })
            {
                var body = NamedBody(name);
                var candidates = new List<Edge>();
                foreach (var face in ((object[])body.GetFaces()).Cast<Face2>())
                {
                    var surface = (Surface)face.GetSurface();
                    if (!surface.IsPlane()) continue;
                    var normal = Normalize((double[])face.Normal);
                    if (Math.Abs(Math.Abs(normal[0]) - 1.0) > 0.0001) continue;
                    var box = (double[])face.GetBox();
                    double x = (box[0] + box[3]) / 2 * 1000;
                    if (!trimHalfX.Any(h => Math.Abs(Math.Abs(x) - h) < 0.001)) continue;
                    if (Math.Abs(box[3] - box[0]) > 0.000001) continue;
                    candidates.AddRange(((object[])face.GetEdges()).Cast<Edge>());
                }
                candidates = candidates.Distinct().ToList();
                int trimFaceCount = candidates.Count;

                // Keep only Y-parallel edges: X and Z must be constant between
                // the two endpoints.
                candidates = candidates.Where(IsYParallelEdge).ToList();
                int yParallelCount = candidates.Count;

                // Find the maximum Z among all remaining endpoints on this body,
                // then retain only edges whose endpoints are both at that Z.
                double maxZ = candidates.Count == 0 ? 0 : candidates.Max(EdgeMaxEndpointZ);
                candidates = candidates.Where(e => EdgeAtZ(e, maxZ)).ToList();

                if (!visualize)
                {
                    CreateGlueJointChamfer(candidates, prm, name);
                    continue;
                }
                var lines = SnapshotAnyEdges(candidates);
                Log.Info($"{name}: trimFace={trimFaceCount}, yParallel={yParallelCount}, " +
                         $"maxZ={maxZ * 1000:0.###} mm, final={candidates.Count}, drawn={lines.Count}");
                DrawEdgeSet($"glue_joint_chamfer_edges_{name}", lines);
            }
            _doc.ViewZoomtofit2();
        }

        static bool TryGetEdgeEndpoints(Edge edge, out double[] p0, out double[] p1)
        {
            p0 = null;
            p1 = null;
            var v0 = edge.GetStartVertex() as Vertex;
            var v1 = edge.GetEndVertex() as Vertex;
            if (v0 == null || v1 == null) return false;
            p0 = v0.GetPoint() as double[];
            p1 = v1.GetPoint() as double[];
            return p0 != null && p1 != null;
        }

        static bool IsYParallelEdge(Edge edge)
        {
            if (!TryGetEdgeEndpoints(edge, out var p0, out var p1)) return false;
            const double tol = 0.000001;
            return Math.Abs(p1[0] - p0[0]) < tol && Math.Abs(p1[2] - p0[2]) < tol &&
                   Math.Abs(p1[1] - p0[1]) > tol;
        }

        static double EdgeMaxEndpointZ(Edge edge)
        {
            if (!TryGetEdgeEndpoints(edge, out var p0, out var p1)) return double.NegativeInfinity;
            return Math.Max(p0[2], p1[2]);
        }

        static bool EdgeAtZ(Edge edge, double z)
        {
            if (!TryGetEdgeEndpoints(edge, out var p0, out var p1)) return false;
            const double tol = 0.000001;
            return Math.Abs(p0[2] - z) < tol && Math.Abs(p1[2] - z) < tol;
        }

        void CreateGlueJointChamfer(List<Edge> edges, ModuleParams prm, string bodyName)
        {
            if (edges.Count == 0) throw new InvalidOperationException($"No glue-joint chamfer edges found for {bodyName}.");

            // Create the feature, then set both the chamfer type and the
            // distance-distance toggle in its definition. Setting only
            // EqualDistance leaves Type in angle-distance mode.
            _doc.ClearSelection2(true);
            foreach (var edge in edges) ((Entity)edge).Select4(true, null);
            var chamfer = _fm.InsertFeatureChamfer(
                (int)swChamferType_e.swChamferDistanceDistance, 0,
                prm.GlueJointChamferLengthX * MM,
                prm.GlueJointChamferHeightY * MM,
                0, 0, 0, 0);
            _doc.ClearSelection2(true);
            if (chamfer == null) throw new InvalidOperationException($"Glue-joint chamfer failed for {bodyName}.");
            Rename(chamfer, $"glue_joint_chamfer_{bodyName}");

            var data = (ChamferFeatureData2)chamfer.GetDefinition();
            data.AccessSelections(_doc, null);
            data.Type = (int)swChamferType_e.swChamferDistanceDistance;
            data.EqualDistance = false;
            data.TangentPropagation = true;
            data.EdgeChamferAngle = 0.0;
            data.SetEdgeChamferDistance(0, prm.GlueJointChamferLengthX * MM);
            data.SetEdgeChamferDistance(1, prm.GlueJointChamferHeightY * MM);
            bool modified = chamfer.ModifyDefinition(data, _doc, null);
            data.ReleaseSelectionAccess();
            if (!modified) throw new InvalidOperationException($"Could not set distance-distance chamfer mode for {bodyName}.");
            _doc.EditRebuild3();

            var verify = (ChamferFeatureData2)chamfer.GetDefinition();
            verify.AccessSelections(_doc, null);
            Log.Info($"{bodyName}: chamfer type={verify.Type}, equalDistance={verify.EqualDistance}, " +
                     $"tangentPropagation={verify.TangentPropagation}, " +
                     $"distance0={verify.GetEdgeChamferDistance(0) * 1000:0.###} mm, " +
                     $"distance1={verify.GetEdgeChamferDistance(1) * 1000:0.###} mm.");
            verify.ReleaseSelectionAccess();
        }

        static List<(double[] p0, double[] p1)> SnapshotAnyEdges(IEnumerable<Edge> edges)
        {
            var lines = new List<(double[] p0, double[] p1)>();
            foreach (var edge in edges)
            {
                var v0 = edge.GetStartVertex() as Vertex;
                var v1 = edge.GetEndVertex() as Vertex;
                if (v0 == null || v1 == null) continue;
                var p0 = v0.GetPoint() as double[];
                var p1 = v1.GetPoint() as double[];
                if (p0 != null && p1 != null) lines.Add((p0, p1));
            }
            return lines;
        }

        void RemoveChamferDiagnosticSketches()
        {
            var features = new List<Feature>();
            var feature = (Feature)_doc.FirstFeature();
            while (feature != null)
            {
                if (feature.Name.StartsWith("glue_joint_chamfer_edges_", StringComparison.OrdinalIgnoreCase))
                    features.Add(feature);
                feature = (Feature)feature.GetNextFeature();
            }
            foreach (var old in features)
            {
                _doc.ClearSelection2(true);
                old.Select2(false, 0);
                _doc.DeleteSelection(false);
            }
            _doc.ClearSelection2(true);
            _doc.EditRebuild3();
        }

        // Steps 0-5 specifically determine which X-parallel channel-feature
        // edges receive external_finishing_fillet and internal_finishing_fillet.
        // Visualization mode creates hidden diagnostic sketches; make-fillets
        // mode uses the same selections to create the actual finishing features.
        public void ProcessChannelFilletEdges(ModuleParams prm)
        {
            bool visualize = prm.ShouldOnlyVisualizeFinishingFillets;
            if (visualize) RemoveDiagnosticSketches();
            string[] bodyNames = new[] { "TOP-R", "BOT-R", "BOT-L", "TOP-L" };
            foreach (var name in bodyNames)
            {
                Body2 body = null;
                try
                {
                    body = ((object[])((PartDoc)_doc).GetBodies2((int)swBodyType_e.swSolidBody, false))
                        .Cast<Body2>().FirstOrDefault(b => b.Name == name);
                }
                catch { /* not a part doc with named bodies */ }
                if (body == null) { Log.Error($"Body '{name}' not found."); continue; }
                var edges = ((object[])body.GetEdges()).Cast<Edge>().ToList();

                var step0 = edges;
                var step1 = edges.Where(IsXParallelEdge).ToList();
                var step2 = step1.Where(HasPlaneAndCylinder).ToList();
                var step3 = ApplyInnerEndpointRule(step2);
                var classifications = step3.ToDictionary(e => e, e => ClassifyCornerEdge(e));
                var step4 = step3.Where(e => classifications[e] != 0).ToList();
                var externalFinishingFillet = step4.Where(e => classifications[e] == 2).ToList();
                var internalFinishingFillet = step4.Where(e => classifications[e] == 3).ToList();

                // Prototype-only add-on for channel-feature finishing fillets:
                // run after normal Steps 0-5 and only add X-parallel channel
                // edges to internal_finishing_fillet; never remove or
                // reclassify the normal finishing-fillet selections.
                var protoAdded = AddProtoInternalEdges(name, step1, internalFinishingFillet, prm);
                if (protoAdded.Count > 0)
                    Log.Info($"{name}: proto_edges_mode added {protoAdded.Count} internal_finishing_fillet edges.");

                if (!visualize)
                {
                    CreateFillet(externalFinishingFillet, prm.ExternalFilletRadius,
                        $"external_finishing_fillet_{name}", name);
                    CreateFillet(internalFinishingFillet, prm.InternalFilletRadius,
                        $"internal_finishing_fillet_{name}", name);
                    continue;
                }

                // Capture every coordinate before the first sketch operation.
                var snapshots = new Dictionary<string, List<(double[] p0, double[] p1)>>();
                snapshots[$"step0_allEdges_{name}"] = SnapshotEdges(step0);
                snapshots[$"step1_xParallel_{name}"] = SnapshotEdges(step1);
                snapshots[$"step2_planeCylinder_{name}"] = SnapshotEdges(step2);
                snapshots[$"step3_innerEndpoint_{name}"] = SnapshotEdges(step3);
                snapshots[$"step4_acuteCorner_{name}"] = SnapshotEdges(step4);
                snapshots[$"step5_external_finishing_fillet_{name}"] = SnapshotEdges(externalFinishingFillet);
                snapshots[$"step5_internal_finishing_fillet_{name}"] = SnapshotEdges(internalFinishingFillet);

                Log.Info($"{name}: step0={step0.Count} step1={step1.Count} step2={step2.Count} " +
                         $"step3={step3.Count} step4={step4.Count} external_finishing_fillet={externalFinishingFillet.Count} " +
                         $"internal_finishing_fillet={internalFinishingFillet.Count}");

                foreach (var snapshot in snapshots)
                    DrawEdgeSet(snapshot.Key, snapshot.Value);
            }
            _doc.ViewZoomtofit2();
        }

        static List<Edge> AddProtoInternalEdges(string bodyName, List<Edge> xParallel,
            List<Edge> internalEdges, ModuleParams prm)
        {
            var added = new List<Edge>();
            if (!prm.ProtoEdgesMode || prm.ProtoInternalBodies == null ||
                !prm.ProtoInternalBodies.Contains(bodyName, StringComparer.OrdinalIgnoreCase) ||
                prm.ProtoInternalYValues == null) return added;

            foreach (var edge in xParallel)
            {
                if (internalEdges.Contains(edge) || !TryGetXEdge(edge, out var p0, out var p1)) continue;
                double y0 = p0[1] * 1000;
                double y1 = p1[1] * 1000;
                bool matches = prm.ProtoInternalYValues.Any(y =>
                    Math.Abs(y0 - y) <= prm.ProtoYToleranceMm &&
                    Math.Abs(y1 - y) <= prm.ProtoYToleranceMm);
                if (!matches) continue;
                internalEdges.Add(edge);
                added.Add(edge);
            }
            return added;
        }

        static bool IsXParallelEdge(Edge edge)
        {
            return TryGetXEdge(edge, out _, out _);
        }

        static bool HasPlaneAndCylinder(Edge edge)
        {
            var adjacent = edge.GetTwoAdjacentFaces2() as object[];
            if (adjacent == null || adjacent.Length != 2) return false;
            var surfaces = adjacent.Cast<Face2>().Select(f => (Surface)f.GetSurface()).ToArray();
            return surfaces.Count(s => s.IsPlane()) == 1 && surfaces.Count(s => s.IsCylinder()) == 1;
        }

        static bool PlaneParallelToXY(Edge edge)
        {
            var adjacent = edge.GetTwoAdjacentFaces2() as object[];
            if (adjacent == null || adjacent.Length != 2) return false;
            var faces = adjacent.Cast<Face2>().ToArray();
            var plane = faces.Select(f => (Surface)f.GetSurface()).FirstOrDefault(s => s.IsPlane());
            if (plane == null) return false;
            var normal = (double[])faces.First(f => ((Surface)f.GetSurface()).IsPlane()).Normal;
            return Math.Abs(normal[0]) < 0.0001 && Math.Abs(normal[1]) < 0.0001 &&
                   Math.Abs(Math.Abs(normal[2]) - 1.0) < 0.0001;
        }

        static List<Edge> ApplyInnerEndpointRule(List<Edge> candidates)
        {
            // Inner-ness is local to a collinear run of edges. Compare only
            // X-parallel candidates with the same y and z; an edge is rejected
            // when another edge in that run reaches closer to x = 0.
            var result = new List<Edge>();
            foreach (var edge in candidates)
            {
                if (!TryGetXEdge(edge, out var p0, out var p1)) continue;
                double inner = Math.Min(Math.Abs(p0[0]), Math.Abs(p1[0]));
                bool moreInnerCollinear = candidates.Any(other =>
                {
                    if (ReferenceEquals(edge, other) || !TryGetXEdge(other, out var q0, out var q1)) return false;
                    const double tol = 1e-7;
                    if (Math.Abs(q0[1] - p0[1]) > tol || Math.Abs(q0[2] - p0[2]) > tol) return false;
                    double otherInner = Math.Min(Math.Abs(q0[0]), Math.Abs(q1[0]));
                    return otherInner < inner - tol;
                });
                if (!moreInnerCollinear) result.Add(edge);
            }
            return result;
        }

        static bool HasAcutePlaneCylinderCorner(Edge edge)
        {
            return ClassifyCornerEdge(edge) != 0;
        }

        // 0 = smooth G1 continuation; 2 = tangent cusp (external);
        // 3 = transversal G0 corner (internal).
        static int ClassifyCornerEdge(Edge edge)
        {
            if (!TryGetXEdge(edge, out var p0, out var p1)) return 0;
            var adjacent = edge.GetTwoAdjacentFaces2() as object[];
            if (adjacent == null || adjacent.Length != 2) return 0;
            var faces = adjacent.Cast<Face2>().ToArray();
            var surfaces = faces.Select(f => (Surface)f.GetSurface()).ToArray();
            if (surfaces.Count(s => s.IsPlane()) != 1 || surfaces.Count(s => s.IsCylinder()) != 1)
                return 0;
            int pi = surfaces[0].IsPlane() ? 0 : 1;
            int ci = 1 - pi;
            var n = Normalize((double[])faces[pi].Normal);
            if (Math.Abs(n[0]) > 0.0001 || Math.Abs(n[1]) > 0.0001 ||
                Math.Abs(Math.Abs(n[2]) - 1.0) > 0.0001) return 0;

            var cp = (double[])surfaces[ci].CylinderParams;
            // SolidWorks CylinderParams is axis point, axis direction, radius.
            var axisPoint = new[] { cp[0], cp[1], cp[2] };
            var axis = Normalize(new[] { cp[3], cp[4], cp[5] });
            var m = new[] { (p0[0] + p1[0]) / 2, (p0[1] + p1[1]) / 2, (p0[2] + p1[2]) / 2 };
            double along = Dot(Subtract(m, axisPoint), axis);
            var center = Add(axisPoint, Scale(axis, along));
            var radial = Normalize(Subtract(m, center));
            var cylinderNormal = faces[ci].FaceInSurfaceSense() ? radial : Negate(radial);

            // Non-parallel surface normals mean a transversal G0 corner.
            if (Math.Abs(Dot(n, cylinderNormal)) < 0.999) return 3;

            var cylinderTangent = Normalize(Cross(axis, radial));
            var planeTangent = Normalize(Cross(n, new[] { 1.0, 0.0, 0.0 }));
            // At a tangent contact, use the actual trimmed profile extents.
            // P is the contact, A is the arc's farther endpoint, and L is
            // the plane profile's farther endpoint. If A and L lie on the
            // same side of the vertical line through P, the profile reverses
            // direction: this is an external tangent cusp.
            double? arcFarY = ProfileFarEndpointY(faces[ci], m, cylinderTangent);
            double? planeFarY = ProfileFarEndpointY(faces[pi], m, planeTangent);
            if (!arcFarY.HasValue || !planeFarY.HasValue) return 3;
            double arcSide = m[1] - arcFarY.Value;
            double planeSide = m[1] - planeFarY.Value;
            return arcSide * planeSide > 0 ? 2 : 0;
        }

        static string DescribeClassification(Edge edge)
        {
            if (!TryGetXEdge(edge, out var p0, out var p1)) return "no endpoints";
            var adjacent = edge.GetTwoAdjacentFaces2() as object[];
            if (adjacent == null || adjacent.Length != 2) return "not two faces";
            var faces = adjacent.Cast<Face2>().ToArray();
            var surfaces = faces.Select(f => (Surface)f.GetSurface()).ToArray();
            int pi = surfaces[0].IsPlane() ? 0 : 1;
            int ci = 1 - pi;
            var n = Normalize((double[])faces[pi].Normal);
            var cp = (double[])surfaces[ci].CylinderParams;
            // SolidWorks CylinderParams is axis point, axis direction, radius.
            var axisPoint = new[] { cp[0], cp[1], cp[2] };
            var axis = Normalize(new[] { cp[3], cp[4], cp[5] });
            var m = new[] { (p0[0] + p1[0]) / 2, (p0[1] + p1[1]) / 2, (p0[2] + p1[2]) / 2 };
            var center = Add(axisPoint, Scale(axis, Dot(Subtract(m, axisPoint), axis)));
            var radial = Normalize(Subtract(m, center));
            var cylinderNormal = faces[ci].FaceInSurfaceSense() ? radial : Negate(radial);
            double normalDot = Dot(n, cylinderNormal);
            if (Math.Abs(normalDot) < 0.999) return $"G0 normalDot={normalDot:0.######}";
            var cylinderTangent = Normalize(Cross(axis, radial));
            var planeTangent = Normalize(Cross(n, new[] { 1.0, 0.0, 0.0 }));
            double? ay = ProfileFarEndpointY(faces[ci], m, cylinderTangent);
            double? ly = ProfileFarEndpointY(faces[pi], m, planeTangent);
            return $"tangent normalDot={normalDot:0.######} Py={m[1] * 1000:0.###} Ay={(ay.HasValue ? ay.Value * 1000 : 0):0.###} Ly={(ly.HasValue ? ly.Value * 1000 : 0):0.###}";
        }

        static double? ProfileFarEndpointY(Face2 face, double[] contact, double[] tangent)
        {
            // Tessellation respects the trimmed face. Select the profile
            // endpoint farthest from P along the face's profile direction.
            var triangles = face.GetTessTriangles(true) as float[];
            if (triangles == null || triangles.Length < 9) return null;
            double bestProjection = 0;
            double bestY = contact[1];
            bool found = false;
            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                var q = new[] { (double)triangles[i], (double)triangles[i + 1], (double)triangles[i + 2] };
                var d = Subtract(q, contact);
                double projection = Dot(d, tangent);
                if (Math.Abs(projection) > Math.Abs(bestProjection))
                {
                    bestProjection = projection;
                    bestY = q[1];
                    found = true;
                }
            }
            return found ? (double?)bestY : null;
        }

        static double[] Add(double[] a, double[] b) => new[] { a[0] + b[0], a[1] + b[1], a[2] + b[2] };
        static double[] Subtract(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
        static double[] Scale(double[] a, double s) => new[] { a[0] * s, a[1] * s, a[2] * s };

        static double[] Negate(double[] v)
        {
            return new[] { -v[0], -v[1], -v[2] };
        }

        static double[] Cross(double[] a, double[] b)
        {
            return new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
        }

        static double Dot(double[] a, double[] b)
        {
            return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        }

        static double[] Normalize(double[] v)
        {
            double length = Math.Sqrt(Dot(v, v));
            return length < 1e-12 ? new[] { 0.0, 0.0, 0.0 } : new[] { v[0] / length, v[1] / length, v[2] / length };
        }

        static List<(double[] p0, double[] p1)> SnapshotEdges(IEnumerable<Edge> edges)
        {
            var lines = new List<(double[] p0, double[] p1)>();
            foreach (var e in edges)
                if (TryGetXEdge(e, out var p0, out var p1))
                    lines.Add((p0, p1));
            return lines;
        }

        void RemoveDiagnosticSketches()
        {
            var prefixes = new[] { "step0_", "step1_", "step2_", "step3_", "step4_", "step5_" };
            var features = new List<Feature>();
            var feature = (Feature)_doc.FirstFeature();
            while (feature != null)
            {
                if (feature.GetTypeName2() == "3DProfileFeature" &&
                    prefixes.Any(p => feature.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    features.Add(feature);
                feature = (Feature)feature.GetNextFeature();
            }
            foreach (var old in features)
            {
                _doc.ClearSelection2(true);
                old.Select2(false, 0);
                _doc.DeleteSelection(false);
            }
            _doc.ClearSelection2(true);
            _doc.EditRebuild3();
            Log.Info($"Removed {features.Count} old diagnostic sketches.");
        }

        void DrawEdgeSet(string sketchName, List<(double[] p0, double[] p1)> lines)
        {
            _sm.Insert3DSketch(true);
            foreach (var line in lines)
                _sm.CreateLine(line.p0[0], line.p0[1], line.p0[2],
                               line.p1[0], line.p1[1], line.p1[2]);
            var sk = _sm.ActiveSketch;
            var feature = sk == null ? null : (Feature)((dynamic)sk);
            _sm.Insert3DSketch(true);
            if (feature != null)
            {
                feature.Name = sketchName;
                _doc.ClearSelection2(true);
                feature.Select2(false, 0);
                _doc.BlankSketch();
                _doc.ClearSelection2(true);
                Log.Info($"  drew {lines.Count} lines in hidden sketch '{sketchName}'");
            }
            else Log.Info($"  could not name sketch for {sketchName} ({lines.Count} lines drawn)");
        }

        static string Arg(ModuleParams prm, string name) => null; // TODO: wire CLI args through if needed

        public static ModelDoc2 NewPart(SldWorks app)
        {
            string template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
            Log.Info($"Part template: '{template}'");
            var doc = (ModelDoc2)app.NewDocument(template, 0, 0, 0);
            if (doc == null)
            {
                Log.Info("NewDocument failed with default template; trying NewPart().");
                doc = (ModelDoc2)app.NewPart();
            }
            if (doc == null) throw new InvalidOperationException("Could not create a new part document.");
            return doc;
        }

        // ------------------------------------------------------------------
        // Pipeline
        // ------------------------------------------------------------------

        public void BuildCore(InsertGeometry g, ModuleParams prm)
        {
            Log.Info($"Pitch p = {g.Pitch:0.####} mm");
            var sheet = BuildCorrugatedSheet(g);
            Rename(sheet, "Extrude-Thin2 -oversized for bond gap");
            Check("after thin extrude");

            var pat = PatternSheet(g, sheet);
            Rename(pat, "LPattern1");
            Check("after pattern");

            var ring = BuildRing(g);
            Rename(ring, "Revolve1");
            Check("after revolve");

            var comb = IntersectSheetWithRing();
            Rename(comb, "Combine1");
            Check("after combine");

            KeepProtoBodies(g);
            Check("after keep proto bodies");

            var trim = TrimToYBand(g);
            Rename(trim, "Cut-Extrude - trim edge inserts");
            Check("after Y-band trim");

                        ShellProtoBodies(g);
                        Check("after shells");

            for (int i = 0; i < g.PositionTrimHalfX.Length; i++)
                        {
                            var cut = TrimAtPosition(g, g.PositionTrimHalfX[i]);
                            Rename(cut, $"Cut-Extrude{3 + i} - trim to module at position {11 + i}");
                            Check($"after position trim {11 + i}");
                        }

                                        var bottomPlate = BuildJoiningPlate(g, false);
                                        Rename(bottomPlate, "Boss-Extrude1 - bottom joining plate");
                                        Check("after bottom joining plate");

                                        var topPlate = BuildJoiningPlate(g, true);
                                        Rename(topPlate, "Boss-Extrude3 - top joining plate");
                                        Check("after top joining plate");

                                        NameJoinedBodies();
                                        ApplyJoinedBodyAppearances(g);
                                        Check("after naming joined bodies");

                                        var bosses = BuildInletBosses(g);
                                        Check("after inlet bosses");

                                        var holes = BuildInletHoles(g);
                                        Rename(holes, "Cut-Extrude7 - inlet holes");
                                        Check("after inlet holes");

                                        var clearances = BuildInletClearances(g);
                                        Rename(clearances, "Cut-Extrude1 - inlet boss clearances thru bottom plate where needed");
                                        Check("after inlet clearances");

                                        ProcessChannelFilletEdges(prm);
                                        ProcessGlueJointChamferEdges(prm);
                                        Check("after finishing features");

                                        CreateSingleBodyExportConfigurations();
                                        Check("after single-body export configurations");
        }

        // ------------------------------------------------------------------
        // Step 1: corrugation profile + thin extrude
        // ------------------------------------------------------------------

        // Reference Sketch2 (sketch coords; sketch X = model -Z, sketch Y = model Y):
        //   LINE (0,0)->(0,3.6204)
        //   ARC  c=(5,3.6204) r5  (0,3.6204)->(1.4645,7.156)      cw
        //   LINE (1.4645,7.156)->(4.5355,10.227)                  45 deg
        //   ARC  c=(1,13.7626) r5 (4.5355,10.227)->(6,13.7626)    ccw
        //   LINE (6,13.7626)->(6,17.383) ; LINE (6,17.383)->(6,21.0034)
        //   ARC  c=(1,21.0034) r5 (6,21.0034)->(4.5355,24.539)    ccw
        //   LINE (4.5355,24.539)->(1.4645,27.61)
        //   ARC  c=(5,31.1456) r5 (1.4645,27.61)->(0,31.1456)     cw
        //   LINE (0,31.1456)->(0,34.766)
        // The profile is a symmetric half-pitch "S" repeated: flat at x=0, ramp up
        // to x=H, flat, ramp back down. Generated from H, R, angle, pitch.
        Feature BuildCorrugatedSheet(InsertGeometry g)
        {
            double H = g.CorrugationHeight, R = g.BendRadius, p = g.Pitch;
            double th = g.BendAngleDeg * Math.PI / 180.0;
            double s = Math.Sin(th), c = Math.Cos(th);

            // Each S-bend: arc (R, th) + straight + arc (R, th). Vertical rise across
            // the two arcs is 2R(1-c); the straight covers the rest at angle th.
            double riseArcs = 2 * R * (1 - c);
            double straightLen = (H - riseArcs) / s;              // 4.3431 for H=6,R=5,45deg
            double yArcs = 2 * R * s;                             // y advance of the two arcs
            double yStraight = straightLen * c;
            double bendSpanY = yArcs + yStraight;                 // y length of one S-bend (10.142)
            double flatY = (p - 2 * bendSpanY) / 4.0;             // 4 flats per pitch -> 3.6204

            var pts = new List<(string kind, double[] v)>();
            double y = 0;
            // flat at x=0
            Line(pts, 0, y, 0, y + flatY); y += flatY;
            // S-bend up
            Arc(pts, R, y, 0, y, R - R * c, y + R * s, -1); y += R * s;
            double x1 = R - R * c;
            Line(pts, x1, y, x1 + straightLen * s, y + straightLen * c);
            x1 += straightLen * s; y += straightLen * c;
            Arc(pts, H - R, y + R * s, x1, y, H, y + R * s, 1); y += R * s;
            // flat at x=H (two segments in the reference; one is fine)
            Line(pts, H, y, H, y + 2 * flatY); y += 2 * flatY;
            // S-bend down
            Arc(pts, H - R, y, H, y, H - (R - R * c), y + R * s, 1); y += R * s;
            double x2 = H - (R - R * c);
            Line(pts, x2, y, x2 - straightLen * s, y + straightLen * c);
            x2 -= straightLen * s; y += straightLen * c;
            Arc(pts, R, y + R * s, x2, y, 0, y + R * s, -1); y += R * s;
            // flat at x=0
            Line(pts, 0, y, 0, y + flatY); y += flatY;
            Log.Info($"Corrugation profile closes at y={y:0.####} (pitch {p:0.####})");

            SelectPlane("Right Plane");
            _sm.InsertSketch(true);
            _sm.AddToDB = true;
            _sm.DisplayWhenAdded = false;
            foreach (var seg in pts)
            {
                if (seg.kind == "L")
                    _sm.CreateLine(seg.v[0] * MM, seg.v[1] * MM, 0, seg.v[2] * MM, seg.v[3] * MM, 0);
                else
                    _sm.CreateArc(seg.v[0] * MM, seg.v[1] * MM, 0, seg.v[2] * MM, seg.v[3] * MM, 0, seg.v[4] * MM, seg.v[5] * MM, 0, (short)seg.v[6]);
            }
            _sm.AddToDB = false;
            _sm.DisplayWhenAdded = true;
            RenameActiveSketch("Sketch2");
            _sm.InsertSketch(true);
            _doc.ClearSelection2(true);

            // Midplane thin extrude: reference has end1=MidPlane depth 1000, thin two-direction 0.2/0.1.
            SelectSketch("Sketch2");
            var f = _fm.FeatureExtrusionThin2(
                true, false, false,
                (int)swEndConditions_e.swEndCondMidPlane, (int)swEndConditions_e.swEndCondBlind,
                g.SheetLengthX * MM, 0,
                false, false, false, false, 0, 0,
                false, false, false, false,
                true,
                g.WallOut * MM, g.WallIn * MM, 0,
                (int)swThinWallType_e.swThinWallTwoDirection, 0,
                false, 0,
                false, true,
                (int)swStartConditions_e.swStartSketchPlane, 0, false);
            if (f == null) throw new InvalidOperationException("FeatureExtrusionThin2 returned null.");
            _doc.ClearSelection2(true);
            return f;
        }

        static void Line(List<(string, double[])> l, double x1, double y1, double x2, double y2) =>
            l.Add(("L", new[] { x1, y1, x2, y2 }));
        static void Arc(List<(string, double[])> l, double cx, double cy, double x1, double y1, double x2, double y2, int dir) =>
            l.Add(("A", new[] { cx, cy, x1, y1, x2, y2, dir }));

        // ------------------------------------------------------------------
        // Step 2: linear pattern along +Y
        // ------------------------------------------------------------------

        Feature PatternSheet(InsertGeometry g, Feature seed)
        {
            _doc.ClearSelection2(true);
            // Direction reference (mark 1) then feature to pattern (mark 4).
            SelectByName("Top Plane", "PLANE", 1);
            seed.Select2(true, 4);
            var f = _fm.FeatureLinearPattern5(
                g.PatternCount, g.Pitch * MM, 1, 10 * MM,
                false, false, "NULL", "NULL",
                false, false,
                false, false, true, true,
                false, false, false, false, 0, 0,
                false, false);
            _doc.ClearSelection2(true);
            if (f == null) throw new InvalidOperationException("FeatureLinearPattern5 returned null.");
            return f;
        }

        // ------------------------------------------------------------------
        // Step 3: annular ring, revolved 180 deg about the X axis (sketch Y axis)
        // ------------------------------------------------------------------

        Feature BuildRing(InsertGeometry g)
        {
            // Sketch6 on Right Plane. Sketch X = model -Z, sketch Y = model Y.
            // The reference rectangle spans model Z in [-6.2, +0.1], i.e. sketch X in
            // [-0.1, 6.2], and model Y (radius) in [400, 458]. The revolve axis is the
            // sketch's horizontal centreline (sketch Y = 0) = model Z axis, so the ring
            // lies in the disk (XY) plane.
            SelectPlane("Right Plane");
            _sm.InsertSketch(true);
            _sm.AddToDB = true;
            var axis = (SketchSegment)_sm.CreateCenterLine(-300 * MM, 0, 0, 300 * MM, 0, 0);
            // CreateCornerRectangle normalizes the tiny negative X coordinate to zero
            // in this sketch context. Four explicit lines preserve the reference's
            // -0.1 mm edge and therefore the full 6.3 mm ring thickness.
            _sm.CreateLine(g.RingZmin * MM, g.RingInnerR * MM, 0, g.RingZmax * MM, g.RingInnerR * MM, 0);
            _sm.CreateLine(g.RingZmax * MM, g.RingInnerR * MM, 0, g.RingZmax * MM, g.RingOuterR * MM, 0);
            _sm.CreateLine(g.RingZmax * MM, g.RingOuterR * MM, 0, g.RingZmin * MM, g.RingOuterR * MM, 0);
            _sm.CreateLine(g.RingZmin * MM, g.RingOuterR * MM, 0, g.RingZmin * MM, g.RingInnerR * MM, 0);
            _sm.AddToDB = false;
            RenameActiveSketch("Sketch6");
            _sm.InsertSketch(true);
            _doc.ClearSelection2(true);
                        var ringSketch = LastSketchFeature();
                        foreach (var line in SwSession.DescribeSketch(ringSketch)) Log.Info("generated ring " + line.Trim());

            // Select the sketch (mark 0) then the centreline as axis (mark 16).
            SelectSketch("Sketch6", 0);
            if (!axis.Select4(true, SelData(16)))
                throw new InvalidOperationException("Could not select revolve centreline.");
            var f = _fm.FeatureRevolve2(
                false, true, false, false, false, false,
                (int)swEndConditions_e.swEndCondMidPlane, 0,
                Math.PI, 0,
                false, false, 0, 0,
                0, 0, 0,
                false, false, true);
            _doc.ClearSelection2(true);
            if (f == null) throw new InvalidOperationException("FeatureRevolve2 returned null.");
            return f;
        }

        // ------------------------------------------------------------------
        // Step 4: intersect pattern bodies with the ring
        // ------------------------------------------------------------------

        Feature IntersectSheetWithRing()
        {
            var part = (PartDoc)_doc;
            var bodies = ((object[])part.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<Body2>().ToList();
            Log.Info($"Bodies before combine: {bodies.Count}");
            // The ring is the simple 6-face body; the corrugated sheet has hundreds.
            Body2 ring = bodies.OrderBy(b => b.GetFaceCount()).First();
            var tools = bodies.Where(b => !ReferenceEquals(b, ring)).ToList();
            Log.Info($"Ring faces={ring.GetFaceCount()}, tool bodies={tools.Count}");

            // The reference result is the corrugated sheet clipped by the annulus:
                        // 50 small bodies, with no leftover ring. Select ring as main, sheet as tool.
                        var sheetBody = tools.Single();
            _doc.ClearSelection2(true);
                        if (!_ext.SelectByID2(ring.Name, "SOLIDBODY", 0, 0, 0, false, 1, null, 0))
                            throw new InvalidOperationException($"Could not select main ring body '{ring.Name}'.");
                        if (!_ext.SelectByID2(sheetBody.Name, "SOLIDBODY", 0, 0, 0, true, 2, null, 0))
                            throw new InvalidOperationException($"Could not select sheet tool body '{sheetBody.Name}'.");
                        var f = _fm.InsertCombineFeature((int)swBodyOperationType_e.SWBODYCUT, null, new Body2[0]);
            _doc.ClearSelection2(true);
            if (f == null) throw new InvalidOperationException("InsertCombineFeature(subtract) returned null.");
            return f;
        }

        // Keep the ten bodies that overlap the prototype Y band. The reference
        // uses a Delete/Keep Body feature here, before trimming the band edges.
        void KeepProtoBodies(InsertGeometry g)
        {
            double y0 = g.BandCenterY - g.BandWidthY / 2;
            double y1 = g.BandCenterY + g.BandWidthY / 2;
            var part = (PartDoc)_doc;
            var bodies = ((object[])part.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<Body2>().ToList();
            var keep = bodies.Where(b =>
            {
                var box = (double[])b.GetBodyBox();
                // Exclude the leftover ring/tool body; only small insert bodies
                // whose Y extent intersects the prototype band are retained.
                return b.GetFaceCount() < 100 && box[4] >= y0 * MM && box[1] <= y1 * MM;
            }).ToList();
            Log.Info($"Keeping {keep.Count} of {bodies.Count} intersected bodies.");
            if (keep.Count != 10) Log.Info($"Reference keeps 10 bodies; current geometric selection gives {keep.Count}.");
            _doc.ClearSelection2(true);
            foreach (var b in keep) b.Select2(true, SelData(0));
            var f = _fm.InsertDeleteBody2(true);
            _doc.ClearSelection2(true);
            if (f == null) throw new InvalidOperationException("InsertDeleteBody2(keep proto bodies) returned null.");
            Rename(f, "Body-Delete/Keep 2 - keep only the proto disk insert bodies");
        }

        // ------------------------------------------------------------------
        // Step 5: keep only the Y band (Cut-Extrude, flip side, through all)
        // ------------------------------------------------------------------

        Feature TrimToYBand(InsertGeometry g)
        {
            double y0 = g.BandCenterY - g.BandWidthY / 2, y1 = g.BandCenterY + g.BandWidthY / 2;
            SelectPlane("Front Plane");
            _sm.InsertSketch(true);
            _sm.AddToDB = true;
            _sm.CreateCornerRectangle(-500 * MM, y0 * MM, 0, 500 * MM, y1 * MM, 0);
            _sm.AddToDB = false;
            RenameActiveSketch("Sketch14");
            _sm.InsertSketch(true);
            _doc.ClearSelection2(true);

            SelectSketch("Sketch14");
            var f = _fm.FeatureCut4(
                false, true, false,
                (int)swEndConditions_e.swEndCondThroughAll, (int)swEndConditions_e.swEndCondThroughAll,
                0, 0,
                false, false, false, false, 0, 0,
                false, false, false, false,
                false, false, true, false, false, false,
                (int)swStartConditions_e.swStartSketchPlane, 0, false, false);
            _doc.ClearSelection2(true);
            if (f == null) throw new InvalidOperationException("FeatureCut4(Y band) returned null.");
            return f;
        }

        List<ArcBody> GetArcBodies(InsertGeometry g)
                {
                    var result = new List<ArcBody>();
                    var bodies = ((object[])((PartDoc)_doc).GetBodies2((int)swBodyType_e.swSolidBody, false))
                        .Cast<Body2>().ToList();
                    foreach (var body in bodies)
                    {
                        var box = (double[])body.GetBodyBox();
                        double cx = (box[0] + box[3]) * 500.0;
                        if (Math.Abs(cx) < 1.0) continue;
                        double yMin = box[1] * 1000.0;
                        double yMax = box[4] * 1000.0;
                        int index;
                        if (yMin < 171.0) index = 0;
                        else if (yMax > 245.0 && yMin > 228.0) index = g.UpperCloseOutArcIndex;
                        else index = (int)Math.Round((yMin - g.FirstArcY) / g.ArcPitchY);
                        if (index < 0 || index > g.UpperCloseOutArcIndex) continue;
                        var side = cx > 0 ? ArcSide.Right : ArcSide.Left;
                        result.Add(new ArcBody
                {
                            Side = side,
                            Index = index,
                            Body = body,
                            IsCloseOut = index < g.FirstMainArcIndex || index > g.LastMainArcIndex,
                            // arc_right alternates thru/not-thru; arc_left has opposite parity.
                            ThruShell = side == ArcSide.Right ? index % 2 == 0 : index % 2 != 0
                        });
                    }
                    if (result.Count != 2 * (g.UpperCloseOutArcIndex + 1))
                        throw new InvalidOperationException($"Expected {2 * (g.UpperCloseOutArcIndex + 1)} arc bodies, found {result.Count}.");
                    return result;
                }

                void ShellProtoBodies(InsertGeometry g)
                {
                    var arcBodies = GetArcBodies(g);
                    // Main right sequence, right close-outs, then the corresponding left set.
                    // Names are reference-compatible for the current five-position layout;
                    // the same ordering extends by increasing the arc-index bounds.
                    var order = arcBodies
                        .OrderBy(b => b.Side == ArcSide.Right ? 0 : 1)
                        .ThenBy(b => b.IsCloseOut ? 1 : 0)
                        .ThenBy(b => b.Index)
                        .ToList();
                    var referenceNames = new Dictionary<string, string>
                    {
                        ["arc_right[1]"] = "Shell1",
                        ["arc_right[2]"] = "Shell12",
                        ["arc_right[3]"] = "Shell11",
                        ["arc_right[0]"] = "Shell38",
                        ["arc_right[4]"] = "Shell39",
                        ["arc_left[1]"] = "Shell35",
                        ["arc_left[2]"] = "Shell37",
                        ["arc_left[3]"] = "Shell36",
                        ["arc_left[0]"] = "Shell40",
                        ["arc_left[4]"] = "Shell41"
                    };
                    foreach (var arc in order)
                    {
                        string itemName = referenceNames.TryGetValue(arc.Label, out string referenceName)
                            ? referenceName
                            : $"Shell_{arc.Label}";
                        var body = arc.Body;
                        var bodyBox = (double[])body.GetBodyBox();
                        var faces = ((object[])body.GetFaces()).Cast<Face2>().ToList();
                        var remove = faces.Where(f =>
                        {
                            var surf = (Surface)f.GetSurface();
                            if (!surf.IsCylinder()) return false;
                            var fb = (double[])f.GetBox();
                            double xEdge = arc.Side == ArcSide.Right ? bodyBox[0] : bodyBox[3];
                            double faceEdge = arc.Side == ArcSide.Right ? fb[0] : fb[3];
                            return Math.Abs(faceEdge - xEdge) < 0.00001 &&
                                   (fb[3] - fb[0]) * 1000 < 20;
                        }).ToList();

                        if (arc.ThruShell)
                        {
                            var opposing = faces.Where(f =>
                            {
                                var surf = (Surface)f.GetSurface();
                                if (!surf.IsCylinder()) return false;
                                var fb = (double[])f.GetBox();
                                double xEdge = arc.Side == ArcSide.Right ? bodyBox[3] : bodyBox[0];
                                double faceEdge = arc.Side == ArcSide.Right ? fb[3] : fb[0];
                                return Math.Abs(faceEdge - xEdge) < 0.00001 &&
                                       (fb[3] - fb[0]) * 1000 < 20;
                            }).ToList();
                            remove.AddRange(opposing);
                }
                        remove = remove.Distinct().ToList();
                        if (remove.Count != (arc.ThruShell ? 2 : 1))
                            throw new InvalidOperationException($"{arc.Label}: expected {(arc.ThruShell ? 2 : 1)} shell faces, found {remove.Count}.");

                        Log.Info($"{itemName}: {arc.Label}, thru={arc.ThruShell}, removing {remove.Count} faces.");
                        _doc.ClearSelection2(true);
                        foreach (var face in remove) ((Entity)face).Select4(true, SelData(1));
                        _doc.InsertFeatureShell(0.8 * MM, false);
                        _doc.ClearSelection2(true);
                        var created = SwSession.TopLevelFeatures(_doc).LastOrDefault(f => f.GetTypeName2() == "Shell");
                        if (created != null) Rename(created, itemName);
                    }
                }

                // ------------------------------------------------------------------
        // Step 6: rectangular cuts |X| < halfX, 0 < Y < 500, through all both
        // ------------------------------------------------------------------

        Feature TrimAtPosition(InsertGeometry g, double halfX)
        {
                    SelectPlane("Front Plane");
                    _sm.InsertSketch(true);
                    _sm.AddToDB = true;
                    _sm.CreateCornerRectangle(-halfX * MM, 0, 0, halfX * MM, g.PositionTrimYmax * MM, 0);
                    _sm.AddToDB = false;
                    _sm.InsertSketch(true);
                    _doc.ClearSelection2(true);
                    var sk = LastSketchFeature();

                    // Position 11 also trims the lower close-outs; position 13 also
                    // trims the upper close-outs. Position 12 affects only its main pair.
                    int mainIndex = halfX >= 374 ? g.FirstMainArcIndex :
                                    halfX >= 361 ? g.FirstMainArcIndex + 1 : g.LastMainArcIndex;
                    var affected = GetArcBodies(g).Where(b =>
                        b.Index == mainIndex ||
                        (mainIndex == g.FirstMainArcIndex && b.Index == 0) ||
                        (mainIndex == g.LastMainArcIndex && b.Index == g.UpperCloseOutArcIndex)).ToList();
                    Log.Info($"Position {halfX}: cutting {affected.Count} bodies: {string.Join(", ", affected.Select(b => b.Label))}");

                    if (!sk.Select2(false, 0))
                        throw new InvalidOperationException($"Could not select position sketch '{sk.Name}'.");
                    foreach (var arc in affected) arc.Body.Select2(true, SelData(0));

                    var f = _fm.FeatureCut4(
                        false, false, false,
                        (int)swEndConditions_e.swEndCondThroughAllBoth, (int)swEndConditions_e.swEndCondThroughAll,
                        0, 0,
                false, false, false, false, 0, 0,
                        false, false, false, false,
                        false, false, false, false, false, false,
                        (int)swStartConditions_e.swStartSketchPlane, 0, false, false);
            _doc.ClearSelection2(true);
                    if (f == null) throw new InvalidOperationException($"FeatureCut4(position {halfX}) returned null.");

                    // Scope is mandatory: restrict the cut to the intended arc bodies,
                    // then rebuild before selecting bodies for the next position.
                    var data = (ExtrudeFeatureData2)f.GetDefinition();
                    if (!data.AccessSelections(_doc, null))
                        throw new InvalidOperationException("Could not access position-cut selections.");
                    data.FeatureScope = true;
                    data.AutoSelect = false;
                    data.FeatureScopeBodies = affected.Select(a => a.Body).ToArray();
                    data.ReleaseSelectionAccess();
                    if (!f.ModifyDefinition(data, _doc, null))
                        throw new InvalidOperationException("Could not set position-cut feature scope.");
                    _doc.EditRebuild3();
            return f;
        }

        Feature BuildJoiningPlate(InsertGeometry g, bool top)
                {
                    double y0 = g.BandCenterY - g.BandWidthY / 2;
                    double y1 = g.BandCenterY + g.BandWidthY / 2;
                    double z = top ? 0.1 : -6.2;
                    SelectPlane("Front Plane");
                    _sm.InsertSketch(true);
                    _sm.AddToDB = true;

                    // Two independent stepped profiles, one on each side of the YZ plane.
                    // Coordinates are model X/Y in millimetres, mapped onto the plate sketch.
                    for (int sign = -1; sign <= 1; sign += 2)
                    {
                        double outerX0 = sign * 425.1763;
                        double outerX1 = sign * 385.84;
                        if (top)
                        {
                            PlateLine(sign * 355, y1, sign * 355, 216.2562, z);
                            PlateLine(sign * 355, 216.2562, sign * 378, 216.2562, z);
                            PlateLine(sign * 378, 216.2562, sign * 378, y0, z);
                            PlateLine(sign * 378, y0, outerX0, y0, z);
                            PlateArc(outerX0, y0, outerX1, y1, z, sign > 0 ? 1 : -1);
                            PlateLine(outerX1, y1, sign * 355, y1, z);
                        }
                        else
                        {
                            PlateLine(sign * 378, y0, sign * 378, 198.9126, z);
                            PlateLine(sign * 378, 198.9126, sign * 365, 198.9126, z);
                            PlateLine(sign * 365, 198.9126, sign * 365, 233.8421, z);
                            PlateLine(sign * 365, 233.8421, sign * 355, 233.8421, z);
                            PlateLine(sign * 355, 233.8421, sign * 355, y1, z);
                            PlateLine(sign * 355, y1, outerX1, y1, z);
                            PlateArc(outerX0, y0, outerX1, y1, z, sign > 0 ? 1 : -1);
                            PlateLine(sign * 378, y0, outerX0, y0, z);
                        }
                    }
                    var plateSketch = (Sketch)_sm.ActiveSketch;
                                        foreach (var line in SwSession.DescribeSketch((Feature)((dynamic)plateSketch))) Log.Info("plate transform " + line.Trim());
                                        var plateFeature = (Feature)((dynamic)plateSketch);
                                        plateFeature.Name = top ? "Sketch18" : "Sketch15";
                                        _sm.AddToDB = false;
                    _sm.InsertSketch(true);
                    _doc.ClearSelection2(true);
                                        var sk = plateFeature;
                    Log.Info($"{(top ? "Top" : "Bottom")} plate contours={plateSketch.GetSketchContourCount()} regions={plateSketch.GetSketchRegionCount()}");
                    foreach (var line in SwSession.DescribeSketch(sk)) Log.Info("plate " + line.Trim());
                    if (!sk.Select2(false, 0))
                        throw new InvalidOperationException($"Could not select {(top ? "top" : "bottom")} plate sketch.");

                    var f = _fm.FeatureExtrusion3(
                                            true, false, !top,
                        (int)swEndConditions_e.swEndCondBlind, (int)swEndConditions_e.swEndCondThroughAll,
                        1 * MM, 0,
                        false, false, false, false, 0, 0,
                        false, false, false, false,
                        true, false, false,
                                            (int)swStartConditions_e.swStartOffset, Math.Abs(z) * MM, z < 0);
                    _doc.ClearSelection2(true);
                    if (f == null) throw new InvalidOperationException($"Joining plate extrusion returned null (top={top}).");
                    return f;
                }

                void PlateLine(double x1, double y1, double x2, double y2, double z)
                {
                    // Sketch coordinates are local to the offset plane; its Z origin is
                    // supplied by the reference plane, so sketch Z must be zero.
                    _sm.CreateLine(x1 * MM, y1 * MM, 0, x2 * MM, y2 * MM, 0);
                }

                void PlateArc(double x1, double y1, double x2, double y2, double z, int direction)
                {
                    // A three-point arc fixes the short R458 branch explicitly. The
                    // midpoint is on the same circle, between the two endpoints.
                    double a1 = Math.Atan2(y1, x1);
                    double a2 = Math.Atan2(y2, x2);
                    double delta = a2 - a1;
                    while (delta > Math.PI) delta -= 2 * Math.PI;
                    while (delta < -Math.PI) delta += 2 * Math.PI;
                    double middle = a1 + delta / 2;
                    double xm = 458 * Math.Cos(middle);
                    double ym = 458 * Math.Sin(middle);
                    var arc = _sm.Create3PointArc(x1 * MM, y1 * MM, 0,
                        x2 * MM, y2 * MM, 0, xm * MM, ym * MM, 0);
                    if (arc == null) throw new InvalidOperationException("Could not create R458 joining-plate arc.");
                    var sketchArc = arc as SketchArc;
                    if (sketchArc != null)
                    {
                        var start = (SketchPoint)sketchArc.GetStartPoint2();
                        var end = (SketchPoint)sketchArc.GetEndPoint2();
                        Log.Info($"R458 arc: ({start.X * 1000:0.###},{start.Y * 1000:0.###}) -> " +
                                 $"({end.X * 1000:0.###},{end.Y * 1000:0.###}), dir={sketchArc.GetRotationDir()}, " +
                                 $"length={((SketchSegment)sketchArc).GetLength() * 1000:0.###} mm");
                    }
                }

                void NameJoinedBodies()
                {
                    var bodies = ((object[])((PartDoc)_doc).GetBodies2((int)swBodyType_e.swSolidBody, false))
                        .Cast<Body2>().ToList();
                    if (bodies.Count != 4)
                        throw new InvalidOperationException($"Expected four joined bodies, found {bodies.Count}.");
                    foreach (var body in bodies)
                    {
                        var box = (double[])body.GetBodyBox();
                        double cx = (box[0] + box[3]) * 500.0;
                        double cz = (box[2] + box[5]) * 500.0;
                        string name = cx < 0
                            ? (cz < -3.5 ? "BOT-L" : "TOP-L")
                            : (cz < -3.5 ? "BOT-R" : "TOP-R");
                        body.Name = name;
                        Log.Info($"Joined body renamed {name}: X center={cx:0.###} mm, Z center={cz:0.###} mm.");
                    }
                }

                void CreateSingleBodyExportConfigurations()
        {
            string[] names = { "BOT-L", "BOT-R", "TOP-L", "TOP-R" };
                    string[] allConfigs = new[] { "Default" }.Concat(names).ToArray();
            var keepFeatures = new Dictionary<string, Feature>();

                    // Create every derived configuration before creating any Keep feature.
            foreach (var name in names)
            {
                        var config = SwSession.AddDerivedConfig(_doc, name, "Default",
                            $"Keep only the {name} solid body for export.");
                        if (config == null) throw new InvalidOperationException($"Could not create derived configuration {name}.");
                    }

                    foreach (var name in names)
                    {
                        if (!SwSession.ShowConfig(_doc, name))
                            throw new InvalidOperationException($"Could not activate derived configuration {name}.");

                _doc.ClearSelection2(true);
                        NamedBody(name).Select2(true, SelData(0));
                var keep = _fm.InsertDeleteBody2(true);
                _doc.ClearSelection2(true);
                if (keep == null) throw new InvalidOperationException($"Could not create Keep {name} feature.");
                Rename(keep, $"Keep {name}");
                keepFeatures[name] = keep;

                        // Suppress in Default and the other three configurations, then
                        // explicitly unsuppress in this feature's own configuration.
                        var otherConfigs = allConfigs.Where(c => c != name).ToArray();
                keep.SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature,
                            (int)swInConfigurationOpts_e.swAllConfiguration, otherConfigs);
                        keep.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                            (int)swInConfigurationOpts_e.swThisConfiguration, new[] { name });
            }

            if (!SwSession.ShowConfig(_doc, "Default"))
                throw new InvalidOperationException("Could not restore Default configuration.");
            _doc.EditRebuild3();

            // Verify the actual per-configuration suppression states.
            foreach (var name in names)
            {
                if (!SwSession.ShowConfig(_doc, name))
                    throw new InvalidOperationException($"Could not activate {name} for Keep-feature verification.");
                var states = names.ToDictionary(expected => expected, expected =>
                {
                    var feature = SwSession.TopLevelFeatures(_doc)
                        .FirstOrDefault(f => f.Name == $"Keep {expected}");
                    if (feature == null)
                        throw new InvalidOperationException($"Keep {expected} was not found while verifying {name}.");
                    return feature.IsSuppressed();
                });
                foreach (var expected in names)
                {
                    bool shouldBeSuppressed = expected != name;
                    if (states[expected] != shouldBeSuppressed)
                        throw new InvalidOperationException(
                            $"Keep {expected} has wrong suppression in {name}: suppressed={states[expected]}, expected={shouldBeSuppressed}.");
                }
                int bodyCount = ((object[])((PartDoc)_doc).GetBodies2((int)swBodyType_e.swSolidBody, false)).Length;
                Log.Info($"{name}: Keep {name} unsuppressed; other Keep features suppressed; solid bodies={bodyCount}.");
            }

            if (!SwSession.ShowConfig(_doc, "Default"))
                throw new InvalidOperationException("Could not restore Default after verification.");
            _doc.EditRebuild3();
            Log.Info("Created derived single-body configurations: BOT-L, BOT-R, TOP-L, TOP-R; Default restored.");
        }

        void ApplyJoinedBodyAppearances(InsertGeometry g)
                {
                    foreach (var name in new[] { "TOP-R", "TOP-L", "BOT-R", "BOT-L" })
                    {
                        var body = NamedBody(name);
                        var rgb = name.StartsWith("TOP-", StringComparison.Ordinal) ? g.TopBodyRgb : g.BottomBodyRgb;
                        if (rgb == null || rgb.Length != 3 || rgb.Any(c => c < 0 || c > 255))
                            throw new InvalidOperationException($"RGB appearance for {name} must contain three values from 0 to 255.");

                        // Apply appearance directly to the Body2 object. The
                        // MaterialPropertyValues2 array is RGB, ambient, diffuse,
                        // specular, spread, transparency, emission, reflection.
                        body.MaterialPropertyValues2 = new double[]
                        {
                            rgb[0] / 255.0, rgb[1] / 255.0, rgb[2] / 255.0,
                            1.0, 1.0, 0.3, 0.6, 0.0, 0.0, 0.0
                        };
                        var actual = (double[])body.MaterialPropertyValues2;
                        Log.Info($"{name}: body appearance values=[{string.Join(", ", actual.Select(v => v.ToString("0.###")))}]");
                    }
                }

                Body2 NamedBody(string name)
                {
                    var body = ((object[])((PartDoc)_doc).GetBodies2((int)swBodyType_e.swSolidBody, false))
                        .Cast<Body2>().SingleOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (body == null) throw new InvalidOperationException($"Named body '{name}' was not found.");
                    return body;
                }

                Feature BuildInletBosses(InsertGeometry g)
                        {
                            // Reference Boss-Extrude1 - inlet bosses: one shared feature,
                            // 3.5 mm blind in direction 1 and Through Next in direction 2.
                            // The reference sketch normal points -Z, so its blind
                            // direction 1 extrudes downward to z=-9.7. Our Front-Plane
                            // sketch has normal +Z, so reverse both directions: blind
                            // 3.5 mm goes down and Through Next goes up into the body.
                            var targets = new[]
                            {
                                new { Position = 12, Center = InletCenter(12), Body = NamedBody("BOT-L") },
                                new { Position = 11, Center = InletCenter(11), Body = NamedBody("TOP-R") },
                                new { Position = 13, Center = InletCenter(13), Body = NamedBody("TOP-R") }
                            };
                            SelectPlane("Front Plane");
                            _sm.InsertSketch(true);
                            _sm.AddToDB = true;
                    double radius = g.InletBossOuterDiameter / 2;
                    foreach (var target in targets)
                        _sm.CreateCircle(target.Center.x * MM, target.Center.y * MM, 0,
                            (target.Center.x + radius) * MM, target.Center.y * MM, 0);
                            _sm.AddToDB = false;
                            var sketch = (Sketch)_sm.ActiveSketch;
                            var feature = (Feature)((dynamic)sketch);
                    feature.Name = "Sketch12";
                            _sm.InsertSketch(true);
                            _doc.ClearSelection2(true);
                            if (!feature.Select2(false, 0))
                                throw new InvalidOperationException("Could not select inlet-boss sketch.");
                            Log.Info("Boss sketch transform: " + SketchTransformText(_sm.ActiveSketch));
                    var scopedBodies = targets.Select(t => t.Body).Distinct().ToList();
                    foreach (var body in scopedBodies)
                        _ext.SelectByID2(body.Name, "SOLIDBODY", 0, 0, 0, true, 0, null, 0);
                    var f = _fm.FeatureExtrusion3(
                        true, true, true,
                                (int)swEndConditions_e.swEndCondBlind, (int)swEndConditions_e.swEndCondThroughNext,
                                3.5 * MM, 0,
                                false, false, false, false, 0, 0,
                                false, false, false, false,
                                true, false, false,
                        (int)swStartConditions_e.swStartOffset, 6.2 * MM, true);
                            _doc.ClearSelection2(true);
                    if (f == null) throw new InvalidOperationException("Inlet boss extrusion returned null.");
                    var scope = (ExtrudeFeatureData2)f.GetDefinition();
                    scope.AccessSelections(_doc, null);
                    scope.FeatureScope = true;
                    scope.AutoSelect = false;
                    scope.Merge = true;
                    scope.BothDirections = true;
                    scope.ReverseDirection = true;
                    scope.SetEndCondition(false, (int)swEndConditions_e.swEndCondThroughNext);
                    scope.FeatureScopeBodies = scopedBodies.ToArray();
                    scope.ReleaseSelectionAccess();
                    if (!f.ModifyDefinition(scope, _doc, null))
                        throw new InvalidOperationException("Could not set inlet-boss feature scope.");
                    _doc.EditRebuild3();
                    Log.Definition("inlet boss", (Feature)f);
                    Rename(f, "Boss-Extrude1 - inlet bosses");
                    foreach (var line in SwSession.DescribeBodies(_doc)) Log.Info("post-boss " + line.Trim());
                            return f;
                        }

                        Feature BuildInletHoles(InsertGeometry g)
                        {
                            // Hole must run from one circular boss face to the opposite
                            // circular face only: 3.5 + (boss depth into the body).
                            // The boss blind segment is 3.5 mm below z=-6.2 (to z=-9.7);
                            // the ThroughNext segment runs up to the first wall face, at
                            // most to z=-6.2. A blind cut from z=-9.7 up to z=-6.2 with
                            // a margin removes exactly the boss cylinder without
                            // touching the far wall, reproducing ThroughNext reliably.
                            var targets = new[]
                            {
                                new { Position = 12, Center = InletCenter(12), Body = NamedBody("BOT-L") },
                                new { Position = 11, Center = InletCenter(11), Body = NamedBody("TOP-R") },
                                new { Position = 13, Center = InletCenter(13), Body = NamedBody("TOP-R") }
                            };
                            const double depth = 3.51; // 3.5 mm boss + 0.01 to break through
                            SelectPlane("Front Plane");
                            _sm.InsertSketch(true);
                            _sm.AddToDB = true;
                            foreach (var target in targets)
                            {
                                double radius = g.InletHoleDiameterAt(target.Position) / 2;
                                Log.Info($"Inlet hole at position {target.Position}: diameter={2 * radius:0.###} mm");
                                _sm.CreateCircle(target.Center.x * MM, target.Center.y * MM, 0,
                                    (target.Center.x + radius) * MM, target.Center.y * MM, 0);
                            }
                            _sm.AddToDB = false;
                            var sketch = (Sketch)_sm.ActiveSketch;
                            var feature = (Feature)((dynamic)sketch);
                            feature.Name = "Sketch13";
                            _sm.InsertSketch(true);
                            _doc.ClearSelection2(true);
                            if (!feature.Select2(false, 0)) throw new InvalidOperationException("Could not select inlet-hole sketch.");
                            // Blind cut from the -Z-most boss face (start offset 9.7
                            // below the Front Plane) going +Z only: through the boss
                            // cylinder and the first wall. NEVER through-all — the cut
                            // must stop at the far face of the boss. Direction and end
                            // condition are fixed in the definition below because the
                            // creation call locks direction 1 to -Z.
                            var f = _fm.FeatureCut4(
                                false, false, false,
                                (int)swEndConditions_e.swEndCondThroughAllBoth, (int)swEndConditions_e.swEndCondThroughAll,
                                0, 0,
                                false, false, false, false, 0, 0,
                                false, false, false, false,
                                false, false, false, false, false, false,
                                (int)swStartConditions_e.swStartOffset, 9.7 * MM, true, false);
                            _doc.ClearSelection2(true);
                            if (f == null) throw new InvalidOperationException("Inlet-hole cut returned null.");
                            // Step 1: set the body scope exactly as in the reference and
                            // as was done successfully for the boss feature.
                            var scope = (ExtrudeFeatureData2)f.GetDefinition();
                            scope.AccessSelections(_doc, null);
                            scope.FeatureScope = true;
                            scope.AutoSelect = false;
                            scope.FeatureScopeBodies = targets.Select(t => t.Body).ToArray();
                            scope.ReleaseSelectionAccess();
                            if (!f.ModifyDefinition(scope, _doc, null))
                                throw new InvalidOperationException("Could not set inlet-hole feature scope (body scope).");
                            _doc.EditRebuild3();
                            // Step 2: cut direction 1 = Up To Next (+Z): starts at the
                            // -Z-most circular boss face (start offset 9.7 below Front
                            // Plane) and ends at the next face — the opposite circular
                            // face of the cylindrical boss. Only one wall is cut.
                            var dir = (ExtrudeFeatureData2)f.GetDefinition();
                            dir.AccessSelections(_doc, null);
                            dir.BothDirections = false;
                            dir.ReverseDirection = true;
                            dir.SetEndCondition(true, (int)swEndConditions_e.swEndCondUpToNext);
                            dir.ReleaseSelectionAccess();
                            if (!f.ModifyDefinition(dir, _doc, null))
                                throw new InvalidOperationException("Could not set inlet-hole cut direction/depth.");
                            _doc.EditRebuild3();
                            var holeDefinition = (ExtrudeFeatureData2)f.GetDefinition();
                            holeDefinition.AccessSelections(_doc, null);
                            Log.Info($"Generated inlet-hole definition: end1={(swEndConditions_e)holeDefinition.GetEndCondition(true)} " +
                                     $"depth={holeDefinition.GetDepth(true) * 1000:0.###} both={holeDefinition.BothDirections} " +
                                     $"reverse={holeDefinition.ReverseDirection} scopeBodies={holeDefinition.GetFeatureScopeBodiesCount()}");
                            holeDefinition.ReleaseSelectionAccess();
                            Log.Info("Inlet holes: Up To Next +Z from the -Z-most circular boss face (one wall only).");
                            return f;
                        }

                        Feature BuildInletClearances(InsertGeometry g)
                        {
                            SelectPlane("Front Plane");
                            _sm.InsertSketch(true);
                            _sm.AddToDB = true;
                            double radius = g.InletClearanceHoleDiameter / 2;
                            foreach (int position in new[] { 11, 13 })
                            {
                                var c = InletCenter(position);
                                _sm.CreateCircle(c.x * MM, c.y * MM, 0, (c.x + radius) * MM, c.y * MM, 0);
                            }
                            _sm.AddToDB = false;
                            var sketch = (Sketch)_sm.ActiveSketch;
                            var feature = (Feature)((dynamic)sketch);
                            feature.Name = "Sketch19";
                            _sm.InsertSketch(true);
                            _doc.ClearSelection2(true);
                            if (!feature.Select2(false, 0)) throw new InvalidOperationException("Could not select inlet-clearance sketch.");
                                                        // BOT-R is the largest-X, smallest-Z body. Its
                                                        // clearance holes allow the TOP-R bosses to pass through.
                                                        var clearanceBodies = new[] { NamedBody("BOT-R") };
                                                        foreach (var body in clearanceBodies) body.Select2(true, SelData(0));
                                                        Log.Info($"Inlet-clearance scope: {string.Join(", ", clearanceBodies.Select(b => b.Name))}");
                            var f = _fm.FeatureCut4(
                                false, false, false,
                                (int)swEndConditions_e.swEndCondThroughAllBoth, (int)swEndConditions_e.swEndCondThroughAll,
                                0, 0,
                                false, false, false, false, 0, 0,
                                false, false, false, false,
                                false, false, false, false, false, false,
                                (int)swStartConditions_e.swStartOffset, 7.2 * MM, true, false);
                            _doc.ClearSelection2(true);
                            if (f == null) throw new InvalidOperationException("Inlet-clearance cut returned null.");
                            var scope = (ExtrudeFeatureData2)f.GetDefinition();
                            scope.AccessSelections(_doc, null);
                            scope.FeatureScope = true;
                            scope.AutoSelect = false;
                            scope.FeatureScopeBodies = clearanceBodies;
                            scope.ReleaseSelectionAccess();
                            if (!f.ModifyDefinition(scope, _doc, null))
                                throw new InvalidOperationException("Could not set inlet-clearance feature scope.");
                            _doc.EditRebuild3();
                            return f;
                        }

                        static string SketchTransformText(Sketch sketch)
                        {
                            if (sketch == null) return "(no active sketch)";
                            var t = (MathTransform)sketch.ModelToSketchTransform;
                            if (t == null) return "(no transform)";
                            var d = (double[])t.ArrayData;
                            // ModelToSketch maps model->sketch; the sketch normal in model
                            // space is the third ROW of the inverse. Show the raw 4x4 for diagnosis.
                            return $"m=({d[0]:0.##},{d[1]:0.##},{d[2]:0.##}) ({d[4]:0.##},{d[5]:0.##},{d[6]:0.##}) " +
                                   $"({d[8]:0.##},{d[9]:0.##},{d[10]:0.##}) t=({d[12] * 1000:0.###},{d[13] * 1000:0.###},{d[14] * 1000:0.###})";
                        }

                        static (double x, double y) InletCenter(int position)
                        {
                            // Position 12 is on BOT-L (X<0). Positions 11 and 13
                            // are on TOP-R/BOT-R (X>0), mirrored across the YZ plane.
                            switch (position)
                            {
                                case 11: return (407.3544, 191.213);
                                case 12: return (-398.7326, 208.596);
                                case 13: return (389.1446, 225.979);
                                default: throw new ArgumentOutOfRangeException(nameof(position));
                            }
                        }

                        void ApplyFinishingFeatures(InsertGeometry g)
                        {
                            // External and internal fillets blunt the sharp corners at the
                            // widest edge of each approximately trapezoidal channel. All
                            // candidate edges are parallel to global X. The glue-joint
                            // chamfer is applied to the outer contour of the leading face,
                            // the YZ-parallel face nearest X=0.
                            var recipes = new[]
                            {
                                new { Name = "TOP-R", X = 1, Z = -9.7, External = "Fillet1", Internal = "Fillet14", Chamfer = "Chamfer5" },
                                new { Name = "BOT-R", X = 1, Z = -7.2, External = "Fillet2", Internal = "Fillet13", Chamfer = "Chamfer6" },
                                new { Name = "BOT-L", X = -1, Z = -9.7, External = "Fillet10", Internal = "Fillet15", Chamfer = "Chamfer3" },
                                new { Name = "TOP-L", X = -1, Z = -5.9, External = "Fillet4", Internal = "Fillet16", Chamfer = "Chamfer2" }
                            };
                            foreach (var recipe in recipes)
                            {
                                var body = NamedBody(recipe.Name);
                                var edges = ((object[])body.GetEdges()).Cast<Edge>().ToList();
                                Log.Info($"{recipe.Name}: body={body.Name}, edges={edges.Count}, z={recipe.Z}");

                                var external = edges.Where(e => IsExternalCornerEdge(e, recipe.Z) &&
                                    RayToX0Clear(body, e)).ToList();
                                Log.Info($"{recipe.External}: {recipe.Name}, external X-parallel edges={external.Count}");
                                // Snapshot external edge midpoints BEFORE filleting: the
                                // fillet feature invalidates (disconnects) these Edge COM
                                // objects, so the internal-edge pass must match against
                                // managed point data, not stale Edge references.
                                var externalMids = external
                                    .Select(XEdgeMidpoint)
                                    .Where(m => m != null)
                                    .Select(m => new { y = m[1] * 1000, z = m[2] * 1000 })
                                    .ToList();
                                CreateFillet(external, g.ExternalFilletRadius, recipe.External, recipe.Name);

                                body = NamedBody(recipe.Name);
                                edges = ((object[])body.GetEdges()).Cast<Edge>().ToList();
                                var internalEdges = edges.Where(e =>
                                {
                                    var m = XEdgeMidpoint(e);
                                    if (m == null) return false;
                                    double y = m[1] * 1000, z = m[2] * 1000;
                                    if (!IsInternalCornerEdge(e)) return false;
                                    // Necessary condition: within corrugation_fillet_radius
                                    // (Y/Z only) of a recorded external edge midpoint.
                                    return externalMids.Any(x =>
                                    {
                                        double dy = y - x.y, dz = z - x.z;
                                        return Math.Sqrt(dy * dy + dz * dz) <= g.BendRadius + 0.05;
                                    });
                                }).ToList();
                                Log.Info($"{recipe.Internal}: {recipe.Name}, internal X-parallel edges={internalEdges.Count}");
                                CreateFillet(internalEdges, g.InternalFilletRadius, recipe.Internal, recipe.Name);

                                body = NamedBody(recipe.Name);
                                edges = ((object[])body.GetEdges()).Cast<Edge>().ToList();
                                var chamferEdges = LeadingContourEdges(body, edges, recipe.X);
                                Log.Info($"{recipe.Chamfer}: {recipe.Name}, leading-contour edges={chamferEdges.Count}");
                                _doc.ClearSelection2(true);
                                foreach (var edge in chamferEdges) ((Entity)edge).Select4(true, SelData(0));
                                var chamfer = _fm.InsertFeatureChamfer(2, 0,
                                    g.GlueJointChamferLengthX * MM, g.GlueJointChamferHeightY * MM, 0, 0, 0, 0);
                                _doc.ClearSelection2(true);
                                if (chamfer == null) throw new InvalidOperationException($"Chamfer failed for {recipe.Name}.");
                                Rename(chamfer, recipe.Chamfer);
                            }
                        }

                        Body2 FindFinishedBody(int side, double z)
                        {
                            return ((object[])((PartDoc)_doc).GetBodies2((int)swBodyType_e.swSolidBody, false))
                                .Cast<Body2>().Single(b =>
                                {
                                    var box = (double[])b.GetBodyBox();
                                    double cx = (box[0] + box[3]) * 500.0;
                                    return Math.Sign(cx) == side && Math.Abs(box[2] * 1000 - z) < 0.2;
                                });
                        }

                        void CreateFillet(List<Edge> edges, double radius, string name, string bodyName)
                        {
                            if (edges.Count == 0) throw new InvalidOperationException($"No {name} edges found for {bodyName}.");
                            foreach (var edge in edges)
                            {
                                if (TryGetXEdge(edge, out var p0, out var p1))
                                    Log.Info($"{name} edge: ({p0[0] * 1000:0.###},{p0[1] * 1000:0.###},{p0[2] * 1000:0.###}) -> " +
                                             $"({p1[0] * 1000:0.###},{p1[1] * 1000:0.###},{p1[2] * 1000:0.###})");
                            }
                            // Steps 0-5 are authoritative. Never probe, retest, or
                            // substitute edges after the validated selection is made.
                            var fillet = TryFillet(edges, radius);
                            if (fillet == null)
                                throw new InvalidOperationException($"Fillet {name} failed for {bodyName} using the Steps 0-5 selection.");
                            _doc.ClearSelection2(true);
                            Rename(fillet, name);
                        }

                        Feature TryFillet(List<Edge> edges, double radius)
                        {
                            // Create a simple constant-radius fillet from an explicit
                            // feature-data edge array. This avoids the legacy scalar
                            // IFeatureFillet calling convention and makes the edge set
                            // passed to SOLIDWORKS unambiguous.
                            var data = (SimpleFilletFeatureData2)_fm.CreateDefinition(
                                (int)swFeatureNameID_e.swFmFillet);
                            if (data == null) throw new InvalidOperationException("Could not create fillet feature data.");
                            data.DefaultRadius = radius * MM;
                            data.IsMultipleRadius = false;
                            data.OverflowType = (int)swFilletOverFlowType_e.swFilletOverFlowType_Default;
                            data.PropagateToTangentFaces = true;
                            data.RoundCorners = false;
                            data.OmitAttachedEdges = false;
                            data.AsymmetricFillet = false;
                            data.Edges = edges.ToArray();
                            Log.Info($"Fillet feature data: explicitEdges={edges.Count}, radius={radius:0.###} mm, overflow=Default, propagate=True.");
                            var fillet = _fm.CreateFeature(data);
                            _doc.ClearSelection2(true);
                            return fillet;
                        }

                        static bool MatchesXCoord(Edge edge, (double xmin, double xmax, double y, double z) coord)
                        {
                            if (!TryGetXEdge(edge, out var a0, out var a1)) return false;
                            return Math.Abs(Math.Min(a0[0], a1[0]) * 1000 - coord.xmin) < 0.01 &&
                                   Math.Abs(Math.Max(a0[0], a1[0]) * 1000 - coord.xmax) < 0.01 &&
                                   Math.Abs(a0[1] * 1000 - coord.y) < 0.01 &&
                                   Math.Abs(a0[2] * 1000 - coord.z) < 0.01;
                        }

                        // Step 3 heuristic. For a candidate edge:
                        //   3a: inner_endpoint = endpoint with the smallest |x|.
                        //   3b: is_really_inner_check_line = segment from inner_endpoint
                        //       to (x=0, y=inner.y, z=inner.z).
                        //   3c: if that segment intersects or touches the body at ANY
                        //       point other than inner_endpoint itself, disqualify.
                        // Works for both sides: the smallest-|x| endpoint is closest to
                        // the part center, and the ray always travels toward x = 0.
                        bool RayToX0Clear(Body2 body, Edge edge)
                        {
                            if (!TryGetXEdge(edge, out var p0, out var p1)) return false;
                            var inner = Math.Abs(p0[0]) <= Math.Abs(p1[0]) ? p0 : p1;
                            const double tol = 0.00005; // ~0.05 um on-face tolerance
                            const double startEps = 0.0001; // skip a hair past the endpoint
                            var faces = ((object[])body.GetFaces()).Cast<Face2>()
                                .Select(f => (Surface)f.GetSurface()).ToList();
                            int samples = 400;
                            for (int i = 1; i <= samples; i++)
                            {
                                double frac = (double)i / samples;
                                double px = inner[0] * (1.0 - frac);
                                if (Math.Abs(px - inner[0]) < startEps) continue;
                                foreach (var s in faces)
                                {
                                    var cp = (double[])s.GetClosestPointOn(px, inner[1], inner[2]);
                                    if (cp == null) continue;
                                    double dx = cp[0] - px, dy = cp[1] - inner[1], dz = cp[2] - inner[2];
                                    if (dx * dx + dy * dy + dz * dz < tol * tol) return false;
                                }
                            }
                            return true;
                        }

                        static bool TryGetXEdge(Edge edge, out double[] p0, out double[] p1)
                        {
                            p0 = null;
                            p1 = null;
                            var v0 = edge.GetStartVertex() as Vertex;
                            var v1 = edge.GetEndVertex() as Vertex;
                            if (v0 == null || v1 == null) return false;
                            p0 = v0.GetPoint() as double[];
                            p1 = v1.GetPoint() as double[];
                            if (p0 == null || p1 == null) return false;
                            return Math.Abs(p1[1] - p0[1]) < 0.00001 &&
                                   Math.Abs(p1[2] - p0[2]) < 0.00001 &&
                                   Math.Abs(p1[0] - p0[0]) > 0.001;
                        }

                        static bool IsExternalCornerEdge(Edge edge, double bodyMinZ)
                        {
                            if (!TryGetXEdge(edge, out var p0, out var p1)) return false;
                            var adjacent = edge.GetTwoAdjacentFaces2() as object[];
                            if (adjacent == null || adjacent.Length != 2) return false;
                            var faces = adjacent.Cast<Face2>().ToArray();
                            var surfaces = faces.Select(f => (Surface)f.GetSurface()).ToArray();
                            bool planeAndSweptArc = surfaces.Count(s => s.IsPlane()) == 1 &&
                                                    surfaces.Count(s => s.IsCylinder()) == 1;
                            if (!planeAndSweptArc) return false;
                            int planeIndex = surfaces[0].IsPlane() ? 0 : 1;
                            var planeNormal = (double[])faces[planeIndex].Normal;
                            bool parallelToXY = Math.Abs(planeNormal[0]) < 0.0001 &&
                                                Math.Abs(planeNormal[1]) < 0.0001 &&
                                                Math.Abs(Math.Abs(planeNormal[2]) - 1.0) < 0.0001;
                            if (!parallelToXY) return false;
                            // (Step 3 — the per-body ray-to-x0 emptiness check — is
                            // applied by the caller, which needs the body reference.)
                            return true;
                        }

                        static double[] XEdgeMidpoint(Edge edge)
                        {
                            if (!TryGetXEdge(edge, out var p0, out var p1)) return null;
                            return new[] { (p0[0] + p1[0]) / 2, (p0[1] + p1[1]) / 2, (p0[2] + p1[2]) / 2 };
                        }

                        static double EdgeDistanceMm(Edge first, Edge second)
                        {
                            if (!TryGetXEdge(first, out var a0, out var a1) ||
                                !TryGetXEdge(second, out var b0, out var b1)) return double.PositiveInfinity;
                            double dy = (a0[1] + a1[1] - b0[1] - b1[1]) * 500.0;
                            double dz = (a0[2] + a1[2] - b0[2] - b1[2]) * 500.0;
                            return Math.Sqrt(dy * dy + dz * dz);
                        }
                        static bool IsInternalCornerEdge(Edge edge)
                        {
                            if (!TryGetXEdge(edge, out var p0, out var p1)) return false;
                            var adjacent = edge.GetTwoAdjacentFaces2() as object[];
                            if (adjacent == null || adjacent.Length != 2) return false;
                            var faces = adjacent.Cast<Face2>().ToArray();
                            var surfaces = faces.Select(f => (Surface)f.GetSurface()).ToArray();
                            if (surfaces.Count(s => s.IsPlane()) != 1 || surfaces.Count(s => s.IsCylinder()) != 1)
                                return false;
                            int planeIndex = surfaces[0].IsPlane() ? 0 : 1;
                            var normal = (double[])faces[planeIndex].Normal;
                            if (Math.Abs(normal[0]) > 0.0001 || Math.Abs(normal[1]) > 0.0001 ||
                                Math.Abs(Math.Abs(normal[2]) - 1.0) > 0.0001) return false;
                            return true;
                        }

                        static List<Edge> LeadingContourEdges(Body2 body, List<Edge> edges, int side)
                        {
                            var box = (double[])body.GetBodyBox();
                            double leadingX = side > 0 ? box[0] : box[3];
                            var leadingFaces = ((object[])body.GetFaces()).Cast<Face2>().Where(face =>
                            {
                                var surface = (Surface)face.GetSurface();
                                if (!surface.IsPlane()) return false;
                                var fb = (double[])face.GetBox();
                                return Math.Abs(fb[0] - leadingX) < 0.00001 && Math.Abs(fb[3] - leadingX) < 0.00001;
                            }).ToList();
                            var result = new List<Edge>();
                            foreach (var face in leadingFaces)
                            {
                                var faceEdges = ((object[])face.GetEdges()).Cast<Edge>();
                                foreach (var edge in faceEdges)
                                    if (!result.Contains(edge)) result.Add(edge);
                            }
                            return result;
                        }

                        // ------------------------------------------------------------------
        // Selection / naming helpers
        // ------------------------------------------------------------------

        void SelectPlane(string name)
        {
            _doc.ClearSelection2(true);
            if (!SelectByName(name, "PLANE", 0))
                throw new InvalidOperationException($"Could not select plane '{name}'.");
        }

        bool SelectByName(string name, string type, int mark) =>
            _ext.SelectByID2(name, type, 0, 0, 0, mark != 0, mark, null, 0);

        void SelectSketch(string name, int mark = 0)
        {
            _doc.ClearSelection2(true);
            if (!_ext.SelectByID2(name, "SKETCH", 0, 0, 0, false, mark, null, 0))
                throw new InvalidOperationException($"Could not select sketch '{name}'.");
        }

        void SelectSketchSegmentByType(string sketchName, swSketchSegments_e type, bool construction, int mark)
        {
            var feat = SwSession.FindFeature(_doc, sketchName);
            var sk = (Sketch)feat.GetSpecificFeature2();
            foreach (SketchSegment s in (object[])sk.GetSketchSegments())
            {
                if ((swSketchSegments_e)s.GetType() == type && s.ConstructionGeometry == construction)
                {
                    s.Select4(true, SelData(mark));
                    return;
                }
            }
            throw new InvalidOperationException($"No {type} (construction={construction}) in '{sketchName}'.");
        }

        SelectData SelData(int mark)
        {
            var sd = (SelectData)_doc.SelectionManager.CreateSelectData();
            sd.Mark = mark;
            return sd;
        }

        void RenameActiveSketch(string name)
        {
            var sk = (Sketch)_sm.ActiveSketch;
            if (sk == null) return;
            var f = (Feature)((dynamic)sk);
            try { f.Name = name; } catch { /* set after InsertSketch via LastSketchFeature instead */ }
            _pendingSketchName = name;
        }
        string _pendingSketchName;

        Feature LastSketchFeature()
        {
            Feature last = null;
            foreach (var f in SwSession.TopLevelFeatures(_doc))
                if (f.GetTypeName2() == "ProfileFeature") last = f;
            if (last != null && _pendingSketchName != null)
            {
                last.Name = _pendingSketchName;
                _pendingSketchName = null;
            }
            return last;
        }

        static void Rename(Feature f, string name)
        {
            try { f.Name = name; } catch (Exception ex) { Log.Info($"rename to '{name}' failed: {ex.Message}"); }
        }

        void Check(string stage)
        {
            // Any sketch created since last check gets its pending name.
            LastSketchFeature();
            var bad = SwSession.FeaturesWithErrors(_doc);
            foreach (var b in SwSession.DescribeBodies(_doc)) Log.Info(b);
            if (bad.Count > 0)
            {
                foreach (var b in bad) Log.Error($"{stage}: {b}");
                throw new InvalidOperationException($"Rebuild errors {stage}.");
            }
            Log.Info($"OK {stage}");
        }
    }
}
