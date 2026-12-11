using System.IO;
using UnityEditor;
using UnityEditor.Recorder;
using UnityEditor.Recorder.Encoder;
using UnityEditor.Recorder.Input;
using UnityEngine;

namespace Showcase.EditorTools
{
    /// Tools > Showcase > Record LinkedIn Video
    /// Enters play mode, runs the ShowcaseDirector tour and records it to Recordings/RuntimeWorldBuilder_LinkedIn.mp4
    /// (1920x1080, 60 fps constant, H.264 high quality). Play mode exits on its own when the tour ends.
    [InitializeOnLoad]
    static class ShowcaseRecorder
    {
        const string Pending = "Showcase.RecordPending";
        static RecorderController controller;

        static ShowcaseRecorder() => EditorApplication.playModeStateChanged += OnPlayMode;

        [MenuItem("Tools/Showcase/Record LinkedIn Video")]
        static void Record()
        {
            if (EditorApplication.isPlaying) { Debug.LogWarning("[Showcase] Stop play mode first."); return; }
            SessionState.SetBool(Pending, true);
            EditorApplication.EnterPlaymode();
        }

        static void OnPlayMode(PlayModeStateChange s)
        {
            if (s != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool(Pending, false)) return;
            SessionState.SetBool(Pending, false);
            Application.runInBackground = true;   // keep playing while the editor window is not focused
            ShowcaseDirector.Begin(StartRecording, Finish);
        }

        static void StartRecording()
        {
            var settings = ScriptableObject.CreateInstance<RecorderControllerSettings>();
            var movie = ScriptableObject.CreateInstance<MovieRecorderSettings>();
            movie.name = "LinkedIn";
            movie.Enabled = true;
            movie.EncoderSettings = new CoreEncoderSettings
            {
                Codec = CoreEncoderSettings.OutputCodec.MP4,
                EncodingQuality = CoreEncoderSettings.VideoEncodingQuality.High
            };
            movie.ImageInputSettings = new GameViewInputSettings { OutputWidth = 1920, OutputHeight = 1080 };
            movie.CaptureAudio = false;

            string dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Recordings"));
            Directory.CreateDirectory(dir);
            movie.OutputFile = Path.Combine(dir, "RuntimeWorldBuilder_LinkedIn");   // extension is added

            settings.AddRecorderSettings(movie);
            settings.SetRecordModeToManual();
            settings.FrameRatePlayback = FrameRatePlayback.Constant;
            settings.FrameRate = 60f;
            settings.CapFrameRate = true;

            controller = new RecorderController(settings);
            controller.PrepareRecording();
            controller.StartRecording();
            Debug.Log("[Showcase] Recording started: " + movie.OutputFile + ".mp4");
        }

        static void Finish()
        {
            if (controller != null && controller.IsRecording())
            {
                controller.StopRecording();
                Debug.Log("[Showcase] Recording saved to the Recordings folder.");
            }
            controller = null;
            EditorApplication.ExitPlaymode();
        }
    }
}
