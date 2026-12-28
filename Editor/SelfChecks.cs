using UnityEditor;

namespace RuntimeWorldBuilder.EditorTools
{
    /// Menu entries that run the runtime systems' assert-based self-checks.
    public static class SelfChecks
    {
        /// <summary>Runs the rain-erosion self-check. Results and any failed asserts go to the Console.</summary>
        [MenuItem("Tools/Runtime World Builder/Self-Checks/Hydraulic Erosion")]
        static void Hydraulic() => Runtime.Features.HydraulicErosion.SelfCheck();

        /// <summary>Runs the waterfall-detection self-check. Results and any failed asserts go to the Console.</summary>
        [MenuItem("Tools/Runtime World Builder/Self-Checks/Waterfalls")]
        static void Waterfalls() => Runtime.Features.WaterBuilder.SelfCheckFalls();

        /// <summary>Runs the road-curve self-check (no curve tighter than the minimum radius). Results go to the Console.</summary>
        [MenuItem("Tools/Runtime World Builder/Self-Checks/Road Curves")]
        static void RoadCurves() => Runtime.Features.RoadRouter.SelfCheckFillet();

        /// <summary>Runs the bridge-profile self-check (clears the water, no sudden steps). Results go to the Console.</summary>
        [MenuItem("Tools/Runtime World Builder/Self-Checks/Bridges")]
        static void Bridges() => Runtime.Features.BridgeModel.SelfCheck();

        /// <summary>Runs the world-file self-check (roads and lakes come back editable). Results go to the Console.</summary>
        [MenuItem("Tools/Runtime World Builder/Self-Checks/World File")]
        static void WorldFile() => Runtime.Export.WorldImportRuntime.SelfCheck();
    }
}
