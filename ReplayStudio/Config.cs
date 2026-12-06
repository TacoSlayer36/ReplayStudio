using MelonLoader;
using System.IO;
using UIFramework;

namespace ReplayStudio
{
    public static class Config
    {
        internal const string USER_DATA = "UserData/ReplayStudio/";
        internal const string CONFIG_FILE = "config.cfg";

        public static MelonPreferences_Category Cat_Preview;
        public static MelonPreferences_Entry<bool> ShowBezierWidgets;
        public static MelonPreferences_Entry<int> SplineResolution;
        public static MelonPreferences_Entry<bool> DisablePlayerWithDetachedCam;
        public enum EKeyframeType
        {
            TrackingKeyframe,
            TrackingBezierKeyframe,
            LocRotKeyframe,
        }

        public static MelonPreferences_Entry<EKeyframeType> KeyframeType;

        public static MelonPreferences_Category Cat_Render;
        public static MelonPreferences_Entry<float> StartTime;
        public static MelonPreferences_Entry<float> EndTime;
        public static MelonPreferences_Entry<int> FPS;
        public static MelonPreferences_Entry<string> Output;
        public static MelonPreferences_Entry<int> Height;
        public static MelonPreferences_Entry<int> Width;
        public static MelonPreferences_Entry<string> GLTF_Path;
        public static MelonPreferences_Entry<int> ReplayPlayerIndex;

        public static void SetUpUI()
        {
            if (!Directory.Exists(Config.USER_DATA))
                Directory.CreateDirectory(Config.USER_DATA);

            string configPath = Path.Combine(Config.USER_DATA, Config.CONFIG_FILE);

            Cat_Preview = MelonPreferences.CreateCategory("Preview");
            Cat_Preview.SetFilePath(configPath);
            //ShowBezierWidgets = Cat_Preview.CreateEntry("ReplayStudio-ShowBezierWidgets", true, "Show Bezier Widgets", "Show the handle widgets for Bezier keyframes");
            //SplineResolution = Cat_Preview.CreateEntry("ReplayStudio-SplineResolution", 10, "Spline Resolution", "The amount of steps used to render each spline");
            DisablePlayerWithDetachedCam = Cat_Preview.CreateEntry("ReplayStudio-DisablePlayerWithDetachedCam", true, "Disable Player With Detached Cam", "Turn your player controller off when using Fly, Orbit, or POV cam");
            //KeyframeType = Cat_Preview.CreateEntry("ReplayStudio-KeyframeType", EKeyframeType.TrackingKeyframe, "Type of keyframe", "Type of keyframe to insert with E");

            //Cat_Render = MelonPreferences.CreateCategory("Render");
            //Cat_Render.SetFilePath(configPath);
            //StartTime = Cat_Render.CreateEntry("ReplayStudio-StartTime", 0f, "Start Time", "Starting second of the clip to render");
            //EndTime = Cat_Render.CreateEntry("ReplayStudio-EndTime", 0f, "End Time", "Ending second of the clip to render");
            //FPS = Cat_Render.CreateEntry("ReplayStudio-FPS", 30, "FPS", "Frames per second to record in");
            //Output = Cat_Render.CreateEntry("ReplayStudio-RenderOutputPath", Path.Combine(Config.USER_DATA, "Render"), "Output", "File path to output render images");
            //Height = Cat_Render.CreateEntry("ReplayStudio-RenderHeight", 1080, "Height", "Vertical resolution of the output");
            //Width = Cat_Render.CreateEntry("ReplayStudio-RenderWidth", 1920, "Width", "Horizontal resolution of the output");
            //UI.CreateButtonEntry(Cat_Render, "RENDER", "Render clip to image sequence\nPRESS ESC TO CANCEL", "", Rendering.Render);

            //GLTF_Path = Cat_Render.CreateEntry("ReplayStudio-GLTF_Path", "UserData/glTF_Exporter/", "GLTF File Path", "Path of the gltf file to animate");
            //ReplayPlayerIndex = Cat_Render.CreateEntry("ReplayStudio-ReplayPlayerIndex", 0, "Replay Player Index", "Index of the player in the replay to export");
            //UI.CreateButtonEntry(Cat_Render, "Export", "Save a GLTF file with the animation applied", "", ExportAs.Export);

            UI.RegisterMelon(Core.Instance, Cat_Preview);
        }
    }
}
