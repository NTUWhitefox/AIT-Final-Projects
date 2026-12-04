using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.XR.Management;

namespace AIT.Riding.Editor
{
    [InitializeOnLoad]
    public static class FirstRideLaunch
    {
        const string Selected = "AIT.Ride.Launch.Selected";
        const string Managed = "AIT.Ride.Launch.Managed", OriginalInit = "AIT.Ride.Launch.OriginalInit";
        static string PreferenceKey => "AIT.Ride.AskBeforePlay." + Application.dataPath;
        static string LastModeKey => "AIT.Ride.LastMode." + Application.dataPath;
        public static bool AskBeforePlay
        {
            get => EditorPrefs.GetBool(PreferenceKey, true);
            set => EditorPrefs.SetBool(PreferenceKey, value);
        }

        static FirstRideLaunch()
        {
            EditorApplication.playModeStateChanged += Changed;
            if (!EditorApplication.isPlayingOrWillChangePlaymode) Restore();
        }

        public static void Prepare(RideDisplayMode mode)
        {
            SessionState.SetInt(Selected, (int)mode);
            EditorPrefs.SetInt(LastModeKey, (int)mode);
        }

        public static bool HasRideScene()
        {
            for (int i = 0; i < SceneManager.sceneCount; ++i)
                foreach (var root in SceneManager.GetSceneAt(i).GetRootGameObjects())
                    if (root.GetComponentInChildren<RideTestSession>(true)) return true;
            return false;
        }

        public static void PlayCurrentScene(RideDisplayMode mode)
        {
            if (!HasRideScene()) RideScenes.OpenFirstRide();
            if (!HasRideScene()) return;
            if (mode == RideDisplayMode.Desktop) RefreshNavigationDistrict();
            Prepare(mode);
            EditorApplication.isPlaying = true;
        }

        static void RefreshNavigationDistrict()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.path != RideScenes.NavigationDistrictPath || scene.isDirty || SceneManager.sceneCount != 1) return;
            foreach (var root in scene.GetRootGameObjects())
            {
                var ride = root.GetComponentInChildren<RideTestSession>(true);
                if (!ride) continue;
                // The scene may already have been open when the generated map was imported.
                if (!ride.districtMap || !ride.districtMap.mapTexture) EditorSceneManager.OpenScene(scene.path);
                return;
            }
        }

        static void Changed(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredEditMode) { Restore(); return; }
            if (state == PlayModeStateChange.EnteredPlayMode && !Application.isBatchMode &&
                SessionState.GetBool(Managed, false) && RideLaunchRequest.Mode == RideDisplayMode.Desktop)
            {
                EditorApplication.delayCall += FocusGameView;
                return;
            }
            if (state != PlayModeStateChange.ExitingEditMode || !HasRideScene()) return;
            if (SessionState.GetInt(Selected, -1) < 0)
            {
                if (AskBeforePlay)
                {
                    EditorApplication.isPlaying = false;
                    EditorApplication.delayCall += () => FirstRideSetupWindow.ShowWindow();
                    return;
                }
                SessionState.SetInt(Selected, EditorPrefs.GetInt(LastModeKey, (int)RideDisplayMode.Desktop));
            }
            var xr = XRGeneralSettings.Instance;
            if (!xr) { Debug.LogError("No XR settings instance; launch choice could not be applied."); EditorApplication.isPlaying = false; return; }
            // The scene owns manual startup in BOTH modes. Suppress automatic
            // initialization before AfterAssembliesLoaded (not after XR starts).
            SessionState.SetBool(OriginalInit, xr.InitManagerOnStart);
            SessionState.SetBool(Managed, true);
            xr.InitManagerOnStart = false;
        }

        static void FocusGameView()
        {
            if (!EditorApplication.isPlaying) return;
            var gameView = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            if (gameView != null) EditorWindow.FocusWindowIfItsOpen(gameView);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void TransferChoice()
        {
            if (!SessionState.GetBool(Managed, false)) return;
            RideLaunchRequest.Mode = (RideDisplayMode)SessionState.GetInt(Selected, (int)RideDisplayMode.Desktop);
        }

        static void Restore()
        {
            if (SessionState.GetBool(Managed, false))
            {
                var xr = XRGeneralSettings.Instance;
                if (xr) xr.InitManagerOnStart = SessionState.GetBool(OriginalInit, true);
            }
            SessionState.SetBool(Managed, false);
            SessionState.SetInt(Selected, -1);
        }
    }

    public sealed class FirstRideSetupWindow : EditorWindow
    {
        string message;
        [MenuItem("AIT/Riding/Setup and Play Mode")]
        public static FirstRideSetupWindow ShowWindow()
        {
            var window = GetWindow<FirstRideSetupWindow>("Ride Play Mode");
            window.minSize = new Vector2(420, 190); window.Show(); return window;
        }
        void OnGUI()
        {
            if (EditorApplication.isPlaying)
            {
                GUILayout.Label("Settings are in the in-game menu.", EditorStyles.boldLabel);
                GUILayout.Label("VR: left X opens the menu; point the controller and pull the trigger.");
                GUILayout.Label("Desktop: mouse looks around; Esc pauses/releases the cursor.");
                GUILayout.Label("F2 opens the menu; C resets the view.");
                return;
            }
            GUILayout.Label("Choose the display for this Play session.", EditorStyles.boldLabel);
            FirstRideLaunch.AskBeforePlay = GUILayout.Toggle(FirstRideLaunch.AskBeforePlay,
                "Choose Desktop / VR when pressing toolbar Play");
            GUILayout.Space(15);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Play Desktop", GUILayout.Height(45))) Play(RideDisplayMode.Desktop);
            if (GUILayout.Button("Play VR", GUILayout.Height(45))) Play(RideDisplayMode.VR);
            GUILayout.EndHorizontal();
            GUILayout.Label(message ?? "Adjust and save settings in the in-game menu after starting.");
        }
        void Play(RideDisplayMode mode)
        {
            try { FirstRideLaunch.PlayCurrentScene(mode); }
            catch (Exception e) { message = e.Message; }
        }
    }
}
