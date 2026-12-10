using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;

namespace AIT.Riding.Editor
{
    public static class RideScenes
    {
        public const string DistrictRidePath = "Assets/Scenes/DistrictRide.unity";

        [MenuItem("AIT/Riding/Open District Ride")]
        public static void OpenDistrictRide()
        {
            if (!File.Exists(DistrictRidePath))
            {
                EditorUtility.DisplayDialog("找不到騎行場景", "請在街區編輯器重建試騎場景。", "確定");
                return;
            }
            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                EditorSceneManager.OpenScene(DistrictRidePath);
        }
    }
}
