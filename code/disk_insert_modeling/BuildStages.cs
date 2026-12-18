using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;

namespace DiskInsertTool
{
    public sealed class BuildStageDefinition
    {
        public int Number { get; }
        public string Name { get; }
        public string Description { get; }

        public BuildStageDefinition(int number, string name, string description)
        {
            Number = number;
            Name = name;
            Description = description;
        }

        public string ButtonText => $"{Number}. {Name}";
    }

    public static class BuildStages
    {
        public static readonly IReadOnlyList<BuildStageDefinition> All = new[]
        {
            new BuildStageDefinition(0, "Create new part",
                "Create a new empty SOLIDWORKS part for the geometry build."),
            new BuildStageDefinition(1, "Create corrugated profile",
                "Create one corrugated profile and thin-extrude it."),
            new BuildStageDefinition(2, "Pattern corrugated sheet",
                "Pattern the corrugated sheet along Y."),
            new BuildStageDefinition(3, "Revolve annular ring",
                "Revolve the annular ring."),
            new BuildStageDefinition(4, "Cut ring with corrugation",
                "Subtract the corrugated sheet from the ring to create arc bodies."),
            new BuildStageDefinition(5, "Keep insert bodies",
                "Keep the bodies associated with the prototype insert."),
            new BuildStageDefinition(6, "Trim to Y band",
                "Trim the retained bodies to the prototype Y band."),
            new BuildStageDefinition(7, "Shell bodies",
                "Shell the bodies, including the required through-shell variants."),
            new BuildStageDefinition(8, "Trim module positions",
                "Apply the position-dependent X trims for positions 11, 12, and 13."),
            new BuildStageDefinition(9, "Add joining plates",
                "Add the bottom and top joining plates, producing four joined bodies."),
            new BuildStageDefinition(10, "Name and color bodies",
                "Name and color TOP-R, TOP-L, BOT-R, and BOT-L."),
            new BuildStageDefinition(11, "Add inlet features",
                "Add inlet bosses, inlet holes, and joining-plate clearance holes."),
            new BuildStageDefinition(12, "Add finishing features",
                "Add channel finishing fillets and glue-joint chamfers, or diagnostic sketches."),
            new BuildStageDefinition(13, "Create export configurations",
                "Create the four single-body export configurations and restore Default.")
        };

        public static InsertGeometry CreateGeometry(ModuleParams prm) => new InsertGeometry
        {
            RingOuterR = prm.RingOuterRadius,
            CorrugationHeight = prm.CorrugationHeight,
            Pitch = prm.CorrugationPitch,
            BendRadius = prm.CorrugationFilletRadius,
            WallOut = prm.ThinWallOut,
            WallIn = prm.ThinWallIn,
            ExternalFilletRadius = prm.ExternalFilletRadius,
            InternalFilletRadius = prm.InternalFilletRadius,
            GlueJointChamferLengthX = prm.GlueJointChamferLengthX,
            GlueJointChamferHeightY = prm.GlueJointChamferHeightY,
            InletBossOuterDiameter = prm.InletBossOuterDiameter,
            InletClearanceHoleDiameter = prm.InletClearanceHoleDiameter,
            TopBodyRgb = prm.TopBodyRgb,
            BottomBodyRgb = prm.BottomBodyRgb,
            InletHoleDiameterAt = prm.InletHoleDiameterAt
        };

        public static readonly IReadOnlyList<BuildStageDefinition> GeometryStages =
            All.Where(stage => stage.Number > 0).ToArray();

        public static void Run(VariantBuilder builder, int stageNumber, InsertGeometry geometry, ModuleParams prm)
        {
            switch (stageNumber)
            {
                case 1: builder.CreateCorrugatedProfile(geometry); break;
                case 2: builder.PatternCorrugatedSheet(geometry); break;
                case 3: builder.RevolveAnnularRing(geometry); break;
                case 4: builder.CutRingWithCorrugation(); break;
                case 5: builder.KeepInsertBodies(geometry); break;
                case 6: builder.TrimBodiesToYBand(geometry); break;
                case 7: builder.ShellBodies(geometry); break;
                case 8: builder.TrimModulePositions(geometry); break;
                case 9: builder.AddJoiningPlates(geometry); break;
                case 10: builder.NameAndColorBodies(geometry); break;
                case 11: builder.AddInletFeatures(geometry); break;
                case 12: builder.AddFinishingFeatures(prm); break;
                case 13: builder.CreateExportConfigurations(); break;
                default: throw new ArgumentOutOfRangeException(nameof(stageNumber));
            }
        }
    }
}
