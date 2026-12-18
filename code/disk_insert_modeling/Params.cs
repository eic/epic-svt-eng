// Params.cs
// ---------------
// Key module-footprint parameters read from a YAML file. Units are millimeters.
// The values are loaded and validated at startup; the geometry rules that
// consume them are added separately in VariantBuilder.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace DiskInsertTool
{
    public class ModuleParams
    {
        [YamlMember(Alias = "module_length_x")]
        public double ModuleLengthX { get; set; }

        [YamlMember(Alias = "module_min_width_y")]
        public double ModuleMinWidthY { get; set; }

        [YamlMember(Alias = "module_max_width_y")]
        public double ModuleMaxWidthY { get; set; }

        [YamlMember(Alias = "module_offset_x")]
        public double ModuleOffsetX { get; set; }

        [YamlMember(Alias = "module_offset_y")]
        public double ModuleOffsetY { get; set; }

        [YamlMember(Alias = "ring_outer_radius")]
        public double RingOuterRadius { get; set; } = 458.0;

        [YamlMember(Alias = "corrugation_height")]
        public double CorrugationHeight { get; set; } = 6.0;

        [YamlMember(Alias = "corrugation_pitch")]
        public double CorrugationPitch { get; set; } = 34.766;

        [YamlMember(Alias = "corrugation_fillet_radius")]
        public double CorrugationFilletRadius { get; set; } = 5.0;

        [YamlMember(Alias = "thin_wall_out")]
        public double ThinWallOut { get; set; } = 0.2;

        [YamlMember(Alias = "thin_wall_in")]
        public double ThinWallIn { get; set; } = 0.1;

        [YamlMember(Alias = "external_fillet_radius")]
        public double ExternalFilletRadius { get; set; } = 0.5;

        [YamlMember(Alias = "internal_fillet_radius")]
        public double InternalFilletRadius { get; set; } = 0.5;

        [YamlMember(Alias = "glue_joint_chamfer_length_x")]
        public double GlueJointChamferLengthX { get; set; } = 0.6;

        [YamlMember(Alias = "glue_joint_chamfer_height_y")]
        public double GlueJointChamferHeightY { get; set; } = 0.2;

        [YamlMember(Alias = "inlet_boss_outer_diameter")]
        public double InletBossOuterDiameter { get; set; } = 12.0;

        [YamlMember(Alias = "inlet_clearance_hole_diameter")]
        public double InletClearanceHoleDiameter { get; set; } = 14.0;

        [YamlMember(Alias = "inlet_hole_diameters_by_position")]
        public Dictionary<int, double> InletHoleDiametersByPosition { get; set; } = new Dictionary<int, double>();

        [YamlMember(Alias = "top_body_rgb")]
        public int[] TopBodyRgb { get; set; } = new[] { 255, 128, 128 };

        [YamlMember(Alias = "bottom_body_rgb")]
        public int[] BottomBodyRgb { get; set; } = new[] { 128, 255, 255 };

        [YamlMember(Alias = "should_only_visualize_finishing_fillets")]
        public bool ShouldOnlyVisualizeFinishingFillets { get; set; } = true;

        [YamlMember(Alias = "should_use_preexisting_test_file_for_finishing_fillets_selection")]
        public bool ShouldUsePreexistingTestFileForFinishingFilletsSelection { get; set; } = true;

        [YamlMember(Alias = "ready_to_test_fillets_path")]
        public string ReadyToTestFilletsPath { get; set; } = "partial_disk_proto_manually_built_examples/ready-to-test-fillets.SLDPRT";

        [YamlMember(Alias = "should_only_visualize_glue_joint_chamfers")]
        public bool ShouldOnlyVisualizeGlueJointChamfers { get; set; } = true;

        [YamlMember(Alias = "should_use_preexisting_test_file_for_glue_joint_chamfers_selection")]
        public bool ShouldUsePreexistingTestFileForGlueJointChamfersSelection { get; set; } = true;

        [YamlMember(Alias = "ready_to_test_chamfers_path")]
        public string ReadyToTestChamfersPath { get; set; } = "partial_disk_proto_manually_built_examples/ready-to-test-chamfers.SLDPRT";

        // Extra internal finishing-fillet edges used only by the partial disk
        // prototype's special edge-trim pieces. Added after normal Steps 0-5.
        [YamlMember(Alias = "proto_edges_mode")]
        public bool ProtoEdgesMode { get; set; } = false;

        [YamlMember(Alias = "proto_internal_y_values")]
        public double[] ProtoInternalYValues { get; set; } = new[] { 171.062, 245.962 };

        [YamlMember(Alias = "proto_internal_bodies")]
        public string[] ProtoInternalBodies { get; set; } = new[] { "BOT-R", "BOT-L" };

        [YamlMember(Alias = "proto_y_tolerance_mm")]
        public double ProtoYToleranceMm { get; set; } = 0.001;

        public double InletHoleDiameterAt(int position)
        {
            if (InletHoleDiametersByPosition == null || InletHoleDiametersByPosition.Count == 0)
                throw new InvalidDataException("inlet_hole_diameters_by_position must define at least one position.");
            var points = InletHoleDiametersByPosition.OrderBy(p => p.Key).ToArray();
            if (position <= points[0].Key) return points[0].Value;
            if (position >= points[points.Length - 1].Key) return points[points.Length - 1].Value;
            for (int i = 1; i < points.Length; i++)
            {
                if (position > points[i].Key) continue;
                double fraction = (double)(position - points[i - 1].Key) / (points[i].Key - points[i - 1].Key);
                return points[i - 1].Value + fraction * (points[i].Value - points[i - 1].Value);
            }
            return points[points.Length - 1].Value;
        }

                [YamlMember(Alias = "build_count")]
                public int BuildCount { get; set; }

        [YamlMember(Alias = "cad_file_handling_after_build")]
        public string CadFileHandlingAfterBuild { get; set; } = "save_close";

        [YamlMember(Alias = "save_screenshot_after_build")]
        public bool SaveScreenshotAfterBuild { get; set; } = true;

        public static ModuleParams Load(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("Parameter YAML file not found.", path);

            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build();

            ModuleParams p;
            using (var reader = new StreamReader(path))
                p = deserializer.Deserialize<ModuleParams>(reader);

            if (p == null) throw new InvalidDataException($"YAML file is empty: {path}");
            p.Validate();
            return p;
        }

        public int NextBuildCount()
                {
                    BuildCount = BuildCount < 0 || BuildCount == int.MaxValue ? 1 : BuildCount + 1;
                    return BuildCount;
                }

                public void SaveBuildCount(string path)
                {
                    var lines = File.ReadAllLines(path).ToList();
                    int index = lines.FindIndex(line =>
                        !line.TrimStart().StartsWith("#") &&
                        line.TrimStart().StartsWith("build_count:", StringComparison.OrdinalIgnoreCase));
                    string entry = "build_count: " + BuildCount;
                    if (index >= 0) lines[index] = entry;
                    else
                    {
                        if (lines.Count > 0 && lines[lines.Count - 1].Trim().Length > 0) lines.Add("");
                        lines.Add("# Number of in-memory parts created by DiskInsertTool.");
                        lines.Add(entry);
                    }
                    File.WriteAllLines(path, lines);
                }

        public void SaveSnapshot(string path, string runStartedTimestamp, DateTime savedAt)
        {
            var serializer = new SerializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .Build();
            using (var writer = new StreamWriter(path))
            {
                writer.WriteLine($"# Run started: {runStartedTimestamp}");
                writer.WriteLine($"# Snapshot saved: {savedAt:yyyy-MM-dd_HH-mm-ss}");
                writer.WriteLine();
                serializer.Serialize(writer, this);
            }
        }

        public void ValidateForBuild() => Validate();

        void Validate()
        {
            var missing = new List<string>();
            if (ModuleLengthX <= 0) missing.Add("module_length_x");
            if (ModuleMinWidthY <= 0) missing.Add("module_min_width_y");
            if (ModuleMaxWidthY <= 0) missing.Add("module_max_width_y");
            if (missing.Count > 0)
                throw new InvalidDataException("Missing or non-positive YAML values: " + string.Join(", ", missing));
            if (ModuleMinWidthY > ModuleMaxWidthY)
                throw new InvalidDataException("module_min_width_y must not exceed module_max_width_y.");
            if (CadFileHandlingAfterBuild != "save_close" && CadFileHandlingAfterBuild != "discard" &&
                CadFileHandlingAfterBuild != "save_open" && CadFileHandlingAfterBuild != "keep_open_nosave")
                throw new InvalidDataException("cad_file_handling_after_build must be one of: save_close, discard, save_open, keep_open_nosave.");
            if (RingOuterRadius <= 0) missing.Add("ring_outer_radius");
            if (CorrugationHeight <= 0) missing.Add("corrugation_height");
            if (CorrugationPitch <= 0) missing.Add("corrugation_pitch");
            if (CorrugationFilletRadius <= 0) missing.Add("corrugation_fillet_radius");
            if (ThinWallOut <= 0) missing.Add("thin_wall_out");
            if (ThinWallIn <= 0) missing.Add("thin_wall_in");
            if (ExternalFilletRadius <= 0) missing.Add("external_fillet_radius");
            if (InternalFilletRadius <= 0) missing.Add("internal_fillet_radius");
            if (GlueJointChamferLengthX <= 0) missing.Add("glue_joint_chamfer_length_x");
            if (GlueJointChamferHeightY <= 0) missing.Add("glue_joint_chamfer_height_y");
            if (InletBossOuterDiameter <= 0) missing.Add("inlet_boss_outer_diameter");
            if (InletClearanceHoleDiameter <= 0) missing.Add("inlet_clearance_hole_diameter");
            if (InletHoleDiametersByPosition == null || InletHoleDiametersByPosition.Count == 0)
                missing.Add("inlet_hole_diameters_by_position");
            else if (InletHoleDiametersByPosition.Any(p => p.Key < 0 || p.Value <= 0))
                throw new InvalidDataException("Inlet hole positions must be non-negative and diameters must be positive.");
            if (InletClearanceHoleDiameter < InletBossOuterDiameter)
                throw new InvalidDataException("inlet_clearance_hole_diameter must not be smaller than inlet_boss_outer_diameter.");
            if (missing.Count > 0)
                throw new InvalidDataException("Missing or non-positive YAML values: " + string.Join(", ", missing));
        }

        public override string ToString() =>
            $"module_length_x={ModuleLengthX} mm, module_min_width_y={ModuleMinWidthY} mm, " +
            $"module_max_width_y={ModuleMaxWidthY} mm, module_offset_x={ModuleOffsetX} mm, " +
            $"module_offset_y={ModuleOffsetY} mm, ring_outer_radius={RingOuterRadius} mm, " +
            $"corrugation_height={CorrugationHeight} mm, corrugation_pitch={CorrugationPitch} mm, " +
            $"corrugation_fillet_radius={CorrugationFilletRadius} mm, thin_wall_out={ThinWallOut} mm, thin_wall_in={ThinWallIn} mm, " +
            $"external_fillet_radius={ExternalFilletRadius} mm, " +
            $"internal_fillet_radius={InternalFilletRadius} mm, " +
            $"glue_joint_chamfer_length_x={GlueJointChamferLengthX} mm, " +
            $"glue_joint_chamfer_height_y={GlueJointChamferHeightY} mm, " +
            $"inlet_boss_outer_diameter={InletBossOuterDiameter} mm, " +
            $"inlet_clearance_hole_diameter={InletClearanceHoleDiameter} mm, " +
            $"inlet_hole_diameters_by_position=[{string.Join(", ", InletHoleDiametersByPosition.OrderBy(p => p.Key).Select(p => p.Key + ":" + p.Value + " mm"))}]";
    }
}
