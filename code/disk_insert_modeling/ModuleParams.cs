// ModuleParams.cs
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

                [YamlMember(Alias = "build_count")]
                public int BuildCount { get; set; }

                [YamlMember(Alias = "save_every_n_builds")]
                                public int SaveEveryNBuilds { get; set; } = 5;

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
                        lines.Add("# Every Nth build is saved as SLDPRT; generated parts are always closed.");
                        lines.Add(entry);
                    }
                    File.WriteAllLines(path, lines);

                                        // Keep the source YAML and the runtime YAML in lockstep. The
                                        // source file is the canonical counter; the runtime copy is used
                                        // by the executable and is updated at the same time.
                                        string runtimeDirectory = Path.GetDirectoryName(Path.GetFullPath(path));
                                                            string projectDirectory = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", ".."));
                                                            string sourcePath = Path.Combine(projectDirectory, "module_params.yaml");
                                        if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
                                            && File.Exists(sourcePath))
                                        {
                                            var sourceLines = File.ReadAllLines(sourcePath).ToList();
                                            int sourceIndex = sourceLines.FindIndex(line =>
                                                !line.TrimStart().StartsWith("#") &&
                                                line.TrimStart().StartsWith("build_count:", StringComparison.OrdinalIgnoreCase));
                                            if (sourceIndex >= 0) sourceLines[sourceIndex] = entry;
                                            else sourceLines.Add(entry);
                                            File.WriteAllLines(sourcePath, sourceLines);
                                        }
                }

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
                        if (SaveEveryNBuilds <= 0)
                                                    throw new InvalidDataException("save_every_n_builds must be a positive integer.");
        }

        public override string ToString() =>
            $"module_length_x={ModuleLengthX} mm, module_min_width_y={ModuleMinWidthY} mm, " +
            $"module_max_width_y={ModuleMaxWidthY} mm, module_offset_x={ModuleOffsetX} mm, " +
            $"module_offset_y={ModuleOffsetY} mm";
    }
}
